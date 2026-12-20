using System.Text;

namespace UnityShaderDecompiler.Core.Hlsl.Ast;

public static partial class HlslPrettyPrinter
{
    private static void PrintExactVariantProgram(StringBuilder sb, HlslPassNode pass,
        bool fuseTemps, bool stripRegisterBindings)
    {
        sb.Append("            HLSLPROGRAM\n");
        sb.Append("            // Recovery 03C: experimental exact pairs, not original keyword pragma reconstruction.\n");
        if (pass.Target != HlslShaderTarget.None)
        {
            int target = (int)pass.Target;
            sb.Append("            #pragma target ").Append(target / 10).Append('.').Append(target % 10).Append('\n');
        }
        sb.Append("            #pragma vertex vert\n            #pragma fragment frag\n");
        if (pass.ExactVariantCases.Any(c => c.Body.HullFunction is not null)) sb.Append("            #pragma hull hull\n            #pragma domain domain\n");
        if (pass.ExactVariantCases.Any(c => c.Body.GeometryFunction is not null)) sb.Append("            #pragma geometry geom\n");
        string Render(HlslExactVariantCase c)
        {
            var body = c.Body;
            var text = new StringBuilder();
            var renames = BuildCbufferRenameMap(body);
            foreach (var resource in body.Resources)
                PrintExactVariantResource(text, body, resource, stripRegisterBindings, renames);
            PrintStageFunctions(text, body.VertexFunction, body.FragmentFunction, body.GeometryFunction, body.HullFunction, body.DomainFunction, null,
                body.Structs, body, fuseTemps, renames);
            return text.ToString();
        }
        if (pass.ExactVariantProbe is not null)
        {
            var c = pass.ExactVariantCases.Single();
            sb.Append(c.IsProjected ? "            // Experimental projected probe " : "            // Exact probe ").Append(c.Ordinal).Append(": VS=").Append(c.VertexIndex)
              .Append(" PS=").Append(c.FragmentIndex).Append(" keywords: ").AppendJoin(' ', c.Keywords).Append('\n');
            sb.Append(Render(c));
        }
        else
        {
            // Render actual complete HLSL (resources included), then group only
            // equivalent text, using the existing conservative struct-name key.
            // Never use a candidate body hash as proof of equivalent HLSL.
            var groups = new Dictionary<string, (string Body, List<HlslExactVariantCase> Cases)>(StringComparer.Ordinal);
            foreach (var c in pass.ExactVariantCases)
            {
                string body = Render(c);
                string key = RecoveredVariantBodyKey(body);
                if (!groups.TryGetValue(key, out var group))
                {
                    group = (body, new List<HlslExactVariantCase>());
                    groups.Add(key, group);
                }
                group.Cases.Add(c);
            }
            WriteExactVariantGroups(sb, groups.Values);
        }
        sb.Append("            ENDHLSL\n");
    }

    internal static void WriteExactVariantGroups(StringBuilder sb,
        IEnumerable<(string Body, List<HlslExactVariantCase> Cases)> groups)
    {
        int count = 0;
        foreach (var group in groups)
        {
            foreach (var c in group.Cases)
                sb.Append(c.IsProjected ? "            // Experimental projected case " : "            // Exact case ").Append(c.Ordinal).Append(": VS=").Append(c.VertexIndex)
                  .Append(" PS=").Append(c.FragmentIndex).Append('\n');
            sb.Append("            ").Append(count++ == 0 ? "#if " : "#elif ")
              .AppendJoin(" || ", group.Cases.Select(c => "(" + c.Guard + ")")).Append('\n');
            sb.Append(group.Body);
        }
        if (count == 0) throw new InvalidOperationException("No exact variant body to emit.");
        sb.Append("            #else\n            #error RECOVERY_03C_UNRESOLVED_KEYWORD_STATE\n            #endif\n");
    }
}
