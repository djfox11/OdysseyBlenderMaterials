using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using OdysseyBlenderMaterials.Export;
using OdysseyParticleStudio.Smo;
using OdysseyParticleStudio.Smo.Actors;
using OdysseyParticleStudio.Vfx;

// ModelSweep <romfs> <out dir> [--shard i/n] [--only <prefix>]
//
// Runs every ObjectData archive through the export path BlenderExport uses (load, default pose, program lookup, trace,
// channel extraction, every texture decoded) without writing packages, and records per archive what worked and what
// didn't (archives-<i>.jsonl). Each program's graph is written once with a material that uses it (programs-<i>.json),
// for the Blender half of the sweep (tools/blender/sweep.py). Shards run as separate processes: merge them with
// tools/sweep_report.py.
if (args.Length < 2)
{
    Console.Error.WriteLine("ModelSweep <romfs> <out dir> [--shard i/n] [--only <prefix>]");
    return 1;
}
var romFs = GameRomFs.TryOpen(args[0], out var error) ?? throw new InvalidOperationException(error);
string outDir = args[1];
Directory.CreateDirectory(outDir);
string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;
var shard = (Option("--shard") ?? "0/1").Split('/').Select(int.Parse).ToArray();
string? only = Option("--only");

var archives = Directory.EnumerateFiles(romFs.ObjectDataDirectory, "*.szs")
    .Select(p => Path.GetFileNameWithoutExtension(p)!)
    .Where(n => only == null || n.StartsWith(only, StringComparison.Ordinal))
    .Order(StringComparer.Ordinal)
    .Where((_, i) => i % shard[1] == shard[0])
    .ToList();

var shaders = PackageExporter.ShaderArchives(romFs);
var programs = new JsonObject();
var examples = new JsonObject();      // program key -> a material using it (with its archive)
var uses = new Dictionary<string, int>(StringComparer.Ordinal);
var textureTable = new JsonObject();  // texture name -> colour space and size, for the Blender half
var decodedOk = new HashSet<string>(StringComparer.Ordinal);
var decodeFailures = new Dictionary<string, string>(StringComparer.Ordinal);

using var records = new StreamWriter(Path.Combine(outDir, $"archives-{shard[0]}.jsonl"));
var total = Stopwatch.StartNew();
int done = 0;
foreach (string name in archives)
{
    var clock = Stopwatch.StartNew();
    var record = new JsonObject { ["archive"] = name };
    try
    {
        Actor actor;
        try
        {
            actor = ActorLoader.Load(romFs, EffectDatabase.Empty, name);
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("has no model", StringComparison.Ordinal))
        {
            record["kind"] = "no-model";
            continue;
        }
        record["kind"] = "model";
        record["category"] = actor.Body.MaterialCategory;
        record["parts"] = actor.Parts.Count;
        record["capturable"] = actor.Capturable;
        if (actor.Warnings.Count > 0)
            record["warnings"] = new JsonArray(actor.Warnings.Select(w => (JsonNode)w).ToArray());

        string? action = MeshExport.DefaultAction(actor);
        record["action"] = action;
        var meshes = MeshExport.Pose(actor, action, 0);
        record["meshes"] = meshes.Count;
        if (meshes.Count == 0)
            continue;
        var engine = PackageExporter.EngineUniforms(PackageExporter.DefaultCamera(meshes, 1280, 960), null);

        var textureErrors = new JsonObject();
        string Texture(TextureEntry entry)
        {
            if (decodedOk.Contains(entry.Name) || decodeFailures.ContainsKey(entry.Name))
            {
                if (decodeFailures.TryGetValue(entry.Name, out var known))
                    textureErrors[entry.Name] = known;
                return entry.Name;
            }
            try
            {
                var (texture, _) = TextureExport.Decode(entry);
                decodedOk.Add(entry.Name);
                textureTable[entry.Name] = new JsonObject
                {
                    ["colorSpace"] = texture.ColorSpace, ["width"] = texture.Width, ["height"] = texture.Height,
                    ["exr"] = texture.File.EndsWith(".exr", StringComparison.Ordinal),
                };
            }
            catch (Exception ex)
            {
                string message = $"{ex.GetType().Name}: {ex.Message}";
                decodeFailures[entry.Name] = message;
                textureErrors[entry.Name] = message;
            }
            return entry.Name;
        }

        var materials = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mesh in meshes)
        {
            string key = $"{mesh.Owner.ArchiveName}/{mesh.Material.Name}/{mesh.SkinCount}";
            if (!seen.Add(key))
                continue;
            var entry = new JsonObject
            {
                ["key"] = key,
                ["owner"] = mesh.Owner.ArchiveName,
                ["category"] = mesh.Owner.MaterialCategory,
                ["translucent"] = MaterialShaderArchive.IsTranslucent(mesh.Material),
                ["attributes"] = new JsonArray(mesh.Attributes.Keys.Select(k => (JsonNode)k).ToArray()),
            };
            try
            {
                int before = programs.Count;
                var material = PackageExporter.ExportMaterial(mesh, shaders, engine, Texture, programs, TextWriter.Null);
                string program = material["program"]!.GetValue<string>();
                // Values JSON can't hold (infinities) would fail the package write: report them where they occur.
                foreach (var (part, node) in new[] { ("material", (JsonNode)material), ("program", programs[program]!) })
                {
                    try { node.ToJsonString(); }
                    catch (ArgumentException ex) { entry["error"] = $"{part} {program} not writable as JSON: {ex.Message[..60]}"; }
                }
                if (entry["error"] != null)
                {
                    if (programs.Count > before)
                        programs.Remove(program);
                    materials.Add(entry);
                    continue;
                }
                entry["program"] = program;
                entry["renderType"] = material["options"]?["cRenderType"]?.GetValue<string>() ?? "0";
                entry["samplers"] = material["samplers"]!.DeepClone();
                uses[program] = uses.GetValueOrDefault(program) + 1;
                if (programs.Count > before)
                {
                    material["archive"] = mesh.Owner.ArchiveName;
                    examples[program] = material;
                }
            }
            catch (Exception ex)
            {
                entry["error"] = $"{ex.GetType().Name}: {ex.Message}";
            }
            materials.Add(entry);
        }
        record["materials"] = materials;
        if (textureErrors.Count > 0)
            record["textureErrors"] = textureErrors;
    }
    catch (Exception ex)
    {
        record["kind"] = "error";
        record["error"] = $"{ex.GetType().Name}: {ex.Message}";
        record["stack"] = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
    }
    finally
    {
        record["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 3);
        records.WriteLine(record.ToJsonString());
        if (++done % 100 == 0)
        {
            records.Flush();
            Console.WriteLine($"shard {shard[0]}: {done}/{archives.Count} in {total.Elapsed.TotalMinutes:0.0} min");
        }
    }
}

foreach (var (key, count) in uses)
    if (programs[key] is JsonObject program)
        program["uses"] = count;
File.WriteAllText(Path.Combine(outDir, $"programs-{shard[0]}.json"), new JsonObject
{
    ["programs"] = programs,
    ["examples"] = examples,
    ["textures"] = textureTable,
}.ToJsonString());
Console.WriteLine($"shard {shard[0]}: {archives.Count} archives, {programs.Count} programs, {decodedOk.Count} textures decoded, " +
                  $"{decodeFailures.Count} failed, {total.Elapsed.TotalMinutes:0.0} min");
return 0;
