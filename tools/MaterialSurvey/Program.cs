using System.Text;
using BfresLibrary;
using OdysseyParticleStudio.Formats;
using OdysseyParticleStudio.Smo;
using OdysseyParticleStudio.Smo.Actors;
using ShaderLibrary;

// MaterialSurvey <romfs> [out.md]: for every model material in ObjectData, which alRenderMaterial option values it uses
// (stored or defaulted), which sampler assigns, and whether a program resolves for each of its shapes. The report tells
// the Blender builder which option values it has to support, most frequent first.
if (args.Length < 1)
{
    Console.Error.WriteLine("MaterialSurvey <romfs> [out.md]");
    return 1;
}
var romFs = GameRomFs.TryOpen(args[0], out var error) ?? throw new InvalidOperationException(error);
string outPath = args.Length > 1 ? args[1] : Path.Combine("out", "material-survey.md");

var shaderSarc = SarcArchive.Open(Path.Combine(romFs.Root, "ShaderData", "alRenderMaterial.szs"));
var bfsha = new BfshaFile(new MemoryStream(shaderSarc.Find("alRenderMaterial.bfsha")!.Data.ToArray()));
var model = bfsha.ShaderModels["alRenderMaterial"];
var programs = MaterialShaderArchive.Load(romFs);

var shaderModels = new Dictionary<string, int>();
var values = new Dictionary<(string Option, string Value), Tally>();
var unknownOptions = new Dictionary<string, Tally>();
var samplerAssigns = new Dictionary<string, Tally>();
var optionSets = new HashSet<string>();
// Per program: its static option values (in StaticOptions order, skin count included) and a material that uses it.
var optionNames = model.StaticOptions.Values.Select(o => o.Name).Append("cSkinWeightNum").Distinct().ToArray();
var programOptions = new SortedDictionary<int, (string[] Values, string Example)>();
int archives = 0, unreadable = 0, bfresCount = 0, materials = 0, shapes = 0, resolved = 0;

foreach (var path in Directory.EnumerateFiles(romFs.ObjectDataDirectory, "*.szs").Order())
{
    string archive = Path.GetFileNameWithoutExtension(path);
    SarcArchive sarc;
    try { sarc = SarcArchive.Open(path); } catch { unreadable++; continue; }
    archives++;
    foreach (var entry in sarc.Entries.Where(e => e.Name.EndsWith(".bfres", StringComparison.Ordinal)))
    {
        ResFile res;
        try { res = new ResFile(new MemoryStream(entry.Data.ToArray())); } catch { unreadable++; continue; }
        bfresCount++;
        foreach (var mdl in res.Models.Values)
        {
            foreach (var material in mdl.Materials.Values)
            {
                var assign = material.ShaderAssign;
                string shaderModel = assign == null ? "(none)" : assign.ShaderArchiveName + "/" + assign.ShadingModelName;
                shaderModels[shaderModel] = shaderModels.GetValueOrDefault(shaderModel) + 1;
                if (assign == null || assign.ShaderArchiveName != "alRenderMaterial" || assign.ShadingModelName != model.Name)
                    continue;
                materials++;
                string example = $"{archive}/{material.Name}";

                var stored = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < assign.ShaderOptions.Count; i++)
                    stored[assign.ShaderOptions.GetKey(i)] = assign.ShaderOptions[i].String;
                var set = new StringBuilder();
                var vector = new string[optionNames.Length];
                int slot = 0;
                foreach (var option in model.StaticOptions.Values)
                {
                    bool isStored = stored.TryGetValue(option.Name, out var value);
                    value ??= option.DefaultChoice;
                    Count(values, (option.Name, value), example, isStored);
                    set.Append(option.Name).Append('=').Append(value).Append(';');
                    vector[slot++] = value;
                }
                optionSets.Add(set.ToString());
                foreach (var name in stored.Keys.Where(k => !model.StaticOptions.ContainsKey(k) && !model.DynamicOptions.ContainsKey(k)))
                    Count(unknownOptions, name, example, true);
                for (int i = 0; i < assign.SamplerAssigns.Count; i++)
                    Count(samplerAssigns, assign.SamplerAssigns.GetKey(i) + "=" + assign.SamplerAssigns[i], example, true);

                foreach (var shape in mdl.Shapes.Values.Where(s => mdl.Materials[s.MaterialIndex] == material))
                {
                    shapes++;
                    if (programs.Find(material, shape.VertexSkinCount) is not { } program)
                        continue;
                    resolved++;
                    if (!programOptions.ContainsKey(program.Index))
                    {
                        var withSkin = (string[])vector.Clone();
                        withSkin[Array.IndexOf(optionNames, "cSkinWeightNum")] = shape.VertexSkinCount.ToString();
                        programOptions[program.Index] = (withSkin, example);
                    }
                }
            }
        }
    }
}

var report = new StringBuilder();
report.AppendLine("# alRenderMaterial option census").AppendLine();
report.AppendLine($"- {archives} ObjectData archives ({unreadable} unreadable archives or BFRES), {bfresCount} BFRES");
report.AppendLine($"- {materials} alRenderMaterial materials, {optionSets.Count} distinct static option sets");
report.AppendLine($"- {resolved}/{shapes} shapes resolve to a program");
report.AppendLine().AppendLine("## Shader models").AppendLine();
foreach (var (name, n) in shaderModels.OrderByDescending(p => p.Value))
    report.AppendLine($"- `{name}`: {n}");

var byOption = values.GroupBy(v => v.Key.Option).ToDictionary(g => g.Key, g => g.ToList());
var varying = model.StaticOptions.Values.Where(o => byOption[o.Name].Count > 1).OrderBy(o => o.Name, StringComparer.Ordinal).ToList();
report.AppendLine().AppendLine($"## Options that vary ({varying.Count} of {model.StaticOptions.Count})").AppendLine();
report.AppendLine("Counts are materials; \"stored\" is how many of them store the value instead of defaulting to it.").AppendLine();
foreach (var option in varying)
{
    report.AppendLine($"### `{option.Name}`").AppendLine();
    report.AppendLine($"Default `{option.DefaultChoice}`; declared choices: {string.Join(" ", option.Choices.Keys.Select(c => $"`{c}`"))}").AppendLine();
    report.AppendLine("| Value | Materials | Stored | Examples |").AppendLine("|---|---|---|---|");
    foreach (var (key, tally) in byOption[option.Name].OrderByDescending(v => v.Value.Count))
        report.AppendLine($"| `{key.Value}` | {tally.Count} | {tally.Stored} | {string.Join(", ", tally.Examples)} |");
    report.AppendLine();
}

var constant = model.StaticOptions.Values.Where(o => byOption[o.Name].Count == 1).OrderBy(o => o.Name, StringComparer.Ordinal);
report.AppendLine("## Options with one value everywhere").AppendLine();
report.AppendLine(string.Join(", ", constant.Select(o => $"`{o.Name}={byOption[o.Name][0].Key.Value}`"))).AppendLine();

report.AppendLine("## Sampler assigns (shader sampler = material sampler)").AppendLine();
report.AppendLine("| Assign | Materials | Examples |").AppendLine("|---|---|---|");
foreach (var (name, tally) in samplerAssigns.OrderByDescending(p => p.Value.Count))
    report.AppendLine($"| `{name}` | {tally.Count} | {string.Join(", ", tally.Examples)} |");

if (unknownOptions.Count > 0)
{
    report.AppendLine().AppendLine("## Stored options the shader model doesn't declare").AppendLine();
    foreach (var (name, tally) in unknownOptions.OrderByDescending(p => p.Value.Count))
        report.AppendLine($"- `{name}`: {tally.Count} (e.g. {string.Join(", ", tally.Examples)})");
}

// Single-option pairs: programs whose options differ in exactly one option. Diffing their traces shows what that option
// does with everything else held fixed. Programs are grouped by a hash of their options minus one.
var pairs = new List<(string Option, string A, string B, int ProgramA, int ProgramB, string ExampleA, string ExampleB)>();
var entries = programOptions.ToList();
var slotHashes = entries.Select(e => e.Value.Values.Select((v, i) => Mix((ulong)StringComparer.Ordinal.GetHashCode(v), (ulong)i)).ToArray()).ToList();
var totals = slotHashes.Select(h => h.Aggregate(0UL, (a, b) => a + b)).ToList();
for (int o = 0; o < optionNames.Length; o++)
{
    var groups = new Dictionary<ulong, List<int>>();
    for (int p = 0; p < entries.Count; p++)
    {
        ulong key = totals[p] - slotHashes[p][o];
        if (!groups.TryGetValue(key, out var list))
            groups[key] = list = [];
        list.Add(p);
    }
    var seen = new Dictionary<(string, string), int>();
    foreach (var list in groups.Values.Where(l => l.Count > 1))
    {
        for (int i = 0; i < list.Count; i++)
        {
            for (int j = i + 1; j < list.Count; j++)
            {
                var (a, b) = (entries[list[i]], entries[list[j]]);
                string va = a.Value.Values[o], vb = b.Value.Values[o];
                if (va == vb || !SameExcept(a.Value.Values, b.Value.Values, o))
                    continue;
                if (string.CompareOrdinal(va, vb) > 0)
                    (a, b, va, vb) = (b, a, vb, va);
                int n = seen.GetValueOrDefault((va, vb));
                if (n >= 3)
                    continue;
                seen[(va, vb)] = n + 1;
                pairs.Add((optionNames[o], va, vb, a.Key, b.Key, a.Value.Example, b.Value.Example));
            }
        }
    }
}
string pairsPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outPath))!, "option-pairs.tsv");
var covered = pairs.SelectMany(p => new[] { (p.Option, p.A), (p.Option, p.B) }).ToHashSet();
var inUse = values.Keys.Where(k => byOption[k.Option].Count > 1).ToList();
report.AppendLine().AppendLine("## Single-option pairs").AppendLine();
report.AppendLine($"{programOptions.Count} programs; {pairs.Count} pairs differing in one option (up to 3 per value pair) in `option-pairs.tsv`.");
report.AppendLine($"{inUse.Count(covered.Contains)} of {inUse.Count} option values in use (of varying options) appear in a pair.");

Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
File.WriteAllText(outPath, report.ToString());
File.WriteAllLines(pairsPath, pairs.OrderBy(p => p.Option, StringComparer.Ordinal).ThenBy(p => p.A, StringComparer.Ordinal).ThenBy(p => p.B, StringComparer.Ordinal)
    .Select(p => $"{p.Option}	{p.A}	{p.B}	{p.ProgramA}	{p.ProgramB}	{p.ExampleA}	{p.ExampleB}")
    .Prepend("option	a	b	program_a	program_b	example_a	example_b"));
Console.WriteLine($"{materials} materials, {optionSets.Count} option sets, {varying.Count} varying options, {resolved}/{shapes} shapes resolved -> {outPath}");
return 0;

static bool SameExcept(string[] a, string[] b, int skip)
{
    for (int i = 0; i < a.Length; i++)
        if (i != skip && a[i] != b[i])
            return false;
    return true;
}

static ulong Mix(ulong value, ulong slot)
{
    // splitmix64 of (value, slot), so equal values in different options hash differently.
    ulong z = value * 0x9E3779B97F4A7C15UL + slot * 0xBF58476D1CE4E5B9UL + 0x94D049BB133111EBUL;
    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
    z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
    return z ^ (z >> 31);
}

static void Count<TKey>(Dictionary<TKey, Tally> tallies, TKey key, string example, bool stored) where TKey : notnull
{
    if (!tallies.TryGetValue(key, out var tally))
        tallies[key] = tally = new Tally();
    tally.Count++;
    if (stored)
        tally.Stored++;
    if (tally.Examples.Count < 3)
        tally.Examples.Add(example);
}

sealed class Tally
{
    public int Count;
    public int Stored;
    public List<string> Examples { get; } = [];
}
