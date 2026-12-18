using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;

namespace UnityShaderDecompiler.Tests;

public class RecoveryHullDeclarationTests
{
    [Fact]
    public void HsDeclsIsDecodedWithoutCreatingAnExecutableStatement()
    {
        // hs_5_0, hs_decls, hs_control_point_phase, ret.
        uint[] tokens = [0x00030050, 5, 0x01000071, 0x01000072, 0x0100003e];
        byte[] bytes = new byte[tokens.Length * sizeof(uint)];
        Buffer.BlockCopy(tokens, 0, bytes, 0, bytes.Length);
        var parser = new ShdrParser();
        parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        Assert.Equal(3, parser.Instructions.Count);
        Assert.Equal(Opcode.HSDecls, parser.Instructions[0].Opcode);
        Assert.Empty(parser.Instructions[0].Operands);
        Assert.Equal(Opcode.HSControlPointPhase, parser.Instructions[1].Opcode);
        Assert.Equal(Opcode.Ret, parser.Instructions[2].Opcode);
        var program = new IRBuilder().Build(parser, true);
        Assert.Equal(2, program.Statements.Count);
        Assert.Equal(IRStatement.HullShaderPhaseKind.ControlPoint,
            Assert.IsType<IRStatement.IRPhase>(program.Statements[0]).Kind);
    }
}
