using System.Collections.Concurrent;
using System.Text;

namespace DotBrowser.Core.Rendering;

/// <summary>
/// Cached alpha-mask glyph rasterized at a specific pixel size.
/// OffsetX/OffsetY are relative to (penX, baselineY).
/// </summary>
public readonly record struct RasterizedGlyph(
    byte[] Alpha,
    int Width,
    int Height,
    int OffsetX,
    int OffsetY,
    float AdvanceX);

/// <summary>
/// Pure-C#, zero-dependency, NativeAOT-safe TrueType (.ttf) outline parser and
/// anti-aliased scanline rasterizer (8x vertical supersampling + exact horizontal coverage,
/// non-zero winding rule).
/// </summary>
public sealed class TrueTypeFont
{
    private const int SubScanlines = 8;
    private const float FlattenTolerance = 0.15f;
    private const int MaxFlattenDepth = 8;
    private const int MaxCompoundDepth = 8;

    private readonly byte[] _data;
    private readonly int _glyfOffset;
    private readonly int _glyfLength;
    private readonly int _locaOffset;
    private readonly bool _indexToLocLong;
    private readonly ushort _unitsPerEm;
    private readonly short _ascender;
    private readonly short _descender;
    private readonly short _lineGap;
    private readonly ushort _numGlyphs;
    private readonly ushort[] _advanceWidths;
    private readonly CmapTable _cmap;
    private readonly Dictionary<ulong, short>? _kernPairs;
    private readonly ConcurrentDictionary<(int GlyphId, int SizeQuarterPx), RasterizedGlyph> _glyphCache = new();
    private readonly ConcurrentDictionary<int, GlyphContour[]?> _outlineCache = new();

    public string Name { get; }
    public int UnitsPerEm => _unitsPerEm;
    public int NumGlyphs => _numGlyphs;

    private TrueTypeFont(
        string name,
        byte[] data,
        int glyfOffset,
        int glyfLength,
        int locaOffset,
        bool indexToLocLong,
        ushort unitsPerEm,
        short ascender,
        short descender,
        short lineGap,
        ushort numGlyphs,
        ushort[] advanceWidths,
        CmapTable cmap,
        Dictionary<ulong, short>? kernPairs)
    {
        Name = name;
        _data = data;
        _glyfOffset = glyfOffset;
        _glyfLength = glyfLength;
        _locaOffset = locaOffset;
        _indexToLocLong = indexToLocLong;
        _unitsPerEm = unitsPerEm;
        _ascender = ascender;
        _descender = descender;
        _lineGap = lineGap;
        _numGlyphs = numGlyphs;
        _advanceWidths = advanceWidths;
        _cmap = cmap;
        _kernPairs = kernPairs;
    }

    public static TrueTypeFont? TryLoadFromFile(string path, string? name = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            return TryLoad(bytes, name ?? Path.GetFileNameWithoutExtension(path));
        }
        catch
        {
            return null;
        }
    }

    public static TrueTypeFont? TryLoad(byte[] data, string name = "font")
    {
        if (data is null || data.Length < 12)
        {
            return null;
        }

        try
        {
            var sfntVersion = ReadU32(data, 0);
            // Accept standard TrueType (0x00010000 or 'true'). Reject CFF/OTF ('OTTO') and TTC collections ('ttcf').
            if (sfntVersion != 0x00010000u && sfntVersion != 0x74727565u)
            {
                return null;
            }

            var numTables = ReadU16(data, 4);
            if (12 + numTables * 16 > data.Length)
            {
                return null;
            }

            int headOff = -1, headLen = 0;
            int maxpOff = -1, maxpLen = 0;
            int hheaOff = -1, hheaLen = 0;
            int hmtxOff = -1, hmtxLen = 0;
            int cmapOff = -1, cmapLen = 0;
            int locaOff = -1, locaLen = 0;
            int glyfOff = -1, glyfLen = 0;
            int kernOff = -1, kernLen = 0;

            for (var i = 0; i < numTables; i++)
            {
                var entry = 12 + i * 16;
                var tag = ReadU32(data, entry);
                var offset = (int)ReadU32(data, entry + 8);
                var length = (int)ReadU32(data, entry + 12);
                if (offset < 0 || length < 0 || offset + length > data.Length)
                {
                    continue;
                }

                switch (tag)
                {
                    case 0x68656164u: headOff = offset; headLen = length; break; // 'head'
                    case 0x6D617870u: maxpOff = offset; maxpLen = length; break; // 'maxp'
                    case 0x68686561u: hheaOff = offset; hheaLen = length; break; // 'hhea'
                    case 0x686D7478u: hmtxOff = offset; hmtxLen = length; break; // 'hmtx'
                    case 0x636D6170u: cmapOff = offset; cmapLen = length; break; // 'cmap'
                    case 0x6C6F6361u: locaOff = offset; locaLen = length; break; // 'loca'
                    case 0x676C7966u: glyfOff = offset; glyfLen = length; break; // 'glyf'
                    case 0x6B65726Eu: kernOff = offset; kernLen = length; break; // 'kern'
                }
            }

            if (headOff < 0 || headLen < 54 ||
                maxpOff < 0 || maxpLen < 6 ||
                hheaOff < 0 || hheaLen < 36 ||
                hmtxOff < 0 || cmapOff < 0 || locaOff < 0 || glyfOff < 0)
            {
                return null;
            }

            var unitsPerEm = ReadU16(data, headOff + 18);
            if (unitsPerEm == 0)
            {
                return null;
            }

            var indexToLocFormat = ReadI16(data, headOff + 50);
            var indexToLocLong = indexToLocFormat != 0;

            var numGlyphs = ReadU16(data, maxpOff + 4);
            if (numGlyphs == 0)
            {
                return null;
            }

            var expectedLocaBytes = (numGlyphs + 1) * (indexToLocLong ? 4 : 2);
            if (locaLen < expectedLocaBytes)
            {
                return null;
            }

            var ascender = ReadI16(data, hheaOff + 4);
            var descender = ReadI16(data, hheaOff + 6);
            var lineGap = ReadI16(data, hheaOff + 8);
            var numHMetrics = ReadU16(data, hheaOff + 34);
            if (numHMetrics == 0 || numHMetrics > numGlyphs)
            {
                numHMetrics = (ushort)Math.Clamp(hmtxLen / 4, 1, numGlyphs);
            }

            var advanceWidths = new ushort[numGlyphs];
            ushort lastAdvance = 0;
            for (var i = 0; i < numGlyphs; i++)
            {
                if (i < numHMetrics && (i * 4 + 2) <= hmtxLen)
                {
                    lastAdvance = ReadU16(data, hmtxOff + i * 4);
                }
                advanceWidths[i] = lastAdvance;
            }

            var cmap = ParseCmap(data, cmapOff, cmapLen);
            if (cmap is null)
            {
                return null;
            }

            var kernPairs = kernOff >= 0 && kernLen >= 4 ? ParseKern(data, kernOff, kernLen) : null;

            return new TrueTypeFont(
                name,
                data,
                glyfOff,
                glyfLen,
                locaOff,
                indexToLocLong,
                unitsPerEm,
                ascender,
                descender,
                lineGap,
                numGlyphs,
                advanceWidths,
                cmap,
                kernPairs);
        }
        catch
        {
            return null;
        }
    }

    public int GetGlyphId(int codePoint) => _cmap.Map(codePoint);

    public float GetAscender(float fontSize) => _ascender * (ClampFontSize(fontSize) / _unitsPerEm);

    public float GetDescender(float fontSize) => _descender * (ClampFontSize(fontSize) / _unitsPerEm);

    public float GetLineHeight(float fontSize, float lineHeightMultiplier = 1.25f)
    {
        var size = ClampFontSize(fontSize);
        var metricHeight = (_ascender - _descender + _lineGap) * (size / _unitsPerEm);
        var mult = lineHeightMultiplier <= 0f ? 1.25f : lineHeightMultiplier;
        return MathF.Ceiling(Math.Max(metricHeight, size * mult));
    }

    public float GetAdvanceWidth(int glyphId, float fontSize)
    {
        if ((uint)glyphId >= _advanceWidths.Length)
        {
            glyphId = 0;
        }
        return _advanceWidths[glyphId] * (ClampFontSize(fontSize) / _unitsPerEm);
    }

    public float GetKerning(int leftGlyphId, int rightGlyphId, float fontSize)
    {
        if (_kernPairs is null || _kernPairs.Count == 0)
        {
            return 0f;
        }

        var key = ((ulong)(uint)leftGlyphId << 32) | (uint)rightGlyphId;
        if (_kernPairs.TryGetValue(key, out var kernUnits))
        {
            return kernUnits * (ClampFontSize(fontSize) / _unitsPerEm);
        }
        return 0f;
    }

    public float MeasureTextWidth(string text, float fontSize)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        var size = ClampFontSize(fontSize);
        var scale = size / _unitsPerEm;
        var width = 0f;
        var prevGlyph = -1;

        for (var i = 0; i < text.Length; i++)
        {
            int cp;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cp = char.ConvertToUtf32(text[i], text[i + 1]);
                i++;
            }
            else
            {
                cp = text[i];
            }

            if (cp == '\r' || cp == '\n') continue;

            var glyphId = _cmap.Map(cp);
            if (prevGlyph >= 0 && _kernPairs is not null)
            {
                var key = ((ulong)(uint)prevGlyph << 32) | (uint)glyphId;
                if (_kernPairs.TryGetValue(key, out var kern))
                {
                    width += kern * scale;
                }
            }

            var idx = (uint)glyphId < _advanceWidths.Length ? glyphId : 0;
            width += _advanceWidths[idx] * scale;
            prevGlyph = glyphId;
        }

        return width;
    }

    public RasterizedGlyph RasterizeGlyph(int glyphId, float fontSize)
    {
        var size = ClampFontSize(fontSize);
        var sizeKey = Math.Max(1, (int)MathF.Round(size * 4f));
        var key = (glyphId, sizeKey);

        if (_glyphCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var quantizedSize = sizeKey * 0.25f;
        var glyph = RasterizeGlyphUncached(glyphId, quantizedSize);

        // Bound cache growth for unusual workloads
        if (_glyphCache.Count < 8192)
        {
            _glyphCache.TryAdd(key, glyph);
        }

        return glyph;
    }

    private RasterizedGlyph RasterizeGlyphUncached(int glyphId, float fontSize)
    {
        var advance = GetAdvanceWidth(glyphId, fontSize);
        var contours = GetOrLoadOutlines(glyphId);
        if (contours is null || contours.Length == 0)
        {
            return new RasterizedGlyph([], 0, 0, 0, 0, advance);
        }

        var scale = fontSize / _unitsPerEm;
        var edges = new List<Edge>(64);
        var minX = float.PositiveInfinity;
        var minY = float.PositiveInfinity;
        var maxX = float.NegativeInfinity;
        var maxY = float.NegativeInfinity;

        for (var ci = 0; ci < contours.Length; ci++)
        {
            var c = contours[ci];
            if (c.Points.Length < 2) continue;

            FlattenContour(c.Points, scale, edges, ref minX, ref minY, ref maxX, ref maxY);
        }

        if (edges.Count == 0 || !float.IsFinite(minX) || !float.IsFinite(minY))
        {
            return new RasterizedGlyph([], 0, 0, 0, 0, advance);
        }

        var x0 = (int)MathF.Floor(minX);
        var y0 = (int)MathF.Floor(minY);
        var x1 = (int)MathF.Ceiling(maxX);
        var y1 = (int)MathF.Ceiling(maxY);

        var width = Math.Clamp(x1 - x0 + 1, 1, 512);
        var height = Math.Clamp(y1 - y0 + 1, 1, 512);

        var coverage = new float[width * height];
        var intersections = new List<Intersection>(16);

        for (var row = 0; row < height; row++)
        {
            var rowBase = row * width;
            var pixelY = y0 + row;

            for (var sub = 0; sub < SubScanlines; sub++)
            {
                var sy = pixelY + (sub + 0.5f) / SubScanlines;
                intersections.Clear();

                for (var ei = 0; ei < edges.Count; ei++)
                {
                    var e = edges[ei];
                    if (e.Y0 <= sy && sy < e.Y1)
                    {
                        var t = (sy - e.Y0) / (e.Y1 - e.Y0);
                        intersections.Add(new Intersection(e.X0 + (e.X1 - e.X0) * t, 1));
                    }
                    else if (e.Y1 <= sy && sy < e.Y0)
                    {
                        var t = (sy - e.Y1) / (e.Y0 - e.Y1);
                        intersections.Add(new Intersection(e.X1 + (e.X0 - e.X1) * t, -1));
                    }
                }

                if (intersections.Count < 2) continue;

                // Insertion sort (usually 2..8 items per scanline)
                for (var i = 1; i < intersections.Count; i++)
                {
                    var cur = intersections[i];
                    var j = i - 1;
                    while (j >= 0 && intersections[j].X > cur.X)
                    {
                        intersections[j + 1] = intersections[j];
                        j--;
                    }
                    intersections[j + 1] = cur;
                }

                var winding = 0;
                var spanStart = 0f;
                for (var i = 0; i < intersections.Count; i++)
                {
                    var prevWinding = winding;
                    winding += intersections[i].Dir;

                    if (prevWinding == 0 && winding != 0)
                    {
                        spanStart = intersections[i].X - x0;
                    }
                    else if (prevWinding != 0 && winding == 0)
                    {
                        var spanEnd = intersections[i].X - x0;
                        if (spanEnd <= spanStart) continue;

                        var pxStart = Math.Max(0, (int)MathF.Floor(spanStart));
                        var pxEnd = Math.Min(width - 1, (int)MathF.Floor(spanEnd));
                        for (var px = pxStart; px <= pxEnd; px++)
                        {
                            var left = MathF.Max(spanStart, px);
                            var right = MathF.Min(spanEnd, px + 1f);
                            var overlap = right - left;
                            if (overlap > 0f)
                            {
                                coverage[rowBase + px] += overlap * (1f / SubScanlines);
                            }
                        }
                    }
                }
            }
        }

        var alpha = new byte[width * height];
        for (var i = 0; i < alpha.Length; i++)
        {
            var cov = Math.Clamp(coverage[i], 0f, 1f);
            alpha[i] = (byte)MathF.Round(cov * 255f);
        }

        return new RasterizedGlyph(alpha, width, height, x0, y0, advance);
    }

    private GlyphContour[]? GetOrLoadOutlines(int glyphId)
    {
        if (_outlineCache.TryGetValue(glyphId, out var cached))
        {
            return cached;
        }

        var contours = LoadGlyphOutlines(glyphId, depth: 0);
        if (_outlineCache.Count < 4096)
        {
            _outlineCache.TryAdd(glyphId, contours);
        }
        return contours;
    }

    private GlyphContour[]? LoadGlyphOutlines(int glyphId, int depth)
    {
        if (depth > MaxCompoundDepth || (uint)glyphId >= _numGlyphs)
        {
            return null;
        }

        var start = GetLocaOffset(glyphId);
        var end = GetLocaOffset(glyphId + 1);
        if (end <= start || start < 0 || _glyfOffset + end > _data.Length || end > _glyfLength)
        {
            return null;
        }

        var gOff = _glyfOffset + start;
        var gLen = end - start;
        if (gLen < 10)
        {
            return null;
        }

        var numberOfContours = ReadI16(_data, gOff);
        if (numberOfContours > 0)
        {
            return LoadSimpleGlyph(gOff, gLen, numberOfContours);
        }

        if (numberOfContours < 0)
        {
            return LoadCompoundGlyph(gOff, gLen, depth);
        }

        return null;
    }

    private GlyphContour[]? LoadSimpleGlyph(int gOff, int gLen, short numContours)
    {
        var pos = gOff + 10;
        var gEnd = gOff + gLen;
        if (pos + numContours * 2 + 2 > gEnd)
        {
            return null;
        }

        var endPts = new int[numContours];
        var maxEndPt = -1;
        for (var i = 0; i < numContours; i++)
        {
            endPts[i] = ReadU16(_data, pos);
            if (endPts[i] > maxEndPt) maxEndPt = endPts[i];
            pos += 2;
        }

        var numPoints = maxEndPt + 1;
        if (numPoints <= 0 || numPoints > 8192)
        {
            return null;
        }

        var instructionLen = ReadU16(_data, pos);
        pos += 2 + instructionLen;
        if (pos > gEnd)
        {
            return null;
        }

        var flags = new byte[numPoints];
        for (var i = 0; i < numPoints;)
        {
            if (pos >= gEnd) return null;
            var f = _data[pos++];
            flags[i++] = f;
            if ((f & 0x08) != 0) // REPEAT_FLAG
            {
                if (pos >= gEnd) return null;
                var repeat = _data[pos++];
                for (var r = 0; r < repeat && i < numPoints; r++)
                {
                    flags[i++] = f;
                }
            }
        }

        var xs = new float[numPoints];
        var ys = new float[numPoints];

        var x = 0;
        for (var i = 0; i < numPoints; i++)
        {
            var f = flags[i];
            var xShort = (f & 0x02) != 0;
            var xSameOrPos = (f & 0x10) != 0;
            if (xShort)
            {
                if (pos >= gEnd) return null;
                var d = _data[pos++];
                x += xSameOrPos ? d : -d;
            }
            else if (!xSameOrPos)
            {
                if (pos + 2 > gEnd) return null;
                x += ReadI16(_data, pos);
                pos += 2;
            }
            xs[i] = x;
        }

        var y = 0;
        for (var i = 0; i < numPoints; i++)
        {
            var f = flags[i];
            var yShort = (f & 0x04) != 0;
            var ySameOrPos = (f & 0x20) != 0;
            if (yShort)
            {
                if (pos >= gEnd) return null;
                var d = _data[pos++];
                y += ySameOrPos ? d : -d;
            }
            else if (!ySameOrPos)
            {
                if (pos + 2 > gEnd) return null;
                y += ReadI16(_data, pos);
                pos += 2;
            }
            ys[i] = y;
        }

        var contours = new List<GlyphContour>(numContours);
        var startPt = 0;
        for (var ci = 0; ci < numContours; ci++)
        {
            var endPt = endPts[ci];
            if (endPt >= startPt && endPt < numPoints)
            {
                var count = endPt - startPt + 1;
                var pts = new GlyphPoint[count];
                for (var i = 0; i < count; i++)
                {
                    var idx = startPt + i;
                    pts[i] = new GlyphPoint(xs[idx], ys[idx], (flags[idx] & 0x01) != 0);
                }
                contours.Add(new GlyphContour(pts));
            }
            startPt = endPt + 1;
        }

        return contours.Count > 0 ? [.. contours] : null;
    }

    private GlyphContour[]? LoadCompoundGlyph(int gOff, int gLen, int depth)
    {
        const ushort ARG_1_AND_2_ARE_WORDS = 0x0001;
        const ushort ARGS_ARE_XY_VALUES = 0x0002;
        const ushort WE_HAVE_A_SCALE = 0x0008;
        const ushort MORE_COMPONENTS = 0x0020;
        const ushort WE_HAVE_AN_X_AND_Y_SCALE = 0x0040;
        const ushort WE_HAVE_A_TWO_BY_TWO = 0x0080;

        var pos = gOff + 10;
        var gEnd = gOff + gLen;
        var result = new List<GlyphContour>();
        var guard = 0;

        while (pos + 4 <= gEnd && guard++ < 64)
        {
            var flags = ReadU16(_data, pos);
            var componentGlyph = ReadU16(_data, pos + 2);
            pos += 4;

            int arg1, arg2;
            if ((flags & ARG_1_AND_2_ARE_WORDS) != 0)
            {
                if (pos + 4 > gEnd) break;
                arg1 = (flags & ARGS_ARE_XY_VALUES) != 0 ? ReadI16(_data, pos) : ReadU16(_data, pos);
                arg2 = (flags & ARGS_ARE_XY_VALUES) != 0 ? ReadI16(_data, pos + 2) : ReadU16(_data, pos + 2);
                pos += 4;
            }
            else
            {
                if (pos + 2 > gEnd) break;
                arg1 = (flags & ARGS_ARE_XY_VALUES) != 0 ? (sbyte)_data[pos] : _data[pos];
                arg2 = (flags & ARGS_ARE_XY_VALUES) != 0 ? (sbyte)_data[pos + 1] : _data[pos + 1];
                pos += 2;
            }

            float a = 1f, b = 0f, c = 0f, d = 1f;
            if ((flags & WE_HAVE_A_SCALE) != 0)
            {
                if (pos + 2 > gEnd) break;
                a = d = ReadF2Dot14(_data, pos);
                pos += 2;
            }
            else if ((flags & WE_HAVE_AN_X_AND_Y_SCALE) != 0)
            {
                if (pos + 4 > gEnd) break;
                a = ReadF2Dot14(_data, pos);
                d = ReadF2Dot14(_data, pos + 2);
                pos += 4;
            }
            else if ((flags & WE_HAVE_A_TWO_BY_TWO) != 0)
            {
                if (pos + 8 > gEnd) break;
                a = ReadF2Dot14(_data, pos);
                b = ReadF2Dot14(_data, pos + 2);
                c = ReadF2Dot14(_data, pos + 4);
                d = ReadF2Dot14(_data, pos + 6);
                pos += 8;
            }

            var dx = (flags & ARGS_ARE_XY_VALUES) != 0 ? arg1 : 0f;
            var dy = (flags & ARGS_ARE_XY_VALUES) != 0 ? arg2 : 0f;

            var compContours = LoadGlyphOutlines(componentGlyph, depth + 1);
            if (compContours is not null)
            {
                for (var ci = 0; ci < compContours.Length; ci++)
                {
                    var srcPts = compContours[ci].Points;
                    var dstPts = new GlyphPoint[srcPts.Length];
                    for (var pi = 0; pi < srcPts.Length; pi++)
                    {
                        var sp = srcPts[pi];
                        var nx = a * sp.X + c * sp.Y + dx;
                        var ny = b * sp.X + d * sp.Y + dy;
                        dstPts[pi] = new GlyphPoint(nx, ny, sp.OnCurve);
                    }
                    result.Add(new GlyphContour(dstPts));
                }
            }

            if ((flags & MORE_COMPONENTS) == 0)
            {
                break;
            }
        }

        return result.Count > 0 ? [.. result] : null;
    }

    private int GetLocaOffset(int glyphId)
    {
        if (_indexToLocLong)
        {
            return (int)ReadU32(_data, _locaOffset + glyphId * 4);
        }
        return ReadU16(_data, _locaOffset + glyphId * 2) * 2;
    }

    private static void FlattenContour(
        GlyphPoint[] raw,
        float scale,
        List<Edge> edges,
        ref float minX,
        ref float minY,
        ref float maxX,
        ref float maxY)
    {
        // Expand implicit on-curve midpoints and transform into screen-space coords relative to baseline (Y down).
        var pts = new List<GlyphPoint>(raw.Length * 2);
        for (var i = 0; i < raw.Length; i++)
        {
            var cur = raw[i];
            var next = raw[(i + 1) % raw.Length];
            var cx = cur.X * scale;
            var cy = -cur.Y * scale;
            pts.Add(new GlyphPoint(cx, cy, cur.OnCurve));

            if (!cur.OnCurve && !next.OnCurve)
            {
                var mx = ((cur.X + next.X) * 0.5f) * scale;
                var my = -((cur.Y + next.Y) * 0.5f) * scale;
                pts.Add(new GlyphPoint(mx, my, true));
            }
        }

        // Rotate so we start on an on-curve point (always exists after midpoint insertion if any point was off-curve).
        var firstOn = -1;
        for (var i = 0; i < pts.Count; i++)
        {
            if (pts[i].OnCurve)
            {
                firstOn = i;
                break;
            }
        }

        if (firstOn < 0)
        {
            // All off-curve contour: start at midpoint between last and first
            var p0 = pts[^1];
            var p1 = pts[0];
            pts.Insert(0, new GlyphPoint((p0.X + p1.X) * 0.5f, (p0.Y + p1.Y) * 0.5f, true));
            firstOn = 0;
        }

        var count = pts.Count;
        var start = pts[firstOn];
        var prevX = start.X;
        var prevY = start.Y;
        var iOffset = 1;

        while (iOffset <= count)
        {
            var p = pts[(firstOn + iOffset) % count];
            if (p.OnCurve)
            {
                AddEdge(edges, prevX, prevY, p.X, p.Y, ref minX, ref minY, ref maxX, ref maxY);
                prevX = p.X;
                prevY = p.Y;
                iOffset++;
            }
            else
            {
                var pEnd = pts[(firstOn + iOffset + 1) % count];
                FlattenQuadratic(edges, prevX, prevY, p.X, p.Y, pEnd.X, pEnd.Y, 0, ref minX, ref minY, ref maxX, ref maxY);
                prevX = pEnd.X;
                prevY = pEnd.Y;
                iOffset += 2;
            }
        }

        if (MathF.Abs(prevX - start.X) > 0.001f || MathF.Abs(prevY - start.Y) > 0.001f)
        {
            AddEdge(edges, prevX, prevY, start.X, start.Y, ref minX, ref minY, ref maxX, ref maxY);
        }
    }

    private static void FlattenQuadratic(
        List<Edge> edges,
        float x0, float y0,
        float cx, float cy,
        float x1, float y1,
        int depth,
        ref float minX, ref float minY, ref float maxX, ref float maxY)
    {
        if (depth >= MaxFlattenDepth)
        {
            AddEdge(edges, x0, y0, x1, y1, ref minX, ref minY, ref maxX, ref maxY);
            return;
        }

        // Distance of control point from chord midpoint
        var mx = (x0 + x1) * 0.5f;
        var my = (y0 + y1) * 0.5f;
        var dx = cx - mx;
        var dy = cy - my;
        if (dx * dx + dy * dy <= FlattenTolerance * FlattenTolerance * 4f)
        {
            AddEdge(edges, x0, y0, x1, y1, ref minX, ref minY, ref maxX, ref maxY);
            return;
        }

        var x01 = (x0 + cx) * 0.5f;
        var y01 = (y0 + cy) * 0.5f;
        var x12 = (cx + x1) * 0.5f;
        var y12 = (cy + y1) * 0.5f;
        var x012 = (x01 + x12) * 0.5f;
        var y012 = (y01 + y12) * 0.5f;

        FlattenQuadratic(edges, x0, y0, x01, y01, x012, y012, depth + 1, ref minX, ref minY, ref maxX, ref maxY);
        FlattenQuadratic(edges, x012, y012, x12, y12, x1, y1, depth + 1, ref minX, ref minY, ref maxX, ref maxY);
    }

    private static void AddEdge(
        List<Edge> edges,
        float x0, float y0,
        float x1, float y1,
        ref float minX, ref float minY, ref float maxX, ref float maxY)
    {
        if (x0 < minX) minX = x0;
        if (x1 < minX) minX = x1;
        if (x0 > maxX) maxX = x0;
        if (x1 > maxX) maxX = x1;
        if (y0 < minY) minY = y0;
        if (y1 < minY) minY = y1;
        if (y0 > maxY) maxY = y0;
        if (y1 > maxY) maxY = y1;

        if (MathF.Abs(y1 - y0) > 1e-5f)
        {
            edges.Add(new Edge(x0, y0, x1, y1));
        }
    }

    private static CmapTable? ParseCmap(byte[] data, int off, int len)
    {
        if (len < 4) return null;
        var numTables = ReadU16(data, off + 2);
        if (4 + numTables * 8 > len) return null;

        int format12Off = -1;
        int format4Off = -1;
        int format0Off = -1;

        for (var i = 0; i < numTables; i++)
        {
            var rec = off + 4 + i * 8;
            var platform = ReadU16(data, rec);
            var encoding = ReadU16(data, rec + 2);
            var subRel = (int)ReadU32(data, rec + 4);
            var subOff = off + subRel;
            if (subRel < 0 || subOff + 2 > off + len) continue;

            var format = ReadU16(data, subOff);
            if (format == 12 && (platform == 3 && encoding == 10 || platform == 0))
            {
                if (format12Off < 0) format12Off = subOff;
            }
            else if (format == 4 && (platform == 3 && encoding == 1 || platform == 0))
            {
                if (format4Off < 0) format4Off = subOff;
            }
            else if (format == 4 && format4Off < 0)
            {
                format4Off = subOff;
            }
            else if (format == 0 && format0Off < 0)
            {
                format0Off = subOff;
            }
        }

        if (format12Off >= 0)
        {
            var parsed = ParseCmapFormat12(data, format12Off, off + len);
            if (parsed is not null) return parsed;
        }

        if (format4Off >= 0)
        {
            var parsed = ParseCmapFormat4(data, format4Off, off + len);
            if (parsed is not null) return parsed;
        }

        if (format0Off >= 0)
        {
            var parsed = ParseCmapFormat0(data, format0Off, off + len);
            if (parsed is not null) return parsed;
        }

        return null;
    }

    private static CmapTable? ParseCmapFormat12(byte[] data, int off, int limit)
    {
        if (off + 16 > limit) return null;
        var numGroups = (int)ReadU32(data, off + 12);
        if (numGroups <= 0 || off + 16 + numGroups * 12 > limit) return null;

        var starts = new uint[numGroups];
        var ends = new uint[numGroups];
        var glyphs = new uint[numGroups];
        var pos = off + 16;

        for (var i = 0; i < numGroups; i++)
        {
            starts[i] = ReadU32(data, pos);
            ends[i] = ReadU32(data, pos + 4);
            glyphs[i] = ReadU32(data, pos + 8);
            pos += 12;
        }

        return CmapTable.FromFormat12(starts, ends, glyphs);
    }

    private static CmapTable? ParseCmapFormat4(byte[] data, int off, int limit)
    {
        if (off + 14 > limit) return null;
        var length = ReadU16(data, off + 2);
        var tableEnd = Math.Min(limit, off + length);
        var segCountX2 = ReadU16(data, off + 6);
        var segCount = segCountX2 / 2;
        if (segCount <= 0) return null;

        var endCodesOff = off + 14;
        var startCodesOff = endCodesOff + segCountX2 + 2;
        var idDeltaOff = startCodesOff + segCountX2;
        var idRangeOffsetOff = idDeltaOff + segCountX2;
        if (idRangeOffsetOff + segCountX2 > tableEnd) return null;

        var endCodes = new ushort[segCount];
        var startCodes = new ushort[segCount];
        var idDeltas = new short[segCount];
        var idRangeOffsets = new ushort[segCount];

        for (var i = 0; i < segCount; i++)
        {
            endCodes[i] = ReadU16(data, endCodesOff + i * 2);
            startCodes[i] = ReadU16(data, startCodesOff + i * 2);
            idDeltas[i] = ReadI16(data, idDeltaOff + i * 2);
            idRangeOffsets[i] = ReadU16(data, idRangeOffsetOff + i * 2);
        }

        var glyphIdArrayLen = Math.Max(0, (tableEnd - (idRangeOffsetOff + segCountX2)) / 2);
        var glyphIdArray = new ushort[glyphIdArrayLen];
        var arrOff = idRangeOffsetOff + segCountX2;
        for (var i = 0; i < glyphIdArrayLen; i++)
        {
            glyphIdArray[i] = ReadU16(data, arrOff + i * 2);
        }

        return CmapTable.FromFormat4(startCodes, endCodes, idDeltas, idRangeOffsets, glyphIdArray);
    }

    private static CmapTable? ParseCmapFormat0(byte[] data, int off, int limit)
    {
        if (off + 262 > limit) return null;
        var map = new byte[256];
        Buffer.BlockCopy(data, off + 6, map, 0, 256);
        return CmapTable.FromFormat0(map);
    }

    private static Dictionary<ulong, short>? ParseKern(byte[] data, int off, int len)
    {
        var end = off + len;
        var version = ReadU16(data, off);
        if (version != 0) return null;

        var nTables = ReadU16(data, off + 2);
        var pos = off + 4;
        Dictionary<ulong, short>? pairs = null;

        for (var t = 0; t < nTables && pos + 6 <= end; t++)
        {
            var subLen = ReadU16(data, pos + 2);
            var coverage = ReadU16(data, pos + 4);
            var format = (coverage >> 8) & 0xFF;
            var horizontal = (coverage & 0x01) != 0;

            if (format == 0 && horizontal && pos + 14 <= end)
            {
                var nPairs = ReadU16(data, pos + 6);
                var p = pos + 14;
                pairs ??= new Dictionary<ulong, short>(nPairs);
                for (var i = 0; i < nPairs && p + 6 <= end; i++)
                {
                    var left = ReadU16(data, p);
                    var right = ReadU16(data, p + 2);
                    var val = ReadI16(data, p + 4);
                    var key = ((ulong)left << 32) | right;
                    pairs[key] = val;
                    p += 6;
                }
            }

            if (subLen == 0) break;
            pos += subLen;
        }

        return pairs;
    }

    private static float ClampFontSize(float fontSize) =>
        fontSize <= 0f || float.IsNaN(fontSize) || float.IsInfinity(fontSize)
            ? 16f
            : Math.Clamp(fontSize, 4f, 128f);

    private static ushort ReadU16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
    private static short ReadI16(byte[] b, int o) => (short)((b[o] << 8) | b[o + 1]);
    private static uint ReadU32(byte[] b, int o) =>
        ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
    private static float ReadF2Dot14(byte[] b, int o) => ReadI16(b, o) / 16384f;

    private readonly record struct GlyphPoint(float X, float Y, bool OnCurve);
    private sealed record GlyphContour(GlyphPoint[] Points);
    private readonly record struct Edge(float X0, float Y0, float X1, float Y1);
    private readonly record struct Intersection(float X, int Dir);

    private sealed class CmapTable
    {
        private readonly uint[]? _f12Starts;
        private readonly uint[]? _f12Ends;
        private readonly uint[]? _f12Glyphs;

        private readonly ushort[]? _f4Starts;
        private readonly ushort[]? _f4Ends;
        private readonly short[]? _f4Deltas;
        private readonly ushort[]? _f4RangeOffsets;
        private readonly ushort[]? _f4GlyphArray;

        private readonly byte[]? _f0Map;

        private CmapTable(
            uint[]? f12Starts = null, uint[]? f12Ends = null, uint[]? f12Glyphs = null,
            ushort[]? f4Starts = null, ushort[]? f4Ends = null, short[]? f4Deltas = null,
            ushort[]? f4RangeOffsets = null, ushort[]? f4GlyphArray = null,
            byte[]? f0Map = null)
        {
            _f12Starts = f12Starts;
            _f12Ends = f12Ends;
            _f12Glyphs = f12Glyphs;
            _f4Starts = f4Starts;
            _f4Ends = f4Ends;
            _f4Deltas = f4Deltas;
            _f4RangeOffsets = f4RangeOffsets;
            _f4GlyphArray = f4GlyphArray;
            _f0Map = f0Map;
        }

        public static CmapTable FromFormat12(uint[] starts, uint[] ends, uint[] glyphs) =>
            new(f12Starts: starts, f12Ends: ends, f12Glyphs: glyphs);

        public static CmapTable FromFormat4(ushort[] starts, ushort[] ends, short[] deltas, ushort[] rangeOffsets, ushort[] glyphArray) =>
            new(f4Starts: starts, f4Ends: ends, f4Deltas: deltas, f4RangeOffsets: rangeOffsets, f4GlyphArray: glyphArray);

        public static CmapTable FromFormat0(byte[] map) =>
            new(f0Map: map);

        public int Map(int codePoint)
        {
            if (codePoint < 0) return 0;

            if (_f12Starts is not null && _f12Ends is not null && _f12Glyphs is not null)
            {
                var cp = (uint)codePoint;
                int lo = 0, hi = _f12Starts.Length - 1;
                while (lo <= hi)
                {
                    var mid = lo + ((hi - lo) >> 1);
                    if (cp < _f12Starts[mid]) hi = mid - 1;
                    else if (cp > _f12Ends[mid]) lo = mid + 1;
                    else return (int)(_f12Glyphs[mid] + (cp - _f12Starts[mid]));
                }
                return 0;
            }

            if (_f4Starts is not null && _f4Ends is not null && _f4Deltas is not null &&
                _f4RangeOffsets is not null && _f4GlyphArray is not null)
            {
                if (codePoint > 0xFFFF) return 0;
                var cp = (ushort)codePoint;
                int lo = 0, hi = _f4Ends.Length - 1;
                while (lo <= hi)
                {
                    var mid = lo + ((hi - lo) >> 1);
                    if (cp > _f4Ends[mid]) lo = mid + 1;
                    else if (cp < _f4Starts[mid]) hi = mid - 1;
                    else
                    {
                        var ro = _f4RangeOffsets[mid];
                        if (ro == 0)
                        {
                            return (cp + _f4Deltas[mid]) & 0xFFFF;
                        }

                        var segCount = _f4Ends.Length;
                        var glyphIndex = (ro / 2) + (cp - _f4Starts[mid]) - (segCount - mid);
                        if ((uint)glyphIndex < (uint)_f4GlyphArray.Length)
                        {
                            var gid = _f4GlyphArray[glyphIndex];
                            if (gid == 0) return 0;
                            return (gid + _f4Deltas[mid]) & 0xFFFF;
                        }
                        return 0;
                    }
                }
                return 0;
            }

            if (_f0Map is not null && codePoint < 256)
            {
                return _f0Map[codePoint];
            }

            return 0;
        }
    }
}
