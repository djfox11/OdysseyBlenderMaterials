namespace OdysseyBlenderMaterials.Trace;

/// <summary>
/// Smart constructors: fold constants and drop the translator's noise (<c>x + -0.0</c>, <c>fma</c>, <c>clamp(x, 0, 1)</c>,
/// swizzles of constructors) as nodes are built, so traces read like the maths they compute.
/// </summary>
public static class Ex
{
    public static Const Num(double value) => new(value);

    public static bool Is(Expr e, double value) => e is Const c && c.Value == value;

    public static Expr Unary(string op, Expr a)
    {
        if (a is Const c)
        {
            switch (op)
            {
                case "-": return Num(-c.Value);
                case "+": return a;
                case "!": return Num(c.Value == 0 ? 1 : 0);
                case "~": return Num(~(long)c.Value);
            }
        }
        if (op == "+")
            return a;
        if (op == "-" && a is Unary { Op: "-" } neg)
            return neg.Operand;
        if (op == "-" && a is Binary { Op: "-" } sub)
            return Binary("-", sub.Right, sub.Left);
        if (op == "!" && a is Unary { Op: "!" } not)
            return not.Operand;
        if (op == "!" && a is Binary b && Inverse(b.Op) is { } inverse)
            return Binary(inverse, b.Left, b.Right);
        return new Unary(op, a);
    }

    private static string? Inverse(string op) => op switch
    {
        "<" => ">=", ">=" => "<", ">" => "<=", "<=" => ">", "==" => "!=", "!=" => "==", _ => null,
    };

    public static Expr Binary(string op, Expr a, Expr b)
    {
        // Never fold to a non-finite value (inversesqrt(0) feeding 0 × ∞ = NaN on the GPU): left symbolic, × 0 still
        // simplifies to 0, and anything that remains evaluates with Blender's safe math, which gives 0 there.
        if (a is Const ca && b is Const cb && Fold(op, ca.Value, cb.Value) is { } folded && double.IsFinite(folded))
            return Num(folded);
        // floatBitsToInt(x) compared with 0 tests x's sign (as double-sided materials test gl_FrontFacing): compare x.
        if (op is "<" or "<=" or ">" or ">=" && Is(b, 0) && a is Call { Function: "floatBitsToInt", Args: [var bits] })
            return Binary(op, bits, b);
        switch (op)
        {
            case "+":
                if (Is(a, 0)) return b;
                if (Is(b, 0)) return a;
                if (b is Unary { Op: "-" } nb) return Binary("-", a, nb.Operand);
                if (b is Const { Value: < 0 } cneg) return Binary("-", a, Num(-cneg.Value));
                if (a is Unary { Op: "-" } na) return Binary("-", b, na.Operand);
                break;
            case "-":
                if (Is(b, 0)) return a;
                if (Is(a, 0)) return Unary("-", b);
                if (b is Unary { Op: "-" } nb2) return Binary("+", a, nb2.Operand);
                break;
            case "*":
                if (Is(a, 1)) return b;
                if (Is(b, 1)) return a;
                if (Is(a, 0) || Is(b, 0)) return Num(0);
                if (Is(a, -1)) return Unary("-", b);
                if (Is(b, -1)) return Unary("-", a);
                if (a is Unary { Op: "-" } ma && b is Unary { Op: "-" } mb) return Binary("*", ma.Operand, mb.Operand);
                if (a is Unary { Op: "-" } ma2) return Unary("-", Binary("*", ma2.Operand, b));
                if (b is Unary { Op: "-" } mb2) return Unary("-", Binary("*", a, mb2.Operand));
                // Constants to the right: "x * 5.0" reads better than "5.0 * x".
                if (a is Const && b is not Const) return new Binary("*", b, a);
                break;
            case "/":
                if (Is(b, 1)) return a;
                break;
            case "&&":
                if (a is Const ta) return ta.Value != 0 ? b : Num(0);
                if (b is Const tb) return tb.Value != 0 ? a : Num(0);
                break;
            case "||":
                if (a is Const oa) return oa.Value != 0 ? Num(1) : b;
                if (b is Const ob) return ob.Value != 0 ? Num(1) : a;
                break;
        }
        return new Binary(op, a, b);
    }

    private static double? Fold(string op, double a, double b) => op switch
    {
        "+" => a + b,
        "-" => a - b,
        "*" => a * b,
        "/" => b == 0 ? null : a / b,
        "<" => a < b ? 1 : 0,
        ">" => a > b ? 1 : 0,
        "<=" => a <= b ? 1 : 0,
        ">=" => a >= b ? 1 : 0,
        "==" => a == b ? 1 : 0,
        "!=" => a != b ? 1 : 0,
        "&&" => a != 0 && b != 0 ? 1 : 0,
        "||" => a != 0 || b != 0 ? 1 : 0,
        "<<" => (long)a << (int)b,
        ">>" => (long)a >> (int)b,
        "&" => (long)a & (long)b,
        "|" => (long)a | (long)b,
        "^" => (long)a ^ (long)b,
        _ => null,
    };

    public static Expr Call(string function, IReadOnlyList<Expr> args)
    {
        switch (function)
        {
            case "fma" when args.Count == 3:
                return Binary("+", Binary("*", args[0], args[1]), args[2]);
            case "clamp" when args.Count == 3 && Is(args[1], 0) && Is(args[2], 1):
                return args[0] is Const c0 ? Num(Math.Clamp(c0.Value, 0, 1)) : new Call("saturate", [args[0]]);
            case "precise" when args.Count == 1:
                return args[0];
        }
        // vec2(a.x, a.y) → a.xy
        if (IsVectorConstructor(function, out int width) && args.Count == width && args.Count > 1
            && args.All(a => a is Swizzle { Mask.Length: 1 }) && args.Cast<Swizzle>().Select(s => s.Vector).Distinct(SameInput.Instance).Count() == 1)
            return Swizzle(((Swizzle)args[0]).Vector, string.Concat(args.Cast<Swizzle>().Select(s => s.Mask)));
        if (args.Count > 0 && args.All(a => a is Const))
        {
            var v = args.Select(a => ((Const)a).Value).ToArray();
            double? folded = (function, v.Length) switch
            {
                ("abs", 1) => Math.Abs(v[0]),
                ("sqrt", 1) => Math.Sqrt(v[0]),
                ("inversesqrt", 1) => 1 / Math.Sqrt(v[0]),
                ("exp2", 1) => Math.Pow(2, v[0]),
                ("log2", 1) => Math.Log2(v[0]),
                ("trunc", 1) => Math.Truncate(v[0]),
                ("floor", 1) => Math.Floor(v[0]),
                ("float" or "double", 1) => v[0],
                ("int" or "uint", 1) => Math.Truncate(v[0]),
                ("min", 2) => Math.Min(v[0], v[1]),
                ("max", 2) => Math.Max(v[0], v[1]),
                ("clamp", 3) => Math.Clamp(v[0], v[1], v[2]),
                _ => null,
            };
            if (folded is { } value && double.IsFinite(value))
                return Num(value);
        }
        return new Call(function, args);
    }

    public static Expr Select(Expr condition, Expr whenTrue, Expr whenFalse)
    {
        if (condition is Const c)
            return c.Value != 0 ? whenTrue : whenFalse;
        if (ReferenceEquals(whenTrue, whenFalse))
            return whenTrue;
        if (condition is Unary { Op: "!" } not)
            return Select(not.Operand, whenFalse, whenTrue);
        return new Select(condition, whenTrue, whenFalse);
    }

    public static Expr Swizzle(Expr vector, string mask)
    {
        mask = Normalise(mask);
        if (vector is Swizzle inner)
        {
            // Compose: (v.zyx).x = v.z
            var composed = new char[mask.Length];
            for (int i = 0; i < mask.Length; i++)
            {
                int index = "xyzw".IndexOf(mask[i]);
                if (index >= inner.Mask.Length)
                    return new Swizzle(vector, mask);
                composed[i] = inner.Mask[index];
            }
            return Swizzle(inner.Vector, new string(composed));
        }
        if (Components(vector) is { } parts)
        {
            var picked = new List<Expr>();
            foreach (char ch in mask)
            {
                int index = "xyzw".IndexOf(ch);
                if (index >= parts.Count)
                    return new Swizzle(vector, mask);
                picked.Add(parts[index]);
            }
            return picked.Count == 1 ? picked[0] : new Call("vec" + picked.Count, picked);
        }
        if (vector is Select s)
            return Select(s.Condition, Swizzle(s.WhenTrue, mask), Swizzle(s.WhenFalse, mask));
        if (vector is Const)
            return vector;
        return new Swizzle(vector, mask);
    }

    /// <summary>The scalar components of a vector constructor, when they are known.</summary>
    private static List<Expr>? Components(Expr vector)
    {
        if (vector is not Call call || !IsVectorConstructor(call.Function, out int width))
            return null;
        if (call.Args.Count == 1 && Width(call.Args[0]) == 1)
            return Enumerable.Repeat(call.Args[0], width).ToList();
        var parts = new List<Expr>();
        foreach (var arg in call.Args)
        {
            int argWidth = Width(arg);
            if (argWidth == 1)
                parts.Add(arg);
            else if (arg is Call nested && Components(nested) is { } nestedParts)
                parts.AddRange(nestedParts);
            else if (arg is Swizzle sw)
                parts.AddRange(sw.Mask.Select(ch => Swizzle(sw.Vector, ch.ToString())));
            else
                return null;
        }
        return parts.Count == width ? parts : null;
    }

    private static int Width(Expr e) => e switch
    {
        Swizzle s => s.Mask.Length,
        Call c when IsVectorConstructor(c.Function, out int w) => w,
        _ => 1,
    };

    private static bool IsVectorConstructor(string function, out int width)
    {
        width = 0;
        int at = function.IndexOf("vec", StringComparison.Ordinal);
        if (at < 0 || at > 1 || function.Length != at + 4 || !char.IsDigit(function[^1]))
            return false;
        width = function[^1] - '0';
        return true;
    }

    private static string Normalise(string mask) =>
        mask.Replace('r', 'x').Replace('g', 'y').Replace('b', 'z').Replace('a', 'w');

    /// <summary>The same node, or leaves with the same name (resolvers may create a leaf per read).</summary>
    private sealed class SameInput : IEqualityComparer<Expr>
    {
        public static readonly SameInput Instance = new();
        public bool Equals(Expr? a, Expr? b) => ReferenceEquals(a, b) || (a is Leaf la && b is Leaf lb && la.Name == lb.Name);
        public int GetHashCode(Expr e) => e is Leaf leaf ? leaf.Name.GetHashCode(StringComparison.Ordinal) : 0;
    }

    public static bool IsSwizzleMask(string member) =>
        member.Length is >= 1 and <= 4 && (member.All(ch => "xyzw".Contains(ch)) || member.All(ch => "rgba".Contains(ch)));
}
