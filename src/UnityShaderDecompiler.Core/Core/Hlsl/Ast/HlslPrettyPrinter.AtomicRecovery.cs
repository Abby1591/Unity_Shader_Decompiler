using System.Text;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

public static partial class HlslPrettyPrinter
{
    // Patch 02C.2: recover atomics on scalar 32-bit structured UAVs and
    // raw byte-address UAVs. Keep unsupported layouts explicit rather than
    // choosing a possibly wrong word within a multi-word structure.
    private static HlslResourceNode? AtomicResource(IRRegister reg, PrintContext ctx)
    {
        if (reg.RegisterType is not (RegisterType.Uav or RegisterType.UnorderedAccessView)
            || reg.RelativeIndices.Any(i => i is not null)) return null;
        return ctx.UavResourceBySlot.GetValueOrDefault((int)reg.Index);
    }

    private static IRValueType ScalarStructuredType(HlslResourceNode? resource)
        => resource?.UavStructureStride == 4 ? resource.TypeHint switch
        {
            "RWStructuredBuffer<uint>" => IRValueType.UInt,
            "RWStructuredBuffer<int>" => IRValueType.Int,
            _ => IRValueType.Unknown,
        } : IRValueType.Unknown;

    private static bool IsAtomicScalarDestination(IRRegister? reg)
        => reg is null || reg.RegisterType == RegisterType.Null ||
            (reg.RegisterType == RegisterType.Temp && MaskIndices(reg.Mask).Count == 1
                && !reg.RelativeIndices.Any(i => i is not null));

    private static string? AtomicIntrinsic(IRStatement.AtomicOperation operation) => operation switch
    {
        IRStatement.AtomicOperation.IAdd => "InterlockedAdd",
        IRStatement.AtomicOperation.And => "InterlockedAnd",
        IRStatement.AtomicOperation.Or => "InterlockedOr",
        IRStatement.AtomicOperation.Xor => "InterlockedXor",
        IRStatement.AtomicOperation.IMin or IRStatement.AtomicOperation.UMin => "InterlockedMin",
        IRStatement.AtomicOperation.IMax or IRStatement.AtomicOperation.UMax => "InterlockedMax",
        IRStatement.AtomicOperation.Exchange => "InterlockedExchange",
        IRStatement.AtomicOperation.CompareStore => "InterlockedCompareStore",
        IRStatement.AtomicOperation.CompareExchange => "InterlockedCompareExchange",
        _ => null,
    };

    private static IRValueType AtomicResultType(IRStatement.IRAtomicOp atomic, PrintContext ctx)
    {
        var resource = AtomicResource(atomic.Resource, ctx);
        var type = ScalarStructuredType(resource);
        bool raw = resource?.TypeHint == "RWByteAddressBuffer";
        if (raw) type = IRValueType.UInt;
        if (type == IRValueType.Unknown || !IsAtomicScalarDestination(atomic.ResultDestination)
            || AtomicIntrinsic(atomic.Operation) is null || atomic.Address is null || atomic.Value is null)
            return IRValueType.Unknown;
        // HLSL selects signed/unsigned min/max by destination type. Do not
        // replace a signed ordering with an unsigned one (or vice versa).
        if ((atomic.Operation is IRStatement.AtomicOperation.IMin or IRStatement.AtomicOperation.IMax) && type != IRValueType.Int)
            return IRValueType.Unknown;
        if ((atomic.Operation is IRStatement.AtomicOperation.UMin or IRStatement.AtomicOperation.UMax) && type != IRValueType.UInt)
            return IRValueType.Unknown;
        // CompareStore on RWByteAddressBuffer is supported by its method;
        // compare forms require an actual comparison operand.
        if ((atomic.Operation is IRStatement.AtomicOperation.CompareStore or IRStatement.AtomicOperation.CompareExchange)
            && atomic.CompareValue is null) return IRValueType.Unknown;
        if (atomic.Operation == IRStatement.AtomicOperation.CompareStore && atomic.ResultDestination is { RegisterType: not RegisterType.Null })
            return IRValueType.Unknown;
        // For a one-word structured buffer, the only valid byte offset is
        // zero. DXBC specifies undefined UAV contents for out-of-range
        // offsets; do not silently lower a statically nonzero offset.
        if (!raw && atomic.Address is IRExpression.ConstantExpression c
            && c.RawValues.Length > 1 && c.RawValues[1] != 0u)
            return IRValueType.Unknown;
        return type;
    }

    // Scalarize before rendering. Rendering a full mixed float/int register
    // then taking .x may numerically convert unrelated lanes, and the SSA
    // versions of x and y need not match (actual voxelizer address r2.xyxx).
    private static IRExpression AtomicLane(IRExpression expression, int lane)
    {
        if (expression is IRExpression.ConstantExpression c && c.RawValues.Length > 0)
        {
            return new IRExpression.ConstantExpression
            {
                Kind = c.Kind,
                RawValues = [c.RawValues[Math.Min(lane, c.RawValues.Length - 1)]],
            };
        }
        if (expression is IRExpression.RegisterExpression read)
        {
            var r = read.Register;
            var components = ReadComponentIndices(r);
            if (components.Count == 0) return expression;
            var selected = new IRRegister
            {
                RegisterType = r.RegisterType, Type = r.Type, Index = r.Index,
                ComponentMode = Operand.OperandComponentMode.Select1,
                Component = (byte)components[Math.Min(lane, components.Count - 1)],
                Mask = (byte)(1 << components[Math.Min(lane, components.Count - 1)]),
                Modifier = r.Modifier, Precise = r.Precise, SymbolicName = r.SymbolicName,
            };
            selected.Indices.AddRange(r.Indices);
            Array.Copy(r.RelativeIndices, selected.RelativeIndices, r.RelativeIndices.Length);
            Array.Copy(r.SsaVersion, selected.SsaVersion, r.SsaVersion.Length);
            return new IRExpression.RegisterExpression { Register = selected };
        }
        return expression;
    }

    private static string AtomicWord(IRExpression expression, int lane, IRValueType type, PrintContext ctx)
    {
        var scalar = AtomicLane(expression, lane);
        string bits = IntBits(scalar, ctx);
        if (ReferenceEquals(scalar, expression) && ExpressionWidth(scalar, ctx) > 1)
            bits = $"({bits}).{ComponentLetters[lane]}";
        if (type == IRValueType.UInt) return bits;
        if (IntegerExpressionType(scalar, ctx) == IRValueType.Int && ExpressionWidth(scalar, ctx) == 1)
            return RenderExpression(scalar, ctx);
        return $"asint({bits})";
    }

    private static bool TryPrintScalarStructuredStore(StringBuilder sb, HlslMemoryStoreStatement store, string pad, PrintContext ctx)
    {
        var type = ScalarStructuredType(AtomicResource(store.Resource, ctx));
        if (type == IRValueType.Unknown) return false;
        // Only scalar stores with an already scalar index are handled here.
        // The old IR folds element + byte offset; don't guess a generic
        // arithmetic expression's numeric domain or a multi-word layout.
        if (store.Address is not (IRExpression.RegisterExpression or IRExpression.ConstantExpression)
            && IntegerExpressionType(store.Address, ctx) == IRValueType.Unknown) return false;
        sb.Append(pad).Append(RenderRegisterRead(store.Resource, ctx)).Append('[')
            .Append(AtomicWord(store.Address, 0, IRValueType.UInt, ctx)).Append("] = ")
            .Append(AtomicWord(store.Value, 0, type, ctx)).Append(";\n");
        return true;
    }

    private static void PrintAtomic(StringBuilder sb, IRStatement.IRAtomicOp atomic, string pad, PrintContext ctx)
    {
        IRValueType type = AtomicResultType(atomic, ctx);
        if (type == IRValueType.Unknown)
        {
            sb.Append(pad).Append("// TODO: unsupported atomic layout or operation — ").Append(atomic).Append('\n');
            return;
        }
        var resource = AtomicResource(atomic.Resource, ctx)!;
        bool raw = resource.TypeHint == "RWByteAddressBuffer";
        string name = BaseIdentifier(atomic.Resource, ctx);
        string intrinsic = AtomicIntrinsic(atomic.Operation)!;
        string address = AtomicWord(atomic.Address, 0, IRValueType.UInt, ctx);
        string value = AtomicWord(atomic.Value, 0, type, ctx);
        bool compare = atomic.Operation is IRStatement.AtomicOperation.CompareStore or IRStatement.AtomicOperation.CompareExchange;
        var args = new List<string> { raw ? address : $"{name}[{address}]" };
        if (compare) args.Add(AtomicWord(atomic.CompareValue!, 0, type, ctx));
        args.Add(value);
        IRRegister? dest = atomic.ResultDestination is { RegisterType: RegisterType.Temp } d ? d : null;
        // Raw UAV methods require an out param (except CompareStore). The
        // global Exchange/CompareExchange intrinsics also require one.
        bool needsOut = dest is not null ||
            (raw && atomic.Operation != IRStatement.AtomicOperation.CompareStore) ||
            atomic.Operation is IRStatement.AtomicOperation.Exchange or IRStatement.AtomicOperation.CompareExchange;
        string? temporary = null;
        if (needsOut)
        {
            temporary = $"_recoveryAtomicOld{++ctx.AtomicSequence}";
            sb.Append(pad).Append(TypeName(type, 1)).Append(' ').Append(temporary).Append(";\n");
            args.Add(temporary);
        }
        sb.Append(pad);
        if (raw) sb.Append(name).Append('.');
        sb.Append(intrinsic).Append('(').Append(string.Join(", ", args)).Append(");\n");
        if (dest is null) return;
        // Register the original value as an ordinary SSA definition. Use a
        // separately typed HLSL out variable so merged float-backed locals
        // receive a bit reinterpretation rather than a numeric conversion.
        int component = MaskIndices(dest.Mask)[0];
        string destName = ScalarIdentifier(dest, component, ctx);
        if (dest.SsaVersion[component] is int version)
            ctx.DeclaredViews[(LocationOf(dest, component), version)] = (destName, new List<int> { component });
        IRValueType targetType = ctx.IntegerLocals.GetValueOrDefault(destName);
        string result = targetType == type ? temporary! : targetType switch
        {
            IRValueType.UInt => $"asuint({temporary})",
            IRValueType.Int => $"asint({temporary})",
            _ => $"asfloat({temporary})",
        };
        sb.Append(pad);
        if (ctx.Declared.Add(destName)) sb.Append(LocalDeclType(destName, 1, ctx)).Append(' ');
        sb.Append(destName).Append(" = ").Append(result).Append(";\n");
    }
}
