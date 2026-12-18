using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace UnityShaderDecompiler.Core.DXBC.Metadata;

/// <summary>
/// Deserializes metadata.json produced by Stage 0.2 (libs/metadata.py).
/// Kept loose (JsonElement-backed) rather than strict POCOs, since the
/// upstream Unity SerializedShader schema isn't fully pinned down yet —
/// callers should treat missing fields as "unknown", not an error.
/// </summary>
public sealed class ShaderMetadata
{
    public string Name { get; init; } = "";
    public List<ShaderProperty> Properties { get; init; } = new();
    public List<SubShaderMetadata> SubShaders { get; init; } = new();
    public string Fallback { get; init; } = "";
    public string CustomEditor { get; init; } = "";
    public List<string> Keywords { get; init; } = new();
    public List<string> Dependencies { get; init; } = new();
    public JsonElement Raw { get; init; }

    public static ShaderMetadata Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement.Clone();

        var meta = new ShaderMetadata
        {
            Name = GetString(root, "name"),
            Fallback = GetString(root, "fallback"),
            CustomEditor = GetString(root, "customEditor"),
            Dependencies = GetDependencies(root),
            Raw = root,
        };

        if (root.TryGetProperty("keywords", out var kw) && kw.ValueKind == JsonValueKind.Array)
        {
            foreach (var k in kw.EnumerateArray())
                if (k.ValueKind == JsonValueKind.String)
                    meta.Keywords.Add(k.GetString() ?? "");
        }

        if (root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in props.EnumerateArray())
                meta.Properties.Add(ShaderProperty.From(p));
        }

        if (root.TryGetProperty("subShaders", out var subs) && subs.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in subs.EnumerateArray())
                meta.SubShaders.Add(SubShaderMetadata.From(s, root.TryGetProperty("parameterRecords", out var records) ? records : default));
        }

        return meta;
    }

    private static string GetString(JsonElement el, string key) =>
        el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    // metadata.py passes m_Dependencies through untouched, and its shape
    // isn't pinned down yet (could be a plain string array, or an array of
    // {"first": key, "second": value} pairs like Unity's other paired
    // structures) — handle both rather than guessing wrong and crashing.
    private static List<string> GetDependencies(JsonElement root)
    {
        var result = new List<string>();
        if (!root.TryGetProperty("dependencies", out var deps) || deps.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var d in deps.EnumerateArray())
        {
            if (d.ValueKind == JsonValueKind.String)
            {
                result.Add(d.GetString() ?? "");
            }
            else if (d.ValueKind == JsonValueKind.Object)
            {
                string? second = d.TryGetProperty("second", out var s) ? s.GetString() : null;
                result.Add(second ?? d.ToString());
            }
        }

        return result;
    }
}

public sealed class ShaderProperty
{
    public string Name { get; init; } = "";
    public string? Description { get; init; }
    public string? Type { get; init; }
    public JsonElement? DefaultValue { get; init; }

    // Default value, parsed once here into a typed component array. Unity
    // serializes it as four scalar slots (m_DefValue_0_..3_); metadata.py
    // shapes them into {"x":..,"y":..,"z":..,"w":..}, which this turns into
    // float[4]. Consumers should use this, not touch DefaultValue's JSON.
    public float[] DefaultComponents { get; init; } = Array.Empty<float>();

    public List<string> Attributes { get; init; } = new();

    // ShaderPropertyFlags bits (HideInInspector, Normal, HDR, ...) that have
    // no m_Attributes entry.
    public int Flags { get; init; }

    // Texture properties only: m_DefTexture's default name ("white", "bump")
    // and UnityEngine.Rendering.TextureDimension value.
    public string? DefaultTextureName { get; init; }
    public int? TextureDimension { get; init; }

    public static ShaderProperty From(JsonElement el) => new()
    {
        Name = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
        Description = el.TryGetProperty("description", out var d) ? d.GetString() : null,
        Type = el.TryGetProperty("type", out var t) ? t.ToString() : null,
        DefaultValue = el.TryGetProperty("defaultValue", out var v) ? v : null,
        DefaultComponents = ParseDefaultComponents(el),
        Attributes = el.TryGetProperty("attributes", out var attrs) && attrs.ValueKind == JsonValueKind.Array
            ? attrs.EnumerateArray().Select(a => a.ToString()).ToList()
            : new List<string>(),
        DefaultTextureName = el.TryGetProperty("defaultTextureName", out var tn) ? tn.GetString() : null,
        TextureDimension = el.TryGetProperty("textureDimension", out var td) && td.ValueKind == JsonValueKind.Number
            ? td.GetInt32()
            : null,
        Flags = el.TryGetProperty("flags", out var fl) && fl.ValueKind == JsonValueKind.Number
            ? fl.GetInt32()
            : 0,
    };

    private static float[] ParseDefaultComponents(JsonElement el)
    {
        if (!el.TryGetProperty("defaultValue", out var dv) || dv.ValueKind != JsonValueKind.Object)
            return Array.Empty<float>();

        var comps = new float[4];
        for (int i = 0; i < 4; i++)
        {
            string key = i switch { 0 => "x", 1 => "y", 2 => "z", _ => "w" };
            if (dv.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number)
                comps[i] = v.GetSingle();
        }
        return comps;
    }
}

public sealed class SubShaderMetadata
{
    public Dictionary<string, string> Tags { get; init; } = new();
    public int? Lod { get; init; }
    public List<PassMetadata> Passes { get; init; } = new();

    public static SubShaderMetadata From(JsonElement el, JsonElement parameterRecords = default)
    {
        var result = new SubShaderMetadata
        {
            Lod = el.TryGetProperty("lod", out var lod) && lod.ValueKind == JsonValueKind.Number
                ? lod.GetInt32()
                : null,
        };

        if (el.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
            foreach (var t in tags.EnumerateObject())
                result.Tags[t.Name] = t.Value.ToString();

        if (el.TryGetProperty("passes", out var passes) && passes.ValueKind == JsonValueKind.Array)
            foreach (var p in passes.EnumerateArray())
                result.Passes.Add(PassMetadata.From(p, parameterRecords));

        return result;
    }
}

public sealed class PassMetadata
{
    public string Name { get; init; } = "";

    // UsePass target ("Shader/Pass"); empty for an ordinary pass. The pass
    // has no programs of its own, so this is the only body it can emit.
    public string UsePass { get; init; } = "";

    // Serialized pass type: 0 normal, 1 UsePass, 2 GrabPass.
    public int Type { get; init; }

    // GrabPass texture name; empty for other passes (and for a bare
    // GrabPass, where Unity's default is _GrabTexture).
    public string TextureName { get; init; } = "";
    public Dictionary<string, string> Tags { get; init; } = new();
    public JsonElement RenderState { get; init; }

    // Per-pass cbuffer layout recovered from Unity's serialized shader
    // (m_CommonParameters) — the substitute for the RDEF chunk Unity
    // strips from shipped bytecode. Keyed by register slot.
    public List<CbufferMetadata> ConstantBuffers { get; init; } = new();

    // Stage name -> indices into the blob's flat subprogram array. Unity
    // serializes these per pass (m_PlayerSubPrograms[].m_BlobIndex); they are
    // what makes "this pass uses that compiled program" explicit, instead of
    // guessing the association from the serialization order.
    public Dictionary<string, List<int>> ProgramIndices { get; } = new();

    // Explicit pass/stage/program mappings exported from Unity parameter records.
    public Dictionary<(string Stage, int Index), List<TextureBindingMetadata>> ProgramTextureBindings { get; } = new();

    public Dictionary<(string Stage, int Index), List<TextureBindingMetadata>> ProgramBufferBindings { get; } = new();

    public Dictionary<(string Stage, int Index), List<CbufferMetadata>> ProgramConstantBuffers { get; } = new();

    public static PassMetadata From(JsonElement el, JsonElement parameterRecords = default)
    {
        var result = new PassMetadata
        {
            Name = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            UsePass = el.TryGetProperty("useName", out var u) ? u.GetString() ?? "" : "",
            Type = el.TryGetProperty("type", out var pt) && pt.ValueKind == JsonValueKind.Number ? pt.GetInt32() : 0,
            TextureName = el.TryGetProperty("textureName", out var tn) ? tn.GetString() ?? "" : "",
            RenderState = el.TryGetProperty("renderState", out var rs) ? rs : default,
        };

        if (el.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
            foreach (var t in tags.EnumerateObject())
                result.Tags[t.Name] = t.Value.ToString();

        if (el.TryGetProperty("programs", out var programs) && programs.ValueKind == JsonValueKind.Object)
            foreach (var stage in programs.EnumerateObject())
                if (stage.Value.TryGetProperty("blobIndices", out var indices)
                    && indices.ValueKind == JsonValueKind.Array)
                    result.ProgramIndices[stage.Name] = indices
                        .EnumerateArray()
                        .Where(i => i.ValueKind == JsonValueKind.Number)
                        .Select(i => i.GetInt32())
                        .ToList();

        if (el.TryGetProperty("programBindings", out var bindings) && bindings.ValueKind == JsonValueKind.Object)
            foreach (var stage in bindings.EnumerateObject())
                if (stage.Value.ValueKind == JsonValueKind.Object)
                    foreach (var entry in stage.Value.EnumerateObject())
                        if (int.TryParse(entry.Name, out int index) && entry.Value.ValueKind == JsonValueKind.Object)
                        {
                            if (entry.Value.TryGetProperty("textures", out var textures) && textures.ValueKind == JsonValueKind.Array)
                                result.ProgramTextureBindings[(stage.Name, index)] = textures.EnumerateArray()
                                    .Select(TextureBindingMetadata.From).Where(t => t.Slot >= 0 && t.Name.Length > 0).ToList();
                            if (entry.Value.TryGetProperty("buffers", out var buffers) && buffers.ValueKind == JsonValueKind.Array)
                                result.ProgramBufferBindings[(stage.Name, index)] = buffers.EnumerateArray()
                                    .Select(TextureBindingMetadata.From).Where(t => t.Slot >= 0 && t.Name.Length > 0)
                                    .GroupBy(t => t.Slot).Where(g => g.Select(t => t.Name).Distinct().Count() == 1)
                                    .Select(g => g.First()).ToList();
                        }

        if (el.TryGetProperty("constantBuffers", out var cbs) && cbs.ValueKind == JsonValueKind.Array)
            foreach (var cb in cbs.EnumerateArray())
                result.ConstantBuffers.Add(CbufferMetadata.From(cb));

        CbufferRecovery.Attach(result, el, parameterRecords);
        return result;
    }
}

public sealed class TextureBindingMetadata
{
    public string Name { get; init; } = "";
    public int Slot { get; init; } = -1;
    public int SamplerSlot { get; init; } = -1;

    public static TextureBindingMetadata From(JsonElement el) => new()
    {
        Name = el.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "",
        Slot = el.TryGetProperty("slot", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out int slot) ? slot : -1,
        SamplerSlot = el.TryGetProperty("samplerSlot", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int sampler) ? sampler : -1,
    };
}

/// <summary>One cbuffer in a pass: register slot -> name + variables.</summary>
public sealed class CbufferMetadata
{
    public int Slot { get; init; } = -1;
    // Stage this buffer is bound in (Vertex/Fragment/Geometry/...). Stages
    // bind their own cbuffer tables, so two different buffers can legally
    // share a slot number across stages (e.g. UnityPerDraw and $Globals
    // both at b0); "" means the buffer is shared across all stages.
    public string Stage { get; init; } = "";
    public string Name { get; init; } = "";
    public int LayoutBytes { get; init; }
    public List<CbufferVariableMetadata> Variables { get; init; } = new();
    // Parsed separately: only validated exact-pair emission enables this layout.
    internal CbufferVariableMetadata? StaticStructureArray { get; init; }
    // Per-stage declaration evidence, not the serialized array capacity.
    // Zero means no verified dynamic declaration. Never borrow another stage's extent.
    internal int VerifiedDynamicStructureSlots { get; init; }
    // 03H.14: a stage-local INSTANCING_ON program, verified dynamic DXBC
    // declaration and known Unity flexible built-in structure ABI. The
    // serialized two-element layout is NOT a runtime capacity in this mode.
    internal bool FlexibleInstanceStructure { get; init; }

    public static CbufferMetadata From(JsonElement el)
    {
        var result = new CbufferMetadata
        {
            Slot = el.TryGetProperty("slot", out var s) && s.ValueKind == JsonValueKind.Number
                ? s.GetInt32()
                : -1,
            Stage = el.TryGetProperty("stage", out var st) && st.ValueKind == JsonValueKind.String
                ? st.GetString() ?? ""
                : "",
            Name = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            LayoutBytes = el.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt32() : 0,
        };

        if (el.TryGetProperty("variables", out var vars) && vars.ValueKind == JsonValueKind.Array)
            foreach (var v in vars.EnumerateArray())
                result.Variables.Add(CbufferVariableMetadata.From(v));

        return result;
    }
}

/// <summary>A variable inside a cbuffer: byte offset + name + shape.</summary>
public sealed class CbufferVariableMetadata
{
    public string Name { get; init; } = "";
    public int Offset { get; init; }
    // Unity 2021 parameter type: 0 float, 1 signed int. Other types
    // retain the previous fallback until their layout is recovered.
    public int? SerializedType { get; init; }
    // Dynamic recovery needs actual local layout evidence, not a member
    // borrowed from another pass's common metadata.
    internal bool FromBinaryRecord { get; init; }
    // A real common layout admitted into a binary-backed program has the
    // same physical register convention. Do not label it as a binary record:
    // dynamic-array proof and extent recovery still require local provenance.
    internal bool FromRecoveredCommonLayout { get; init; }
    internal bool PhysicalMatrixColumns => (FromBinaryRecord || FromRecoveredCommonLayout) &&
        StructureArray is null && (IsMatrix || RowCount > 0) && RowCount == 4 &&
        (Dim == 4 || (FromRecoveredCommonLayout && Dim == 0));
    public string ScalarType => SerializedType == 1 && !IsMatrix && RowCount == 0 ? "int" : "float";
    public int Dim { get; init; }        // 1-4 for vectors (float/float2/float3/float4)
    public int RowCount { get; init; }   // 4 for float4x4 (matrices)
    public int ArraySize { get; init; }
    public bool IsMatrix { get; init; }

    internal CbufferStructureArray? StructureArray { get; init; }
    public int Rows => Math.Max(RowCount, 4);

    // Byte size of the variable (16 bytes per matrix row / 4 per vector
    // component, times the array length).
    public int SizeBytes => StructureArray is { } structure ? structure.Stride * ArraySize : (IsMatrix || RowCount > 0)
        ? Rows * 16 * Math.Max(1, ArraySize)
        : ArraySize > 0 ? (ArraySize - 1) * 16 + Math.Max(1, Dim) * 4
        : Math.Max(1, Dim) * 4;

    public string TypeName => StructureArray is { } structure ? structure.TypeName : (IsMatrix || RowCount > 0)
        ? (Rows == 4 ? "float4x4" : $"float{Rows}x4")
        : (Math.Max(1, Dim) switch
        {
            1 => ScalarType,
            2 => ScalarType + "2",
            3 => ScalarType + "3",
            _ => ScalarType + "4",
        });

    public static CbufferVariableMetadata From(JsonElement el) => new()
    {
        Name = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
        Offset = el.TryGetProperty("offset", out var o) && o.ValueKind == JsonValueKind.Number
            ? o.GetInt32()
            : 0,
        SerializedType = el.TryGetProperty("serializedType", out var ty) && ty.ValueKind == JsonValueKind.Number && ty.TryGetInt32(out int type) ? type : null,
        Dim = el.TryGetProperty("dim", out var d) && d.ValueKind == JsonValueKind.Number
            ? d.GetInt32()
            : 0,
        RowCount = el.TryGetProperty("rowCount", out var r) && r.ValueKind == JsonValueKind.Number
            ? r.GetInt32()
            : 0,
        ArraySize = el.TryGetProperty("arraySize", out var a) && a.ValueKind == JsonValueKind.Number
            ? a.GetInt32()
            : 0,
        IsMatrix = el.TryGetProperty("isMatrix", out var m) && m.ValueKind == JsonValueKind.True,
    };
}