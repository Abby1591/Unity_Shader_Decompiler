using UnityShaderDecompiler.Core.DXBC.Instructions;

namespace UnityShaderDecompiler.Tests;

public class RecoveryDeclarationTests
{
    [Theory]
    [InlineData(99u, Opcode.DclInputPSSGV)]
    [InlineData(100u, Opcode.DclInputPSSIV)]
    public void PixelSystemValueDeclaration_ConsumesSemanticAndKeepsSync(uint opcode, Opcode expected)
    {
        // ps_5_0, seven DWORDs. One four-DWORD declaration, then ret.
        uint[] tokens = [0x50, 7, (4u << 24) | opcode | (opcode == 100 ? 4u << 11 : 0u),
                         0x001010f2, 0, 1, 0x0100003e];
        byte[] bytes = new byte[tokens.Length * sizeof(uint)];
        Buffer.BlockCopy(tokens, 0, bytes, 0, bytes.Length);
        var parser = new ShdrParser();
        parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        Assert.Equal(2, parser.Instructions.Count);
        Assert.Equal(expected, parser.Instructions[0].Opcode);
        Assert.Equal(1u, Assert.Single(parser.Instructions[0].ExtraData));
        Assert.Equal(Opcode.Ret, parser.Instructions[1].Opcode);
    }
}
