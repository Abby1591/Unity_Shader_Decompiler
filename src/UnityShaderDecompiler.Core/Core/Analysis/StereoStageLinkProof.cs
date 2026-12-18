using UnityShaderDecompiler.Core.DXBC;
using UnityShaderDecompiler.Core.DXBC.Chunks;
using UnityShaderDecompiler.Core.DXBC.Instructions;

namespace UnityShaderDecompiler.Core.Analysis;

// A deliberately narrow inter-stage proof. The array-index system value
// is not inherently binary. Only a verified, exact VS/PS pair may import
// a domain established from the original producer instructions.
internal static class StereoStageLinkProof
{
    internal static Dictionary<IRStorageLocation, uint[]> Prove(DxbcFile vertex, DxbcFile fragment)
    {
        var vs = vertex.Shader; var ps = fragment.Shader;
        if (vs is null || ps is null || vs.ProgramType != ShaderProgramType.Vertex ||
            ps.ProgramType != ShaderProgramType.Pixel || vs.Warnings.Count != 0 || ps.Warnings.Count != 0 ||
            vertex.OutputSignature is not { Warnings.Count: 0 } output ||
            fragment.InputSignature is not { Warnings.Count: 0 } input)
            return new();
        return Prove(vs.Instructions, output.Elements, ps.Instructions, input.Elements);
    }

    internal static Dictionary<IRStorageLocation, uint[]> Prove(
        IReadOnlyList<Instruction> vs, IReadOnlyList<SignatureElement> outputs,
        IReadOnlyList<Instruction> ps, IReadOnlyList<SignatureElement> inputs)
    {
        var output = UniqueArrayIndex(outputs, false);
        var input = UniqueArrayIndex(inputs, true);
        if (output is null || input is null || output.SemanticIndex != input.SemanticIndex ||
            !HasDeclaration(vs, output, RegisterType.Output, Opcode.DclOutputSIV) ||
            !HasDeclaration(ps, input, RegisterType.Input, Opcode.DclInputPSSIV)) return new();
        var domain = ProveProducer(vs, output.Register);
        if (domain is null) return new();
        return new() { [new IRStorageLocation(RegisterType.Input, input.Register, 0, false, 'x')] = domain };
    }

    private static SignatureElement? UniqueArrayIndex(IReadOnlyList<SignatureElement> sig, bool input)
    {
        var candidates = sig.Where(s => s.SystemValue == 4 ||
            s.SemanticName.Equals("SV_RenderTargetArrayIndex", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length != 1) return null;
        var e = candidates[0];
        if (!e.SemanticName.Equals("SV_RenderTargetArrayIndex", StringComparison.OrdinalIgnoreCase) ||
            e.SystemValue != 4 || e.ComponentType != 1 || e.Mask != 1 || e.SemanticIndex != 0 || e.Stream != 0 ||
            (input ? (e.ReadWriteMask & 1) == 0 : (e.ReadWriteMask & 1) != 0) ||
            sig.Any(s => !ReferenceEquals(s,e) && s.Register == e.Register && (s.Mask & 1) != 0)) return null;
        return e;
    }

    private static bool StaticRegister(Operand o) => o.IndexCount == 1 && o.Indices.Count == 1 &&
        o.IndexRepresentation[0] == Operand.OperandIndexRepresentation.Immediate32 &&
        o.RegisterIndex == o.Indices[0] && !o.IsExtended &&
        o.RelativeOperands.All(r => r is null) && o.Modifier == ShdrParser.OperandModifier.None;

    private static bool HasDeclaration(IReadOnlyList<Instruction> list, SignatureElement e, RegisterType type, Opcode opcode)
    {
        // Reject multiple declarations covering the linked lane, even when
        // only one carries the expected system-value tag.
        var matches = list.Where(i => i.Name.StartsWith("dcl_", StringComparison.Ordinal) &&
            i.Operands.Count > 0 && i.Operands[0].RegisterType == type &&
            i.Operands[0].RegisterIndex == e.Register && (i.Operands[0].Mask & 1) != 0).ToArray();
        return matches.Length == 1 && matches[0].Opcode == opcode &&
            StaticRegister(matches[0].Operands[0]) &&
            matches[0].Operands[0].ComponentMode == Operand.OperandComponentMode.Mask && matches[0].Operands[0].Mask == 1 &&
            matches[0].ExtraData.Count == 1 && matches[0].ExtraData[0] == 4 &&
            (type != RegisterType.Input || matches[0].Interpolation == InterpolationMode.Constant);
    }

    // Only the original Milk VS instruction subset is supported here.
    // Unknown opcodes, loops, calls, alternate returns, dynamic writes,
    // conditional output writes or repeated output writes refuse the proof.
    private static bool IsDeclaration(Opcode op) => op is Opcode.DclGlobalFlags or Opcode.DclConstantBuffer or
        Opcode.DclResourceStructured or Opcode.DclInputSVG or Opcode.DclInput or Opcode.DclOutputSIV or
        Opcode.DclOutput or Opcode.DclTemps;
    private static bool IsSingleDestination(Opcode op) => op is Opcode.Add or Opcode.And or Opcode.Mad or
        Opcode.Mul or Opcode.Mov or Opcode.MovC or Opcode.LdStructured or Opcode.Utof or Opcode.Dp3 or
        Opcode.Bfi or Opcode.Ushr or Opcode.Max or Opcode.GE or Opcode.Rsq or Opcode.Lt or Opcode.IAdd or Opcode.Ishl;

    private static uint[]? ProveProducer(IReadOnlyList<Instruction> list, uint outputRegister)
    {
        var state = new Dictionary<(uint, int), uint[]>();
        var branches = new Stack<bool>();
        uint[]? result = null;
        bool written = false, returned = false, started = false;
        uint[]? Read(Operand o, int lane)
        {
            if (o.IsExtended || o.Modifier != ShdrParser.OperandModifier.None) return null;
            if (o.RegisterType == RegisterType.Immediate32 && o.Immediate32Values is { Length: 1 } immediate)
                return immediate[0] <= 1 ? immediate : null;
            if (o.RegisterType != RegisterType.Temp || !StaticRegister(o)) return null;
            int c = o.ComponentMode switch
            {
                Operand.OperandComponentMode.Select1 => o.Component,
                Operand.OperandComponentMode.Swizzle => (o.Swizzle >> (lane * 2)) & 3,
                _ => -1,
            };
            return state.GetValueOrDefault((o.RegisterIndex,c));
        }
        bool One(Operand o) => o.RegisterType == RegisterType.Immediate32 && !o.IsExtended &&
            o.Modifier == ShdrParser.OperandModifier.None && o.Immediate32Values is [1u];
        foreach (var inst in list)
        {
            if (returned) return null;
            if (IsDeclaration(inst.Opcode)) { if (started) return null; continue; }
            started = true;
            switch (inst.Opcode)
            {
                case Opcode.If: branches.Push(false); continue;
                case Opcode.Else:
                    if (branches.Count == 0 || branches.Pop()) return null;
                    branches.Push(true); continue;
                case Opcode.EndIf:
                    if (branches.Count == 0) return null;
                    branches.Pop(); continue;
                case Opcode.Ret:
                    if (branches.Count != 0 || !written) return null;
                    returned = true; continue;
            }
            if (!IsSingleDestination(inst.Opcode) || inst.Operands.Count == 0) return null;
            var dest = inst.Operands[0];
            if (dest.RegisterType is not (RegisterType.Temp or RegisterType.Output) || !StaticRegister(dest) ||
                dest.ComponentMode != Operand.OperandComponentMode.Mask || dest.Mask == 0 || dest.Mask > 15)
                return null;
            // Every write kills the old proof. Only unconditional scalar
            // mov and AND with literal 1 produce a new finite domain.
            uint[]? value = null;
            int lane = dest.Mask switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => -1 };
            if (branches.Count == 0 && lane >= 0 && !inst.Saturate && !inst.HasExtendedOpcode)
            {
                if (inst.Opcode == Opcode.Mov && inst.Operands.Count == 2)
                    value = Read(inst.Operands[1],lane);
                else if (inst.Opcode == Opcode.And && inst.Operands.Count == 3 &&
                    (One(inst.Operands[1]) || One(inst.Operands[2]))) value = [0u,1u];
            }
            if (dest.RegisterType == RegisterType.Output)
            {
                if (dest.RegisterIndex == outputRegister && (dest.Mask & 1) != 0)
                {
                    if (written || dest.Mask != 1 || value is null) return null;
                    written = true; result = value;
                }
                continue;
            }
            for (int c=0;c<4;c++) if ((dest.Mask & (1 << c)) != 0) state.Remove((dest.RegisterIndex,c));
            if (value is not null) state[(dest.RegisterIndex,lane)] = value;
        }
        return returned ? result : null;
    }
}
