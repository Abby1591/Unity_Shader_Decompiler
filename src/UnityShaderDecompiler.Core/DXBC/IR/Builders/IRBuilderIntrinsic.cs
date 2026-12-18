using UnityShaderDecompiler.Core.DXBC.Instructions;

namespace UnityShaderDecompiler.Core.DXBC.IR;

public partial class IRBuilder
{
    // ============================================================
    // Sincos
    // ============================================================

    private void BuildSincos(IRProgram program, Instruction instruction)
    {
        // Both outputs of one DXBC instruction consume the incoming value.
        // Building two ordinary assignments is incorrect when the first
        // destination aliases the source: SSA will rename the cosine's
        // argument to the newly written sine (Capsule VS92 / PS1268).
        // Build independent operand trees before recording either write.
        var sine = new IRExpression.IntrinsicExpression
        {
            Intrinsic = IRExpression.IRIntrinsic.Sin,
            FloatOperands = true,
            Arguments = { BuildExpression(instruction.Operands[2]) }
        };
        var cosine = new IRExpression.IntrinsicExpression
        {
            Intrinsic = IRExpression.IRIntrinsic.Cos,
            FloatOperands = true,
            Arguments = { BuildExpression(instruction.Operands[2]) }
        };

        Operand sineOperand = instruction.Operands[0];
        Operand cosineOperand = instruction.Operands[1];
        if (sineOperand.RegisterType == RegisterType.Null ||
            cosineOperand.RegisterType == RegisterType.Null)
        {
            // Preserve the single-result path and avoid unused expressions
            // entering SSA for a discarded output.
            EmitIfNotNull(program, sineOperand, sine);
            EmitIfNotNull(program, cosineOperand, cosine);
            return;
        }

        IRRegister sineDestination = BuildRegister(sineOperand);
        IRRegister cosineDestination = BuildRegister(cosineOperand);
        // AddAssignment previously registered the float result types. Keep
        // that bookkeeping for the parallel form, after reading the sources.
        sineDestination.Type = sine.Type;
        cosineDestination.Type = cosine.Type;
        SetRegisterType(sineDestination);
        SetRegisterType(cosineDestination);

        // IRSsaRenaming visits every Use before every Define of this node.
        // Both RHS trees therefore see the same pre-instruction SSA values,
        // including swizzles, partial writes and relative index expressions.
        EmitMulti(program, sineDestination, sine, cosineDestination, cosine);
    }
}
