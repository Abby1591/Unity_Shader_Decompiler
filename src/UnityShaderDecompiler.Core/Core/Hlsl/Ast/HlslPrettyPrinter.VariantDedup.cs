using System.Text;
using System.Text.RegularExpressions;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

public static partial class HlslPrettyPrinter
{
    // Unity consumes entry-point pragmas for the whole HLSLPROGRAM, not
    // separately for each HLSL preprocessor branch. Emit once per pass.
    private static void PrintRecoveredEntryPragmas(StringBuilder sb, HlslPassNode pass)
    {
        var stages = pass.Functions().Select(f => f.Stage).ToHashSet();
        foreach (var v in pass.Variants)
            foreach (var f in new[] { v.VertexFunction, v.FragmentFunction,
                v.GeometryFunction, v.HullFunction, v.DomainFunction, v.ComputeFunction })
                if (f is not null) stages.Add(f.Stage);
        foreach (var (stage, pragma) in new[] {
            (HlslShaderStage.Vertex, "vertex vert"),
            (HlslShaderStage.Fragment, "fragment frag"),
            (HlslShaderStage.Geometry, "geometry geom"),
            (HlslShaderStage.Hull, "hull hull"),
            (HlslShaderStage.Domain, "domain domain"),
            (HlslShaderStage.Compute, "kernel comp") })
            if (stages.Contains(stage)) sb.Append("            #pragma ").Append(pragma).Append('\n');
    }

    // Only canonicalize the generated struct identifiers in their known
    // syntactic positions. No register names, field names, resource names,
    // literals, semantics, macros or executable expressions are normalized.
    // Any unfamiliar use keeps the original text as its comparison key.
    internal static string RecoveredVariantBodyKey(string body)
    {
        // In multiline mode, $ matches before LF, not before CRLF.
        // Normalize only the comparison input, never the emitted body.
        string comparisonBody = body.Replace("\r\n", "\n", StringComparison.Ordinal);
        const string generated = @"program[0-9]+(?:Input|Output)";
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(comparisonBody, @"(?m)^\s*struct (" + generated + @")[ \t]*$"))
        {
            string name = m.Groups[1].Value;
            if (!names.TryAdd(name, "<recovered-type:" + names.Count + ">")) return "raw\0" + body;
        }
        if (names.Count == 0 || body.Contains("<recovered-type:", StringComparison.Ordinal)) return "raw\0" + body;
        string key = Regex.Replace(comparisonBody, @"(?m)^\s*struct (" + generated + @")[ \t]*$", m =>
            m.Value.Replace(m.Groups[1].Value, names[m.Groups[1].Value], StringComparison.Ordinal));
        // The ordinary vertex/fragment entry-point form emitted by PrintFunction.
        key = Regex.Replace(key, @"(?m)^[ \t]*(?:" + generated + @"|void) (?:vert|frag)\((?:" + generated + @" i)?\)[ \t]*$", m =>
            Regex.Replace(m.Value, @"\b" + generated + @"\b", n => names.GetValueOrDefault(n.Value, n.Value)));
        key = Regex.Replace(key, @"(?m)^[ \t]*(" + generated + @") o = \(\1\)0;[ \t]*$", m =>
            names.TryGetValue(m.Groups[1].Value, out var canonical)
                ? m.Value.Replace(m.Groups[1].Value, canonical, StringComparison.Ordinal) : m.Value);
        if (Regex.IsMatch(key, @"\b" + generated + @"\b")) return "raw\0" + body;
        return "normalized\0" + key;
    }

    // Preserve the original ordered first-match predicate semantics. Only
    // adjacent equal bodies may combine, and only the trailing run equal to
    // the fallback may vanish. Never discard an earlier equal-to-base branch
    // that can shadow a different later branch. All keyword declarations and
    // AST variant/program associations remain intact.
    internal static int WriteRecoveredVariantBodies(StringBuilder sb,
        IReadOnlyList<(string Condition, string Body)> variants, string baseBody)
    {
        if (variants.Count == 0)
        {
            sb.Append(baseBody);
            return 0;
        }
        string baseKey = RecoveredVariantBodyKey(baseBody);
        var keys = variants.Select(v => RecoveredVariantBodyKey(v.Body)).ToArray();
        int end = variants.Count;
        while (end > 0 && keys[end - 1] == baseKey) end--;
        int groups = 0;
        for (int i = 0; i < end; )
        {
            int next = i + 1;
            while (next < end && keys[next] == keys[i]) next++;
            string condition = next == i + 1 ? variants[i].Condition : string.Join(" || ",
                variants.Skip(i).Take(next - i).Select(v => "(" + v.Condition + ")"));
            sb.Append("            ").Append(groups == 0 ? "#if " : "#elif ").Append(condition).Append('\n');
            sb.Append(variants[i].Body);
            groups++;
            i = next;
        }
        int removed = variants.Count - groups;
        if (removed > 0)
        {
            // Put the diagnostic before the fallback body, after any
            // remaining ordered branches.
            if (groups > 0) sb.Append("            #else\n");
            sb.Append("            // Recovery: ").Append(removed).Append(" identical variant body/bodies shared; keyword declarations retained.\n");
        }
        else if (groups > 0) sb.Append("            #else\n");
        sb.Append(baseBody);
        if (groups > 0) sb.Append("            #endif\n");
        return removed;
    }
}
