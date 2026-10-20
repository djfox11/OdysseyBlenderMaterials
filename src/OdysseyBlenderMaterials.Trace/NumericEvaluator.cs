namespace OdysseyBlenderMaterials.Trace;

/// <summary>
/// Evaluates traced expressions on numbers (component-wise, scalars broadcast), so what an expression computes can be
/// recognised by testing it on random inputs. Unknown functions throw <see cref="NotSupportedException"/>.
/// </summary>
internal sealed class NumericEvaluator(Func<Leaf, double[]> leaf, Func<string, int, double[]> load)
{
    private readonly Dictionary<Expr, double[]> _memo = new(ReferenceEqualityComparer.Instance);

    public double[] Eval(Expr e)
    {
        try
        {
            return EvalNode(e);
        }
        catch (IndexOutOfRangeException ex)
        {
            // A computed index (array read, matrix row) that only makes sense with the game's real inputs.
            throw new NotSupportedException("index out of range", ex);
        }
    }

    private double[] EvalNode(Expr e)
    {
        if (_memo.TryGetValue(e, out var cached))
            return cached;
        double[] result = e switch
        {
            Const c => [c.Value],
            Leaf l => leaf(l),
            Swizzle s => Pick(Eval(s.Vector), s.Mask),
            Unary u => Map(Eval(u.Operand), x => u.Op switch
            {
                "-" => -x,
                "!" => x == 0 ? 1 : 0,
                "~" => ~(long)x,
                _ => throw new NotSupportedException(u.Op),
            }),
            Binary b => Zip(Eval(b.Left), Eval(b.Right), (x, y) => BinaryOp(b.Op, x, y)),
            Select s => Eval(s.Condition)[0] != 0 ? Eval(s.WhenTrue) : Eval(s.WhenFalse),
            Call c => CallOp(c),
            _ => throw new NotSupportedException(e.GetType().Name),
        };
        _memo[e] = result;
        return result;
    }

    /// <summary>
    /// A stand-in texture: a smooth function of the sampler, coordinates and level, so expressions that differ in how they
    /// compute coordinates give different samples.
    /// </summary>
    private double[] Sample(Call c)
    {
        double seed = c.Args[0] is Leaf s ? (uint)StringComparer.Ordinal.GetHashCode(s.Name) % 1000 / 100.0 : 0;
        var coordinates = c.Args.Skip(1).SelectMany(Eval).ToArray();
        var texel = new double[4];
        for (int i = 0; i < 4; i++)
        {
            double phase = seed + i;
            for (int j = 0; j < coordinates.Length; j++)
                phase += coordinates[j] * (1.3 + 0.7 * i + 0.37 * j);
            texel[i] = 0.5 + 0.5 * Math.Sin(phase);
        }
        return texel;
    }

    private static double[] Pick(double[] v, string mask)
    {
        var r = new double[mask.Length];
        for (int i = 0; i < mask.Length; i++)
        {
            int index = "xyzw".IndexOf(mask[i]);
            r[i] = v.Length == 1 ? v[0] : index < v.Length ? v[index] : throw new NotSupportedException("swizzle out of range");
        }
        return r;
    }

    private static double[] Map(double[] v, Func<double, double> f) => v.Select(f).ToArray();

    private static double[] Zip(double[] a, double[] b, Func<double, double, double> f)
    {
        int n = Math.Max(a.Length, b.Length);
        if (a.Length != 1 && b.Length != 1 && a.Length != b.Length)
            throw new NotSupportedException("width mismatch");
        var r = new double[n];
        for (int i = 0; i < n; i++)
            r[i] = f(a.Length == 1 ? a[0] : a[i], b.Length == 1 ? b[0] : b[i]);
        return r;
    }

    private static double BinaryOp(string op, double x, double y) => op switch
    {
        "+" => x + y,
        "-" => x - y,
        "*" => x * y,
        "/" => x / y,
        "%" => x % y,
        "<" => x < y ? 1 : 0,
        ">" => x > y ? 1 : 0,
        "<=" => x <= y ? 1 : 0,
        ">=" => x >= y ? 1 : 0,
        "==" => x == y ? 1 : 0,
        "!=" => x != y ? 1 : 0,
        "&&" => x != 0 && y != 0 ? 1 : 0,
        "||" => x != 0 || y != 0 ? 1 : 0,
        "^^" => (x != 0) != (y != 0) ? 1 : 0,
        "<<" => (long)x << (int)y,
        ">>" => (long)x >> (int)y,
        "&" => (long)x & (long)y,
        "|" => (long)x | (long)y,
        "^" => (long)x ^ (long)y,
        _ => throw new NotSupportedException(op),
    };

    private double[] CallOp(Call c)
    {
        string f = c.Function;
        if (f == "load" && c.Args is [Leaf block, var row])
            return load(block.Name, (int)Eval(row)[0]);
        if (f == "loadElement" && c.Args is [Leaf elementBlock, var elementRow, var component])
            return [load(elementBlock.Name, (int)Eval(elementRow)[0])[(int)Eval(component)[0] & 3]];
        if (f == "index" && c.Args.Count == 2)
            return [Eval(c.Args[0])[(int)Eval(c.Args[1])[0]]];
        if (f.EndsWith("vec2", StringComparison.Ordinal) || f.EndsWith("vec3", StringComparison.Ordinal) || f.EndsWith("vec4", StringComparison.Ordinal))
        {
            int width = f[^1] - '0';
            var parts = c.Args.SelectMany(Eval).ToArray();
            return parts.Length == 1 ? Enumerable.Repeat(parts[0], width).ToArray() : parts;
        }
        if (f.StartsWith("texture", StringComparison.Ordinal) || f.StartsWith("texel", StringComparison.Ordinal))
            return Sample(c);
        if (f is "mulDir" or "mulPoint" && c.Args is [Leaf matrix, var operand])
        {
            var v = Eval(operand);
            int rows = matrix.Name == "projView" ? 4 : 3;
            var result = new double[rows];
            for (int r = 0; r < rows; r++)
            {
                var matrixRow = leaf(new Leaf($"{matrix.Name}[{r}]"));
                result[r] = matrixRow[0] * v[0] + matrixRow[1] * v[1] + matrixRow[2] * v[2] + (f == "mulPoint" ? matrixRow[3] : 0);
            }
            return result;
        }
        var a = c.Args.Select(Eval).ToArray();
        switch (f)
        {
            case "dot":
                return [a[0].Zip(a[1], (x, y) => x * y).Sum()];
            case "length":
                return [Math.Sqrt(a[0].Sum(x => x * x))];
            case "normalize":
            {
                double length = Math.Sqrt(a[0].Sum(x => x * x));
                return a[0].Select(x => x / length).ToArray();
            }
            case "cross":
                return [a[0][1] * a[1][2] - a[0][2] * a[1][1], a[0][2] * a[1][0] - a[0][0] * a[1][2], a[0][0] * a[1][1] - a[0][1] * a[1][0]];
            case "mix":
                return Zip(a[0], Zip(Zip(a[1], a[0], (y, x) => y - x), a[2], (d, t) => d * t), (x, d) => x + d);
        }
        Func<double, double>? unary = f switch
        {
            "saturate" => x => Math.Clamp(x, 0, 1),
            "abs" => Math.Abs,
            "sqrt" => Math.Sqrt,
            "inversesqrt" => x => 1 / Math.Sqrt(x),
            "exp2" => x => Math.Pow(2, x),
            "log2" => Math.Log2,
            "exp" => Math.Exp,
            "log" => Math.Log,
            "sin" => Math.Sin,
            "cos" => Math.Cos,
            "floor" => Math.Floor,
            "ceil" => Math.Ceiling,
            "trunc" or "int" or "uint" => Math.Truncate,
            "fract" => x => x - Math.Floor(x),
            "sign" => x => Math.Sign(x),
            "float" or "double" or "precise" => x => x,
            "bool" => x => x != 0 ? 1 : 0,
            "floatBitsToInt" => x => BitConverter.SingleToInt32Bits((float)x),
            "floatBitsToUint" => x => BitConverter.SingleToUInt32Bits((float)x),
            "intBitsToFloat" => x => BitConverter.Int32BitsToSingle((int)(long)x),
            "uintBitsToFloat" => x => BitConverter.UInt32BitsToSingle((uint)(long)x),
            _ => null,
        };
        if (unary != null && a.Length == 1)
            return Map(a[0], unary);
        Func<double, double, double>? binary = f switch
        {
            "min" => Math.Min,
            "max" => Math.Max,
            "pow" => Math.Pow,
            "step" => (edge, x) => x < edge ? 0 : 1,
            _ => null,
        };
        if (binary != null && a.Length == 2)
            return Zip(a[0], a[1], binary);
        if (f == "clamp" && a.Length == 3)
            return Zip(Zip(a[0], a[1], Math.Max), a[2], Math.Min);
        throw new NotSupportedException(f);
    }
}
