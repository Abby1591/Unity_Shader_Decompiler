using System.Text.Json;
using UnityShaderDecompiler.Core.Analysis;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryMixedLodStructureTests
{
    private static CbufferMetadata Layout(int slot=5, string stage="Vertex", string name="UnityInstancing_PerDraw0", int width=2, int offset=64, int stride=80)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new {
            constantBuffers = new[] { new { name, size=2*stride, variables=System.Array.Empty<object>(), structures=new[] { new {
                name="unity_Builtins0Array", offset=0, arraySize=2, stride,
                // Serialized order in the real Leaves record is LOD first.
                variables=new[] {
                    new {name="unity_LODFadeArray", offset, serializedType=0, rows=1, columns=width, isMatrix=false, arraySize=0},
                    new {name="unity_ObjectToWorldArray", offset=0, serializedType=0, rows=4, columns=4, isMatrix=true, arraySize=0}
                }
            } } } }, constantBufferBindings=new[] { new { name, slot } }
        }));
        return Assert.Single(CbufferRecovery.Resolve(doc.RootElement, [], stage));
    }
    private static ShdrParser Declaration(int slot, int extent, bool dynamic)
    {
        uint[] words=[0x00010050u,6u,dynamic?0x04000859u:0x04000059u,0x00208e46u,(uint)slot,(uint)extent];
        byte[] bytes=new byte[words.Length*4];
        for(int i=0;i<words.Length;i++) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i*4),words[i]);
        var p=new ShdrParser();p.Parse(bytes);Assert.Empty(p.Warnings);return p;
    }
    private static CbufferMetadata Enable(CbufferMetadata raw, int extent=10, bool dynamic=true, bool instancing=true)
    {
        var all=new Dictionary<(string,int),List<CbufferMetadata>>{[(raw.Stage,0)]=[raw]};
        var decl=Declaration(raw.Slot,extent,dynamic);
        CbufferRecovery.EnableStaticStructureArrays(all,declaredDynamicSlots:(_,cb)=>CbufferRecovery.DeclaredDynamicStructureSlots(cb,decl.Instructions),instancingProgram:_=>instancing);
        return Assert.Single(all[(raw.Stage,0)]);
    }
    private static IRRegister Temp(uint index=0)
    {
        var r=new IRRegister{RegisterType=RegisterType.Temp,Index=index,ComponentMode=Operand.OperandComponentMode.Select1,Mask=1,Component=0};r.SsaVersion[0]=1;return r;
    }
    private static IRRegister Read(uint bank,uint offset,byte swizzle=0xe4,bool relative=true)
    {
        var r=new IRRegister{RegisterType=RegisterType.ConstantBuffer,Indices={bank,offset},ComponentMode=Operand.OperandComponentMode.Swizzle,Swizzle=swizzle};
        if(relative)r.RelativeIndices[1]=new E.RegisterExpression{Register=Temp()};return r;
    }
    private static IRRegister Scalar(uint bank,uint offset,byte component,bool relative=true)
    {
        var r=Read(bank,offset,relative:relative);r.ComponentMode=Operand.OperandComponentMode.Select1;r.Component=component;return r;
    }
    [Fact]
    public void MetadataKeepsMatrixFloat2AndImplicitPadding()
    {
        var cb=Layout();var v=Assert.IsType<CbufferVariableMetadata>(cb.StaticStructureArray);var s=v.StructureArray!;
        Assert.True(s.LodFadeTail);Assert.Equal(160,v.SizeBytes);Assert.Equal(80,s.Stride);Assert.Equal(2,v.ArraySize);
        Assert.Equal(new[]{"unity_ObjectToWorldArray","unity_LODFadeArray"},s.Fields);
        Assert.True(s.MatrixAt(0));Assert.False(s.MatrixAt(1));Assert.Equal("float4x4",s.FieldTypeAt(0));Assert.Equal("float2",s.FieldTypeAt(1));
    }
    [Theory]
    [InlineData("OtherBuffer",2,64,80)]
    [InlineData("UnityInstancing_PerDraw0",3,64,80)]
    [InlineData("UnityInstancing_PerDraw0",2,60,80)]
    [InlineData("UnityInstancing_PerDraw0",2,64,96)]
    public void UnknownMixedSchemasRemainUnsupported(string name,int width,int offset,int stride)
        => Assert.Null(Layout(name:name,width:width,offset:offset,stride:stride).StaticStructureArray);
    [Theory]
    [InlineData(10,true,false)]
    [InlineData(10,false,true)]
    [InlineData(11,true,true)]
    public void MixedRequiresInstancingAndDynamicExtent(int extent,bool dynamic,bool instancing)
    {
        var cb=Enable(Layout(),extent,dynamic,instancing);Assert.Empty(cb.Variables);Assert.False(cb.FlexibleInstanceStructure);
    }
    // Real declaration bank numbers from Leaves smoke VS742/PS4718,
    // VS12140/PS13019, VS13751/PS13803. Each has ten dynamic slots.
    [Theory]
    [InlineData(5,"Vertex")]
    [InlineData(6,"Fragment")]
    [InlineData(3,"Fragment")]
    [InlineData(6,"Vertex")]
    [InlineData(2,"Fragment")]
    public void ActualDynamicDeclarationsPermitFlexibleMixedLayout(int bank,string stage)
    {
        var cb=Enable(Layout(bank,stage));Assert.True(cb.FlexibleInstanceStructure);Assert.Equal(10,cb.VerifiedDynamicStructureSlots);Assert.Single(cb.Variables);
    }
    [Fact]
    public void BothStagesMustProveMixedLayout()
    {
        var all=new Dictionary<(string,int),List<CbufferMetadata>>{[("Vertex",742)]=[Layout()],[("Fragment",4718)]=[Layout(6,"Fragment")]};
        CbufferRecovery.EnableStaticStructureArrays(all,declaredDynamicSlots:(_,_)=>10,instancingProgram:k=>k.Stage=="Vertex");
        Assert.All(all.Values.SelectMany(x=>x),cb=>Assert.Empty(cb.Variables));
    }
    [Fact]
    public void ImmediateMatrixAndLodReadPreserveStrideAndRejectPadding()
    {
        var cb=Enable(Layout());
        Assert.Equal("transpose(unity_Builtins0Array[1].unity_ObjectToWorldArray)[2]",HlslPrettyPrinter.ResolveCbufferRead(cb,Read(5,7,relative:false)));
        Assert.Equal("unity_Builtins0Array[1].unity_LODFadeArray.x",HlslPrettyPrinter.ResolveCbufferRead(cb,Scalar(5,9,0,false)));
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,Scalar(5,9,2,false)));
    }
    [Fact]
    public void DynamicLodSelectsRawWrappedRegisterAndDoesNotClampInstance()
    {
        var cb=Enable(Layout());var text=HlslPrettyPrinter.ResolveCbufferRead(cb,Scalar(5,4,0),relativeIndex:"addr")!;
        Assert.Contains("((addr) + 4u) / 5u",text);Assert.Contains("((addr) + 4u) % 5u",text);
        Assert.Contains("unity_LODFadeArray.x",text);Assert.Contains("min(",text);Assert.DoesNotContain(" < 2u",text);
        Assert.Contains("unity_ObjectToWorldArray)[min((((addr) + 4u) % 5u), 3u)].x",text);
        Assert.Contains("== 4u",text);Assert.DoesNotContain("== 0u",text);
    }
    [Fact]
    public void DynamicMatrixSwizzleUsesCorrectWidthAndNamedTailOnly()
    {
        var cb=Enable(Layout());var text=HlslPrettyPrinter.ResolveCbufferRead(cb,Read(5,1,0x24),relativeIndex:"addr",view:IRValueType.UInt,renames:new Dictionary<string,string>{{"unity_Builtins0Array","renamed"}})!;
        Assert.StartsWith("asuint(",text);Assert.Contains("transpose(renamed[",text);Assert.Contains(")[min((((addr) + 1u) % 5u), 3u)].xyzx",text);
        Assert.Contains(".unity_LODFadeArray, 0.0, 0.0)",text);Assert.DoesNotContain("unity_Builtins0Array",text);
    }
    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(3u)]
    [InlineData(4u)]
    [InlineData(uint.MaxValue)]
    public void CompactUsesOneSelectorAndPreservesRawOffset(uint offset)
    {
        var cb=Enable(Layout());
        var text=HlslPrettyPrinter.ResolveCbufferRead(cb,Read(5,offset),relativeIndex:"addr")!;
        string address=$"((addr) + {offset}u)";
        string root=$"unity_Builtins0Array[({address} / 5u)]";
        string expected=$"(({address} % 5u) == 4u)";
        Assert.Contains(expected,text);
        Assert.Contains($"transpose({root}.unity_ObjectToWorldArray)[min(({address} % 5u), 3u)]",text);
        Assert.Contains($"float4({root}.unity_LODFadeArray, 0.0, 0.0)",text);
        Assert.Equal(1,text.Count(c=>c=='?'));
        Assert.DoesNotContain(" < 2u",text);
    }
    [Fact]
    public void ResourceCoverageAndPrinterKeepMixedDeclaration()
    {
        var cb=Enable(Layout());var read=Scalar(5,4,0);var dst=Temp(1);
        var source=new E.RegisterExpression{Register=new IRRegister{RegisterType=RegisterType.Input,Index=0,ComponentMode=Operand.OperandComponentMode.Select1}};
        var block=new IRBlock();block.Statements.Add(new IRStatement.IRAssignment{Destination=Temp(),Expression=source});
        block.Statements.Add(new IRStatement.IRAssignment{Destination=dst,Expression=new E.RegisterExpression{Register=read}});
        var resource=Assert.Single(HlslAstBuilder.BuildResources([new IRDeclaration.IRConstantBufferDeclaration{Slot=5}],blocks:[block],cbuffers:new(){[(5,"Vertex")]=cb},stage:"Vertex"));
        Assert.Equal(160u,Assert.Single(resource.Variables).Size);Assert.False(resource.RecoveryFallback);
        var shader=new HlslShaderNode{Name="Test/MixedLod"};var sub=new HlslSubShaderNode();shader.SubShaders.Add(sub);
        var fn=new HlslFunctionNode{Name="vert",Stage=HlslShaderStage.Vertex};fn.Statements.Statements.Add(new HlslAssignmentStatement{Destination=Temp(),Expression=source});
        fn.Statements.Statements.Add(new HlslAssignmentStatement{Destination=dst,Expression=new E.RegisterExpression{Register=read}});
        var pass=new HlslPassNode{VertexFunction=fn};sub.Passes.Add(pass);pass.Cbuffers[(5,"Vertex")]=cb;pass.Resources.Add(resource);resource.RecoveryAutoBind=true;
        var text=HlslPrettyPrinter.Print(shader,fuseTemps:false);
        Assert.Contains("column_major float4x4 unity_ObjectToWorldArray;",text);Assert.Contains("float2 unity_LODFadeArray;",text);
        Assert.Contains("unity_Builtins0Array[2]",text);Assert.DoesNotContain("cb5_values",text);Assert.DoesNotContain("WARNING: unresolved",text);
    }
    private static E Word(uint value) => new E.ConstantExpression
        { Kind=E.ConstantExpression.ConstantKind.UInt, RawValues=[value] };
    private static E Reg(IRRegister register) => new E.RegisterExpression { Register=register };
    private static E Unknown() => Reg(new IRRegister { RegisterType=RegisterType.Input, Index=0,
        ComponentMode=Operand.OperandComponentMode.Select1 });
    private static E Integer(E.IRIntrinsic op,E left,E right)
    {
        var expression=new E.IntrinsicExpression{Intrinsic=op};
        expression.Arguments.Add(left);expression.Arguments.Add(right);return expression;
    }
    private static void Prove(IRRegister read,E relative)
    {
        var block=new IRBlock();
        block.Statements.Add(new IRStatement.IRAssignment{Destination=Temp(),Expression=relative});
        block.Statements.Add(new IRStatement.IRAssignment{Destination=Temp(1),Expression=Reg(read)});
        CbufferIndexProof.Annotate([block]);
    }
    [Theory]
    [InlineData(E.IRIntrinsic.IMulBits)]
    [InlineData(E.IRIntrinsic.UMulBits)]
    public void FiniteMultiplyDomainRecoversNamedLodWithoutDivision(E.IRIntrinsic op)
    {
        var read=Scalar(5,4,0);
        var mask=new E.BinaryExpression{Operation=E.BinaryOperation.BitwiseAnd,Left=Unknown(),Right=Word(1)};
        Prove(read,Integer(op,mask,Word(5)));
        Assert.Equal(new uint[]{0,5},read.ProvenRelativeCbufferIndices);
        Assert.Equal("unity_Builtins0Array[((addr) * 3435973837u)].unity_LODFadeArray.x",
            HlslPrettyPrinter.ResolveCbufferRead(Enable(Layout()),read,relativeIndex:"addr"));
    }
    [Fact]
    public void ProvenColumnPreservesBitViewAndRename()
    {
        var read=Read(5,2,0x24);
        read.ProvenRelativeCbufferIndices=[0,5,10];
        Assert.Equal("asuint(transpose(other[((addr) * 3435973837u)].unity_ObjectToWorldArray)[2].xyzx)",
            HlslPrettyPrinter.ResolveCbufferRead(Enable(Layout()),read,relativeIndex:"addr",view:IRValueType.UInt,
                renames:new Dictionary<string,string>{{"unity_Builtins0Array","other"}}));
    }
    [Fact]
    public void WrappedMultiplyDoesNotGuessOriginalField()
    {
        var read=Scalar(5,4,0);
        Prove(read,Integer(E.IRIntrinsic.IMulBits,Word(3435973837u),Word(5)));
        Assert.Equal(new uint[]{1},read.ProvenRelativeCbufferIndices);
        // Original low word 1 + 4 = 5, so the real field is matrix column 0.
        Assert.Equal("transpose(unity_Builtins0Array[((((addr) + 4u) - 0u) * 3435973837u)].unity_ObjectToWorldArray)[0].x",
            HlslPrettyPrinter.ResolveCbufferRead(Enable(Layout()),read,relativeIndex:"addr"));
    }
    [Fact]
    public void UnboundedMultiplyAndDifferentResiduesKeepExistingSelector()
    {
        var read=Scalar(5,4,0);
        Prove(read,Integer(E.IRIntrinsic.IMulBits,Unknown(),Word(5)));
        Assert.Null(read.ProvenRelativeCbufferIndices);
        var cb=Enable(Layout());var baseline=HlslPrettyPrinter.ResolveCbufferRead(cb,read,relativeIndex:"addr");
        Assert.Contains("% 5u",baseline);
        read.ProvenRelativeCbufferIndices=[0,1];
        Assert.Equal(baseline,HlslPrettyPrinter.ResolveCbufferRead(cb,read,relativeIndex:"addr"));
    }
    [Fact]
    public void PaddingReadNeverUsesFixedLodPath()
    {
        var read=Scalar(5,4,2);read.ProvenRelativeCbufferIndices=[0,5];
        Assert.Contains("% 5u",HlslPrettyPrinter.ResolveCbufferRead(Enable(Layout()),read,relativeIndex:"addr"));
    }
    [Theory]
    [InlineData(0u,4u)]
    [InlineData(5u,4u)]
    [InlineData(4294967295u,4u)]
    [InlineData(4294967294u,3u)]
    [InlineData(4294967291u,0u)]
    public void ModularInverseRecoversWrappedSlotQuotient(uint word,uint offset)
    {
        uint address=unchecked(word+offset),field=address%5u;
        Assert.Equal(address/5u,unchecked((address-field)*3435973837u));
    }
    [Fact]
    public void FiniteTypedAddSubtractUseRawWordWrap()
    {
        var read=Scalar(5,0,0);
        Prove(read,Integer(E.IRIntrinsic.ISubBits,Integer(E.IRIntrinsic.IAddBits,Word(uint.MaxValue),Word(2)),Word(2)));
        Assert.Equal(new uint[]{uint.MaxValue},read.ProvenRelativeCbufferIndices);
    }

}
