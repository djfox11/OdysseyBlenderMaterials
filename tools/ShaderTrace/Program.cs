using System.Globalization;
using BfresLibrary;
using OdysseyBlenderMaterials.Trace;
using OdysseyParticleStudio.Formats;
using OdysseyParticleStudio.Smo;
using OdysseyParticleStudio.Smo.Actors;

// ShaderTrace <romfs> <ObjectData archive> <material> [--vertex] [--inline N] [--raw] [--out file] [--archive <shader archive>]
//   Traces the material's alRenderMaterial program (or the named shader archive's, e.g. alRenderCloudLayer): each fragment output as an expression over named textures, cMat
//   uniforms and vertex attributes, with the material's options and uniform values.
// ShaderTrace <romfs> --all <outdir>
//   Traces every distinct program ObjectData's materials use into <outdir>/<program>.txt, plus index.tsv (program,
//   materials, non-default options) and a summary of failures and notes.
// ShaderTrace <romfs> --agl <ShaderData archive> <program> <outdir> [MACRO=value ...]
//   Writes an agl source program's vertex and fragment GLSL for a variation, as Odyssey Particle Studio compiles it
//   (e.g. alDeferredShading), to port by hand. Game data: keep the output local.
if (args.Length < 3)
{
    Console.Error.WriteLine("ShaderTrace <romfs> <ObjectData archive> <material> [--vertex] [--inline N] [--out file]");
    Console.Error.WriteLine("ShaderTrace <romfs> --all <outdir>");
    Console.Error.WriteLine("ShaderTrace <romfs> --agl <ShaderData archive> <program> <outdir> [MACRO=value ...]");
    return 1;
}
var romFs = GameRomFs.TryOpen(args[0], out var error) ?? throw new InvalidOperationException(error);
if (args[1] == "--agl")
    return WriteAgl(args[2], args[3], args[4], args.Skip(5).Select(a => a.Split('=', 2)).ToDictionary(p => p[0], p => p[1]));
var archive = MaterialShaderArchive.Load(romFs, Option("--archive") ?? "alRenderMaterial");
int inline = Option("--inline") is { } n ? int.Parse(n, CultureInfo.InvariantCulture) : 40;

if (args[1] == "--all")
    return TraceAll(args[2]);

string archiveName = args[1], materialName = args[2];
string? outPath = Option("--out");
var found = Materials(Path.Combine(romFs.ObjectDataDirectory, archiveName + ".szs")).FirstOrDefault(m => m.Material.Name == materialName);
if (found.Material == null)
{
    Console.Error.WriteLine($"{archiveName} has no material {materialName}");
    return 1;
}
var program = archive.Find(found.Material, found.SkinCount);
if (program == null)
{
    Console.Error.WriteLine("no alRenderMaterial program for this material");
    return 1;
}
var trace = MaterialTrace.Trace(program.Model, program.Index, found.Material, inline, idioms: !args.Contains("--raw"));
string report = TraceReport.Format($"{archiveName}/{materialName} (skin count {found.SkinCount})", trace, program.Model, found.Material, args.Contains("--vertex"));
if (outPath != null)
{
    File.WriteAllText(outPath, report);
    Console.WriteLine($"{trace.Outputs.Count} outputs -> {outPath}");
}
else
{
    Console.Write(report);
}
return 0;

int TraceAll(string outDir)
{
    Directory.CreateDirectory(outDir);
    // One material per program; remember every material that uses it.
    var users = new SortedDictionary<int, List<string>>();
    var first = new Dictionary<int, (string Title, Material Material, MaterialProgram Program)>();
    foreach (var path in Directory.EnumerateFiles(romFs.ObjectDataDirectory, "*.szs").Order(StringComparer.Ordinal))
    {
        string name = Path.GetFileNameWithoutExtension(path);
        foreach (var (material, skinCount) in Materials(path))
        {
            if (archive.Find(material, skinCount) is not { } p)
                continue;
            if (!users.TryGetValue(p.Index, out var list))
            {
                users[p.Index] = list = [];
                first[p.Index] = ($"{name}/{material.Name} (skin count {skinCount})", material, p);
            }
            list.Add($"{name}/{material.Name}");
        }
    }

    int failed = 0;
    var notes = new Dictionary<string, int>();
    using var index = new StreamWriter(Path.Combine(outDir, "index.tsv"));
    index.WriteLine("program\tmaterials\texample\toptions");
    foreach (var (programIndex, list) in users)
    {
        var (title, material, p) = first[programIndex];
        string options = string.Join(" ", TraceReport.NonDefaultOptions(p.Model, material).Select(o => o.Name + "=" + o.Value));
        index.WriteLine($"{programIndex}\t{list.Distinct().Count()}\t{list[0]}\t{options}");
        try
        {
            var t = MaterialTrace.Trace(p.Model, programIndex, material, inline, idioms: !args.Contains("--raw"));
            var text = TraceReport.Format(title, t, p.Model, material, includeVertex: false)
                       + "\n## Used by\n" + string.Join("\n", list.Distinct().Select(u => "  " + u)) + "\n";
            File.WriteAllText(Path.Combine(outDir, programIndex + ".txt"), text);
            foreach (var note in t.Notes)
            {
                string kind = note.Split(':')[0];
                notes[kind] = notes.GetValueOrDefault(kind) + 1;
            }
        }
        catch (Exception ex)
        {
            failed++;
            File.WriteAllText(Path.Combine(outDir, programIndex + ".txt"), $"# {title}: program {programIndex}\n\nFAILED: {ex}\n");
            notes["failed: " + ex.Message.Split('\n')[0][..Math.Min(80, ex.Message.Length)]] =
                notes.GetValueOrDefault("failed: " + ex.Message.Split('\n')[0][..Math.Min(80, ex.Message.Length)]) + 1;
        }
    }
    Console.WriteLine($"{users.Count} programs traced, {failed} failed -> {outDir}");
    foreach (var (kind, count) in notes.OrderByDescending(p => p.Value))
        Console.WriteLine($"{count,6}  {kind}");
    return failed == 0 ? 0 : 2;
}

int WriteAgl(string archiveName, string programName, string outDir, Dictionary<string, string> macros)
{
    var sarc = SarcArchive.Open(Path.Combine(romFs.Root, "ShaderData", archiveName + ".szs"));
    var entry = sarc.Entries.FirstOrDefault(e => e.Name.EndsWith(".sharc", StringComparison.Ordinal));
    if (entry == null)
    {
        Console.Error.WriteLine($"{archiveName}.szs has no .sharc source archive");
        return 1;
    }
    var source = OdysseyParticleStudio.Vfx.Shaders.AglShaderArchive.Read(entry.Data.Span);
    var program = source.FindProgram(programName);
    if (program == null)
    {
        Console.Error.WriteLine($"{archiveName} has no program {programName}; programs: {string.Join(", ", source.Programs.Select(p => p.Name))}");
        return 1;
    }
    Directory.CreateDirectory(outDir);
    File.WriteAllText(Path.Combine(outDir, programName + ".vert.glsl"), source.BuildStage(program, false, macros));
    File.WriteAllText(Path.Combine(outDir, programName + ".frag.glsl"), source.BuildStage(program, true, macros));
    Console.WriteLine($"{programName}: macros {string.Join(" ", program.Macros.Select(m => $"{m.Name}[{string.Join("|", m.Values)}]"))} -> {outDir}");
    return 0;
}

IEnumerable<(Material Material, int SkinCount)> Materials(string archivePath)
{
    string shaderArchiveName = Option("--archive") ?? "alRenderMaterial";
    SarcArchive sarc;
    try { sarc = SarcArchive.Open(archivePath); } catch (IOException) { yield break; }
    foreach (var entry in sarc.Entries.Where(e => e.Name.EndsWith(".bfres", StringComparison.Ordinal)))
    {
        var res = new ResFile(new MemoryStream(entry.Data.ToArray()));
        foreach (var model in res.Models.Values)
        {
            var seen = new HashSet<(Material, int)>();
            foreach (var shape in model.Shapes.Values)
            {
                var material = model.Materials[shape.MaterialIndex];
                if (material.ShaderAssign?.ShaderArchiveName is { } shaderArchive && shaderArchive == shaderArchiveName
                    && seen.Add((material, shape.VertexSkinCount)))
                    yield return (material, shape.VertexSkinCount);
            }
        }
    }
}

string? Option(string name)
{
    int at = Array.IndexOf(args, name);
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
}
