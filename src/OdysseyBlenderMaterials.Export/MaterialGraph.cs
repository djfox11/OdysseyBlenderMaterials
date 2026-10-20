using System.Text.Json.Nodes;
using OdysseyBlenderMaterials.Trace;

namespace OdysseyBlenderMaterials.Export;

/// <summary>
/// A traced material program as data for the Blender node generator: the expression DAG (each node with its component
/// count), and the channels the generator wires up:
/// <list type="bullet">
/// <item><c>lightBuf</c>: what the material writes to the light buffer (image-based light, emission, forward terms), and
/// <c>lightAlpha</c> its alpha (what translucent materials blend by). alRenderCloudLayer writes the same as oColor.</item>
/// <item><c>baseColor</c>, <c>normal</c> (world space, before octahedral encoding), and <c>roughness</c>/<c>metalness</c>
/// recovered from the G-buffer's 4-bit packing, quantised as the deferred pass reads them</item>
/// <item><c>discard</c>: conditions under which the pixel is discarded (alpha test)</item>
/// </list>
/// </summary>
public static class MaterialGraph
{
    private static readonly HashSet<string> Directions = ["Nw", "Tw", "Bw", "Pw", "Pv", "Nv", "Tv", "Bv"];

    public sealed record Channels(Dictionary<string, Expr> Values, List<Expr> Discards, List<string> Notes);

    public static Channels Extract(MaterialTrace trace)
    {
        var values = new Dictionary<string, Expr>(StringComparer.Ordinal);
        var notes = new List<string>();
        var outputs = trace.Outputs.ToDictionary(o => o.Name, o => o.Value, StringComparer.Ordinal);

        Expr? Vector(string name)
        {
            if (outputs.TryGetValue(name + ".xyz", out var v))
                return v;
            if (outputs.TryGetValue(name + ".x", out var x) && outputs.TryGetValue(name + ".y", out var y) && outputs.TryGetValue(name + ".z", out var z))
                return Ex.Call("vec3", [x, y, z]);
            return null;
        }

        if (Vector("oLightBuf") is { } light)
            values["lightBuf"] = light;
        if (outputs.TryGetValue("oLightBuf.w", out var lightAlpha))
            values["lightAlpha"] = lightAlpha;
        // alRenderCloudLayer draws straight to the colour target: its colour is lit already, blended by its alpha.
        if (!values.ContainsKey("lightBuf") && Vector("oColor") is { } color)
        {
            values["lightBuf"] = color;
            if (outputs.TryGetValue("oColor.w", out var colorAlpha))
                values["lightAlpha"] = colorAlpha;
        }
        if (Vector("oBaseColor") is { } baseColor)
            values["baseColor"] = baseColor;
        if (outputs.TryGetValue("oBaseColor.w", out var packed))
        {
            var (roughness, metalness) = UnpackRoughnessMetalness(packed);
            if (roughness != null)
                values["roughness"] = roughness;
            else
                notes.Add("roughness: packing not recognised in oBaseColor.w");
            if (metalness != null)
                values["metalness"] = metalness;
        }
        if (outputs.TryGetValue("oWorldNrm.x", out var encoded))
        {
            if (OctahedralSource(encoded) is { } normal)
                values["normal"] = normal;
            else
                notes.Add("normal: octahedral encoding not recognised in oWorldNrm");
        }
        return new Channels(values, trace.Discards.ToList(), notes);
    }

    /// <summary>
    /// oBaseColor.w = (trunc(r·15) &lt;&lt; 4 | trunc(m·15)) / 255. Returns the quantised values the deferred pass reads,
    /// max(trunc(x·15), 0) / 15, reusing the trace's own nodes.
    /// </summary>
    private static (Expr? Roughness, Expr? Metalness) UnpackRoughnessMetalness(Expr packed)
    {
        var nodes = ExprWalk.PostOrder([packed]);
        var shift = nodes.OfType<Binary>().FirstOrDefault(b => b.Op == "<<" && Ex.Is(b.Right, 4));
        if (shift == null)
            return (null, null);
        var inShift = ExprWalk.PostOrder([shift.Left]).ToHashSet(ReferenceEqualityComparer.Instance);
        var quantised = nodes.OfType<Call>().Where(c => c.Function == "max" && c.Args is [Call { Function: "trunc" }, Const { Value: 0 }]).ToList();
        Expr Level(Call max) => Ex.Binary("/", max, Ex.Num(15));
        var roughness = quantised.FirstOrDefault(inShift.Contains);
        var metalness = quantised.FirstOrDefault(q => !inShift.Contains(q));
        return (roughness != null ? Level(roughness) : null, metalness != null ? Level(metalness) : null);
    }

    /// <summary>The vector an octahedral encoding starts from: the V in the select on <c>V.z &lt; 0</c>.</summary>
    private static Expr? OctahedralSource(Expr encoded) =>
        ExprWalk.PostOrder([encoded]).OfType<Select>()
            .Select(s => s.Condition is Binary { Op: "<", Left: Swizzle { Mask: "z" } z, Right: Const { Value: 0 } } ? z.Vector : null)
            .FirstOrDefault(v => v != null);

    /// <summary>The DAG under <paramref name="roots"/> as JSON nodes in dependency order; returns each root's node id.</summary>
    public static (JsonArray Nodes, List<int> RootIds) Serialise(IReadOnlyList<Expr> roots, Func<string, string> samplerSymbol)
    {
        var order = ExprWalk.PostOrder(roots);
        var vectorLeaves = order.OfType<Swizzle>().Select(s => s.Vector).OfType<Leaf>().Select(l => l.Name).ToHashSet(StringComparer.Ordinal);
        var ids = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
        var widths = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
        var nodes = new JsonArray();
        foreach (var e in order)
        {
            int Id(Expr child) => ids[child];
            int W(Expr child) => widths[child];
            JsonObject node;
            int width;
            switch (e)
            {
                case Const c:
                    node = new JsonObject { ["k"] = "const", ["v"] = c.Value };
                    width = 1;
                    break;
                case Leaf { Name: var name } when name.StartsWith("sampler:", StringComparison.Ordinal):
                    node = new JsonObject { ["k"] = "sampler", ["n"] = samplerSymbol(name["sampler:".Length..]) };
                    width = 0;
                    break;
                case Leaf l:
                    node = new JsonObject { ["k"] = "leaf", ["n"] = l.Name };
                    width = LeafWidth(l.Name, vectorLeaves);
                    break;
                case Swizzle s:
                    node = new JsonObject { ["k"] = "swz", ["a"] = Id(s.Vector), ["m"] = s.Mask };
                    width = s.Mask.Length;
                    break;
                case Unary u:
                    node = new JsonObject { ["k"] = "un", ["op"] = u.Op, ["a"] = Id(u.Operand) };
                    width = W(u.Operand);
                    break;
                case Binary b:
                    node = new JsonObject { ["k"] = "bin", ["op"] = b.Op, ["a"] = Id(b.Left), ["b"] = Id(b.Right) };
                    width = Math.Max(W(b.Left), W(b.Right));
                    break;
                case Select s:
                    node = new JsonObject { ["k"] = "sel", ["c"] = Id(s.Condition), ["t"] = Id(s.WhenTrue), ["f"] = Id(s.WhenFalse) };
                    width = Math.Max(W(s.WhenTrue), W(s.WhenFalse));
                    break;
                case Call c:
                    node = new JsonObject { ["k"] = "call", ["f"] = c.Function, ["a"] = new JsonArray(c.Args.Select(a => (JsonNode)Id(a)).ToArray()) };
                    width = CallWidth(c, W);
                    break;
                default:
                    throw new NotSupportedException(e.GetType().Name);
            }
            node["w"] = width;
            ids[e] = nodes.Count;
            widths[e] = width;
            nodes.Add(node);
        }
        return (nodes, roots.Select(r => ids[r]).ToList());
    }

    private static int LeafWidth(string name, HashSet<string> vectorLeaves)
    {
        string root = name.EndsWith("_n", StringComparison.Ordinal) ? name[..^2] : name;
        if (Directions.Contains(root))
            return 3;
        if (name == "Pc")
            return 4;
        return vectorLeaves.Contains(name) ? 4 : 1;
    }

    private static int CallWidth(Call c, Func<Expr, int> width)
    {
        string f = c.Function;
        if (f.StartsWith("texture", StringComparison.Ordinal) || f.StartsWith("texel", StringComparison.Ordinal))
            return 4;
        if (f.Length == 4 && f.StartsWith("vec", StringComparison.Ordinal) || f.Length == 5 && f[1..].StartsWith("vec", StringComparison.Ordinal))
            return f[^1] - '0';
        return f switch
        {
            "dot" or "length" or "loadElement" or "index" => 1,
            "mulDir" => 3,
            "mulPoint" => c.Args[0] is Leaf { Name: "projView" } ? 4 : 3,
            "cross" => 3,
            _ => c.Args.Count == 0 ? 1 : c.Args.Max(width),
        };
    }
}
