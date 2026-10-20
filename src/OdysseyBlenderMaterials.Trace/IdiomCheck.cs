namespace OdysseyBlenderMaterials.Trace;

/// <summary>
/// Checks that rewriting preserved meaning: evaluates each output before and after on random inputs and reports outputs
/// whose values differ. Leaves read through a swizzle are 4-vectors, other leaves scalars; textures are smooth functions
/// of their coordinates (<see cref="NumericEvaluator"/>), so a wrong coordinate shows up too.
/// </summary>
internal static class IdiomCheck
{
    private const int Trials = 3;

    /// <param name="before">Per-component outputs (<c>name.x</c>).</param>
    /// <param name="after">Rewritten outputs, possibly merged (<c>name.xyz</c>).</param>
    /// <returns>One message per output that differs or couldn't be evaluated.</returns>
    public static List<string> Compare(IReadOnlyList<(string Name, Expr Value)> before, IReadOnlyList<(string Name, Expr Value)> after)
    {
        var vectors = ExprWalk.PostOrder(before.Concat(after).Select(o => o.Value)).OfType<Swizzle>()
            .Select(s => s.Vector).OfType<Leaf>().Select(l => l.Name).ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        for (int trial = 0; trial < Trials; trial++)
        {
            double[] Leaf(Leaf leaf)
            {
                // Matrix rows (view[2], …) are vectors even when the original reads only some rows of them.
                int width = vectors.Contains(leaf.Name) || leaf.Name.EndsWith(']') && !leaf.Name.StartsWith("cMat", StringComparison.Ordinal) ? 4 : 1;
                return Enumerable.Range(0, width).Select(i => Hash(leaf.Name, trial, i)).ToArray();
            }
            var expected = new NumericEvaluator(Leaf, Load(trial));
            var actual = new NumericEvaluator(Leaf, Load(trial));
            var reference = new Dictionary<string, double>(StringComparer.Ordinal);
            try
            {
                foreach (var (name, value) in before)
                    reference[name] = expected.Eval(value)[0];
            }
            catch (NotSupportedException ex)
            {
                return [$"idiom check skipped: {ex.Message}"];
            }
            foreach (var (name, value) in after)
            {
                double[] result;
                try
                {
                    result = actual.Eval(value);
                }
                catch (NotSupportedException ex)
                {
                    string? at = ex.InnerException?.StackTrace?.Split('\n')[0].Trim();
                    problems.Add($"idiom check: {name} not evaluable ({ex.Message}{(at != null ? ", " + at : "")})");
                    continue;
                }
                int dot = name.LastIndexOf('.');
                string mask = name[(dot + 1)..];
                for (int i = 0; i < mask.Length; i++)
                {
                    string component = name[..dot] + "." + mask[i];
                    double got = result.Length == 1 ? result[0] : result[i];
                    if (reference.TryGetValue(component, out double want) && !Close(want, got))
                        problems.Add($"idiom check: {component} differs (trial {trial}: {want} before, {got} after)");
                }
            }
        }
        return problems.Distinct().ToList();
    }

    private static Func<string, int, double[]> Load(int trial) =>
        (block, row) => Enumerable.Range(0, 4).Select(i => Hash(block + "#" + row, trial, i)).ToArray();

    private static bool Close(double a, double b)
    {
        if (double.IsNaN(a) || double.IsNaN(b))
            return double.IsNaN(a) && double.IsNaN(b);
        if (double.IsInfinity(a) || double.IsInfinity(b))
            return a == b;
        return Math.Abs(a - b) <= 1e-6 * Math.Max(1, Math.Abs(a));
    }

    // Positive values keep sqrt and log2 finite on most paths, so the comparison isn't vacuous.
    private static double Hash(string name, int trial, int component)
    {
        uint h = 2166136261;
        foreach (char ch in name)
            h = (h ^ ch) * 16777619;
        h = (h ^ (uint)(trial * 31 + component)) * 16777619;
        h ^= h >> 13;
        h *= 0x5bd1e995;
        h ^= h >> 15;
        return 0.05 + (h % 95000) / 100000.0;
    }
}
