using System;
using System.IO;
using System.Text;
using System.Text.Json;
using AssetStudio;
using UnityShaderDecompiler.Core.DXBC.Metadata;

namespace UnityShaderDecompiler.Tests;

public class RecoveryBoundedSubprogramTests
{
    private static readonly int[] Version = [2022, 3, 62];

    private static byte[] Entry(Action<BinaryWriter> payload, int version = 202012090)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(version);
        w.Write((int)ShaderGpuProgramType.DX11VertexSM50);
        w.Write(new byte[version >= 201608170 ? 16 : 12]);
        payload(w);
        return stream.ToArray();
    }

    private static byte[] Valid() => Entry(w => {
        w.Write(1); w.Write(3); w.Write(Encoding.UTF8.GetBytes("ABC")); w.Write((byte)0);
        w.Write(3); w.Write(new byte[] {1,2,3,0});
    });

    private static BinaryReader Blob(params byte[][] entries)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        int offset = 4 + 12 * entries.Length;
        w.Write(entries.Length);
        foreach (var e in entries)
        {
            w.Write(offset); w.Write(e.Length); w.Write(0);
            offset += e.Length;
        }
        foreach (var e in entries) w.Write(e);
        return new BinaryReader(new MemoryStream(stream.ToArray()));
    }

    [Fact]
    public void ValidEntryPreservesBytesAndKeywords()
    {
        using var r = Blob(Valid());
        var p = new ShaderProgram(r, Version);
        var sub = Assert.IsType<ShaderSubProgram>(p.ReadSubProgram(r,0,0));
        Assert.Equal(new[] {"ABC"}, sub.m_Keywords);
        Assert.Empty(sub.m_LocalKeywords);
        Assert.Equal(new byte[] {1,2,3}, sub.m_ProgramCode);
    }

    [Fact]
    public void OlderVersionRetainsLocalKeywords()
    {
        using var r = Blob(Entry(w => {
            w.Write(0); w.Write(1); w.Write(1); w.Write(new byte[] {65,0,0,0});
            w.Write(1); w.Write(new byte[] {42,0,0,0});
        }, 201806140));
        var p = new ShaderProgram(r, Version);
        var sub = Assert.IsType<ShaderSubProgram>(p.ReadSubProgram(r,0,0));
        Assert.Equal(new[] {"A"}, sub.m_LocalKeywords);
        Assert.Equal(new byte[] {42}, sub.m_ProgramCode);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(-1)]
    [InlineData(4)]
    public void InvalidCodeLengthCannotConsumeNextEntry(int length)
    {
        using var r = Blob(Entry(w => { w.Write(0); w.Write(length); }), Valid());
        var p = new ShaderProgram(r, Version);
        Assert.Null(p.ReadSubProgram(r,0,0));
        Assert.Equal(new byte[] {1,2,3}, p.ReadSubProgram(r,1,0)!.m_ProgramCode);
        p.Read(r,0);
        Assert.Null(p.m_SubPrograms[0]);
        Assert.NotNull(p.m_SubPrograms[1]);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(-1)]
    public void InvalidKeywordCountRejected(int count)
    {
        using var r = Blob(Entry(w => w.Write(count)), Valid());
        var p = new ShaderProgram(r, Version);
        Assert.Null(p.ReadSubProgram(r,0,0));
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(-1)]
    public void InvalidKeywordLengthRejected(int length)
    {
        using var r = Blob(Entry(w => { w.Write(1); w.Write(length); }), Valid());
        var p = new ShaderProgram(r, Version);
        Assert.Null(p.ReadSubProgram(r,0,0));
    }

    [Fact]
    public void MissingAlignmentPaddingCannotConsumeNextEntry()
    {
        using var r = Blob(Entry(w => { w.Write(0); w.Write(1); w.Write((byte)1); }), Valid());
        var p = new ShaderProgram(r, Version);
        Assert.Null(p.ReadSubProgram(r,0,0));
    }

    [Theory]
    [InlineData(-1,32)]
    [InlineData(16,-1)]
    [InlineData(int.MaxValue,int.MaxValue)]
    public void InvalidEntryRangeRejected(int offset, int length)
    {
        using var r = Blob(Valid());
        var p = new ShaderProgram(r, Version);
        p.entries[0].Offset = offset;
        p.entries[0].Length = length;
        Assert.Null(p.ReadSubProgram(r,0,0));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    public void InvalidTableCountRejectedBeforeAllocation(int count)
    {
        using var r = new BinaryReader(new MemoryStream(BitConverter.GetBytes(count)));
        Assert.Throws<InvalidDataException>(() => new ShaderProgram(r, Version));
    }

    [Fact]
    public void MetadataSkipsDecodedAndUnsupportedParameterRecords()
    {
        using var r = Blob(Valid(), Valid(), Valid());
        var p = new ShaderProgram(r, Version);
        using var metadata = JsonDocument.Parse("""{"parameterRecords":{"0":{}},"parameterRecordFailures":{"1":"unsupported"}}""");
        var skip = p.ParameterEntries(metadata.RootElement, new[] {2});
        Assert.True(skip.SetEquals(new[] {0,1}));
        long before = r.BaseStream.Position;
        Assert.Null(p.ReadSubProgram(r,0,0,skip));
        Assert.Equal(before,r.BaseStream.Position);
        p.Read(r,0,skip);
        Assert.Null(p.m_SubPrograms[0]); Assert.Null(p.m_SubPrograms[1]);
        Assert.NotNull(p.m_SubPrograms[2]);
    }

    [Fact]
    public void MetadataCannotExcludeKnownGpuProgram()
    {
        using var r = Blob(Valid());
        var p = new ShaderProgram(r, Version);
        using var metadata = JsonDocument.Parse("""{"parameterRecords":{"0":{}}}""");
        Assert.Throws<InvalidDataException>(() => p.ParameterEntries(metadata.RootElement, new[] {0}));
    }

    [Fact]
    public void MetadataCannotReferenceOutsideTable()
    {
        using var r = Blob(Valid());
        var p = new ShaderProgram(r, Version);
        using var metadata = JsonDocument.Parse("""{"parameterRecordFailures":{"99":"bad"}}""");
        Assert.Throws<InvalidDataException>(() => p.ParameterEntries(metadata.RootElement, Array.Empty<int>()));
    }

    [Fact]
    public void LegacyFixtureWithoutParameterMetadataStillHasAllGpuPrograms()
    {
        var project = ShaderProject.LoadFromFolder(TestPaths.FixtureFolder("Corpus_04 Vertex Fragment"));
        using var r = new BinaryReader(new MemoryStream(project.Blob));
        var p = new ShaderProgram(r, Version);
        var skip = p.ParameterEntries(project.Metadata.Raw, Array.Empty<int>());
        Assert.Empty(skip);
        p.Read(r,0,skip);
        Assert.Equal(24, p.m_SubPrograms.Count(s => s is not null));
    }
}
