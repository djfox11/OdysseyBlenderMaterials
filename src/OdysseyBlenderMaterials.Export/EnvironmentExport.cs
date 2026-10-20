namespace OdysseyBlenderMaterials.Export;

/// <summary>
/// The lighting textures the material shaders sample, converted for Blender. Blender has no cube textures and no
/// explicit-LOD sampling, so each cube mip becomes an equirectangular image laid out as the Environment Texture node
/// reads a direction: the shader's (GL convention) lookup direction is passed to that node unchanged, and the node group
/// blends neighbouring mips by the requested LOD. Texel values are copied raw (RGBA8 with HDR in alpha); the traced
/// shader maths decodes them as the game does.
/// </summary>
public static class EnvironmentExport
{
    /// <summary>Writes one equirect PNG per mip of an RGBA8 cube DDS (faces +X −X +Y −Y +Z −Z, each with its mips).</summary>
    public static List<string> WriteCubeMips(string ddsPath, string directory, string relativeDirectory, string name)
    {
        var data = File.ReadAllBytes(ddsPath);
        if (data.Length < 128 || BitConverter.ToUInt32(data, 0) != 0x20534444 || BitConverter.ToInt32(data, 88) != 32)
            throw new InvalidDataException($"{ddsPath}: expected an RGBA8 cube DDS.");
        int size = BitConverter.ToInt32(data, 16);
        int mips = Math.Max(1, BitConverter.ToInt32(data, 28));

        // cube[mip][face] = RGBA8 pixels, rows from t = 0. The DDS stores each face with its mip chain.
        var cube = new byte[mips][][];
        for (int mip = 0; mip < mips; mip++)
            cube[mip] = new byte[6][];
        int offset = 128;
        for (int face = 0; face < 6; face++)
        {
            for (int mip = 0; mip < mips; mip++)
            {
                int s = Math.Max(1, size >> mip);
                cube[mip][face] = data.AsSpan(offset, s * s * 4).ToArray();
                offset += s * s * 4;
            }
        }
        return WriteCubeMips(cube, size, directory, relativeDirectory, name);
    }

    /// <summary>Writes one equirect PNG per mip of an RGBA8 cube given as cube[mip][face] (+X −X +Y −Y +Z −Z, rows from t = 0).</summary>
    public static List<string> WriteCubeMips(IReadOnlyList<byte[][]> cube, int size, string directory, string relativeDirectory, string name)
    {
        var files = new List<string>();
        for (int mip = 0; mip < cube.Count; mip++)
        {
            var faces = cube[mip];
            int faceSize = Math.Max(1, size >> mip);
            // Twice the cube's angular density at the equator, so resampling to equirect barely blurs sharp reflections.
            int width = Math.Max(16, faceSize * 8), height = width / 2;
            var pixels = new byte[width * height * 4];
            var sample = new float[4];
            const int Grid = 2; // supersampling per axis
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    var sum = new float[4];
                    for (int sy = 0; sy < Grid; sy++)
                    {
                        for (int sx = 0; sx < Grid; sx++)
                        {
                            // Blender's equirect: u = atan2(d.y, −d.x)/2π + 0.5, v = atan2(d.z, |d.xy|)/π + 0.5; rows top first.
                            float u = (x + (sx + 0.5f) / Grid) / width;
                            float v = 1 - (y + (sy + 0.5f) / Grid) / height;
                            float lon = (u - 0.5f) * 2 * MathF.PI, lat = (v - 0.5f) * MathF.PI;
                            float dx = -MathF.Cos(lon) * MathF.Cos(lat), dy = MathF.Sin(lon) * MathF.Cos(lat), dz = MathF.Sin(lat);
                            SampleCube(faces, faceSize, dx, dy, dz, sample);
                            for (int c = 0; c < 4; c++)
                                sum[c] += sample[c];
                        }
                    }
                    for (int c = 0; c < 4; c++)
                        pixels[(y * width + x) * 4 + c] = (byte)Math.Clamp(MathF.Round(sum[c] / (Grid * Grid)), 0, 255);
                }
            }
            string file = $"{name}_mip{mip}.png";
            ImageFiles.WritePng(Path.Combine(directory, file), width, height, pixels);
            files.Add(relativeDirectory + "/" + file);
        }
        return files;
    }

    /// <summary>Bilinear sample of one cube mip in a GL-convention direction (texel values 0–255).</summary>
    private static void SampleCube(byte[][] faces, int size, float x, float y, float z, float[] result)
    {
        float ax = MathF.Abs(x), ay = MathF.Abs(y), az = MathF.Abs(z);
        int face;
        float sc, tc, ma;
        if (ax >= ay && ax >= az)
            (face, sc, tc, ma) = x > 0 ? (0, -z, -y, ax) : (1, z, -y, ax);
        else if (ay >= az)
            (face, sc, tc, ma) = y > 0 ? (2, x, z, ay) : (3, x, -z, ay);
        else
            (face, sc, tc, ma) = z > 0 ? (4, x, -y, az) : (5, -x, -y, az);
        float s = (sc / ma + 1) * 0.5f * size - 0.5f, t = (tc / ma + 1) * 0.5f * size - 0.5f;
        int s0 = (int)MathF.Floor(s), t0 = (int)MathF.Floor(t);
        float fs = s - s0, ft = t - t0;
        var pixels = faces[face];
        Array.Clear(result);
        for (int k = 0; k < 4; k++)
        {
            int si = Math.Clamp(s0 + (k & 1), 0, size - 1), ti = Math.Clamp(t0 + (k >> 1), 0, size - 1);
            float w = ((k & 1) != 0 ? fs : 1 - fs) * ((k >> 1) != 0 ? ft : 1 - ft);
            int p = (ti * size + si) * 4;
            for (int c = 0; c < 4; c++)
                result[c] += w * pixels[p + c];
        }
    }

    /// <summary>A DX10 R11G11B10F DDS (CSS's 2×1 directional-light colour map) as a float EXR.</summary>
    public static string WriteHalfMap(string ddsPath, string directory, string relativeDirectory, string name)
    {
        var data = File.ReadAllBytes(ddsPath);
        if (data.Length < 148 || BitConverter.ToUInt32(data, 84) != 0x30315844 || BitConverter.ToUInt32(data, 128) != 26)
            throw new InvalidDataException($"{ddsPath}: expected a DX10 R11G11B10F DDS.");
        int height = BitConverter.ToInt32(data, 12), width = BitConverter.ToInt32(data, 16);
        var rgba = new float[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            var (r, g, b) = TextureExport.R11G11B10F(BitConverter.ToUInt32(data, 148 + i * 4));
            (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = (r, g, b, 1);
        }
        string file = name + ".exr";
        ImageFiles.WriteExr(Path.Combine(directory, file), width, height, rgba);
        return relativeDirectory + "/" + file;
    }

    /// <summary>Square float RGBA mips (rows from t = 0) as one EXR each, e.g. a sphere light map.</summary>
    public static List<string> WriteFloatMips(IReadOnlyList<float[]> mips, int size, string directory, string relativeDirectory, string name)
    {
        var files = new List<string>();
        for (int mip = 0; mip < mips.Count; mip++)
        {
            int s = Math.Max(1, size >> mip);
            string file = $"{name}_mip{mip}.exr";
            ImageFiles.WriteExr(Path.Combine(directory, file), s, s, mips[mip]);
            files.Add(relativeDirectory + "/" + file);
        }
        return files;
    }

    /// <summary>A float RGBA image (rows from t = 0) as an EXR.</summary>
    public static string WriteFloatImage(float[] rgba, int width, int height, string directory, string relativeDirectory, string name)
    {
        string file = name + ".exr";
        ImageFiles.WriteExr(Path.Combine(directory, file), width, height, rgba);
        return relativeDirectory + "/" + file;
    }
}
