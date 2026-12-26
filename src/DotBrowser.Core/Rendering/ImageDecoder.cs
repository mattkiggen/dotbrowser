using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using DotBrowser.Core.Css;

namespace DotBrowser.Core.Rendering;

/// <summary>
/// Pure .NET, AOT-safe image decoder supporting PNG (all 5 filters, Gray/RGB/Indexed/GrayAlpha/RGBA),
/// BMP (24/32-bit uncompressed), Baseline JPEG (SOF0, 4:4:4 & 4:2:0), and basic SVG shapes.
/// </summary>
public static class ImageDecoder
{
    private const int MaxDimension = 8192;
    private const long MaxPixels = 16_000_000;

    public static RasterImage? Decode(byte[] bytes, string? contentType = null)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        try
        {
            // Magic-byte sniffing first
            if (bytes.Length >= 8 &&
                bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
                bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            {
                return DecodePng(bytes);
            }

            if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            {
                return DecodeBmp(bytes);
            }

            if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            {
                return DecodeJpeg(bytes);
            }

            if (LooksLikeSvg(bytes, contentType))
            {
                return DecodeSvg(bytes);
            }

            // Content-type fallback
            if (!string.IsNullOrEmpty(contentType))
            {
                var ct = contentType.ToLowerInvariant();
                if (ct.Contains("png")) return DecodePng(bytes);
                if (ct.Contains("bmp")) return DecodeBmp(bytes);
                if (ct.Contains("jpeg") || ct.Contains("jpg")) return DecodeJpeg(bytes);
                if (ct.Contains("svg")) return DecodeSvg(bytes);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsValidSize(int width, int height) =>
        width > 0 && height > 0 && width <= MaxDimension && height <= MaxDimension &&
        (long)width * height <= MaxPixels;

    #region PNG Decoder

    private static RasterImage? DecodePng(byte[] data)
    {
        var pos = 8;
        int width = 0, height = 0;
        byte bitDepth = 0, colorType = 0, compression = 0, filter = 0, interlace = 0;
        var hasIhdr = false;
        byte[]? palette = null;
        byte[]? trns = null;
        using var idat = new MemoryStream();

        while (pos + 12 <= data.Length)
        {
            var chunkLen = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
            var typeSpan = data.AsSpan(pos + 4, 4);
            pos += 8;

            if (pos + (long)chunkLen + 4 > data.Length)
            {
                break;
            }

            var chunkData = data.AsSpan(pos, (int)chunkLen);
            pos += (int)chunkLen + 4; // skip CRC

            if (typeSpan.SequenceEqual("IHDR"u8))
            {
                if (chunkLen < 13) return null;
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(chunkData[0..4]);
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(chunkData[4..8]);
                bitDepth = chunkData[8];
                colorType = chunkData[9];
                compression = chunkData[10];
                filter = chunkData[11];
                interlace = chunkData[12];
                hasIhdr = true;
            }
            else if (typeSpan.SequenceEqual("PLTE"u8))
            {
                palette = chunkData.ToArray();
            }
            else if (typeSpan.SequenceEqual("tRNS"u8))
            {
                trns = chunkData.ToArray();
            }
            else if (typeSpan.SequenceEqual("IDAT"u8))
            {
                idat.Write(chunkData);
            }
            else if (typeSpan.SequenceEqual("IEND"u8))
            {
                break;
            }
        }

        if (!hasIhdr || !IsValidSize(width, height) || compression != 0 || filter != 0 || interlace != 0)
        {
            return null;
        }

        var channels = colorType switch
        {
            0 => 1, // Grayscale
            2 => 3, // RGB
            3 => 1, // Indexed
            4 => 2, // Grayscale + Alpha
            6 => 4, // RGBA
            _ => 0
        };

        if (channels == 0 || bitDepth is not (1 or 2 or 4 or 8 or 16))
        {
            return null;
        }

        var bytesPerPixel = Math.Max(1, (channels * bitDepth + 7) / 8);
        var scanlineLen = (width * channels * bitDepth + 7) / 8;
        var expectedRawLen = checked((long)height * (scanlineLen + 1));

        byte[] raw;
        idat.Position = 0;
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
        using (var outMs = new MemoryStream((int)Math.Min(expectedRawLen, 64 * 1024 * 1024)))
        {
            zlib.CopyTo(outMs);
            raw = outMs.ToArray();
        }

        if (raw.Length < expectedRawLen)
        {
            return null;
        }

        // Unfilter scanlines
        var stride = scanlineLen;
        var prevRow = new byte[stride];
        var currRow = new byte[stride];
        var rgba = new byte[checked(width * height * 4)];

        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * (stride + 1);
            var filterType = raw[rowOffset];
            raw.AsSpan(rowOffset + 1, stride).CopyTo(currRow);

            switch (filterType)
            {
                case 0: // None
                    break;
                case 1: // Sub
                    for (var i = bytesPerPixel; i < stride; i++)
                    {
                        currRow[i] = (byte)(currRow[i] + currRow[i - bytesPerPixel]);
                    }
                    break;
                case 2: // Up
                    for (var i = 0; i < stride; i++)
                    {
                        currRow[i] = (byte)(currRow[i] + prevRow[i]);
                    }
                    break;
                case 3: // Average
                    for (var i = 0; i < stride; i++)
                    {
                        var left = i >= bytesPerPixel ? currRow[i - bytesPerPixel] : 0;
                        var up = prevRow[i];
                        currRow[i] = (byte)(currRow[i] + ((left + up) >> 1));
                    }
                    break;
                case 4: // Paeth
                    for (var i = 0; i < stride; i++)
                    {
                        var a = i >= bytesPerPixel ? currRow[i - bytesPerPixel] : 0;
                        var b = prevRow[i];
                        var c = i >= bytesPerPixel ? prevRow[i - bytesPerPixel] : 0;
                        currRow[i] = (byte)(currRow[i] + PaethPredictor(a, b, c));
                    }
                    break;
                default:
                    return null;
            }

            // Convert row to RGBA8
            var dstRow = y * width * 4;
            switch (colorType)
            {
                case 6: // RGBA
                    if (bitDepth == 8)
                    {
                        currRow.AsSpan(0, width * 4).CopyTo(rgba.AsSpan(dstRow, width * 4));
                    }
                    else if (bitDepth == 16)
                    {
                        for (var x = 0; x < width; x++)
                        {
                            var si = x * 8;
                            var di = dstRow + x * 4;
                            rgba[di] = currRow[si];
                            rgba[di + 1] = currRow[si + 2];
                            rgba[di + 2] = currRow[si + 4];
                            rgba[di + 3] = currRow[si + 6];
                        }
                    }
                    break;

                case 2: // RGB
                {
                    var hasTrnsRgb = trns is { Length: >= 6 };
                    var tr = hasTrnsRgb ? (bitDepth == 16 ? trns![0] : trns![1]) : -1;
                    var tg = hasTrnsRgb ? (bitDepth == 16 ? trns![2] : trns![3]) : -1;
                    var tb = hasTrnsRgb ? (bitDepth == 16 ? trns![4] : trns![5]) : -1;
                    for (var x = 0; x < width; x++)
                    {
                        var si = bitDepth == 16 ? x * 6 : x * 3;
                        var r = currRow[si];
                        var g = currRow[bitDepth == 16 ? si + 2 : si + 1];
                        var b = currRow[bitDepth == 16 ? si + 4 : si + 2];
                        var di = dstRow + x * 4;
                        rgba[di] = r;
                        rgba[di + 1] = g;
                        rgba[di + 2] = b;
                        rgba[di + 3] = hasTrnsRgb && r == tr && g == tg && b == tb ? (byte)0 : (byte)255;
                    }
                    break;
                }

                case 0: // Grayscale
                {
                    var hasTrnsG = trns is { Length: >= 2 };
                    var tGray = hasTrnsG ? (bitDepth == 16 ? trns![0] : trns![1]) : -1;
                    for (var x = 0; x < width; x++)
                    {
                        byte g;
                        if (bitDepth == 8)
                        {
                            g = currRow[x];
                        }
                        else if (bitDepth == 16)
                        {
                            g = currRow[x * 2];
                        }
                        else
                        {
                            var v = ReadSampleBits(currRow, x, bitDepth);
                            var maxV = (1 << bitDepth) - 1;
                            g = (byte)((v * 255) / maxV);
                        }
                        var di = dstRow + x * 4;
                        rgba[di] = g;
                        rgba[di + 1] = g;
                        rgba[di + 2] = g;
                        rgba[di + 3] = hasTrnsG && g == tGray ? (byte)0 : (byte)255;
                    }
                    break;
                }

                case 4: // Grayscale + Alpha
                    for (var x = 0; x < width; x++)
                    {
                        var si = bitDepth == 16 ? x * 4 : x * 2;
                        var g = currRow[si];
                        var a = currRow[bitDepth == 16 ? si + 2 : si + 1];
                        var di = dstRow + x * 4;
                        rgba[di] = g;
                        rgba[di + 1] = g;
                        rgba[di + 2] = g;
                        rgba[di + 3] = a;
                    }
                    break;

                case 3: // Indexed
                    if (palette is null) return null;
                    for (var x = 0; x < width; x++)
                    {
                        var idx = bitDepth == 8 ? currRow[x] : ReadSampleBits(currRow, x, bitDepth);
                        var pi = idx * 3;
                        var di = dstRow + x * 4;
                        if (pi + 2 < palette.Length)
                        {
                            rgba[di] = palette[pi];
                            rgba[di + 1] = palette[pi + 1];
                            rgba[di + 2] = palette[pi + 2];
                            rgba[di + 3] = trns is not null && idx < trns.Length ? trns[idx] : (byte)255;
                        }
                    }
                    break;
            }

            (prevRow, currRow) = (currRow, prevRow);
        }

        return new RasterImage(rgba, width, height);
    }

    private static int ReadSampleBits(byte[] row, int x, int bitDepth)
    {
        var bitOffset = x * bitDepth;
        var byteIdx = bitOffset >> 3;
        var shift = 8 - bitDepth - (bitOffset & 7);
        var mask = (1 << bitDepth) - 1;
        return (row[byteIdx] >> shift) & mask;
    }

    private static int PaethPredictor(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        if (pb <= pc) return b;
        return c;
    }

    #endregion

    #region BMP Decoder

    private static RasterImage? DecodeBmp(byte[] data)
    {
        if (data.Length < 54)
        {
            return null;
        }

        var pixelOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(10, 4));
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(14, 4));
        if (headerSize < 40 || pixelOffset < 0 || pixelOffset >= data.Length)
        {
            return null;
        }

        var width = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(18, 4));
        var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(22, 4));
        var topDown = rawHeight < 0;
        var height = rawHeight == int.MinValue ? 0 : Math.Abs(rawHeight);
        var bpp = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(28, 2));
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(30, 4));

        if (!IsValidSize(width, height))
        {
            return null;
        }

        // Uncompressed BI_RGB (0) or BI_BITFIELDS (3) for 32-bit
        if ((bpp != 24 && bpp != 32) || (compression != 0 && !(bpp == 32 && compression == 3)))
        {
            return null;
        }

        var srcBytesPerPixel = bpp / 8;
        var srcStride = ((width * srcBytesPerPixel + 3) / 4) * 4;
        if (pixelOffset + (long)srcStride * height > data.Length)
        {
            return null;
        }

        var rgba = new byte[checked(width * height * 4)];
        var anyNonZeroAlpha = false;

        for (var y = 0; y < height; y++)
        {
            var srcY = topDown ? y : height - 1 - y;
            var srcRow = pixelOffset + srcY * srcStride;
            var dstRow = y * width * 4;

            for (var x = 0; x < width; x++)
            {
                var si = srcRow + x * srcBytesPerPixel;
                var di = dstRow + x * 4;
                var b = data[si];
                var g = data[si + 1];
                var r = data[si + 2];
                var a = bpp == 32 ? data[si + 3] : (byte)255;
                if (a != 0) anyNonZeroAlpha = true;
                rgba[di] = r;
                rgba[di + 1] = g;
                rgba[di + 2] = b;
                rgba[di + 3] = a;
            }
        }

        // Many 32-bit BMPs store 0 in the unused alpha byte; treat as fully opaque.
        if (bpp == 32 && !anyNonZeroAlpha)
        {
            for (var i = 3; i < rgba.Length; i += 4)
            {
                rgba[i] = 255;
            }
        }

        return new RasterImage(rgba, width, height);
    }

    #endregion

    #region Baseline JPEG Decoder (SOF0)

    private static readonly byte[] ZigZag =
    [
        0,  1,  5,  6, 14, 15, 27, 28,
        2,  4,  7, 13, 16, 26, 29, 42,
        3,  8, 12, 17, 25, 30, 41, 43,
        9, 11, 18, 24, 31, 40, 44, 53,
        10, 19, 23, 32, 39, 45, 52, 54,
        20, 22, 33, 38, 46, 51, 55, 60,
        21, 34, 37, 47, 50, 56, 59, 61,
        35, 36, 48, 49, 57, 58, 62, 63
    ];

    private sealed class JpegHuffmanTable
    {
        public int[] MinCode { get; } = new int[17];
        public int[] MaxCode { get; } = new int[17];
        public int[] ValPtr { get; } = new int[17];
        public byte[] Values { get; set; } = [];

        public void Build(byte[] counts, byte[] values)
        {
            Values = values;
            var code = 0;
            var k = 0;
            for (var bits = 1; bits <= 16; bits++)
            {
                MinCode[bits] = code;
                ValPtr[bits] = k;
                if (counts[bits - 1] > 0)
                {
                    k += counts[bits - 1];
                    MaxCode[bits] = code + counts[bits - 1] - 1;
                    code += counts[bits - 1];
                }
                else
                {
                    MaxCode[bits] = -1;
                }
                code <<= 1;
            }
        }
    }

    private sealed class JpegComponent
    {
        public byte Id { get; init; }
        public int H { get; init; }
        public int V { get; init; }
        public int QtId { get; init; }
        public int DcTableId { get; set; }
        public int AcTableId { get; set; }
        public int DcPred { get; set; }
    }

    private sealed class JpegBitReader
    {
        private readonly byte[] _data;
        private int _pos;
        private uint _bitBuf;
        private int _bitCount;
        public int RestartMarker { get; private set; }

        public JpegBitReader(byte[] data, int startPos)
        {
            _data = data;
            _pos = startPos;
        }

        public bool AtEnd => _pos >= _data.Length && _bitCount <= 0;

        public void AlignToByteAndConsumeRestart()
        {
            _bitBuf = 0;
            _bitCount = 0;
            RestartMarker = 0;
            if (_pos + 1 < _data.Length && _data[_pos] == 0xFF && _data[_pos + 1] >= 0xD0 && _data[_pos + 1] <= 0xD7)
            {
                _pos += 2;
            }
        }

        private void FillBits(int needed)
        {
            while (_bitCount < needed && _pos < _data.Length)
            {
                var b = _data[_pos++];
                if (b == 0xFF)
                {
                    if (_pos >= _data.Length)
                    {
                        break;
                    }
                    var next = _data[_pos];
                    if (next == 0x00)
                    {
                        _pos++; // stuffed 0xFF
                    }
                    else if (next >= 0xD0 && next <= 0xD7)
                    {
                        // Restart marker; rewind so caller handles boundary
                        _pos--;
                        RestartMarker = next;
                        break;
                    }
                    else if (next == 0xFF)
                    {
                        continue; // fill byte
                    }
                    else
                    {
                        // EOI or other marker
                        _pos = _data.Length;
                        break;
                    }
                }

                _bitBuf = (_bitBuf << 8) | b;
                _bitCount += 8;
            }
        }

        public int ReadBits(int count)
        {
            if (count == 0) return 0;
            FillBits(count);
            if (_bitCount < count)
            {
                var avail = _bitCount;
                var val = (int)((_bitBuf << (count - avail)) & ((1u << count) - 1u));
                _bitCount = 0;
                _bitBuf = 0;
                return val;
            }

            _bitCount -= count;
            return (int)((_bitBuf >> _bitCount) & ((1u << count) - 1u));
        }

        public int DecodeHuffman(JpegHuffmanTable table)
        {
            var code = 0;
            for (var len = 1; len <= 16; len++)
            {
                code = (code << 1) | ReadBits(1);
                var max = table.MaxCode[len];
                if (max >= 0 && code <= max)
                {
                    var idx = table.ValPtr[len] + (code - table.MinCode[len]);
                    if ((uint)idx < (uint)table.Values.Length)
                    {
                        return table.Values[idx];
                    }
                    return 0;
                }
            }
            return 0;
        }
    }

    private static readonly float[] CosTable = BuildCosTable();

    private static float[] BuildCosTable()
    {
        var table = new float[64];
        for (var u = 0; u < 8; u++)
        {
            for (var x = 0; x < 8; x++)
            {
                table[u * 8 + x] = MathF.Cos(((2 * x + 1) * u * MathF.PI) / 16f);
            }
        }
        return table;
    }

    private static RasterImage? DecodeJpeg(byte[] data)
    {
        var dqt = new int[4][];
        var huffDc = new JpegHuffmanTable[4];
        var huffAc = new JpegHuffmanTable[4];
        JpegComponent[]? components = null;
        int width = 0, height = 0;
        int restartInterval = 0;
        var pos = 2;

        while (pos + 2 <= data.Length)
        {
            if (data[pos] != 0xFF)
            {
                pos++;
                continue;
            }

            while (pos < data.Length && data[pos] == 0xFF)
            {
                pos++;
            }

            if (pos >= data.Length) break;
            var marker = data[pos++];

            if (marker == 0xD9) break; // EOI
            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;

            if (pos + 2 > data.Length) break;
            var segLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
            if (segLen < 2 || pos + segLen > data.Length) break;
            var segStart = pos + 2;
            var segEnd = pos + segLen;

            switch (marker)
            {
                case 0xDB: // DQT
                {
                    var p = segStart;
                    while (p < segEnd)
                    {
                        var pqTq = data[p++];
                        var prec = pqTq >> 4;
                        var id = pqTq & 0x0F;
                        if (id > 3) break;
                        var table = new int[64];
                        for (var i = 0; i < 64 && p < segEnd; i++)
                        {
                            if (prec == 0)
                            {
                                table[i] = data[p++];
                            }
                            else
                            {
                                table[i] = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
                                p += 2;
                            }
                        }
                        dqt[id] = table;
                    }
                    break;
                }

                case 0xC0: // SOF0 Baseline DCT
                {
                    var precision = data[segStart];
                    if (precision != 8) return null;
                    height = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(segStart + 1, 2));
                    width = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(segStart + 3, 2));
                    var numComp = data[segStart + 5];
                    if (!IsValidSize(width, height) || (numComp != 1 && numComp != 3)) return null;

                    components = new JpegComponent[numComp];
                    for (var i = 0; i < numComp; i++)
                    {
                        var cp = segStart + 6 + i * 3;
                        components[i] = new JpegComponent
                        {
                            Id = data[cp],
                            H = data[cp + 1] >> 4,
                            V = data[cp + 1] & 0x0F,
                            QtId = data[cp + 2]
                        };
                    }
                    break;
                }

                case 0xC2: // Progressive JPEG (not supported)
                    return null;

                case 0xC4: // DHT
                {
                    var p = segStart;
                    while (p + 17 <= segEnd)
                    {
                        var tcTh = data[p++];
                        var tc = tcTh >> 4;
                        var th = tcTh & 0x0F;
                        if (th > 3) break;
                        var counts = new byte[16];
                        var total = 0;
                        for (var i = 0; i < 16; i++)
                        {
                            counts[i] = data[p++];
                            total += counts[i];
                        }
                        if (p + total > segEnd) break;
                        var values = data.AsSpan(p, total).ToArray();
                        p += total;
                        var table = new JpegHuffmanTable();
                        table.Build(counts, values);
                        if (tc == 0) huffDc[th] = table;
                        else huffAc[th] = table;
                    }
                    break;
                }

                case 0xDD: // DRI
                    restartInterval = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(segStart, 2));
                    break;

                case 0xDA: // SOS
                {
                    if (components is null) return null;
                    var numScanComp = data[segStart];
                    for (var i = 0; i < numScanComp; i++)
                    {
                        var cid = data[segStart + 1 + i * 2];
                        var tdTa = data[segStart + 2 + i * 2];
                        foreach (var comp in components)
                        {
                            if (comp.Id == cid)
                            {
                                comp.DcTableId = tdTa >> 4;
                                comp.AcTableId = tdTa & 0x0F;
                            }
                        }
                    }

                    return DecodeJpegScan(data, segEnd, width, height, components, dqt, huffDc, huffAc, restartInterval);
                }
            }

            pos = segEnd;
        }

        return null;
    }

    private static RasterImage? DecodeJpegScan(
        byte[] data,
        int scanStart,
        int width,
        int height,
        JpegComponent[] components,
        int[][] dqt,
        JpegHuffmanTable[] huffDc,
        JpegHuffmanTable[] huffAc,
        int restartInterval)
    {
        var maxH = 1;
        var maxV = 1;
        foreach (var c in components)
        {
            if (c.H <= 0 || c.V <= 0 || c.H > 2 || c.V > 2) return null;
            if (dqt[c.QtId] is null || huffDc[c.DcTableId] is null || huffAc[c.AcTableId] is null) return null;
            if (c.H > maxH) maxH = c.H;
            if (c.V > maxV) maxV = c.V;
        }

        var mcuWidth = maxH * 8;
        var mcuHeight = maxV * 8;
        var mcusX = (width + mcuWidth - 1) / mcuWidth;
        var mcusY = (height + mcuHeight - 1) / mcuHeight;

        var rgba = new byte[checked(width * height * 4)];
        var reader = new JpegBitReader(data, scanStart);
        var coeffs = new float[64];
        var block = new float[64];
        var temp = new float[64];

        // Per-component MCU pixel buffers (up to 16x16 per component)
        var compBufs = new byte[components.Length][];
        for (var ci = 0; ci < components.Length; ci++)
        {
            compBufs[ci] = new byte[components[ci].H * 8 * components[ci].V * 8];
        }

        var mcuCount = 0;
        for (var my = 0; my < mcusY; my++)
        {
            for (var mx = 0; mx < mcusX; mx++)
            {
                if (restartInterval > 0 && mcuCount > 0 && mcuCount % restartInterval == 0)
                {
                    reader.AlignToByteAndConsumeRestart();
                    foreach (var comp in components)
                    {
                        comp.DcPred = 0;
                    }
                }

                // Decode each component's blocks in this MCU
                for (var ci = 0; ci < components.Length; ci++)
                {
                    var comp = components[ci];
                    var qt = dqt[comp.QtId];
                    var dcTbl = huffDc[comp.DcTableId];
                    var acTbl = huffAc[comp.AcTableId];
                    var bufStride = comp.H * 8;
                    var compBuf = compBufs[ci];

                    for (var by = 0; by < comp.V; by++)
                    {
                        for (var bx = 0; bx < comp.H; bx++)
                        {
                            Array.Clear(coeffs, 0, 64);

                            // DC coefficient
                            var s = reader.DecodeHuffman(dcTbl);
                            var diff = ReceiveExtend(reader, s);
                            comp.DcPred += diff;
                            coeffs[0] = comp.DcPred * qt[0];

                            // AC coefficients
                            var k = 1;
                            while (k < 64)
                            {
                                var rs = reader.DecodeHuffman(acTbl);
                                var r = rs >> 4;
                                var size = rs & 0x0F;
                                if (size == 0)
                                {
                                    if (r == 15)
                                    {
                                        k += 16; // ZRL
                                        continue;
                                    }
                                    break; // EOB
                                }

                                k += r;
                                if (k >= 64) break;
                                var acVal = ReceiveExtend(reader, size);
                                var natIdx = ZigZag[k];
                                coeffs[natIdx] = acVal * qt[k];
                                k++;
                            }

                            // 2D 8x8 IDCT
                            Idct8x8(coeffs, block, temp);

                            var dstX0 = bx * 8;
                            var dstY0 = by * 8;
                            for (var py = 0; py < 8; py++)
                            {
                                var rowBase = (dstY0 + py) * bufStride + dstX0;
                                for (var px = 0; px < 8; px++)
                                {
                                    var v = block[py * 8 + px] + 128f;
                                    compBuf[rowBase + px] = (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
                                }
                            }
                        }
                    }
                }

                // Write MCU pixels to RGBA framebuffer (upsampling chroma as needed)
                var baseX = mx * mcuWidth;
                var baseY = my * mcuHeight;
                var maxY = Math.Min(mcuHeight, height - baseY);
                var maxX = Math.Min(mcuWidth, width - baseX);

                for (var py = 0; py < maxY; py++)
                {
                    var dstRow = (baseY + py) * width * 4;
                    for (var px = 0; px < maxX; px++)
                    {
                        var di = dstRow + (baseX + px) * 4;
                        if (components.Length == 1)
                        {
                            var yVal = compBufs[0][py * (components[0].H * 8) + px];
                            rgba[di] = yVal;
                            rgba[di + 1] = yVal;
                            rgba[di + 2] = yVal;
                            rgba[di + 3] = 255;
                        }
                        else
                        {
                            var c0 = components[0];
                            var c1 = components[1];
                            var c2 = components[2];
                            var yVal = compBufs[0][(py * c0.V / maxV) * (c0.H * 8) + (px * c0.H / maxH)];
                            var cb = compBufs[1][(py * c1.V / maxV) * (c1.H * 8) + (px * c1.H / maxH)] - 128f;
                            var cr = compBufs[2][(py * c2.V / maxV) * (c2.H * 8) + (px * c2.H / maxH)] - 128f;

                            var r = yVal + 1.402f * cr;
                            var g = yVal - 0.344136f * cb - 0.714136f * cr;
                            var b = yVal + 1.772f * cb;

                            rgba[di] = (byte)Math.Clamp((int)MathF.Round(r), 0, 255);
                            rgba[di + 1] = (byte)Math.Clamp((int)MathF.Round(g), 0, 255);
                            rgba[di + 2] = (byte)Math.Clamp((int)MathF.Round(b), 0, 255);
                            rgba[di + 3] = 255;
                        }
                    }
                }

                mcuCount++;
            }
        }

        return new RasterImage(rgba, width, height);
    }

    private static int ReceiveExtend(JpegBitReader reader, int size)
    {
        if (size == 0) return 0;
        var v = reader.ReadBits(size);
        var vt = 1 << (size - 1);
        return v < vt ? v + ((-1 << size) + 1) : v;
    }

    private static void Idct8x8(float[] input, float[] output, float[] temp)
    {
        const float invSqrt2 = 0.70710678f;

        // 1D IDCT across rows
        for (var y = 0; y < 8; y++)
        {
            var row = y * 8;
            for (var x = 0; x < 8; x++)
            {
                var sum = 0f;
                for (var u = 0; u < 8; u++)
                {
                    var cu = u == 0 ? invSqrt2 : 1f;
                    sum += cu * input[row + u] * CosTable[u * 8 + x];
                }
                temp[row + x] = sum * 0.5f;
            }
        }

        // 1D IDCT across columns
        for (var x = 0; x < 8; x++)
        {
            for (var y = 0; y < 8; y++)
            {
                var sum = 0f;
                for (var v = 0; v < 8; v++)
                {
                    var cv = v == 0 ? invSqrt2 : 1f;
                    sum += cv * temp[v * 8 + x] * CosTable[v * 8 + y];
                }
                output[y * 8 + x] = sum * 0.5f;
            }
        }
    }

    #endregion

    #region Basic SVG Decoder

    private static bool LooksLikeSvg(byte[] bytes, string? contentType)
    {
        if (!string.IsNullOrEmpty(contentType) && contentType.Contains("svg", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var len = Math.Min(bytes.Length, 512);
        var head = Encoding.UTF8.GetString(bytes, 0, len);
        return head.Contains("<svg", StringComparison.OrdinalIgnoreCase);
    }

    private static RasterImage? DecodeSvg(byte[] bytes)
    {
        var xml = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        var doc = XDocument.Parse(xml, LoadOptions.None);
        var root = doc.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "svg", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        float vbX = 0f, vbY = 0f, vbW = 0f, vbH = 0f;
        var hasViewBox = false;
        var viewBoxAttr = root.Attribute("viewBox")?.Value;
        if (!string.IsNullOrWhiteSpace(viewBoxAttr))
        {
            var parts = viewBoxAttr.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 4 &&
                TryParseFloat(parts[0], out vbX) &&
                TryParseFloat(parts[1], out vbY) &&
                TryParseFloat(parts[2], out vbW) &&
                TryParseFloat(parts[3], out vbH) &&
                vbW > 0f && vbH > 0f)
            {
                hasViewBox = true;
            }
        }

        var hasW = TryParseSvgLength(root.Attribute("width")?.Value, out var wAttr);
        var hasH = TryParseSvgLength(root.Attribute("height")?.Value, out var hAttr);

        var imgW = (int)MathF.Ceiling(hasW ? wAttr : (hasViewBox ? vbW : 150f));
        var imgH = (int)MathF.Ceiling(hasH ? hAttr : (hasViewBox ? vbH : 150f));
        if (!IsValidSize(imgW, imgH))
        {
            imgW = Math.Clamp(imgW, 1, 1024);
            imgH = Math.Clamp(imgH, 1, 1024);
        }

        var scaleX = hasViewBox ? imgW / vbW : 1f;
        var scaleY = hasViewBox ? imgH / vbH : 1f;
        var rgba = new byte[checked(imgW * imgH * 4)];

        RenderSvgElement(root, rgba, imgW, imgH, vbX, vbY, scaleX, scaleY,
            RgbaColor.Black, RgbaColor.Transparent, 1f, 1f);

        return new RasterImage(rgba, imgW, imgH);
    }

    private static void RenderSvgElement(
        XElement el,
        byte[] rgba,
        int imgW,
        int imgH,
        float vbX,
        float vbY,
        float scaleX,
        float scaleY,
        RgbaColor inheritedFill,
        RgbaColor inheritedStroke,
        float inheritedStrokeW,
        float inheritedOpacity)
    {
        var fill = ParseSvgColor(el.Attribute("fill")?.Value, inheritedFill);
        var stroke = ParseSvgColor(el.Attribute("stroke")?.Value, inheritedStroke);
        var strokeW = TryParseSvgLength(el.Attribute("stroke-width")?.Value, out var sw) ? sw : inheritedStrokeW;
        var opacity = TryParseFloat(el.Attribute("opacity")?.Value, out var op) ? inheritedOpacity * Math.Clamp(op, 0f, 1f) : inheritedOpacity;

        // Apply simple inline style attribute if present
        var styleAttr = el.Attribute("style")?.Value;
        if (!string.IsNullOrWhiteSpace(styleAttr))
        {
            foreach (var decl in styleAttr.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var colon = decl.IndexOf(':');
                if (colon <= 0) continue;
                var prop = decl[..colon].Trim().ToLowerInvariant();
                var val = decl[(colon + 1)..].Trim();
                switch (prop)
                {
                    case "fill": fill = ParseSvgColor(val, fill); break;
                    case "stroke": stroke = ParseSvgColor(val, stroke); break;
                    case "stroke-width":
                        if (TryParseSvgLength(val, out var ssw)) strokeW = ssw;
                        break;
                    case "opacity":
                        if (TryParseFloat(val, out var sop)) opacity = inheritedOpacity * Math.Clamp(sop, 0f, 1f);
                        break;
                }
            }
        }

        var fillColor = ScaleAlpha(fill, opacity);
        var strokeColor = ScaleAlpha(stroke, opacity);
        var scaledStrokeW = strokeW * (scaleX + scaleY) * 0.5f;

        switch (el.Name.LocalName.ToLowerInvariant())
        {
            case "svg":
            case "g":
                foreach (var child in el.Elements())
                {
                    RenderSvgElement(child, rgba, imgW, imgH, vbX, vbY, scaleX, scaleY, fill, stroke, strokeW, opacity);
                }
                break;

            case "rect":
            {
                var x = (GetFloatAttr(el, "x") - vbX) * scaleX;
                var y = (GetFloatAttr(el, "y") - vbY) * scaleY;
                var w = GetFloatAttr(el, "width") * scaleX;
                var h = GetFloatAttr(el, "height") * scaleY;
                var rx = GetFloatAttr(el, "rx") * scaleX;
                if (w > 0f && h > 0f)
                {
                    if (fillColor.A > 0) FillSvgRect(rgba, imgW, imgH, x, y, w, h, rx, fillColor);
                    if (strokeColor.A > 0 && scaledStrokeW > 0f) StrokeSvgRect(rgba, imgW, imgH, x, y, w, h, scaledStrokeW, strokeColor);
                }
                break;
            }

            case "circle":
            {
                var cx = (GetFloatAttr(el, "cx") - vbX) * scaleX;
                var cy = (GetFloatAttr(el, "cy") - vbY) * scaleY;
                var rx = GetFloatAttr(el, "r") * scaleX;
                var ry = GetFloatAttr(el, "r") * scaleY;
                if (rx > 0f && ry > 0f)
                {
                    DrawSvgEllipse(rgba, imgW, imgH, cx, cy, rx, ry, fillColor, strokeColor, scaledStrokeW);
                }
                break;
            }

            case "ellipse":
            {
                var cx = (GetFloatAttr(el, "cx") - vbX) * scaleX;
                var cy = (GetFloatAttr(el, "cy") - vbY) * scaleY;
                var rx = GetFloatAttr(el, "rx") * scaleX;
                var ry = GetFloatAttr(el, "ry") * scaleY;
                if (rx > 0f && ry > 0f)
                {
                    DrawSvgEllipse(rgba, imgW, imgH, cx, cy, rx, ry, fillColor, strokeColor, scaledStrokeW);
                }
                break;
            }

            case "line":
            {
                var x1 = (GetFloatAttr(el, "x1") - vbX) * scaleX;
                var y1 = (GetFloatAttr(el, "y1") - vbY) * scaleY;
                var x2 = (GetFloatAttr(el, "x2") - vbX) * scaleX;
                var y2 = (GetFloatAttr(el, "y2") - vbY) * scaleY;
                if (strokeColor.A > 0 && scaledStrokeW > 0f)
                {
                    DrawSvgLine(rgba, imgW, imgH, x1, y1, x2, y2, scaledStrokeW, strokeColor);
                }
                break;
            }

            case "polygon":
            case "polyline":
            {
                var pts = ParseSvgPoints(el.Attribute("points")?.Value, vbX, vbY, scaleX, scaleY);
                if (pts.Count >= 2)
                {
                    var isPolygon = string.Equals(el.Name.LocalName, "polygon", StringComparison.OrdinalIgnoreCase);
                    if (isPolygon && pts.Count >= 3 && fillColor.A > 0)
                    {
                        FillSvgPolygon(rgba, imgW, imgH, pts, fillColor);
                    }
                    if (strokeColor.A > 0 && scaledStrokeW > 0f)
                    {
                        var count = isPolygon ? pts.Count : pts.Count - 1;
                        for (var i = 0; i < count; i++)
                        {
                            var a = pts[i];
                            var b = pts[(i + 1) % pts.Count];
                            DrawSvgLine(rgba, imgW, imgH, a.X, a.Y, b.X, b.Y, scaledStrokeW, strokeColor);
                        }
                    }
                }
                break;
            }
        }
    }

    private static void BlendPixel(byte[] rgba, int imgW, int imgH, int x, int y, RgbaColor c)
    {
        if ((uint)x >= (uint)imgW || (uint)y >= (uint)imgH || c.A == 0) return;
        var idx = (y * imgW + x) * 4;
        if (c.A == 255)
        {
            rgba[idx] = c.R;
            rgba[idx + 1] = c.G;
            rgba[idx + 2] = c.B;
            rgba[idx + 3] = 255;
            return;
        }
        var srcA = c.A / 255f;
        var dstA = rgba[idx + 3] / 255f;
        var outA = srcA + dstA * (1f - srcA);
        if (outA <= 0.0001f) return;
        var inv = 1f / outA;
        rgba[idx] = (byte)Math.Clamp((c.R * srcA + rgba[idx] * dstA * (1f - srcA)) * inv, 0f, 255f);
        rgba[idx + 1] = (byte)Math.Clamp((c.G * srcA + rgba[idx + 1] * dstA * (1f - srcA)) * inv, 0f, 255f);
        rgba[idx + 2] = (byte)Math.Clamp((c.B * srcA + rgba[idx + 2] * dstA * (1f - srcA)) * inv, 0f, 255f);
        rgba[idx + 3] = (byte)Math.Clamp(outA * 255f, 0f, 255f);
    }

    private static void FillSvgRect(byte[] rgba, int imgW, int imgH, float x, float y, float w, float h, float rx, RgbaColor c)
    {
        var x0 = Math.Max(0, (int)MathF.Floor(x));
        var y0 = Math.Max(0, (int)MathF.Floor(y));
        var x1 = Math.Min(imgW, (int)MathF.Ceiling(x + w));
        var y1 = Math.Min(imgH, (int)MathF.Ceiling(y + h));
        var r = Math.Min(rx, Math.Min(w, h) * 0.5f);
        var cx = x + w * 0.5f;
        var cy = y + h * 0.5f;

        for (var py = y0; py < y1; py++)
        {
            for (var px = x0; px < x1; px++)
            {
                if (r > 0.5f)
                {
                    var qx = MathF.Abs(px + 0.5f - cx) - (w * 0.5f - r);
                    var qy = MathF.Abs(py + 0.5f - cy) - (h * 0.5f - r);
                    var d = MathF.Sqrt(MathF.Max(qx, 0f) * MathF.Max(qx, 0f) + MathF.Max(qy, 0f) * MathF.Max(qy, 0f))
                            + MathF.Min(MathF.Max(qx, qy), 0f) - r;
                    if (d > 0.5f) continue;
                    var cov = Math.Clamp(0.5f - d, 0f, 1f);
                    BlendPixel(rgba, imgW, imgH, px, py, ScaleAlpha(c, cov));
                }
                else
                {
                    BlendPixel(rgba, imgW, imgH, px, py, c);
                }
            }
        }
    }

    private static void StrokeSvgRect(byte[] rgba, int imgW, int imgH, float x, float y, float w, float h, float sw, RgbaColor c)
    {
        DrawSvgLine(rgba, imgW, imgH, x, y, x + w, y, sw, c);
        DrawSvgLine(rgba, imgW, imgH, x + w, y, x + w, y + h, sw, c);
        DrawSvgLine(rgba, imgW, imgH, x + w, y + h, x, y + h, sw, c);
        DrawSvgLine(rgba, imgW, imgH, x, y + h, x, y, sw, c);
    }

    private static void DrawSvgEllipse(byte[] rgba, int imgW, int imgH, float cx, float cy, float rx, float ry, RgbaColor fill, RgbaColor stroke, float sw)
    {
        var pad = sw * 0.5f + 1.5f;
        var x0 = Math.Max(0, (int)MathF.Floor(cx - rx - pad));
        var y0 = Math.Max(0, (int)MathF.Floor(cy - ry - pad));
        var x1 = Math.Min(imgW, (int)MathF.Ceiling(cx + rx + pad));
        var y1 = Math.Min(imgH, (int)MathF.Ceiling(cy + ry + pad));
        var rAvg = (rx + ry) * 0.5f;

        for (var py = y0; py < y1; py++)
        {
            for (var px = x0; px < x1; px++)
            {
                var nx = (px + 0.5f - cx) / rx;
                var ny = (py + 0.5f - cy) / ry;
                var dist = (MathF.Sqrt(nx * nx + ny * ny) - 1f) * rAvg;

                if (fill.A > 0 && dist < 0.5f)
                {
                    var cov = Math.Clamp(0.5f - dist, 0f, 1f);
                    BlendPixel(rgba, imgW, imgH, px, py, ScaleAlpha(fill, cov));
                }
                if (stroke.A > 0 && sw > 0f)
                {
                    var sd = MathF.Abs(dist) - sw * 0.5f;
                    if (sd < 0.5f)
                    {
                        var cov = Math.Clamp(0.5f - sd, 0f, 1f);
                        BlendPixel(rgba, imgW, imgH, px, py, ScaleAlpha(stroke, cov));
                    }
                }
            }
        }
    }

    private static void DrawSvgLine(byte[] rgba, int imgW, int imgH, float x1, float y1, float x2, float y2, float sw, RgbaColor c)
    {
        var half = Math.Max(0.5f, sw * 0.5f);
        var x0 = Math.Max(0, (int)MathF.Floor(Math.Min(x1, x2) - half - 1f));
        var y0 = Math.Max(0, (int)MathF.Floor(Math.Min(y1, y2) - half - 1f));
        var xe = Math.Min(imgW, (int)MathF.Ceiling(Math.Max(x1, x2) + half + 1f));
        var ye = Math.Min(imgH, (int)MathF.Ceiling(Math.Max(y1, y2) + half + 1f));

        var dx = x2 - x1;
        var dy = y2 - y1;
        var lenSq = dx * dx + dy * dy;

        for (var py = y0; py < ye; py++)
        {
            for (var px = x0; px < xe; px++)
            {
                var pxf = px + 0.5f;
                var pyf = py + 0.5f;
                float t = lenSq > 0.0001f ? Math.Clamp(((pxf - x1) * dx + (pyf - y1) * dy) / lenSq, 0f, 1f) : 0f;
                var cx = x1 + t * dx;
                var cy = y1 + t * dy;
                var d = MathF.Sqrt((pxf - cx) * (pxf - cx) + (pyf - cy) * (pyf - cy)) - half;
                if (d < 0.5f)
                {
                    var cov = Math.Clamp(0.5f - d, 0f, 1f);
                    BlendPixel(rgba, imgW, imgH, px, py, ScaleAlpha(c, cov));
                }
            }
        }
    }

    private static void FillSvgPolygon(byte[] rgba, int imgW, int imgH, List<(float X, float Y)> pts, RgbaColor c)
    {
        var minY = float.MaxValue;
        var maxY = float.MinValue;
        foreach (var p in pts)
        {
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }

        var y0 = Math.Max(0, (int)MathF.Floor(minY));
        var y1 = Math.Min(imgH, (int)MathF.Ceiling(maxY));
        var xs = new List<float>(pts.Count);

        for (var y = y0; y < y1; y++)
        {
            var scanY = y + 0.5f;
            xs.Clear();
            for (var i = 0; i < pts.Count; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % pts.Count];
                if ((a.Y <= scanY && b.Y > scanY) || (b.Y <= scanY && a.Y > scanY))
                {
                    var t = (scanY - a.Y) / (b.Y - a.Y);
                    xs.Add(a.X + t * (b.X - a.X));
                }
            }
            xs.Sort();
            for (var i = 0; i + 1 < xs.Count; i += 2)
            {
                var xStart = Math.Max(0, (int)MathF.Ceiling(xs[i]));
                var xEnd = Math.Min(imgW, (int)MathF.Floor(xs[i + 1]) + 1);
                for (var x = xStart; x < xEnd; x++)
                {
                    BlendPixel(rgba, imgW, imgH, x, y, c);
                }
            }
        }
    }

    private static List<(float X, float Y)> ParseSvgPoints(string? raw, float vbX, float vbY, float scaleX, float scaleY)
    {
        var list = new List<(float X, float Y)>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        var tokens = raw.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < tokens.Length; i += 2)
        {
            if (TryParseFloat(tokens[i], out var x) && TryParseFloat(tokens[i + 1], out var y))
            {
                list.Add(((x - vbX) * scaleX, (y - vbY) * scaleY));
            }
        }
        return list;
    }

    private static RgbaColor ParseSvgColor(string? raw, RgbaColor fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase)) return RgbaColor.Transparent;
        return RgbaColor.TryParse(trimmed, out var c) ? c : fallback;
    }

    private static RgbaColor ScaleAlpha(RgbaColor c, float factor) =>
        factor >= 0.999f
            ? c
            : new RgbaColor(c.R, c.G, c.B, (byte)Math.Clamp(MathF.Round(c.A * factor), 0f, 255f));

    private static float GetFloatAttr(XElement el, string name) =>
        TryParseSvgLength(el.Attribute(name)?.Value, out var v) ? v : 0f;

    private static bool TryParseSvgLength(string? raw, out float value)
    {
        value = 0f;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.EndsWith("px", StringComparison.OrdinalIgnoreCase)) s = s[..^2].Trim();
        return TryParseFloat(s, out value);
    }

    private static bool TryParseFloat(string? raw, out float value) =>
        float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    #endregion
}
