using UnityShaderDecompiler.Core.DXBC.Instructions;

namespace UnityShaderDecompiler.Core.DXBC.IR;

public partial class IRBuilder
{
    // ============================================================
    // Sincos
    // ============================================================

    private void BuildSincos(IRProgram program, Instruction instruction)
    {
        EmitIfNotNull(program, instruction.Operands[0], new IRExpression.IntrinsicExpression
        {
            Intrinsic = IRExpression.IRIntrinsic.Sin,
            FloatOperands = true,
            Arguments = { BuildExpression(instruction.Operands[2]) }
        });

        EmitIfNotNull(program, instruction.Operands[1], new IRExpression.IntrinsicExpression
        {
            Intrinsic = IRExpression.IRIntrinsic.Cos,
            FloatOperands = true,
            Arguments = { BuildExpression(instruction.Operands[2]) }
        });
    }
}