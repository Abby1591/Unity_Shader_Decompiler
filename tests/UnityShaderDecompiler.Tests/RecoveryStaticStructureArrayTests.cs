using System.Text;
using System.Text.Json;
using UnityShaderDecompiler.Core.DXBC.Metadata;
using UnityShaderDecompiler.Core.DXBC.IR;
using UnityShaderDecompiler.Core.DXBC.Instructions;
using UnityShaderDecompiler.Core.Hlsl.Ast;
using E = UnityShaderDecompiler.Core.DXBC.IR.IRExpression;

namespace UnityShaderDecompiler.Tests;

public class RecoveryStaticStructureArrayTests
{
    // Real Milk parameter-record layout, including all unused fields.
    private static readonly string[] Fields = ["unity_SHArArray", "unity_SHAgArray", "unity_SHAbArray",
        "unity_SHBrArray", "unity_SHBgArray", "unity_SHBbArray", "unity_SHCArray"];
    private static string Record(int slot = 5, string[]? names = null) => JsonSerializer.Serialize(new
    {
        constantBuffers = new[] { new { name = "UnityInstancing_PerDraw2", size = 224,
            variables = System.Array.Empty<object>(), structures = new[] { new {
                name = "unity_Builtins2Array", offset = 0, arraySize = 2, stride = 112,
                variables = (names ?? Fields).Select((name, i) => new { name, offset = i * 16,
                    serializedType = 0, rows = 1, columns = 4, isMatrix = false, arraySize = 0 }).ToArray()
            } } } },
        constantBufferBindings = new[] { new { name = "UnityInstancing_PerDraw2", slot } }
    });
    private static CbufferMetadata Parse(string? json = null, string stage = "Fragment")
    {
        using var doc = JsonDocument.Parse(json ?? Record());
        return Assert.Single(CbufferRecovery.Resolve(doc.RootElement, [], stage));
    }
    private static CbufferMetadata Enable(CbufferMetadata cb)
    {
        var layouts = new Dictionary<(string,int),List<CbufferMetadata>> { [(cb.Stage,180)] = [cb] };
        CbufferRecovery.EnableStaticStructureArrays(layouts);
        return Assert.Single(layouts[(cb.Stage,180)]);
    }
    private static IRRegister Read(uint offset, byte swizzle=0xe4, uint bank=5) => new()
    {
        RegisterType = RegisterType.ConstantBuffer, Indices = { bank, offset },
        ComponentMode = Operand.OperandComponentMode.Swizzle, Swizzle = swizzle
    };
    [Fact]
    public void ActualMilkDp2ReadResolvesToSphericalHarmonicsField()
    {
        // Fragment program 180, instruction DWORD 6418.
        uint[] tokens = [0x0b00000fu, 0x00100012u, 0x00000012u, 0x002085d6u,
            0x00000005u, 0x00000000u, 0x00004002u, 0x3f800000u, 0x3f800000u,
            0x00000000u, 0x00000000u];
        uint[] words = new uint[] {0x00000050u, (uint)tokens.Length + 2}.Concat(tokens).ToArray();
        byte[] bytes = new byte[words.Length * 4];
        for (int i=0;i<words.Length;i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i*4),words[i]);
        var parser=new ShdrParser(); parser.Parse(bytes);
        Assert.Empty(parser.Warnings);
        var ir=new IRBuilder().Build(parser,true);
        var reg=Assert.Single(ir.Statements.SelectMany(s=>s.Uses),r=>r.RegisterType==RegisterType.ConstantBuffer);
        Assert.Equal("unity_Builtins2Array[0].unity_SHArArray.ywyy",HlslPrettyPrinter.ResolveCbufferRead(Enable(Parse()),reg));
    }
    [Fact]
    public void BinaryRecordIsNotEnabledInLegacyMergedLayouts()
    {
        var raw = Parse();
        Assert.Empty(raw.Variables);
        var active = Enable(raw);
        Assert.Empty(raw.Variables);
        var v = Assert.Single(active.Variables);
        Assert.Equal(224, v.SizeBytes);
        Assert.Equal(2, v.ArraySize);
        Assert.Equal(112, v.StructureArray!.Stride);
        Assert.Equal(Fields, v.StructureArray.Fields);
    }
    [Fact]
    public void EveryRegisterMapsToOriginalElementAndField()
    {
        var cb = Enable(Parse());
        for (uint i=0;i<14;i++)
            Assert.Equal($"unity_Builtins2Array[{i/7}].{Fields[i%7]}", HlslPrettyPrinter.ResolveCbufferRead(cb,Read(i)));
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,Read(14)));
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,Read(0,bank:4)));
    }
    [Fact]
    public void SwizzlesAndBitViewsUseNamedFields()
    {
        var cb = Enable(Parse());
        var r = Read(6,0x24); // xyzx
        Assert.Equal("unity_Builtins2Array[0].unity_SHCArray.xyzx", HlslPrettyPrinter.ResolveCbufferRead(cb,r));
        Assert.Equal("asuint(unity_Builtins2Array[0].unity_SHCArray.xyzx)", HlslPrettyPrinter.ResolveCbufferRead(cb,r,view:IRValueType.UInt));
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,r,allowComposite:false));
        Assert.Equal("renamed[0].unity_SHCArray.xyzx", HlslPrettyPrinter.ResolveCbufferRead(cb,r,renames:new Dictionary<string,string>{{"unity_Builtins2Array","renamed"}}));
    }
    [Theory]
    [InlineData("\"stride\":112", "\"stride\":128")]
    [InlineData("\"arraySize\":2", "\"arraySize\":1")]
    [InlineData("\"offset\":16", "\"offset\":32")]
    [InlineData("\"columns\":4", "\"columns\":3")]
    [InlineData("\"serializedType\":0", "\"serializedType\":1")]
    [InlineData("\"isMatrix\":false", "\"isMatrix\":true")]
    [InlineData("unity_SHAgArray", "unity_SHArArray")]
    [InlineData("\"arraySize\":0", "\"arraySize\":1")]
    [InlineData("\"size\":224", "\"size\":240")]
    public void UnsupportedOrAmbiguousLayoutsStayUnresolved(string from,string to)
    {
        var json=Record().Replace(from,to,StringComparison.Ordinal);
        Assert.NotEqual(Record(),json);
        var raw=Parse(json);
        Assert.Null(raw.StaticStructureArray);
        Assert.Empty(Enable(raw).Variables);
    }
    [Fact]
    public void EvenProvenDynamicReadsStayUnresolvedForNow()
    {
        var cb = Enable(Parse()); var r = Read(0);
        r.RelativeIndices[1]=new E.ConstantExpression { Kind=E.ConstantExpression.ConstantKind.UInt, RawValues=[7] };
        r.ProvenRelativeCbufferIndices=[0,7];
        Assert.Null(HlslPrettyPrinter.ResolveCbufferRead(cb,r,relativeIndex:"instance"));
    }
    [Fact]
    public void IncompatibleStageLayoutsAreNotMerged()
    {
        var a=Parse(); var names=Fields.ToArray(); names[1]="OtherField";
        var b=Parse(Record(4,names),"Vertex");
        var layouts=new Dictionary<(string,int),List<CbufferMetadata>> { [("Fragment",180)]=[a],[("Vertex",40)]=[b] };
        CbufferRecovery.EnableStaticStructureArrays(layouts);
        Assert.All(layouts.Values.SelectMany(x=>x), c=>Assert.Empty(c.Variables));
    }
    [Fact]
    public void MatchingStageLayoutsCanUseDifferentSlots()
    {
        var layouts=new Dictionary<(string,int),List<CbufferMetadata>> { [("Fragment",180)]=[Parse()],[("Vertex",40)]=[Parse(Record(4),"Vertex")] };
        CbufferRecovery.EnableStaticStructureArrays(layouts);
        Assert.All(layouts.Values.SelectMany(x=>x),c=>Assert.Single(c.Variables));
    }
    [Fact]
    public void CompetingGlobalNamePreventsActivation()
    {
        var layouts=new Dictionary<(string,int),List<CbufferMetadata>> { [("Fragment",180)]=[Parse()],[("Vertex",40)]=[new CbufferMetadata {
            Name="Other",Slot=0,Stage="Vertex",LayoutBytes=16,Variables=[new(){Name="unity_Builtins2Array",Dim=4}]}] };
        CbufferRecovery.EnableStaticStructureArrays(layouts);
        Assert.Empty(layouts[("Fragment",180)][0].Variables);
    }
    [Fact]
    public void BuilderAndPrinterEmitStructArrayRatherThanFallback()
    {
        var cb=Enable(Parse()); var read=Read(6,0x24);
        var block=new IRBlock(); block.Statements.Add(new IRStatement.IRAssignment { Destination=new IRRegister {
            RegisterType=RegisterType.Temp,Index=0,ComponentMode=Operand.OperandComponentMode.Mask,Mask=15 },
            Expression=new E.RegisterExpression{Register=read} });
        var resource=Assert.Single(HlslAstBuilder.BuildResources([new IRDeclaration.IRConstantBufferDeclaration{Slot=5}],
            blocks:[block],cbuffers:new(){[(5,"Fragment")]=cb},stage:"Fragment"));
        var member=Assert.Single(resource.Variables);
        Assert.Equal(224u,member.Size);
        Assert.Equal(2,member.ArraySize);
        resource.RecoveryAutoBind=true;
        var text=new StringBuilder();
        HlslPrettyPrinter.PrintExactVariantResource(text,new HlslPassNode(),resource,false);
        Assert.Contains($"struct {member.TypeName}",text.ToString());
        foreach(string field in Fields) Assert.Contains($"float4 {field};",text.ToString());
        Assert.Contains($"{member.TypeName} unity_Builtins2Array[2] : packoffset(c0);",text.ToString());
        Assert.DoesNotContain("cb5_values",text.ToString());
    }
}
