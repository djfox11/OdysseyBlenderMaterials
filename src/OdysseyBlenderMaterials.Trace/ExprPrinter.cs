using System.Globalization;
using System.Text;

namespace OdysseyBlenderMaterials.Trace;

/// <summary>
/// Prints traced expressions as a short program: subexpressions used more than once (and every texture sample) get a
/// name of their own (<c>v1 = …</c>), in dependency order, followed by the outputs.
/// </summary>
public sealed class ExprPrinter
{
    private readonly Dictionary<Expr, string> _names = new(ReferenceEqualityComparer.Instance);

    private ExprPrinter() { }

    /// <summary>One expression on one line, without bindings.</summary>
    public static string Inline(Expr e) => new ExprPrinter().Format(e, 0, root: null);

    public static string Print(IReadOnlyList<(string Name, Expr Value)> outputs)
    {
        var printer = new ExprPrinter();
        var order = ExprWalk.PostOrder(outputs.Select(o => o.Value));
        var uses = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
        foreach (var node in order)
            foreach (var child in node.Children)
                uses[child] = uses.GetValueOrDefault(child) + 1;

        var text = new StringBuilder();
        int next = 1;
        foreach (var node in order)
        {
            bool sample = node is Call c && c.Function.StartsWith("texture", StringComparison.Ordinal);
            bool shared = uses.GetValueOrDefault(node) > 1 && !IsTrivial(node)
                && !(node is Swizzle sw && printer._names.ContainsKey(sw.Vector));
            if (!sample && !shared)
                continue;
            string name = "v" + next++;
            text.Append(name).Append(" = ").Append(printer.Format(node, 0, root: node)).Append('\n');
            printer._names[node] = name;
        }
        foreach (var (outputName, value) in outputs)
            text.Append(outputName).Append(" = ").Append(printer.Format(value, 0, root: null)).Append('\n');
        return text.ToString();
    }

    private static bool IsTrivial(Expr e) => e switch
    {
        Leaf or Const => true,
        Swizzle { Vector: Leaf } => true,
        Unary { Operand: Leaf or Const } => true,
        _ => false,
    };

    private static int PrecedenceOf(string op) => op switch
    {
        "||" => 1, "^^" => 2, "&&" => 3, "|" => 4, "^" => 5, "&" => 6, "==" or "!=" => 7,
        "<" or ">" or "<=" or ">=" => 8, "<<" or ">>" => 9, "+" or "-" => 10, "*" or "/" or "%" => 11, _ => 12,
    };

    private string Format(Expr e, int parentPrecedence, Expr? root)
    {
        if (!ReferenceEquals(e, root) && _names.TryGetValue(e, out var name))
            return name;
        switch (e)
        {
            case Const c:
                string number = FormatNumber(c.Value);
                return c.Value < 0 && parentPrecedence > 0 ? "(" + number + ")" : number;
            case Leaf leaf:
                return leaf.Name;
            case Swizzle s:
                return Format(s.Vector, 14, root) + "." + s.Mask;
            case Call call:
                return call.Function + "(" + string.Join(", ", call.Args.Select(a => Format(a, 0, root))) + ")";
            case Unary u:
                return Wrap(u.Op + Format(u.Operand, 13, root), 13, parentPrecedence);
            case Binary b:
            {
                int p = PrecedenceOf(b.Op);
                // Left-associative: the right operand needs brackets at equal precedence ("a - (b - c)").
                return Wrap(Format(b.Left, p, root) + " " + b.Op + " " + Format(b.Right, p + 1, root), p, parentPrecedence);
            }
            case Select s:
                return Wrap(Format(s.Condition, 1, root) + " ? " + Format(s.WhenTrue, 1, root) + " : " + Format(s.WhenFalse, 0, root),
                    0, parentPrecedence);
            default:
                return e.ToString() ?? "?";
        }
    }

    private static string Wrap(string text, int precedence, int parentPrecedence) =>
        precedence < parentPrecedence ? "(" + text + ")" : text;

    public static string FormatNumber(double value)
    {
        if (value == Math.Truncate(value) && Math.Abs(value) < 1e9)
            return ((long)value).ToString(CultureInfo.InvariantCulture);
        // Values come from 32-bit floats: print the shortest form that round-trips as a float.
        return ((float)value).ToString("R", CultureInfo.InvariantCulture);
    }
}
