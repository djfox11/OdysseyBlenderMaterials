using System.Text.RegularExpressions;

namespace OdysseyBlenderMaterials.Trace;

/// <summary>
/// Recognises what a vertex-shader output computes by evaluating it on random inputs (rigid skinning matrices, view and
/// projection) and comparing with known quantities. Recognised varyings become semantic inputs:
/// <list type="bullet">
/// <item><c>Nw</c>, <c>Tw</c>: skinned normal and tangent in world space; <c>Bw</c> = cross(normalize(Nw), normalize(Tw)) · aTangent0.w</item>
/// <item><c>Pw</c>, <c>Pv</c>, <c>Pc</c>: position in world, view and clip space; <c>Nv</c>, <c>Tv</c>, <c>Bv</c>: view-space directions</item>
/// <item><c>linearDepth</c>: (Pc.w − envView[22].x) · envView[22].w, the game's normalised linear depth</item>
/// </list>
/// Each can be negated, or normalised per vertex (<c>Nw_n</c>: normalised before interpolation, so it is an input of its
/// own). Skinning is set to one random rigid transform for every bone, so "world" means after skinning, whatever the skin
/// count.
/// </summary>
internal static partial class VaryingFingerprint
{
    private const int Trials = 3;

    /// <summary>The semantic expression for <paramref name="written"/>, or null if it matches nothing.</summary>
    public static Expr? Identify(Expr written)
    {
        List<(Expr Semantic, double[] Values)>? candidates = null;
        var values = new double[Trials];
        for (int trial = 0; trial < Trials; trial++)
        {
            var world = new World(trial);
            try
            {
                values[trial] = new NumericEvaluator(world.Leaf, world.Load).Eval(written) is [var v] ? v : double.NaN;
            }
            catch (NotSupportedException)
            {
                return null;
            }
            if (!double.IsFinite(values[trial]))
                return null;
            var table = world.Candidates();
            candidates ??= table.Select(c => (c.Semantic, new double[Trials])).ToList();
            for (int i = 0; i < table.Count; i++)
                candidates[i].Values[trial] = table[i].Value;
        }
        foreach (var (semantic, expected) in candidates!)
        {
            bool all = true;
            for (int t = 0; t < Trials && all; t++)
                all = Math.Abs(values[t] - expected[t]) <= 1e-4 * Math.Max(1, Math.Abs(expected[t]));
            if (all)
                return semantic;
        }
        return null;
    }

    /// <summary>
    /// <paramref name="written"/> with every largest subexpression that computes a known quantity (world normal, view
    /// position, …) replaced by it: for varyings that aren't one quantity themselves, such as per-vertex lighting.
    /// </summary>
    public static Expr Substitute(Expr written)
    {
        var memo = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance);
        return Visit(written);

        Expr Visit(Expr e)
        {
            if (memo.TryGetValue(e, out var done))
                return done;
            Expr result;
            if (e is Leaf or Const)
                result = e;
            else if (DependsOnGeometry(e) && Identify(e) is { } semantic)
                result = semantic;
            else
            {
                var kids = e.Children.Select(Visit).ToList();
                result = kids.Select((k, i) => ReferenceEquals(k, e.Children[i])).All(x => x) ? e : e switch
                {
                    Unary u => Ex.Unary(u.Op, kids[0]),
                    Binary b => Ex.Binary(b.Op, kids[0], kids[1]),
                    Select => Ex.Select(kids[0], kids[1], kids[2]),
                    Swizzle s => Ex.Swizzle(kids[0], s.Mask),
                    Call c => Ex.Call(c.Function, kids),
                    _ => e,
                };
            }
            return memo[e] = result;
        }
    }

    /// <summary>
    /// <paramref name="written"/> with the material's vertex displacement turned off (its displacement scales zero): what
    /// the varying computes on the undisplaced surface, as an importer's mesh is. Null when it has no displacement.
    /// </summary>
    public static Expr? WithoutDisplacement(Expr written)
    {
        bool found = false;
        var flat = ExprWalk.Replace(written, e =>
        {
            if (e is not Leaf leaf || !DisplacementScale().IsMatch(leaf.Name))
                return null;
            found = true;
            return Ex.Num(0);
        });
        return found ? flat : null;
    }

    [GeneratedRegex(@"^cMat\.displacement\d*_scale$")]
    private static partial Regex DisplacementScale();

    private static bool DependsOnGeometry(Expr e) =>
        ExprWalk.Leaves(e).Any(l => l.Name is "aNormal" or "aPosition" or "aTangent0");

    /// <summary>Diagnostics: the first trial's value and the closest candidates (or why evaluation failed).</summary>
    public static string Explain(Expr written)
    {
        var world = new World(0);
        double value;
        try
        {
            value = new NumericEvaluator(world.Leaf, world.Load).Eval(written) is [var v] ? v : double.NaN;
        }
        catch (NotSupportedException ex)
        {
            return "unsupported: " + ex.Message;
        }
        var closest = world.Candidates().OrderBy(c => Math.Abs(c.Value - value)).Take(3)
            .Select(c => $"{ExprPrinter.Inline(c.Semantic)}={ExprPrinter.FormatNumber(c.Value)}");
        return $"value {ExprPrinter.FormatNumber(value)}; closest {string.Join(", ", closest)}";
    }

    [GeneratedRegex(@"^(\w+)\[(\d+)\]$")]
    private static partial Regex RowLeaf();

    private sealed class World
    {
        private readonly int _seed;
        private readonly double[] _normal, _tangent, _position, _uv0, _uv1, _color;
        private readonly double[,] _model, _view, _invView, _projView;
        private readonly double[] _env22;

        public World(int seed)
        {
            _seed = seed;
            var rng = new Random(1234 + seed * 7919);
            double R(double scale = 1) => (rng.NextDouble() * 2 - 1) * scale;
            _normal = [R(), R(), R(), 0];
            _tangent = [R(), R(), R(), seed % 2 == 0 ? 1 : -1];
            _position = [R(50), R(50), R(50), 1];
            _uv0 = [R(), R(), 0, 0];
            _uv1 = [R(), R(), 0, 0];
            _color = [rng.NextDouble(), rng.NextDouble(), rng.NextDouble(), rng.NextDouble()];
            _model = Rigid(rng, 100);
            _view = Rigid(rng, 300);
            _invView = InvertRigid(_view);
            var projection = new double[4, 4];
            double n = 10, f = 10000, s = 1.7;
            projection[0, 0] = s * 0.6;
            projection[1, 1] = s;
            projection[2, 2] = -(f + n) / (f - n);
            projection[2, 3] = -2 * f * n / (f - n);
            projection[3, 2] = -1;
            _projView = new double[4, 4];
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++)
                    _projView[r, c] = projection[r, 0] * _view[0, c] + projection[r, 1] * _view[1, c] + projection[r, 2] * _view[2, c] + (c == 3 ? projection[r, 3] : 0);
            _env22 = [R(5), R(), R(), rng.NextDouble() * 0.01 + 0.0001];
        }

        private static double[,] Rigid(Random rng, double translation)
        {
            // Random rotation from a normalised quaternion, plus a translation: rows of a 3×4 matrix.
            double qx = rng.NextDouble() * 2 - 1, qy = rng.NextDouble() * 2 - 1, qz = rng.NextDouble() * 2 - 1, qw = rng.NextDouble() * 2 - 1;
            double len = Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
            (qx, qy, qz, qw) = (qx / len, qy / len, qz / len, qw / len);
            return new double[3, 4]
            {
                { 1 - 2 * (qy * qy + qz * qz), 2 * (qx * qy - qz * qw), 2 * (qx * qz + qy * qw), (rng.NextDouble() * 2 - 1) * translation },
                { 2 * (qx * qy + qz * qw), 1 - 2 * (qx * qx + qz * qz), 2 * (qy * qz - qx * qw), (rng.NextDouble() * 2 - 1) * translation },
                { 2 * (qx * qz - qy * qw), 2 * (qy * qz + qx * qw), 1 - 2 * (qx * qx + qy * qy), (rng.NextDouble() * 2 - 1) * translation },
            };
        }

        private static double[,] InvertRigid(double[,] m)
        {
            var inv = new double[3, 4];
            for (int r = 0; r < 3; r++)
            {
                for (int c = 0; c < 3; c++)
                    inv[r, c] = m[c, r];
                inv[r, 3] = -(m[0, r] * m[0, 3] + m[1, r] * m[1, 3] + m[2, r] * m[2, 3]);
            }
            return inv;
        }

        private static double[] Row(double[,] m, int r) => r < m.GetLength(0) ? [m[r, 0], m[r, 1], m[r, 2], m[r, 3]] : [0, 0, 0, 1];

        private double Hash(string name)
        {
            uint h = 2166136261;
            foreach (char ch in name + "#" + _seed)
                h = (h ^ ch) * 16777619;
            return 0.1 + (h % 100000) / 100000.0;
        }

        public double[] Leaf(Leaf leaf)
        {
            switch (leaf.Name)
            {
                case "aPosition": return _position;
                case "aNormal": return _normal;
                case "aTangent0": return _tangent;
                case "aTexCoord0": return _uv0;
                case "aTexCoord1": return _uv1;
                case "aColor": return _color;
                case "aBlendWeight": return [1, 0, 0, 0];
                case "aBlendIndex": return [0, 0, 0, 0];
            }
            var m = RowLeaf().Match(leaf.Name);
            if (m.Success)
            {
                int row = int.Parse(m.Groups[2].Value);
                double[]? values = m.Groups[1].Value switch
                {
                    "skel" => Row(_model, row % 3),
                    "shape" => row < 3 ? Row(_model, row) : [0, 0, 0, 0],
                    "view" => Row(_view, row),
                    "invView" => Row(_invView, row),
                    "projView" => [_projView[row, 0], _projView[row, 1], _projView[row, 2], _projView[row, 3]],
                    "envView" when row == 22 => _env22,
                    _ => null,
                };
                if (values != null)
                    return values;
            }
            // Anything else (material values, exposure, …) is an arbitrary but fixed number.
            return [Hash(leaf.Name)];
        }

        public double[] Load(string block, int row) => block switch
        {
            "MdlMtx" => Row(_model, row % 3),
            "Shp" => row < 3 ? Row(_model, row) : [0, 0, 0, 0],
            _ => [Hash(block + row + "x"), Hash(block + row + "y"), Hash(block + row + "z"), Hash(block + row + "w")],
        };

        private double[] Rotate(double[,] m, double[] v) =>
            [m[0, 0] * v[0] + m[0, 1] * v[1] + m[0, 2] * v[2], m[1, 0] * v[0] + m[1, 1] * v[1] + m[1, 2] * v[2], m[2, 0] * v[0] + m[2, 1] * v[1] + m[2, 2] * v[2]];

        private double[] Transform(double[,] m, double[] p) => Rotate(m, p).Select((x, i) => x + m[i, 3]).ToArray();

        private static double[] Normalise(double[] v)
        {
            double len = Math.Sqrt(v.Sum(x => x * x));
            return v.Select(x => x / len).ToArray();
        }

        private static double[] Cross(double[] a, double[] b) =>
            [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];

        /// <summary>Candidate quantities, in priority order, each with its semantic expression.</summary>
        public List<(Expr Semantic, double Value)> Candidates()
        {
            var nw = Rotate(_model, _normal);
            var tw = Rotate(_model, _tangent);
            var bw = Cross(Normalise(nw), Normalise(tw)).Select(x => x * _tangent[3]).ToArray();
            var pw = Transform(_model, _position);
            var pv = Transform(_view, pw);
            var pc = Enumerable.Range(0, 4).Select(r => _projView[r, 0] * pw[0] + _projView[r, 1] * pw[1] + _projView[r, 2] * pw[2] + _projView[r, 3]).ToArray();
            var vectors = new List<(string Name, double[] Value)>
            {
                ("Nw", nw), ("Tw", tw), ("Bw", bw), ("Pw", pw), ("Pv", pv), ("Pc", pc),
                ("Nv", Rotate(_view, nw)), ("Tv", Rotate(_view, tw)), ("Bv", Rotate(_view, bw)),
            };
            var list = new List<(Expr, double)>();
            foreach (var (name, value) in vectors)
            {
                var leaf = new Leaf(name);
                // Normalised in the vertex shader, then interpolated: its own input (name_n), not normalize() of the
                // interpolated value, which differs between vertices.
                var normalisedLeaf = new Leaf(name + "_n");
                var normalised = Normalise(value.Take(3).ToArray());
                for (int i = 0; i < value.Length; i++)
                {
                    string c = "xyzw"[i].ToString();
                    list.Add((new Swizzle(leaf, c), value[i]));
                    list.Add((new Unary("-", new Swizzle(leaf, c)), -value[i]));
                    if (i < 3 && name != "Pc")
                    {
                        list.Add((new Swizzle(normalisedLeaf, c), normalised[i]));
                        list.Add((new Unary("-", new Swizzle(normalisedLeaf, c)), -normalised[i]));
                    }
                }
            }
            list.Add((new Leaf("linearDepth"), (pc[3] - _env22[0]) * _env22[3]));
            return list;
        }
    }
}
