# Odyssey Blender Materials — Plan

I started this project to see how closely I could get Super Mario Odyssey's materials and lighting to match in Blender. The idea is to rebuild the game's shader maths as editable EEVEE nodes, then compare the renders against Odyssey Particle Studio.

Keep [OdysseyParticleStudio](https://github.com/djfox11/OdysseyParticleStudio) checked out next to this repo. It already reads BFRES, BNTX, BFSHA and the game's lighting data, and can render actors with the translated shaders. I use those renders as the reference throughout these notes.

## 1. Decisions (2026-10-19)

- **Blender 4.5 LTS first** (4.5.5 is the version in use). Keep working on later versions: extension manifest
  (`blender_manifest.toml`), no deprecated API, version checks around anything that changed in 5.x.
- **EEVEE only.** It's closer to SMO's renderer: Shader to RGB, screen-space effects, a raster pipeline. No Cycles mode.
- **Actors only** for now. No stages, no particles.

## 2. How the shader options turn into nodes

`alRenderMaterial` (224 static options, 18,046 programs) is a material graph stored as shader options. Kuribo's `BodyMT`:

```
o_emission=82            emission comes from blend stage 2
blend2: src=51 dst=81    blend2 = combine(uniform texture 1, output of blend1)
blend1: src=80 dst=52    blend1 = combine(output of blend0, uniform texture 2)
blend0: src=10 dst=63    blend0 = combine(base-colour texture, …)
```

Early reading of the codes from six materials (Kuribo, MarioHead). *Inferred*; Phase 0 verifies them:
- `o_<channel>` picks a channel's source:
  - 10 = `_a0` base colour, 20 = `_n0` normal;
  - 50–54 = uniform textures `_u0–_u4` (roughness is 50 where `_u0=_r0`, and 51 where `_u1=_r0`);
  - 80–85 = blend stage outputs;
  - 11x = constants (`o_alpha=116` everywhere).
- `*_component` / `*_ch` choose channels; `*_fuv_selector` / `fuvN_mtx` the UV set or texture matrix.
- `blendN_src/dst/cof/eq` form a 6-stage combiner.
- `enable_*` switches features: SSS, cloth NoV, structural colour, metal flake, refraction, flow and indirect maps,
  displacement…

Each material gets its own node tree with only the branches its options use, as the game compiles a variant. That keeps
EEVEE compile times down.

## 3. Architecture

```
exporter (C#, on OdysseyParticleStudio's libraries)    Blender extension (Python, bpy only)
  ├─ model.gltf  mesh, skin, skeleton, animations ──▶  Blender's glTF importer
  ├─ materials.json  options, cMat params, samplers,   material builder ─▶ per-material node trees
  │     sampler assigns, TexSrt, render info, anims       from a node-group library (SMO.TexSlot,
  ├─ textures/  colour space per BNTX format              SMO.Blend, SMO.GGX_IBL, SMO.SphereLight…)
  └─ lighting/  composed material cubes per category ─▶ scene builder: sun, fog, exposure,
        and mip (equirect EXR), sphere maps,               tone curve, colour-correction LUT
        dir-light colour, preset values
```

- The exporter uses SharpGLTF for the glTF.
- The lighting bake needs OdysseyParticleStudio's GL pipeline (`MaterialLightMaps`, `SkyCubeCapture`), which lives in its app
  project. Decide in Phase 1 whether to move that code into a library there, or export the lighting from the app.
- No game data ships with the extension. Packages are exported from the user's own romfs, and the agl `.sharc` sources are
  reimplemented as node maths, not shipped.

| Path | Contents |
|---|---|
| `src/OdysseyBlenderMaterials.Trace` | GLSL parser, symbolic evaluator, simplifier and printer for translated material programs |
| `tools/MaterialSurvey` | Phase 0 option census and single-option pairs (`-- <romfs> [out.md]`) |
| `tools/ShaderTrace` | Traces one material (`-- <romfs> <archive> <material> [--vertex]`) or every program (`-- <romfs> --all <dir>`) |
| `src/OdysseyBlenderMaterials.Export` | Package export: posed meshes, textures (BCn via BCnEncoder.Net, MIT), CSS lighting, traced material graphs |
| `tools/BlenderExport` | `-- <romfs> <archive> <out dir> [--camera studio.json] [--action] [--frame]` |
| `blender/smo_materials` | The Blender extension (Blender 4.2+; developed on 4.5.5, checked on 5.2) |
| `tools/blender/parity.py` | Headless render + comparison with a studio capture |
| `tests/OdysseyBlenderMaterials.Tests` | Parser, evaluator and simplifier tests (no game data) |
| `out/` | Local reports, the trace corpus and exports (git-ignored: derived from game data) |

## 4. Phases

| # | Phase | Done when |
|---|---|---|
| 0 | **Option decoding:** census of option values over all ObjectData materials (`MaterialSurvey`); a dataflow tracer over translated GLSL that maps each G-buffer output back to samplers and named `cMat` uniforms; single-option program diffs | every option value in use documented, verified or *inferred* |
| 1 | **Exporter:** glTF + `materials.json` + textures. BC5 normals stay two-channel (Z rebuilt in nodes, as the shader does); BFRES tangents travel as a mesh attribute, because Blender recomputes MikkTSpace | Mario and 20 actors import with correct UV sets, skinning and attributes |
| 2 | **Surface graph:** node-group library and builder (texture slots, channels, blend chain, constants, normals); every term also goes to an AOV | AOVs match the studio's G-buffer |
| 3 | **Game lighting:** material IBL (specular at LOD 5·roughness, irradiance at LOD 5, mips as separate images lerped), sphere matcap from the view-space normal, directional light with `cInvExposure` and a Shader to RGB shadow mask, `alDeferredShading` maths, fog, exposure + tone curve in the compositor, colour-correction LUT via a generated OCIO look | renders match the studio for 3 presets |
| 4 | **Uncommon features** by frequency (cloth NoV, SSS, emission scale, alpha test/translucency, flow, indirect, structural colour, metal flake, refraction, displacement); unknown codes get a magenta "unsupported" group and a log line | each feature in use is covered or flagged |
| 5 | **Animation:** skeletal, bone visibility and states, texture pattern, shader-param and TexSrt animations as keyframes on group inputs | Mario's eyes blink in Blender |
| 6 | **Parity harness:** `blender -b --python` renders AOVs and the final frame and diffs them against OdysseyParticleStudio's `--capture` | per-actor parity report |

## 5. Phase 0 findings (2026-10-19)

**Census** (`MaterialSurvey`, report in `out/material-survey.md`):
- 3,637 ObjectData archives, 10,926 alRenderMaterial materials, 2,324 distinct option sets, 2,778 distinct programs.
- 15,615 of 15,615 shapes resolve to a program.
- 202 of the 224 static options vary. Also present: `alRenderSky` (114 materials) and `alRenderCloudLayer` (164); both are out
  of scope for actors.
- Only 186 of the 969 option values in use appear in a single-option program pair (`out/option-pairs.tsv`): the game's
  programs rarely differ in one option alone. Pairs confirm decodings; they can't be the main way to decode.

**Tracer** (`OdysseyBlenderMaterials.Trace`, `ShaderTrace`):
- It parses each translated program, runs `main()` symbolically and prints every fragment output as an expression over named
  inputs: BFSHA sampler symbols with the material's sampler and texture, `cMat` uniforms by name, vertex attributes, and
  `fp_c1` constants as numbers.
- Small varyings (UVs, texture matrices, vertex colour) are inlined from the vertex shader. Large ones (skinned normal,
  tangent, view position) stay leaves.
- **All 2,778 programs trace with no failures, loops or early returns** (`ShaderTrace --all`, corpus in `out/traces/`).
  Every material program is straight-line maths over its inputs.

**Source codes** (`o_*`, `blendN_src/dst/cof`). The table marks how each row is known: *traced* means read from at least
one program; *inferred* means it follows the pattern but hasn't been checked.

| Code | Source | |
|---|---|---|
| 10 | `_a0` base colour × `base_color_mul_color` (when `enable_base_color_mul_color`) | traced |
| 15 | vertex colour `aColor` | traced |
| 20 | `_n0` normal map | traced |
| 50–54 | uniform textures `_u0–_u4` (× `uniformN_mul_color` when enabled) | traced 50, 51, 52 |
| 60–63 | `cMat.const_color0–3` | traced 60, 63 |
| 70–78 | G-buffer reads (`cGBufferBaseColorTex`, `linear_depth`): decals such as `HosuiFootPrint` | traced 71 |
| 80–85 | output of blend stage 0–5 | traced 80, 81 |
| 100, 101 | ? (blend sources only) | |
| 110–113 | `cMat.const_single0–3` | *inferred* |
| 115 / 116 | constant 0 / 1 | traced (115: F0 = 0.04, no metal; 116: alpha 1) |
| 160 | procedural 2D texture `cTextureProcTexture2D` (engine-generated) | traced |
| 170 | procedural 3D texture? (`proc_texture_3d_*` options) | *inferred* |

**Other option families:**
- `*_component`: 30 = `.x`, 40/50 = `.y`/`.z` (*inferred*), 60 = `.w`, 70 = `1 − .x`.
- `*_fuv_selector`: 10 = UV0 through `tex_mtx0` when `fuv0_mtx=1` (Maya-style 2×3: `[0] [2] [4]` / `[1] [3] [5]`),
  11 = UV1.
- `blendN_eq`: 2 = `src × dst` (traced). The others (0–8) each have a traced example in the corpus but aren't written up
  yet. Several base colours mix in view-dependent terms (`(1 − NoV)^p` rims, parallax-shifted UVs), so `blendN_post`
  and the cloth options need idiom recognition to read.
- `emission_scale_type=2`: emission × `max(irradiance · invExposure, 1)`.
- Some programs sample `cTexCubeMapRoughness` (the stage cube) instead of the material cube `_m0`.

**Lighting inside the material shader** (traced, Kuribo `BodyMT` and `EyeLMT`):
- **G-buffer packing:** `oBaseColor.rgb` is base colour; `oBaseColor.w = (trunc(roughness·15) << 4 | trunc(metal·15)) / 255`;
  `oWorldNrm` is an octahedral world normal; `oNormalizedLinearDepth` is linear depth.
- **Surface terms:** roughness = `saturate(src · force_roughness)`; F0 = `mix(0.04, base, metal)`; diffuse = `base · (1 − metal)`.
- **Environment BRDF:** an analytic polynomial fit (constants such as 8.404, −5.069, 1.895, −0.1688), with a
  `saturate(F0.g · 50)` specular-occlusion term.
- **`oLightBuf`** = specular `(0.5 + 0.5·metal) · (cube(R, lod 5r) · hdr · F + sphere(lod √r) · F)`
  + irradiance `(cube(N, lod 5) · hdr + sphere(lod 1)) · invExposure.y · diffuse · (1 − F)` + emission.
  Here `hdr = a^hdrTranslate.x · hdrTranslate.y`, and the sphere is sampled by the view-space reflection.
- **SSS** (`enable_sss`): wrap term `saturate((NL·0.5 + 0.5)² − saturate(NL)) · saturate(wrap_coef)` × light colour ×
  `base² · (1 − F) / π`. Plain Lambert and GGX from the sun come later, in the deferred pass (`alDeferredShading`).

**Idiom pass** (`IdiomRewriter`, `VaryingFingerprint`; on by default, `--raw` turns it off):
- **Varyings by fingerprint.** Each vertex output is evaluated on random inputs (one random rigid transform for every bone,
  random view and projection) and matched against known quantities. Inputs that match become semantic leaves:

  | Leaf | Meaning | Blender |
  |---|---|---|
  | `Nw`, `Tw` | skinned normal and tangent, world space | Geometry › Normal; tangent attribute exported from BFRES |
  | `Bw` | cross(normalize(Nw), normalize(Tw)) · aTangent0.w | cross product × sign |
  | `Pw`, `Pv`, `Pc` | position in world, view and clip space | Geometry › Position; Vector Transform (World → Camera) |
  | `Nv`, `Tv`, `Bv` | view-space directions | Vector Transform |
  | `linearDepth` | (Pc.w − envView[22].x) · envView[22].w | Camera Data › View Z Depth, remapped |
  | `aTexCoord0/1`, `aColor` | UV sets, vertex colour (inlined with their texture matrices) | UV Map, Color Attribute |

  Varyings that aren't one quantity get those leaves substituted and are inlined, with a `per-vertex` note: the
  per-vertex irradiance of `is_apply_irradiance_pixel=0` materials (1,447 programs). The only varyings left opaque are
  displaced positions (`enable_displacement`, 21 programs), which become Blender displacement.
- **Rewrites.**
  - `x · inversesqrt(Σ squares)` (also inside products and on vectors) → `normalize`;
  - three-row matrix sums → `mulDir(M, v)` / `mulPoint(M, v)` (→ Vector Transform);
  - three-product sums → `dot`;
  - a vectorizer folds three per-component scalars back into one vector expression (with sign vectors such as the cube
    lookup's `(1, 1, −1)`), then aliases the scalars to its components;
  - uniform rows are vector leaves (`dirLightViewDir.xyz`, `cMat.const_color0.xyz`);
  - outputs merge into `name.xyz`.
- **Numeric self-check.** Every rewritten output is evaluated against the literal trace on random inputs; textures are
  smooth functions of their coordinates, so coordinate errors show. **All 2,778 programs: 0 mismatches.**
- Kuribo's normal-mapped normal now reads `normalize(√(1 − x² − y²) · normalize(Nw) + x · addInfo[0].y · normalize(Tw) + y · normalize(Bw))`.
  BirdEagle's base colour reads `saturate(const_color0.rgb · saturate((1 − NoV)^sphere_rate_color0) + _a0.rgb)`:
  blend `eq=1` adds, and a `const_color` source carries a rim factor whose power is `sphere_rate_colorN`.

**Implication for Phase 2.** Because every program traces completely, node trees can be **generated from the trace**:
the game's exact maths for every option combination, the blend equations included, without hand-decoding each value.
- Idiom rewriting (normalize, view-space transforms, NoV, environment BRDF, octahedral encoding) maps the trace onto
  Blender inputs: Geometry and Tangent nodes, Vector Transform, Layer Weight.
- It also maps game samplers onto node groups (cube and sphere sampling from exported mips), and groups the tree by
  channel so it stays readable.
- Option decoding is still worth doing for labels and editable parameters, but correctness no longer depends on it.

## 6. Getting Kuribo to render in Blender (2026-10-20)

Export → generated node trees → EEVEE render → per-pixel comparison with the studio, for one actor with Cafe Shader
Studio lighting (`--lighting css`: CSS's cube, black sphere map, no deferred pass, light buffer shown clamped + sRGB).

**Pipeline:**
1. **Reference.** The studio captures with `--capture-info studio.json`, the one addition to OdysseyParticleStudio. It
   writes the viewport rectangle and camera next to the capture.
2. **Export.** `BlenderExport <romfs> Kuribo <dir> --camera studio.json` writes the package:
   - the actor posed as the studio's player poses it (default action, frame 0, default visibility state, parts on their
     joints), skinned on the CPU;
   - per mesh, every attribute the traces read, under the traces' names: `Nw`, `Nw_n`, `Tw`, `Tw_n`, `Bw`, `Bw_n`,
     `aTexCoord0/1`, `aColor` (GL's `(0,0,0,1)` where missing);
   - textures decoded to RGBA: PNG for 8-bit data, EXR for signed, float and BC4/BC5;
   - the CSS cube as equirect PNGs per mip (RGBA8 raw, HDR in alpha), at 2× the cube's angular density;
   - each material's trace as JSON nodes with widths, and its channels;
   - engine uniform values for the camera.
3. **Import.** The extension (`blender/smo_materials`, `File › Import › SMO Package`) builds the meshes (point-domain
   attributes; object space = game world, stood up by a +90° X rotation), the camera, and one material per trace:
   - Math/Vector Math nodes per trace node, constants folded into socket defaults;
   - `mulDir/mulPoint(view|invView)` → Vector Transform Object ↔ Camera;
   - material textures → Image Texture, with `v` flipped at the lookup only;
   - the material cube → `SMO Cube` group;
   - `Emission(lightBuf)` plus AOVs `smo_lightBuf`, `smo_baseColor`, `smo_normal`, `smo_roughness`, `smo_metalness`.
4. **Compare.** `tools/blender/parity.py` renders with EEVEE (1 sample, Standard view, no dither, anisotropy off) and
   compares inside the model's eroded coverage.

**Result (Blender 4.5.5):** mean |Δ| **1.11/255**, median 1, p95 5, p99 12; **85.5 % of pixels within 2/255, 97.6 %
within 8/255**. Blender 5.2 runs the same extension unchanged: mean 1.24, 97.3 % within 8.

**What came up while matching the renders**
- **Per-vertex normalisation is its own input.** A vertex shader that normalises before interpolation differs from
  `normalize()` of the interpolated value. The fingerprinter now names these `Nw_n` etc., and the exporter writes them
  as attributes.
- **Equirect seam.** Automatic mip selection at the `atan2` wrap dropped one row of pixels to the smallest mip (dashed
  lines along body contours). `SMO Cube` filters each mip in nodes from four nearest-texel fetches, so only the
  explicit LOD applies, as `textureLod` does.
- **Equirect density.** Doubling it halved the error on glossy areas (teeth, belly).
- **Anisotropic filtering** (Blender's default 2×) sharpens minified textures (pupil edges). *Corrected 2026-10-20:*
  the studio samples material textures with 8× anisotropy. Turning Blender's off happened to suit the model better;
  the sky needs it (step 5), so parity now uses 8× as the studio does.

**Remaining differences:**
- Pupil edges: Blender regenerates mips from mip 0, the GPU uses the BNTX's own chain.
- Single silhouette pixels.
- Small residuals on the sharpest reflections.

**Not yet:** game lighting (stage presets, deferred directional light, fog, HDR compose), editable parameters (cMat values
are constants), readable layout/grouping of the generated trees, per-axis wrap modes, displacement, translucency (`cRenderType`),
animation.

## 7. Odyssey Toolkit integration and game lighting (planned, 2026-10-20)

End goal: these materials and the studio's lighting inside the user's **Odyssey Toolkit** extension
(github.com/djfox11/Odyssey-Toolkit: pure Python, GPL-2.0-or-later, Blender 4.5, Windows x64). The Toolkit stays the
importer (BFRES/BNTX in Python, rigs, animation, stages); this project supplies the material generator and lighting.

**Decisions:**
- The C# side (Ryujinx translator + tracer + lighting bake) ships as a **bundled self-contained exe**. It builds a
  **local cache** from the user's romfs: one graph per program, `cMat` values as inputs. No precomputed graphs are
  shipped, since they derive from Nintendo's shader binaries.
- **Lighting comes from Odyssey Particle Studio** and replaces the Toolkit's `stage_lighting.py`, which uses a Blender
  sun, a uniform World, and point/spot/area lights scaled by hand-picked factors. The studio's lighting code is now
  the `OdysseyParticleStudio.Rendering` library, so the exe can bake headlessly.
- **The Toolkit is not to be modified yet:** no edits, PRs or adapter code against it until the user says so.

**Work, in order:**
1. ✅ **Program graphs and parameter groups** (2026-10-20):
   - Packages hold each program's graph once (`programs`); materials reference a program and carry their samplers and
     cMat values.
   - Each material is a group `SMO <material>`:
     - its cMat values are group inputs (colour/vector/float, plus a `W` input where the program reads `.w`);
     - its outputs are the channels (Base Color, Normal, Roughness, Metalness, Light Buffer, Light Alpha, Discard).
   - Inside, nodes sit in framed bands per channel, columns by depth, stacked by estimated node height. Textures, geometry
     inputs and transforms are labelled.
   - A per-program group isn't possible in 4.5 (shader groups can't take images), but materials of one program get
     identical structure, and EEVEE caches shaders by code. With 20 copies of a material, varying values cost about one
     compile (0.77 s vs 0.68 s for one), varying structure about two (1.41 s).
   - Kuribo parity unchanged.
2. ✅ **Lighting bake** (2026-10-20): `BlenderExport ... --lighting <Stage>[/<area>]` (same values as the studio's
   `--lighting`).
   - **The bake** (`LightingBake`) runs Odyssey Particle Studio's renderer in a hidden GL 4.5 window. It follows the
     actor view's chain: area → preset and base angle, then the preset's sky captured into the stage cube (pumping shader
     compiles and texture uploads as the app's frame loop does), then per material category the composed light cube
     (6 mips) and sphere map (2 mips), plus the 2×1 light-colour map. About 6 s for Kuribo in Cap Kingdom.
   - **Readback is verified:** per-face means of the `Obj` cube (`帽子の里満月(オブジェ)`) equal the studio's
     `OPS_LIGHTMAP_DUMP` to two decimals.
   - **Packages** carry lighting per category (cubes as equirect PNG mips, spheres as EXR mips), each material's
     category, and the area's world-space light direction. Sampler binding follows the studio: `_m0` and any other cube
     use the category cube (falling back to CSS's), `_m1` the sphere (black without one), anything else white.
   - **Blender:** `SMO Sphere` samples the sphere map with explicit LOD (node-side bilinear, clamped edges), and
     `dirLightViewDir` is computed live from the camera.
   - **Fixed along the way: Blender's Vector Transform "Camera" space looks down +Z** (Cycles' convention, EEVEE too)
     while GL view space looks down −Z. Round trips through view space had hidden it; the sphere map's `(R.z + 1)` didn't.
     The transform helper now negates z in and out.
   - **Reference:** the studio with `OPS_ACTOR_SKIP=deferred,fog,compose` (new debug switch) shows the stage-lit light
     buffer alone. Kuribo, CapWorldHomeStage area 0: mean |Δ| **1.67/255**, median 1, p95 10, **93 % within 8/255**.
     CSS parity unchanged (1.11).
3. ✅ **Deferred sun** (2026-10-20):
   - **Source:** ported from `alDeferredShading` for the variation the studio runs (no GGX specular, no SSAO, fog in
     its own pass; `ShaderTrace --agl` dumps a variation's source to `out/agl`, which stays local).
   - **The maths:** with this variation the pass adds `clamp(lightColour × albedo × saturate(N·L)/π × shadow, 0, 2048)`
     to the light buffer, alpha 1:
     - albedo = `base × (1 − metal) × (1 − F0)`, F0 = `mix(0.04, base, metal)`;
     - base is rounded to 8 bits (the G-buffer is RGBA8); roughness and metalness are the 4-bit channels;
     - the normal is the pre-encoding world normal (the G-buffer's RGBA16F loses nothing that matters);
     - N·L is taken in world space.
   - **In Blender:** `SMO Deferred Sun` group, applied to opaque materials (`cRenderType` 0) under stage lighting. A
     program without a metalness channel packs 0 (the compiler folds a constant-0 source out of the packing).
   - **Packages** now carry the preset's light colour, fog, height fog and HDR compose parameters.
   - **Shadow input defaults to 1 (lit):** the studio binds white, since it doesn't render the game's depth shadows
     yet. An EEVEE sun-shadow mask (Shader to RGB) would depart from parity and picks up any other lights and world
     lighting in the scene, so it waits for the game's shadow parameters (`DepthShadow`).
   - **Reference:** studio with `OPS_ACTOR_SKIP=fog,compose`. Kuribo, CapWorldHomeStage area 0: mean |Δ| **1.65/255**,
     median 2, p95 10, **93.2 % within 8/255**, the same level as the light buffer alone.
4. ✅ **Fog and display** (2026-10-20):
   - **`SMO Fog`** ports `alRenderFog` as the studio runs it (its own pass, `OUTPUT_BLEND_TYPE` 0):
     - distance fog `I = sat(sat(1 − 2^(−slope·0.001·(depth − start))) · max)`, mixed over the light buffer;
     - height fog from `start − elevation − 1 − Pw.y`, only when the studio's height-fog switch is on (off by default);
     - with `ApplySky`, the fog colour is tinted by the stage cube at `SkyMip` (direction `(x, y, −z)`, a⁴·1024 decode).
       Packages carry the stage cube for this (9 mips).
   - **`SMO Display`** ports `alHdrCompose`: light buffer × exposure, then the preset's tone curve (type 1 `1 − e^−x`,
     6 `1 − base^−x` per channel, 8 the toe/shoulder S-curve), the 8×8×8 colour-correction LUT (8 nearest fetches,
     trilinear in nodes, sampled at `x·7/8 + 1/16`), and the cartoon step. With the **Standard** view transform,
     Blender's clamp + sRGB matches the studio's.
   - Both are applied to opaque materials under stage lighting, after the deferred sun.
   - **Fixed along the way: the subsurface (wrap) light was missing.** Programs with `enable_sss` read the light colour
     from the 2×1 map at a fixed texel `(1, 0.5)`. A constant fed to an Image Texture's Vector socket is ignored (the
     socket falls back to the UV map), so it read the black sky texel. `feed` now routes constants into such sockets
     through Combine XYZ. The light colour itself is now evaluated in Python when its coordinates are constant: Blender
     5.2.0 (alpha) samples constant coordinates wrongly even through a node.
   - **Reference:** the full studio image (lighting, sun, fog, compose). Kuribo:

     | Lighting | mean \|Δ\| | p95 | p99 | within 8/255 |
     |---|---|---|---|---|
     | CSS | 0.95 | 3 | 8 | 99.1 % |
     | CapWorldHomeStage 0 (no fog, S-curve, LUT) | 1.43 | 8 | 12 | 95.9 % |
     | CityWorldMainTowerStage 2 (fog, tone map 6) | 1.06 | 4 | 8 | 99.0 % |

     Blender 5.2: 1.08 / 1.54 / 1.19.
5. ✅ **Sky, lighting rotation, and fixes** (2026-10-20):
   - **Sky.** Packages for stage lighting include the preset's sky model (meshes with `"role": "sky"`), traced from
     `alRenderSky` like actor materials. Programs other than alRenderMaterial's are keyed `<archive>/<index>`. The
     tracer reads the sky's lower-case `mat` block as `cMat`. All 57 skies the presets name trace, 110 meshes, all
     program 5 (texture × `uSkyScale` × `uAlphaColor`, HDR in alpha).
     - In Blender the sky gets only the display pass, as the studio draws it outside the G-buffer: no sun, no fog.
     - It follows the camera (Copy Location; it stands for infinitely far away), is scaled to half the far clip, and
       casts no shadows.
     - The add-on's depsgraph and frame-change handlers keep it on the scene's active camera and resize it to that
       camera's far clip. Checked by switching cameras, changing the far clip, and camera markers, on 4.5.5 and 5.2.
   - **Lighting rotation.** Importing with stage lighting adds an `SMO Lighting` empty, with Z rotation only by
     default, and a non-selectable arrow showing the sun.
     - Drivers (no Python expressions) feed its world rotation to two shared groups, `SMO To Lighting` and
       `SMO From Lighting`, which convert directions between object space and the turned lighting frame.
     - What turns with it: light-cube lookups (world direction with z negated, SMO's cube convention), the sun
       (subsurface term and deferred sun), the fog's sky tint, and the sky, which is parented to the empty.
     - Sphere maps are view-space, so they're unaffected, as in the game.
     - A rotated actor now keeps the scene's lighting instead of carrying it along.
     - **Checked:** rotating everything rigidly (actor, camera, empty; 90° yaw, and 20°/35°/90°) renders identically
       (max 1/255). Keyframed rotation updates per frame.
   - **Capturable actors' default look** (an OPS fix): on capture targets (`InitHackCap.byml`), "Cap" states put Mario's
     cap, mustache or capture eyebrows on the enemy. The default is now the uncaptured, capless state, so Goombas show
     their own eyebrows. Bowser keeps his hat.
   - **Per-axis wrap.** The Image Texture takes the first axis that doesn't clamp. The other axis is wrapped in the
     coordinates: clamped half a texel inside (exact), or fract / ping-pong for repeat / mirror.
   - **Anisotropy.** The studio samples with 8× anisotropy, and the City sky's horizon band (faces whose U changes
     fast) depends on it: sky mean |Δ| 3.5 → 0.34 with 8×. Blender's default 2× gives 1.87.
   - **Reference:** new studio captures (`--no-grid`, a new studio option; correct eyebrows), 8× anisotropy:

     | Lighting | model mean \|Δ\| | model within 8/255 | sky mean \|Δ\| | sky within 8/255 |
     |---|---|---|---|---|
     | CSS | 1.10 | 98.8 % | – | – |
     | CapWorldHomeStage 0 | 1.56 | 95.4 % | 1.04 | 99.7 % |
     | CityWorldMainTowerStage 2 | 1.22 | 98.7 % | 0.34 | 99.3 % |

     On Blender 5.2 the model numbers are about the same (1.07 / 1.51 / 1.19). The City sky stays at 1.89: 5.2 seems
     to ignore the anisotropy preference.
6. Local PrePass lights (the studio doesn't do them yet): an `alPrepassLight` port or a Shader to RGB hybrid.
7. When the user allows it: the Toolkit adapter group (deformed geometry → trace inputs, game ↔ Blender axes,
   `GAME_UNIT_SCALE`), the cache-builder button, and replacing `stage_lighting.py`.

Still open:
- ~~Translucent materials under stage lighting~~: fog and compose now run in the compositor (below).
- Shadows (`DepthShadow`).
- ~~Height fog uses object-space height~~: the compositor's height fog uses world height.
- Displacement and animation.

### Before the Toolkit (decided 2026-10-20, stage map models in scope)

1. ✅ **Model sweep** (below).
2. ✅ **Stage-scale performance, first pass** (2026-10-20):
   - **Mip atlases:** each light cube, sphere map and sky cube is now one image, built at import from the package's
     mips and saved next to them as `<name>_atlas.png/.exr`. Only the two mips the LOD falls between are fetched.
     - Mip m is (W, H)·2^−m texels starting H·(2 − 2^(1−m)) rows up, wrapped or clamped in texel space.
     - Sizes are rounded to whole texels: the GPU's `pow` is approximate, and 256.00002 left the seam column
       unwrapped, which showed as dark lines along the model's contours.
     - **Result:** identical to the per-mip chain (0 difference with LOD varying per pixel and across the seam, on
       4.5.5 and 5.2); parity unchanged.
     - The lighting chain's texture bindings drop from 18 to 4 under Cap Kingdom's lighting (EEVEE's limit is about
       29 per material).
   - **Where compile time goes**, measured with every shader forced to compile fresh (the NVIDIA disk cache ignores
     `__GL_SHADER_DISK_CACHE` on Windows, so each material got a unique dummy node chain):
     - an empty emission material: 0.22 s;
     - the material group alone: 0.92 s;
     - plus the stage chain (sun, fog, display, lighting frame): 1.92 s;
     - shadow casting makes no difference.

     The atlas didn't change compile time (40 programs: 2.40 s vs 2.43 s). **The stage chain is half of every
     material's compile**, the same in all of them: moving it to the compositor, once per frame, is the structural
     fix, and it is also the translucency fix (step 4).
   - **Parallel compilation:** Preferences › System › Shader Compilation. One render of 24 fresh materials:
     - 1 worker: 59 s;
     - default (0 = automatic): 26.7 s;
     - 8 threads: 18.8 s;
     - 16 threads, or subprocesses: 20–23 s (no better).

     Repeat imports reuse the driver's shader cache: about 0.15 s per material.
   - ✅ **Fog and display in the compositor** (2026-10-20). This is also step 4's translucency fix.
     - **Materials** output the raw light buffer, adding the deferred sun for opaque actor materials, and mark fog
       with a white `smo_fog` colour AOV.
     - **One compositor group, `SMO Stage (<stage> <area>)`**, between Render Layers and the output:
       - distance fog by the Depth pass and height fog by the Position pass's Z (so height fog now follows world
         height);
       - the sky tint, in the view direction (Position − camera, camera driven and retargeted to the active
         camera), turned into the lighting frame by nine driven rotation values (simple expressions, no auto-run);
       - then exposure, the tone curve, the colour-correction LUT and the cartoon step, over the whole frame after
         translucent surfaces blend in, as the game composes;
       - alpha kept.
     - **Version differences:** built from 4.5's compositor nodes or 5.x's shared Math/XYZ nodes; textures read with
       Map UV at texel centres (exact nearest texels on both, checked), bilinear in nodes. The import turns on the
       viewport compositor.
     - **Checked:** the user confirmed that the viewport compositor sees AOVs, Depth and Normal in 4.5.5. Parity is
       unchanged:
       - 4.5.5: CSS 1.10, Cap 1.56 (sky 1.04, with the sky-tinted fog), City 1.22 (sky 0.33);
       - 5.2: 1.07 / 1.51 / 1.19.
     - **Blender 5 quirks found:**
       - an AOV fed by an unlinked default isn't written;
       - a value AOV stops being written once a colour AOV is added after the materials exist (5.1 and 5.2; colour
         AOVs are unaffected, hence the colour mask).
     - **Compile time:** one render of 40 fresh materials took 104.0 s and 105.6 s before (fog and display in every
       material) and 55.6 s after: about 1.9× faster. That's one run of the new code; the second was stopped when
       the system ran low on memory.
     - Translucent pixels over fogged opaque ones get the fog's tint on the translucent layer too (the game fogs
       before blending them); a small approximation.
3. ✅ **Materials separate from our meshes** (2026-10-20):
   - **World-based graphs.** Every generated graph now works in game world space derived from Blender world space,
     through shared groups (`SMO World → Game`, `SMO Game → World`, with "(point)" variants):
     - the axis swap, and for points the game unit (the scene's `smo_game_unit`: Blender units per game unit, which
       drives the materials and the compositor stage);
     - view transforms go world ↔ camera; positions come from Geometry › Position;
     - our exported attributes go object → world → game, so moving or rotating any object shades correctly.

     Our imports: parity unchanged (1.10 / 1.22 / 1.56). The rigid-rotation test still renders identically (max
     1/255), compositor included.
   - **Standard inputs** (`graph.MeshInputs(standard=True)`):

     | Input | Read from |
     |---|---|
     | Normals | Geometry › Normal (custom split normals) |
     | Tangent and bitangent | Two Normal Map nodes fed pure tangent-space X / Y, which return Blender's MikkTSpace tangent and signed bitangent for the first UV map |
     | Game tangents, if the importer kept them | Optional `tangent` attribute (xyz in object space, w the sign) |
     | UV sets | Named UV maps, v flipped back |
     | Vertex colour | The colour attribute |
     | `aPosition` | The object-space offset |

   - **Material-only export:** `BlenderExport --no-meshes` writes the actor's materials, textures, lighting and sky,
     without its meshes. **Object › Apply SMO Materials**:
     - gives material slots named like the package's materials (Blender's `.001` suffixes ignored) the rebuilt
       materials;
     - takes the game unit, the UV map names and the colour attribute;
     - brings the lighting empty, the sky and the compositor stage, as an import does.
   - **Fidelity test** (`tools/blender/standard_parity.py`): Kuribo rebuilt as a generic importer would (Z-up vertex
     data scaled by 0.01, custom split normals, `UVMap` / `UVMap.001`, a `Col` attribute, BFRES-named slots, no SMO
     attributes), materials applied from a `--no-meshes` package:

     | Tangents | mean \|Δ\| | within 8/255 |
     |---|---|---|
     | MikkTSpace | 1.234 (5.2: 1.200) | 98.68 % |
     | the game's | 1.232 | 98.69 % |
     | our attributes (for comparison) | 1.221 | 98.69 % |

     - MikkTSpace on Blender's v-flipped UVs matches the game's tangent frame as is. Negating its bitangent, which
       I'd assumed was needed, gave 4.6.
   - **Not yet tested against a rig:** the standard inputs read evaluated geometry, so they follow armature
     deformation, but no posed-rig comparison exists yet.
   - **Name matching takes the first variant:** a material name with several variants in the package (skin counts,
     several archives) takes the first, and the apply reports it.
4. ✅ **Translucency:** fog and compose for the whole frame: done with the compositor stage (step 2).
5. ✅ **Packaging** (2026-10-20):
   - **`smo-materials.exe`** (tools/SmoMaterials): self-contained, single-file, compressed, 41 MB, the Cafe Shader
     Studio cube resources inside. Commands `export`, `check-gl` and `version`; `--json` gives a status line; exit
     codes 0 / 1 / 2 / 3 (no OpenGL 4.5).
   - **Multi-archive export:** several archives into one package, sharing one lighting bake and de-duplicating
     programs and textures. Archives or materials that fail are skipped and listed (`skipped`).
   - **Cache:** a key over tool, format, romfs, archives and options is stored in package.json; a match is kept
     unless `--force`.
   - **Checked** from a folder holding only the exe: Cap Kingdom ground + Kuribo + a missing archive with stage
     lighting and `--no-meshes` took 13 s (20 materials, the missing one listed); the same call again was cached in
     0.1 s; a `css` export worked; `check-gl` reported OpenGL 4.5 on the RTX 5070.
   - **OpenGL:** `LightingBake` raises `OpenGLUnavailableException` (no 4.5 context, or an older version) with
     what was found and the `css` alternative, instead of a crash.
   - **Format 2:** programs keyed as strings; mesh roles, `shaderArchive`, `actors`, `skipped`, `cacheKey` and
     `exporter`. The extension reads formats 1–2 and asks for an update on newer ones.
     - **Archive-aware apply:** an object's `smo_archive` property limits matching to that archive's materials.
   - **Licences:** everything third-party in the exe is MIT (BCnEncoder.Net: MIT or Unlicense), listed with
     copyrights in THIRD_PARTY_NOTICES.md, which ships with the exe.
     - The Syroot DLLs ship without a licence text: their upstream projects are MIT, to confirm.
     - **Chosen by the user (2026-10-20):** the extension is GPL-2.0-or-later, matching the Toolkit it goes into;
       the exe's own code (this repo's C#, the studio's libraries) is MIT.
6. The Toolkit adapter, when the user says go.

### Model sweep (2026-10-20)

`tools/ModelSweep` (shards; `tools/sweep_report.py` merges them into `out/sweep/report.md`) runs every ObjectData archive
through the export path without writing packages: load, default pose, program lookup and trace, every texture decoded.
`tools/blender/sweep.py` builds each unique program's material once, with a stage package's lighting, renders it
(timing the EEVEE compile), and flags shaders that failed to compile (EEVEE renders them magenta).

**Coverage:** 3,637 archives (2,934 with models, actors and stage map parts alike), 16,265 meshes, 12,135 materials,
2,720 programs (alRenderMaterial and alRenderSky). After the fixes:
- No archive or material fails to export.
- One texture can't be decoded: `HintPhoto_alb.0`, ASTC, sampled as white.
- Every program builds in Blender and compiles, including under Cap Kingdom's lighting, the heaviest (fog tinted by
  the 9-mip sky cube).

**Found and fixed:**
- **NaN constants:** the trace folded `0 × inversesqrt(0)` (a zero varying normalised, program 14660) to NaN, which
  JSON can't hold, so the package write failed. Constants are no longer folded into non-finite values; Blender's
  safe math gives 0 there.
- **Sky shaders in ObjectData** (278 materials: cloud layers and sky models): materials now use the shader archive
  they name. In Blender, sky shaders skip the sun and fog.
- **`gl_FrontFacing`** (136 programs, double-sided materials): it was read as 0, i.e. every face back-facing. It now
  comes from Geometry › Backfacing. Their `floatBitsToInt(x) <= 0` sign test is rewritten as `x <= 0`.
- **Raw vertex inputs** (`aPosition`, `aTexCoord2`, `aTangent1`) are exported as attributes. The clip-space position
  `Pc` and `mulDir`/`mulPoint` with `projView` use the package camera's projection. `mulDir` with engine matrices of
  known values (`addInfo`, `shape`) is evaluated numerically.
- **Engine rows:** `shape` (identity, as for unskinned parts at the origin) and `StaticDepthShadow` (zero, as the
  studio binds it).
- **Missing vertex colour** is white, as the studio binds it (it was black).
- **A texture the exporter can't decode** is left out and sampled as white.

**Still read as 0:**
- `LightEnv` (59 programs): the studio doesn't bind it for materials either. The game's values are known
  (`DeferredShading.LightEnv`).
- About 10 programs with varyings that aren't traced (displacement and similar).
- 2 programs with integer bit tricks (`~`, `&`, `intBitsToFloat`).

**Light categories used:** Default 7,068 materials; Obj 1,747; Player 1,304; Special_1–5 1,539; Cloud 152;
HighlightObj 107; MiddleView 100; Water 62; MarioMetal 43; MoonStone 13. The bake covers whichever categories a
package's meshes use. Translucent materials: 1,307.

**Stage scale (input to step 2):**
- **Material group size:** median 173 nodes, p95 272.
- **First compile per program:** median about 3.5 s with City lighting, 5.4 s with Cap Kingdom's (8 Blender processes
  compiling at once). Repeat runs are much faster, because the NVIDIA driver caches compiled shaders on disk.
- **Unique programs per world** (archives named `<World>WorldHome…`): City 235, Sea 127, Peach 98, Sky 90, Sand 82,
  Forest 78, Cap 69. A first-time import of a whole stage is minutes of compiling.
- **What dominates:** the light-cube sampler (6 mip images, 24 fetches for node-side bilinear). For one common
  program: 1.19 s with it vs 0.43 s with the rest of the stage chain and no cube.
- **Texture budget:** EEVEE fails a material at about 29 distinct images (32 GPU samplers, some reserved). The stage
  chain takes 18 under Cap Kingdom's lighting (light cube 6, sphere 2, LUT 1, sky cube 9). No program exceeded it,
  but the margin is small.
- The mip atlas followed (step 2 above). It fixed the texture budget but not compile time: that measurement wasn't
  controlled for the driver's shader cache. The stage chain is the larger cost.

Map parts can't be compared with the studio (its actor view only lists actors with effect tables), so they're checked
by import and render (CapWorldHomeGround000, CityWorldHomeFence001, SeaWorldHomeSeaLine001, WorldWarpHole,
CloudStormB). The three Kuribo references are unchanged by the fixes.

## 8. Blender limitations

- No explicit-LOD sampling, so roughness mips are separate images.
- No cubemap images, so environments become equirect.
- No scene depth or framebuffer in material nodes, so `linear_depth` and refraction inputs are approximate.
  EEVEE's screen-traced refraction missed about 55% of the time at grazing water angles, so ripple refraction was
  dropped (2026-10-25).
- Blender 4.5 on the Vulkan backend silently draws nothing for some large Blended materials (game-shader water).
  OpenGL, and 5.0–5.2 on Vulkan, are fine. Materials with transmission are dithered on 4.x with Vulkan.
- No 3D LUT node; the 8×8×8 colour correction is 8 nearest fetches blended in nodes.
- Constants into an Image Texture's Vector socket are ignored (it falls back to the UV map), and Blender 5.2.0 (alpha)
  samples constant coordinates wrongly even through a node; fixed-texel lookups are evaluated in Python where possible.
- One wrap mode per Image Texture; a second axis's mode is emulated in the coordinates.
- Anisotropic filtering is a user preference, not a material setting, so how sharp stretched sky and texture areas
  look depends on the user's Preferences (8× matches the studio).
- No derivatives or real branches in nodes; trees are pruned at build time instead.
- EEVEE Next has only Blended/Dithered transparency, so additive is Transparent + Emission.
- SSAO, bloom and god rays are compositor approximations.
- Bit-exact output is not a goal; the parity harness measures how close it gets.

## 9. What's left for Odyssey Toolkit 1.0 (2026-10-27)

The Toolkit roadmap (0.43.0 Game Shaders beta, 0.4x hardening, 1.0 criteria) is kept as a shared doc. This section is
the shader tool's side of it.

**Release blockers (0.43.0):**
- The Toolkit's tagged release workflow doesn't bundle `smo-materials.exe`, and CI can't build it. Suggested route: a
  pinned exe and notices uploaded as a release asset, downloaded by the workflow and checked by SHA-256.
- `THIRD_PARTY_NOTICES.md` still marks the Syroot licences as unconfirmed, and that file ships in the ZIP.

**Phase 5 (animation) status:**

| Piece | Status |
| --- | --- |
| Skeletal, bone visibility and states | the Toolkit's own importer |
| TexSrt / Srt2D (`_fts`) on game shaders | done: keyed on `tex_mtx*[0..5]` inputs; the package's `parameters` carry each material's base SRT |
| Shader-param colour (`_fcl`) | done: keyed on `const_color*` and their `W` |
| Stage playback of default material animations | done (532 archives have one); not yet run through a real import from the panel |
| Model animation after applying game shaders | done: the active clip is rebound to the game-shader materials |
| Texture pattern (`_ftp`, 590 animations) | to do |
| Integer shader parameters | skipped; check which materials use them |
| Water flow phase (`flow0_param`) | needs research: engine-driven, stored as (1, 1, 1, 1); speed needs the executable's writer |

**Shader additions before 1.0:** a game water material for Lake's and Seaside's open-sea stand-in plane, and English
section labels for the 316 graphics presets (66 unused, debug or special).

**After 1.0:** the game's ocean shader, refraction and shoreline foam if EEVEE improves, effects import.
