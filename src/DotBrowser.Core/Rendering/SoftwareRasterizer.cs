using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Layout;

namespace DotBrowser.Core.Rendering;

public sealed record RasterImage(byte[] RgbaPixels, int Width, int Height);

public static class SoftwareRasterizer
{
    public const int MaxFullPageHeight = 16384;

    public static RasterImage Render(
        LayoutTree tree,
        int viewportWidth,
        int viewportHeight,
        bool fullPage = false,
        LayoutRect? clip = null,
        IReadOnlyDictionary<DomElement, RasterImage>? images = null)
    {
        ArgumentNullException.ThrowIfNull(tree);

        var vw = Math.Max(1, viewportWidth);
        var vh = Math.Max(1, viewportHeight);

        var canvasWidth = vw;
        var canvasHeight = fullPage
            ? Math.Clamp((int)MathF.Ceiling(Math.Max(vh, tree.ContentHeight)), 1, MaxFullPageHeight)
            : vh;

        var originX = 0;
        var originY = 0;
        var outWidth = canvasWidth;
        var outHeight = canvasHeight;

        if (clip.HasValue)
        {
            var c = clip.Value;
            var x0 = Math.Clamp((int)MathF.Floor(c.X), 0, canvasWidth);
            var y0 = Math.Clamp((int)MathF.Floor(c.Y), 0, canvasHeight);
            var x1 = Math.Clamp((int)MathF.Ceiling(c.Right), x0, canvasWidth);
            var y1 = Math.Clamp((int)MathF.Ceiling(c.Bottom), y0, canvasHeight);
            originX = x0;
            originY = y0;
            outWidth = Math.Max(1, x1 - x0);
            outHeight = Math.Max(1, y1 - y0);
        }

        var pixels = new byte[checked(outWidth * outHeight * 4)];
        var ctx = new DrawContext(pixels, outWidth, outHeight, originX, originY);

        var baseBg = tree.Root.Style.BackgroundColor.A > 0
            ? tree.Root.Style.BackgroundColor
            : RgbaColor.White;
        ctx.Clear(baseBg);

        var rootClip = new LayoutRect(originX, originY, outWidth, outHeight);
        PaintBox(ctx, tree.Root, rootClip, inheritedOpacity: 1f, images);

        return new RasterImage(pixels, outWidth, outHeight);
    }

    private static void PaintBox(
        DrawContext ctx,
        LayoutBox box,
        LayoutRect currentClip,
        float inheritedOpacity,
        IReadOnlyDictionary<DomElement, RasterImage>? images)
    {
        var style = box.Style;
        if (style.IsHidden)
        {
            return;
        }

        var opacity = Math.Clamp(inheritedOpacity * style.Opacity, 0f, 1f);
        if (opacity <= 0.001f)
        {
            return;
        }

        var borderRect = box.BorderRect;
        var hasOuterShadow = style.BoxShadows.Count > 0;
        if (!hasOuterShadow && !borderRect.IsEmpty && !borderRect.Intersects(currentClip) && box.Children.Count == 0)
        {
            return;
        }

        // 1. Outer box-shadows (painted behind box background)
        if (!box.IsInlineFragment && !borderRect.IsEmpty && hasOuterShadow)
        {
            for (var i = style.BoxShadows.Count - 1; i >= 0; i--)
            {
                var shadow = style.BoxShadows[i];
                if (!shadow.Inset)
                {
                    ctx.DrawOuterBoxShadow(borderRect, style.BorderRadius, shadow, opacity, currentClip);
                }
            }
        }

        // 2. Background color & linear-gradient
        if (!box.IsInlineFragment && !borderRect.IsEmpty)
        {
            if (style.BackgroundColor.A > 0)
            {
                var bg = ApplyOpacity(style.BackgroundColor, opacity);
                if (style.BorderRadius > 0.5f) ctx.FillRoundedRect(borderRect, style.BorderRadius, bg, currentClip);
                else ctx.FillRect(borderRect, bg, currentClip);
            }

            if (style.BackgroundGradient is { Stops.Count: >= 2 } grad)
            {
                ctx.FillLinearGradient(borderRect, style.BorderRadius, grad, opacity, currentClip);
            }

            // Inset box-shadows
            if (hasOuterShadow)
            {
                for (var i = 0; i < style.BoxShadows.Count; i++)
                {
                    var shadow = style.BoxShadows[i];
                    if (shadow.Inset)
                    {
                        ctx.DrawInsetBoxShadow(borderRect, style.BorderRadius, shadow, opacity, currentClip);
                    }
                }
            }
        }

        // 3. Borders
        if (!box.IsInlineFragment && !borderRect.IsEmpty)
        {
            DrawBorders(ctx, borderRect, style, opacity, currentClip);
        }

        // 4. Form controls & replaced elements (<img>)
        if (box.Element is not null && IsSpecialPaintedElement(box.Element))
        {
            PaintSpecialElement(ctx, box, opacity, currentClip, images);
        }

        var childClip = currentClip;
        if (style.Overflow is "hidden" or "clip" && !borderRect.IsEmpty)
        {
            childClip = IntersectRect(currentClip, box.PaddingRect);
            if (childClip.IsEmpty)
            {
                return;
            }
        }

        // 5. Inline fragment backgrounds behind text lines
        for (var i = 0; i < box.Children.Count; i++)
        {
            var child = box.Children[i];
            if (child.IsInlineFragment && !child.Style.IsHidden && !child.BorderRect.IsEmpty)
            {
                if (child.Style.BackgroundColor.A > 0)
                {
                    ctx.FillRect(child.BorderRect, ApplyOpacity(child.Style.BackgroundColor, opacity * child.Style.Opacity), childClip);
                }
                if (child.Style.BackgroundGradient is { Stops.Count: >= 2 } ig)
                {
                    ctx.FillLinearGradient(child.BorderRect, child.Style.BorderRadius, ig, opacity * child.Style.Opacity, childClip);
                }
            }
        }

        // 6. List marker
        if (!string.IsNullOrEmpty(box.ListMarker))
        {
            var markerColor = ApplyOpacity(style.Color, opacity);
            ctx.DrawText(box.ListMarker, box.ListMarkerX, box.ListMarkerY, style.FontSize, style.IsBold, style.IsItalic, markerColor, childClip, fontFamily: style.FontFamily);
        }

        // 7. Text lines
        for (var i = 0; i < box.TextLines.Count; i++)
        {
            var line = box.TextLines[i];
            if (string.IsNullOrEmpty(line.Text)) continue;

            var textColor = ApplyOpacity(line.Color, opacity);
            ctx.DrawText(line.Text, line.X, line.Y, line.FontSize, line.Bold, line.Italic, textColor, childClip, line.Monospace, line.FontFamily);

            if (!string.IsNullOrEmpty(line.TextDecoration) &&
                !string.Equals(line.TextDecoration, "none", StringComparison.OrdinalIgnoreCase))
            {
                var asc = FontRegistry.GetAscender(line.FontSize, line.Bold, line.Italic, line.Monospace, line.FontFamily);
                var baselineY = line.Y + asc;
                var thickness = Math.Max(1f, MathF.Round(line.FontSize / 15f));
                if (line.TextDecoration.Contains("underline", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.FillRect(new LayoutRect(line.X, baselineY + Math.Max(1.5f, line.FontSize * 0.12f), line.Width, thickness), textColor, childClip);
                }
                if (line.TextDecoration.Contains("line-through", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.FillRect(new LayoutRect(line.X, baselineY - line.FontSize * 0.30f, line.Width, thickness), textColor, childClip);
                }
            }
        }

        // 8. Children sorted by ZIndex (ascending, stable DOM order)
        var ordered = LayoutBox.GetPaintOrderedChildren(box.Children);
        for (var i = 0; i < ordered.Count; i++)
        {
            var child = ordered[i];
            if (!child.IsInlineFragment)
            {
                PaintBox(ctx, child, childClip, opacity, images);
            }
        }
    }

    private static bool IsSpecialPaintedElement(DomElement el) =>
        el.TagName is "input" or "button" or "textarea" or "select" or "img";

    private static void PaintSpecialElement(
        DrawContext ctx,
        LayoutBox box,
        float opacity,
        LayoutRect clip,
        IReadOnlyDictionary<DomElement, RasterImage>? images)
    {
        var el = box.Element!;
        var style = box.Style;
        var rect = box.BorderRect;
        if (rect.IsEmpty) return;

        switch (el.TagName)
        {
            case "input":
            {
                var type = (el.GetAttribute("type") ?? "text").ToLowerInvariant();
                if (type == "hidden") return;

                if (type == "checkbox")
                {
                    var boxColor = ApplyOpacity(el.Checked ? new RgbaColor(0, 102, 204, 255) : RgbaColor.White, opacity);
                    var borderColor = ApplyOpacity(el.Checked ? new RgbaColor(0, 82, 164, 255) : new RgbaColor(118, 118, 118, 255), opacity);
                    ctx.FillRoundedRect(rect, 2f, boxColor, clip);
                    ctx.StrokeRect(rect, 1f, borderColor, clip);
                    if (el.Checked)
                    {
                        DrawCheckmark(ctx, rect, ApplyOpacity(RgbaColor.White, opacity), clip);
                    }
                    return;
                }

                if (type == "radio")
                {
                    var radius = Math.Min(rect.Width, rect.Height) * 0.5f;
                    var fill = ApplyOpacity(RgbaColor.White, opacity);
                    var border = ApplyOpacity(el.Checked ? new RgbaColor(0, 102, 204, 255) : new RgbaColor(118, 118, 118, 255), opacity);
                    ctx.FillRoundedRect(rect, radius, fill, clip);
                    ctx.StrokeRoundedRect(rect, radius, 1f, border, clip);
                    if (el.Checked)
                    {
                        var inset = Math.Max(3f, radius * 0.45f);
                        var inner = new LayoutRect(rect.X + inset, rect.Y + inset, Math.Max(2f, rect.Width - inset * 2f), Math.Max(2f, rect.Height - inset * 2f));
                        ctx.FillRoundedRect(inner, Math.Min(inner.Width, inner.Height) * 0.5f, border, clip);
                    }
                    return;
                }

                if (type is "submit" or "button" or "reset")
                {
                    var label = el.Value;
                    if (string.IsNullOrEmpty(label))
                    {
                        label = type switch { "submit" => "Submit", "reset" => "Reset", _ => "Button" };
                    }
                    var bg = style.BackgroundColor.A > 0 ? style.BackgroundColor : new RgbaColor(239, 239, 239, 255);
                    ctx.FillRoundedRect(rect, Math.Max(2f, style.BorderRadius), ApplyOpacity(bg, opacity), clip);
                    DrawBorders(ctx, rect, style, opacity, clip);
                    var textW = FontRegistry.MeasureTextWidth(label, style.FontSize, style.IsBold, style.IsItalic, fontFamily: style.FontFamily);
                    var asc = FontRegistry.GetAscender(style.FontSize, style.IsBold, style.IsItalic, fontFamily: style.FontFamily);
                    var tx = rect.X + Math.Max(4f, (rect.Width - textW) * 0.5f);
                    var ty = rect.Y + (rect.Height - 1.28f * asc) * 0.5f;
                    ctx.DrawText(label, tx, ty, style.FontSize, style.IsBold, style.IsItalic, ApplyOpacity(style.Color, opacity), IntersectRect(clip, box.PaddingRect), fontFamily: style.FontFamily);
                    return;
                }

                var value = el.Value;
                var display = !string.IsNullOrEmpty(value)
                    ? (type == "password" ? new string('*', value.Length) : value)
                    : (el.GetAttribute("placeholder") ?? string.Empty);
                var color = !string.IsNullOrEmpty(value) ? style.Color : new RgbaColor(118, 118, 118, 255);
                if (!string.IsNullOrEmpty(display))
                {
                    var asc = FontRegistry.GetAscender(style.FontSize, style.IsBold, style.IsItalic, fontFamily: style.FontFamily);
                    var ty = rect.Y + (rect.Height - 1.28f * asc) * 0.5f;
                    ctx.DrawText(display, box.ContentRect.X, ty, style.FontSize, style.IsBold, style.IsItalic, ApplyOpacity(color, opacity), IntersectRect(clip, box.PaddingRect), fontFamily: style.FontFamily);
                }
                return;
            }

            case "button":
            {
                if (box.TextLines.Count == 0 && box.Children.Count == 0)
                {
                    var label = CollapseWhitespace(el.TextContent);
                    if (!string.IsNullOrEmpty(label))
                    {
                        var textW = FontRegistry.MeasureTextWidth(label, style.FontSize, style.IsBold, style.IsItalic, fontFamily: style.FontFamily);
                        var asc = FontRegistry.GetAscender(style.FontSize, style.IsBold, style.IsItalic, fontFamily: style.FontFamily);
                        var tx = rect.X + Math.Max(4f, (rect.Width - textW) * 0.5f);
                        var ty = rect.Y + (rect.Height - 1.28f * asc) * 0.5f;
                        ctx.DrawText(label, tx, ty, style.FontSize, style.IsBold, style.IsItalic, ApplyOpacity(style.Color, opacity), IntersectRect(clip, box.PaddingRect), fontFamily: style.FontFamily);
                    }
                }
                return;
            }

            case "textarea":
            {
                var value = el.Value;
                var display = !string.IsNullOrEmpty(value) ? value : (el.GetAttribute("placeholder") ?? string.Empty);
                var color = !string.IsNullOrEmpty(value) ? style.Color : new RgbaColor(118, 118, 118, 255);
                if (!string.IsNullOrEmpty(display))
                {
                    var textClip = IntersectRect(clip, box.PaddingRect);
                    var lineH = Math.Max(style.LineHeight, FontRegistry.GetLineHeight(style.FontSize, 1.25f, style.IsBold, style.IsItalic, fontFamily: style.FontFamily));
                    var lines = display.Split('\n');
                    for (var i = 0; i < lines.Length; i++)
                    {
                        var y = box.ContentRect.Y + i * lineH;
                        if (y > box.PaddingRect.Bottom) break;
                        ctx.DrawText(lines[i].TrimEnd('\r'), box.ContentRect.X, y, style.FontSize, style.IsBold, style.IsItalic, ApplyOpacity(color, opacity), textClip, fontFamily: style.FontFamily);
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
                var asc = FontRegistry.GetAscender(style.FontSize, style.IsBold, style.IsItalic, fontFamily: style.FontFamily);
                var ty = rect.Y + (rect.Height - 1.28f * asc) * 0.5f;
                if (!string.IsNullOrEmpty(label))
                {
                    ctx.DrawText(label, box.ContentRect.X, ty, style.FontSize, style.IsBold, style.IsItalic, ApplyOpacity(style.Color, opacity), IntersectRect(clip, box.PaddingRect), fontFamily: style.FontFamily);
                }
                var arrowColor = ApplyOpacity(new RgbaColor(80, 80, 80, 255), opacity);
                var ax = rect.Right - 14f;
                var ay = rect.Y + rect.Height * 0.5f - 2f;
                for (var row = 0; row < 4; row++)
                {
                    ctx.FillRect(new LayoutRect(ax + row, ay + row, 7f - row * 2f, 1f), arrowColor, clip);
                }
                return;
            }

            case "img":
            {
                if (images is not null && images.TryGetValue(el, out var decoded) && decoded.Width > 0 && decoded.Height > 0)
                {
                    ctx.DrawImageBilinear(decoded, box.ContentRect.IsEmpty ? rect : box.ContentRect, opacity, clip);
                    return;
                }

                // Fallback placeholder
                var placeholderBg = ApplyOpacity(new RgbaColor(242, 244, 247, 255), opacity);
                var placeholderBorder = ApplyOpacity(new RgbaColor(200, 204, 210, 255), opacity);
                if (style.BackgroundColor.A == 0) ctx.FillRect(rect, placeholderBg, clip);
                ctx.StrokeRect(rect, 1f, placeholderBorder, clip);

                var alt = el.GetAttribute("alt");
                if (!string.IsNullOrEmpty(alt))
                {
                    ctx.DrawText(alt, rect.X + 4f, rect.Y + 4f, Math.Min(12f, style.FontSize), false, false, ApplyOpacity(new RgbaColor(90, 96, 106, 255), opacity), IntersectRect(clip, rect));
                }
                return;
            }
        }
    }

    private static void DrawCheckmark(DrawContext ctx, LayoutRect rect, RgbaColor color, LayoutRect clip)
    {
        var x1 = rect.X + rect.Width * 0.22f;
        var y1 = rect.Y + rect.Height * 0.52f;
        var x2 = rect.X + rect.Width * 0.42f;
        var y2 = rect.Y + rect.Height * 0.74f;
        var x3 = rect.X + rect.Width * 0.80f;
        var y3 = rect.Y + rect.Height * 0.28f;
        ctx.DrawLine(x1, y1, x2, y2, 2f, color, clip);
        ctx.DrawLine(x2, y2, x3, y3, 2f, color, clip);
    }

    private static void DrawBorders(DrawContext ctx, LayoutRect rect, ComputedStyle style, float opacity, LayoutRect clip)
    {
        if (style.BorderRadius > 0.5f &&
            style.BorderTopWidth > 0f &&
            HasVisibleBorder(style.BorderTopStyle) &&
            style.BorderTopWidth == style.BorderRightWidth &&
            style.BorderTopWidth == style.BorderBottomWidth &&
            style.BorderTopWidth == style.BorderLeftWidth)
        {
            ctx.StrokeRoundedRect(rect, style.BorderRadius, style.BorderTopWidth, ApplyOpacity(style.BorderTopColor, opacity), clip);
            return;
        }

        if (style.BorderTopWidth > 0f && HasVisibleBorder(style.BorderTopStyle) && style.BorderTopColor.A > 0)
            ctx.FillRect(new LayoutRect(rect.X, rect.Y, rect.Width, style.BorderTopWidth), ApplyOpacity(style.BorderTopColor, opacity), clip);
        if (style.BorderBottomWidth > 0f && HasVisibleBorder(style.BorderBottomStyle) && style.BorderBottomColor.A > 0)
            ctx.FillRect(new LayoutRect(rect.X, rect.Bottom - style.BorderBottomWidth, rect.Width, style.BorderBottomWidth), ApplyOpacity(style.BorderBottomColor, opacity), clip);
        if (style.BorderLeftWidth > 0f && HasVisibleBorder(style.BorderLeftStyle) && style.BorderLeftColor.A > 0)
            ctx.FillRect(new LayoutRect(rect.X, rect.Y, style.BorderLeftWidth, rect.Height), ApplyOpacity(style.BorderLeftColor, opacity), clip);
        if (style.BorderRightWidth > 0f && HasVisibleBorder(style.BorderRightStyle) && style.BorderRightColor.A > 0)
            ctx.FillRect(new LayoutRect(rect.Right - style.BorderRightWidth, rect.Y, style.BorderRightWidth, rect.Height), ApplyOpacity(style.BorderRightColor, opacity), clip);
    }

    private static bool HasVisibleBorder(string? borderStyle) =>
        !string.IsNullOrEmpty(borderStyle) &&
        !string.Equals(borderStyle, "none", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(borderStyle, "hidden", StringComparison.OrdinalIgnoreCase);

    private static string CollapseWhitespace(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var sb = new System.Text.StringBuilder(input.Length);
        var inSpace = false;
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (char.IsWhiteSpace(c))
            {
                if (!inSpace) { sb.Append(' '); inSpace = true; }
            }
            else
            {
                sb.Append(c);
                inSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static RgbaColor ApplyOpacity(RgbaColor color, float opacity) =>
        opacity >= 0.999f
            ? color
            : new RgbaColor(color.R, color.G, color.B, (byte)Math.Clamp(MathF.Round(color.A * opacity), 0f, 255f));

    private static LayoutRect IntersectRect(LayoutRect a, LayoutRect b)
    {
        var x0 = Math.Max(a.X, b.X);
        var y0 = Math.Max(a.Y, b.Y);
        var x1 = Math.Min(a.Right, b.Right);
        var y1 = Math.Min(a.Bottom, b.Bottom);
        return x1 > x0 && y1 > y0 ? new LayoutRect(x0, y0, x1 - x0, y1 - y0) : LayoutRect.Empty;
    }

    private sealed class DrawContext
    {
        private readonly byte[] _pixels;
        private readonly int _width;
        private readonly int _height;
        private readonly int _originX;
        private readonly int _originY;

        public DrawContext(byte[] pixels, int width, int height, int originX, int originY)
        {
            _pixels = pixels;
            _width = width;
            _height = height;
            _originX = originX;
            _originY = originY;
        }

        public void Clear(RgbaColor color)
        {
            for (var i = 0; i < _pixels.Length; i += 4)
            {
                _pixels[i] = color.R;
                _pixels[i + 1] = color.G;
                _pixels[i + 2] = color.B;
                _pixels[i + 3] = color.A;
            }
        }

        public void BlendPixel(int docX, int docY, RgbaColor color)
        {
            var lx = docX - _originX;
            var ly = docY - _originY;
            if ((uint)lx >= (uint)_width || (uint)ly >= (uint)_height || color.A == 0) return;

            var idx = (ly * _width + lx) * 4;
            if (color.A == 255)
            {
                _pixels[idx] = color.R;
                _pixels[idx + 1] = color.G;
                _pixels[idx + 2] = color.B;
                _pixels[idx + 3] = 255;
                return;
            }

            var srcA = color.A / 255f;
            var dstA = _pixels[idx + 3] / 255f;
            var outA = srcA + dstA * (1f - srcA);
            if (outA <= 0.0001f) return;

            var invOutA = 1f / outA;
            _pixels[idx] = (byte)Math.Clamp((color.R * srcA + _pixels[idx] * dstA * (1f - srcA)) * invOutA, 0f, 255f);
            _pixels[idx + 1] = (byte)Math.Clamp((color.G * srcA + _pixels[idx + 1] * dstA * (1f - srcA)) * invOutA, 0f, 255f);
            _pixels[idx + 2] = (byte)Math.Clamp((color.B * srcA + _pixels[idx + 2] * dstA * (1f - srcA)) * invOutA, 0f, 255f);
            _pixels[idx + 3] = (byte)Math.Clamp(outA * 255f, 0f, 255f);
        }

        public void FillRect(LayoutRect rect, RgbaColor color, LayoutRect clip)
        {
            var clipped = IntersectRect(rect, clip);
            if (clipped.IsEmpty || color.A == 0) return;

            var x0 = Math.Max(_originX, (int)MathF.Floor(clipped.X));
            var y0 = Math.Max(_originY, (int)MathF.Floor(clipped.Y));
            var x1 = Math.Min(_originX + _width, (int)MathF.Ceiling(clipped.Right));
            var y1 = Math.Min(_originY + _height, (int)MathF.Ceiling(clipped.Bottom));

            if (color.A == 255)
            {
                for (var y = y0; y < y1; y++)
                {
                    var rowBase = ((y - _originY) * _width - _originX) * 4;
                    for (var x = x0; x < x1; x++)
                    {
                        var idx = rowBase + x * 4;
                        _pixels[idx] = color.R;
                        _pixels[idx + 1] = color.G;
                        _pixels[idx + 2] = color.B;
                        _pixels[idx + 3] = 255;
                    }
                }
            }
            else
            {
                for (var y = y0; y < y1; y++)
                {
                    for (var x = x0; x < x1; x++)
                    {
                        BlendPixel(x, y, color);
                    }
                }
            }
        }

        public void FillRoundedRect(LayoutRect rect, float radius, RgbaColor color, LayoutRect clip)
        {
            if (radius <= 0.5f) { FillRect(rect, color, clip); return; }

            var clipped = IntersectRect(rect, clip);
            if (clipped.IsEmpty || color.A == 0) return;

            var r = Math.Min(radius, Math.Min(rect.Width, rect.Height) * 0.5f);
            var x0 = Math.Max(_originX, (int)MathF.Floor(clipped.X));
            var y0 = Math.Max(_originY, (int)MathF.Floor(clipped.Y));
            var x1 = Math.Min(_originX + _width, (int)MathF.Ceiling(clipped.Right));
            var y1 = Math.Min(_originY + _height, (int)MathF.Ceiling(clipped.Bottom));

            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var d = RoundedBoxDistance(x + 0.5f, y + 0.5f, rect, r);
                    if (d < 0.5f)
                    {
                        var cov = Math.Clamp(0.5f - d, 0f, 1f);
                        BlendPixel(x, y, ApplyOpacity(color, cov));
                    }
                }
            }
        }

        public void FillLinearGradient(LayoutRect rect, float radius, CssLinearGradient gradient, float opacity, LayoutRect clip)
        {
            var clipped = IntersectRect(rect, clip);
            if (clipped.IsEmpty || gradient.Stops.Count < 2) return;

            var rad = gradient.AngleDeg * MathF.PI / 180f;
            var dx = MathF.Sin(rad);
            var dy = -MathF.Cos(rad);
            var halfLen = Math.Max(0.001f, 0.5f * (MathF.Abs(dx) * rect.Width + MathF.Abs(dy) * rect.Height));
            var cx = rect.X + rect.Width * 0.5f;
            var cy = rect.Y + rect.Height * 0.5f;
            var r = Math.Min(radius, Math.Min(rect.Width, rect.Height) * 0.5f);

            var x0 = Math.Max(_originX, (int)MathF.Floor(clipped.X));
            var y0 = Math.Max(_originY, (int)MathF.Floor(clipped.Y));
            var x1 = Math.Min(_originX + _width, (int)MathF.Ceiling(clipped.Right));
            var y1 = Math.Min(_originY + _height, (int)MathF.Ceiling(clipped.Bottom));

            for (var y = y0; y < y1; y++)
            {
                var py = y + 0.5f;
                for (var x = x0; x < x1; x++)
                {
                    var px = x + 0.5f;
                    var cov = 1f;
                    if (r > 0.5f)
                    {
                        var d = RoundedBoxDistance(px, py, rect, r);
                        if (d >= 0.5f) continue;
                        cov = Math.Clamp(0.5f - d, 0f, 1f);
                    }

                    var proj = (px - cx) * dx + (py - cy) * dy;
                    var t = Math.Clamp((proj + halfLen) / (2f * halfLen), 0f, 1f);
                    var color = SampleGradient(gradient.Stops, t);
                    BlendPixel(x, y, ApplyOpacity(color, opacity * cov));
                }
            }
        }

        private static RgbaColor SampleGradient(IReadOnlyList<(RgbaColor Color, float Stop)> stops, float t)
        {
            if (t <= stops[0].Stop) return stops[0].Color;
            var last = stops[^1];
            if (t >= last.Stop) return last.Color;

            for (var i = 0; i < stops.Count - 1; i++)
            {
                var a = stops[i];
                var b = stops[i + 1];
                if (t >= a.Stop && t <= b.Stop)
                {
                    var span = b.Stop - a.Stop;
                    var f = span > 0.0001f ? (t - a.Stop) / span : 0f;
                    return new RgbaColor(
                        (byte)Math.Clamp(a.Color.R + (b.Color.R - a.Color.R) * f, 0f, 255f),
                        (byte)Math.Clamp(a.Color.G + (b.Color.G - a.Color.G) * f, 0f, 255f),
                        (byte)Math.Clamp(a.Color.B + (b.Color.B - a.Color.B) * f, 0f, 255f),
                        (byte)Math.Clamp(a.Color.A + (b.Color.A - a.Color.A) * f, 0f, 255f));
                }
            }
            return last.Color;
        }

        public void DrawOuterBoxShadow(LayoutRect boxRect, float borderRadius, CssBoxShadow shadow, float opacity, LayoutRect clip)
        {
            if (shadow.Color.A == 0) return;

            var sRect = new LayoutRect(
                boxRect.X + shadow.OffsetX - shadow.SpreadRadius,
                boxRect.Y + shadow.OffsetY - shadow.SpreadRadius,
                Math.Max(0f, boxRect.Width + shadow.SpreadRadius * 2f),
                Math.Max(0f, boxRect.Height + shadow.SpreadRadius * 2f));
            if (sRect.IsEmpty) return;

            var blur = Math.Max(0f, shadow.BlurRadius);
            var pad = MathF.Ceiling(blur);
            var bounds = new LayoutRect(sRect.X - pad, sRect.Y - pad, sRect.Width + pad * 2f, sRect.Height + pad * 2f);
            var clipped = IntersectRect(bounds, clip);
            if (clipped.IsEmpty) return;

            var sr = Math.Min(Math.Max(0f, borderRadius + shadow.SpreadRadius), Math.Min(sRect.Width, sRect.Height) * 0.5f);
            var x0 = Math.Max(_originX, (int)MathF.Floor(clipped.X));
            var y0 = Math.Max(_originY, (int)MathF.Floor(clipped.Y));
            var x1 = Math.Min(_originX + _width, (int)MathF.Ceiling(clipped.Right));
            var y1 = Math.Min(_originY + _height, (int)MathF.Ceiling(clipped.Bottom));
            var sigma = Math.Max(0.5f, blur * 0.5f);

            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var d = RoundedBoxDistance(x + 0.5f, y + 0.5f, sRect, sr);
                    float alpha;
                    if (blur <= 0.5f)
                    {
                        alpha = d <= 0f ? 1f : 0f;
                    }
                    else if (d <= -blur)
                    {
                        alpha = 1f;
                    }
                    else if (d >= blur)
                    {
                        alpha = 0f;
                    }
                    else
                    {
                        // Smooth falloff approximating Gaussian blur
                        var u = (d + blur) / (2f * blur); // 0 inside, 1 outside
                        alpha = (1f - u) * (1f - u) * MathF.Exp(-MathF.Max(0f, d) * 0.25f / sigma);
                    }

                    if (alpha > 0.002f)
                    {
                        BlendPixel(x, y, ApplyOpacity(shadow.Color, opacity * alpha));
                    }
                }
            }
        }

        public void DrawInsetBoxShadow(LayoutRect boxRect, float borderRadius, CssBoxShadow shadow, float opacity, LayoutRect clip)
        {
            if (shadow.Color.A == 0 || shadow.BlurRadius <= 0f && shadow.OffsetX == 0f && shadow.OffsetY == 0f && shadow.SpreadRadius == 0f) return;

            var clipped = IntersectRect(boxRect, clip);
            if (clipped.IsEmpty) return;

            var innerRect = new LayoutRect(
                boxRect.X + shadow.OffsetX + shadow.SpreadRadius,
                boxRect.Y + shadow.OffsetY + shadow.SpreadRadius,
                Math.Max(0f, boxRect.Width - shadow.SpreadRadius * 2f),
                Math.Max(0f, boxRect.Height - shadow.SpreadRadius * 2f));
            var r = Math.Min(borderRadius, Math.Min(boxRect.Width, boxRect.Height) * 0.5f);
            var ir = Math.Min(Math.Max(0f, borderRadius - shadow.SpreadRadius), Math.Min(innerRect.Width, innerRect.Height) * 0.5f);
            var blur = Math.Max(1f, shadow.BlurRadius);

            var x0 = Math.Max(_originX, (int)MathF.Floor(clipped.X));
            var y0 = Math.Max(_originY, (int)MathF.Floor(clipped.Y));
            var x1 = Math.Min(_originX + _width, (int)MathF.Ceiling(clipped.Right));
            var y1 = Math.Min(_originY + _height, (int)MathF.Ceiling(clipped.Bottom));

            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    if (RoundedBoxDistance(x + 0.5f, y + 0.5f, boxRect, r) > 0f) continue;
                    var dInner = RoundedBoxDistance(x + 0.5f, y + 0.5f, innerRect, ir);
                    if (dInner <= -blur) continue;
                    var alpha = Math.Clamp((dInner + blur) / blur, 0f, 1f);
                    BlendPixel(x, y, ApplyOpacity(shadow.Color, opacity * alpha * alpha));
                }
            }
        }

        public void DrawImageBilinear(RasterImage image, LayoutRect dest, float opacity, LayoutRect clip)
        {
            var clipped = IntersectRect(dest, clip);
            if (clipped.IsEmpty || dest.Width <= 0f || dest.Height <= 0f) return;

            var srcW = image.Width;
            var srcH = image.Height;
            var src = image.RgbaPixels;
            if (src.Length < srcW * srcH * 4) return;

            var x0 = Math.Max(_originX, (int)MathF.Floor(clipped.X));
            var y0 = Math.Max(_originY, (int)MathF.Floor(clipped.Y));
            var x1 = Math.Min(_originX + _width, (int)MathF.Ceiling(clipped.Right));
            var y1 = Math.Min(_originY + _height, (int)MathF.Ceiling(clipped.Bottom));

            for (var y = y0; y < y1; y++)
            {
                var v = ((y + 0.5f - dest.Y) / dest.Height) * srcH - 0.5f;
                v = Math.Clamp(v, 0f, srcH - 1f);
                var sy0 = (int)MathF.Floor(v);
                var sy1 = Math.Min(srcH - 1, sy0 + 1);
                var fy = v - sy0;

                for (var x = x0; x < x1; x++)
                {
                    var u = ((x + 0.5f - dest.X) / dest.Width) * srcW - 0.5f;
                    u = Math.Clamp(u, 0f, srcW - 1f);
                    var sx0 = (int)MathF.Floor(u);
                    var sx1 = Math.Min(srcW - 1, sx0 + 1);
                    var fx = u - sx0;

                    var i00 = (sy0 * srcW + sx0) * 4;
                    var i10 = (sy0 * srcW + sx1) * 4;
                    var i01 = (sy1 * srcW + sx0) * 4;
                    var i11 = (sy1 * srcW + sx1) * 4;

                    var w00 = (1f - fx) * (1f - fy);
                    var w10 = fx * (1f - fy);
                    var w01 = (1f - fx) * fy;
                    var w11 = fx * fy;

                    var r = (byte)Math.Clamp(src[i00] * w00 + src[i10] * w10 + src[i01] * w01 + src[i11] * w11, 0f, 255f);
                    var g = (byte)Math.Clamp(src[i00 + 1] * w00 + src[i10 + 1] * w10 + src[i01 + 1] * w01 + src[i11 + 1] * w11, 0f, 255f);
                    var b = (byte)Math.Clamp(src[i00 + 2] * w00 + src[i10 + 2] * w10 + src[i01 + 2] * w01 + src[i11 + 2] * w11, 0f, 255f);
                    var a = (byte)Math.Clamp((src[i00 + 3] * w00 + src[i10 + 3] * w10 + src[i01 + 3] * w01 + src[i11 + 3] * w11) * opacity, 0f, 255f);

                    BlendPixel(x, y, new RgbaColor(r, g, b, a));
                }
            }
        }

        public void StrokeRect(LayoutRect rect, float thickness, RgbaColor color, LayoutRect clip)
        {
            var t = Math.Max(1f, thickness);
            FillRect(new LayoutRect(rect.X, rect.Y, rect.Width, t), color, clip);
            FillRect(new LayoutRect(rect.X, rect.Bottom - t, rect.Width, t), color, clip);
            FillRect(new LayoutRect(rect.X, rect.Y, t, rect.Height), color, clip);
            FillRect(new LayoutRect(rect.Right - t, rect.Y, t, rect.Height), color, clip);
        }

        public void StrokeRoundedRect(LayoutRect rect, float radius, float thickness, RgbaColor color, LayoutRect clip)
        {
            var clipped = IntersectRect(rect, clip);
            if (clipped.IsEmpty || color.A == 0) return;

            var r = Math.Min(radius, Math.Min(rect.Width, rect.Height) * 0.5f);
            var t = Math.Max(1f, thickness);
            var x0 = Math.Max(_originX, (int)MathF.Floor(clipped.X));
            var y0 = Math.Max(_originY, (int)MathF.Floor(clipped.Y));
            var x1 = Math.Min(_originX + _width, (int)MathF.Ceiling(clipped.Right));
            var y1 = Math.Min(_originY + _height, (int)MathF.Ceiling(clipped.Bottom));

            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    var d = RoundedBoxDistance(x + 0.5f, y + 0.5f, rect, r);
                    if (d <= 0f && d >= -t)
                    {
                        BlendPixel(x, y, color);
                    }
                }
            }
        }

        public void DrawLine(float x0, float y0, float x1, float y1, float thickness, RgbaColor color, LayoutRect clip)
        {
            var steps = (int)MathF.Ceiling(Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0)) * 1.5f);
            if (steps <= 0) return;

            var half = thickness * 0.5f;
            for (var i = 0; i <= steps; i++)
            {
                var t = (float)i / steps;
                var px = x0 + (x1 - x0) * t;
                var py = y0 + (y1 - y0) * t;
                if (clip.Contains(px, py))
                {
                    FillRect(new LayoutRect(px - half, py - half, thickness, thickness), color, clip);
                }
            }
        }

        public void DrawText(
            string text,
            float startX,
            float startY,
            float fontSize,
            bool bold,
            bool italic,
            RgbaColor color,
            LayoutRect clip,
            bool monospace = false,
            string? fontFamily = null)
        {
            if (string.IsNullOrEmpty(text) || color.A == 0) return;

            var ttf = FontRegistry.ResolveFont(fontFamily, bold, italic, monospace);
            if (ttf is not null)
            {
                DrawTextTrueType(ttf, text, startX, startY, fontSize, color, clip);
                return;
            }

            var scale = BitmapFont.GetScale(fontSize);
            var advance = BitmapFont.GetCharAdvance(' ', fontSize, bold);
            var boldOffset = bold ? Math.Max(1, (int)MathF.Round(scale)) : 0;
            var glyphH = BitmapFont.GlyphHeight * scale;
            var useAntiAlias = MathF.Abs(fontSize - BitmapFont.BaseFontSize) > 0.5f;

            if (startY + glyphH < clip.Y || startY > clip.Bottom) return;

            var penX = startX;
            var minClipX = Math.Max(_originX, (int)MathF.Floor(clip.X));
            var maxClipX = Math.Min(_originX + _width, (int)MathF.Ceiling(clip.Right));
            var minClipY = Math.Max(_originY, (int)MathF.Floor(clip.Y));
            var maxClipY = Math.Min(_originY + _height, (int)MathF.Ceiling(clip.Bottom));

            var scaledGlyphW = Math.Max(1, (int)MathF.Ceiling(BitmapFont.GlyphWidth * scale));
            var scaledGlyphH = Math.Max(1, (int)MathF.Ceiling(BitmapFont.GlyphHeight * scale));

            for (var ci = 0; ci < text.Length; ci++)
            {
                var c = text[ci];
                if (penX > clip.Right) break;

                if (c != ' ' && penX + advance + boldOffset >= clip.X)
                {
                    var glyph = BitmapFont.GetGlyph(c);
                    var baseX = (int)MathF.Round(penX);
                    var baseY = (int)MathF.Round(startY);

                    if (useAntiAlias)
                    {
                        var invScale = 1f / scale;
                        for (var sy = 0; sy < scaledGlyphH; sy++)
                        {
                            var py = baseY + sy;
                            if (py < minClipY || py >= maxClipY) continue;
                            var v = (sy + 0.5f) * invScale - 0.5f;
                            var shear = italic ? (BitmapFont.GlyphHeight - 1 - v) * 0.14f : 0f;

                            for (var sx = 0; sx < scaledGlyphW + boldOffset; sx++)
                            {
                                var px = baseX + sx;
                                if (px < minClipX || px >= maxClipX) continue;
                                var u = (sx + 0.5f) * invScale - 0.5f - shear;
                                var cov = BitmapFont.SampleGlyphBilinear(glyph, u, v);
                                if (bold && sx >= boldOffset)
                                {
                                    var bcov = BitmapFont.SampleGlyphBilinear(glyph, u - boldOffset * invScale, v);
                                    if (bcov > cov) cov = bcov;
                                }
                                if (cov > 0.05f)
                                {
                                    BlendPixel(px, py, ApplyOpacity(color, cov));
                                }
                            }
                        }
                    }
                    else
                    {
                        for (var sy = 0; sy < scaledGlyphH; sy++)
                        {
                            var py = baseY + sy;
                            if (py < minClipY || py >= maxClipY) continue;

                            var rowIdx = Math.Clamp((int)(sy / scale), 0, BitmapFont.GlyphHeight - 1);
                            var bits = glyph[rowIdx];
                            if (bits == 0) continue;

                            var shear = italic ? (int)MathF.Round((BitmapFont.GlyphHeight - 1 - rowIdx) * 0.14f * scale) : 0;
                            for (var sx = 0; sx < scaledGlyphW; sx++)
                            {
                                var colIdx = Math.Clamp((int)(sx / scale), 0, BitmapFont.GlyphWidth - 1);
                                if ((bits & (0x80 >> colIdx)) == 0) continue;

                                var px = baseX + sx + shear;
                                if (px >= minClipX && px < maxClipX) BlendPixel(px, py, color);
                                if (bold)
                                {
                                    var bpx = px + boldOffset;
                                    if (bpx >= minClipX && bpx < maxClipX) BlendPixel(bpx, py, color);
                                }
                            }
                        }
                    }
                }

                penX += advance;
            }
        }

        private void DrawTextTrueType(
            TrueTypeFont font,
            string text,
            float startX,
            float startY,
            float fontSize,
            RgbaColor color,
            LayoutRect clip)
        {
            var asc = font.GetAscender(fontSize);
            var desc = font.GetDescender(fontSize);
            var baselineY = startY + asc;
            if (baselineY - desc < clip.Y || startY > clip.Bottom) return;

            var minClipX = Math.Max(_originX, (int)MathF.Floor(clip.X));
            var maxClipX = Math.Min(_originX + _width, (int)MathF.Ceiling(clip.Right));
            var minClipY = Math.Max(_originY, (int)MathF.Floor(clip.Y));
            var maxClipY = Math.Min(_originY + _height, (int)MathF.Ceiling(clip.Bottom));

            var penX = startX;
            var baseYInt = (int)MathF.Round(baselineY);
            var prevGlyphId = -1;

            for (var i = 0; i < text.Length; i++)
            {
                if (penX > clip.Right) break;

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

                var glyphId = font.GetGlyphId(cp);
                if (prevGlyphId >= 0)
                {
                    penX += font.GetKerning(prevGlyphId, glyphId, fontSize);
                }

                var glyph = font.RasterizeGlyph(glyphId, fontSize);
                if (glyph.Width > 0 && glyph.Height > 0 && penX + glyph.OffsetX + glyph.Width >= clip.X)
                {
                    var gx = (int)MathF.Round(penX) + glyph.OffsetX;
                    var gy = baseYInt + glyph.OffsetY;

                    var yStart = Math.Max(0, minClipY - gy);
                    var yEnd = Math.Min(glyph.Height, maxClipY - gy);
                    var xStart = Math.Max(0, minClipX - gx);
                    var xEnd = Math.Min(glyph.Width, maxClipX - gx);

                    for (var row = yStart; row < yEnd; row++)
                    {
                        var py = gy + row;
                        var srcRow = row * glyph.Width;
                        for (var col = xStart; col < xEnd; col++)
                        {
                            var a = glyph.Alpha[srcRow + col];
                            if (a == 0) continue;
                            var effA = (byte)((color.A * a + 127) / 255);
                            if (effA == 0) continue;
                            BlendPixel(gx + col, py, new RgbaColor(color.R, color.G, color.B, effA));
                        }
                    }
                }

                penX += glyph.AdvanceX;
                prevGlyphId = glyphId;
            }
        }

        private static float RoundedBoxDistance(float px, float py, LayoutRect rect, float radius)
        {
            var cx = rect.X + rect.Width * 0.5f;
            var cy = rect.Y + rect.Height * 0.5f;
            var qx = MathF.Abs(px - cx) - (rect.Width * 0.5f - radius);
            var qy = MathF.Abs(py - cy) - (rect.Height * 0.5f - radius);
            var ox = MathF.Max(qx, 0f);
            var oy = MathF.Max(qy, 0f);
            return MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(qx, qy), 0f) - radius;
        }
    }
}
