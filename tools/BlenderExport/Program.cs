using System.Globalization;
using System.Reflection;
using OdysseyBlenderMaterials.Export;
using OdysseyParticleStudio.Smo;

// BlenderExport <romfs> <ObjectData archive> <out dir> [--lighting css|<Stage>[/<area>]] [--action name] [--frame N]
//               [--camera capture-info.json] [--css <CSS repo>] [--no-meshes]
//   Writes a package for the Blender extension: the actor posed at the frame, its materials as traced node graphs, and
//   the lighting: Cafe Shader Studio's (default), or a stage graphics area's baked with Odyssey Particle Studio's
//   renderer (as its --lighting). --camera takes the studio's --capture-info JSON so both render the same view.
//   --css defaults to OdysseyParticleStudio's Cafe Shader Studio submodule. --no-meshes leaves out the actor's meshes,
//   for applying the materials to meshes another importer made.
if (args.Length < 3)
{
    Console.Error.WriteLine("BlenderExport <romfs> <ObjectData archive> <out dir> [--lighting css|<Stage>[/<area>]] [--action name] [--frame N] [--camera capture-info.json] [--css <CSS repo>] [--no-meshes]");
    return 1;
}
var romFs = GameRomFs.TryOpen(args[0], out var error) ?? throw new InvalidOperationException(error);
string css = Option("--css") ?? Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
    .First(a => a.Key == "CafeShaderStudio").Value!;
PackageExporter.Export(romFs, new PackageOptions
{
    ActorArchives = args[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
    OutputDirectory = Path.GetFullPath(args[2]),
    Action = Option("--action"),
    Frame = Option("--frame") is { } f ? float.Parse(f, CultureInfo.InvariantCulture) : 0,
    CssCube = Path.Combine(css, "CafeShaderStudio", "Resources", "CubemapHDR2.dds"),
    CssHalfMap = Path.Combine(css, "BfresEditor", "Resources", "HalfMap.dds"),
    Camera = Option("--camera") is { } camera ? PackageExporter.CameraFromCaptureInfo(camera) : null,
    Lighting = Option("--lighting") ?? "css",
    Meshes = !args.Contains("--no-meshes"),
}, Console.Out);
return 0;

string? Option(string name)
{
    int at = Array.IndexOf(args, name);
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
}
