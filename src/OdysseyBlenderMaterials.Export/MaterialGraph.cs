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
        // Forward translucent materials (water, glass) read the scene behind them from the frame buffer. Their light
        // buffer is own light + transmission · behind: split it, so Blender's transparency can show the scene through.
        if (values.TryGetValue("lightBuf", out var withScene) && Samples(withScene, FrameBuffer))
        {
            var dark = WithSample(withScene, FrameBuffer, 0);
            values["lightBuf"] = dark;
            values["transmission"] = Coefficient(withScene, FrameBuffer)
                                     ?? Ex.Binary("-", WithSample(withScene, FrameBuffer, 1), dark);
            notes.Add("the scene behind (cFrameBufferTex) shows through as transmission, without its refraction offset");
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

    private const string FrameBuffer = "sampler:cFrameBufferTex";

    private static bool Samples(Expr root, string sampler) => ExprWalk.PostOrder([root]).Any(e => IsSample(e, sampler));

    private static bool IsSample(Expr e, string sampler) =>
        e is Call { Function: var f } call && f.StartsWith("texture", StringComparison.Ordinal)
        && call.Args.Count > 0 && call.Args[0] is Leaf { Name: var name } && name == sampler;

    /// <summary><paramref name="root"/> with every sample of <paramref name="sampler"/> read as a constant (all
    /// components), folded through.</summary>
    private static Expr WithSample(Expr root, string sampler, double value) =>
        ExprWalk.Replace(root, e => IsSample(e, sampler) ? Ex.Num(value) : null);

    /// <summary>
    /// The coefficient of <paramref name="sampler"/>'s sample in <paramref name="e"/>, when e is linear in it (sums,
    /// differences, products with one side free of it, and the light buffer's outer clamp); null otherwise.
    /// </summary>
    private static Expr? Coefficient(Expr e, string sampler)
    {
        if (!ExprWalk.PostOrder([e]).Any(n => IsSample(n, sampler)))
            return Ex.Num(0);
        switch (e)
        {
            case Call call when IsSample(call, sampler):
                return Ex.Num(1);
            case Swizzle s:
                return Coefficient(s.Vector, sampler);
            case Unary { Op: "-" } u:
                return Coefficient(u.Operand, sampler) is { } inner ? Ex.Unary("-", inner) : null;
            case Binary { Op: "+" or "-" } b:
                return Coefficient(b.Left, sampler) is { } left && Coefficient(b.Right, sampler) is { } right
                    ? Ex.Binary(b.Op, left, right)
                    : null;
            case Binary { Op: "*" } m:
            {
                bool inLeft = ExprWalk.PostOrder([m.Left]).Any(n => IsSample(n, sampler));
                bool inRight = ExprWalk.PostOrder([m.Right]).Any(n => IsSample(n, sampler));
                if (inLeft && inRight)
                    return null;
                return inLeft
                    ? Coefficient(m.Left, sampler) is { } cl ? Ex.Binary("*", cl, m.Right) : null
                    : Coefficient(m.Right, sampler) is { } cr ? Ex.Binary("*", m.Left, cr) : null;
            }
            // max(0, min(x, 2048)): the light buffer's clamp, linear inside its range.
            case Call { Function: "max", Args: [Const { Value: 0 }, Call { Function: "min", Args: [var x, Const] }] }:
                return Coefficient(x, sampler);
            default:
                return null;
        }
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
