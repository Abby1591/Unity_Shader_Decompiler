using System.Text.Json;
using UnityShaderDecompiler.Core.Analysis;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryDeclaredStructureArrayTests
{
    private static readonly string[] ShFields = ["unity_SHArArray", "unity_SHAgArray", "unity_SHAbArray",
        "unity_SHBrArray", "unity_SHBgArray", "unity_SHBbArray", "unity_SHCArray"];
    private static CbufferMetadata Layout(string buffer, string array, string[] fields, bool matrix, int slot = 5, string stage = "Vertex")
    {
        int fieldBytes = matrix ? 64 : 16;
        int stride = fields.Length * fieldBytes;
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new {
            constantBuffers = new[] { new { name = buffer, size = 2 * stride,
                variables = Array.Empty<object>(), structures = new[] { new {
                    name = array, offset = 0, arraySize = 2, stride,
                    variables = fields.Select((name,i) => new { name, offset = i*fieldBytes,
                        serializedType = 0, rows = matrix ? 4 : 1, columns = 4, isMatrix = matrix, arraySize = 0 }).ToArray()
                } } } }, constantBufferBindings = new[] { new { name = buffer, slot } }
        }));
        return Assert.Single(CbufferRecovery.Resolve(doc.RootElement, [], stage));
    }
    private static CbufferMetadata Matrices(int slot=4) => Layout("UnityInstancing_PerDraw0", "unity_Builtins0Array",
        ["unity_ObjectToWorldArray", "unity_WorldToObjectArray"], true, slot);
    private static CbufferMetadata Plane(int slot=5, string stage="Vertex") => Layout("UnityInstancing_PlanarClipProps", "PlanarClipPropsArray",
        ["_ClipPlane"], false, slot, stage);
    private static CbufferMetadata SH(bool occlusion=false) => Layout("UnityInstancing_PerDraw2", "unity_Builtins2Array",
        occlusion ? [..ShFields,"unity_ProbesOcclusionArray"] : ShFields, false);
    private static CbufferMetadata Enable(CbufferMetadata raw, int slots, bool dynamic=true, bool instancing=false)
    {
        var all = new Dictionary<(string,int),List<CbufferMetadata>> { [(raw.Stage, 492)] = [raw] };
        var instructions = Decode(dynamic ? 0x04000859u : 0x04000059u, 0x00208e46u, (uint)raw.Slot, (uint)slots).Instructions;
        CbufferRecovery.EnableStaticStructureArrays(all, declaredDynamicSlots: (_,cb) => CbufferRecovery.DeclaredDynamicStructureSlots(cb,instructions),
            instancingProgram: _ => instancing);
        return Assert.Single(all[(raw.Stage,492)]);
    }
    private static ShdrParser Decode(params uint[] instructions)
    {
        uint[] words = new uint[] {0x00010050u,(uint)instructions.Length+2}.Concat(instructions).ToArray();
        byte[] bytes = new byte[words.Length*4];
        for (int i=0;i<words.Length;i++) System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i*4),words[i]);
        var p=new ShdrParser();p.Parse(bytes);Assert.Empty(p.Warnings);return p;
    }
    private static IRRegister Temp(uint index=0, byte lane=0)
    {
        var r=new IRRegister { RegisterType=RegisterType.Temp, Index=index, ComponentMode=Operand.OperandComponentMode.Select1,
            Mask=(byte)(1<<lane), Component=lane };
        r.SsaVersion[lane]=1;return r;
    }
    private static IRRegister Read(uint bank,uint offset=0, byte swizzle=0xe4, uint alignment=0)
    {
        var r=new IRRegister { RegisterType=RegisterType.ConstantBuffer, Indices={bank,offset},
            ComponentMode=Operand.OperandComponentMode.Swizzle, Swizzle=swizzle, ProvenRelativeCbufferAlignment=alignment };
        r.RelativeIndices[1]=new E.RegisterExpression{Register=Temp()};return r;
    }
    [Theory]
    [InlineData(16, 1u, "unity_ObjectToWorldArray", 1)]
    [InlineData(15, 7u, "unity_WorldToObjectArray", 3)]
    public void FlexibleMatrixUsesActualInstanceIndex(int extent, uint slot, string field, int column)
    {
        var cb=Enable(Matrices(),extent,instancing:true);
        Assert.True(cb.FlexibleInstanceStructure);
        Assert.Equal(2,Assert.Single(cb.Variables).ArraySize);
        Assert.Equal(256,cb.LayoutBytes);
        Assert.Equal($"transpose(unity_Builtins0Array[((addr) / 8u)].{field})[{column}]",
            HlslPrettyPrinter.ResolveCbufferRead(cb,Read(4,slot,alignment:8),relativeIndex:"addr"));
    }
    [Fact]
    public void LabVs21DynamicDeclarationsAndMatrixRead()
    {
        // Lab Standard VS21 DWORD 18/22: dynamic cb4[15], cb5[14].
        var declarations=Decode(0x04000859u,0x00208e46u,4u,15u,
            0x04000859u,0x00208e46u,5u,14u);
        var layouts=new Dictionary<(string,int),List<CbufferMetadata>>{[("Vertex",21)]=[Matrices(),SH()]};
        CbufferRecovery.EnableStaticStructureArrays(layouts,
            declaredDynamicSlots:(_,cb)=>CbufferRecovery.DeclaredDynamicStructureSlots(cb,declarations.Instructions),
            instancingProgram:key=>key==("Vertex",21));
        var buffers=layouts[("Vertex",21)];
        Assert.All(buffers,cb=>Assert.True(cb.FlexibleInstanceStructure));
        Assert.Equal(15,buffers[0].VerifiedDynamicStructureSlots);
        Assert.Equal(14,buffers[1].VerifiedDynamicStructureSlots);
        // DWORD 80/95, real shift and relative read from the same program.
        var parser=Decode(0x07000029u,0x00100022u,0u,0x0010000au,0u,0x00004001u,3u,
            0x0a000038u,0x001000f2u,1u,0x00101556u,0u,0x06208e46u,4u,1u,0x0010001au,0u);
        var ir=new IRBuilder().Build(parser,true);var blocks=IRBlockBuilder.Build(ir);
        IRControlFlowGraphBuilder.Connect(blocks);IRSsaRenaming.Rename(blocks,IRDominatorAnalysis.Compute(blocks));
        CbufferIndexProof.Annotate(blocks);
        var r=Assert.Single(blocks.SelectMany(b=>b.Statements).SelectMany(s=>s.Uses),r=>r.RegisterType==RegisterType.ConstantBuffer);
        Assert.Equal(8u,r.ProvenRelativeCbufferAlignment);
        Assert.Equal("transpose(unity_Builtins0Array[((addr) / 8u)].unity_ObjectToWorldArray)[1]",
            HlslPrettyPrinter.ResolveCbufferRead(buffers[0],r,relativeIndex:"addr"));
    }
    [Fact]
    public void FlexibleUnalignedMatrixSelectsColumnAfterRawAddressWrap()
    {
        var cb=Enable(Matrices(),15,instancing:true);
        string text=HlslPrettyPrinter.ResolveCbufferRead(cb,Read(4,7,alignment:4),relativeIndex:"addr")!;
        Assert.Contains("(((addr) + 7u) / 8u)",text);
        Assert.Contains("(((addr) + 7u) % 8u)",text);
        Assert.Contains(".unity_ObjectToWorldArray)[0]",text);
        Assert.Contains(".unity_WorldToObjectArray)[3]",text);
        Assert.DoesNotContain("min(",text);Assert.DoesNotContain(" : (float4)0.0",text);
    }
    [Fact]
    public void FlexibleSevenSlotShPreservesWrappedAddressAndNamedFields()
    {
        var cb=Enable(SH(),14,instancing:true);
        Assert.True(cb.FlexibleInstanceStructure);
        string text=HlslPrettyPrinter.ResolveCbufferRead(cb,Read(5,3),relativeIndex:"addr")!;
        Assert.Contains("(((addr) + 3u) / 7u)",text);Assert.Contains("(((addr) + 3u) % 7u)",text);
        foreach(string field in ShFields) Assert.Contains("."+field,text);
        Assert.DoesNotContain("min(",text);Assert.DoesNotContain(" < 14u",text);
        Assert.DoesNotContain(" : (float4)0.0",text);
    }
    [Fact]
    public void FlexibleEightSlotLayoutKeepsRenamesSwizzleAndBitView()
    {
        var cb=Enable(SH(true),15,instancing:true);
        Assert.True(cb.FlexibleInstanceStructure);
        Assert.Equal("asuint(renamed[((addr) / 8u)].unity_ProbesOcclusionArray.xyzx)",
            HlslPrettyPrinter.ResolveCbufferRead(cb,Read(5,7,0x24,8),relativeIndex:"addr",view:IRValueType.UInt,
                renames:new Dictionary<string,string>{{"unity_Builtins2Array","renamed"}}));
    }
    [Theory]
    [InlineData("unity_LightmapSTArray")]
    [InlineData("unity_ProbesOcclusionArray")]
    public void FlexibleSingleSlotBuiltinHasNoArtificialClamp(string field)
    {
        var cb=Enable(Layout("UnityInstancing_PerDraw2","unity_Builtins2Array",[field],false),2,instancing:true);
        Assert.True(cb.FlexibleInstanceStructure);
        Assert.Equal($"unity_Builtins2Array[((addr) + 0u)].{field}",
            HlslPrettyPrinter.ResolveCbufferRead(cb,Read(5),relativeIndex:"addr"));
    }
    [Fact]
    public void FlexiblePolicyNeedsKeywordDeclarationAndExactBuiltinSchema()
    {
        Assert.False(Enable(Matrices(),16).FlexibleInstanceStructure);
        Assert.False(Enable(Matrices(),16,false,true).FlexibleInstanceStructure);
        Assert.False(Enable(Matrices(),17,instancing:true).FlexibleInstanceStructure);
        Assert.False(Enable(Plane(),2,instancing:true).FlexibleInstanceStructure);
        Assert.False(Enable(Layout("UnityInstancing_PerDraw2","unity_Builtins2Array",["OtherField"],false),2,instancing:true).FlexibleInstanceStructure);
        Assert.Contains("min(",HlslPrettyPrinter.ResolveCbufferRead(Enable(Plane(),2,instancing:true),Read(5),relativeIndex:"addr")!);
    }
    [Fact]
    public void FlexiblePolicyIsStageLocalEvenForSharedLayout()
    {
        var a=SH();var b=Layout(a.Name,"unity_Builtins2Array",ShFields,false,6,"Fragment");
        var layouts=new Dictionary<(string,int),List<CbufferMetadata>>{[("Vertex",21)]=[a],[("Fragment",39)]=[b]};
        CbufferRecovery.EnableStaticStructureArrays(layouts,declaredDynamicSlots:(_,_)=>14,
            instancingProgram:key=>key.Stage=="Vertex");
        Assert.True(layouts[("Vertex",21)][0].FlexibleInstanceStructure);
        Assert.False(layouts[("Fragment",39)][0].FlexibleInstanceStructure);
        Assert.Empty(a.Variables);Assert.Empty(b.Variables);
    }
    [Fact]
    public void ActualStandardShortMatrixDeclarationPreservesFullMetadataAbi()
    {
        // VS492 DWORD 18: dynamic cb4[15], metadata has 2 * 128 bytes.
        var raw=Matrices();var parser=Decode(0x04000859u,0x00208e46u,4u,15u);
        Assert.Equal(15,CbufferRecovery.DeclaredDynamicStructureSlots(raw,parser.Instructions));
        Assert.False(CbufferRecovery.MatchesDynamicStructureExtent(raw,parser.Instructions));
        var enabled=Enable(raw,15);
        Assert.Equal(15,enabled.VerifiedDynamicStructureSlots);
        Assert.Equal(256,enabled.LayoutBytes);var v=Assert.Single(enabled.Variables);
        Assert.Equal(2,v.ArraySize);Assert.Equal(128,v.StructureArray!.Stride);Assert.Equal(256,v.SizeBytes);
        Assert.Empty(raw.Variables);Assert.Equal(0,raw.VerifiedDynamicStructureSlots);
    }
    [Theory]
    [InlineData(0, true)]
    [InlineData(17, true)]
    [InlineData(15, false)]
    public void UnknownOversizedOrImmediateOnlyDeclarationCannotEnableShortMatrix(int slots,bool dynamic)
    {
        var cb=Enable(Matrices(),slots,dynamic);Assert.Empty(cb.Variables);Assert.Equal(0,cb.VerifiedDynamicStructureSlots);
    }
    [Fact]
    public void DuplicateOrDifferentBankDeclarationsCannotAuthorizeRecovery()
    {
        var raw=Matrices();var p=Decode(0x04000859u,0x00208e46u,4u,15u);
        Assert.Equal(0,CbufferRecovery.DeclaredDynamicStructureSlots(raw,p.Instructions.Concat(p.Instructions)));
        Assert.Equal(0,CbufferRecovery.DeclaredDynamicStructureSlots(Matrices(5),p.Instructions));
    }
    [Fact]
    public void ActualStandardShiftAndMatrixReadResolveUsingVerifiedShortExtent()
    {
        // VS492 DWORD 84 and 91. Preserve raw shift and matrix column 1.
        var parser=Decode(0x07000029u,0x00100022u,0u,0x0010000au,0u,0x00004001u,3u,
            0x0a000038u,0x001000f2u,1u,0x00101556u,0u,0x06208e46u,4u,1u,0x0010001au,0u);
        var ir=new IRBuilder().Build(parser,true);var blocks=IRBlockBuilder.Build(ir);
        IRControlFlowGraphBuilder.Connect(blocks);IRSsaRenaming.Rename(blocks,IRDominatorAnalysis.Compute(blocks));
        CbufferIndexProof.Annotate(blocks);
        var r=Assert.Single(blocks.SelectMany(b=>b.Statements).SelectMany(s=>s.Uses),r=>r.RegisterType==RegisterType.ConstantBuffer);
        Assert.Equal(8u,r.ProvenRelativeCbufferAlignment);
        Assert.Equal("((((addr) / 8u) < 2u) ? transpose(unity_Builtins0Array[min(((addr) / 8u), 1u)].unity_ObjectToWorldArray)[1] : (float4)0.0)",
            HlslPrettyPrinter.ResolveCbufferRead(Enable(Matrices(),15),r,relativeIndex:"addr"));
    }
    [Fact]
    public void PartialLastMatrixColumnDoesNotUseFullMetadataBound()
    {
        var cb=Enable(Matrices(),15);
        string? text=HlslPrettyPrinter.ResolveCbufferRead(cb,Read(4,7,alignment:8),relativeIndex:"addr");
        Assert.Equal("((((addr) / 8u) < 1u) ? transpose(unity_Builtins0Array[min(((addr) / 8u), 0u)].unity_WorldToObjectArray)[3] : (float4)0.0)",text);
        string unaligned=HlslPrettyPrinter.ResolveCbufferRead(cb,Read(4,7,alignment:4),relativeIndex:"addr")!;
        Assert.Contains("((addr) + 7u) == 14u",unaligned);
        Assert.Contains("transpose(unity_Builtins0Array[1].unity_WorldToObjectArray)[2]",unaligned);
        Assert.DoesNotContain("transpose(unity_Builtins0Array[1].unity_WorldToObjectArray)[3]",unaligned);
        Assert.DoesNotContain("min(",unaligned);
        var immediate=Read(4,15);immediate.RelativeIndices[1]=null;
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,immediate));
    }
    [Fact]
    public void ActualStandardClipPlaneReadNeedsNoFiniteDomain()
    {
        // VS492 DWORD 339: dp3 r0.y, cb5[r0.x].xyzx, r1.xyzx.
        var parser=Decode(0x09000010u,0x00100022u,0u,0x04208246u,5u,0x0010000au,0u,0x00100246u,1u);
        var ir=new IRBuilder().Build(parser,true);
        var r=Assert.Single(ir.Statements.SelectMany(s=>s.Uses),r=>r.RegisterType==RegisterType.ConstantBuffer);
        Assert.Null(r.ProvenRelativeCbufferIndices);Assert.Equal(0u,r.ProvenRelativeCbufferAlignment);
        var cb=Enable(Plane(),2);
        Assert.Equal("((((addr) + 0u) < 2u) ? PlanarClipPropsArray[min(((addr) + 0u), 1u)]._ClipPlane.xyzx : (float4)0.0)",
            HlslPrettyPrinter.ResolveCbufferRead(cb,r,relativeIndex:"addr"));
    }
    [Fact]
    public void ActualStandardSevenSlotStrideDoesNotAssumeNoWrap()
    {
        // VS500 DWORD 366/398: imul low by 7, then cb5[r0.x + 3].
        var parser=Decode(0x08000026u,0x0000d000u,0x00100012u,0u,0x0010000au,0u,0x00004001u,7u,
            0x0a000011u,0x00100012u,3u,0x06208e46u,5u,3u,0x0010000au,0u,0x00100e46u,2u);
        var ir=new IRBuilder().Build(parser,true);var blocks=IRBlockBuilder.Build(ir);
        IRControlFlowGraphBuilder.Connect(blocks);IRSsaRenaming.Rename(blocks,IRDominatorAnalysis.Compute(blocks));
        CbufferIndexProof.Annotate(blocks);
        var r=Assert.Single(blocks.SelectMany(b=>b.Statements).SelectMany(s=>s.Uses),r=>r.RegisterType==RegisterType.ConstantBuffer);
        Assert.Equal(0u,r.ProvenRelativeCbufferAlignment);
        string text=HlslPrettyPrinter.ResolveCbufferRead(Enable(SH(),14),r,relativeIndex:"addr")!;
        Assert.Contains("((addr) + 3u) < 14u",text);
        Assert.Contains("min(((addr) + 3u), 13u) / 7u",text);
        Assert.Contains("min(((addr) + 3u), 13u) % 7u",text);
        foreach(string field in ShFields) Assert.Contains("."+field,text);
        Assert.DoesNotContain("cb5_values",text);
    }
    [Fact]
    public void EightSlotVectorLayoutUsesFieldSpecificBoundAndTypedSwizzle()
    {
        var cb=Enable(SH(true),15);
        string? text=HlslPrettyPrinter.ResolveCbufferRead(cb,Read(5,7,0x24,8),relativeIndex:"addr",view:IRValueType.UInt,
            renames:new Dictionary<string,string>{{"unity_Builtins2Array","renamed"}});
        Assert.Equal("asuint(((((addr) / 8u) < 1u) ? renamed[min(((addr) / 8u), 0u)].unity_ProbesOcclusionArray.xyzx : (float4)0.0))",text);
    }
    [Fact]
    public void VectorLayoutWithoutDeclarationEvidenceStillRefusesDynamicRecovery()
    {
        var cb=Enable(Plane(),2,false);Assert.Single(cb.Variables);
        Assert.Equal(0,cb.VerifiedDynamicStructureSlots);
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,Read(5),relativeIndex:"addr"));
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(Enable(Plane(),2),Read(6),relativeIndex:"addr"));
    }
    [Fact]
    public void SharedSchemaKeepsDistinctStageExtentsAndConflictingSchemasStayDisabled()
    {
        var a=Plane(5,"Vertex");var b=Plane(6,"Fragment");
        var layouts=new Dictionary<(string,int),List<CbufferMetadata>>{[("Vertex",492)]=[a],[("Fragment",2390)]=[b]};
        CbufferRecovery.EnableStaticStructureArrays(layouts,declaredDynamicSlots:(key,_)=>key.Stage=="Vertex"?2:1);
        Assert.Equal(2,layouts[("Vertex",492)][0].VerifiedDynamicStructureSlots);
        Assert.Equal(1,layouts[("Fragment",2390)][0].VerifiedDynamicStructureSlots);
        Assert.Equal(32,layouts[("Fragment",2390)][0].LayoutBytes);
        layouts=new(){[("Vertex",492)]=[a],[("Fragment",2390)]=[Layout(a.Name,"PlanarClipPropsArray",["OtherField"],false,6,"Fragment")]};
        CbufferRecovery.EnableStaticStructureArrays(layouts,declaredDynamicSlots:(_,_)=>2);
        Assert.All(layouts.Values.SelectMany(x=>x),v=>Assert.Empty(v.Variables));
    }
    [Fact]
    public void ResourceCoverageAndPrinterUseSameRawIndexForUnknownDomain()
    {
        var cb=Enable(Plane(),2);var read=Read(5);var dst=Temp(1);
        var source=new E.RegisterExpression{Register=new IRRegister { RegisterType=RegisterType.Input,Index=0,ComponentMode=Operand.OperandComponentMode.Select1 }};
        var block=new IRBlock();block.Statements.Add(new IRStatement.IRAssignment{Destination=Temp(),Expression=source});
        block.Statements.Add(new IRStatement.IRAssignment{Destination=dst,Expression=new E.RegisterExpression{Register=read}});
        var resource=Assert.Single(HlslAstBuilder.BuildResources([new IRDeclaration.IRConstantBufferDeclaration{Slot=5}],
            blocks:[block],cbuffers:new(){[(5,"Vertex")]=cb},stage:"Vertex"));
        Assert.DoesNotContain(resource.Variables,v=>v.Name=="cb5_values");Assert.Equal(32u,Assert.Single(resource.Variables).Size);
        var shader=new HlslShaderNode{Name="Test/DeclaredStruct"};var sub=new HlslSubShaderNode();shader.SubShaders.Add(sub);
        var fn=new HlslFunctionNode{Name="vert",Stage=HlslShaderStage.Vertex};
        fn.Statements.Statements.Add(new HlslAssignmentStatement{Destination=Temp(),Expression=source});
        fn.Statements.Statements.Add(new HlslAssignmentStatement{Destination=dst,Expression=new E.RegisterExpression{Register=read}});
        var pass=new HlslPassNode{VertexFunction=fn};sub.Passes.Add(pass);pass.Cbuffers[(5,"Vertex")]=cb;pass.Resources.Add(resource);resource.RecoveryAutoBind=true;
        string text=HlslPrettyPrinter.Print(shader,fuseTemps:false);
        Assert.Contains("PlanarClipPropsArray[min(",text);Assert.Contains("r0_x_1",text);
        Assert.DoesNotContain("min(((0u) + 0u)",text);Assert.DoesNotContain("cb5_values",text);
    }
}
