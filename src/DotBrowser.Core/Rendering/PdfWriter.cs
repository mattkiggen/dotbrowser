using System.Globalization;
using System.Text;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Layout;

namespace DotBrowser.Core.Rendering;

/// <summary>
/// Pure .NET, AOT-safe PDF 1.4 generator with paginated Letter pages, vector rectangles/borders/rules,
/// Standard-14 fonts (/Helvetica, /Helvetica-Bold, /Courier), and exact byte-offset xref table.
/// </summary>
public static class PdfWriter
{
    private const float PageWidthPt = 612f;  // US Letter width (8.5 in)
    private const float PageHeightPt = 792f; // US Letter height (11 in)
    private const float MarginPt = 36f;      // 0.5 in margins

    public static byte[] RenderPdf(LayoutTree tree, int viewportWidth, int viewportHeight)
    {
        ArgumentNullException.ThrowIfNull(tree);

        var vw = Math.Max(1f, viewportWidth);
        var usableWidthPt = PageWidthPt - MarginPt * 2f;
        var usableHeightPt = PageHeightPt - MarginPt * 2f;
        var scale = Math.Min(1f, usableWidthPt / vw);
        if (vw < usableWidthPt)
        {
            scale = usableWidthPt / vw;
        }

        var pageHeightDocPx = usableHeightPt / scale;
        var totalHeight = Math.Max(viewportHeight, tree.ContentHeight);
        var pageCount = Math.Max(1, (int)MathF.Ceiling(totalHeight / pageHeightDocPx));
        // Guard against pathological documents creating thousands of blank pages
        pageCount = Math.Min(pageCount, 200);

        // Build per-page vector + text content streams
        var pageStreams = new List<string>(pageCount);
        for (var p = 0; p < pageCount; p++)
        {
            var pageTop = p * pageHeightDocPx;
            var pageBottom = pageTop + pageHeightDocPx;
            var sb = new StringBuilder(4096);

            // Clip content to printable page area
            sb.Append("q\n");
            AppendFloat(sb, MarginPt);
            sb.Append(' ');
            AppendFloat(sb, MarginPt);
            sb.Append(' ');
            AppendFloat(sb, usableWidthPt);
            sb.Append(' ');
            AppendFloat(sb, usableHeightPt);
            sb.Append(" re W n\n");

            EmitBox(sb, tree.Root, pageTop, pageBottom, scale, pageCount > 1 || tree.Root.Style.BackgroundColor != RgbaColor.White);

            sb.Append("Q\n");
            pageStreams.Add(sb.ToString());
        }

        // Write PDF 1.4 binary with exact byte-offset xref table
        using var ms = new MemoryStream();
        WriteAscii(ms, "%PDF-1.4\n");
        // Standard 4-byte high-bit binary comment
        ms.Write([0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A]);

        // Object numbering:
        // 1: Catalog
        // 2: Pages
        // 3: Font /F1 Helvetica
        // 4: Font /F2 Helvetica-Bold
        // 5: Font /F3 Courier
        // For each page i in 0..pageCount-1:
        //   pageObjId    = 6 + i * 2
        //   contentObjId = 7 + i * 2
        var totalObjects = 5 + pageCount * 2;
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
            kidsBuilder.Append(6 + i * 2);
            kidsBuilder.Append(" 0 R");
        }
        WriteAscii(ms, $"2 0 obj\n<< /Type /Pages /Kids [{kidsBuilder}] /Count {pageCount} >>\nendobj\n");

        // 3: Helvetica
        offsets[3] = ms.Position;
        WriteAscii(ms, "3 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj\n");

        // 4: Helvetica-Bold
        offsets[4] = ms.Position;
        WriteAscii(ms, "4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>\nendobj\n");

        // 5: Courier
        offsets[5] = ms.Position;
        WriteAscii(ms, "5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>\nendobj\n");

        for (var i = 0; i < pageCount; i++)
        {
            var pageObjId = 6 + i * 2;
            var contentObjId = 7 + i * 2;
            var streamBytes = Encoding.Latin1.GetBytes(pageStreams[i]);

            offsets[pageObjId] = ms.Position;
            WriteAscii(ms,
                $"{pageObjId} 0 obj\n" +
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] " +
                $"/Resources << /Font << /F1 3 0 R /F2 4 0 R /F3 5 0 R >> >> " +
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

    private static void EmitBox(
        StringBuilder sb,
        LayoutBox box,
        float pageTop,
        float pageBottom,
        float scale,
        bool emitBackground)
    {
        var style = box.Style;
        if (style.IsHidden || style.Opacity <= 0.001f)
        {
            return;
        }

        var rect = box.BorderRect;
        var intersectsPage = rect.Bottom >= pageTop && rect.Y <= pageBottom;

        if (intersectsPage && !rect.IsEmpty)
        {
            // Filled background rectangle (skip pure white on root unless needed)
            if (emitBackground && style.BackgroundColor.A > 0)
            {
                var isRootWhite = box.Element?.TagName is "body" or "html" &&
                                  style.BackgroundColor.R == 255 &&
                                  style.BackgroundColor.G == 255 &&
                                  style.BackgroundColor.B == 255;
                if (!isRootWhite)
                {
                    EmitFillRect(sb, rect, style.BackgroundColor, pageTop, scale);
                }
            }

            // Borders / horizontal rules
            if (!box.IsInlineFragment)
            {
                if (style.BorderTopWidth > 0f && IsVisibleBorder(style.BorderTopStyle) && style.BorderTopColor.A > 0)
                {
                    EmitFillRect(sb, new LayoutRect(rect.X, rect.Y, rect.Width, style.BorderTopWidth), style.BorderTopColor, pageTop, scale);
                }
                if (style.BorderBottomWidth > 0f && IsVisibleBorder(style.BorderBottomStyle) && style.BorderBottomColor.A > 0)
                {
                    EmitFillRect(sb, new LayoutRect(rect.X, rect.Bottom - style.BorderBottomWidth, rect.Width, style.BorderBottomWidth), style.BorderBottomColor, pageTop, scale);
                }
                if (style.BorderLeftWidth > 0f && IsVisibleBorder(style.BorderLeftStyle) && style.BorderLeftColor.A > 0)
                {
                    EmitFillRect(sb, new LayoutRect(rect.X, rect.Y, style.BorderLeftWidth, rect.Height), style.BorderLeftColor, pageTop, scale);
                }
                if (style.BorderRightWidth > 0f && IsVisibleBorder(style.BorderRightStyle) && style.BorderRightColor.A > 0)
                {
                    EmitFillRect(sb, new LayoutRect(rect.Right - style.BorderRightWidth, rect.Y, style.BorderRightWidth, rect.Height), style.BorderRightColor, pageTop, scale);
                }
            }

            // Form control values / labels
            if (box.Element is not null)
            {
                EmitFormControlText(sb, box, pageTop, pageBottom, scale);
            }
        }

        // Emit inline fragment backgrounds behind text lines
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
            if (string.IsNullOrEmpty(line.Text))
            {
                continue;
            }

            if (line.Y + line.Height < pageTop || line.Y > pageBottom)
            {
                continue;
            }

            var fontKey = line.Monospace ? "/F3" : (line.Bold ? "/F2" : "/F1");
            EmitText(sb, line.Text, line.X, line.Y, line.FontSize, fontKey, line.Color, pageTop, scale);

            // Underlines & strikethroughs
            if (!string.IsNullOrEmpty(line.TextDecoration))
            {
                if (line.TextDecoration.Contains("underline", StringComparison.OrdinalIgnoreCase))
                {
                    EmitFillRect(sb, new LayoutRect(line.X, line.Y + line.FontSize * 1.05f, line.Width, Math.Max(0.75f, line.FontSize * 0.06f)), line.Color, pageTop, scale);
                }
                if (line.TextDecoration.Contains("line-through", StringComparison.OrdinalIgnoreCase))
                {
                    EmitFillRect(sb, new LayoutRect(line.X, line.Y + line.FontSize * 0.6f, line.Width, Math.Max(0.75f, line.FontSize * 0.06f)), line.Color, pageTop, scale);
                }
            }
        }

        // Children (skip inline fragments already emitted above)
        for (var i = 0; i < box.Children.Count; i++)
        {
            var child = box.Children[i];
            if (!child.IsInlineFragment)
            {
                EmitBox(sb, child, pageTop, pageBottom, scale, emitBackground: true);
            }
        }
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
                        var fontKey = style.IsBold ? "/F2" : "/F1";
                        EmitText(sb, label, box.ContentRect.X, box.ContentRect.Y, style.FontSize, fontKey, style.Color, pageTop, scale);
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
        if (rect.Width <= 0f || rect.Height <= 0f || color.A == 0)
        {
            return;
        }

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
        // PDF text Y is the baseline measured upward from bottom of page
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

    private static void AppendFloat(StringBuilder sb, float value)
    {
        sb.Append(value.ToString("0.##", CultureInfo.InvariantCulture));
    }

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
                case '(':
                    sb.Append("\\(");
                    break;
                case ')':
                    sb.Append("\\)");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\r':
                case '\n':
                    sb.Append(' ');
                    break;
                default:
                    if (mapped >= 32 && mapped <= 126)
                    {
                        sb.Append(mapped);
                    }
                    else if (mapped >= 160 && mapped <= 255)
                    {
                        sb.Append(mapped);
                    }
                    else
                    {
                        sb.Append('?');
                    }
                    break;
            }
        }
    }

    private static bool IsVisibleBorder(string? borderStyle) =>
        !string.IsNullOrEmpty(borderStyle) &&
        !string.Equals(borderStyle, "none", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(borderStyle, "hidden", StringComparison.OrdinalIgnoreCase);

    private static void WriteAscii(Stream stream, string text)
    {
        stream.Write(Encoding.ASCII.GetBytes(text));
    }
}
