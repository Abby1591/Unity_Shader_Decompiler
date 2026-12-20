using System.Text.Json;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryCtiWindStructureTests
{
    private static CbufferMetadata Layout(string buffer="UnityInstancing_CTIProperties", string array="CTIPropertiesArray",
        string field="_Wind", int count=2, bool matrix=false, string stage="Vertex")
    {
        int stride=matrix ? 64 : 16;
        using var doc=JsonDocument.Parse(JsonSerializer.Serialize(new {
            constantBuffers=new[] { new { name=buffer, size=count*stride, variables=Array.Empty<object>(), structures=new[] { new {
                name=array, offset=0, arraySize=count, stride, variables=new[] { new {
                    name=field, offset=0, serializedType=0, rows=matrix ? 4 : 1, columns=4, isMatrix=matrix, arraySize=0
                } }
            } } } }, constantBufferBindings=new[] { new { name=buffer, slot=7 } }
        }));
        return Assert.Single(CbufferRecovery.Resolve(doc.RootElement, [], stage));
    }
    private static CbufferMetadata Enable(CbufferMetadata cb, int slots=2, bool dynamic=true, bool instancing=true)
    {
        // Real Leaves declaration uses cb7[2], dynamicIndexed.
        uint[] words=[0x00010050u,6u,dynamic?0x04000859u:0x04000059u,0x00208e46u,7u,(uint)slots];
        byte[] bytes=new byte[words.Length*4];
        for(int i=0;i<words.Length;i++) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i*4),words[i]);
        var parser=new ShdrParser();parser.Parse(bytes);Assert.Empty(parser.Warnings);
        var all=new Dictionary<(string,int),List<CbufferMetadata>>{[(cb.Stage,742)]=[cb]};
        CbufferRecovery.EnableStaticStructureArrays(all,declaredDynamicSlots:(_,b)=>CbufferRecovery.DeclaredDynamicStructureSlots(b,parser.Instructions),instancingProgram:_=>instancing);
        return Assert.Single(all[(cb.Stage,742)]);
    }
    private static IRRegister Read(uint offset=0,byte swizzle=0xe4)
    {
        var t=new IRRegister{RegisterType=RegisterType.Temp,Index=0,ComponentMode=Operand.OperandComponentMode.Select1,Mask=1,Component=0};t.SsaVersion[0]=1;
        var r=new IRRegister{RegisterType=RegisterType.ConstantBuffer,Indices={7u,offset},ComponentMode=Operand.OperandComponentMode.Swizzle,Swizzle=swizzle};
        r.RelativeIndices[1]=new E.RegisterExpression{Register=t};return r;
    }
    [Fact]
    public void CtiWindKeepsTwoElementAbiButNotAnIndexBound()
    {
        var raw=Layout();var cb=Enable(raw);
        Assert.True(cb.FlexibleInstanceStructure);Assert.Equal(2,cb.VerifiedDynamicStructureSlots);
        Assert.Equal(32,cb.LayoutBytes);var v=Assert.Single(cb.Variables);Assert.Equal(2,v.ArraySize);Assert.Equal(16,v.StructureArray!.Stride);
        Assert.Equal("CTIPropertiesArray[((addr) + 0u)]._Wind.wxyz",HlslPrettyPrinter.ResolveCbufferRead(cb,Read(swizzle:0x93),relativeIndex:"addr"));
        Assert.Empty(raw.Variables);Assert.False(raw.FlexibleInstanceStructure);
    }
    [Fact]
    public void CtiWindPreservesRawUnsignedAddressAndBitView()
    {
        var cb=Enable(Layout());
        Assert.Equal("asuint(renamed[((addr) + 1u)]._Wind.wxyz)",HlslPrettyPrinter.ResolveCbufferRead(cb,Read(1,0x93),relativeIndex:"addr",view:IRValueType.UInt,
            renames:new Dictionary<string,string>{{"CTIPropertiesArray","renamed"}}));
    }
    [Theory]
    [InlineData("UnityInstancing_Other","CTIPropertiesArray","_Wind",2,false,"Vertex",2,true,true)]
    [InlineData("UnityInstancing_CTIProperties","OtherArray","_Wind",2,false,"Vertex",2,true,true)]
    [InlineData("UnityInstancing_CTIProperties","CTIPropertiesArray","OtherField",2,false,"Vertex",2,true,true)]
    [InlineData("UnityInstancing_CTIProperties","CTIPropertiesArray","_Wind",3,false,"Vertex",2,true,true)]
    [InlineData("UnityInstancing_CTIProperties","CTIPropertiesArray","_Wind",2,true,"Vertex",2,true,true)]
    [InlineData("UnityInstancing_CTIProperties","CTIPropertiesArray","_Wind",2,false,"Vertex",2,true,false)]
    [InlineData("UnityInstancing_CTIProperties","CTIPropertiesArray","_Wind",2,false,"Vertex",2,false,true)]
    [InlineData("UnityInstancing_CTIProperties","CTIPropertiesArray","_Wind",2,false,"Vertex",1,true,true)]
    [InlineData("UnityInstancing_CTIProperties","CTIPropertiesArray","_Wind",2,false,"Vertex",3,true,true)]
    [InlineData("UnityInstancing_CTIProperties","CTIPropertiesArray","_Wind",2,false,"Fragment",2,true,true)]
    [InlineData("UnityInstancing_PlanarClipProps","PlanarClipPropsArray","_ClipPlane",2,false,"Vertex",2,true,true)]
    public void OtherLayoutsOrMissingWitnessStayBounded(string buffer,string array,string field,int count,bool matrix,string stage,int slots,bool dynamic,bool instancing)
    {
        var cb=Enable(Layout(buffer,array,field,count,matrix,stage),slots,dynamic,instancing);
        Assert.False(cb.FlexibleInstanceStructure);
        if(!matrix && dynamic && slots>0 && slots<=count)
            Assert.Contains("min(",HlslPrettyPrinter.ResolveCbufferRead(cb,Read(),relativeIndex:"addr")!);
    }
}
