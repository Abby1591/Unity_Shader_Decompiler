using UnityShaderDecompiler.Core.Analysis;
using UnityShaderDecompiler.Core.DXBC.Chunks;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

public static partial class HlslPrettyPrinter
{
    // Conservative SSA type recovery. Only producers with an explicit integer
    // result and unambiguous copies are promoted. No inference from a generic
    // Add/Multiply (the old IR loses the original opcode's numeric domain).
    private static IRValueType IntegerRegisterType(IRRegister reg, PrintContext ctx)
    {
        if (reg.Modifier != ShdrParser.OperandModifier.None)
            return IRValueType.Unknown;
        var lanes = ActiveComponents(reg);
        if (lanes.Count == 0) return IRValueType.Unknown;
        if (reg.RegisterType == RegisterType.Input || reg.RegisterType == RegisterType.Output)
        {
            var sig = reg.RegisterType == RegisterType.Input ? ctx.InputElements : ctx.OutputElements;
            if (!sig.TryGetValue(reg.Index, out var elements)) return IRValueType.Unknown;
            // A scalar signature read can be broadcast; the signature itself
            // is authoritative when there is only one matching field.
            var el = TryCoveringElement(elements, lanes);
            if (el is null && elements.Count == 1 && elements[0].Mask == 1 && lanes.All(c => c == 0))
                el = elements[0];
            return el?.ComponentType switch { 1 => IRValueType.UInt, 2 => IRValueType.Int, _ => IRValueType.Unknown };
        }
        if (reg.RegisterType != RegisterType.Temp || reg.RelativeIndices.Any(i => i is not null))
            return IRValueType.Unknown;
        IRValueType type = IRValueType.Unknown;
        foreach (int lane in lanes)
        {
            if (reg.SsaVersion[lane] is not int version ||
                !ctx.IntegerLanes.TryGetValue((LocationOf(reg, lane), version), out var next))
                return IRValueType.Unknown;
            if (type != IRValueType.Unknown && type != next) return IRValueType.Unknown;
            type = next;
        }
        return type;
    }

    private static IRValueType RenderedLaneType(IRRegister reg, int lane, PrintContext ctx)
    {
        string name = reg.SsaVersion[lane] is int v &&
            ctx.DeclaredViews.TryGetValue((LocationOf(reg, lane), v), out var entry)
            ? entry.Name : ScalarIdentifier(reg, lane, ctx);
        return ctx.IntegerLocals.GetValueOrDefault(name);
    }

    private static IRValueType RenderedRegisterType(IRRegister reg, PrintContext ctx)
    {
        if (reg.Modifier != ShdrParser.OperandModifier.None) return IRValueType.Unknown;
        if (reg.RegisterType is not (RegisterType.Temp or RegisterType.IndexableTemp))
            return IntegerRegisterType(reg, ctx);
        var lanes = ActiveComponents(reg);
        if (lanes.Count == 0) return IRValueType.Unknown;
        var first = RenderedLaneType(reg, lanes[0], ctx);
        return lanes.All(lane => RenderedLaneType(reg, lane, ctx) == first) ? first : IRValueType.Unknown;
    }

    private static IRValueType IntegerExpressionType(IRExpression expr, PrintContext ctx, bool rendered = false) => expr switch
    {
        IRExpression.ConstantExpression { Kind: IRExpression.ConstantExpression.ConstantKind.Int } => IRValueType.Int,
        IRExpression.ConstantExpression { Kind: IRExpression.ConstantExpression.ConstantKind.UInt } => IRValueType.UInt,
        IRExpression.RegisterExpression r => rendered ? RenderedRegisterType(r.Register, ctx) : IntegerRegisterType(r.Register, ctx),
        IRExpression.BitFieldInsertExpression bfi when IsScalarRecoveryBfi(bfi, ctx) => IRValueType.UInt,
        IRExpression.TextureOperationExpression { Operation: IRExpression.TextureOperation.LoadStructured } load
            => StructuredLoadIntegerType(load, ctx),
        IRExpression.BinaryExpression { Operation: IRExpression.BinaryOperation.UnsignedDivide or IRExpression.BinaryOperation.Modulo } => IRValueType.UInt,
        IRExpression.BinaryExpression b when IsBitwise(b.Operation) =>
            b.Operation == IRExpression.BinaryOperation.SignedRightShift ? IRValueType.Int : IRValueType.UInt,
        IRExpression.UnaryExpression { Operation: IRExpression.UnaryExpression.UnaryOperation.BitwiseNot } => IRValueType.UInt,
        IRExpression.IntrinsicExpression i when IsWordMask(i.Intrinsic) => IRValueType.UInt,
        IRExpression.IntrinsicExpression { Intrinsic: IRExpression.IRIntrinsic.SelectWord } select => SelectWordIntegerType(select, ctx, rendered),
        IRExpression.IntrinsicExpression i when IsRecoveryIntegerIntrinsic(i.Intrinsic) => i.Type,
        IRExpression.IntrinsicExpression { Intrinsic: IRExpression.IRIntrinsic.CastInt or IRExpression.IRIntrinsic.AsInt } => IRValueType.Int,
        IRExpression.IntrinsicExpression { Intrinsic: IRExpression.IRIntrinsic.CastUInt or IRExpression.IRIntrinsic.AsUInt } => IRValueType.UInt,
        IRExpression.SwizzleExpression s => IntegerExpressionType(s.Value, ctx, rendered),
        IRExpression.ConditionalExpression c when IntegerExpressionType(c.TrueExpression, ctx, rendered) == IntegerExpressionType(c.FalseExpression, ctx, rendered)
            => IntegerExpressionType(c.TrueExpression, ctx, rendered),
        _ => IRValueType.Unknown,
    };

    private static bool IsRecoveryIntegerIntrinsic(IRExpression.IRIntrinsic op) => op is
        IRExpression.IRIntrinsic.IAddBits or IRExpression.IRIntrinsic.ISubBits or IRExpression.IRIntrinsic.IMulBits or IRExpression.IRIntrinsic.IMadBits or IRExpression.IRIntrinsic.IMinBits or IRExpression.IRIntrinsic.IMaxBits or IRExpression.IRIntrinsic.INegBits or IRExpression.IRIntrinsic.UNegBits or IRExpression.IRIntrinsic.UMulBits or IRExpression.IRIntrinsic.UMadBits or IRExpression.IRIntrinsic.UMinBits or IRExpression.IRIntrinsic.UMaxBits or IRExpression.IRIntrinsic.FloatToSigned or IRExpression.IRIntrinsic.FloatToUnsigned;

    private static string TypeName(IRValueType type, int width)
    {
        string scalar = type switch { IRValueType.Int => "int", IRValueType.UInt => "uint", _ => "float" };
        return width == 1 ? scalar : scalar + width;
    }

    private static string LocalDeclType(string name, int width, PrintContext ctx)
        => TypeName(ctx.IntegerLocals.GetValueOrDefault(name), width);

    private static string LocalAssignmentValue(string name, string value, IRValueType src, PrintContext ctx)
    {
        var dst = ctx.IntegerLocals.GetValueOrDefault(name);
        if (src == dst) return value;
        // If a merge cannot safely be promoted, preserve the original word
        // in the legacy float-backed register, not its numeric conversion.
        return dst switch
        {
            IRValueType.Int => $"asint({value})",
            IRValueType.UInt => $"asuint({value})",
            _ => $"asfloat({value})",
        };
    }

    private sealed record IntegerWrite(IRRegister Destination, IRExpression Value, string Name,
        List<(IRStorageLocation Location, int Version)> Keys);

    private static void RecoverIntegerLocals(HlslBlockStatement block, PrintContext ctx)
    {
        var candidates = new List<IntegerWrite>();
        var splitMinMaxCandidates = new List<IntegerWrite>();
        var counts = new Dictionary<(IRStorageLocation Location, int Version), int>();
        var names = new Dictionary<string, int>();
        void Add(IRRegister dest, IRExpression expr)
        {
            if (dest.RegisterType != RegisterType.Temp || dest.RelativeIndices.Any(i => i is not null)) return;
            var active = MaskIndices(dest.Mask);
            if (active.Count == 0) active.Add(0);
            foreach (int c in active)
                if (dest.SsaVersion[c] is int v)
                {
                    var key = (LocationOf(dest, c), v);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            // Count all writes, even those with missing SSA versions. A
            // second write with the same emitted name prevents promotion.
            foreach (var (name, _) in DestinationDeclNames(dest, ctx))
                names[name] = names.GetValueOrDefault(name) + 1;
            if (active.Any(c => dest.SsaVersion[c] is null)) return;
            if (SingleDestName(dest, active, ctx) is string single)
            {
                candidates.Add(new(dest, expr, single,
                    active.Select(c => (LocationOf(dest, c), dest.SsaVersion[c]!.Value)).ToList()));
                return;
            }

            // A sparse min/max destination can have a different SSA version
            // in each lane (e.g. r3.xz -> x_4, z_5 in Milk). The printer
            // already emits each result as a scalar. Recover those actual
            // scalar declaration names rather than skipping the write and
            // round-tripping its integer words through float storage.
            // Limit this path to explicit integer min/max: their result is
            // homogeneous even when input words come from mixed registers.
            // Keep split writes out of the repeated-definition merge pass,
            // whose typed rendering requires a single destination name.
            var producer = expr;
            while (producer is IRExpression.SwizzleExpression sw) producer = sw.Value;
            if (producer is not IRExpression.IntrinsicExpression
                { Intrinsic: IRExpression.IRIntrinsic.IMinBits or IRExpression.IRIntrinsic.IMaxBits
                    or IRExpression.IRIntrinsic.UMinBits or IRExpression.IRIntrinsic.UMaxBits }) return;
            foreach (int c in active)
                splitMinMaxCandidates.Add(new(dest, expr, ScalarIdentifier(dest, c, ctx),
                    [(LocationOf(dest, c), dest.SsaVersion[c]!.Value)]));
        }
        void Visit(HlslBlockStatement b)
        {
            foreach (var node in b.Statements)
            {
                switch (node)
                {
                    case HlslAssignmentStatement a: Add(a.Destination, a.Expression); break;
                    case HlslMultiAssignmentStatement m:
                        foreach (var pair in m.Destinations.Zip(m.Expressions))
                            if (pair.First is { } d) Add(d, pair.Second);
                        break;
                    case HlslRawStatement { Source: IRStatement.IRAtomicOp { ResultDestination: { RegisterType: RegisterType.Temp } atomicDest } atomic }:
                    {
                        // The marker is for the type pre-pass only; the actual value
                        // is emitted by the side-effecting atomic statement.
                        var atomicType = AtomicResultType(atomic, ctx);
                        Add(atomicDest, new IRExpression.ConstantExpression
                        {
                            Kind = atomicType switch
                            {
                                IRValueType.UInt => IRExpression.ConstantExpression.ConstantKind.UInt,
                                IRValueType.Int => IRExpression.ConstantExpression.ConstantKind.Int,
                                _ => IRExpression.ConstantExpression.ConstantKind.Float,
                            },
                            RawValues = [0u],
                        });
                        break;
                    }
                    case HlslIfStatement i:
                        Visit(i.Then); if (i.Else is not null) Visit(i.Else); break;
                    case HlslLoopStatement l: Visit(l.Body); break;
                    case HlslSwitchStatement s: foreach (var c in s.Cases) Visit(c.Body); break;
                }
            }
        }
        Visit(block);
        // Recover single definitions first; repeated definitions are handled
        // by the separate merge analysis below. Iterate only monotone
        // promotions so a move chain can be resolved regardless of ordering.
        var pending = candidates.Concat(splitMinMaxCandidates)
            .Where(c => names[c.Name] == 1 && c.Keys.All(k => counts[k] == 1)).ToList();
        for (int round = 0; round < 32 && pending.Count != 0; round++)
        {
            bool changed = false;
            for (int i = 0; i < pending.Count;)
            {
                var c = pending[i];
                var type = IntegerExpressionType(c.Value, ctx);
                if (type == IRValueType.Unknown) { i++; continue; }
                ctx.IntegerLocals[c.Name] = type;
                foreach (var key in c.Keys) ctx.IntegerLanes[key] = type;
                pending.RemoveAt(i);
                changed = true;
            }
            if (!changed) break;
        }

        RecoverIntegerMerges(block, ctx, candidates, counts, names);
    }
}
