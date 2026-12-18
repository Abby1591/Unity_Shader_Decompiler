using System.Text.RegularExpressions;
using System.Text.Json;

namespace AssetStudio;

public class ShaderProgram
{
    public ShaderSubProgramEntry[] entries;
    public ShaderSubProgram[] m_SubPrograms;

    public ShaderProgram(BinaryReader reader, int[] version)
    {
        var subProgramsCapacity = reader.ReadInt32();
        int entryBytes = version[0] > 2019 || (version[0] == 2019 && version[1] >= 3) ? 12 : 8;
        if (subProgramsCapacity < 0 || (long)subProgramsCapacity * entryBytes > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Shader subprogram table exceeds stream boundary.");
        entries = new ShaderSubProgramEntry[subProgramsCapacity];
        for (int i = 0; i < subProgramsCapacity; i++)
        {
            entries[i] = new ShaderSubProgramEntry(reader, version);
        }
        m_SubPrograms = new ShaderSubProgram[subProgramsCapacity];
    }

    public void Read(BinaryReader reader, int segment, IReadOnlySet<int>? parameterEntries = null)
    {
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i].Segment == segment)
                m_SubPrograms[i] = ReadSubProgram(reader, i, segment, parameterEntries)!;
        }
    }

    // Selective plans need only one serialized entry at a time. Preserve
    // the same unsupported-layout/null behavior as Read().
    internal ShaderSubProgram? ReadSubProgram(BinaryReader reader, int index, int segment,
        IReadOnlySet<int>? parameterEntries = null)
    {
        var entry = entries[index];
        if (entry.Segment != segment || parameterEntries?.Contains(index) == true) return null;
        // Offset + length must be computed in 64 bits before touching the stream.
        long end = (long)entry.Offset + entry.Length;
        if (entry.Offset < 0 || entry.Length < 0 || end > reader.BaseStream.Length) return null;
        try
        {
            reader.BaseStream.Position = entry.Offset;
            return new ShaderSubProgram(reader, end);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    // Extractor metadata identifies both decoded and unsupported parameter
    // records. Legacy metadata without these maps falls back to bounded parsing.
    internal HashSet<int> ParameterEntries(JsonElement metadata, IEnumerable<int> programIndices)
    {
        var result = new HashSet<int>();
        if (metadata.ValueKind != JsonValueKind.Object) return result;
        foreach (string name in new[] { "parameterRecords", "parameterRecordFailures" })
        {
            if (!metadata.TryGetProperty(name, out var map) || map.ValueKind != JsonValueKind.Object) continue;
            foreach (var item in map.EnumerateObject())
            {
                if (!int.TryParse(item.Name, out int index) || index < 0 || index >= entries.Length)
                    throw new InvalidDataException($"Invalid parameter entry index: {item.Name}.");
                result.Add(index);
            }
        }
        if (programIndices.Any(result.Contains))
            throw new InvalidDataException("Metadata identifies a GPU program as a parameter entry.");
        return result;
    }

    public string Export(string shader)
    {
        var evaluator = new MatchEvaluator(match =>
        {
            var index = int.Parse(match.Groups[1].Value);
            return m_SubPrograms[index].Export();
        });
        shader = Regex.Replace(shader, "GpuProgramIndex (.+)", evaluator);
        return shader;
    }
}