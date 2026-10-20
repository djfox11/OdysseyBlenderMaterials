using OdysseyBlenderMaterials.Trace;
using Xunit;

namespace OdysseyBlenderMaterials.Tests;

public class TraceTests
{
    private sealed class TestResolver : ILeafResolver
    {
        public Expr Name(string name) => new Leaf(name);
        public Expr? Uniform(string block, int row, string mask)
        {
            if (block != "Mat")
                return null;
            var parts = mask.Select(c => (Expr)new Leaf($"m{row}.{c}")).ToList();
            return parts.Count == 1 ? parts[0] : Ex.Call("vec" + parts.Count, parts);
        }
        public string Sampler(string glslName) => glslName;
    }

    private static SymbolicEvaluator Run(string body)
    {
        var evaluator = new SymbolicEvaluator(new TestResolver());
        evaluator.Run(GlslParser.ParseStatements(body));
        return evaluator;
    }

    private static string Out(SymbolicEvaluator e, string name) => ExprPrinter.Inline(e.Environment[name]);

    [Theory]
    [InlineData("0x12A", 298)]
    [InlineData("0xFF", 255)]
    [InlineData("0xFFFFFFFFu", 4294967295)]
    [InlineData("1E-05", 1e-5)]
    [InlineData("8.40400028", 8.40400028)]
    public void ParsesNumbers(string text, double expected)
    {
        var syn = Assert.IsType<SNum>(GlslParser.ParseExpression(text));
        Assert.Equal(expected, syn.Value, 6);
    }

    [Fact]
    public void RespectsPrecedenceAndUnaryMinus()
    {
        var e = Run("o.x = a * -b + c;");
        Assert.Equal("c - a * b", Out(e, "o.x"));
    }

    [Fact]
    public void FoldsTranslatorNoise()
    {
        var e = Run("t = clamp(fma(x, 2.0, -0.0) + -0.0, 0.0, 1.0); o.x = t * 1.0;");
        Assert.Equal("saturate(x * 2)", Out(e, "o.x"));
    }

    [Fact]
    public void NeverFoldsToNonFiniteValues()
    {
        // A zero varying normalised (program 14660's tangents): 0 × inversesqrt(0) would fold to NaN.
        var e = Run("o.x = 0.0 * inversesqrt(0.0) + y; o.y = inversesqrt(0.0);");
        Assert.Equal("y", Out(e, "o.x"));
        Assert.Equal("inversesqrt(0)", Out(e, "o.y"));
    }

    [Fact]
    public void ReadsSignBitTestsAsComparisons()
    {
        // Double-sided materials: floatBitsToInt(gl_FrontFacing ? 1.0 : -1.0) <= 0 means "back facing".
        var e = Run("o.x = floatBitsToInt(s) <= 0 ? 1.0 : 2.0;");
        Assert.DoesNotContain("floatBitsToInt", Out(e, "o.x"));
        Assert.Contains("s <= 0", Out(e, "o.x"));
    }

    [Fact]
    public void InlinesTempsAndNamesUniforms()
    {
        var e = Run("precise float temp_0; temp_0 = Mat.data[25].w; o.x = temp_0 * temp_0;");
        Assert.Equal("m25.w * m25.w", Out(e, "o.x"));
    }

    [Fact]
    public void MergesIfIntoSelect()
    {
        var e = Run("t = a; if (c < 0.0) { t = b; } o.x = t;");
        Assert.Equal("c < 0 ? b : a", Out(e, "o.x"));
    }

    [Fact]
    public void RecordsDiscardConditionAndKeepsTheOtherPath()
    {
        var e = Run("t = a; if (alpha < 0.5) { t = b; discard; } o.x = t;");
        Assert.Equal("a", Out(e, "o.x"));
        Assert.Equal("alpha < 0.5", ExprPrinter.Inline(Assert.Single(e.DiscardConditions)));
    }

    [Fact]
    public void TracksComponentWritesAndSwizzles()
    {
        var e = Run("v = texture(s, uv).xyzw; w.x = v.y; w.y = v.x; o.x = w.y;");
        Assert.Equal("texture(sampler:s, uv).x", Out(e, "o.x"));
    }

    [Fact]
    public void CollapsesVectorConstructorsOfOneInput()
    {
        var e = Run("o.x = texture(s, vec2(in0.x, in0.y)).x;");
        Assert.Equal("texture(sampler:s, in0.xy).x", Out(e, "o.x"));
    }

    [Fact]
    public void MakesLoopAssignmentsOpaque()
    {
        var e = Run("t = 1.0; while (true) { t = t + 1.0; break; } o.x = t;");
        Assert.Equal("loop:t", Out(e, "o.x"));
        Assert.Contains(e.Notes, n => n.StartsWith("loop", StringComparison.Ordinal));
    }

    private static string Idioms(string body, string output)
    {
        var e = Run(body);
        return ExprPrinter.Inline(new IdiomRewriter().Rewrite(e.Environment[output]));
    }

    [Fact]
    public void RecognisesNormalize()
    {
        // As the translator emits normalize(n).x: n.x * inversesqrt(n.z² + (n.y² + n.x²)).
        Assert.Equal("normalize(n.xyz).x", Idioms("o.x = n.x * inversesqrt(fma(n.z, n.z, fma(n.y, n.y, n.x * n.x)));", "o.x"));
    }

    [Fact]
    public void RecognisesTransformRowsAndDot()
    {
        // Rows of a matrix are vector leaves view[r]; three terms against one row form a transform.
        Assert.Equal("mulDir(view, n.xyz).x", Idioms("o.x = n.z * view[0].z + (n.x * view[0].x + n.y * view[0].y);", "o.x"));
        Assert.Equal("dot(a.xyz, b.xyz)", Idioms("o.x = a.z * b.z + (a.x * b.x + a.y * b.y);", "o.x"));
    }

    [Fact]
    public void VectorizesComponentwiseExpressions()
    {
        var rewriter = new IdiomRewriter();
        var e = Run("o.x = s * t.x + u.x; o.y = s * t.y + u.y; o.z = -(s * t.z + u.z);");
        var parts = new[] { "o.x", "o.y", "o.z" }.Select(n => rewriter.Rewrite(e.Environment[n])).ToList();
        var vector = rewriter.Vectorize(parts);
        Assert.NotNull(vector);
        Assert.Equal("(s * t.xyz + u.xyz) * vec3(1, 1, -1)", ExprPrinter.Inline(vector));
    }

    [Fact]
    public void IdiomCheckAcceptsEquivalentAndFlagsDifferentRewrites()
    {
        var e = Run("o.x = n.x * inversesqrt(fma(n.z, n.z, fma(n.y, n.y, n.x * n.x)));");
        var before = e.Environment["o.x"];
        var after = new IdiomRewriter().Rewrite(before);
        Assert.Empty(IdiomCheck.Compare([("o.x", before)], [("o.x", after)]));
        var wrong = Ex.Swizzle(new Call("normalize", [Ex.Swizzle(new Leaf("n"), "xyz")]), "y");
        Assert.NotEmpty(IdiomCheck.Compare([("o.x", before)], [("o.x", wrong)]));
    }

    [Fact]
    public void PrinterNamesSharedSubexpressions()
    {
        var e = Run("t = sqrt(a + b); o.x = t * t; o.y = t;");
        string text = ExprPrinter.Print([("o.x", e.Environment["o.x"]), ("o.y", e.Environment["o.y"])]);
        Assert.Equal("v1 = sqrt(a + b)\no.x = v1 * v1\no.y = v1\n", text);
    }
}
