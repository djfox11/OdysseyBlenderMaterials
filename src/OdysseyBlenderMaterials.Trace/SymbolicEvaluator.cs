namespace OdysseyBlenderMaterials.Trace;

/// <summary>Names the inputs a trace stops at.</summary>
public interface ILeafResolver
{
    /// <summary>A name that was never assigned: a vertex attribute, a varying, a built-in.</summary>
    Expr Name(string name);

    /// <summary><c>block.data[row].mask</c> of a uniform block, or null when <paramref name="block"/> isn't one.</summary>
    Expr? Uniform(string block, int row, string mask);

    /// <summary>Display name of a sampler.</summary>
    string Sampler(string glslName);
}

/// <summary>
/// Runs a translated <c>main()</c> symbolically. Every assignment binds a name to an expression over the shader's inputs,
/// so the final environment holds each output as one expression. <c>if</c> branches merge into selects; a branch that
/// discards is recorded as a discard condition and doesn't contribute values; loops are not unrolled (what they assign
/// becomes an opaque leaf and a note).
/// </summary>
public sealed class SymbolicEvaluator(ILeafResolver resolver)
{
    private Dictionary<string, Expr> _env = new(StringComparer.Ordinal);

    public List<Expr> DiscardConditions { get; } = [];
    public List<string> Notes { get; } = [];
    public IReadOnlyDictionary<string, Expr> Environment => _env;

    public void Run(IReadOnlyList<Stmt> body) => Exec(body, Ex.Num(1));

    /// <summary>Executes a statement list; returns the jump that ended it, if any.</summary>
    private string? Exec(IReadOnlyList<Stmt> body, Expr path)
    {
        foreach (var stmt in body)
        {
            switch (stmt)
            {
                case SAssign assign:
                    Assign(assign.Target, Eval(assign.Value));
                    break;
                case SIf branch:
                {
                    var condition = Eval(branch.Condition);
                    var before = _env;
                    _env = new Dictionary<string, Expr>(before, StringComparer.Ordinal);
                    string? thenJump = Exec(branch.Then, Ex.Binary("&&", path, condition));
                    var thenEnv = _env;
                    _env = new Dictionary<string, Expr>(before, StringComparer.Ordinal);
                    string? elseJump = Exec(branch.Else, Ex.Binary("&&", path, Ex.Unary("!", condition)));
                    var elseEnv = _env;
                    if (thenJump != null && elseJump != null)
                    {
                        _env = thenEnv;
                        return thenJump;
                    }
                    if (thenJump != null)
                    {
                        _env = elseEnv;
                        if (thenJump == "return")
                            Notes.Add("early return taken when " + ExprPrinter.Inline(condition));
                        continue;
                    }
                    if (elseJump != null)
                    {
                        _env = thenEnv;
                        if (elseJump == "return")
                            Notes.Add("early return taken unless " + ExprPrinter.Inline(condition));
                        continue;
                    }
                    _env = Merge(condition, thenEnv, elseEnv);
                    break;
                }
                case SLoop loop:
                {
                    var assigned = new SortedSet<string>(StringComparer.Ordinal);
                    CollectAssigned(loop.Body, assigned);
                    foreach (var name in assigned)
                        SetName(name, new Leaf("loop:" + name));
                    Notes.Add("loop not traced; opaque: " + string.Join(", ", assigned));
                    break;
                }
                case SJump jump:
                    if (jump.Kind == "discard")
                        DiscardConditions.Add(path);
                    if (jump.Kind is "discard" or "return")
                        return jump.Kind;
                    Notes.Add($"'{jump.Kind}' outside a traced loop");
                    break;
            }
        }
        return null;
    }

    private static Dictionary<string, Expr> Merge(Expr condition, Dictionary<string, Expr> a, Dictionary<string, Expr> b)
    {
        var merged = new Dictionary<string, Expr>(StringComparer.Ordinal);
        foreach (var key in a.Keys.Union(b.Keys))
        {
            var x = a.GetValueOrDefault(key) ?? new Leaf("undefined:" + key);
            var y = b.GetValueOrDefault(key) ?? new Leaf("undefined:" + key);
            merged[key] = Ex.Select(condition, x, y);
        }
        return merged;
    }

    private static void CollectAssigned(IReadOnlyList<Stmt> body, ISet<string> into)
    {
        foreach (var stmt in body)
        {
            switch (stmt)
            {
                case SAssign { Target: var target }:
                    into.Add(GlslParser.Text(target));
                    break;
                case SIf branch:
                    CollectAssigned(branch.Then, into);
                    CollectAssigned(branch.Else, into);
                    break;
                case SLoop loop:
                    CollectAssigned(loop.Body, into);
                    break;
            }
        }
    }

    private void SetName(string name, Expr value)
    {
        _env[name] = value;
        // A whole-variable write replaces component writes made earlier.
        if (!name.Contains('.'))
            foreach (char c in "xyzw")
                _env.Remove(name + "." + c);
    }

    private void Assign(Syn target, Expr value)
    {
        switch (target)
        {
            case SName name:
                SetName(name.Name, value);
                return;
            case SMember { Target: SName owner, Member: var member } when Ex.IsSwizzleMask(member):
                if (member.Length == 1)
                {
                    _env[owner.Name + "." + Normalise(member)] = value;
                    return;
                }
                for (int i = 0; i < member.Length; i++)
                    _env[owner.Name + "." + Normalise(member[i].ToString())] = Ex.Swizzle(value, "xyzw"[i].ToString());
                return;
            case SIndex { Target: SName array, Index: var index } when Eval(index) is Const k:
                _env[$"{array.Name}[{k.Value}]"] = value;
                return;
            default:
                Notes.Add("unsupported assignment to " + GlslParser.Text(target));
                return;
        }
    }

    private static string Normalise(string mask) =>
        mask.Replace('r', 'x').Replace('g', 'y').Replace('b', 'z').Replace('a', 'w');

    private Expr Eval(Syn syn)
    {
        switch (syn)
        {
            case SNum n:
                return Ex.Num(n.Value);
            case SName n:
                return ReadName(n.Name);
            case SUnary u:
                return Ex.Unary(u.Op, Eval(u.Operand));
            case SBinary b:
                return Ex.Binary(b.Op, Eval(b.Left), Eval(b.Right));
            case STernary t:
                return Ex.Select(Eval(t.Condition), Eval(t.WhenTrue), Eval(t.WhenFalse));
            case SCall c:
            {
                var args = new List<Expr>();
                for (int i = 0; i < c.Args.Count; i++)
                {
                    if (i == 0 && c.Function.StartsWith("texture", StringComparison.Ordinal) && c.Args[0] is SName sampler)
                        args.Add(new Leaf("sampler:" + resolver.Sampler(sampler.Name)));
                    else if (i == 0 && c.Function.StartsWith("texel", StringComparison.Ordinal) && c.Args[0] is SName fetched)
                        args.Add(new Leaf("sampler:" + resolver.Sampler(fetched.Name)));
                    else
                        args.Add(Eval(c.Args[i]));
                }
                return Ex.Call(c.Function, args);
            }
            case SMember m:
                return EvalMember(m);
            // block.data[row][component] with computed indices (skinning matrix palettes).
            case SIndex { Target: SIndex { Target: SMember { Target: SName block, Member: "data" }, Index: var rowSyntax }, Index: var componentSyntax }
                when !_env.ContainsKey(block.Name):
            {
                var row = Eval(rowSyntax);
                var component = Eval(componentSyntax);
                if (row is Const r && component is Const c && resolver.Uniform(block.Name, (int)r.Value, "xyzw"[(int)c.Value].ToString()) is { } uniform)
                    return uniform;
                return Ex.Call("loadElement", [new Leaf(block.Name), row, component]);
            }
            case SIndex ix:
            {
                if (ix.Target is SName array && Eval(ix.Index) is Const k && _env.TryGetValue($"{array.Name}[{k.Value}]", out var element))
                    return element;
                var index = Eval(ix.Index);
                return index is Const
                    ? new Leaf(GlslParser.Text(ix))
                    : Ex.Call("index", [Eval(ix.Target), index]);
            }
            default:
                throw new NotSupportedException(syn.GetType().Name);
        }
    }

    private Expr EvalMember(SMember m)
    {
        // block.data[row].mask: a uniform read.
        if (m.Target is SIndex { Target: SMember { Target: SName block, Member: "data" }, Index: var rowSyntax }
            && !_env.ContainsKey(block.Name) && Ex.IsSwizzleMask(m.Member))
        {
            var row = Eval(rowSyntax);
            if (row is Const k && resolver.Uniform(block.Name, (int)k.Value, Normalise(m.Member)) is { } uniform)
                return uniform;
            return Ex.Swizzle(Ex.Call("load", [new Leaf(block.Name), row]), m.Member);
        }
        if (!Ex.IsSwizzleMask(m.Member))
            return new Leaf(GlslParser.Text(m));
        if (m.Target is SName owner)
        {
            string mask = Normalise(m.Member);
            if (mask.All(c => _env.ContainsKey(owner.Name + "." + c)))
            {
                var parts = mask.Select(c => _env[owner.Name + "." + c]).ToList();
                return parts.Count == 1 ? parts[0] : Ex.Call("vec" + parts.Count, parts);
            }
        }
        return Ex.Swizzle(Eval(m.Target), m.Member);
    }

    private Expr ReadName(string name)
    {
        var whole = _env.GetValueOrDefault(name);
        if (!"xyzw".Any(c => _env.ContainsKey(name + "." + c)))
            return whole ?? resolver.Name(name);
        // Partly written by component: rebuild the vector, reading untouched components from the whole value.
        var baseValue = whole ?? resolver.Name(name);
        var parts = "xyzw".Select(c => _env.GetValueOrDefault(name + "." + c) ?? Ex.Swizzle(baseValue, c.ToString())).ToList();
        return Ex.Call("vec4", parts);
    }
}
