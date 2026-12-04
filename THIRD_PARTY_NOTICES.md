# Third-party notices

Keep this file with `smo-materials.exe` when you distribute it. The self-contained build from `tools/SmoMaterials` includes the components below. They use the MIT License, with BCnEncoder.Net available under MIT or the Unlicense. The licence text follows the table.

The tool's own code uses the MIT License (see `LICENSE`). The Blender extension at `blender/smo_materials` uses GPL-2.0-or-later and is distributed separately from these components. The exporter builds packages from your own Super Mario Odyssey romfs dump.

| Component | Used for | Licence | Copyright |
|---|---|---|---|
| [BfresLibrary, EffectLibrary](https://github.com/KillzXGaming/EffectLibrary) (with BfresLibrary.dll) | BFRES models, effects | MIT | (c) 2024 KillzXGaming |
| [ShaderLibrary](https://github.com/KillzXGaming/ShaderLibrary) | BFSHA shader archives | MIT | (c) 2024 KillzXGaming |
| [Cafe Shader Studio](https://github.com/KillzXGaming/Cafe-Shader-Studio): OpenTK.dll build, CubemapHDR2.dds, HalfMap.dds | the "css" lighting, OpenGL | MIT | (c) 2021 KillzXGaming |
| [Ryujinx](https://github.com/Ryujinx/Ryujinx): Ryujinx.Common, Ryujinx.Graphics.Shader, Spv.Generator (via ShaderLibrary) | translating the game's shaders | MIT | (c) Ryujinx Team and Contributors |
| [OpenTK](https://github.com/opentk/opentk) 3 (the build Cafe Shader Studio ships) | OpenGL (the lighting bake) | MIT | (c) Stefanos Apostolopoulos for the Open Toolkit library |
| [BCnEncoder.Net](https://github.com/Nominom/BCnEncoder.NET) 2.1.0 | decoding BC textures | MIT or Unlicense | (c) 2020 Nominom |
| [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) | (a dependency of the KillzXGaming libraries) | MIT | (c) 2007 James Newton-King |
| [Syroot.BinaryData](https://gitlab.com/Syroot/BinaryData) 2.0.1, [Syroot.Maths](https://gitlab.com/Syroot/Maths) 1.5.3 (with EffectLibrary) | binary reading | MIT (as each DLL and its NuGet package state) | (c) Syroot |
| Syroot.NintenTools.NSW.Bntx 1.0.0 (in EffectLibrary's `LIb` folder) | BNTX textures | distributed with EffectLibrary under its MIT licence; **the DLL names no author or licence of its own: confirm with EffectLibrary's author** | (unstated) |
| .NET runtime and libraries (self-contained), System.Drawing.Common, Microsoft.Win32.SystemEvents | the runtime | MIT | (c) .NET Foundation and Contributors |
| Odyssey Particle Studio libraries (Formats, Models, Sim, Smo, Vfx, Rendering) | reading the game, the studio's renderer | MIT | (c) 2026 evanmcnicol |
| OdysseyBlenderMaterials (Trace, Export, the tool) | tracing the shaders, the packages | MIT | (c) 2026 evanmcnicol |

## MIT License

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
