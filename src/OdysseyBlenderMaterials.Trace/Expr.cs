namespace OdysseyBlenderMaterials.Trace;

/// <summary>
/// A node of a traced shader expression. Nodes are immutable and shared: a temp read twice yields the same node, so
/// reference identity is what the printer uses to find common subexpressions.
/// </summary>
public abstract class Expr
{
    public abstract IReadOnlyList<Expr> Children { get; }
}

public sealed class Const(double value) : Expr
{
    public double Value { get; } = value;
    public override IReadOnlyList<Expr> Children => [];
}

/// <summary>An input the trace stops at: a vertex attribute, a named uniform, a sampler, an untraced varying.</summary>
public sealed class Leaf(string name) : Expr
{
    public string Name { get; } = name;
    public override IReadOnlyList<Expr> Children => [];
}

public sealed class Call(string function, IReadOnlyList<Expr> args) : Expr
{
    public string Function { get; } = function;
    public IReadOnlyList<Expr> Args { get; } = args;
    public override IReadOnlyList<Expr> Children => Args;
}

public sealed class Unary(string op, Expr operand) : Expr
{
    public string Op { get; } = op;
    public Expr Operand { get; } = operand;
    public override IReadOnlyList<Expr> Children => [Operand];
}

public sealed class Binary(string op, Expr left, Expr right) : Expr
{
    public string Op { get; } = op;
    public Expr Left { get; } = left;
    public Expr Right { get; } = right;
    public override IReadOnlyList<Expr> Children => [Left, Right];
}

/// <summary><c>cond ? a : b</c>, also used to merge the two sides of an <c>if</c>.</summary>
public sealed class Select(Expr condition, Expr whenTrue, Expr whenFalse) : Expr
{
    public Expr Condition { get; } = condition;
    public Expr WhenTrue { get; } = whenTrue;
    public Expr WhenFalse { get; } = whenFalse;
    public override IReadOnlyList<Expr> Children => [Condition, WhenTrue, WhenFalse];
}

/// <summary>Component selection, with masks normalised to <c>xyzw</c>.</summary>
public sealed class Swizzle(Expr vector, string mask) : Expr
{
    public Expr Vector { get; } = vector;
    public string Mask { get; } = mask;
    public override IReadOnlyList<Expr> Children => [Vector];
}

public static class ExprWalk
{
    /// <summary>Every distinct node reachable from <paramref name="roots"/>, children before parents.</summary>
    public static List<Expr> PostOrder(IEnumerable<Expr> roots)
    {
        var seen = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
        var order = new List<Expr>();
        var stack = new Stack<(Expr Node, bool Expanded)>();
        foreach (var root in roots)
            stack.Push((root, false));
        while (stack.Count > 0)
        {
            var (node, expanded) = stack.Pop();
            if (expanded)
            {
                order.Add(node);
                continue;
            }
            if (!seen.Add(node))
                continue;
            stack.Push((node, true));
            for (int i = node.Children.Count - 1; i >= 0; i--)
                if (!seen.Contains(node.Children[i]))
                    stack.Push((node.Children[i], false));
        }
        return order;
    }

    /// <summary>Number of distinct nodes (shared nodes count once).</summary>
    public static int Size(Expr root) => PostOrder([root]).Count;

    /// <summary>
    /// <paramref name="root"/> with each node <paramref name="replace"/> returns a replacement for swapped out, its
    /// ancestors rebuilt through <see cref="Ex"/> (so constants fold) and everything else shared with the original.
    /// </summary>
    public static Expr Replace(Expr root, Func<Expr, Expr?> replace)
    {
        var rebuilt = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance);
        foreach (var node in PostOrder([root]))
        {
            if (replace(node) is { } replacement)
            {
                rebuilt[node] = replacement;
                continue;
            }
            var kids = node.Children.Select(k => rebuilt[k]).ToList();
            rebuilt[node] = kids.Select((k, i) => ReferenceEquals(k, node.Children[i])).All(same => same) ? node : node switch
            {
                Unary u => Ex.Unary(u.Op, kids[0]),
                Binary b => Ex.Binary(b.Op, kids[0], kids[1]),
                Select => Ex.Select(kids[0], kids[1], kids[2]),
                Swizzle s => Ex.Swizzle(kids[0], s.Mask),
                Call c => Ex.Call(c.Function, kids),
                _ => node,
            };
        }
        return rebuilt[root];
    }

    public static IEnumerable<Leaf> Leaves(Expr root) => PostOrder([root]).OfType<Leaf>();
}
