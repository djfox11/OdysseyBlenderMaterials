using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BfresLibrary;
using OdysseyBlenderMaterials.Trace;
using OdysseyParticleStudio.Rendering;
using OdysseyParticleStudio.Smo;
using OdysseyParticleStudio.Smo.Actors;
using OdysseyParticleStudio.Smo.Graphics;
using OdysseyParticleStudio.Vfx;

namespace OdysseyBlenderMaterials.Export;

/// <summary>The camera a package is set up for (System.Numerics conventions: row vectors, view looks down −Z).</summary>
public sealed record PackageCamera(Matrix4x4 View, Matrix4x4 Projection, float Near, float Far, int Width, int Height);

public sealed class PackageOptions
{
    /// <summary>The ObjectData archives to export: one actor, or every model of a stage sharing one lighting bake.</summary>
    public required IReadOnlyList<string> ActorArchives { get; init; }
    public required string OutputDirectory { get; init; }
    public string? Action { get; init; }
    public float Frame { get; init; }

    /// <summary>Cafe Shader Studio's environment cube (CubemapHDR2.dds) for the "css" lighting.</summary>
    public required string CssCube { get; init; }

    /// <summary>Cafe Shader Studio's directional-light colour map (HalfMap.dds).</summary>
    public required string CssHalfMap { get; init; }

    /// <summary>Camera to set up; null frames the actor as the studio's actor view does.</summary>
    public PackageCamera? Camera { get; init; }

    /// <summary>
    /// "css" (Cafe Shader Studio's cube and view-space light), or a stage graphics area as "&lt;Stage&gt;[/&lt;area index&gt;]"
    /// or "&lt;Stage&gt;/scenario&lt;n&gt;" (the area the Odyssey Toolkit picks), baked as the studio's actor view sets it up.
    /// </summary>
    public string Lighting { get; init; } = "css";

    /// <summary>
    /// False writes the actor's materials, textures and lighting without its meshes, for meshes another importer made
    /// (the extension's Apply SMO Materials); the sky's meshes are still written.
    /// </summary>
    public bool Meshes { get; init; } = true;

    /// <summary>Stored in package.json (cacheKey): a later run with the same key can keep the package as it is.</summary>
    public string? CacheKey { get; init; }
}

/// <summary>
/// Writes a package the Blender extension imports: <c>package.json</c> (meshes, materials as traced node graphs, camera,
/// lighting, engine uniform values), <c>mesh.bin</c> (vertex attributes and indices, little-endian float32/uint32),
/// textures and lighting images. Lighting is Cafe Shader Studio's ("css") or a stage area's, baked with the studio's
/// renderer (<see cref="LightingBake"/>): per material category a composed light cube and sphere map, and the
/// directional light's colour map and direction.
/// </summary>
public static class PackageExporter
{
    /// <summary>The package format: 2 keys programs as strings, has mesh roles, shaderArchive, actors and cacheKey.</summary>
    public const int FormatVersion = 2;

    /// <summary>The <c>--lighting</c> prefix naming a graphics preset rather than a stage: <c>preset:&lt;name&gt;</c>.</summary>
    public const string PresetPrefix = "preset:";

    public static void Export(GameRomFs romFs, PackageOptions options, TextWriter log)
    {
        string root = options.OutputDirectory;
        Directory.CreateDirectory(Path.Combine(root, "textures"));
        Directory.CreateDirectory(Path.Combine(root, "lighting"));

        // Each actor posed at its default (or the given) action; an archive that can't be loaded or posed is skipped
        // and reported, so one odd model doesn't stop a stage.
        var meshes = new List<PosedMesh>();
        var actors = new JsonArray();
        var skipped = new JsonArray();
        string? action = options.Action;
        foreach (string archive in options.ActorArchives)
        {
            try
            {
                var actor = ActorLoader.Load(romFs, EffectDatabase.Empty, archive);
                string? actorAction = options.Action ?? MeshExport.DefaultAction(actor);
                // Without meshes, every mesh's material: the importer brings in the hidden ones too.
                var posed = MeshExport.Pose(actor, actorAction, options.Frame, includeHidden: !options.Meshes);
                meshes.AddRange(posed);
                actors.Add(new JsonObject { ["archive"] = actor.Name, ["action"] = actorAction, ["meshes"] = posed.Count });
                action ??= actorAction;
                log.WriteLine($"{actor.Name}: {posed.Count} {(options.Meshes ? "visible " : "")}meshes, action {actorAction ?? "(none)"} frame {options.Frame}");
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or KeyNotFoundException)
            {
                skipped.Add(new JsonObject { ["archive"] = archive, ["error"] = ex.Message });
                log.WriteLine($"{archive}: skipped ({ex.Message})");
            }
        }

        var camera = options.Camera ?? (meshes.Count > 0 ? DefaultCamera(meshes, 1280, 960)
            : new PackageCamera(Matrix4x4.Identity, Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4, 4 / 3f, 1, 10000), 1, 10000, 1280, 960));
        var categories = meshes.Select(m => m.Owner.MaterialCategory).Distinct().ToList();
        BakedLighting? baked = null;
        if (!options.Lighting.Equals("css", StringComparison.OrdinalIgnoreCase))
        {
            if (options.Lighting.StartsWith(PresetPrefix, StringComparison.Ordinal))
            {
                baked = LightingBake.BakePreset(romFs, options.Lighting[PresetPrefix.Length..], categories, log);
            }
            else
            {
                var spec = options.Lighting.Split('/');
                // <Stage>[/<area index>] or <Stage>/scenario<n> (the area the Odyssey Toolkit picks for that scenario).
                int areaIndex = spec.Length > 1 && spec[1].StartsWith("scenario", StringComparison.OrdinalIgnoreCase)
                                && int.TryParse(spec[1]["scenario".Length..], out int scenario)
                    ? LightingBake.ScenarioAreaIndex(romFs, spec[0], scenario)
                    : spec.Length > 1 && int.TryParse(spec[1], out int a) ? a : 0;
                baked = LightingBake.Bake(romFs, spec[0], areaIndex, categories, log);
            }
            foreach (var note in baked.Notes)
                log.WriteLine($"  lighting: {note}");
        }
        var engine = EngineUniforms(camera, baked?.LightToward);

        var shaders = ShaderArchives(romFs);
        var textures = new JsonObject();
        var exportedTextures = new Dictionary<string, ExportedTexture>(StringComparer.Ordinal);
        string WriteTexture(TextureEntry entry)
        {
            if (!exportedTextures.ContainsKey(entry.Name))
            {
                try
                {
                    var file = exportedTextures[entry.Name] = TextureExport.Write(entry, Path.Combine(root, "textures"), "textures");
                    textures[entry.Name] = new JsonObject { ["file"] = file.File, ["colorSpace"] = file.ColorSpace, ["width"] = file.Width, ["height"] = file.Height };
                }
                catch (NotSupportedException ex)
                {
                    // Left out of the texture table: the material samples white there, as the studio does.
                    exportedTextures[entry.Name] = new ExportedTexture(entry.Name, "", 0, 0, "");
                    log.WriteLine($"  texture {entry.Name}: {ex.Message} (sampled as white)");
                }
            }
            return entry.Name;
        }
        var materials = new JsonObject();
        var programs = new JsonObject();
        var meshList = new JsonArray();
        var failed = new Dictionary<string, string>(StringComparer.Ordinal);

        using var binary = new BinaryWriter(File.Create(Path.Combine(root, "mesh.bin")));
        void ExportMeshes(IEnumerable<PosedMesh> posed, string role)
        {
            foreach (var mesh in posed)
            {
                string key = $"{mesh.Owner.ArchiveName}/{mesh.Material.Name}/{mesh.SkinCount}";
                if (!materials.ContainsKey(key) && !failed.ContainsKey(key))
                {
                    try
                    {
                        materials[key] = ExportMaterial(mesh, shaders, engine, WriteTexture, programs, log);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        failed[key] = ex.Message;
                        log.WriteLine($"  material {key}: skipped ({ex.Message})");
                    }
                }
                if (failed.ContainsKey(key) || (role == "actor" && !options.Meshes))
                    continue;

                var attributes = new JsonObject();
                foreach (var (name, (components, values)) in mesh.Attributes)
                {
                    attributes[name] = new JsonObject { ["offset"] = binary.BaseStream.Position, ["components"] = components };
                    foreach (float v in values)
                        binary.Write(v);
                }
                long indexOffset = binary.BaseStream.Position;
                foreach (uint i in mesh.Indices)
                    binary.Write(i);
                meshList.Add(new JsonObject
                {
                    ["name"] = $"{mesh.Owner.ArchiveName}/{mesh.Name}",
                    ["role"] = role,
                    ["material"] = key,
                    ["vertexCount"] = mesh.VertexCount,
                    ["indexCount"] = mesh.Indices.Length,
                    ["indices"] = indexOffset,
                    ["attributes"] = attributes,
                });
            }
        }
        ExportMeshes(meshes, "actor");

        // The preset's sky, drawn by the studio behind everything with its alRenderSky programs (no deferred light or
        // fog; the compose applies).
        if (baked?.SkyName is { } skyName && ActorLoader.FindArchive(romFs, skyName) is { } skyArchive)
        {
            var sky = ActorLoader.Load(romFs, EffectDatabase.Empty, skyArchive);
            var skyMeshes = MeshExport.Pose(sky, MeshExport.DefaultAction(sky), 0);
            ExportMeshes(skyMeshes, "sky");
            log.WriteLine($"  sky {skyName}: {skyMeshes.Count} meshes");
        }

        var package = new JsonObject
        {
            ["format"] = "smo-blender-package",
            ["version"] = FormatVersion,
            ["exporter"] = typeof(PackageExporter).Assembly.GetName().Version?.ToString(),
            ["cacheKey"] = options.CacheKey,
            ["actor"] = options.ActorArchives.Count == 1 ? options.ActorArchives[0] : $"{options.ActorArchives[0]} and {options.ActorArchives.Count - 1} more",
            ["actors"] = actors,
            ["skipped"] = skipped.Count > 0 || failed.Count > 0
                ? new JsonArray(skipped.Concat(failed.Select(f => (JsonNode)new JsonObject { ["material"] = f.Key, ["error"] = f.Value })).Select(n => n!.DeepClone()).ToArray())
                : null,
            ["action"] = action,
            ["frame"] = options.Frame,
            ["lighting"] = baked != null ? "stage" : "css",
            ["lightingInfo"] = baked != null ? LightingJson(baked) : null,
            ["camera"] = CameraJson(camera),
            ["environment"] = EnvironmentJson(options, baked, root),
            ["uniforms"] = new JsonObject(engine.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)new JsonArray(p.Value.Select(v => (JsonNode)v).ToArray())))),
            ["textures"] = textures,
            ["programs"] = programs,
            ["materials"] = materials,
            ["meshes"] = meshList,
            ["binary"] = "mesh.bin",
        };
        File.WriteAllText(Path.Combine(root, "package.json"), package.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        log.WriteLine($"{materials.Count} materials ({programs.Count} programs), {textures.Count} textures -> {root}");
    }

    /// <summary>
    /// A material: its program (whose graph is written once to <paramref name="programs"/>, shared by every material
    /// using it), its samplers' textures and its cMat values, which the graph reads as named inputs.
    /// </summary>
    /// <param name="texture">Exports a texture the material samples (once per texture) and returns the name the package's
    /// texture table has it under.</param>
    /// <param name="shaders">The shader archive a material names (alRenderMaterial, alRenderSky, …): see <see cref="ShaderArchives"/>.</param>
    public static JsonObject ExportMaterial(PosedMesh mesh, Func<string, MaterialShaderArchive> shaders, Dictionary<string, float[]> engine,
        Func<TextureEntry, string> texture, JsonObject programs, TextWriter log)
    {
        var material = mesh.Material;
        var archive = shaders(material.ShaderAssign?.ShaderArchiveName ?? "alRenderMaterial");
        var program = archive.Find(material, mesh.SkinCount)
                      ?? throw new InvalidDataException($"{material.Name}: no {archive.Name} program");
        var trace = MaterialTrace.Trace(program.Model, program.Index, material);
        var channels = MaterialGraph.Extract(trace);

        // Samplers: material textures (exported once each) or engine-provided ones.
        var samplers = new JsonObject();
        var symbols = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var binding in trace.Textures)
        {
            string described = binding.MaterialSampler == null ? binding.Symbol : $"{binding.Symbol}({binding.MaterialSampler})";
            symbols[described] = binding.Symbol;
            if (binding.Texture != null && IsRuntimePlaceholder(binding.Texture))
            {
                // The game draws its ripple simulation into these; calm water reads 0 (the white dummy tilts every normal).
                samplers[binding.Symbol] = new JsonObject { ["engine"] = "black" };
            }
            else if (binding.MaterialSampler != null && binding.Texture != null && mesh.Owner.Model.FindTexture(binding.Texture) is { } entry)
            {
                string name = texture(entry);
                var sampler = material.Samplers[binding.MaterialSampler].TexSampler;
                samplers[binding.Symbol] = new JsonObject
                {
                    ["texture"] = name,
                    ["wrap"] = new JsonArray(Wrap(sampler.ClampX.ToString()), Wrap(sampler.ClampY.ToString())),
                };
            }
            else
            {
                samplers[binding.Symbol] = new JsonObject { ["engine"] = EngineSampler(binding.Symbol, binding.IsCube) };
            }
        }

        // alRenderMaterial programs by index; other archives' (alRenderSky) prefixed with the archive name.
        string programKey = trace.ProgramIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (archive.Name != "alRenderMaterial")
            programKey = $"{archive.Name}/{programKey}";
        if (!programs.ContainsKey(programKey))
            programs[programKey] = ExportProgram(trace, channels, symbols, engine, material.Name, log);

        var uniforms = new JsonObject();
        foreach (var u in trace.MaterialUniforms)
            uniforms[u.Name] = new JsonArray(u.Values.Select(v => (JsonNode)v).ToArray());

        return new JsonObject
        {
            ["name"] = material.Name,
            ["archive"] = mesh.Owner.ArchiveName,
            ["category"] = mesh.Owner.MaterialCategory,
            ["program"] = programKey,
            ["shaderArchive"] = archive.Name,
            ["options"] = new JsonObject(TraceReport.NonDefaultOptions(program.Model, material).Select(o => KeyValuePair.Create(o.Name, (JsonNode?)o.Value))),
            ["samplers"] = samplers,
            ["uniforms"] = uniforms,
            ["render"] = RenderInfos(material),
            ["parameters"] = SrtParameters(material),
        };
    }

    /// <summary>
    /// The material's SRT parameters as the Odyssey Toolkit records them (nn::g3d type id and values: mode, scale, rotation,
    /// translation). Material animations start from these, as an SRT can't be read back from the matrix the shader gets.
    /// </summary>
    private static JsonObject SrtParameters(Material material)
    {
        var parameters = new JsonObject();
        foreach (string name in material.ShaderParams.Keys)
        {
            var param = material.ShaderParams[name];
            JsonArray? value = param.DataValue switch
            {
                TexSrt srt => [(int)srt.Mode, srt.Scaling.X, srt.Scaling.Y, srt.Rotation, srt.Translation.X, srt.Translation.Y],
                Srt2D srt => [srt.Scaling.X, srt.Scaling.Y, srt.Rotation, srt.Translation.X, srt.Translation.Y],
                _ => null,
            };
            if (value != null)
                parameters[name] = new JsonObject { ["type_id"] = (int)param.Type, ["value"] = value };
        }
        return parameters;
    }

    // Render infos the Blender builder reads: how a translucent material blends (forward_xlu for cRenderType 3,
    // deferred_xlu for the deferred decals of cRenderType 1, or a custom blend) and which faces it draws.
    private static readonly string[] BlendRenderInfos =
    [
        "forward_xlu", "deferred_xlu", "display_face", "enable_color_blend_custom", "color_blend_rgb_op", "color_blend_rgb_src_func",
        "color_blend_rgb_dst_func",
    ];

    private static JsonObject RenderInfos(Material material)
    {
        var infos = new JsonObject();
        foreach (string name in BlendRenderInfos)
        {
            if (material.RenderInfos.TryGetValue(name, out var info) && info.Type == RenderInfoType.String
                && info.GetValueStrings().FirstOrDefault() is { } value)
                infos[name] = value;
        }
        return infos;
    }

    /// <summary>A program's graph: its nodes, the channels and discard conditions among them, and notes.</summary>
    private static JsonObject ExportProgram(MaterialTrace trace, MaterialGraph.Channels channels, Dictionary<string, string> symbols,
        Dictionary<string, float[]> engine, string example, TextWriter log)
    {
        var names = channels.Values.Keys.ToList();
        var roots = names.Select(n => channels.Values[n]).Concat(channels.Discards).ToList();
        var (nodes, ids) = MaterialGraph.Serialise(roots, described => symbols.GetValueOrDefault(described, described));

        var missing = new List<string>();
        foreach (var leaf in roots.SelectMany(ExprWalk.Leaves).Select(l => l.Name).Distinct())
        {
            if (leaf.StartsWith("cMat.", StringComparison.Ordinal) || leaf.StartsWith("sampler:", StringComparison.Ordinal) || IsVertexInput(leaf))
                continue;
            // A matrix (mulDir/mulPoint) has its rows as values: leaf[0], leaf[1], ...
            if (!engine.ContainsKey(leaf) && !engine.ContainsKey(leaf + "[0]"))
                missing.Add(leaf);
        }

        var notes = channels.Notes.Concat(trace.Notes).ToList();
        if (missing.Count > 0)
            notes.Add("inputs without a value (read as 0): " + string.Join(", ", missing));
        foreach (var note in notes)
            log.WriteLine($"  program {trace.ProgramIndex} ({example}): {note}");

        return new JsonObject
        {
            ["nodes"] = nodes,
            ["channels"] = new JsonObject(names.Select((n, i) => KeyValuePair.Create(n, (JsonNode?)ids[i]))),
            ["discard"] = new JsonArray(ids.Skip(names.Count).Select(i => (JsonNode)i).ToArray()),
            ["notes"] = new JsonArray(notes.Select(n => (JsonNode)n).ToArray()),
        };
    }

    /// <summary>Loads shader archives by name on first use (ShaderData/&lt;name&gt;.szs): models' materials mostly name
    /// alRenderMaterial, skies and cloud layers alRenderSky.</summary>
    public static Func<string, MaterialShaderArchive> ShaderArchives(GameRomFs romFs)
    {
        var loaded = new Dictionary<string, MaterialShaderArchive>(StringComparer.Ordinal);
        return name => loaded.TryGetValue(name, out var archive) ? archive : loaded[name] = MaterialShaderArchive.Load(romFs, name);
    }

    // Inputs Blender supplies itself: geometry, and the camera matrices of mulDir/mulPoint.
    private static bool IsVertexInput(string leaf) =>
        leaf is "aTexCoord0" or "aTexCoord1" or "aTexCoord2" or "aColor" or "aPosition" or "aTangent1" or "gl_FrontFacing"
            or "linearDepth" or "Pc" or "view" or "invView" or "projView"
        || (leaf.EndsWith("_n", StringComparison.Ordinal) ? leaf[..^2] : leaf) is "Nw" or "Tw" or "Bw" or "Pw" or "Pv" or "Nv" or "Tv" or "Bv";

    private static string Wrap(string clamp) =>
        clamp.Contains("MirrorOnce", StringComparison.Ordinal) ? "mirrorOnce"
        : clamp.Contains("Mirror", StringComparison.Ordinal) ? "mirror"
        : clamp.Contains("Clamp", StringComparison.Ordinal) ? "clamp"
        : "repeat";

    /// <summary>Textures the game replaces at run time with its ripple simulation (RippleDummy_nrm, RippleDummy_disp).</summary>
    private static bool IsRuntimePlaceholder(string texture) => texture.StartsWith("RippleDummy", StringComparison.Ordinal);

    /// <summary>
    /// What the studio binds for a sampler the material doesn't assign: the light cube for _m0 and any other cube, the
    /// sphere map for _m1 (black without one), the directional light's colour map, and white for everything else.
    /// </summary>
    private static string EngineSampler(string symbol, bool isCube) => symbol switch
    {
        "_m0" => "materialCube",
        "_m1" => "materialSphere",
        "cDirectionalLightColor" => "directionalLightColor",
        // The engine's procedural noise (PerlinFbm and the like): Blender's noise texture stands in.
        "cTextureProcTexture2D" or "cTextureProcTexture3D" => "noise",
        _ when isCube => "materialCube",
        _ => "white",
    };

    /// <summary>
    /// The lighting images: Cafe Shader Studio's cube (also the fallback for categories without a light cube, as in the
    /// studio) and light colour map, or the baked area's per-category cubes and spheres and its light colour map.
    /// </summary>
    private static JsonObject EnvironmentJson(PackageOptions options, BakedLighting? baked, string root)
    {
        string directory = Path.Combine(root, "lighting");
        static JsonArray Files(IEnumerable<string> files) => new(files.Select(f => (JsonNode)f!).ToArray());
        var environment = new JsonObject
        {
            ["materialCube"] = Files(EnvironmentExport.WriteCubeMips(options.CssCube, directory, "lighting", "css_cube")),
        };
        if (baked == null)
        {
            environment["directionalLightColor"] = EnvironmentExport.WriteHalfMap(options.CssHalfMap, directory, "lighting", "css_halfmap");
            return environment;
        }
        environment["directionalLightColor"] = EnvironmentExport.WriteFloatImage(baked.DirectionalLightColor, 2, 1, directory, "lighting", "light_colour");
        var categories = new JsonObject();
        foreach (var (name, light) in baked.Categories)
        {
            string prefix = "category_" + TextureExport.Sanitise(name);
            categories[name] = new JsonObject
            {
                ["materialCube"] = light.CubeMips != null ? Files(EnvironmentExport.WriteCubeMips(light.CubeMips, light.CubeSize, directory, "lighting", prefix + "_cube")) : null,
                ["materialSphere"] = light.SphereMips != null ? Files(EnvironmentExport.WriteFloatMips(light.SphereMips, light.SphereSize, directory, "lighting", prefix + "_sphere")) : null,
            };
        }
        environment["categories"] = categories;
        if (baked.StageCubeMips != null)
            environment["stageCube"] = Files(EnvironmentExport.WriteCubeMips(baked.StageCubeMips, baked.StageCubeSize, directory, "lighting", "stage_cube"));
        if (baked.ColorCorrectionLut is { } lut)
        {
            // The 8×8×8 LUT as a 64×8 strip: slice b at x = 8b, red along x, green along y (rows from g = 0).
            const int n = 8;
            var strip = new byte[n * n * n * 4];
            for (int b = 0; b < n; b++)
            for (int g = 0; g < n; g++)
            for (int r = 0; r < n; r++)
                Array.Copy(lut, ((b * n + g) * n + r) * 4, strip, (g * n * n + b * n + r) * 4, 4);
            ImageFiles.WritePng(Path.Combine(directory, "color_correction.png"), n * n, n, strip);
            environment["colorCorrection"] = "lighting/color_correction.png";
        }
        return environment;
    }

    /// <summary>
    /// alHdrCompose's settings as the studio uses them: exposure, tone map (1 exposure, 6 power, 8 S-curve; anything
    /// else falls back to 8 as SMO only compiles those three), the S-curve's toe and shoulder coefficients, the cartoon
    /// step.
    /// </summary>
    private static JsonObject ToneMapJson(HdrComposeParam hdr)
    {
        static JsonArray Vector4Json(Vector4 v) => new(v.X, v.Y, v.Z, v.W);
        var (toe, shoulder) = hdr.SCurveCoefficients();
        return new JsonObject
        {
            ["exposure"] = MathF.Max(hdr.Exposure, 0.001f),
            ["type"] = hdr.ToneMapType is 1 or 6 or 8 ? hdr.ToneMapType : 8,
            ["powerBase"] = new JsonArray(hdr.ToneMapPowerBase.X, hdr.ToneMapPowerBase.Y, hdr.ToneMapPowerBase.Z),
            ["crossOver"] = hdr.CrossOver,
            ["toe"] = Vector4Json(toe),
            ["shoulder"] = Vector4Json(shoulder),
            ["toonShadeRate"] = hdr.ToonShadeRate,
            ["toonStep"] = new JsonArray(hdr.ToonStep.X, hdr.ToonStep.Y, hdr.ToonStep.Z),
            ["toonWidth"] = new JsonArray(hdr.ToonWidth.X, hdr.ToonWidth.Y, hdr.ToonWidth.Z),
        };
    }

    /// <summary>A preset section (fog, HDR compose) as JSON, vectors as {X, Y, Z(, W)}.</summary>
    private static JsonNode? PresetJson<T>(T section) =>
        JsonSerializer.SerializeToNode(section, new JsonSerializerOptions { IncludeFields = true });

    private static JsonObject LightingJson(BakedLighting baked)
    {
        static JsonArray Vector(Vector3 v) => new(v.X, v.Y, v.Z);
        return new JsonObject
        {
            ["stage"] = baked.Stage,
            ["areaIndex"] = baked.AreaIndex,
            ["area"] = baked.Area.AreaName,
            ["suffix"] = baked.Area.Suffix,
            ["preset"] = baked.Area.PresetName,
            ["baseAngle"] = Vector(baked.Area.BaseAngle),
            ["lightToward"] = Vector(baked.LightToward),
            // Texel 1 of the light colour map: what the deferred pass multiplies the sun's diffuse by.
            ["lightColor"] = new JsonArray(baked.DirectionalLightColor[4], baked.DirectionalLightColor[5], baked.DirectionalLightColor[6]),
            ["fog"] = PresetJson(baked.Preset.Fog),
            ["yFog"] = PresetJson(baked.Preset.YFog),
            ["hdr"] = PresetJson(baked.Preset.Hdr),
            ["toneMap"] = ToneMapJson(baked.Preset.Hdr),
            // The studio's defaults: height fog off (it depends on where the actor stands), the actor at height 0.
            ["heightFog"] = false,
            ["elevation"] = 0,
            ["sky"] = baked.SkyName,
            ["notes"] = new JsonArray(baked.Notes.Select(n => (JsonNode)n).ToArray()),
        };
    }

    /// <summary>
    /// Values of the engine's uniform rows as leaf names (cMdlEnvView, cHdrTranslate, cModelAdditionalInfo), computed as the
    /// studio does for the camera with CSS lighting.
    /// </summary>
    public static Dictionary<string, float[]> EngineUniforms(PackageCamera camera, Vector3? lightToward)
    {
        var values = new Dictionary<string, float[]>(StringComparer.Ordinal);
        var envView = MaterialUniforms.EnvView(camera.View, camera.Projection, lightToward, camera.Near, camera.Far, new Vector2(camera.Width, camera.Height));
        for (int row = 0; row * 16 + 16 <= envView.Length; row++)
            values[MaterialTrace.EnvViewRowName(row)] = Row(envView, row);
        var hdr = MaterialUniforms.HdrTranslate();
        values["hdrTranslate[0]"] = hdr[..4];
        var additional = MaterialUniforms.AdditionalInfo();
        for (int row = 0; row * 4 + 4 <= additional.Length; row++)
            values[$"addInfo[{row}]"] = additional[(row * 4)..(row * 4 + 4)];
        // Per-shape rows (the bone's world matrix, then the skin count) are per mesh; the identity of an unskinned part
        // at the origin stands in. cStaticDepthShadow is zero, as the studio binds it.
        var shape = MaterialUniforms.Shape(Matrix4x4.Identity, 0);
        for (int row = 0; row < 4; row++)
            values[$"shape[{row}]"] = shape[(row * 4)..(row * 4 + 4)];
        for (int row = 0; row < 14; row++)
            values[$"StaticDepthShadow[{row}]"] = [0, 0, 0, 0];
        // LightEnv (SystemData/ProjectGraphicsParam's ProjectParam, as the studio's deferred pass sets it): forward
        // materials (water's GGX specular) read the minimum roughness and the specular scale.
        values["LightEnv[0]"] = [1 / (DeferredShading.LightUnitScale * DeferredShading.LightUnitScale), DeferredShading.LineLightAntiArtifact,
            DeferredShading.MinRoughnessGGX, DeferredShading.SphereLightDiffuseAdd];
        values["LightEnv[1]"] = [DeferredShading.SpecularScale, 0, 0, 0];
        return values;

        static float[] Row(byte[] bytes, int row) => Enumerable.Range(0, 4).Select(i => BitConverter.ToSingle(bytes, row * 16 + i * 4)).ToArray();
    }

    /// <summary>The studio's actor-view framing: orbit yaw 0.6, pitch 0.35, distance 2.6 × radius, 45° vertical field of view.</summary>
    public static PackageCamera DefaultCamera(IReadOnlyList<PosedMesh> meshes, int width, int height)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var mesh in meshes)
        {
            var p = mesh.Attributes["Pw"].Values;
            for (int i = 0; i < p.Length; i += 3)
            {
                var v = new Vector3(p[i], p[i + 1], p[i + 2]);
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }
        }
        var center = (min + max) * 0.5f;
        float radius = MathF.Max(Vector3.Distance(min, max) * 0.5f, 20) * 1.2f;
        float distance = radius * 2.6f, yaw = 0.6f, pitch = 0.35f;
        var eye = center + new Vector3(MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch), MathF.Cos(pitch) * MathF.Cos(yaw)) * distance;
        float near = MathF.Max(distance * 0.01f, 0.1f), far = distance * 20;
        return new PackageCamera(Matrix4x4.CreateLookAt(eye, center, Vector3.UnitY),
            Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4, width / (float)height, near, far), near, far, width, height);
    }

    /// <summary>Reads the camera from the studio's <c>--capture-info</c> JSON.</summary>
    public static PackageCamera CameraFromCaptureInfo(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var camera = document.RootElement.GetProperty("camera");
        var size = document.RootElement.GetProperty("viewport").GetProperty("size");
        static Matrix4x4 Matrix(JsonElement e)
        {
            var f = e.EnumerateArray().Select(x => x.GetSingle()).ToArray();
            return new Matrix4x4(f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7], f[8], f[9], f[10], f[11], f[12], f[13], f[14], f[15]);
        }
        return new PackageCamera(Matrix(camera.GetProperty("view")), Matrix(camera.GetProperty("projection")),
            camera.GetProperty("near").GetSingle(), camera.GetProperty("far").GetSingle(),
            (int)size[0].GetSingle(), (int)size[1].GetSingle());
    }

    private static JsonObject CameraJson(PackageCamera camera)
    {
        static JsonArray Matrix(Matrix4x4 m) => new(new[] { m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44 }
            .Select(v => (JsonNode)v).ToArray());
        return new JsonObject
        {
            ["view"] = Matrix(camera.View),
            ["projection"] = Matrix(camera.Projection),
            ["near"] = camera.Near,
            ["far"] = camera.Far,
            ["width"] = camera.Width,
            ["height"] = camera.Height,
            ["convention"] = "System.Numerics row-major, row vectors (v * M); view space looks down -Z, game world is Y-up",
        };
    }
}
