using System.Globalization;

namespace OdysseyBlenderMaterials.Trace;

// Syntax of the GLSL subset the Ryujinx translator emits inside main(): scalar and component assignments, if/else, a few
// jumps, rare loops, and C expressions.
public abstract record Syn;
public sealed record SNum(double Value) : Syn;
public sealed record SName(string Name) : Syn;
public sealed record SCall(string Function, IReadOnlyList<Syn> Args) : Syn;
public sealed record SUnary(string Op, Syn Operand) : Syn;
public sealed record SBinary(string Op, Syn Left, Syn Right) : Syn;
public sealed record STernary(Syn Condition, Syn WhenTrue, Syn WhenFalse) : Syn;
public sealed record SMember(Syn Target, string Member) : Syn;
public sealed record SIndex(Syn Target, Syn Index) : Syn;

public abstract record Stmt;
public sealed record SAssign(Syn Target, Syn Value) : Stmt;
public sealed record SIf(Syn Condition, IReadOnlyList<Stmt> Then, IReadOnlyList<Stmt> Else) : Stmt;
public sealed record SLoop(IReadOnlyList<Stmt> Body) : Stmt;
/// <summary><c>return</c>, <c>discard</c>, <c>break</c> or <c>continue</c>.</summary>
public sealed record SJump(string Kind) : Stmt;

public sealed class GlslParser
{
    private static readonly string[] MultiCharOps = ["<<=", ">>=", "<<", ">>", "<=", ">=", "==", "!=", "&&", "||", "^^", "+=", "-=", "*=", "/=", "++", "--"];

    private static readonly Dictionary<string, int> Precedence = new()
    {
        ["||"] = 1, ["^^"] = 2, ["&&"] = 3, ["|"] = 4, ["^"] = 5, ["&"] = 6,
        ["=="] = 7, ["!="] = 7, ["<"] = 8, [">"] = 8, ["<="] = 8, [">="] = 8,
        ["<<"] = 9, [">>"] = 9, ["+"] = 10, ["-"] = 10, ["*"] = 11, ["/"] = 11, ["%"] = 11,
    };

    private readonly List<string> _tokens;
    private int _pos;

    private GlslParser(List<string> tokens) => _tokens = tokens;

    /// <summary>Parses the body of <c>void main()</c> in a translated shader.</summary>
    public static IReadOnlyList<Stmt> ParseMain(string glsl)
    {
        int main = glsl.IndexOf("void main()", StringComparison.Ordinal);
        if (main < 0)
            throw new FormatException("no main()");
        int open = glsl.IndexOf('{', main);
        var parser = new GlslParser(Tokenize(glsl.AsSpan(open)));
        return parser.ParseBlock();
    }

    /// <summary>Parses one expression, for tests.</summary>
    public static Syn ParseExpression(string text) => new GlslParser(Tokenize(text)).ParseExpr();

    /// <summary>Parses a statement list without the surrounding braces, for tests.</summary>
    public static IReadOnlyList<Stmt> ParseStatements(string text) => new GlslParser(Tokenize("{" + text + "}")).ParseBlock();

    public static List<string> Tokenize(ReadOnlySpan<char> text)
    {
        var tokens = new List<string>();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text[(i + 2)..].IndexOf("*/");
                i = end < 0 ? text.Length : i + 2 + end + 2;
                continue;
            }
            int start = i;
            if (char.IsLetter(c) || c == '_')
            {
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
            }
            else if (char.IsDigit(c) || (c == '.' && i + 1 < text.Length && char.IsDigit(text[i + 1])))
            {
                if (c == '0' && i + 1 < text.Length && (text[i + 1] is 'x' or 'X'))
                {
                    i += 2;
                    while (i < text.Length && char.IsAsciiHexDigit(text[i])) i++;
                }
                else
                {
                    while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.')) i++;
                    if (i < text.Length && text[i] is 'e' or 'E')
                    {
                        i++;
                        if (i < text.Length && text[i] is '+' or '-') i++;
                        while (i < text.Length && char.IsDigit(text[i])) i++;
                    }
                }
                while (i < text.Length && text[i] is 'u' or 'U' or 'f' or 'F' or 'l' or 'L') i++;
            }
            else
            {
                string? op = null;
                foreach (var candidate in MultiCharOps)
                {
                    if (text[i..].StartsWith(candidate))
                    {
                        op = candidate;
                        break;
                    }
                }
                i += op?.Length ?? 1;
            }
            tokens.Add(text[start..i].ToString());
        }
        return tokens;
    }

    private string Peek(int ahead = 0) => _pos + ahead < _tokens.Count ? _tokens[_pos + ahead] : "";

    private string Next() => _pos < _tokens.Count ? _tokens[_pos++] : throw new FormatException("unexpected end of shader");

    private void Expect(string token)
    {
        string got = Next();
        if (got != token)
            throw new FormatException($"expected '{token}' but found '{got}' at token {_pos}: …{string.Join(" ", _tokens.Skip(Math.Max(0, _pos - 8)).Take(16))}…");
    }

    private List<Stmt> ParseBlock()
    {
        Expect("{");
        var list = new List<Stmt>();
        while (Peek() != "}")
            ParseStatement(list);
        Expect("}");
        return list;
    }

    private List<Stmt> ParseBody()
    {
        if (Peek() == "{")
            return ParseBlock();
        var list = new List<Stmt>();
        ParseStatement(list);
        return list;
    }

    private void ParseStatement(List<Stmt> into)
    {
        string token = Peek();
        switch (token)
        {
            case "{":
                into.AddRange(ParseBlock());
                return;
            case ";":
                Next();
                return;
            case "if":
            {
                Next();
                Expect("(");
                var condition = ParseExpr();
                Expect(")");
                var then = ParseBody();
                IReadOnlyList<Stmt> otherwise = [];
                if (Peek() == "else")
                {
                    Next();
                    otherwise = ParseBody();
                }
                into.Add(new SIf(condition, then, otherwise));
                return;
            }
            case "while":
            {
                Next();
                Expect("(");
                ParseExpr();
                Expect(")");
                into.Add(new SLoop(ParseBody()));
                return;
            }
            case "do":
            {
                Next();
                var body = ParseBody();
                Expect("while");
                Expect("(");
                ParseExpr();
                Expect(")");
                Expect(";");
                into.Add(new SLoop(body));
                return;
            }
            case "for":
            {
                Next();
                Expect("(");
                for (int depth = 1; depth > 0;)
                {
                    string t = Next();
                    if (t == "(") depth++;
                    else if (t == ")") depth--;
                }
                into.Add(new SLoop(ParseBody()));
                return;
            }
            case "return" or "discard" or "break" or "continue":
                Next();
                Expect(";");
                into.Add(new SJump(token));
                return;
            case "switch":
                throw new FormatException("switch statements are not supported");
        }

        if (IsTypeWord(token))
        {
            while (IsTypeWord(Peek()))
                Next();
            do
            {
                string name = Next();
                if (Peek() == "[")
                {
                    while (Next() != "]") { }
                }
                if (Peek() == "=")
                {
                    Next();
                    into.Add(new SAssign(new SName(name), ParseExpr()));
                }
            } while (Peek() == "," && Next() == ",");
            Expect(";");
            return;
        }

        var target = ParseExpr();
        string op = Peek();
        if (op == "=")
        {
            Next();
            into.Add(new SAssign(target, ParseExpr()));
        }
        else if (op is "+=" or "-=" or "*=" or "/=")
        {
            Next();
            into.Add(new SAssign(target, new SBinary(op[..1], target, ParseExpr())));
        }
        else if (op is "++" or "--")
        {
            Next();
            into.Add(new SAssign(target, new SBinary(op[..1], target, new SNum(1))));
        }
        Expect(";");
    }

    private static bool IsTypeWord(string token) => token switch
    {
        "precise" or "const" or "highp" or "mediump" or "lowp" or "float" or "double" or "int" or "uint" or "bool" => true,
        _ => token.Length >= 4 && (token.StartsWith("vec") || token[1..].StartsWith("vec") || token.StartsWith("mat"))
             && char.IsDigit(token[^1]) && !token.Contains('_'),
    };

    private Syn ParseExpr()
    {
        var condition = ParseBinary(1);
        if (Peek() != "?")
            return condition;
        Next();
        var whenTrue = ParseExpr();
        Expect(":");
        var whenFalse = ParseExpr();
        return new STernary(condition, whenTrue, whenFalse);
    }

    private Syn ParseBinary(int minPrecedence)
    {
        var left = ParseUnary();
        while (Precedence.TryGetValue(Peek(), out int precedence) && precedence >= minPrecedence)
        {
            string op = Next();
            var right = ParseBinary(precedence + 1);
            left = new SBinary(op, left, right);
        }
        return left;
    }

    private Syn ParseUnary()
    {
        string token = Peek();
        if (token is "-" or "!" or "~" or "+")
        {
            Next();
            return new SUnary(token, ParseUnary());
        }
        return ParsePostfix();
    }

    private Syn ParsePostfix()
    {
        var e = ParsePrimary();
        while (true)
        {
            if (Peek() == ".")
            {
                Next();
                e = new SMember(e, Next());
            }
            else if (Peek() == "[")
            {
                Next();
                var index = ParseExpr();
                Expect("]");
                e = new SIndex(e, index);
            }
            else
            {
                return e;
            }
        }
    }

    private Syn ParsePrimary()
    {
        string token = Next();
        if (token == "(")
        {
            var inner = ParseExpr();
            Expect(")");
            return inner;
        }
        if (char.IsDigit(token[0]) || token[0] == '.')
            return new SNum(ParseNumber(token));
        if (token is "true" or "false")
            return new SNum(token == "true" ? 1 : 0);
        if (Peek() == "(")
        {
            Next();
            var args = new List<Syn>();
            while (Peek() != ")")
            {
                args.Add(ParseExpr());
                if (Peek() == ",")
                    Next();
            }
            Expect(")");
            return new SCall(token, args);
        }
        return new SName(token);
    }

    private static double ParseNumber(string token)
    {
        // 'f'/'F' are hex digits, so hex literals only lose integer suffixes.
        if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ulong.Parse(token[2..].TrimEnd('u', 'U', 'l', 'L'), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return double.Parse(token.TrimEnd('u', 'U', 'f', 'F', 'l', 'L'), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>Source text of a syntax node, used to name leaves the trace stops at.</summary>
    public static string Text(Syn syn) => syn switch
    {
        SNum n => n.Value.ToString(CultureInfo.InvariantCulture),
        SName n => n.Name,
        SMember m => Text(m.Target) + "." + m.Member,
        SIndex ix => Text(ix.Target) + "[" + Text(ix.Index) + "]",
        SCall c => c.Function + "(" + string.Join(", ", c.Args.Select(Text)) + ")",
        SUnary u => u.Op + Text(u.Operand),
        SBinary b => "(" + Text(b.Left) + " " + b.Op + " " + Text(b.Right) + ")",
        STernary t => "(" + Text(t.Condition) + " ? " + Text(t.WhenTrue) + " : " + Text(t.WhenFalse) + ")",
        _ => syn.ToString(),
    };
}
