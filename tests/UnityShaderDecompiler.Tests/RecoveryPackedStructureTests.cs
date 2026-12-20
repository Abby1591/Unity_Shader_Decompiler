using System.Text.Json;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryPackedStructureTests
{
    // Serialized layout from Druid Aurora PS592, parameter record 516.
    private static CbufferMetadata Layout(string name="UnityInstancing_Props", int secondOffset=4, int secondWidth=1,
        int stride=48, int firstWidth=1, int firstType=0, string stage="Fragment", int slot=6)
    {
        using var doc=JsonDocument.Parse(JsonSerializer.Serialize(new {
            constantBuffers=new[]{new {name,size=2*stride,variables=System.Array.Empty<object>(),structures=new[]{new {
                name="PropsArray",offset=0,arraySize=2,stride,variables=new[]{
                    new {name="_Glow_Speed",offset=0,columns=firstWidth,rows=1,serializedType=firstType,isMatrix=false,arraySize=0},
                    new {name="_Glow_Scale",offset=secondOffset,columns=secondWidth,rows=1,serializedType=0,isMatrix=false,arraySize=0},
                    new {name="_Glow_Color",offset=16,columns=4,rows=1,serializedType=0,isMatrix=false,arraySize=0},
                    new {name="_Glow_Intensity",offset=32,columns=1,rows=1,serializedType=0,isMatrix=false,arraySize=0}
                }
            }}}},constantBufferBindings=new[]{new {name,slot}}
        }));
        return Assert.Single(CbufferRecovery.Resolve(doc.RootElement, [], stage));
    }
    private static ShdrParser Declaration(int slot,int extent,bool dynamic)
    {
        // Actual PS592: 0x04000859, 0x00208e46, 6, 6.
        uint[] words=[0x00000040u,6u,dynamic?0x04000859u:0x04000059u,0x00208e46u,(uint)slot,(uint)extent];
        byte[] bytes=new byte[words.Length*4];
        for(int i=0;i<words.Length;i++)System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i*4),words[i]);
        var parser=new ShdrParser();parser.Parse(bytes);Assert.Empty(parser.Warnings);return parser;
    }
    private static CbufferMetadata Enable(CbufferMetadata raw,int extent=6,bool dynamic=true)
    {
        var layouts=new Dictionary<(string,int),List<CbufferMetadata>>{[(raw.Stage,592)]=[raw]};
        var decl=Declaration(raw.Slot,extent,dynamic);
        CbufferRecovery.EnableStaticStructureArrays(layouts,declaredDynamicSlots:(_,cb)=>CbufferRecovery.DeclaredDynamicStructureSlots(cb,decl.Instructions),instancingProgram:_=>true);
        return Assert.Single(layouts[(raw.Stage,592)]);
    }
    private static IRRegister Temp(uint index=0)
    {
        var r=new IRRegister{RegisterType=RegisterType.Temp,Index=index,ComponentMode=Operand.OperandComponentMode.Select1,Mask=1,Component=0};r.SsaVersion[0]=1;return r;
    }
    private static IRRegister Read(uint offset,byte swizzle=0xe4,bool relative=false,uint bank=6)
    {
        var r=new IRRegister{RegisterType=RegisterType.ConstantBuffer,Indices={bank,offset},ComponentMode=Operand.OperandComponentMode.Swizzle,Swizzle=swizzle};
        if(relative)r.RelativeIndices[1]=new E.RegisterExpression{Register=Temp()};return r;
    }
    private static IRRegister Scalar(uint offset,byte component=0,bool relative=false)
    {
        var r=Read(offset,relative:relative);r.ComponentMode=Operand.OperandComponentMode.Select1;r.Component=component;return r;
    }
    [Fact]
    public void MetadataKeepsPackedNamesAndPhysicalStride()
    {
        var raw=Layout();Assert.Empty(raw.Variables);
        var v=Assert.IsType<CbufferVariableMetadata>(raw.StaticStructureArray);var s=v.StructureArray!;
        Assert.Equal(96,v.SizeBytes);Assert.Equal(48,s.Stride);Assert.Equal(2,v.ArraySize);
        Assert.Equal(new[]{"_Glow_Speed","_Glow_Scale","_RecoveryPadding_8","_Glow_Color","_Glow_Intensity","_RecoveryPadding_36"},s.Fields);
        Assert.Equal(new[]{1,1,2,4,1,3},s.PackedWidths);
        Assert.Equal(new[]{"float","float","float2","float4","float","float3"},Enumerable.Range(0,6).Select(s.FieldTypeAt));
        var cb=Enable(raw);Assert.Equal(6,cb.VerifiedDynamicStructureSlots);Assert.False(cb.FlexibleInstanceStructure);Assert.Single(cb.Variables);
        // No buffer-name special case: an identical naturally packed layout is supported.
        Assert.NotNull(Layout(name:"AnotherPackedBuffer").StaticStructureArray);
    }
    [Theory]
    [InlineData(0,1,48,0)]
    [InlineData(8,1,48,0)]
    [InlineData(4,1,64,0)]
    [InlineData(4,1,48,1)]
    public void AmbiguousPackingOrNonfloatFieldsStayUnresolved(int secondOffset,int secondWidth,int stride,int firstType)
        =>Assert.Null(Layout(secondOffset:secondOffset,secondWidth:secondWidth,stride:stride,firstType:firstType).StaticStructureArray);
    [Fact]
    public void StaticReadsKeepFieldsAndPackingAcrossElements()
    {
        var cb=Enable(Layout());
        Assert.Equal("PropsArray[0]._Glow_Speed",HlslPrettyPrinter.ResolveCbufferRead(cb,Scalar(0)));
        Assert.Equal("PropsArray[0]._Glow_Scale",HlslPrettyPrinter.ResolveCbufferRead(cb,Scalar(0,1)));
        Assert.Equal("PropsArray[0]._RecoveryPadding_8.x",HlslPrettyPrinter.ResolveCbufferRead(cb,Scalar(0,2)));
        Assert.Equal("PropsArray[0]._Glow_Color.xxyz",HlslPrettyPrinter.ResolveCbufferRead(cb,Read(1,0x90)));
        Assert.Equal("PropsArray[1]._Glow_Color",HlslPrettyPrinter.ResolveCbufferRead(cb,Read(4)));
        Assert.Equal("PropsArray[1]._Glow_Intensity",HlslPrettyPrinter.ResolveCbufferRead(cb,Scalar(5)));
        Assert.Contains("float4(PropsArray[0]._Glow_Speed, PropsArray[0]._Glow_Scale,",HlslPrettyPrinter.ResolveCbufferRead(cb,Read(0))!);
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,Read(6)));
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,Read(1,bank:5)));
    }
    [Fact]
    public void DynamicReadsUseWrappedRawAddressAndDeclaredExtent()
    {
        var cb=Enable(Layout());
        string text=HlslPrettyPrinter.ResolveCbufferRead(cb,Scalar(2,relative:true),relativeIndex:"addr")!;
        Assert.Contains("((addr) + 2u)",text);Assert.Contains("< 6u",text);
        Assert.Contains("min(((addr) + 2u), 5u) / 3u",text);Assert.Contains("% 3u",text);
        Assert.Contains("._Glow_Speed",text);Assert.Contains("._Glow_Color.x",text);Assert.Contains("._Glow_Intensity",text);
        var color=HlslPrettyPrinter.ResolveCbufferRead(cb,Read(1,0x90,true),relativeIndex:"addr",view:IRValueType.UInt,renames:new Dictionary<string,string>{{"PropsArray","renamed"}})!;
        Assert.StartsWith("asuint(",color);Assert.Contains("._Glow_Color.xxyz",color);Assert.Contains("._RecoveryPadding_8.x",color);Assert.Contains("renamed[",color);Assert.DoesNotContain("PropsArray",color);
    }
    [Theory]
    [InlineData(6,false)]
    [InlineData(0,true)]
    [InlineData(7,true)]
    public void DynamicReadsRequireValidatedDeclaration(int extent,bool dynamic)
    {
        var cb=Enable(Layout(),extent,dynamic);Assert.Equal(0,cb.VerifiedDynamicStructureSlots);
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,Scalar(0,relative:true),relativeIndex:"addr"));
    }
    [Fact]
    public void ConflictingStageLayoutsAreNotMerged()
    {
        var a=Layout();var b=Layout(firstWidth:2,secondOffset:8,stage:"Vertex");
        Assert.NotNull(b.StaticStructureArray);
        var layouts=new Dictionary<(string,int),List<CbufferMetadata>>{[(a.Stage,592)]=[a],[(b.Stage,128)]=[b]};
        CbufferRecovery.EnableStaticStructureArrays(layouts,declaredDynamicSlots:(_,_)=>6,instancingProgram:_=>true);
        Assert.All(layouts.Values.SelectMany(x=>x),cb=>Assert.Empty(cb.Variables));
    }
    [Fact]
    public void ResourceCoverageAndHlslPrinterKeepExplicitPaddingAndNamedMembers()
    {
        var cb=Enable(Layout());var read=Scalar(2,relative:true);var dst=Temp(1);
        var source=new E.RegisterExpression{Register=new IRRegister{RegisterType=RegisterType.Input,Index=0,ComponentMode=Operand.OperandComponentMode.Select1}};
        var block=new IRBlock();block.Statements.Add(new IRStatement.IRAssignment{Destination=Temp(),Expression=source});
        block.Statements.Add(new IRStatement.IRAssignment{Destination=dst,Expression=new E.RegisterExpression{Register=read}});
        var resource=Assert.Single(HlslAstBuilder.BuildResources([new IRDeclaration.IRConstantBufferDeclaration{Slot=6}],blocks:[block],cbuffers:new(){[(6,"Fragment")]=cb},stage:"Fragment"));
        Assert.Equal(96u,Assert.Single(resource.Variables).Size);Assert.False(resource.RecoveryFallback);
        var shader=new HlslShaderNode{Name="Test/Packed"};var sub=new HlslSubShaderNode();shader.SubShaders.Add(sub);
        var fn=new HlslFunctionNode{Name="frag",Stage=HlslShaderStage.Fragment};fn.Statements.Statements.Add(new HlslAssignmentStatement{Destination=Temp(),Expression=source});
        fn.Statements.Statements.Add(new HlslAssignmentStatement{Destination=dst,Expression=new E.RegisterExpression{Register=read}});
        var pass=new HlslPassNode{FragmentFunction=fn};sub.Passes.Add(pass);pass.Cbuffers[(6,"Fragment")]=cb;pass.Resources.Add(resource);resource.RecoveryAutoBind=true;
        var text=HlslPrettyPrinter.Print(shader,fuseTemps:false);
        Assert.Contains("float _Glow_Speed;",text);Assert.Contains("float _Glow_Scale;",text);Assert.Contains("float2 _RecoveryPadding_8;",text);
        Assert.Contains("float4 _Glow_Color;",text);Assert.Contains("float3 _RecoveryPadding_36;",text);Assert.Contains("PropsArray[2]",text);
        Assert.DoesNotContain("WARNING: unresolved",text);Assert.DoesNotContain("cb6_values",text);
    }
}
