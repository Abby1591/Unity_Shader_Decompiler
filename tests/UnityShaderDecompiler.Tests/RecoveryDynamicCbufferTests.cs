using UnityShaderDecompiler.Core.Analysis;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;
using B = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.BinaryOperation;
using C = UnityShaderDecompiler.Core.DXBC.IR.IRExpression.ConstantExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryDynamicCbufferTests
{
    private static IRRegister Temp(uint index, byte lane = 0, int version = 1)
    {
        var r = new IRRegister { RegisterType = RegisterType.Temp, Index = index,
            Mask = (byte)(1 << lane), Component = lane, ComponentMode = Operand.OperandComponentMode.Select1 };
        r.SsaVersion[lane] = version;
        return r;
    }
    private static E Read(IRRegister r) => new E.RegisterExpression { Register = r };
    private static E Word(uint n) => new C { Kind = C.ConstantKind.UInt, RawValues = [n] };
    private static E Unknown() => Read(new IRRegister { RegisterType = RegisterType.Input,
        Index = 2, ComponentMode = Operand.OperandComponentMode.Select1 });
    private static IRStatement.IRAssignment Write(IRRegister dst, E e) => new() { Destination = dst, Expression = e };
    private static E Mask(E source,uint mask) => new E.BinaryExpression { Operation = B.BitwiseAnd, Left = source, Right = Word(mask) };
    private static E Bfi(E source) => new E.BitFieldInsertExpression { Width = Word(1), Offset = Word(2), Insert = source, Base = Word(0) };
    private static IRRegister Cb(uint slot, E index, byte swizzle=0xe4)
    {
        var r = new IRRegister { RegisterType = RegisterType.ConstantBuffer, Indices = { 2, slot },
            ComponentMode = Operand.OperandComponentMode.Swizzle, Swizzle = swizzle };
        r.RelativeIndices[1] = index;
        return r;
    }
    private static CbufferMetadata Layout() => new() { Name = "UnityStereoGlobals", Slot = 2, Stage = "Vertex", LayoutBytes = 1088, Variables = [
        new() { Name = "unity_StereoMatrixV", Offset = 128, Dim = 4, RowCount = 4, IsMatrix = true, ArraySize = 2, FromBinaryRecord = true },
        new() { Name = "unity_StereoMatrixVP", Offset = 384, Dim = 4, RowCount = 4, IsMatrix = true, ArraySize = 2, FromBinaryRecord = true },
        new() { Name = "unity_StereoWorldSpaceCameraPos", Offset = 1024, Dim = 3, ArraySize = 2, FromBinaryRecord = true },
    ] };
    private static IRBlock Block(params IRStatement[] statements)
    {
        var b = new IRBlock(); b.Statements.AddRange(statements); return b;
    }
    [Fact]
    public void ActualMilkBfiAndRelativeReadProveBothMatrixRows()
    {
        // Program 3, original instructions at DWORD offsets 338 and 349.
        uint[] tokens = [0x0b00008cu, 0x00100082u, 1u, 0x00004001u, 1u, 0x00004001u, 2u, 0x0010100au, 2u, 0x00004001u, 0u,
            0x09000036u, 0x00100012u, 2u, 0x8620802au, 0x00000041u, 2u, 8u, 0x0010003au, 1u];
        var words = new uint[] { 0x00010050u, (uint)tokens.Length + 2 }.Concat(tokens).ToArray();
        byte[] bytes = new byte[words.Length * 4];
        for (int i=0;i<words.Length;i++) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i*4),words[i]);
        var parser = new ShdrParser(); parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        var program = new IRBuilder().Build(parser,true);
        var blocks = IRBlockBuilder.Build(program);
        IRControlFlowGraphBuilder.Connect(blocks);
        IRSsaRenaming.Rename(blocks,IRDominatorAnalysis.Compute(blocks));
        CbufferIndexProof.Annotate(blocks);
        var cb = Assert.Single(blocks.SelectMany(b=>b.Statements).SelectMany(s=>s.Uses).Where(r=>r.RegisterType==RegisterType.ConstantBuffer));
        Assert.Equal(new uint[]{0,4},cb.ProvenRelativeCbufferIndices);
        Assert.Equal("transpose(unity_StereoMatrixV[(((eye4) + 8u - 8u) / 4u)])[0].z",
            HlslPrettyPrinter.ResolveCbufferRead(Layout(),cb,relativeIndex:"eye4"));
    }
    [Fact]
    public void CameraArrayKeepsThreeComponentSwizzleAndBoundedIndex()
    {
        var read=Cb(64,Read(Temp(0)),0x24); // xyzx
        var block=Block(Write(Temp(0),Mask(Unknown(),1)),Write(Temp(1),Read(read)));
        CbufferIndexProof.Annotate([block]);
        Assert.Equal(new uint[]{0,1},read.ProvenRelativeCbufferIndices);
        Assert.Equal("unity_StereoWorldSpaceCameraPos[((eye) + 64u - 64u)].xyzx",HlslPrettyPrinter.ResolveCbufferRead(Layout(),read,relativeIndex:"eye"));
    }
    [Fact]
    public void MatrixRowCanAlsoBeDynamicWhenAllSlotsBelongToSameArray()
    {
        var read=Cb(24,Read(Temp(0)));
        CbufferIndexProof.Annotate([Block(Write(Temp(0),Mask(Unknown(),7)),Write(Temp(1),Read(read)))]);
        Assert.Equal("transpose(unity_StereoMatrixVP[(((index) + 24u - 24u) / 4u)])[(((index) + 24u - 24u) % 4u)]",
            HlslPrettyPrinter.ResolveCbufferRead(Layout(),read,relativeIndex:"index"));
    }
    [Theory]
    [InlineData(64u,3u,0xe4)] // includes camera array padding and out-of-member slots
    [InlineData(64u,1u,0xe4)] // xyz vector has no w
    [InlineData(15u,1u,0xe4)] // crosses end of matrix array
    [InlineData(24u,255u,0xe4)] // domain too large
    public void InvalidDomainsRetainFallback(uint offset,uint mask,byte swizzle)
    {
        var read=Cb(offset,Read(Temp(0)),swizzle);
        CbufferIndexProof.Annotate([Block(Write(Temp(0),Mask(Unknown(),mask)),Write(Temp(1),Read(read)))]);
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(Layout(),read,relativeIndex:"eye"));
    }
    [Fact]
    public void UnboundedSystemInputAndRepeatedDefinitionsAreNotAssumedToBeAnEyeIndex()
    {
        var read=Cb(24,Read(Temp(0)));
        CbufferIndexProof.Annotate([Block(Write(Temp(0),Unknown()),Write(Temp(1),Read(read)))]);
        Assert.Null(read.ProvenRelativeCbufferIndices);
        CbufferIndexProof.Annotate([Block(Write(Temp(0),Word(0)),Write(Temp(0),Word(4)),Write(Temp(1),Read(read)))]);
        Assert.Null(read.ProvenRelativeCbufferIndices);
    }
    [Fact]
    public void ResourceCollectionAndPrinterAgreeOnNamedDynamicReads()
    {
        var read=Cb(25,Read(Temp(0)));
        var expression=Bfi(Word(1));
        var block=Block(Write(Temp(0),expression),Write(Temp(1),Read(read)));
        CbufferIndexProof.Annotate([block]);
        var layouts=new Dictionary<(int,string),CbufferMetadata>{[(2,"Vertex")]=Layout()};
        var declarations=new List<IRDeclaration>{new IRDeclaration.IRConstantBufferDeclaration{Slot=2}};
        var resource=Assert.Single(HlslAstBuilder.BuildResources(declarations,blocks:[block],cbuffers:layouts,stage:"Vertex"));
        Assert.DoesNotContain(resource.Variables,v=>v.Name=="cb2_values");
        var shader=new HlslShaderNode{Name="Test/DynamicArray"};var sub=new HlslSubShaderNode();shader.SubShaders.Add(sub);
        var fn=new HlslFunctionNode{Name="vert",Stage=HlslShaderStage.Vertex};
        fn.Statements.Statements.Add(new HlslAssignmentStatement{Destination=Temp(0),Expression=expression});
        fn.Statements.Statements.Add(new HlslAssignmentStatement{Destination=Temp(1),Expression=Read(read)});
        var pass=new HlslPassNode{VertexFunction=fn};sub.Passes.Add(pass);pass.Cbuffers[(2,"Vertex")]=Layout();pass.Resources.Add(resource);
        string text=HlslPrettyPrinter.Print(shader,fuseTemps:false);
        Assert.Contains("uint r0_x_1 =",text);
        Assert.Contains("transpose(unity_StereoMatrixVP[1])[1]",text);
        Assert.DoesNotContain("cb2_values",text);
    }
    [Fact]
    public void BorrowedArrayLayoutCannotAuthorizeDynamicRead()
    {
        var cb=new CbufferMetadata{Name="Borrowed",Slot=2,LayoutBytes=128,Variables=[
            new(){Name="_Borrowed",Offset=0,Dim=4,ArraySize=8}]};
        var read=Cb(0,Read(Temp(0)));
        CbufferIndexProof.Annotate([Block(Write(Temp(0),Mask(Unknown(),1)),Write(Temp(1),Read(read)))]);
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,read,relativeIndex:"eye"));
    }
    [Fact]
    public void UnknownIndexKeepsFallbackDeclarationSizedToLayout()
    {
        var read=Cb(24,Unknown());
        var block=Block(Write(Temp(1),Read(read)));
        CbufferIndexProof.Annotate([block]);
        var resource=Assert.Single(HlslAstBuilder.BuildResources([new IRDeclaration.IRConstantBufferDeclaration{Slot=2}],
            blocks:[block],cbuffers:new(){[(2,"Vertex")]=Layout()},stage:"Vertex"));
        Assert.Equal(68,resource.Variables.Single(v=>v.Name=="cb2_values").ArraySize);
    }
}
