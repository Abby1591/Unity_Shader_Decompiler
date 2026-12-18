using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.Hlsl.Ast;

namespace UnityShaderDecompiler.Tests;

public class RecoveryPackedCbufferTests
{
    private static CbufferMetadata PortalLayout() => new()
    {
        Name = "$Globals", Slot = 0, LayoutBytes = 192,
        Variables = [
            new CbufferVariableMetadata { Name="_PortalProbeBleedDistance", Offset=176, Dim=1 },
            new CbufferVariableMetadata { Name="_PortalLightFadeDistance", Offset=180, Dim=1 },
            new CbufferVariableMetadata { Name="_PortalIsExit", Offset=184, Dim=1 }
        ]
    };

    private static IRRegister Read(int slot, string swizzle)
    {
        byte bits = 0;
        for (int i=0; i<4; i++) bits |= (byte)("xyzw".IndexOf(swizzle[i]) << (2*i));
        return new IRRegister { RegisterType=RegisterType.ConstantBuffer, Indices={0,(uint)slot},
            ComponentMode=Operand.OperandComponentMode.Swizzle, Swizzle=bits };
    }

    [Theory]
    [InlineData("zyzz", "float4(_PortalIsExit, _PortalLightFadeDistance, _PortalIsExit, _PortalIsExit)")]
    [InlineData("xxxy", "float4(_PortalProbeBleedDistance, _PortalProbeBleedDistance, _PortalProbeBleedDistance, _PortalLightFadeDistance)")]
    public void ActualHeatStandardPackedReads(string swizzle, string expected)
    {
        Assert.Equal(expected, HlslPrettyPrinter.ResolveCbufferRead(PortalLayout(), Read(11, swizzle)));
    }

    [Fact]
    public void MixedScalarVectorAndMaskKeepLaneOrder()
    {
        var cb = new CbufferMetadata { Name="Mixed", Slot=0, Variables=[
            new CbufferVariableMetadata { Name="_Scalar", Offset=0, Dim=1 },
            new CbufferVariableMetadata { Name="_Pair", Offset=4, Dim=2 },
            new CbufferVariableMetadata { Name="_Last", Offset=12, Dim=1 }
        ] };
        Assert.Equal("float4(_Last, _Pair.y, _Scalar, _Pair.x)", HlslPrettyPrinter.ResolveCbufferRead(cb, Read(0,"wzxy")));
        var reg = Read(0,"xyzw");
        reg.ComponentMode = Operand.OperandComponentMode.Mask; reg.Mask=0x5;
        Assert.Equal("float2(_Scalar, _Pair.y)", HlslPrettyPrinter.ResolveCbufferRead(cb,reg));
        reg.Mask=0xd;
        Assert.Equal("float3(_Scalar, _Pair.y, _Last)", HlslPrettyPrinter.ResolveCbufferRead(cb,reg));
        reg.Mask=0x6;
        Assert.Equal("_Pair", HlslPrettyPrinter.ResolveCbufferRead(cb,reg));
    }

    [Fact]
    public void MissingPaddingAndRelativeIndicesStillFail()
    {
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(PortalLayout(), Read(11,"xyzw")));
        var array = new CbufferMetadata { Name="Array", Slot=0, Variables=[
            new CbufferVariableMetadata { Name="_Array", Offset=0, Dim=1, ArraySize=3 }
        ] };
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(array, Read(1,"xxxy")));
        var reg=Read(11,"zyzz");
        reg.RelativeIndices[1]=new IRExpression.ConstantExpression { RawValues=[1u] };
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(PortalLayout(),reg));
    }

    [Fact]
    public void AmbiguousLaneIsNotGuessed()
    {
        var cb=PortalLayout();
        cb.Variables.Add(new CbufferVariableMetadata { Name="_Overlap", Offset=176, Dim=1 });
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,Read(11,"xxxy")));
    }

    [Fact]
    public void RenameAppliesToEachMemberButNotToSemanticNaming()
    {
        var cb=PortalLayout();
        var reg=Read(11,"zyzz");
        Assert.Equal("float4(exitFlag, _PortalLightFadeDistance, exitFlag, exitFlag)",
            HlslPrettyPrinter.ResolveCbufferRead(cb,reg,renames:new Dictionary<string,string>{{"_PortalIsExit","exitFlag"}}));
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,reg,allowComposite:false));
        reg.ComponentMode=Operand.OperandComponentMode.Select1; reg.Component=2;
        Assert.Equal("_PortalIsExit", HlslPrettyPrinter.ResolveCbufferRead(cb,reg,allowComposite:false));
    }
}
