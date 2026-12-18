using UnityShaderDecompiler.Core.DXBC;
using UnityShaderDecompiler.Core.DXBC.Extraction;
using UnityShaderDecompiler.Core.DXBC.Instructions;

namespace UnityShaderDecompiler.Tests;

public class RecoveryInventoryDxbcTests
{
    private static byte[] Tokens(params uint[] tokens)
    {
        var bytes = new byte[tokens.Length * 4];
        Buffer.BlockCopy(tokens, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    [Fact]
    public void InventoryPreservesHeaderAndWarningsWithoutInstructionObjects()
    {
        byte[] code = Tokens(0x00010050, 9,
            0x00000035, 4, 0x12345678, 0x87654321, // customdata
            0x8200003a, 0, // nop with one extended opcode token
            0x0100003e); // ret
        var full = new ShdrParser();
        var light = new ShdrParser();
        full.Parse(code);
        light.ParseInventory(code);
        Assert.Equal(full.VersionToken, light.VersionToken);
        Assert.Equal(full.DeclaredDwordCount, light.DeclaredDwordCount);
        Assert.Equal(full.ShaderModel, light.ShaderModel);
        Assert.Equal(full.Warnings, light.Warnings);
        Assert.Equal(3, full.InstructionCount);
        Assert.Empty(light.Instructions);
    }

    [Fact]
    public void InventoryReportsUnknownOpcodeAndDeclaredSizeMismatch()
    {
        byte[] code = Tokens(0x00010050, 4, 0x010007ff);
        var full = new ShdrParser();
        var light = new ShdrParser();
        full.Parse(code);
        light.ParseInventory(code);
        Assert.Equal(full.Warnings, light.Warnings);
        Assert.Equal(2, light.Warnings.Count);
        Assert.Empty(light.Instructions);
    }

    [Theory]
    [InlineData(0)] // zero normal length
    [InlineData(1)] // normal instruction beyond end
    [InlineData(2)] // missing custom length
    [InlineData(3)] // invalid custom length
    [InlineData(4)] // custom data beyond end
    [InlineData(5)] // extended opcode chain beyond instruction
    [InlineData(6)] // declared shader length below header
    public void InventoryRejectsMalformedFraming(int kind)
    {
        var code = kind switch
        {
            0 => Tokens(0x00010050, 3, 0x0000003e),
            1 => Tokens(0x00010050, 3, 0x0200003e),
            2 => Tokens(0x00010050, 3, 0x00000035),
            3 => Tokens(0x00010050, 4, 0x00000035, 1),
            4 => Tokens(0x00010050, 4, 0x00000035, 5),
            5 => Tokens(0x00010050, 4, 0x8200003a, 0x80000000),
            _ => Tokens(0x00010050, 1)
        };
        Assert.Throws<InvalidDataException>(() => new ShdrParser().ParseInventory(code));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClassifierReturnsValidatedContainerForReuse(bool inventory)
    {
        byte[] dxbc = SpecBlobs.DxbcWithChunk("SHDR", Tokens(0x00010050, 3, 0x0100003e));
        byte[] data = SpecBlobs.NonComputeBlob(0, 0, 0, 0, dxbc);
        var blob = UnityShaderBlob.ParseForDecompiler(data, "test", inventory, out var parsed);
        Assert.Equal(dxbc, blob.Dxbc);
        Assert.NotNull(parsed);
        Assert.Equal("vs_5_0", parsed!.Shader!.ShaderModel);
        Assert.Equal(inventory ? 0 : 1, parsed.Shader.InstructionCount);
        Assert.Single(parsed.Chunks);
    }

    [Fact]
    public void InvalidContainerTableRejectedBeforeAllocation()
    {
        var bytes = SpecBlobs.MinimalDxbc();
        BitConverter.GetBytes(uint.MaxValue).CopyTo(bytes, 28);
        Assert.Throws<InvalidDataException>(() => new DxbcFile().Load(bytes, inventoryOnly: true));
    }
}
