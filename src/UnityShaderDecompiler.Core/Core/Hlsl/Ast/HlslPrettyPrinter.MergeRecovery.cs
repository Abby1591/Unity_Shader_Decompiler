using UnityShaderDecompiler.Core.Analysis;
using UnityShaderDecompiler.Core.DXBC.Chunks;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using Op = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.IRIntrinsic;
using Key = (UnityShaderDecompiler.Core.Analysis.IRStorageLocation Location, int Version);

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

public static partial class HlslPrettyPrinter
{
    // IRLeaveSsa represents a phi by multiple writes to the same SSA name.
    // Recover only complete, consistent write groups and only when every
    // observed read has an explicit bit interpretation. Unknown consumers
    // (legacy float arithmetic, stores, indirect addressing etc.) veto the
    // promotion. No heuristic based on the magnitude of an immediate.
    private sealed class MergeUse
    {
        public bool Unsafe;
        public bool Signed;
        public bool Unsigned;
    }

    private static bool HasRawWordSyntax(E e) => e switch
    {
        E.ConstantExpression c => c.Kind != E.ConstantExpression.ConstantKind.Double && c.RawValues.Length != 0,
        E.RegisterExpression { Register.RegisterType: RegisterType.ImmediateConstantBuffer } => true,
        E.SwizzleExpression s => HasRawWordSyntax(s.Value),
        E.IntrinsicExpression { Intrinsic: Op.SelectWord } => true,
        _ => false,
    };

    private static bool IsRetypableMergeWord(E e, PrintContext ctx) => e switch
    {
        E.ConstantExpression c => c.Kind != E.ConstantExpression.ConstantKind.Double && c.RawValues.Length != 0,
        E.SwizzleExpression s => IsRetypableMergeWord(s.Value, ctx),
        E.IntrinsicExpression { Intrinsic: Op.SelectWord } s when s.Arguments.Count == 3 =>
            IsRetypableMergeWord(s.Arguments[1], ctx) && IsRetypableMergeWord(s.Arguments[2], ctx),
        _ => IntegerExpressionType(e, ctx) is IRValueType.Int or IRValueType.UInt,
    };

    private static void RecoverIntegerMerges(HlslBlockStatement block, PrintContext ctx,
        List<IntegerWrite> candidates, Dictionary<Key, int> counts, Dictionary<string, int> names)
    {
        var groups = candidates.GroupBy(c => c.Name).Where(g =>
        {
            var first = g.First();
            int n = names[g.Key];
            return n > 1 && g.Count() == n && first.Keys.All(k => counts[k] == n)
                && g.All(w => w.Keys.SequenceEqual(first.Keys) && IsRetypableMergeWord(w.Value, ctx));
        }).ToList();
        if (groups.Count == 0) return;

        var owners = new Dictionary<Key, MergeUse>();
        var states = new Dictionary<string, MergeUse>();
        foreach (var group in groups)
        {
            var state = new MergeUse();
            states.Add(group.Key, state);
            foreach (var key in group.First().Keys) owners.Add(key, state);
        }

        void Read(IRRegister r, IRValueType domain)
        {
            if (r.RegisterType != RegisterType.Temp) return;
            var lanes = ActiveComponents(r);
            var laneOwners = lanes.Select(c => r.SsaVersion[c] is int v &&
                owners.TryGetValue((LocationOf(r, c), v), out var state) ? state : null).ToList();
            foreach (var state in laneOwners.OfType<MergeUse>().Distinct())
            {
                // Mixed views go through a legacy float constructor; do not
                // introduce a new integer there until that path is recovered.
                if (domain == IRValueType.Unknown || r.Modifier != ShdrParser.OperandModifier.None
                    || r.RelativeIndices.Any(i => i is not null) || laneOwners.Any(s => s != state))
                    state.Unsafe = true;
                else if (domain == IRValueType.Int) state.Signed = true;
                else if (domain == IRValueType.UInt) state.Unsigned = true;
            }
        }
        void BlockReads(IEnumerable<IRRegister> regs)
        {
            foreach (var r in regs) Read(r, IRValueType.Unknown);
        }
        void Scan(E? e, IRValueType domain = IRValueType.Unknown)
        {
            switch (e)
            {
                case null: return;
                case E.RegisterExpression r:
                    Read(r.Register, domain); BlockReads(r.Register.IndexRegisterUses()); return;
                case E.ConstantExpression: return;
                case E.SwizzleExpression s:
                    Scan(s.Value, domain); return;
                case E.IntrinsicExpression i:
                {
                    var d = i.Intrinsic switch
                    {
                        Op.IAddBits or Op.ISubBits or Op.IMulBits or Op.IMadBits or Op.IMinBits or Op.IMaxBits
                            or Op.INegBits or Op.SignedToFloat or Op.AsInt or Op.SignedEqualMask
                            or Op.SignedNotEqualMask or Op.SignedGreaterEqualMask or Op.SignedLessThanMask => IRValueType.Int,
                        Op.UMulBits or Op.UMadBits or Op.UMinBits or Op.UMaxBits or Op.UNegBits
                            or Op.UnsignedToFloat or Op.AsUInt or Op.TestWordZero or Op.TestWordNonZero
                            or Op.UnsignedGreaterEqualMask or Op.UnsignedLessThanMask => IRValueType.UInt,
                        Op.FloatNegBits or Op.FloatAbsBits or Op.FloatToSigned or Op.FloatToUnsigned
                            or Op.AsFloat or Op.FloatEqualMask or Op.FloatNotEqualMask
                            or Op.FloatGreaterEqualMask or Op.FloatLessThanMask => IRValueType.Float,
                        _ => IRValueType.Unknown,
                    };
                    if (i.Intrinsic == Op.SelectWord && i.Arguments.Count == 3)
                    {
                        Scan(i.Arguments[0], i.Arguments[0].Type == IRValueType.Bool ? IRValueType.Unknown : IRValueType.UInt);
                        // A requested integer view is propagated to both arms
                        // by RenderNumericBitView, not by normal float rendering.
                        var arm = domain is IRValueType.Int or IRValueType.UInt ? domain : IRValueType.Unknown;
                        Scan(i.Arguments[1], arm); Scan(i.Arguments[2], arm); return;
                    }
                    foreach (var arg in i.Arguments) Scan(arg, d);
                    return;
                }
                case E.BinaryExpression b:
                    if (IsBitwise(b.Operation) || b.Operation is E.BinaryOperation.UnsignedDivide or E.BinaryOperation.Modulo)
                    {
                        Scan(b.Left, b.Operation == E.BinaryOperation.SignedRightShift ? IRValueType.Int : IRValueType.UInt);
                        Scan(b.Right, IRValueType.UInt);
                    }
                    else { Scan(b.Left); Scan(b.Right); }
                    return;
                case E.UnaryExpression u:
                    Scan(u.Operand, u.Operation == E.UnaryExpression.UnaryOperation.BitwiseNot ? IRValueType.UInt : IRValueType.Unknown); return;
                case E.ConditionalExpression c:
                    Scan(c.Condition); Scan(c.TrueExpression); Scan(c.FalseExpression); return;
                default:
                    BlockReads(e.CollectRegisterUses()); return;
            }
        }
        void Visit(HlslBlockStatement b)
        {
            foreach (var node in b.Statements)
            {
                switch (node)
                {
                    case HlslAssignmentStatement a:
                        BlockReads(a.Destination.IndexRegisterUses()); Scan(a.Expression); break;
                    case HlslMultiAssignmentStatement m:
                        foreach (var d in m.Destinations) if (d is not null) BlockReads(d.IndexRegisterUses());
                        foreach (var e in m.Expressions) Scan(e); break;
                    case HlslIfStatement i:
                        Scan(i.Condition); Visit(i.Then); if (i.Else is not null) Visit(i.Else); break;
                    case HlslLoopStatement l: Visit(l.Body); break;
                    case HlslSwitchStatement s:
                        Scan(s.Selector, IRValueType.Int);
                        foreach (var c in s.Cases) { Scan(c.Value); Visit(c.Body); } break;
                    case HlslBreakStatement x: Scan(x.Condition); break;
                    case HlslContinueStatement x: Scan(x.Condition); break;
                    case HlslReturnStatement x: Scan(x.Condition); break;
                    case HlslDiscardStatement x: Scan(x.Condition); break;
                    case HlslMemoryStoreStatement m:
                        BlockReads(m.Resource.IndexRegisterUses()); Scan(m.Address); Scan(m.Value); break;
                    case HlslRawStatement raw:
                        BlockReads(raw.Source.Uses);
                        BlockReads(raw.Source.Defines); // unknown writes cannot be safely retyped
                        break;
                }
            }
        }
        Visit(block);
        foreach (var group in groups)
        {
            var state = states[group.Key];
            if (state.Unsafe || (!state.Signed && !state.Unsigned)) continue;
            var type = state.Signed ? IRValueType.Int : IRValueType.UInt;
            ctx.IntegerLocals[group.Key] = type;
            ctx.RecoveredMergeLocals.Add(group.Key);
            foreach (var key in group.First().Keys) ctx.IntegerLanes[key] = type;
        }
    }
}
