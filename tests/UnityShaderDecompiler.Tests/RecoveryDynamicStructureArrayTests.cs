using System.Text;
using System.Text.Json;
using UnityShaderDecompiler.Core.Analysis;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using B = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.BinaryOperation;
using C = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.ConstantExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryDynamicStructureArrayTests
{
    private static readonly string[] Fields = ["unity_ObjectToWorldArray", "unity_WorldToObjectArray"];
    private const string ArrayName = "unity_Builtins0Array";
    private static string Record() => JsonSerializer.Serialize(new
    {
        constantBuffers = new[] { new { name = "UnityInstancing_PerDraw0", size = 256,
            variables = Array.Empty<object>(), structures = new[] { new {
                name = ArrayName, offset = 0, arraySize = 2, stride = 128,
                variables = Fields.Select((name,i) => new { name, offset = i*64,
                    serializedType = 0, rows = 4, columns = 4, isMatrix = true, arraySize = 0 }).ToArray()
            } } } },
        constantBufferBindings = new[] { new { name = "UnityInstancing_PerDraw0", slot = 4 } }
    });
    private static CbufferMetadata Parse(string? json = null)
    {
        using var doc = JsonDocument.Parse(json ?? Record());
        return Assert.Single(CbufferRecovery.Resolve(doc.RootElement, [], "Vertex"));
    }
    private static CbufferMetadata Enable(CbufferMetadata cb, bool verified = true)
    {
        var layouts = new Dictionary<(string,int),List<CbufferMetadata>> { [("Vertex",340)] = [cb] };
        CbufferRecovery.EnableStaticStructureArrays(layouts, (_,_) => verified);
        return Assert.Single(layouts[("Vertex",340)]);
    }
    private static IRRegister Temp(uint index, int version=1) {
        var r = new IRRegister { RegisterType=RegisterType.Temp, Index=index, ComponentMode=Operand.OperandComponentMode.Select1, Mask=1 };
        r.SsaVersion[0]=version; return r;
    }
    private static E Read(IRRegister r) => new E.RegisterExpression { Register=r };
    private static E Word(uint n) => new C { Kind=C.ConstantKind.UInt, RawValues=[n] };
    private static E Input() => Read(new IRRegister { RegisterType=RegisterType.Input, Index=2, ComponentMode=Operand.OperandComponentMode.Select1 });
    private static E Shift(uint bits) => new E.BinaryExpression { Operation=B.LeftShift, Left=Input(), Right=Word(bits) };
    private static IRStatement.IRAssignment Write(IRRegister r,E e) => new() { Destination=r, Expression=e };
    private static IRBlock Block(params IRStatement[] stmts) { var b=new IRBlock(); b.Statements.AddRange(stmts); return b; }
    private static IRRegister Cb(uint offset, byte swizzle=0xe4, uint bank=4)
        => new() { RegisterType=RegisterType.ConstantBuffer, Indices={bank,offset}, ComponentMode=Operand.OperandComponentMode.Swizzle, Swizzle=swizzle };
    private static ShdrParser Decode(params uint[] instructions)
    {
        uint[] words = new uint[] {0x00010050u,(uint)instructions.Length+2}.Concat(instructions).ToArray();
        byte[] bytes = new byte[words.Length*4];
        for(int i=0;i<words.Length;i++) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i*4),words[i]);
        var p=new ShdrParser();p.Parse(bytes);Assert.Empty(p.Warnings);return p;
    }
    private static ShdrParser Declaration(uint extent=16, bool dynamic=true)
        => Decode(dynamic ? 0x04000859u : 0x04000059u,0x00208e46u,4u,extent);

    [Fact]
    public void MatrixLayoutRequiresRawDeclarationEvidence()
    {
        var raw=Parse(); Assert.Empty(raw.Variables);
        Assert.NotNull(raw.StaticStructureArray);
        Assert.Empty(Enable(raw,false).Variables);
        Assert.True(CbufferRecovery.MatchesDynamicStructureExtent(raw,Declaration().Instructions));
        Assert.False(CbufferRecovery.MatchesDynamicStructureExtent(raw,Declaration(8).Instructions));
        Assert.False(CbufferRecovery.MatchesDynamicStructureExtent(raw,Declaration(16,false).Instructions));
        Assert.False(CbufferRecovery.MatchesDynamicStructureExtent(raw,Array.Empty<Instruction>()));
        Assert.False(CbufferRecovery.MatchesDynamicStructureExtent(raw,Declaration().Instructions.Concat(Declaration().Instructions)));
        var active=Enable(raw); var v=Assert.Single(active.Variables);
        Assert.True(v.StructureArray!.MatrixFields); Assert.Equal(128,v.StructureArray.Stride); Assert.Equal(256,v.SizeBytes);
        Assert.Equal(Fields,v.StructureArray.Fields); Assert.Empty(raw.Variables);
    }
    [Theory]
    [InlineData("\"stride\":128", "\"stride\":112")]
    [InlineData("\"offset\":64", "\"offset\":48")]
    [InlineData("\"rows\":4", "\"rows\":3")]
    [InlineData("\"isMatrix\":true", "\"isMatrix\":false")]
    [InlineData("\"serializedType\":0", "\"serializedType\":1")]
    [InlineData("unity_WorldToObjectArray", "unity_ObjectToWorldArray")]
    public void UnsupportedMatrixLayoutsRemainUnresolved(string from,string to)
        => Assert.Null(Parse(Record().Replace(from,to,StringComparison.Ordinal)).StaticStructureArray);

    [Fact]
    public void StaticMatrixRowsPreserveAllSixteenRegisters()
    {
        var cb=Enable(Parse());
        for(uint i=0;i<16;i++) Assert.Equal($"transpose({ArrayName}[{i/8}].{Fields[(i%8)/4]})[{i%4}]",HlslPrettyPrinter.ResolveCbufferRead(cb,Cb(i)));
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,Cb(16)));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealMilkShiftAndRelativeReadProveAlignmentNotBound(bool stereo)
    {
        // VS 340 DWORD 417/424 and VS 341 DWORD 504/511.
        uint[] tokens=stereo ? [0x07000029u,0x00100022u,0u,0x0010001au,0u,0x00004001u,3u,
            0x0a000038u,0x001000f2u,3u,0x00100556u,1u,0x06208e46u,4u,5u,0x0010001au,0u]
            : [0x07000029u,0x00100082u,0u,0x0010003au,0u,0x00004001u,3u,
            0x0a000038u,0x001000f2u,1u,0x00100556u,0u,0x06208e46u,4u,5u,0x0010003au,0u];
        var program=new IRBuilder().Build(Decode(tokens),true);
        var blocks=IRBlockBuilder.Build(program); IRControlFlowGraphBuilder.Connect(blocks);
        IRSsaRenaming.Rename(blocks,IRDominatorAnalysis.Compute(blocks)); CbufferIndexProof.Annotate(blocks);
        var read=Assert.Single(blocks.SelectMany(b=>b.Statements).SelectMany(s=>s.Uses),r=>r.RegisterType==RegisterType.ConstantBuffer);
        Assert.Null(read.ProvenRelativeCbufferIndices); Assert.Equal(8u,read.ProvenRelativeCbufferAlignment);
        Assert.Equal("((((addr) / 8u) < 2u) ? transpose(unity_Builtins0Array[min(((addr) / 8u), 1u)].unity_WorldToObjectArray)[1] : (float4)0.0)",
            HlslPrettyPrinter.ResolveCbufferRead(Enable(Parse()),read,relativeIndex:"addr"));
    }
    [Theory]
    [InlineData(0u,3u)]
    [InlineData(7u,3u)]
    [InlineData(4u,4u)]
    public void AlignedUnknownIndicesUseGuardAndCorrectField(uint offset,uint shift)
    {
        var r=Cb(offset,0x24);r.RelativeIndices[1]=Read(Temp(0));
        CbufferIndexProof.Annotate([Block(Write(Temp(0),Shift(shift)),Write(Temp(1),Read(r)))]);
        Assert.Null(r.ProvenRelativeCbufferIndices); Assert.Equal(1u<<(int)shift,r.ProvenRelativeCbufferAlignment);
        var cb=Enable(Parse()); string? text=HlslPrettyPrinter.ResolveCbufferRead(cb,r,relativeIndex:"addr",view:IRValueType.UInt);
        Assert.NotNull(text); Assert.Contains("< 2u",text); Assert.Contains($"min(((addr) / 8u), 1u)].{Fields[offset/4]})[{offset%4}].xyzx",text);
        Assert.StartsWith("asuint(",text); Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,r,allowComposite:false));
    }
    [Theory]
    [InlineData(0u,2u)] // stride alignment is too small
    [InlineData(8u,3u)] // base offset crosses into another element
    [InlineData(0u,32u)] // shift amounts outside narrow proof subset
    public void InsufficientProofKeepsFallback(uint offset,uint shift)
    {
        var r=Cb(offset);r.RelativeIndices[1]=Read(Temp(0));
        CbufferIndexProof.Annotate([Block(Write(Temp(0),Shift(shift)),Write(Temp(1),Read(r)))]);
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(Enable(Parse()),r,relativeIndex:"addr"));
    }
    [Fact]
    public void DuplicateDefinitionsAndUnshiftedInputsDoNotAuthorizeRecovery()
    {
        var r=Cb(0);r.RelativeIndices[1]=Read(Temp(0));
        CbufferIndexProof.Annotate([Block(Write(Temp(0),Shift(3)),Write(Temp(0),Input()),Write(Temp(1),Read(r)))]);
        Assert.Equal(0u,r.ProvenRelativeCbufferAlignment);
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(Enable(Parse()),r,relativeIndex:"addr"));
        r.RelativeIndices[1]=Input();CbufferIndexProof.Annotate([Block(Write(Temp(1),Read(r)))]);
        Assert.Equal(0u,r.ProvenRelativeCbufferAlignment);
    }
    [Fact]
    public void ResourceCoverageAndHlslPrinterAgreeForDynamicMatrixArray()
    {
        var r=Cb(5);r.RelativeIndices[1]=Read(Temp(0)); var expression=Shift(3);
        var block=Block(Write(Temp(0),expression),Write(Temp(1),Read(r)));
        CbufferIndexProof.Annotate([block]);var cb=Enable(Parse());
        var resource=Assert.Single(HlslAstBuilder.BuildResources([new IRDeclaration.IRConstantBufferDeclaration{Slot=4}],
            blocks:[block],cbuffers:new(){[(4,"Vertex")]=cb},stage:"Vertex"));
        Assert.DoesNotContain(resource.Variables,v=>v.Name=="cb4_values"); Assert.Equal(256u,Assert.Single(resource.Variables).Size);
        var shader=new HlslShaderNode{Name="Test/MatrixStructure"};var sub=new HlslSubShaderNode();shader.SubShaders.Add(sub);
        var fn=new HlslFunctionNode{Name="vert",Stage=HlslShaderStage.Vertex};
        fn.Statements.Statements.Add(new HlslAssignmentStatement{Destination=Temp(0),Expression=expression});
        fn.Statements.Statements.Add(new HlslAssignmentStatement{Destination=Temp(1),Expression=Read(r)});
        var pass=new HlslPassNode{VertexFunction=fn};sub.Passes.Add(pass);pass.Cbuffers[(4,"Vertex")]=cb;pass.Resources.Add(resource);
        resource.RecoveryAutoBind=true;
        string text=HlslPrettyPrinter.Print(shader,fuseTemps:false);
        Assert.Contains("column_major float4x4 unity_ObjectToWorldArray;",text); Assert.Contains("column_major float4x4 unity_WorldToObjectArray;",text);
        Assert.Contains("unity_Builtins0Array[min(",text); Assert.Contains(".unity_WorldToObjectArray)[1]",text);
        Assert.DoesNotContain("cb4_values",text);
    }
}
