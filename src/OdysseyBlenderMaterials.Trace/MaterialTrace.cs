using System.Text.RegularExpressions;
using BfresLibrary;
using OdysseyParticleStudio.Smo.Actors;
using OdysseyParticleStudio.Vfx.Shaders;
using ShaderLibrary;

namespace OdysseyBlenderMaterials.Trace;

/// <summary>A sampler the program reads: GLSL name, BFSHA symbol, and the material's sampler and texture behind it.</summary>
/// <param name="IsCube">Declared samplerCube (engine cube textures such as the material light cube).</param>
public sealed record TextureBinding(string GlslName, string Symbol, string? MaterialSampler, string? Texture, bool IsCube);

/// <summary>A material uniform the trace reads, with the material's value (one float per component).</summary>
public sealed record UniformValue(string Name, IReadOnlyList<float> Values);

/// <summary>
/// An alRenderMaterial program traced to expressions: each fragment output (oBaseColor, oWorldNrm, oLightBuf, …) over named
/// inputs. Varyings are replaced by the vertex expressions that write them when those are small (UVs, texture matrices,
/// vertex colour); larger ones (normals, tangents, positions) stay as leaves with a description.
/// </summary>
public sealed partial class MaterialTrace
{
    public required int ProgramIndex { get; init; }
    public required IReadOnlyList<(string Name, Expr Value)> Outputs { get; init; }
    public required IReadOnlyList<(string Name, Expr Value)> VertexOutputs { get; init; }
    public required IReadOnlyList<Expr> Discards { get; init; }
    public required IReadOnlyList<string> Notes { get; init; }
    public required IReadOnlyList<TextureBinding> Textures { get; init; }
    public required IReadOnlyDictionary<string, string> OpaqueVaryings { get; init; }

    /// <summary>The <c>cMat</c> uniforms the fragment outputs read, with the material's values.</summary>
    public required IReadOnlyList<UniformValue> MaterialUniforms { get; init; }

    /// <param name="idioms">
    /// Recognise varyings (world normal, view position, …) and rewrite vector idioms (<see cref="IdiomRewriter"/>);
    /// false gives the literal scalar trace.
    /// </param>
    public static MaterialTrace Trace(ShaderModel model, int programIndex, Material? material, int inlineLimit = 40, bool idioms = true)
    {
        var translated = ShaderTranslator.Translate(model.GetVariation(programIndex), programIndex, compute: false);
        var vertexStage = translated.GetStage(ShaderStageKind.Vertex) ?? throw new InvalidDataException("no vertex stage");
        var fragmentStage = translated.GetStage(ShaderStageKind.Fragment) ?? throw new InvalidDataException("no fragment stage");
        if ((vertexStage.Error ?? fragmentStage.Error) is { } error)
            throw new InvalidDataException("translation failed: " + error);
        var program = model.Programs[programIndex];

        var materialBlock = model.UniformBlocks.Values.FirstOrDefault(b => b.Type == BfshaUniformBlock.BlockType.Material);
        var layout = materialBlock == null ? [] : MaterialLayout(materialBlock);
        byte[] materialBytes = materialBlock != null && material != null ? OdysseyParticleStudio.Smo.Actors.MaterialUniforms.Material(material, materialBlock) : [];

        var notes = new List<string>();
        var vertexResolver = new Resolver(model, program, vertexStage, layout, material, isVertex: true, vertexOutputs: null, inlineLimit, idioms);
        var vertex = new SymbolicEvaluator(vertexResolver);
        vertex.Run(GlslParser.ParseMain(vertexStage.AnnotatedGlsl));
        notes.AddRange(vertex.Notes.Select(n => "vertex: " + n));

        var fragmentResolver = new Resolver(model, program, fragmentStage, layout, material, isVertex: false, vertex.Environment, inlineLimit, idioms);
        var fragment = new SymbolicEvaluator(fragmentResolver);
        fragment.Run(GlslParser.ParseMain(fragmentStage.AnnotatedGlsl));
        notes.AddRange(fragment.Notes);
        if (fragmentResolver.Undisplaced.Count > 0)
            notes.Add("vertex displacement left out: " + string.Join(", ", fragmentResolver.Undisplaced) + " read on the undisplaced surface");
        if (fragmentResolver.PerVertex.Count > 0)
            notes.Add("per-vertex: " + string.Join(", ", fragmentResolver.PerVertex) + " are computed per vertex in the game, inlined here");

        var outputs = ReadOutputs(fragmentStage.AnnotatedGlsl, fragment.Environment, OutputRegex());
        IReadOnlyList<Expr> discards = fragment.DiscardConditions;
        if (idioms)
        {
            var rewriter = new IdiomRewriter();
            var rewritten = VectorizeOutputs(outputs.Select(o => (o.Name, rewriter.Rewrite(o.Value))).ToList(), rewriter);
            var rewrittenDiscards = discards.Select(rewriter.Rewrite).ToList();
            notes.AddRange(IdiomCheck.Compare(
                outputs.Concat(discards.Select((d, i) => ($"discard{i}.x", d))).ToList(),
                rewritten.Concat(rewrittenDiscards.Select((d, i) => ($"discard{i}.x", d))).ToList()));
            outputs = rewritten;
            discards = rewrittenDiscards;
        }
        var vertexOutputs = ReadOutputs(vertexStage.AnnotatedGlsl, vertex.Environment, VaryingRegex())
            .Prepend(("gl_Position", Ex.Call("vec4", "xyzw".Select(c => vertex.Environment.GetValueOrDefault("gl_Position." + c) ?? Ex.Num(0)).ToList())))
            .ToList();

        var used = ExprWalk.PostOrder(outputs.Select(o => o.Value).Concat(discards)).OfType<Leaf>()
            .Select(l => l.Name).Where(n => n.StartsWith("cMat.", StringComparison.Ordinal)).Distinct().Order(StringComparer.Ordinal);
        var uniforms = used.Select(name => new UniformValue(name, ReadMaterialValues(name, layout, materialBytes))).ToList();

        return new MaterialTrace
        {
            ProgramIndex = programIndex,
            Outputs = outputs,
            VertexOutputs = vertexOutputs,
            Discards = discards,
            Notes = notes,
            Textures = fragmentResolver.UsedTextures.Concat(vertexResolver.UsedTextures).DistinctBy(t => t.Symbol).ToList(),
            OpaqueVaryings = fragmentResolver.OpaqueVaryings,
            MaterialUniforms = uniforms,
        };
    }

    /// <summary>Merges an output's x, y, z into one <c>name.xyz</c> entry when they vectorise.</summary>
    private static List<(string Name, Expr Value)> VectorizeOutputs(List<(string Name, Expr Value)> outputs, IdiomRewriter rewriter)
    {
        var result = new List<(string, Expr)>();
        for (int i = 0; i < outputs.Count; i++)
        {
            string name = outputs[i].Name;
            if (name.EndsWith(".x", StringComparison.Ordinal) && i + 2 < outputs.Count
                && outputs[i + 1].Name == name[..^1] + "y" && outputs[i + 2].Name == name[..^1] + "z"
                && rewriter.Vectorize([outputs[i].Value, outputs[i + 1].Value, outputs[i + 2].Value]) is { } vector)
            {
                result.Add((name[..^1] + "xyz", vector));
                i += 2;
                continue;
            }
            result.Add(outputs[i]);
        }
        return result;
    }

    [GeneratedRegex(@"layout \(location = \d+\) out vec4 (\w+);")]
    private static partial Regex OutputRegex();

    [GeneratedRegex(@"layout \(location = \d+\) out vec4 (out_attr\d+);")]
    private static partial Regex VaryingRegex();

    private static List<(string Name, Expr Value)> ReadOutputs(string glsl, IReadOnlyDictionary<string, Expr> env, Regex declaration)
    {
        var list = new List<(string, Expr)>();
        foreach (Match m in declaration.Matches(glsl))
        {
            string name = m.Groups[1].Value;
            foreach (char c in "xyzw")
                if (env.TryGetValue(name + "." + c, out var value))
                    list.Add((name + "." + c, value));
        }
        return list;
    }

    /// <summary>cMat uniforms by byte offset (BFSHA offsets are stored + 1), each spanning up to the next one.</summary>
    private static List<(int Offset, int Size, string Name)> MaterialLayout(BfshaUniformBlock block)
    {
        var entries = Enumerable.Range(0, block.Uniforms.Count)
            .Select(i => (Offset: block.Uniforms[i].DataOffset - 1, Name: block.Uniforms.GetKey(i)))
            .Where(e => e.Offset >= 0).OrderBy(e => e.Offset).ToList();
        var layout = new List<(int, int, string)>();
        for (int i = 0; i < entries.Count; i++)
        {
            int end = i + 1 < entries.Count ? entries[i + 1].Offset : block.Size;
            layout.Add((entries[i].Offset, Math.Max(4, end - entries[i].Offset), entries[i].Name));
        }
        return layout;
    }

    /// <summary>The leaf name of a cMdlEnvView row, as OdysseyParticleStudio documents the block (PLAN.md §13, §15).</summary>
    public static string EnvViewRowName(int row) => row switch
    {
        >= 0 and <= 2 => $"view[{row}]",
        >= 3 and <= 5 => $"invView[{row - 3}]",
        >= 6 and <= 9 => $"projView[{row - 6}]",
        >= 13 and <= 16 => $"invProj[{row - 13}]",
        >= 17 and <= 19 => $"invProjViewRot[{row - 17}]",
        20 => "invExposure",
        21 => "dirLightViewDir",
        _ => $"envView[{row}]",
    };

    /// <summary>
    /// The cMat word at <paramref name="byteOffset"/>: a scalar leaf, a component of a vector leaf (up to 16 bytes), or an
    /// element of an array leaf such as <c>tex_mtx0[4]</c>.
    /// </summary>
    private static Expr MaterialWord(List<(int Offset, int Size, string Name)> layout, int byteOffset)
    {
        int index = layout.FindLastIndex(e => e.Offset <= byteOffset);
        if (index < 0 || byteOffset >= layout[index].Offset + layout[index].Size)
            return new Leaf($"cMat@{byteOffset}");
        var (offset, size, name) = layout[index];
        int element = (byteOffset - offset) / 4;
        return size <= 4 ? new Leaf("cMat." + name)
            : size <= 16 ? new Swizzle(new Leaf("cMat." + name), "xyzw"[element].ToString())
            : new Leaf($"cMat.{name}[{element}]");
    }

    private static IReadOnlyList<float> ReadMaterialValues(string leaf, List<(int Offset, int Size, string Name)> layout, byte[] bytes)
    {
        string name = leaf["cMat.".Length..];
        int element = -1;
        if (name.EndsWith(']'))
        {
            int open = name.IndexOf('[');
            element = int.Parse(name[(open + 1)..^1]);
            name = name[..open];
        }
        foreach (var (offset, size, entry) in layout)
        {
            if (entry != name)
                continue;
            var words = element >= 0 ? [offset + element * 4] : Enumerable.Range(0, Math.Min(size, 16) / 4).Select(i => offset + i * 4);
            return words.Where(b => b + 4 <= bytes.Length).Select(b => BitConverter.ToSingle(bytes, b)).ToList();
        }
        return [];
    }

    private sealed class Resolver(
        ShaderModel model, BfshaShaderProgram program, TranslatedStage stage, List<(int Offset, int Size, string Name)> layout,
        Material? material, bool isVertex, IReadOnlyDictionary<string, Expr>? vertexOutputs, int inlineLimit, bool identifyVaryings) : ILeafResolver
    {
        private readonly Dictionary<string, TextureBinding> _textures = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Expr> _varyings = new(StringComparer.Ordinal);

        public IEnumerable<TextureBinding> UsedTextures => _textures.Values;
        public Dictionary<string, string> OpaqueVaryings { get; } = new(StringComparer.Ordinal);

        /// <summary>Varyings read on the undisplaced surface (the material's vertex displacement left out).</summary>
        public List<string> Undisplaced { get; } = [];

        /// <summary>Varyings inlined from vertex expressions that the game evaluates per vertex (lighting, not geometry).</summary>
        public SortedSet<string> PerVertex { get; } = new(StringComparer.Ordinal);

        public Expr Name(string name)
        {
            if (vertexOutputs == null || !name.StartsWith("in_attr", StringComparison.Ordinal))
                return new Leaf(name);
            if (_varyings.TryGetValue(name, out var cached))
                return cached;
            string outName = "out_attr" + name["in_attr".Length..];
            var parts = new List<Expr>();
            foreach (char c in "xyzw")
            {
                string key = name + "." + c;
                if (!vertexOutputs.TryGetValue(outName + "." + c, out var written))
                {
                    parts.Add(new Leaf(key));
                    continue;
                }
                if (identifyVaryings && VaryingFingerprint.Identify(written) is { } semantic)
                {
                    parts.Add(semantic);
                    continue;
                }
                // Vertex displacement (water) hides what a varying computes; an importer's mesh is the undisplaced
                // surface, so recognise it there.
                if (identifyVaryings && VaryingFingerprint.WithoutDisplacement(written) is { } flat)
                {
                    if (VaryingFingerprint.Identify(flat) is { } flatSemantic)
                    {
                        parts.Add(flatSemantic);
                        Undisplaced.Add(key);
                        continue;
                    }
                    if (ExprWalk.Size(flat) > inlineLimit && VaryingFingerprint.Substitute(flat) is var flatSubstituted
                        && ExprWalk.Size(flatSubstituted) <= inlineLimit * 4)
                    {
                        parts.Add(flatSubstituted);
                        Undisplaced.Add(key);
                        continue;
                    }
                    written = flat;
                }
                if (identifyVaryings && ExprWalk.Size(written) > inlineLimit)
                {
                    // Not one known quantity (e.g. per-vertex irradiance): inline it once its geometry is named.
                    var substituted = VaryingFingerprint.Substitute(written);
                    if (ExprWalk.Size(substituted) <= inlineLimit * 4)
                    {
                        parts.Add(substituted);
                        PerVertex.Add(key);
                        continue;
                    }
                }
                int size = ExprWalk.Size(written);
                if (size <= inlineLimit)
                {
                    parts.Add(written);
                    continue;
                }
                parts.Add(new Leaf(key));
                var inputs = ExprWalk.Leaves(written).Select(l => Root(l.Name)).Distinct().Order(StringComparer.Ordinal);
                OpaqueVaryings[key] = $"{size} nodes from {string.Join(", ", inputs)}"
                    + (identifyVaryings ? "; " + VaryingFingerprint.Explain(written) : "");
            }
            return _varyings[name] = Ex.Call("vec4", parts);
        }

        private static string Root(string leaf)
        {
            if (leaf.StartsWith("cMat.", StringComparison.Ordinal) || leaf.StartsWith("sampler:", StringComparison.Ordinal))
                return leaf;
            int cut = leaf.IndexOfAny(['.', '[']);
            return cut < 0 ? leaf : leaf[..cut];
        }

        public Expr? Uniform(string block, int row, string mask)
        {
            // Rows are vector leaves read through swizzles, so dot products and transforms against them can be recognised.
            switch (block)
            {
                case "Mat" or "mat" or "fp_c1" or "vp_c1" when mask.Length > 1:
                {
                    var parts = mask.Select(c => Uniform(block, row, c.ToString())!).ToList();
                    return Ex.Call("vec" + parts.Count, parts);
                }
                case "Mat" or "mat": // alRenderSky names its material block in lower case
                    return MaterialWord(layout, row * 16 + "xyzw".IndexOf(mask[0]) * 4);
                case "fp_c1" or "vp_c1":
                {
                    int offset = row * 16 + "xyzw".IndexOf(mask[0]) * 4;
                    return offset + 4 <= stage.Constants.Length ? Ex.Num(BitConverter.ToSingle(stage.Constants, offset)) : Ex.Swizzle(new Leaf($"{block}[{row}]"), mask);
                }
                case "MdlEnvView":
                    return Ex.Swizzle(new Leaf(EnvViewRowName(row)), mask);
                case "HDRTranslate":
                    return Ex.Swizzle(new Leaf($"hdrTranslate[{row}]"), mask);
                case "ModelAdditionalInfo":
                    return Ex.Swizzle(new Leaf($"addInfo[{row}]"), mask);
                case "MdlMtx":
                    return Ex.Swizzle(new Leaf($"skel[{row}]"), mask);
                case "Shp":
                    return Ex.Swizzle(new Leaf($"shape[{row}]"), mask);
                default:
                    return Ex.Swizzle(new Leaf($"{block}[{row}]"), mask);
            }
        }

        public string Sampler(string glslName)
        {
            if (_textures.TryGetValue(glslName, out var known))
                return Describe(known);
            string symbol = glslName;
            var reflected = stage.Symbols.FirstOrDefault(s => s.Kind == ReflectionKind.Sampler && (s.Name == glslName || s.GlslName == glslName));
            if (reflected != null)
            {
                var names = model.Samplers.Keys.ToList();
                int i = program.SamplerIndices.FindIndex(l => (isVertex ? l.VertexLocation : l.FragmentLocation) == reflected.Location);
                if (i >= 0)
                    symbol = names[i];
            }
            string? materialSampler = null, texture = null;
            if (material?.ShaderAssign?.SamplerAssigns is { } assigns && assigns.ContainsKey(symbol))
            {
                materialSampler = assigns[symbol].ToString();
                int index = material.Samplers.Keys.ToList().IndexOf(materialSampler);
                if (index >= 0 && index < material.TextureRefs.Count)
                    texture = material.TextureRefs[index].Name;
            }
            bool isCube = stage.AnnotatedGlsl.Contains($"uniform samplerCube {glslName};", StringComparison.Ordinal);
            var binding = _textures[glslName] = new TextureBinding(glslName, symbol, materialSampler, texture, isCube);
            return Describe(binding);
        }

        private static string Describe(TextureBinding t) => t.MaterialSampler == null ? t.Symbol : $"{t.Symbol}({t.MaterialSampler})";
    }
}
