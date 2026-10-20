using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace OdysseyBlenderMaterials.Export;

/// <summary>
/// Minimal image writers, rows top first: 8-bit RGBA PNG for unsigned normalised data, and uncompressed 32-bit float RGBA
/// OpenEXR for signed or HDR data (Blender reads both).
/// </summary>
public static class ImageFiles
{
    public static void WritePng(string path, int width, int height, byte[] rgba)
    {
        if (rgba.Length != width * height * 4)
            throw new ArgumentException("expected width × height RGBA bytes", nameof(rgba));
        using var file = File.Create(path);
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;  // bit depth
        header[9] = 6;  // RGBA
        WriteChunk(file, "IHDR", header);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            for (int y = 0; y < height; y++)
            {
                zlib.WriteByte(0); // no filter
                zlib.Write(rgba, y * width * 4, width * 4);
            }
        }
        WriteChunk(file, "IDAT", compressed.ToArray());
        WriteChunk(file, "IEND", []);
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        uint crc = Crc32(data, Crc32(typeBytes, 0xFFFFFFFF)) ^ 0xFFFFFFFF;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++)
            c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(byte[] data, uint crc)
    {
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    /// <summary>Uncompressed scanline OpenEXR with FLOAT channels R, G, B, A.</summary>
    public static void WriteExr(string path, int width, int height, float[] rgba)
    {
        if (rgba.Length != width * height * 4)
            throw new ArgumentException("expected width × height RGBA floats", nameof(rgba));
        using var file = File.Create(path);
        using var w = new BinaryWriter(file);
        w.Write(20000630); // magic
        w.Write(2);        // version 2, single-part scanline

        void Attribute(string name, string type, byte[] value)
        {
            w.Write(Encoding.ASCII.GetBytes(name));
            w.Write((byte)0);
            w.Write(Encoding.ASCII.GetBytes(type));
            w.Write((byte)0);
            w.Write(value.Length);
            w.Write(value);
        }
        // Channels are stored in alphabetical order: A, B, G, R.
        var channels = new MemoryStream();
        using (var c = new BinaryWriter(channels, Encoding.ASCII, leaveOpen: true))
        {
            foreach (char name in "ABGR")
            {
                c.Write((byte)name);
                c.Write((byte)0);
                c.Write(2);          // FLOAT
                c.Write(0);          // pLinear + reserved
                c.Write(1);          // x sampling
                c.Write(1);          // y sampling
            }
            c.Write((byte)0);
        }
        Attribute("channels", "chlist", channels.ToArray());
        Attribute("compression", "compression", [0]);
        var window = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(window.AsSpan(8), width - 1);
        BinaryPrimitives.WriteInt32LittleEndian(window.AsSpan(12), height - 1);
        Attribute("dataWindow", "box2i", window);
        Attribute("displayWindow", "box2i", window);
        Attribute("lineOrder", "lineOrder", [0]);
        Attribute("pixelAspectRatio", "float", BitConverter.GetBytes(1f));
        Attribute("screenWindowCenter", "v2f", new byte[8]);
        Attribute("screenWindowWidth", "float", BitConverter.GetBytes(1f));
        w.Write((byte)0);

        int lineBytes = width * 4 * 4;
        long tableStart = file.Position;
        long first = tableStart + 8L * height;
        for (int y = 0; y < height; y++)
            w.Write(first + y * (8L + lineBytes));
        for (int y = 0; y < height; y++)
        {
            w.Write(y);
            w.Write(lineBytes);
            foreach (int channel in new[] { 3, 2, 1, 0 })
                for (int x = 0; x < width; x++)
                    w.Write(rgba[(y * width + x) * 4 + channel]);
        }
    }
}
