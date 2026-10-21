using System.Diagnostics;
using System.Numerics;
using OdysseyParticleStudio.Rendering;
using OdysseyParticleStudio.Smo;
using OdysseyParticleStudio.Smo.Actors;
using OdysseyParticleStudio.Smo.Graphics;
using OpenTK;
using OpenTK.Graphics;
using OpenTK.Graphics.OpenGL;
using Vector3 = System.Numerics.Vector3;

namespace OdysseyBlenderMaterials.Export;

/// <summary>
/// Stage lighting needs an OpenGL 4.5 context (the bake runs Odyssey Particle Studio's renderer); thrown when there isn't
/// one, with what was found. Cafe Shader Studio lighting ("css") needs no GPU.
/// </summary>
public sealed class OpenGLUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A material category's baked light: composed cube mips (RGBA8, HDR in alpha) and sphere map mips (HDR floats).</summary>
public sealed record CategoryLight(string Category, IReadOnlyList<byte[][]>? CubeMips, int CubeSize, IReadOnlyList<float[]>? SphereMips, int SphereSize);

/// <summary>An area's lighting as the game sets it up from its graphics preset, baked for export.</summary>
public sealed class BakedLighting
{
    public required string Stage { get; init; }
    public required int AreaIndex { get; init; }
    public required GraphicsArea Area { get; init; }
    public required GraphicsPreset Preset { get; init; }

    /// <summary>World-space direction towards the directional light (preset direction rotated by the area's base angle).</summary>
    public required Vector3 LightToward { get; init; }

    /// <summary>The 2×1 directional-light colour map: texel 0 the sky (black in SMO), texel 1 the light colour.</summary>
    public required float[] DirectionalLightColor { get; init; }

    public required IReadOnlyDictionary<string, CategoryLight> Categories { get; init; }
    public string? SkyName { get; init; }

    /// <summary>The stage cube captured from the sky (RGBA8, HDR in alpha), which fog tints its colour with; null without a sky.</summary>
    public IReadOnlyList<byte[][]>? StageCubeMips { get; init; }
    public int StageCubeSize { get; init; }

    /// <summary>The preset's colour correction as alHdrCompose's 8×8×8 RGBA8 LUT (red fastest, then green, then blue); null when it has none.</summary>
    public byte[]? ColorCorrectionLut { get; init; }
    public required IReadOnlyList<string> Notes { get; init; }
}

/// <summary>
/// Bakes a stage area's lighting with Odyssey Particle Studio's renderer, as its actor view sets it up: the area's
/// preset and base angle, the preset's sky captured into the stage cube, and per material category the light cube
/// composed from the preset's light map onto that stage cube, and the sphere map. Runs in a hidden OpenGL 4.5 window.
/// </summary>
public static class LightingBake
{
    /// <summary>
    /// Opens the hidden OpenGL 4.5 window the bake renders in, or throws <see cref="OpenGLUnavailableException"/>
    /// (no context, or an older version than 4.5).
    /// </summary>
    private static GameWindow OpenContext()
    {
        GameWindow window;
        try
        {
            window = new GameWindow(64, 64, new GraphicsMode(new ColorFormat(32), 24, 8, 0), "OdysseyBlenderMaterials bake",
                GameWindowFlags.Default, DisplayDevice.Default, 4, 5, GraphicsContextFlags.Default);
        }
        catch (Exception ex)
        {
            throw new OpenGLUnavailableException(
                "Stage lighting needs OpenGL 4.5, and no OpenGL 4.5 context could be created (" + ex.Message + "). " +
                "Update the graphics driver, or export with Cafe Shader Studio lighting (css), which needs no GPU.", ex);
        }
        window.Visible = false;
        window.MakeCurrent();
        int major = GL.GetInteger(GetPName.MajorVersion), minor = GL.GetInteger(GetPName.MinorVersion);
        if (major < 4 || (major == 4 && minor < 5))
        {
            string version = GL.GetString(StringName.Version);
            window.Dispose();
            throw new OpenGLUnavailableException(
                $"Stage lighting needs OpenGL 4.5; this driver gives {version}. Update the graphics driver, or export with " +
                "Cafe Shader Studio lighting (css), which needs no GPU.");
        }
        return window;
    }

    /// <summary>
    /// The graphics area a scenario uses, chosen as the Odyssey Toolkit chooses it (stage_lighting._select_graphics_area):
    /// among areas whose suffix is "Scenario&lt;n&gt;" or empty, the best by suffix (exact 2, empty 1), then area name
    /// ("DefaultArea" 2, empty 1); the first on a tie. -1 when none fits.
    /// </summary>
    public static int ScenarioAreaIndex(IReadOnlyList<GraphicsArea> areas, int scenario)
    {
        string wanted = $"Scenario{scenario}";
        int best = -1;
        (int, int) bestScore = default;
        for (int i = 0; i < areas.Count; i++)
        {
            var area = areas[i];
            if (area.Suffix != "" && area.Suffix != wanted)
                continue;
            var score = (area.Suffix == wanted ? 2 : 1, area.AreaName == "DefaultArea" ? 2 : area.AreaName == "" ? 1 : 0);
            if (best < 0 || score.CompareTo(bestScore) > 0)
                (best, bestScore) = (i, score);
        }
        return best;
    }

    /// <summary>The area index for a scenario of a stage in the user's romfs (see <see cref="ScenarioAreaIndex"/>).</summary>
    public static int ScenarioAreaIndex(GameRomFs romFs, string stage, int scenario)
    {
        var areas = GraphicsLibrary.Load(romFs).GetStageAreas(stage);
        int index = ScenarioAreaIndex(areas, scenario);
        return index >= 0 ? index : throw new InvalidDataException($"{stage} has no graphics area for scenario {scenario}.");
    }

    /// <summary>Whether stage lighting can be baked here: the OpenGL version and renderer, or the reason it can't.</summary>
    public static bool CheckOpenGL(out string description)
    {
        try
        {
            using var window = OpenContext();
            description = $"OpenGL {GL.GetString(StringName.Version)} on {GL.GetString(StringName.Renderer)} ({GL.GetString(StringName.Vendor)})";
            return true;
        }
        catch (OpenGLUnavailableException ex)
        {
            description = ex.Message;
            return false;
        }
    }

    public static BakedLighting Bake(GameRomFs romFs, string stage, int areaIndex, IReadOnlyCollection<string> categories, TextWriter log)
    {
        var graphics = GraphicsLibrary.Load(romFs);
        var areas = graphics.GetStageAreas(stage);
        if (areas.Count == 0)
            throw new InvalidDataException($"{stage} has no graphics areas.");
        areaIndex = Math.Clamp(areaIndex, 0, areas.Count - 1);
        return Bake(romFs, graphics, stage, areaIndex, areas[areaIndex], categories, log);
    }

    /// <summary>
    /// A graphics preset by name, as the studio's "Area preset" lighting sets it: unturned (base angle zero), with no
    /// stage. The package's lighting names the preset as its stage.
    /// </summary>
    public static BakedLighting BakePreset(GameRomFs romFs, string presetName, IReadOnlyCollection<string> categories, TextWriter log)
    {
        var graphics = GraphicsLibrary.Load(romFs);
        if (graphics.GetPreset(presetName) == null)
            throw new InvalidDataException($"there is no graphics preset {presetName}.");
        return Bake(romFs, graphics, presetName, 0, new GraphicsArea("", presetName, "", null, Vector3.Zero), categories, log);
    }

    private static BakedLighting Bake(GameRomFs romFs, GraphicsLibrary graphics, string stage, int areaIndex, GraphicsArea area,
        IReadOnlyCollection<string> categories, TextWriter log)
    {
        using var window = OpenContext();

        var notes = new List<string>();
        var preset = graphics.GetPreset(area.PresetName) ?? throw new InvalidDataException($"preset {area.PresetName} not found");

        using var agl = new AglShaderLibrary(romFs);
        using var lightMaps = new MaterialLightMaps(agl);
        using var lighting = new GameLighting(graphics, lightMaps);
        lighting.Set(preset, area.BaseAngle);

        using var particles = new ParticleRenderer();
        using var materials = new MaterialRenderer(particles.GameShaders, particles.Environment);
        using var textures = new TextureCache();
        using var skies = new SkyCubeCapture(agl);
        if (preset.SkyName is { } skyName && ActorLoader.FindArchive(romFs, skyName) is { } skyArchiveName)
        {
            var sky = ActorLoader.Load(romFs, EffectDatabase.Empty, skyArchiveName);
            var skyShaders = MaterialShaderArchive.Load(romFs, "alRenderSky");
            // As the app's frame loop: retry the capture while sky programs compile and textures decode.
            var clock = Stopwatch.StartNew();
            int cube;
            while ((cube = skies.Capture(skyName, sky.Body, materials, skyShaders, textures)) == 0 && skies.Error == null
                   && clock.Elapsed < TimeSpan.FromMinutes(2))
            {
                particles.GameShaders.Pump();
                MainThread.RunPending(TimeSpan.FromMilliseconds(50));
                Thread.Sleep(5);
            }
            if (cube == 0)
                notes.Add($"sky {skyName}: not captured ({skies.Error ?? "timed out"}); light cubes composed onto black");
            lighting.StageCube = cube;
            log.WriteLine($"  sky {skyName}: {(cube != 0 ? "captured" : "not captured")} in {clock.Elapsed.TotalSeconds:0.0} s");
        }
        else
        {
            notes.Add("preset has no sky; light cubes composed onto black");
        }

        var baked = new Dictionary<string, CategoryLight>(StringComparer.Ordinal);
        foreach (var category in categories.Distinct())
        {
            int cube = lighting.CubeFor(category);
            int sphere = lighting.SphereFor(category);
            if (lighting.Error is { } error)
                notes.Add($"{category}: {error}");
            baked[category] = new CategoryLight(category,
                cube != 0 ? ReadCube(cube, MaterialLightMaps.Size, MaterialLightMaps.Mips) : null, MaterialLightMaps.Size,
                sphere != 0 ? Read2D(sphere, MaterialLightMaps.Size, MaterialLightMaps.SphereMips) : null, MaterialLightMaps.Size);
            if (cube == 0)
                notes.Add($"{category}: no light cube in the preset (the studio falls back to Cafe Shader Studio's)");
            var cubeMips = baked[category].CubeMips;
            log.WriteLine($"  {category}: light map {Escape(preset.Category(category)?.MapName)}, sphere {Escape(preset.Category(category)?.SphereMapName)}"
                          + (cubeMips != null ? "; decoded mean per face, mip 5: " + FaceMeans(cubeMips[5], Math.Max(1, MaterialLightMaps.Size >> 5)) : ""));
        }

        var colour = new float[2 * 4];
        GL.BindTexture(TextureTarget.Texture2D, lighting.DirectionalLightTexture);
        GL.GetTexImage(TextureTarget.Texture2D, 0, PixelFormat.Rgba, PixelType.Float, colour);
        GL.BindTexture(TextureTarget.Texture2D, 0);

        // The colour correction as the studio's compose bakes it (none when the preset's is disabled or the identity).
        var correction = graphics.GetColorCorrection(preset.FileName);
        byte[]? lut = correction is { IsIdentity: false } ? correction.BakeLut() : null;

        return new BakedLighting
        {
            Stage = stage,
            AreaIndex = areaIndex,
            Area = area,
            Preset = preset,
            LightToward = lighting.LightToward ?? Vector3.UnitY,
            DirectionalLightColor = colour,
            Categories = baked,
            SkyName = preset.SkyName,
            StageCubeMips = lighting.StageCube != 0 ? ReadCube(lighting.StageCube, SkyCubeCapture.Size, SkyCubeCapture.Mips) : null,
            StageCubeSize = SkyCubeCapture.Size,
            ColorCorrectionLut = lut,
            Notes = notes,
        };
    }

    /// <summary>Non-ASCII as \u escapes, so Japanese light-map names survive a console that can't show them.</summary>
    private static string Escape(string? text) =>
        text == null ? "(none)" : string.Concat(text.Select(c => c < 128 ? c.ToString() : $"\\u{(int)c:x4}"));

    /// <summary>Mean HDR colour per face (a⁴·1024 decode), as the studio's OPS_LIGHTMAP_DUMP prints it.</summary>
    private static string FaceMeans(byte[][] faces, int size)
    {
        string[] names = ["+X", "-X", "+Y", "-Y", "+Z", "-Z"];
        var text = new System.Text.StringBuilder();
        for (int face = 0; face < 6; face++)
        {
            Vector3 sum = default;
            var p = faces[face];
            for (int i = 0; i < size * size; i++)
                sum += new Vector3(p[i * 4], p[i * 4 + 1], p[i * 4 + 2]) / 255f * (MathF.Pow(p[i * 4 + 3] / 255f, 4) * 1024);
            sum /= size * size;
            text.Append($" {names[face]}({sum.X:0.00},{sum.Y:0.00},{sum.Z:0.00})");
        }
        return text.ToString();
    }

    /// <summary>A GL cube's faces (+X −X +Y −Y +Z −Z) per mip, RGBA8, rows from t = 0.</summary>
    private static byte[][][] ReadCube(int texture, int size, int mips)
    {
        var result = new byte[mips][][];
        GL.BindTexture(TextureTarget.TextureCubeMap, texture);
        for (int mip = 0; mip < mips; mip++)
        {
            int s = Math.Max(1, size >> mip);
            result[mip] = new byte[6][];
            for (int face = 0; face < 6; face++)
            {
                result[mip][face] = new byte[s * s * 4];
                GL.GetTexImage(TextureTarget.TextureCubeMapPositiveX + face, mip, PixelFormat.Rgba, PixelType.UnsignedByte, result[mip][face]);
            }
        }
        GL.BindTexture(TextureTarget.TextureCubeMap, 0);
        return result;
    }

    /// <summary>A GL 2D texture's mips as RGBA floats, rows from t = 0.</summary>
    private static float[][] Read2D(int texture, int size, int mips)
    {
        var result = new float[mips][];
        GL.BindTexture(TextureTarget.Texture2D, texture);
        for (int mip = 0; mip < mips; mip++)
        {
            int s = Math.Max(1, size >> mip);
            result[mip] = new float[s * s * 4];
            GL.GetTexImage(TextureTarget.Texture2D, mip, PixelFormat.Rgba, PixelType.Float, result[mip]);
        }
        GL.BindTexture(TextureTarget.Texture2D, 0);
        return result;
    }
}
