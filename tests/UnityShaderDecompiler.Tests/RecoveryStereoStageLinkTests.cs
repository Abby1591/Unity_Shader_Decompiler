using UnityShaderDecompiler.Core.Analysis;
using UnityShaderDecompiler.Core.DXBC.Chunks;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryStereoStageLinkTests
{
    // Exact original instruction words from Milk VS3 / PS163. Only the
    // instructions needed for the proof are retained in these fixtures.
    private static readonly uint[] VsDeclaration = [0x04000067u,0x00102012u,7u,4u];
    private static readonly uint[] VsAnd = [0x07000001u,0x00100012u,0u,0x0010100au,2u,0x00004001u,1u];
    private static readonly uint[] VsMov = [0x05000036u,0x00102012u,7u,0x0010000au,0u];
    private static readonly uint[] PsDeclaration = [0x04000864u,0x00101012u,7u,4u];
    private static readonly uint[] PsShift = [0x07000029u,0x00100022u,1u,0x0010100au,7u,0x00004001u,2u];
    private static readonly uint[] PsRead = [0x0a000038u,0x00100012u,2u,0x0010101au,1u,0x0620802au,3u,9u,0x0010001au,1u];
    private static readonly uint[] Ret = [0x0100003eu];
    private static ShdrParser Parse(bool vertex, params uint[][] pieces)
    {
        var tokens = pieces.SelectMany(p=>p).ToArray();
        var words = new uint[]{vertex ? 0x00010050u : 0x00000050u, (uint)tokens.Length+2}.Concat(tokens).ToArray();
        byte[] bytes = new byte[words.Length*4];
        for (int i=0;i<words.Length;i++) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i*4),words[i]);
        var parser = new ShdrParser(); parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        return parser;
    }
    private static SignatureElement Sig(bool input) => new() { SemanticName="SV_RenderTargetArrayIndex",
        SemanticIndex=0, SystemValue=4, ComponentType=1, Register=7, Mask=1, ReadWriteMask=(byte)(input ? 1:14) };
    private static Dictionary<IRStorageLocation,uint[]> Link(ShdrParser? vs=null,ShdrParser? ps=null,
        SignatureElement? output=null,SignatureElement? input=null)
        => StereoStageLinkProof.Prove((vs ?? Parse(true,VsDeclaration,VsAnd,VsMov,Ret)).Instructions,[output??Sig(false)],
            (ps ?? Parse(false,PsDeclaration,PsShift,PsRead,Ret)).Instructions,[input??Sig(true)]);
    private static IRRegister Annotate(IReadOnlyDictionary<IRStorageLocation,uint[]>? linkedInputs)
    {
        var program = new IRBuilder().Build(Parse(false,PsDeclaration,PsShift,PsRead,Ret),true);
        var blocks = IRBlockBuilder.Build(program);
        IRControlFlowGraphBuilder.Connect(blocks);
        IRSsaRenaming.Rename(blocks,IRDominatorAnalysis.Compute(blocks));
        CbufferIndexProof.Annotate(blocks,linkedInputs);
        return Assert.Single(blocks.SelectMany(b=>b.Statements).SelectMany(s=>s.Uses),r=>r.RegisterType==RegisterType.ConstantBuffer);
    }
    [Fact]
    public void ActualMilkPairRecoversFragmentMatrixRead()
    {
        var domain = Link();
        var entry = Assert.Single(domain);
        Assert.Equal(new IRStorageLocation(RegisterType.Input,7,0,false,'x'),entry.Key);
        Assert.Equal(new uint[]{0,1},entry.Value);
        var read=Annotate(domain);
        Assert.Equal(new uint[]{0,4},read.ProvenRelativeCbufferIndices);
        var layout=new CbufferMetadata{Name="UnityStereoGlobals",Slot=3,Stage="Fragment",LayoutBytes=1088,Variables=[
            new(){Name="unity_StereoMatrixV",Offset=128,Dim=4,RowCount=4,IsMatrix=true,ArraySize=2,FromBinaryRecord=true}]};
        Assert.Equal("transpose(unity_StereoMatrixV[(((eye4) + 9u - 8u) / 4u)])[1].z",
            HlslPrettyPrinter.ResolveCbufferRead(layout,read,relativeIndex:"eye4"));
    }
    [Fact]
    public void PairSpecificDomainDoesNotLeakIntoIndependentConsumer()
    {
        Assert.Null(Annotate(null).ProvenRelativeCbufferIndices);
        Assert.Equal(new uint[]{0,4},Annotate(Link()).ProvenRelativeCbufferIndices);
        Assert.Null(Annotate(new Dictionary<IRStorageLocation,uint[]>()).ProvenRelativeCbufferIndices);
        Assert.Null(Annotate(new Dictionary<IRStorageLocation,uint[]>{[new(RegisterType.Input,8,0,false,'x')]=[0u,1u]}).ProvenRelativeCbufferIndices);
    }
    [Theory]
    [InlineData("system")]
    [InlineData("type")]
    [InlineData("mask")]
    [InlineData("name")]
    [InlineData("index")]
    [InlineData("unused")]
    public void MismatchedInputSignatureRefusesLink(string change)
    {
        var input=Sig(true);
        switch(change)
        {
            case "system": input.SystemValue=0;break;
            case "type": input.ComponentType=3;break;
            case "mask": input.Mask=3;break;
            case "name": input.SemanticName="TEXCOORD";break;
            case "index": input.SemanticIndex=1;break;
            case "unused": input.ReadWriteMask=0;break;
        }
        Assert.Empty(Link(input:input));
    }
    [Fact]
    public void DuplicateSignatureAndWrongInterpolationRefuseLink()
    {
        var vs=Parse(true,VsDeclaration,VsAnd,VsMov,Ret);
        var ps=Parse(false,PsDeclaration,PsShift,PsRead,Ret);
        Assert.Empty(StereoStageLinkProof.Prove(vs.Instructions,[Sig(false),Sig(false)],ps.Instructions,[Sig(true)]));
        ps.Instructions[0].Interpolation=InterpolationMode.Linear;
        Assert.Empty(Link(vs,ps));
    }
    [Fact]
    public void LargerMaskOrUnboundedProducerRefusesLink()
    {
        var larger=(uint[])VsAnd.Clone();larger[^1]=3;
        Assert.Empty(Link(vs:Parse(true,VsDeclaration,larger,VsMov,Ret)));
        // mov o7.x, v2.x, with no bounded producer.
        uint[] raw=[0x05000036u,0x00102012u,7u,0x0010100au,2u];
        Assert.Empty(Link(vs:Parse(true,VsDeclaration,raw,Ret)));
    }
    [Fact]
    public void RewrittenTemporaryOrOutputRefusesLink()
    {
        uint[] overwrite=[0x05000036u,0x00100012u,0u,0x0010100au,2u];
        Assert.Empty(Link(vs:Parse(true,VsDeclaration,VsAnd,overwrite,VsMov,Ret)));
        Assert.Empty(Link(vs:Parse(true,VsDeclaration,VsAnd,VsMov,VsMov,Ret)));
    }
    [Fact]
    public void ConditionalWriteAndEarlyReturnRefuseLink()
    {
        // Synthetic structured branch using the decoded instruction class.
        var vs=Parse(true,VsDeclaration,VsAnd,VsMov,Ret);
        var ps=Parse(false,PsDeclaration,PsShift,PsRead,Ret);
        var conditional=vs.Instructions.ToList();
        conditional.Insert(2,new Instruction{Opcode=Opcode.If});
        conditional.Insert(4,new Instruction{Opcode=Opcode.EndIf});
        Assert.Empty(StereoStageLinkProof.Prove(conditional,[Sig(false)],ps.Instructions,[Sig(true)]));
        var early=vs.Instructions.ToList();early.Insert(2,new Instruction{Opcode=Opcode.Ret});
        Assert.Empty(StereoStageLinkProof.Prove(early,[Sig(false)],ps.Instructions,[Sig(true)]));
    }
    [Fact]
    public void SignatureAloneDoesNotAuthorizeDomainWithoutMatchingDeclaration()
    {
        var ps=Parse(false,PsDeclaration,PsShift,PsRead,Ret);
        ps.Instructions[0].ExtraData[0]=5;
        Assert.Empty(Link(ps:ps));
    }
}
