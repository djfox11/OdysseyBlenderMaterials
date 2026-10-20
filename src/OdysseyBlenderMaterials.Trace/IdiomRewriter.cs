using System.Text.RegularExpressions;

namespace OdysseyBlenderMaterials.Trace;

/// <summary>
/// Rewrites a trace bottom-up into vector idioms, so it reads like the shader source and maps onto Blender nodes:
/// <list type="bullet">
/// <item><c>k · x · inversesqrt(x² + y² + z²)</c> → <c>k · normalize(v).x</c> (also on vectors: <c>v · inversesqrt(dot(v, v))</c>)</item>
/// <item><c>a·M[r].x + b·M[r].y + c·M[r].z (+ M[r].w)</c> → <c>mulDir(M, v).r</c> / <c>mulPoint(M, v).r</c></item>
/// <item><c>a.x·b.x + a.y·b.y + a.z·b.z</c> → <c>dot(a, b)</c></item>
/// </list>
/// Three per-component scalar expressions are folded back into one vector expression when they have the same shape
/// (<see cref="Vectorize"/>), which turns unrolled TBN and matrix maths into <c>s·T + t·B + u·N</c>; afterwards the scalars
/// read as components of that vector. Nodes are hash-consed, so equal subexpressions become one node.
/// </summary>
public sealed partial class IdiomRewriter
{
    private readonly Dictionary<Expr, Expr> _memo = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, Expr> _table = new(StringComparer.Ordinal);
    private readonly Dictionary<Expr, int> _ids = new(ReferenceEqualityComparer.Instance);
    // Scalars that were folded into a vector, mapped to that vector's component.
    private readonly Dictionary<Expr, Expr> _alias = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Expr, int?> _widths = new(ReferenceEqualityComparer.Instance);

    public Expr Rewrite(Expr e) => Alias(RewriteNode(e));

    private Expr RewriteNode(Expr e)
    {
        if (_memo.TryGetValue(e, out var done))
            return done;
        Expr rebuilt = e switch
        {
            Const or Leaf => e,
            Unary u => Ex.Unary(u.Op, Rewrite(u.Operand)),
            Binary b => Ex.Binary(b.Op, Rewrite(b.Left), Rewrite(b.Right)),
            Select s => Ex.Select(Rewrite(s.Condition), Rewrite(s.WhenTrue), Rewrite(s.WhenFalse)),
            Swizzle s => Ex.Swizzle(Rewrite(s.Vector), s.Mask),
            Call c => Ex.Call(c.Function, c.Args.Select(Rewrite).ToList()),
            _ => e,
        };
        var result = Match(Tidy(Canon(rebuilt)));
        _memo[e] = result;
        return result;
    }

    private Expr Alias(Expr e) => _alias.GetValueOrDefault(e) ?? e;

    /// <summary>The shared node structurally equal to <paramref name="n"/> (children first).</summary>
    private Expr Canon(Expr n)
    {
        if (_ids.ContainsKey(n))
            return n;
        var kids = n.Children.Select(Canon).ToArray();
        string ids = string.Join(",", kids.Select(k => _ids[k]));
        string key = n switch
        {
            Const c => "C" + BitConverter.DoubleToInt64Bits(c.Value),
            Leaf l => "L" + l.Name,
            Unary u => "U" + u.Op + "|" + ids,
            Binary b => "B" + b.Op + "|" + ids,
            Select => "S|" + ids,
            Swizzle s => "W" + s.Mask + "|" + ids,
            Call c => "F" + c.Function + "|" + ids,
            _ => throw new NotSupportedException(n.GetType().Name),
        };
        if (_table.TryGetValue(key, out var existing))
            return existing;
        bool same = kids.Select((k, i) => ReferenceEquals(k, n.Children[i])).All(x => x);
        var node = same ? n : n switch
        {
            Unary u => new Unary(u.Op, kids[0]),
            Binary b => new Binary(b.Op, kids[0], kids[1]),
            Select => new Select(kids[0], kids[1], kids[2]),
            Swizzle s => new Swizzle(kids[0], s.Mask),
            Call c => new Call(c.Function, kids),
            _ => n,
        };
        _table[key] = node;
        _ids[node] = _ids.Count;
        return node;
    }

    /// <summary>Drops identity swizzles of values whose width is known, and nested normalisations.</summary>
    private Expr Tidy(Expr e) => e switch
    {
        Swizzle s when Width(s.Vector) is int w && w > 1 && s.Mask == "xyzw"[..w] => s.Vector,
        Call { Function: "normalize", Args: [Call { Function: "normalize" } inner] } => inner,
        _ => e,
    };

    private Expr Swz(Expr e, string mask) => Tidy(Canon(Ex.Swizzle(e, mask)));

    private Expr Normalize(Expr v) => Tidy(Canon(new Call("normalize", [v])));

    /// <summary>Component count of a value when it can be told from its structure (leaves are unknown).</summary>
    private int? Width(Expr e)
    {
        if (_widths.TryGetValue(e, out var known))
            return known;
        int? w = e switch
        {
            Const => 1,
            Swizzle s => s.Mask.Length,
            Call { Function: "mulDir" } => 3,
            Call { Function: "mulPoint", Args: [Leaf m, _] } => m.Name == "projView" ? 4 : 3,
            Call { Function: "dot" or "length" } => 1,
            Call c when c.Function.StartsWith("texture", StringComparison.Ordinal) => 4,
            Call c when c.Function is "vec2" or "vec3" or "vec4" => c.Function[^1] - '0',
            Call c when c.Function is "normalize" or "saturate" or "abs" or "sqrt" or "inversesqrt" or "exp2" or "log2" or "floor"
                or "fract" or "sign" or "min" or "max" or "clamp" or "mix" or "pow" => Widest(c.Args),
            Unary u => Width(u.Operand),
            Binary b when b.Op is "+" or "-" or "*" or "/" => Widest([b.Left, b.Right]),
            Select s => Widest([s.WhenTrue, s.WhenFalse]),
            _ => null,
        };
        _widths[e] = w;
        return w;
    }

    // The widest known operand wins (scalars broadcast); unknown if no operand is known to be wider than 1.
    private int? Widest(IEnumerable<Expr> operands)
    {
        int? widest = null;
        bool allKnown = true;
        foreach (var operand in operands)
        {
            var w = Width(operand);
            if (w == null)
                allKnown = false;
            else if (widest == null || w > widest)
                widest = w;
        }
        return widest > 1 || allKnown ? widest : null;
    }

    private Expr Match(Expr node)
    {
        if (MatchNormalize(node) is { } normalized)
            return normalized;
        if (node is Call { Function: "vec3", Args.Count: 3 } constructor && constructor.Args.All(a => Width(a) is null or 1)
            && Vectorize(constructor.Args) is { } vectorized)
            return vectorized;
        if (node is Binary { Op: "+" or "-" })
        {
            var terms = new List<(bool Negative, Expr Term)>();
            Flatten(node, false, terms);
            if (MatchTransform(terms) is { } transform)
                return transform;
            if (MatchDot(terms) is { } dot)
                return dot;
        }
        return node;
    }

    private static void Flatten(Expr e, bool negative, List<(bool, Expr)> into)
    {
        switch (e)
        {
            case Binary { Op: "+" } b:
                Flatten(b.Left, negative, into);
                Flatten(b.Right, negative, into);
                break;
            case Binary { Op: "-" } b:
                Flatten(b.Left, negative, into);
                Flatten(b.Right, !negative, into);
                break;
            case Unary { Op: "-" } u:
                Flatten(u.Operand, !negative, into);
                break;
            default:
                into.Add((negative, e));
                break;
        }
    }

    private static void FlattenProduct(Expr e, List<Expr> into)
    {
        if (e is Binary { Op: "*" } b)
        {
            FlattenProduct(b.Left, into);
            FlattenProduct(b.Right, into);
        }
        else
        {
            into.Add(e);
        }
    }

    private Expr Negate(bool negative, Expr e) => negative ? Canon(Ex.Unary("-", e)) : e;

    private Expr Product(IEnumerable<Expr> factors) =>
        factors.Aggregate((Expr?)null, (acc, f) => acc == null ? f : Canon(Ex.Binary("*", acc, f)))!;

    // A product with a factor inversesqrt(|v|²) and a factor v (or one of v's components): v becomes normalize(v).
    private Expr? MatchNormalize(Expr node)
    {
        if (node is not Binary { Op: "*" })
            return null;
        var factors = new List<Expr>();
        FlattenProduct(node, factors);
        for (int i = 0; i < factors.Count; i++)
        {
            if (factors[i] is not Call { Function: "inversesqrt", Args: [var sum] })
                continue;
            Expr vector;
            List<Expr>? parts = null;
            if (sum is Call { Function: "dot", Args: [var a, var b] } && ReferenceEquals(a, b))
            {
                vector = a;
            }
            else
            {
                var terms = new List<(bool Negative, Expr Term)>();
                Flatten(sum, false, terms);
                if (terms.Count != 3 || terms.Any(t => t.Negative || t.Term is not Binary { Op: "*" } sq || !ReferenceEquals(sq.Left, sq.Right)))
                    continue;
                // dot(v, v) is emitted as z·z + (y·y + x·x): reading order is z, y, x.
                parts = terms.Select(t => ((Binary)t.Term).Left).Reverse().ToList();
                vector = Vector(parts);
            }
            for (int j = 0; j < factors.Count; j++)
            {
                if (j == i)
                    continue;
                Expr? replacement = null;
                if (ReferenceEquals(factors[j], vector))
                    replacement = Normalize(vector);
                for (int c = 0; c < 3 && replacement == null; c++)
                {
                    var component = Swz(vector, "xyz"[c].ToString());
                    if (ReferenceEquals(factors[j], component) || ReferenceEquals(Alias(factors[j]), component)
                        || (parts != null && ReferenceEquals(factors[j], parts[c])))
                        replacement = Swz(Normalize(vector), "xyz"[c].ToString());
                }
                if (replacement == null)
                    continue;
                var rest = factors.Where((_, k) => k != i && k != j).Append(replacement);
                return Product(rest);
            }
        }
        return null;
    }

    [GeneratedRegex(@"^(\w+)\[(\d+)\]$")]
    private static partial Regex MatrixRow();

    // a·M[r].x + b·M[r].y + c·M[r].z (+ M[r].w): row r of a matrix-vector product.
    private Expr? MatchTransform(List<(bool Negative, Expr Term)> terms)
    {
        if (terms.Count is not (3 or 4))
            return null;
        string? matrix = null;
        int row = -1;
        var factors = new Expr?[3];
        bool point = false;
        foreach (var (negative, term) in terms)
        {
            if (term is Swizzle { Mask: "w", Vector: Leaf wRow } && !negative)
            {
                if (point || !SameRow(wRow))
                    return null;
                point = true;
                continue;
            }
            if (term is not Binary { Op: "*" } p)
                return null;
            var (element, factor) = p.Right is Swizzle { Vector: Leaf } r ? (r, p.Left) : p.Left is Swizzle { Vector: Leaf } l ? (l, p.Right) : (null, null);
            if (element == null || !SameRow((Leaf)element.Vector))
                return null;
            int c = "xyz".IndexOf(element.Mask[0]);
            if (element.Mask.Length != 1 || c < 0 || factors[c] != null)
                return null;
            factors[c] = Negate(negative, factor!);
        }
        if (factors.Any(f => f == null) || (terms.Count == 4) != point)
            return null;
        var vector = Vector(factors!);
        var call = Canon(new Call(point ? "mulPoint" : "mulDir", [Canon(new Leaf(matrix!)), vector]));
        return Swz(call, "xyzw"[row].ToString());

        bool SameRow(Leaf leaf)
        {
            var m = MatrixRow().Match(leaf.Name);
            if (!m.Success || leaf.Name.StartsWith("cMat", StringComparison.Ordinal))
                return false;
            string name = m.Groups[1].Value;
            int r = int.Parse(m.Groups[2].Value);
            if (r > 3)
                return false;
            if (matrix == null)
            {
                (matrix, row) = (name, r);
                return true;
            }
            return matrix == name && row == r;
        }
    }

    // ±(p0·q0 + p1·q1 + p2·q2) where the p and the q each vectorise.
    private Expr? MatchDot(List<(bool Negative, Expr Term)> terms)
    {
        if (terms.Count != 3 || terms.Any(t => t.Negative != terms[0].Negative) || terms.Any(t => t.Term is not Binary { Op: "*" }))
            return null;
        var products = terms.Select(t => (Binary)t.Term).ToArray();
        foreach (var order in Permutations)
        {
            for (int flips = 0; flips < 8; flips++)
            {
                var p = new Expr[3];
                var q = new Expr[3];
                for (int i = 0; i < 3; i++)
                {
                    var b = products[order[i]];
                    bool flip = (flips >> i & 1) != 0;
                    (p[i], q[i]) = flip ? (b.Right, b.Left) : (b.Left, b.Right);
                }
                if (Vectorize(p) is { } a && Vectorize(q) is { } v)
                    return Negate(terms[0].Negative, Canon(new Call("dot", [a, v])));
            }
        }
        return null;
    }

    private static readonly int[][] Permutations = [[0, 1, 2], [2, 1, 0], [1, 0, 2], [0, 2, 1], [1, 2, 0], [2, 0, 1]];

    /// <summary>A vec3 of three scalars: one vector expression when they vectorise, else a constructor.</summary>
    private Expr Vector(IReadOnlyList<Expr> parts) => Vectorize(parts) ?? Canon(Ex.Call("vec3", parts.ToList()));

    /// <summary>
    /// One vector expression whose x, y, z components are <paramref name="parts"/>, when they have the same shape and differ
    /// only in component selections (v.x, v.y, v.z), shared scalars or signs; otherwise null. On success the parts become
    /// aliases of the vector's components.
    /// </summary>
    public Expr? Vectorize(IReadOnlyList<Expr> parts)
    {
        var vector = Vectorize(parts.Select(Alias).ToList(), depth: 0, top: true);
        if (vector == null)
            return null;
        vector = Tidy(vector);
        for (int i = 0; i < 3; i++)
        {
            var component = Swz(vector, "xyz"[i].ToString());
            if (!ReferenceEquals(component, parts[i]) && !_alias.ContainsKey(parts[i]))
                _alias[parts[i]] = component;
        }
        return vector;
    }

    private Expr? Vectorize(IReadOnlyList<Expr> parts, int depth, bool top)
    {
        if (depth > 24)
            return null;
        Expr a = parts[0], b = parts[1], c = parts[2];
        if (a is Swizzle { Mask: "x" } sa && b is Swizzle { Mask: "y" } sb && c is Swizzle { Mask: "z" } sc
            && ReferenceEquals(sa.Vector, sb.Vector) && ReferenceEquals(sb.Vector, sc.Vector))
            return Swz(sa.Vector, "xyz");
        if (ReferenceEquals(a, b) && ReferenceEquals(b, c))
            // A shared scalar broadcasts; at the top level the result must be a vector, so it doesn't count.
            return top ? null : a;
        // Some but not all components negated: v * vec3(±1, ±1, ±1).
        bool[] negated = parts.Select(p => p is Unary { Op: "-" }).ToArray();
        if (negated.Any(n => n) && !negated.All(n => n))
        {
            var stripped = parts.Select(p => p is Unary { Op: "-" } u ? u.Operand : p).ToList();
            if (Vectorize(stripped, depth + 1, top) is not { } inner)
                return null;
            var signs = Canon(new Call("vec3", negated.Select(n => (Expr)Ex.Num(n ? -1 : 1)).ToList()));
            return Canon(new Binary("*", inner, signs));
        }
        switch (a)
        {
            case Unary ua when b is Unary ub && c is Unary uc && ua.Op == ub.Op && ub.Op == uc.Op:
                return Vectorize([ua.Operand, ub.Operand, uc.Operand], depth + 1, top) is { } inner ? Canon(new Unary(ua.Op, inner)) : null;
            case Binary ba when b is Binary bb && c is Binary bc && ba.Op == bb.Op && bb.Op == bc.Op:
            {
                if (VectorizePair(ba, bb, bc, swapB: false, swapC: false, depth) is { } direct)
                    return direct;
                if (ba.Op is "+" or "*")
                {
                    for (int s = 1; s < 4; s++)
                        if (VectorizePair(ba, bb, bc, (s & 1) != 0, (s & 2) != 0, depth) is { } swapped)
                            return swapped;
                }
                return null;
            }
            case Call ca when b is Call cb && c is Call cc && ca.Function == cb.Function && cb.Function == cc.Function
                              && ca.Args.Count == cb.Args.Count && cb.Args.Count == cc.Args.Count && !ca.Function.StartsWith("texture", StringComparison.Ordinal):
            {
                var args = new List<Expr>();
                for (int i = 0; i < ca.Args.Count; i++)
                {
                    var arg = Vectorize([ca.Args[i], cb.Args[i], cc.Args[i]], depth + 1, top: false);
                    if (arg == null)
                        return null;
                    args.Add(arg);
                }
                return Canon(new Call(ca.Function, args));
            }
        }
        return null;
    }

    private Expr? VectorizePair(Binary a, Binary b, Binary c, bool swapB, bool swapC, int depth)
    {
        var (bl, br) = swapB ? (b.Right, b.Left) : (b.Left, b.Right);
        var (cl, cr) = swapC ? (c.Right, c.Left) : (c.Left, c.Right);
        var left = Vectorize([a.Left, bl, cl], depth + 1, top: false);
        if (left == null)
            return null;
        var right = Vectorize([a.Right, br, cr], depth + 1, top: false);
        if (right == null)
            return null;
        // Both sides shared scalars: the three parts are the same scalar, not a vector.
        if (ReferenceEquals(a.Left, bl) && ReferenceEquals(bl, cl) && ReferenceEquals(a.Right, br) && ReferenceEquals(br, cr))
            return null;
        return Canon(new Binary(a.Op, left, right));
    }
}
