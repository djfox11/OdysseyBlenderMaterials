# Odyssey Blender Materials

This is my Blender extension for rebuilding Super Mario Odyssey's materials in EEVEE. It turns the game's `alRenderMaterial` shader programs into Blender nodes and can bring in the lighting from a specific stage area.

It's still a work in progress. In the stages I've tested, the EEVEE renders come within about 1–1.5/255 of Odyssey Particle Studio, including the light maps, sun, fog, tone mapping and colour correction. You'll need your own romfs dump to try it.

The [plan and development notes](PLAN.md) go into how it works.

## Requirements

- The .NET 10 SDK on Windows.
- [OdysseyParticleStudio](https://github.com/djfox11/OdysseyParticleStudio) cloned next to this repo with `git clone --recursive` (override the location
  with `-p:OpsDir=<path>`).
- Blender 4.5 LTS or later (tested on 4.5.5, 5.0, 5.1 and 5.2).

## Exporting an actor and importing it in Blender

```powershell
dotnet run --project tools/BlenderExport -c Release -- <romfs> Kuribo out/packages/Kuribo [--lighting css|<Stage>[/<area>|/scenario<n>]|preset:<name>] [--action <name>] [--frame <n>] [--camera studio.json] [--no-meshes]
```

The exporter writes `package.json`, `mesh.bin`, textures and lighting images. Zip `blender/smo_materials` and install it as a Blender extension, or symlink the folder into Blender's extensions directory. Then use **File > Import > SMO Package** and open `package.json`. Blender rebuilds the materials and uses the camera from the package. Pass `--camera studio.json` to match a specific Studio capture.

By default, `--lighting css` uses Cafe Shader Studio's light cube and shows the raw light buffer. Try `--lighting CapWorldHomeStage/0` to use the first graphics area in Cap Kingdom. The exporter opens a hidden OpenGL window to bake the area's light maps and adds its sun, fog, tone mapping and sky.

Use EEVEE with the **Standard** view transform. The import already applies the game's tone mapping. Set **Preferences > Viewport > Anisotropic Filtering** to **8x** to match the Studio. The sky horizon can look slightly off at Blender's default 2x.

The stage's fog and tone mapping (exposure, tone curve, colour correction) run once per frame in the **compositor**, as
the game applies them to the whole frame: the import adds an *SMO Stage* group between Render Layers and the output
(with the Depth and Position passes and an `smo_fog` AOV it reads) and turns on the viewport compositor, so Rendered
view shows the final look. In camera view the viewport compositor only covers the camera frame. If the scene's
compositor already has your own nodes, the group is added unconnected for you to wire in.

The sky follows the scene's active camera (switching cameras or camera markers moves it) and resizes to half that
camera's far clip, so it always stays behind everything. Free viewport navigation isn't a camera, so there the sky stays
where the active camera is.

Each material compiles its own EEVEE shader, about 1–2 s the first time (the GPU driver caches them for later
imports). For many materials at once, Preferences › System › Shader Compilation › Workers = 8 compiles about 1.4×
faster than the default.

With stage lighting the import adds an **SMO Lighting** empty. Rotate it (Z by default; unlock X and Y to tilt) to turn
the stage lighting and sky around the actor; it can be keyframed. The arrow under it shows where the sun is.

## The shipping tool: smo-materials.exe

For other add-ons to ship and call. One self-contained exe (no .NET install needed), published with:

```powershell
dotnet publish tools/SmoMaterials -c Release -o out/publish -p:DebugType=None
```

```text
smo-materials export <romfs> <out dir> <archive>[,<archive>...|@list.txt] [--lighting css|<Stage>[/<area>|/scenario<n>]|preset:<name>]
              [--no-meshes] [--action <name>] [--frame <n>] [--camera <capture-info.json>] [--force] [--json]
smo-materials check-gl [--json]
smo-materials version [--json]
```

- `export` writes one package for all the archives (a whole stage's models: one lighting bake, programs and
  textures shared). An archive that can't be read is skipped and listed (`skipped`), not fatal.
- An existing package with the same cache key (tool, format, romfs, archives, options) is kept (`cached`, about
  0.1 s) unless `--force`.
- Lighting: `css` (Cafe Shader Studio's neutral cube and light), a stage's graphics area (`<Stage>/<area index>`), the
  area the Odyssey Toolkit picks for a scenario (`<Stage>/scenario<n>`), or a graphics preset by name
  (`preset:<name>`, unturned).
- `--no-meshes` exports every mesh's material, the ones hidden in the default animation too.
- Stage lighting needs OpenGL 4.5; `check-gl` says whether this machine has it, and `css` lighting needs no GPU.
- Exit codes: 0 done, 1 usage, 2 failed, 3 no OpenGL 4.5. With `--json` the last line is
  `{"status": "ok" | "cached" | "error" | "no-opengl", "package": …, "materials": …, "skipped": …}`.
- Packages are format 2; the extension reads formats 1–2 and asks for an update on newer ones.
- Ship `THIRD_PARTY_NOTICES.md` with the exe.

## Materials on another importer's meshes

```powershell
dotnet run --project tools/BlenderExport -c Release -- <romfs> Kuribo out/packages/Kuribo-materials --lighting CapWorldHomeStage/0 --no-meshes
```

writes the actor's materials, textures and lighting (and the sky) without its meshes. In Blender, select meshes made by
another importer and use **Object › Apply SMO Materials** on that `package.json`: material slots named like the
package's materials (`BodyMT`, `BodyMT.001`…) get them, rebuilt to read the meshes' own data, so armature deformation
and edits carry through. An object with an `smo_archive` custom property (e.g. `Kuribo`) only takes that archive's
materials, which matters in a stage package where many models share material names:

- **Game Unit:** Blender units per game unit (the game measures in centimetres; 0.01 for meshes scaled to metres).
- **UV Maps:** the meshes' UV maps for the game's UV sets 0, 1, 2 (default `UVMap`).
- **Colour Attribute:** the vertex colours (empty: the active one).

Normals come from the meshes' (custom split) normals and tangents from Blender's MikkTSpace on the first UV map, which
matches the game's: Kuribo rebuilt this way (Z-up, scaled to 0.01, standard UV maps and colours) is within 1.23/255 of
the studio, against 1.22 with our own import.

The Odyssey Toolkit's tags are read too: `smo_source_material_name` (on a single-material mesh, or on its material)
for the game material and `smo_source_archive` on the mesh for the archive. A mesh without the colour attribute gets
a variant of the material reading white (EEVEE reads a missing attribute as black), when its program reads vertex
colour. The importer's own meshes of the package's sky archive are hidden in favour of the package's sky.

## Sky and sun shadows

- **Sky:** the package's sky hangs from an `SMO Sky` empty that follows the active camera and turns with
  `SMO Lighting`. An importer can pass its other sky objects to `apply()`: camera-following layers (a stage's cloud
  domes and sun) and distant scenery, which stays put. The game draws its sky pass behind everything whatever the
  models' sizes, so each layer is scaled about the camera to sit beyond the scenery, and the dome to enclose them.
- **Sun shadows:** emission materials receive no shadows in EEVEE, so each lit material measures one. A white diffuse
  surface lit only by `SMO Sun Shadow` (a strong sun along the game's, light-linked to the game-shader meshes) goes
  through Shader to RGB and is divided by its unshadowed value. The result feeds the deferred sun's Shadow input.
  The scene property `smo_sun_shadows` (1 or 0, `package.set_sun_shadows`) turns them on and off without
  recompiling shaders. The lamp's Angle sets how soft they are. Shadow texels follow the size of what receives them
  (about 1 mm for a character, 10 cm for a stage).
- **Material animations:** each material's group node is named `SMO Game Shader`, and its inputs are the material's
  `cMat` values as the program reads them (`tex_mtx0[4]`, `const_color0` and, when the alpha is read, `const_color0 W`),
  so an importer can key them without recompiling the shader. Packages carry each material's SRT parameters
  (`parameters`: nn::g3d type id, mode, scale, rotation, translation) for animations to start from; `apply()` stores
  them on the material as `smo_shader_parameters` unless the replaced material already had them.
- **Parity:** the studio draws no sun shadows, so `tools/blender/parity.py` and `standard_parity.py` compare with
  shadows off.

## In the Odyssey Toolkit

The Toolkit vendors the material builder (`odyssey_toolkit/game_shaders`) and ships `smo-materials.exe`. Change the
builder here, then copy it over with:

```powershell
python tools/sync_toolkit.py "D:\Code\Blender\Super Mario Odyssey Kingdom Importer"
```

## Checking against Odyssey Particle Studio

```powershell
OdysseyParticleStudio.exe --romfs <romfs> --select actor:Kuribo --tab Actor --lighting CapWorldHomeStage/0 --no-grid --frame 0 --size 1600x960 --capture studio.png --capture-info studio.json
dotnet run --project tools/BlenderExport -c Release -- <romfs> Kuribo out/packages/Kuribo-Cap --lighting CapWorldHomeStage/0 --camera studio.json
blender -b --factory-startup --python tools/blender/parity.py -- <abs>/package.json <abs>/studio.png <abs>/studio.json <abs out dir>
```

`parity.py` renders the package with EEVEE and writes `parity.json` (per-pixel differences inside the model) and
`comparison.png` (studio | Blender | difference × 8); with a sky, also its comparison over the background
(`sky_comparison.png`, which needs the studio's `--no-grid`). Pass absolute paths: Blender resolves relative ones against its
own directory.

## Tools

```powershell
dotnet run --project tools/MaterialSurvey -c Release -- "D:\Dumps\Super Mario Odyssey\romfs" out/material-survey.md
```

`MaterialSurvey` counts which alRenderMaterial option values and sampler assigns every ObjectData material uses, and checks
that each shape resolves to a program. It also writes `option-pairs.tsv`: programs whose options differ in exactly one
option, for diffing.

```powershell
dotnet run --project tools/ShaderTrace -c Release -- <romfs> Kuribo BodyMT [--vertex]
dotnet run --project tools/ShaderTrace -c Release -- <romfs> --all out/traces
```

`ShaderTrace` prints a material's program as expressions over named inputs: textures with their material sampler and
texture name, `cMat` uniforms with the material's values, and geometry (`Nw` world normal, `Pv` view position, …). It
rewrites the translator's scalar code into vector idioms (`normalize`, `dot`, `mulDir(view, …)`) and checks numerically that
the rewrite computes the same values; `--raw` prints the literal trace instead. `--all` traces every program ObjectData
uses into one file each, plus `index.tsv`.

```powershell
# 6 shards in parallel (PowerShell: start each with Start-Process, or run them one after another)
dotnet run --project tools/ModelSweep -c Release -- <romfs> out/sweep --shard 0/6
python tools/sweep_report.py out/sweep
blender -b --factory-startup --python tools/blender/sweep.py -- <abs>/out/sweep <abs stage package dir> 0/8
python tools/sweep_report.py out/sweep
```

The model sweep runs every ObjectData archive (actors and stage map parts) through the export path without writing
packages: load, default pose, program lookup and trace, every texture decoded. Its Blender half builds each program's
material once, with a stage package's lighting, and times its EEVEE compile. `out/sweep/report.md` lists what failed,
inputs the graphs read without a value, builder warnings, light categories, wrap modes and compile times per world.

```powershell
dotnet test
```
