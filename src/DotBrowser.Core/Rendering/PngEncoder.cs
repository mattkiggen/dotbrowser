using System.Buffers.Binary;
using System.IO.Compression;

namespace DotBrowser.Core.Rendering;

/// <summary>
/// Pure .NET, AOT-safe PNG encoder (8-bit RGBA, filter-0 scanlines, ZLibStream compression, IEEE CRC32).
/// </summary>
public static class PngEncoder
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] Encode(byte[] rgbaPixels, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(rgbaPixels);
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), "Height must be positive.");
        }

        var expectedLength = checked(width * height * 4);
        if (rgbaPixels.Length < expectedLength)
        {
            throw new ArgumentException(
                $"Pixel buffer is too small: expected at least {expectedLength} bytes, got {rgbaPixels.Length}.",
                nameof(rgbaPixels));
        }

        using var output = new MemoryStream();
        output.Write(PngSignature);

        // IHDR: width, height, bitDepth=8, colorType=6 (RGBA), compression=0, filter=0, interlace=0
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // color type: RGBA
        ihdr[10] = 0; // compression method: deflate
        ihdr[11] = 0; // filter method: adaptive
        ihdr[12] = 0; // interlace method: none
        WriteChunk(output, "IHDR"u8, ihdr);

        // IDAT: ZLib-compressed scanlines with filter byte 0 at start of each row
        using (var idatBuffer = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idatBuffer, CompressionLevel.Fastest, leaveOpen: true))
            {
                var rowBytes = width * 4;
                for (var y = 0; y < height; y++)
                {
                    zlib.WriteByte(0); // filter type 0 (None)
                    zlib.Write(rgbaPixels, y * rowBytes, rowBytes);
                }
            }

            WriteChunk(output, "IDAT"u8, idatBuffer.GetBuffer().AsSpan(0, (int)idatBuffer.Length));
        }

        // IEND
        WriteChunk(output, "IEND"u8, ReadOnlySpan<byte>.Empty);

        return output.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)data.Length);
        output.Write(header);
        output.Write(type);
        if (!data.IsEmpty)
        {
            output.Write(data);
        }

        var crc = ComputeCrc32(type, data);
        BinaryPrimitives.WriteUInt32BigEndian(header, crc);
        output.Write(header);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        for (var i = 0; i < type.Length; i++)
        {
            crc = CrcTable[(crc ^ type[i]) & 0xFFu] ^ (crc >> 8);
        }

        for (var i = 0; i < data.Length; i++)
        {
            crc = CrcTable[(crc ^ data[i]) & 0xFFu] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                if ((c & 1u) != 0)
                {
                    c = 0xEDB88320u ^ (c >> 1);
                }
                else
                {
                    c >>= 1;
                }
            }

            table[n] = c;
        }

        return table;
    }
}
