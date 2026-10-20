using System.Text;
using BfresLibrary;
using ShaderLibrary;

namespace OdysseyBlenderMaterials.Trace;

/// <summary>Formats a <see cref="MaterialTrace"/> as text: options, textures, uniforms, notes, then the traced program.</summary>
public static class TraceReport
{
    /// <summary>The material's options that differ from the shader model's defaults, in stored order.</summary>
    public static IEnumerable<(string Name, string Value)> NonDefaultOptions(ShaderModel model, Material material)
    {
        var options = material.ShaderAssign.ShaderOptions;
        for (int i = 0; i < options.Count; i++)
        {
            string key = options.GetKey(i), value = options[i].String;
            if (model.StaticOptions.ContainsKey(key) && model.StaticOptions[key].DefaultChoice != value)
                yield return (key, value);
        }
    }

    private static string FormatValues(IReadOnlyList<float> values) => values.Count switch
    {
        0 => "?",
        1 => ExprPrinter.FormatNumber(values[0]),
        _ => "(" + string.Join(", ", values.Select(v => ExprPrinter.FormatNumber(v))) + ")",
    };

    public static string Format(string title, MaterialTrace trace, ShaderModel model, Material material, bool includeVertex)
    {
        var text = new StringBuilder();
        text.AppendLine($"# {title}: program {trace.ProgramIndex}");
        text.AppendLine();
        text.AppendLine("## Options (non-default)");
        foreach (var (key, value) in NonDefaultOptions(model, material))
            text.AppendLine($"  {key}={value}");
        text.AppendLine();
        text.AppendLine("## Textures");
        foreach (var t in trace.Textures)
            text.AppendLine($"  {t.Symbol,-28} {t.MaterialSampler ?? "-",-6} {t.Texture ?? "(engine)"}");
        text.AppendLine();
        text.AppendLine("## Material uniforms read");
        foreach (var u in trace.MaterialUniforms)
            text.AppendLine($"  {u.Name} = {FormatValues(u.Values)}");
        if (trace.OpaqueVaryings.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("## Varyings not inlined");
            foreach (var (name, description) in trace.OpaqueVaryings.OrderBy(p => p.Key, StringComparer.Ordinal))
                text.AppendLine($"  {name}: {description}");
        }
        if (trace.Notes.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("## Notes");
            foreach (var note in trace.Notes)
                text.AppendLine("  " + note);
        }
        text.AppendLine();
        text.AppendLine("## Fragment");
        var roots = trace.Outputs.ToList();
        for (int i = 0; i < trace.Discards.Count; i++)
            roots.Add(($"discard[{i}] if", trace.Discards[i]));
        text.Append(ExprPrinter.Print(roots));
        if (includeVertex)
        {
            text.AppendLine();
            text.AppendLine("## Vertex");
            text.Append(ExprPrinter.Print(trace.VertexOutputs));
        }
        return text.ToString();
    }
}
