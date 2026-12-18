using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using B = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.BinaryOperation;
using Op = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.IRIntrinsic;

namespace UnityShaderDecompiler.Core.Analysis;

// 03C.2: bounded abstract interpretation of raw 32-bit words. Deliberately
// refuses unknown inputs, phi nodes, partial vector reshapes, arithmetic
// not modeled here, and recursion. An unknown source AND a small constant
// mask (or BFI with a small field) still has a finite sound overapproximation.
internal static class CbufferIndexProof
{
    private const int Limit = 16;
    private const int DepthLimit = 32;
    private static bool ScalarIndex(E e) => e switch
    {
        E.ConstantExpression c => c.RawValues.Length == 1 && c.Kind != E.ConstantExpression.ConstantKind.Double,
        E.RegisterExpression r => r.Register.ComponentMode == Operand.OperandComponentMode.Select1 ||
            (r.Register.ComponentMode == Operand.OperandComponentMode.Mask &&
             r.Register.Mask is 1 or 2 or 4 or 8),
        _ => false,
    };

    internal static void Annotate(List<IRBlock> blocks,
        IReadOnlyDictionary<IRStorageLocation, uint[]>? linkedInputs = null)
    {
        var stmts = blocks.SelectMany(b => b.Statements).ToList();
        var reads = stmts.SelectMany(s => s.Uses).Where(r => r.RegisterType == RegisterType.ConstantBuffer &&
            r.Indices.Count == 2 && r.RelativeIndices[0] is null && r.RelativeIndices[1] is not null &&
            r.RelativeIndices[2] is null).Distinct().ToList();
        if (reads.Count == 0) return;
        var defs = new Dictionary<(IRStorageLocation, int), E?>();
        foreach (var stmt in stmts)
            foreach (var dest in stmt.Defines.Where(r => r.RegisterType == RegisterType.Temp))
                foreach (var loc in IRStorageLocation.WriteLocationsOf(dest))
                {
                    var lane = IRStorageLocation.ComponentToIndex(loc.Component);
                    if (dest.SsaVersion[lane] is not int v) continue;
                    var key = (loc, v);
                    // Scalar writes only. Avoid interpreting packed vectors
                    // after SSA rewrites with a different lane convention.
                    E? value = stmt is IRStatement.IRAssignment a && dest.Mask == (1 << lane)
                        ? a.Expression : null;
                    if (!defs.TryAdd(key, value)) defs[key] = null;
                }
        var cache = new Dictionary<(IRStorageLocation, int), uint[]?>();
        var visiting = new HashSet<(IRStorageLocation, int)>();
        uint[]? Eval(E e, int depth)
        {
            if (depth > DepthLimit) return null;
            switch (e)
            {
                case E.ConstantExpression c when c.Kind != E.ConstantExpression.ConstantKind.Double &&
                    c.RawValues.Length == 1:
                    return [c.RawValues[0]];
                case E.RegisterExpression input when input.Register.RegisterType == RegisterType.Input &&
                    input.Register.Modifier == ShdrParser.OperandModifier.None &&
                    input.Register.Indices.Count <= 1 && input.Register.RelativeIndices.All(i => i is null) && linkedInputs is not null:
                {
                    var locations = IRStorageLocation.ReadLocationsOf(input.Register).Distinct().ToArray();
                    return locations.Length == 1 && linkedInputs.TryGetValue(locations[0], out var domain)
                        ? domain : null;
                }
                case E.RegisterExpression re when re.Register.RegisterType == RegisterType.Temp &&
                    re.Register.Modifier == ShdrParser.OperandModifier.None &&
                    re.Register.RelativeIndices.All(i => i is null):
                {
                    var r = re.Register;
                    // A broadcast swizzle is safe for a scalar producer.
                    var locs = IRStorageLocation.ReadLocationsOf(r).Distinct().ToList();
                    if (locs.Count != 1) return null;
                    var loc = locs[0];
                    if (r.SsaVersion[IRStorageLocation.ComponentToIndex(loc.Component)] is not int v) return null;
                    var key = (loc, v);
                    if (cache.TryGetValue(key, out var saved)) return saved;
                    if (!defs.TryGetValue(key, out var def) || def is null || !visiting.Add(key)) return null;
                    var result = Eval(def, depth + 1);
                    visiting.Remove(key);
                    cache[key] = result;
                    return result;
                }
                case E.SwizzleExpression sw when sw.Components.Count != 0 && sw.Components.All(c => c == sw.Components[0]):
                    // Only unwrap if the source itself is provably a scalar
                    // or broadcast. Eval rejects non-broadcast register reads.
                    return Eval(sw.Value, depth + 1);
                case E.BinaryExpression b when b.Operation == B.BitwiseAnd:
                {
                    var left = Eval(b.Left, depth + 1); var right = Eval(b.Right, depth + 1);
                    if (left is not null && right is not null) return Combine(left, right, (x,y) => x & y);
                    if (left is { Length: 1 }) return Submasks(left[0]);
                    if (right is { Length: 1 }) return Submasks(right[0]);
                    return null;
                }
                case E.BinaryExpression b when b.Operation is B.LeftShift or B.UnsignedRightShift or B.BitwiseOr or B.BitwiseXor:
                {
                    var left = Eval(b.Left, depth + 1); var right = Eval(b.Right, depth + 1);
                    if (left is null || right is null) return null;
                    return Combine(left, right, (x,y) => b.Operation switch
                    {
                        B.LeftShift => x << (int)(y & 31), B.UnsignedRightShift => x >> (int)(y & 31),
                        B.BitwiseOr => x | y, _ => x ^ y,
                    });
                }
                case E.BitFieldInsertExpression bfi when bfi.Width is E.ConstantExpression &&
                    bfi.Offset is E.ConstantExpression && ScalarIndex(bfi.Base) && ScalarIndex(bfi.Insert):
                {
                    var width = Eval(bfi.Width, depth + 1); var offset = Eval(bfi.Offset, depth + 1);
                    var bas = Eval(bfi.Base, depth + 1);
                    // Narrow subset with unambiguous DXBC/HLSL shift semantics.
                    if (width is not { Length: 1 } || offset is not { Length: 1 } || bas is null ||
                        width[0] is < 1 or > 4 || offset[0] > 31 || width[0] + offset[0] > 32) return null;
                    uint mask = (1u << (int)width[0]) - 1;
                    int shift = (int)offset[0];
                    var insert = Eval(bfi.Insert, depth + 1) ?? Submasks(mask)!;
                    return Combine(bas, insert, (x,y) => (x & ~(mask << shift)) | ((y & mask) << shift));
                }
                // 03I.15: evaluate the raw low word of typed integer arithmetic
                // only when BOTH operands have a finite domain. In particular,
                // an unknown x * 5 is not a five-register alignment proof:
                // 2^32 is not divisible by 5.
                case E.IntrinsicExpression arithmetic when !arithmetic.FloatOperands &&
                    arithmetic.Arguments.Count == 2 && arithmetic.Intrinsic is
                        Op.IAddBits or Op.ISubBits or Op.IMulBits or Op.UMulBits:
                {
                    var left = Eval(arithmetic.Arguments[0], depth + 1);
                    var right = Eval(arithmetic.Arguments[1], depth + 1);
                    if (left is null || right is null) return null;
                    return Combine(left, right, (x, y) => arithmetic.Intrinsic switch
                    {
                        Op.IAddBits => unchecked(x + y),
                        Op.ISubBits => unchecked(x - y),
                        _ => unchecked(x * y),
                    });
                }
                case E.IntrinsicExpression i when i.Arguments.Count == 1 && i.Intrinsic is Op.AsUInt or Op.AsInt or Op.AsFloat:
                    return Eval(i.Arguments[0], depth + 1);
                default: return null;
            }
        }
        // An unknown 32-bit value shifted left by a constant is aligned even
        // when no finite domain exists. Do not equate alignment with a bound.
        // Follow only unique scalar SSA definitions and bit reinterpretations.
        uint Alignment(E e, int depth)
        {
            if (depth > DepthLimit) return 0;
            if (e is E.BinaryExpression { Operation: B.LeftShift, Right: E.ConstantExpression c } &&
                c.Kind != E.ConstantExpression.ConstantKind.Double && c.RawValues.Length == 1 &&
                c.RawValues[0] is >= 1 and <= 31)
                return 1u << (int)c.RawValues[0];
            if (e is E.IntrinsicExpression i && i.Arguments.Count == 1 && i.Intrinsic is Op.AsUInt or Op.AsInt or Op.AsFloat)
                return Alignment(i.Arguments[0], depth + 1);
            if (e is E.RegisterExpression re && re.Register.RegisterType == RegisterType.Temp &&
                re.Register.Modifier == ShdrParser.OperandModifier.None && re.Register.RelativeIndices.All(x => x is null))
            {
                var r = re.Register;
                var locs = IRStorageLocation.ReadLocationsOf(r).Distinct().ToArray();
                if (locs.Length != 1 || r.SsaVersion[IRStorageLocation.ComponentToIndex(locs[0].Component)] is not int v)
                    return 0;
                var key = (locs[0], v);
                if (!defs.TryGetValue(key, out var def) || def is null || !visiting.Add(key)) return 0;
                uint result = Alignment(def, depth + 1);
                visiting.Remove(key);
                return result;
            }
            return 0;
        }
        foreach (var read in reads)
        {
            var relative = read.RelativeIndices[1]!;
            bool scalar = ScalarIndex(relative);
            read.ProvenRelativeCbufferIndices = scalar ? Eval(relative, 0) : null;
            read.ProvenRelativeCbufferAlignment = scalar ? Alignment(relative, 0) : 0;
        }
    }

    private static uint[]? Combine(uint[] a, uint[] b, Func<uint,uint,uint> op)
    {
        var values = new HashSet<uint>();
        foreach (uint x in a) foreach (uint y in b)
        {
            values.Add(op(x,y));
            if (values.Count > Limit) return null;
        }
        return values.Order().ToArray();
    }
    private static uint[]? Submasks(uint mask)
    {
        if (System.Numerics.BitOperations.PopCount(mask) > 4) return null;
        var values = new List<uint>();
        uint v = mask;
        while (true)
        {
            values.Add(v);
            if (v == 0) break;
            v = (v - 1) & mask;
        }
        return values.Order().ToArray();
    }
}
