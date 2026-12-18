using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UnityShaderDecompiler.Core.DXBC.Metadata;

// Recovery 02A.2: Unity 2021 parameter records are program-local. Do not
// identify buffers from register numbers in a different stage or variant.
public static partial class CbufferRecovery
{
    public static void Attach(PassMetadata pass, JsonElement passJson, JsonElement records)
    {
        if (records.ValueKind != JsonValueKind.Object ||
            !passJson.TryGetProperty("programBindings", out var bindings) || bindings.ValueKind != JsonValueKind.Object)
            return;

        // The same record is shared by many programs; resolve once per stage.
        var cache = new Dictionary<(string Stage, int Record), List<CbufferMetadata>>();
        foreach (var stage in bindings.EnumerateObject())
        {
            if (stage.Value.ValueKind != JsonValueKind.Object) continue;
            foreach (var entry in stage.Value.EnumerateObject())
            {
                if (!int.TryParse(entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
                    entry.Value.ValueKind != JsonValueKind.Object ||
                    !entry.Value.TryGetProperty("parameterIndex", out var id) || id.ValueKind != JsonValueKind.Number ||
                    !id.TryGetInt32(out int recordIndex) || recordIndex < 0 ||
                    !records.TryGetProperty(recordIndex.ToString(CultureInfo.InvariantCulture), out var record)) continue;
                var key = (stage.Name, recordIndex);
                if (!cache.TryGetValue(key, out var layout))
                {
                    JsonElement commonBindings = default;
                    if (passJson.TryGetProperty("commonConstantBufferBindings", out var commonStages) &&
                        commonStages.ValueKind == JsonValueKind.Object)
                        commonStages.TryGetProperty(stage.Name, out commonBindings);
                    layout = Resolve(record, pass.ConstantBuffers, stage.Name, commonBindings);
                    cache[key] = layout;
                }
                pass.ProgramConstantBuffers[(stage.Name, index)] = layout;
            }
        }
    }

    private static string Name(JsonElement e) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
    private static int Int(JsonElement e, string key, int fallback = -1) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : fallback;
    private static IEnumerable<JsonElement> Array(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().ToArray() : System.Array.Empty<JsonElement>();
    private static bool Identifier(string s) => Regex.IsMatch(s, @"^[A-Za-z_][A-Za-z0-9_]*$");
    private static bool BufferName(string s) => s == "$Globals" || Identifier(s);
    private static bool Fits(CbufferVariableMetadata v, int bytes) => Identifier(v.Name) && v.Offset >= 0 && v.Offset % 4 == 0 && v.SizeBytes > 0 && (long)v.Offset + v.SizeBytes <= bytes &&
        (v.IsMatrix || v.ArraySize > 0 ? v.Offset % 16 == 0 : v.Offset % 16 + v.SizeBytes <= 16);

    // Common records contribute members only by matching buffer NAME, never
    // by their (potentially different) slot. $Globals is implicit at b0 in
    // these exports; require matching common b0 metadata before inferring it.
    public static List<CbufferMetadata> Resolve(JsonElement record, IEnumerable<CbufferMetadata> common, string stage, JsonElement commonBindings = default)
    {
        var result = new List<CbufferMetadata>();
        // 03C.1: metadata.py emits size=0 for layouts synthesized by
        // borrowing members from other passes/stages with the same name.
        // These are useful only to the old metadata-only path. A binary
        // parameter record may use a different packing for the same buffer
        // (e.g. ForwardAdd $Globals with or without a light matrix).
        // Never allow an inferred/unknown-size layout to contribute members
        // or serve as evidence of an implicit binding. Explicit common
        // bindings below remain valid even when no common definition exists.
        var shared = common.Where(c => (c.Stage == stage || c.Stage == "") && c.LayoutBytes > 0).ToList();
        var definitions = Array(record, "constantBuffers").Where(b => BufferName(Name(b))).ToList();
        var rawBindings = Array(record, "constantBufferBindings")
            .Select(b => (Name: Name(b), Slot: Int(b, "slot"))).Where(b => b.Slot >= 0).Distinct().ToList();
        // 02D.9: common Unity bindings may name a buffer whose entire
        // definition is in the binary record. Keep the explicit program-local
        // binding authoritative, including invalid/ambiguous claims. A common
        // binding may fill only an unclaimed name AND slot, and only when the
        // local record contains exactly one matching definition.
        var sharedBindings = commonBindings.ValueKind == JsonValueKind.Array
            ? commonBindings.EnumerateArray().Select(b => (Name: Name(b), Slot: Int(b, "slot")))
                .Where(b => b.Slot >= 0 && b.Slot < 14).Distinct().ToList()
            : new List<(string Name, int Slot)>();
        var binds = rawBindings.Where(b => BufferName(b.Name)).ToList();
        foreach (var b in sharedBindings)
        {
            if (!BufferName(b.Name) || sharedBindings.Count(w => w.Slot == b.Slot) != 1 ||
                sharedBindings.Count(w => w.Name == b.Name) != 1 ||
                rawBindings.Any(w => w.Slot == b.Slot || w.Name == b.Name) ||
                definitions.Count(w => Name(w) == b.Name) != 1) continue;
            binds.Add(b);
        }
        if (!rawBindings.Any(b => b.Slot == 0 || b.Name == "$Globals") &&
            !sharedBindings.Any(b => b.Slot == 0 || b.Name == "$Globals") &&
            definitions.Any(b => Name(b) == "$Globals") && shared.Any(b => b.Name == "$Globals" && b.Slot == 0))
            binds.Add(("$Globals", 0));
        foreach (var bind in binds)
        {
            if (rawBindings.Count(b => b.Slot == bind.Slot) > 1 || binds.Count(b => b.Slot == bind.Slot) != 1 || binds.Count(b => b.Name == bind.Name) != 1) continue;
            var matching = definitions.Where(b => Name(b) == bind.Name).ToList();
            if (matching.Count != 1) continue;
            var def = matching[0];
            int bytes = Int(def, "size");
            if (bytes <= 0 || bytes > 65536) continue;
            var vars = new List<CbufferVariableMetadata>();
            var rawVars = Array(def, "variables").ToList();
            var localNames = rawVars.Select(Name).ToHashSet(StringComparer.Ordinal);
            foreach (var v in rawVars)
            {
                // 02D.5: 32-bit signed integer vectors share the float
                // byte layout. Other types and integer matrices stay unresolved.
                int type = Int(v, "serializedType");
                if (type is not (0 or 1)) continue;
                int rows = Int(v, "rows"), cols = Int(v, "columns"), count = Int(v, "arraySize", 0);
                bool matrix = v.TryGetProperty("isMatrix", out var m) && m.ValueKind == JsonValueKind.True;
                if (matrix && type != 0) continue;
                if (cols < 1 || cols > 4 || count < 0 || count > 4096 || (matrix ? rows != 4 || cols != 4 : rows != 1)) continue;
                var member = new CbufferVariableMetadata { Name = Name(v), Offset = Int(v, "offset"), SerializedType = type, Dim = cols, RowCount = matrix ? rows : 0, IsMatrix = matrix, ArraySize = count, FromBinaryRecord = true };
                if (Fits(member, bytes)) vars.Add(member);
            }
            // Common variables may be serialized separately from each record.
            // Skip a common member if a local record knows it (even if its
            // shape/type is not supported), or if it overlaps a local member.
            foreach (var cb in shared.Where(c => c.Name == bind.Name))
                foreach (var v in cb.Variables)
                    if (!localNames.Contains(v.Name) && Fits(v, bytes) && !vars.Any(w => w.Name == v.Name || Overlap(w, v)))
                        vars.Add((v.IsMatrix || v.RowCount > 0) ? new CbufferVariableMetadata
                        {
                            Name = v.Name, Offset = v.Offset, SerializedType = v.SerializedType,
                            Dim = v.Dim, RowCount = v.RowCount, IsMatrix = v.IsMatrix,
                            ArraySize = v.ArraySize, FromBinaryRecord = v.FromBinaryRecord,
                            FromRecoveredCommonLayout = true,
                        } : v);
            // Ambiguous local names/ranges are not interpreted as valid data.
            var unique = vars.Where(v => vars.Count(w => w.Name == v.Name) == 1 && !vars.Any(w => !ReferenceEquals(w,v) && Overlap(w,v))).OrderBy(v => v.Offset).ToList();
            result.Add(new CbufferMetadata { Name = bind.Name, Slot = bind.Slot, Stage = stage, LayoutBytes = bytes, Variables = unique,
                StaticStructureArray = rawVars.Count == 0 && vars.Count == 0 && bind.Slot < 14
                    ? ParseStaticStructureArray(def, bind.Name, bytes) : null });
        }
        return result;
    }

    private static bool Overlap(CbufferVariableMetadata a, CbufferVariableMetadata b) => (long)a.Offset < (long)b.Offset + b.SizeBytes && (long)b.Offset < (long)a.Offset + a.SizeBytes;
}
