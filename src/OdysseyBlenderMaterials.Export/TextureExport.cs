using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using OdysseyParticleStudio.Vfx;
using OdysseyParticleStudio.Vfx.Textures;

namespace OdysseyBlenderMaterials.Export;

/// <summary>A texture written for Blender: its file, and the colour space Blender must read it in.</summary>
/// <param name="ColorSpace">"sRGB" for sRGB formats (the GPU linearises them when sampling), else "Non-Color".</param>
public sealed record ExportedTexture(string Name, string File, int Width, int Height, string ColorSpace);

/// <summary>
/// Decodes the top mip of a BNTX texture to RGBA as the GPU samples it (after the BNTX channel mapping): 8-bit unsigned
/// data goes to PNG unchanged; signed, float and BC4/BC5 data (whose interpolated values need more than 8 bits) to EXR.
/// </summary>
public static class TextureExport
{
    public static ExportedTexture Write(TextureEntry entry, string directory, string relativeDirectory)
    {
        var (texture, mapped) = Decode(entry);
        string path = Path.Combine(directory, Path.GetFileName(texture.File));
        if (texture.File.EndsWith(".png", StringComparison.Ordinal))
            ImageFiles.WritePng(path, texture.Width, texture.Height, mapped.Select(v => (byte)Math.Clamp(MathF.Round(v * 255), 0, 255)).ToArray());
        else
            ImageFiles.WriteExr(path, texture.Width, texture.Height, mapped);
        return texture with { File = relativeDirectory + "/" + texture.File };
    }

    /// <summary>Decodes a texture as <see cref="Write"/> would, without writing it: the description (File is the file
    /// name it would get) and the mapped RGBA texels.</summary>
    public static (ExportedTexture Texture, float[] Texels) Decode(TextureEntry entry)
    {
        var decoded = TextureDecoder.Decode(entry);
        var surface = decoded.GetSurface(0, decoded.FirstMip);
        var format = decoded.Format;
        int width = surface.Width, height = surface.Height;
        var texels = DecodeTexels(format, surface.Data, width, height);
        var mapped = ApplyMapping(texels, decoded.ChannelMapping);

        bool exact8Bit = !format.IsSigned && !format.IsFloat && format.Kind is TexelKind.R8 or TexelKind.RG8 or TexelKind.RGBA8
            or TexelKind.BGRA8 or TexelKind.BC1 or TexelKind.BC2 or TexelKind.BC3 or TexelKind.BC7;
        string fileName = Sanitise(entry.Name) + (exact8Bit ? ".png" : ".exr");
        return (new ExportedTexture(entry.Name, fileName, width, height, format.IsSrgb && exact8Bit ? "sRGB" : "Non-Color"), mapped);
    }

    public static string Sanitise(string name) => string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '_'));

    private static float[] ApplyMapping(float[] texels, TextureChannel[] mapping)
    {
        var result = new float[texels.Length];
        for (int i = 0; i < texels.Length; i += 4)
        {
            for (int c = 0; c < 4; c++)
            {
                result[i + c] = mapping[c] switch
                {
                    TextureChannel.Zero => 0,
                    TextureChannel.One => 1,
                    TextureChannel.Red => texels[i],
                    TextureChannel.Green => texels[i + 1],
                    TextureChannel.Blue => texels[i + 2],
                    TextureChannel.Alpha => texels[i + 3],
                    _ => 0,
                };
            }
        }
        return result;
    }

    /// <summary>RGBA floats as a GPU returns them for the format (missing channels 0, alpha 1; sRGB still encoded).</summary>
    public static float[] DecodeTexels(TextureFormatInfo format, byte[] data, int width, int height)
    {
        int count = width * height;
        var rgba = new float[count * 4];
        bool signed = format.IsSigned;
        float Unorm8(byte b) => b / 255f;
        float Snorm8(byte b) => Math.Max((sbyte)b / 127f, -1);
        float Norm8(byte b) => signed ? Snorm8(b) : Unorm8(b);

        switch (format.Kind)
        {
            case TexelKind.R8 or TexelKind.RG8 or TexelKind.RGBA8 or TexelKind.BGRA8:
            {
                int channels = format.Kind switch { TexelKind.R8 => 1, TexelKind.RG8 => 2, _ => 4 };
                for (int i = 0; i < count; i++)
                {
                    rgba[i * 4 + 3] = 1;
                    for (int c = 0; c < channels; c++)
                        rgba[i * 4 + c] = Norm8(data[i * channels + c]);
                    if (format.Kind == TexelKind.BGRA8)
                        (rgba[i * 4], rgba[i * 4 + 2]) = (rgba[i * 4 + 2], rgba[i * 4]);
                }
                break;
            }
            case TexelKind.R5G6B5:
                for (int i = 0; i < count; i++)
                {
                    int v = BitConverter.ToUInt16(data, i * 2);
                    rgba[i * 4] = (v & 31) / 31f;
                    rgba[i * 4 + 1] = (v >> 5 & 63) / 63f;
                    rgba[i * 4 + 2] = (v >> 11 & 31) / 31f;
                    rgba[i * 4 + 3] = 1;
                }
                break;
            case TexelKind.RGBA4:
                for (int i = 0; i < count; i++)
                {
                    int v = BitConverter.ToUInt16(data, i * 2);
                    for (int c = 0; c < 4; c++)
                        rgba[i * 4 + c] = (v >> (c * 4) & 15) / 15f;
                }
                break;
            case TexelKind.RGB5A1:
                for (int i = 0; i < count; i++)
                {
                    int v = BitConverter.ToUInt16(data, i * 2);
                    rgba[i * 4] = (v & 31) / 31f;
                    rgba[i * 4 + 1] = (v >> 5 & 31) / 31f;
                    rgba[i * 4 + 2] = (v >> 10 & 31) / 31f;
                    rgba[i * 4 + 3] = v >> 15;
                }
                break;
            case TexelKind.RGB10A2:
                for (int i = 0; i < count; i++)
                {
                    uint v = BitConverter.ToUInt32(data, i * 4);
                    rgba[i * 4] = (v & 1023) / 1023f;
                    rgba[i * 4 + 1] = (v >> 10 & 1023) / 1023f;
                    rgba[i * 4 + 2] = (v >> 20 & 1023) / 1023f;
                    rgba[i * 4 + 3] = (v >> 30) / 3f;
                }
                break;
            case TexelKind.R11G11B10F:
                for (int i = 0; i < count; i++)
                {
                    var (r, g, b) = R11G11B10F(BitConverter.ToUInt32(data, i * 4));
                    (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = (r, g, b, 1);
                }
                break;
            case TexelKind.R16F or TexelKind.RG16F or TexelKind.RGBA16F:
            {
                int channels = format.Kind switch { TexelKind.R16F => 1, TexelKind.RG16F => 2, _ => 4 };
                for (int i = 0; i < count; i++)
                {
                    rgba[i * 4 + 3] = 1;
                    for (int c = 0; c < channels; c++)
                        rgba[i * 4 + c] = (float)BitConverter.ToHalf(data, (i * channels + c) * 2);
                }
                break;
            }
            case TexelKind.R32F:
                for (int i = 0; i < count; i++)
                {
                    rgba[i * 4] = BitConverter.ToSingle(data, i * 4);
                    rgba[i * 4 + 3] = 1;
                }
                break;
            case TexelKind.BC4 or TexelKind.BC5:
                DecodeBc45(data, width, height, format.Kind == TexelKind.BC5 ? 2 : 1, signed, rgba);
                break;
            case TexelKind.BC1 or TexelKind.BC2 or TexelKind.BC3 or TexelKind.BC7:
            {
                var bcFormat = format.Kind switch
                {
                    TexelKind.BC1 => CompressionFormat.Bc1WithAlpha,
                    TexelKind.BC2 => CompressionFormat.Bc2,
                    TexelKind.BC3 => CompressionFormat.Bc3,
                    _ => CompressionFormat.Bc7,
                };
                var colors = new BcDecoder().DecodeRaw(data, width, height, bcFormat);
                for (int i = 0; i < count; i++)
                {
                    rgba[i * 4] = Unorm8(colors[i].r);
                    rgba[i * 4 + 1] = Unorm8(colors[i].g);
                    rgba[i * 4 + 2] = Unorm8(colors[i].b);
                    rgba[i * 4 + 3] = Unorm8(colors[i].a);
                }
                break;
            }
            case TexelKind.BC6H:
            {
                var colors = new BcDecoder().DecodeRawHdr(data, width, height, signed ? CompressionFormat.Bc6S : CompressionFormat.Bc6U);
                for (int i = 0; i < count; i++)
                    (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = (colors[i].r, colors[i].g, colors[i].b, 1);
                break;
            }
            default:
                throw new NotSupportedException($"texture format {format.Name}");
        }
        return rgba;
    }

    /// <summary>Unsigned 11/11/10-bit floats (5-bit exponent, no sign), as in R11G11B10F.</summary>
    public static (float R, float G, float B) R11G11B10F(uint v)
    {
        static float Small(uint bits, int mantissaBits)
        {
            uint exponent = bits >> mantissaBits;
            uint mantissa = bits & ((1u << mantissaBits) - 1);
            float m = mantissa / (float)(1 << mantissaBits);
            return exponent switch
            {
                0 => m * MathF.Pow(2, -14),
                31 => mantissa == 0 ? float.PositiveInfinity : float.NaN,
                _ => (1 + m) * MathF.Pow(2, (int)exponent - 15),
            };
        }
        return (Small(v & 0x7FF, 6), Small(v >> 11 & 0x7FF, 6), Small(v >> 22 & 0x3FF, 5));
    }

    /// <summary>BC4 (one channel) and BC5 (two), unsigned or signed: eight values interpolated between two endpoints.</summary>
    private static void DecodeBc45(byte[] data, int width, int height, int channels, bool signed, float[] rgba)
    {
        int blocksX = (width + 3) / 4, blocksY = (height + 3) / 4;
        var palette = new float[8];
        for (int i = 0; i < width * height; i++)
            rgba[i * 4 + 3] = 1;
        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                int block = (by * blocksX + bx) * 8 * channels;
                for (int c = 0; c < channels; c++)
                {
                    int o = block + c * 8;
                    float e0 = signed ? Math.Max((sbyte)data[o] / 127f, -1) : data[o] / 255f;
                    float e1 = signed ? Math.Max((sbyte)data[o + 1] / 127f, -1) : data[o + 1] / 255f;
                    bool sixValues = signed ? (sbyte)data[o] <= (sbyte)data[o + 1] : data[o] <= data[o + 1];
                    palette[0] = e0;
                    palette[1] = e1;
                    if (!sixValues)
                    {
                        for (int k = 1; k < 7; k++)
                            palette[k + 1] = ((7 - k) * e0 + k * e1) / 7;
                    }
                    else
                    {
                        for (int k = 1; k < 5; k++)
                            palette[k + 1] = ((5 - k) * e0 + k * e1) / 5;
                        palette[6] = signed ? -1 : 0;
                        palette[7] = 1;
                    }
                    ulong bits = 0;
                    for (int k = 0; k < 6; k++)
                        bits |= (ulong)data[o + 2 + k] << (8 * k);
                    for (int p = 0; p < 16; p++)
                    {
                        int x = bx * 4 + (p & 3), y = by * 4 + (p >> 2);
                        if (x >= width || y >= height)
                            continue;
                        rgba[(y * width + x) * 4 + c] = palette[(int)(bits >> (3 * p) & 7)];
                    }
                }
            }
        }
    }
}
