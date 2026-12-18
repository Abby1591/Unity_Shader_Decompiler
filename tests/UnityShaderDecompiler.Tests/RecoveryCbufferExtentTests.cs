using System.Text;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryCbufferExtentTests
{
    private static CbufferVariableMetadata Matrix(string name, int offset) => new()
    { Name = name, Offset = offset, SerializedType = 0, Dim = 4, RowCount = 4,
      IsMatrix = true, ArraySize = 2, FromBinaryRecord = true };
    private static CbufferVariableMetadata Camera(bool binary = true) => new()
    { Name = "unity_StereoWorldSpaceCameraPos", Offset = 1024, SerializedType = 0,
      Dim = 3, ArraySize = 2, FromBinaryRecord = binary };
    private static HlslCBufferVariable Member(CbufferVariableMetadata m) => new()
    { Name = m.Name, TypeName = m.TypeName, Offset = (uint)m.Offset, Size = (uint)m.SizeBytes,
      ArraySize = m.ArraySize > 0 ? m.ArraySize : null };

    private static (HlslPassNode Body, HlslResourceNode Buffer) Pair(string mode = "valid")
    {
        var body = new HlslPassNode();
        string name = mode == "other" ? "OtherBuffer" : "UnityStereoGlobals";
        var v = Matrix("unity_StereoMatrixV", 128);
        var vp = Matrix("unity_StereoMatrixVP", 384);
        var camera = Camera(mode != "borrowed");
        var p = Matrix("unity_StereoMatrixP", 0);
        List<CbufferVariableMetadata> vs = [v, vp, camera];
        List<CbufferVariableMetadata> ps = [p, v, vp];
        if (mode == "full") vs.Add(new CbufferVariableMetadata { Name = "ActualTail", Offset = 1056,
            SerializedType = 0, Dim = 4, ArraySize = 2, FromBinaryRecord = true });
        if (mode == "conflict") ps[1] = Matrix(v.Name, 256);
        if (mode == "overlap") ps.Add(Matrix("OtherMatrix", 128));
        if (mode == "collision") vs.Add(new CbufferVariableMetadata { Name = "_RecoveryExtent_UnityStereoGlobals",
            Offset = 768, SerializedType = 0, Dim = 4, FromBinaryRecord = true });
        int bytes = mode == "unaligned" ? 1087 : mode == "small" ? 1024 : 1088;
        body.ProgramConstantBuffers[("Vertex", 75)] = [new CbufferMetadata { Name = name, Stage = "Vertex",
            Slot = 2, LayoutBytes = bytes, Variables = vs }];
        if (mode != "missing") body.ProgramConstantBuffers[("Fragment", 195)] = [new CbufferMetadata { Name = name,
            Stage = "Fragment", Slot = 3, LayoutBytes = mode == "different" ? 1104 : bytes, Variables = ps }];
        var res = new HlslResourceNode { Name = name, Slot = 2, Kind = HlslResourceKind.ConstantBuffer,
            RecoveryAutoBind = mode != "legacy" };
        res.Variables.AddRange(vs.Concat(ps).GroupBy(m => m.Name).Select(g => Member(g.First())));
        body.Resources.Add(res);
        if (mode == "fallback") body.Resources.Add(new HlslResourceNode { Name = "_RecoveryMissing_Fragment_195_b3",
            Slot = 3, Kind = HlslResourceKind.ConstantBuffer, RecoveryFallback = true });
        return (body, res);
    }

    [Fact]
    public void ActualMilkTailRoundsFloat3ArrayToRegisterAndPreserves1088Bytes()
    {
        var (body, res) = Pair();
        Assert.Equal(28u, Assert.Single(res.Variables, v => v.Name == "unity_StereoWorldSpaceCameraPos").Size);
        var padding = Assert.IsType<HlslCBufferVariable>(HlslPrettyPrinter.StereoExtentPadding(body, res));
        Assert.Equal(1056u, padding.Offset);
        Assert.Equal(32u, padding.Size);
        Assert.Equal(2, padding.ArraySize);
        var text = new StringBuilder();
        HlslPrettyPrinter.PrintExactVariantResource(text, body, res, false);
        Assert.Contains("float3 unity_StereoWorldSpaceCameraPos[2] : packoffset(c64);", text.ToString());
        Assert.Contains("float4 _RecoveryExtent_UnityStereoGlobals[2] : packoffset(c66);", text.ToString());
        Assert.Equal(4, res.Variables.Count); // declaration only, not a new operand mapping
        Assert.DoesNotContain(res.Variables, v => v.Name == padding.Name);
    }

    [Theory]
    [InlineData("other")]
    [InlineData("legacy")]
    [InlineData("missing")]
    [InlineData("borrowed")]
    [InlineData("different")]
    [InlineData("unaligned")]
    [InlineData("small")]
    [InlineData("conflict")]
    [InlineData("overlap")]
    [InlineData("full")]
    [InlineData("collision")]
    [InlineData("fallback")]
    public void DoesNotPadUnknownConflictingOrAlreadyCompleteLayouts(string mode)
    {
        var (body, res) = Pair(mode);
        Assert.Null(HlslPrettyPrinter.StereoExtentPadding(body, res));
        var text = new StringBuilder();
        HlslPrettyPrinter.PrintExactVariantResource(text, body, res, false);
        Assert.DoesNotContain("Recovery 03C.3a:", text.ToString());
    }

    [Fact]
    public void PaddingIsNotEmittedIfMemberRenamingDropsADeclaration()
    {
        var (body, res) = Pair();
        var text = new StringBuilder();
        HlslPrettyPrinter.PrintExactVariantResource(text, body, res, false,
            new Dictionary<string, string> { ["unity_StereoMatrixP"] = "unity_StereoMatrixV" });
        Assert.DoesNotContain("Recovery 03C.3a:", text.ToString());
    }
}
