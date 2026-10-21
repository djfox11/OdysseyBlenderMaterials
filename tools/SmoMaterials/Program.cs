using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OdysseyBlenderMaterials.Export;
using OdysseyParticleStudio.Smo;

// smo-materials: builds packages for the Blender extension from the user's romfs dump. Meant to be shipped with and
// called by other add-ons (one self-contained exe); nothing from the game is bundled.
//
//   smo-materials export <romfs> <out dir> <archive>[,<archive>...|@list.txt] [--lighting css|<Stage>[/<area>|/scenario<n>]|preset:<name>]
//                 [--no-meshes] [--action <name>] [--frame <n>] [--camera <capture-info.json>] [--force] [--json]
//   smo-materials check-gl [--json]     whether stage lighting can be baked here (it needs OpenGL 4.5)
//   smo-materials version [--json]
//
// export writes one package for all the archives (one lighting bake, programs and textures shared) and keeps an
// existing package whose cache key matches (same tool, format, romfs, archives and options) unless --force.
// Exit codes: 0 done (or up to date), 1 usage, 2 failed, 3 stage lighting needs OpenGL 4.5. With --json the last line
// of the output is {"status": "ok" | "cached" | "error" | "no-opengl", ...}.
const int Usage = 1, Failed = 2, NoOpenGL = 3;
bool json = args.Contains("--json");
string toolVersion = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";
var positional = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] is "--lighting" or "--action" or "--frame" or "--camera")
        i++;
    else if (!args[i].StartsWith("--", StringComparison.Ordinal))
        positional.Add(args[i]);
}

int Finish(int code, string status, JsonObject? details = null, string? message = null)
{
    if (message != null)
        (code == 0 ? Console.Out : Console.Error).WriteLine(message);
    if (json)
    {
        var result = details ?? new JsonObject();
        result["status"] = status;
        if (message != null)
            result["message"] = message;
        Console.WriteLine(result.ToJsonString());
    }
    return code;
}

switch (positional.FirstOrDefault())
{
    case "version":
        return Finish(0, "ok", new JsonObject { ["tool"] = toolVersion, ["format"] = PackageExporter.FormatVersion },
            $"smo-materials {toolVersion} (package format {PackageExporter.FormatVersion})");
    case "check-gl":
        return LightingBake.CheckOpenGL(out string description)
            ? Finish(0, "ok", new JsonObject { ["opengl"] = description }, description)
            : Finish(NoOpenGL, "no-opengl", null, description);
    case "export" when positional.Count >= 4:
        break;
    default:
        return Finish(Usage, "error", null,
            "smo-materials export <romfs> <out dir> <archive>[,<archive>...|@list.txt] [--lighting css|<Stage>[/<area>|/scenario<n>]|preset:<name>] " +
            "[--no-meshes] [--action <name>] [--frame <n>] [--camera <capture-info.json>] [--force] [--json]\n" +
            "smo-materials check-gl [--json]\nsmo-materials version [--json]");
}

string? Option(string name) => Array.IndexOf(args, name) is >= 0 and var at && at + 1 < args.Length ? args[at + 1] : null;
string romfsPath = Path.GetFullPath(positional[1]);
string outDir = Path.GetFullPath(positional[2]);
var archives = (positional[3].StartsWith('@') ? File.ReadAllLines(positional[3][1..]) : positional[3].Split(','))
    .Select(a => a.Trim()).Where(a => a.Length > 0 && !a.StartsWith('#')).Distinct(StringComparer.Ordinal).ToList();
string lighting = Option("--lighting") ?? "css";
bool meshes = !args.Contains("--no-meshes");
string? action = Option("--action");
float frame = Option("--frame") is { } f ? float.Parse(f, CultureInfo.InvariantCulture) : 0;
string? cameraFile = Option("--camera");

// The cache key: everything the package depends on.
var keySource = new JsonObject
{
    ["tool"] = toolVersion, ["format"] = PackageExporter.FormatVersion, ["romfs"] = romfsPath,
    ["archives"] = new JsonArray(archives.Select(a => (JsonNode)a).ToArray()), ["lighting"] = lighting, ["meshes"] = meshes,
    ["action"] = action, ["frame"] = frame, ["camera"] = cameraFile != null ? File.ReadAllText(cameraFile) : null,
};
string cacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keySource.ToJsonString()))).ToLowerInvariant();
string packagePath = Path.Combine(outDir, "package.json");
var details = new JsonObject { ["package"] = packagePath, ["cacheKey"] = cacheKey };
if (!args.Contains("--force") && File.Exists(packagePath))
{
    try
    {
        if (JsonNode.Parse(File.ReadAllText(packagePath))?["cacheKey"]?.GetValue<string>() == cacheKey)
            return Finish(0, "cached", details, $"up to date: {packagePath}");
    }
    catch (JsonException)
    {
        // An unreadable package is rebuilt.
    }
}

var romFs = GameRomFs.TryOpen(romfsPath, out var error);
if (romFs == null)
    return Finish(Failed, "error", details, $"not a romfs dump: {romfsPath} ({error})");
string resources = Path.Combine(AppContext.BaseDirectory, "Resources");
try
{
    PackageExporter.Export(romFs, new PackageOptions
    {
        ActorArchives = archives,
        OutputDirectory = outDir,
        Action = action,
        Frame = frame,
        CssCube = Path.Combine(resources, "CubemapHDR2.dds"),
        CssHalfMap = Path.Combine(resources, "HalfMap.dds"),
        Camera = cameraFile != null ? PackageExporter.CameraFromCaptureInfo(cameraFile) : null,
        Lighting = lighting,
        Meshes = meshes,
        CacheKey = cacheKey,
    }, json ? Console.Error : Console.Out);
}
catch (OpenGLUnavailableException ex)
{
    return Finish(NoOpenGL, "no-opengl", details, ex.Message);
}
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
{
    return Finish(Failed, "error", details, ex.Message);
}
var written = JsonNode.Parse(File.ReadAllText(packagePath))!;
details["materials"] = written["materials"]!.AsObject().Count;
details["skipped"] = written["skipped"]?.DeepClone();
return Finish(0, "ok", details);
