using System.Globalization;
using System.IO.Compression;
using System.Text;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Layout;

namespace DotBrowser.Core.Rendering;

/// <summary>
/// Pure .NET, AOT-safe PDF 1.4 generator with paginated Letter pages, vector rectangles/borders/rules,
/// Standard-14 fonts (/Helvetica, /Helvetica-Bold, /Courier), embedded FlateDecode RGB /XObject /Image
/// support, and exact byte-offset xref table.
/// </summary>
public static class PdfWriter
{
    private const float PageWidthPt = 612f;  // US Letter width (8.5 in)
    private const float PageHeightPt = 792f; // US Letter height (11 in)
    private const float MarginPt = 36f;      // 0.5 in margins

    private sealed class EmbeddedImage
    {
        public required string Name { get; init; }
        public required int ObjectId { get; set; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required byte[] FlateRgbBytes { get; init; }
    }

    public static byte[] RenderPdf(
        LayoutTree tree,
        int viewportWidth,
        int viewportHeight,
        IReadOnlyDictionary<DomElement, RasterImage>? images = null)
    {
        ArgumentNullException.ThrowIfNull(tree);

        var vw = Math.Max(1f, viewportWidth);
        var usableWidthPt = PageWidthPt - MarginPt * 2f;
        var usableHeightPt = PageHeightPt - MarginPt * 2f;
        var scale = usableWidthPt / vw;

        var pageHeightDocPx = usableHeightPt / scale;
        var totalHeight = Math.Max(viewportHeight, tree.ContentHeight);
        var pageCount = Math.Clamp((int)MathF.Ceiling(totalHeight / pageHeightDocPx), 1, 200);

        // Prepare embedded image XObjects (FlateDecode RGB)
        var imageMap = new Dictionary<DomElement, EmbeddedImage>();
        var embeddedImages = new List<EmbeddedImage>();
        if (images is { Count: > 0 })
        {
            var imgIdx = 1;
            foreach (var kv in images)
            {
                var img = kv.Value;
                if (img is null || img.Width <= 0 || img.Height <= 0 || img.RgbaPixels.Length < img.Width * img.Height * 4)
                {
                    continue;
                }
                var compressed = CompressRgbFlate(img);
                var embedded = new EmbeddedImage
                {
                    Name = $"Im{imgIdx++}",
                    ObjectId = 0, // assigned below
                    Width = img.Width,
                    Height = img.Height,
                    FlateRgbBytes = compressed
                };
                imageMap[kv.Key] = embedded;
                embeddedImages.Add(embedded);
            }
        }

        // Build per-page vector + image + text content streams
        var pageStreams = new List<string>(pageCount);
        var pageUsedImages = new List<HashSet<string>>(pageCount);

        for (var p = 0; p < pageCount; p++)
        {
            var pageTop = p * pageHeightDocPx;
            var pageBottom = pageTop + pageHeightDocPx;
            var sb = new StringBuilder(4096);
            var usedImages = new HashSet<string>(StringComparer.Ordinal);

            sb.Append("q\n");
            AppendFloat(sb, MarginPt);
            sb.Append(' ');
            AppendFloat(sb, MarginPt);
            sb.Append(' ');
            AppendFloat(sb, usableWidthPt);
            sb.Append(' ');
            AppendFloat(sb, usableHeightPt);
            sb.Append(" re W n\n");

            EmitBox(sb, tree.Root, pageTop, pageBottom, scale,
                pageCount > 1 || tree.Root.Style.BackgroundColor != RgbaColor.White || tree.Root.Style.BackgroundGradient is not null,
                imageMap, usedImages);

            sb.Append("Q\n");
            pageStreams.Add(sb.ToString());
            pageUsedImages.Add(usedImages);
        }

        // Write PDF 1.4 binary with exact byte-offset xref table
        using var ms = new MemoryStream();
        WriteAscii(ms, "%PDF-1.4\n");
        ms.Write([0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A]);

        // Object IDs:
        // 1: Catalog
        // 2: Pages
        // 3: Font /F1 Helvetica
        // 4: Font /F2 Helvetica-Bold
        // 5: Font /F3 Courier
        // 6 .. 5+E: Image XObjects
        // Remaining: pairs of (Page, ContentStream)
        var nextObjId = 6;
        foreach (var img in embeddedImages)
        {
            img.ObjectId = nextObjId++;
        }

        var firstPageObjId = nextObjId;
        var totalObjects = firstPageObjId + pageCount * 2 - 1;
        var offsets = new long[totalObjects + 1];

        // 1: Catalog
        offsets[1] = ms.Position;
        WriteAscii(ms, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        // 2: Pages
        offsets[2] = ms.Position;
        var kidsBuilder = new StringBuilder();
        for (var i = 0; i < pageCount; i++)
        {
            if (i > 0) kidsBuilder.Append(' ');
            kidsBuilder.Append(firstPageObjId + i * 2);
            kidsBuilder.Append(" 0 R");
        }
        WriteAscii(ms, $"2 0 obj\n<< /Type /Pages /Kids [{kidsBuilder}] /Count {pageCount} >>\nendobj\n");

        // 3..5: Standard-14 fonts
        offsets[3] = ms.Position;
        WriteAscii(ms, "3 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj\n");
        offsets[4] = ms.Position;
        WriteAscii(ms, "4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>\nendobj\n");
        offsets[5] = ms.Position;
        WriteAscii(ms, "5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>\nendobj\n");

        // Image XObjects
        foreach (var img in embeddedImages)
        {
            offsets[img.ObjectId] = ms.Position;
            WriteAscii(ms,
                $"{img.ObjectId} 0 obj\n" +
                $"<< /Type /XObject /Subtype /Image /Width {img.Width} /Height {img.Height} " +
                $"/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /Length {img.FlateRgbBytes.Length} >>\n" +
                $"stream\n");
            ms.Write(img.FlateRgbBytes);
            WriteAscii(ms, "\nendstream\nendobj\n");
        }

        // Pages and content streams
        var imgByName = new Dictionary<string, EmbeddedImage>(StringComparer.Ordinal);
        foreach (var img in embeddedImages) imgByName[img.Name] = img;

        for (var i = 0; i < pageCount; i++)
        {
            var pageObjId = firstPageObjId + i * 2;
            var contentObjId = pageObjId + 1;
            var streamBytes = Encoding.Latin1.GetBytes(pageStreams[i]);

            var xobjRes = string.Empty;
            if (pageUsedImages[i].Count > 0)
            {
                var xsb = new StringBuilder(" /XObject <<");
                foreach (var name in pageUsedImages[i])
                {
                    xsb.Append($" /{name} {imgByName[name].ObjectId} 0 R");
                }
                xsb.Append(" >>");
                xobjRes = xsb.ToString();
            }

            offsets[pageObjId] = ms.Position;
            WriteAscii(ms,
                $"{pageObjId} 0 obj\n" +
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] " +
                $"/Resources << /Font << /F1 3 0 R /F2 4 0 R /F3 5 0 R >>{xobjRes} >> " +
                $"/Contents {contentObjId} 0 R >>\n" +
                $"endobj\n");

            offsets[contentObjId] = ms.Position;
            WriteAscii(ms, $"{contentObjId} 0 obj\n<< /Length {streamBytes.Length} >>\nstream\n");
            ms.Write(streamBytes);
            WriteAscii(ms, "\nendstream\nendobj\n");
        }

        // xref table
        var xrefOffset = ms.Position;
        WriteAscii(ms, $"xref\n0 {totalObjects + 1}\n");
        WriteAscii(ms, "0000000000 65535 f \n");
        for (var id = 1; id <= totalObjects; id++)
        {
            WriteAscii(ms, $"{offsets[id]:D10} 00000 n \n");
        }

        WriteAscii(ms,
            $"trailer\n" +
            $"<< /Size {totalObjects + 1} /Root 1 0 R >>\n" +
            $"startxref\n" +
            $"{xrefOffset}\n" +
            $"%%EOF\n");

        return ms.ToArray();
    }

    private static byte[] CompressRgbFlate(RasterImage image)
    {
        var pixelCount = image.Width * image.Height;
        var rgb = new byte[pixelCount * 3];
        var src = image.RgbaPixels;
        for (var i = 0; i < pixelCount; i++)
        {
            var si = i * 4;
            var di = i * 3;
            var a = src[si + 3] / 255f;
            // Composite over white for PDF DeviceRGB compatibility
            rgb[di] = (byte)Math.Clamp(src[si] * a + 255f * (1f - a), 0f, 255f);
            rgb[di + 1] = (byte)Math.Clamp(src[si + 1] * a + 255f * (1f - a), 0f, 255f);
            rgb[di + 2] = (byte)Math.Clamp(src[si + 2] * a + 255f * (1f - a), 0f, 255f);
        }

        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(rgb);
        }
        return ms.ToArray();
    }

    private static void EmitBox(
        StringBuilder sb,
        LayoutBox box,
        float pageTop,
        float pageBottom,
        float scale,
        bool emitBackground,
        Dictionary<DomElement, EmbeddedImage> imageMap,
        HashSet<string> usedImages)
    {
        var style = box.Style;
        if (style.IsHidden || style.Opacity <= 0.001f) return;

        var rect = box.BorderRect;
        var intersectsPage = rect.Bottom >= pageTop && rect.Y <= pageBottom;

        if (intersectsPage && !rect.IsEmpty)
        {
            if (emitBackground)
            {
                var bg = style.BackgroundColor.A > 0
                    ? style.BackgroundColor
                    : (style.BackgroundGradient is { Stops.Count: > 0 } g ? g.Stops[0].Color : RgbaColor.Transparent);
                if (bg.A > 0)
                {
                    var isRootWhite = box.Element?.TagName is "body" or "html" && bg.R == 255 && bg.G == 255 && bg.B == 255;
                    if (!isRootWhite)
                    {
                        EmitFillRect(sb, rect, bg, pageTop, scale);
                    }
                }
            }

            if (!box.IsInlineFragment)
            {
                if (style.BorderTopWidth > 0f && IsVisibleBorder(style.BorderTopStyle) && style.BorderTopColor.A > 0)
                    EmitFillRect(sb, new LayoutRect(rect.X, rect.Y, rect.Width, style.BorderTopWidth), style.BorderTopColor, pageTop, scale);
                if (style.BorderBottomWidth > 0f && IsVisibleBorder(style.BorderBottomStyle) && style.BorderBottomColor.A > 0)
                    EmitFillRect(sb, new LayoutRect(rect.X, rect.Bottom - style.BorderBottomWidth, rect.Width, style.BorderBottomWidth), style.BorderBottomColor, pageTop, scale);
                if (style.BorderLeftWidth > 0f && IsVisibleBorder(style.BorderLeftStyle) && style.BorderLeftColor.A > 0)
                    EmitFillRect(sb, new LayoutRect(rect.X, rect.Y, style.BorderLeftWidth, rect.Height), style.BorderLeftColor, pageTop, scale);
                if (style.BorderRightWidth > 0f && IsVisibleBorder(style.BorderRightStyle) && style.BorderRightColor.A > 0)
                    EmitFillRect(sb, new LayoutRect(rect.Right - style.BorderRightWidth, rect.Y, style.BorderRightWidth, rect.Height), style.BorderRightColor, pageTop, scale);
            }

            if (box.Element is not null)
            {
                if (box.Element.TagName == "img" && imageMap.TryGetValue(box.Element, out var embeddedImg))
                {
                    var imgRect = box.ContentRect.IsEmpty ? rect : box.ContentRect;
                    EmitImage(sb, embeddedImg.Name, imgRect, pageTop, scale);
                    usedImages.Add(embeddedImg.Name);
                }
                else
                {
                    EmitFormControlText(sb, box, pageTop, pageBottom, scale);
                }
            }
        }

        // Inline fragment backgrounds behind text lines
        for (var i = 0; i < box.Children.Count; i++)
        {
            var child = box.Children[i];
            if (child.IsInlineFragment && !child.Style.IsHidden && child.Style.BackgroundColor.A > 0 &&
                child.BorderRect.Bottom >= pageTop && child.BorderRect.Y <= pageBottom)
            {
                EmitFillRect(sb, child.BorderRect, child.Style.BackgroundColor, pageTop, scale);
            }
        }

        // List marker
        if (!string.IsNullOrEmpty(box.ListMarker) &&
            box.ListMarkerY + style.FontSize >= pageTop &&
            box.ListMarkerY <= pageBottom)
        {
            var markerFont = style.IsBold ? "/F2" : "/F1";
            var markerText = box.ListMarker == "\u2022" ? "-" : box.ListMarker;
            EmitText(sb, markerText, box.ListMarkerX, box.ListMarkerY, style.FontSize, markerFont, style.Color, pageTop, scale);
        }

        // Text lines
        for (var i = 0; i < box.TextLines.Count; i++)
        {
            var line = box.TextLines[i];
            if (string.IsNullOrEmpty(line.Text) || line.Y + line.Height < pageTop || line.Y > pageBottom) continue;

            var fontKey = line.Monospace ? "/F3" : (line.Bold ? "/F2" : "/F1");
            EmitText(sb, line.Text, line.X, line.Y, line.FontSize, fontKey, line.Color, pageTop, scale);

            if (!string.IsNullOrEmpty(line.TextDecoration))
            {
                if (line.TextDecoration.Contains("underline", StringComparison.OrdinalIgnoreCase))
                    EmitFillRect(sb, new LayoutRect(line.X, line.Y + line.FontSize * 1.05f, line.Width, Math.Max(0.75f, line.FontSize * 0.06f)), line.Color, pageTop, scale);
                if (line.TextDecoration.Contains("line-through", StringComparison.OrdinalIgnoreCase))
                    EmitFillRect(sb, new LayoutRect(line.X, line.Y + line.FontSize * 0.6f, line.Width, Math.Max(0.75f, line.FontSize * 0.06f)), line.Color, pageTop, scale);
            }
        }

        // Children in ZIndex paint order
        var ordered = LayoutBox.GetPaintOrderedChildren(box.Children);
        for (var i = 0; i < ordered.Count; i++)
        {
            var child = ordered[i];
            if (!child.IsInlineFragment)
            {
                EmitBox(sb, child, pageTop, pageBottom, scale, emitBackground: true, imageMap, usedImages);
            }
        }
    }

    private static void EmitImage(StringBuilder sb, string name, LayoutRect rect, float pageTop, float scale)
    {
        var x = MarginPt + rect.X * scale;
        var w = rect.Width * scale;
        var h = rect.Height * scale;
        var y = PageHeightPt - MarginPt - (rect.Y - pageTop + rect.Height) * scale;

        sb.Append("q ");
        AppendFloat(sb, w);
        sb.Append(" 0 0 ");
        AppendFloat(sb, h);
        sb.Append(' ');
        AppendFloat(sb, x);
        sb.Append(' ');
        AppendFloat(sb, y);
        sb.Append(" cm /");
        sb.Append(name);
        sb.Append(" Do Q\n");
    }

    private static void EmitFormControlText(StringBuilder sb, LayoutBox box, float pageTop, float pageBottom, float scale)
    {
        var el = box.Element!;
        var style = box.Style;
        var rect = box.BorderRect;

        switch (el.TagName)
        {
            case "input":
            {
                var type = (el.GetAttribute("type") ?? "text").ToLowerInvariant();
                if (type == "checkbox")
                {
                    if (el.Checked)
                    {
                        EmitFillRect(sb, rect, new RgbaColor(0, 102, 204, 255), pageTop, scale);
                        EmitText(sb, "x", rect.X + 4f, rect.Y + 1f, 12f, "/F2", RgbaColor.White, pageTop, scale);
                    }
                    return;
                }
                if (type is "submit" or "button" or "reset")
                {
                    var label = string.IsNullOrEmpty(el.Value) ? (type == "submit" ? "Submit" : "Button") : el.Value;
                    EmitText(sb, label, box.ContentRect.X, box.ContentRect.Y, style.FontSize, "/F1", style.Color, pageTop, scale);
                    return;
                }
                if (type != "hidden" && type != "radio")
                {
                    var value = el.Value;
                    var text = !string.IsNullOrEmpty(value)
                        ? (type == "password" ? new string('*', value.Length) : value)
                        : (el.GetAttribute("placeholder") ?? string.Empty);
                    var color = !string.IsNullOrEmpty(value) ? style.Color : new RgbaColor(118, 118, 118, 255);
                    if (!string.IsNullOrEmpty(text))
                    {
                        EmitText(sb, text, box.ContentRect.X, box.ContentRect.Y, style.FontSize, "/F1", color, pageTop, scale);
                    }
                }
                return;
            }
            case "button":
            {
                if (box.TextLines.Count == 0 && box.Children.Count == 0)
                {
                    var label = el.TextContent.Trim();
                    if (!string.IsNullOrEmpty(label))
                    {
                        EmitText(sb, label, box.ContentRect.X, box.ContentRect.Y, style.FontSize, style.IsBold ? "/F2" : "/F1", style.Color, pageTop, scale);
                    }
                }
                return;
            }
            case "textarea":
            {
                var text = !string.IsNullOrEmpty(el.Value) ? el.Value : (el.GetAttribute("placeholder") ?? string.Empty);
                if (!string.IsNullOrEmpty(text))
                {
                    var color = !string.IsNullOrEmpty(el.Value) ? style.Color : new RgbaColor(118, 118, 118, 255);
                    var lines = text.Split('\n');
                    var lineH = Math.Max(style.LineHeight, style.FontSize * 1.25f);
                    for (var i = 0; i < lines.Length; i++)
                    {
                        var y = box.ContentRect.Y + i * lineH;
                        if (y <= pageBottom && y + lineH >= pageTop)
                        {
                            EmitText(sb, lines[i].TrimEnd('\r'), box.ContentRect.X, y, style.FontSize, "/F3", color, pageTop, scale);
                        }
                    }
                }
                return;
            }
            case "select":
            {
                var label = el.Value;
                foreach (var opt in el.DescendantElements())
                {
                    if (opt.TagName == "option" && opt.Selected)
                    {
                        label = opt.TextContent.Trim();
                        break;
                    }
                }
                if (!string.IsNullOrEmpty(label))
                {
                    EmitText(sb, label, box.ContentRect.X, box.ContentRect.Y, style.FontSize, "/F1", style.Color, pageTop, scale);
                }
                return;
            }
        }
    }

    private static void EmitFillRect(StringBuilder sb, LayoutRect rect, RgbaColor color, float pageTop, float scale)
    {
        if (rect.Width <= 0f || rect.Height <= 0f || color.A == 0) return;

        var x = MarginPt + rect.X * scale;
        var w = rect.Width * scale;
        var h = rect.Height * scale;
        var y = PageHeightPt - MarginPt - (rect.Y - pageTop + rect.Height) * scale;

        AppendColor(sb, color);
        sb.Append(" rg ");
        AppendFloat(sb, x);
        sb.Append(' ');
        AppendFloat(sb, y);
        sb.Append(' ');
        AppendFloat(sb, w);
        sb.Append(' ');
        AppendFloat(sb, h);
        sb.Append(" re f\n");
    }

    private static void EmitText(
        StringBuilder sb,
        string text,
        float docX,
        float docY,
        float fontSizePx,
        string fontKey,
        RgbaColor color,
        float pageTop,
        float scale)
    {
        var fontSizePt = Math.Max(4f, fontSizePx * scale * 0.9f);
        var x = MarginPt + docX * scale;
        var y = PageHeightPt - MarginPt - (docY - pageTop + fontSizePx * 0.95f) * scale;

        sb.Append("BT ");
        sb.Append(fontKey);
        sb.Append(' ');
        AppendFloat(sb, fontSizePt);
        sb.Append(" Tf ");
        AppendColor(sb, color);
        sb.Append(" rg ");
        AppendFloat(sb, x);
        sb.Append(' ');
        AppendFloat(sb, y);
        sb.Append(" Td (");
        AppendPdfEscaped(sb, text);
        sb.Append(") Tj ET\n");
    }

    private static void AppendColor(StringBuilder sb, RgbaColor color)
    {
        AppendFloat(sb, color.R / 255f);
        sb.Append(' ');
        AppendFloat(sb, color.G / 255f);
        sb.Append(' ');
        AppendFloat(sb, color.B / 255f);
    }

    private static void AppendFloat(StringBuilder sb, float value) =>
        sb.Append(value.ToString("0.##", CultureInfo.InvariantCulture));

    private static void AppendPdfEscaped(StringBuilder sb, string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var mapped = c switch
            {
                '\u2013' or '\u2014' or '\u2212' => '-',
                '\u2018' or '\u2019' => '\'',
                '\u201C' or '\u201D' => '"',
                '\u00A0' => ' ',
                '\u2022' => '-',
                '\u2026' => '.',
                _ => c
            };

            switch (mapped)
            {
                case '(': sb.Append("\\("); break;
                case ')': sb.Append("\\)"); break;
                case '\\': sb.Append("\\\\"); break;
                case '\r':
                case '\n': sb.Append(' '); break;
                default:
                    if ((mapped >= 32 && mapped <= 126) || (mapped >= 160 && mapped <= 255))
                        sb.Append(mapped);
                    else
                        sb.Append('?');
                    break;
            }
        }
    }

    private static bool IsVisibleBorder(string? borderStyle) =>
        !string.IsNullOrEmpty(borderStyle) &&
        !string.Equals(borderStyle, "none", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(borderStyle, "hidden", StringComparison.OrdinalIgnoreCase);

    private static void WriteAscii(Stream stream, string text) =>
        stream.Write(Encoding.ASCII.GetBytes(text));
}
