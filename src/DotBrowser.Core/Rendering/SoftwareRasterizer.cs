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
        LayoutRect? clip = null)
    {
        ArgumentNullException.ThrowIfNull(tree);

        var vw = Math.Max(1, viewportWidth);
        var vh = Math.Max(1, viewportHeight);

        var canvasWidth = vw;
        var canvasHeight = fullPage
            ? Math.Clamp((int)MathF.Ceiling(Math.Max(vh, tree.ContentHeight)), 1, MaxFullPageHeight)
            : vh;

        int originX = 0;
        int originY = 0;
        int outWidth = canvasWidth;
        int outHeight = canvasHeight;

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

        // Initialize canvas with white (or root background if opaque)
        var baseBg = tree.Root.Style.BackgroundColor.A > 0
            ? tree.Root.Style.BackgroundColor
            : RgbaColor.White;
        ctx.Clear(baseBg);

        var rootClip = new LayoutRect(originX, originY, outWidth, outHeight);
        PaintBox(ctx, tree.Root, rootClip, inheritedOpacity: 1f);

        return new RasterImage(pixels, outWidth, outHeight);
    }

    private static void PaintBox(DrawContext ctx, LayoutBox box, LayoutRect currentClip, float inheritedOpacity)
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
        if (!borderRect.IsEmpty && !borderRect.Intersects(currentClip) && !IsInlineRootWithOverflowingChildren(box))
        {
            return;
        }

        // Background
        if (!box.IsInlineFragment && style.BackgroundColor.A > 0 && !borderRect.IsEmpty)
        {
            var bg = ApplyOpacity(style.BackgroundColor, opacity);
            if (style.BorderRadius > 0.5f)
            {
                ctx.FillRoundedRect(borderRect, style.BorderRadius, bg, currentClip);
            }
            else
            {
                ctx.FillRect(borderRect, bg, currentClip);
            }
        }
        else if (box.IsInlineFragment && style.BackgroundColor.A > 0 && !borderRect.IsEmpty)
        {
            var bg = ApplyOpacity(style.BackgroundColor, opacity);
            ctx.FillRect(borderRect, bg, currentClip);
        }

        // Borders
        if (!box.IsInlineFragment && !borderRect.IsEmpty)
        {
            DrawBorders(ctx, borderRect, style, opacity, currentClip);
        }

        // Form controls & replaced elements
        if (box.Element is not null && IsSpecialPaintedElement(box.Element))
        {
            PaintSpecialElement(ctx, box, opacity, currentClip);
        }

        // Compute clip for descendants if overflow hidden/clip
        var childClip = currentClip;
        if (style.Overflow is "hidden" or "clip" && !borderRect.IsEmpty)
        {
            childClip = IntersectRect(currentClip, box.PaddingRect);
            if (childClip.IsEmpty)
            {
                return;
            }
        }

        // Paint inline fragment backgrounds (e.g., <mark>, highlighted <span>) behind text lines
        for (var i = 0; i < box.Children.Count; i++)
        {
            var child = box.Children[i];
            if (child.IsInlineFragment && !child.Style.IsHidden && child.Style.BackgroundColor.A > 0 && !child.BorderRect.IsEmpty)
            {
                var bg = ApplyOpacity(child.Style.BackgroundColor, opacity * child.Style.Opacity);
                ctx.FillRect(child.BorderRect, bg, childClip);
            }
        }

        // List marker
        if (!string.IsNullOrEmpty(box.ListMarker))
        {
            var markerColor = ApplyOpacity(style.Color, opacity);
            ctx.DrawText(box.ListMarker, box.ListMarkerX, box.ListMarkerY, style.FontSize, style.IsBold, style.IsItalic, markerColor, childClip);
        }

        // Text lines
        for (var i = 0; i < box.TextLines.Count; i++)
        {
            var line = box.TextLines[i];
            if (string.IsNullOrEmpty(line.Text))
            {
                continue;
            }

            var textColor = ApplyOpacity(line.Color, opacity);
            ctx.DrawText(line.Text, line.X, line.Y, line.FontSize, line.Bold, line.Italic, textColor, childClip);

            // Text decorations (underline / line-through)
            if (!string.IsNullOrEmpty(line.TextDecoration) &&
                !string.Equals(line.TextDecoration, "none", StringComparison.OrdinalIgnoreCase))
            {
                var scale = BitmapFont.GetScale(line.FontSize);
                var thickness = Math.Max(1f, MathF.Round(scale));
                if (line.TextDecoration.Contains("underline", StringComparison.OrdinalIgnoreCase))
                {
                    var uy = line.Y + 12f * scale;
                    ctx.FillRect(new LayoutRect(line.X, uy, line.Width, thickness), textColor, childClip);
                }
                if (line.TextDecoration.Contains("line-through", StringComparison.OrdinalIgnoreCase))
                {
                    var sy = line.Y + 7.5f * scale;
                    ctx.FillRect(new LayoutRect(line.X, sy, line.Width, thickness), textColor, childClip);
                }
            }
        }

        // Children (skip inline fragment backgrounds already drawn above)
        for (var i = 0; i < box.Children.Count; i++)
        {
            var child = box.Children[i];
            if (!child.IsInlineFragment)
            {
                PaintBox(ctx, child, childClip, opacity);
            }
        }
    }

    private static bool IsInlineRootWithOverflowingChildren(LayoutBox box) => box.Children.Count > 0;

    private static bool IsSpecialPaintedElement(DomElement el) =>
        el.TagName is "input" or "button" or "textarea" or "select" or "img";

    private static void PaintSpecialElement(DrawContext ctx, LayoutBox box, float opacity, LayoutRect clip)
    {
        var el = box.Element!;
        var style = box.Style;
        var rect = box.BorderRect;
        if (rect.IsEmpty)
        {
            return;
        }

        switch (el.TagName)
        {
            case "input":
            {
                var type = (el.GetAttribute("type") ?? "text").ToLowerInvariant();
                if (type == "hidden")
                {
                    return;
                }

                if (type == "checkbox")
                {
                    var boxColor = ApplyOpacity(el.Checked ? new RgbaColor(0, 102, 204, 255) : RgbaColor.White, opacity);
                    var borderColor = ApplyOpacity(el.Checked ? new RgbaColor(0, 82, 164, 255) : new RgbaColor(118, 118, 118, 255), opacity);
                    ctx.FillRoundedRect(rect, 2f, boxColor, clip);
                    ctx.StrokeRect(rect, 1f, borderColor, clip);
                    if (el.Checked)
                    {
                        var checkColor = ApplyOpacity(RgbaColor.White, opacity);
                        DrawCheckmark(ctx, rect, checkColor, clip);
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
                        label = type switch
                        {
                            "submit" => "Submit",
                            "reset" => "Reset",
                            _ => "Button"
                        };
                    }
                    var bg = style.BackgroundColor.A > 0 ? style.BackgroundColor : new RgbaColor(239, 239, 239, 255);
                    ctx.FillRoundedRect(rect, Math.Max(2f, style.BorderRadius), ApplyOpacity(bg, opacity), clip);
                    DrawBorders(ctx, rect, style, opacity, clip);
                    var textW = BitmapFont.MeasureTextWidth(label, style.FontSize, style.IsBold);
                    var tx = rect.X + Math.Max(4f, (rect.Width - textW) * 0.5f);
                    var ty = rect.Y + Math.Max(2f, (rect.Height - style.FontSize) * 0.5f);
                    ctx.DrawText(label, tx, ty, style.FontSize, style.IsBold, style.IsItalic, ApplyOpacity(style.Color, opacity), IntersectRect(clip, box.PaddingRect));
                    return;
                }

                // Text-like input
                var value = el.Value;
                string display;
                RgbaColor color;
                if (!string.IsNullOrEmpty(value))
                {
                    display = type == "password" ? new string('*', value.Length) : value;
                    color = style.Color;
                }
                else
                {
                    display = el.GetAttribute("placeholder") ?? string.Empty;
                    color = new RgbaColor(118, 118, 118, 255);
                }

                if (!string.IsNullOrEmpty(display))
                {
                    var textClip = IntersectRect(clip, box.PaddingRect);
                    var ty = rect.Y + Math.Max(2f, (rect.Height - style.FontSize) * 0.5f);
                    ctx.DrawText(display, box.ContentRect.X, ty, style.FontSize, style.IsBold, style.IsItalic, ApplyOpacity(color, opacity), textClip);
                }
                return;
            }

            case "button":
            {
                // Label text is drawn only if button has no child text lines already laid out
                if (box.TextLines.Count == 0 && box.Children.Count == 0)
                {
                    var label = el.TextContent.Trim();
                    if (!string.IsNullOrEmpty(label))
                    {
                        var textW = BitmapFont.MeasureTextWidth(label, style.FontSize, style.IsBold);
                        var tx = rect.X + Math.Max(4f, (rect.Width - textW) * 0.5f);
                        var ty = rect.Y + Math.Max(2f, (rect.Height - style.FontSize) * 0.5f);
                        ctx.DrawText(label, tx, ty, style.FontSize, style.IsBold, style.IsItalic, ApplyOpacity(style.Color, opacity), IntersectRect(clip, box.PaddingRect));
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
                    var lineH = Math.Max(style.LineHeight, BitmapFont.GetLineHeight(style.FontSize, 1.25f));
                    var lines = display.Split('\n');
                    for (var i = 0; i < lines.Length; i++)
                    {
                        var y = box.ContentRect.Y + i * lineH;
                        if (y > box.PaddingRect.Bottom) break;
                        ctx.DrawText(lines[i].TrimEnd('\r'), box.ContentRect.X, y, style.FontSize, style.IsBold, style.IsItalic, ApplyOpacity(color, opacity), textClip);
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
                var textClip = IntersectRect(clip, box.PaddingRect);
                var ty = rect.Y + Math.Max(2f, (rect.Height - style.FontSize) * 0.5f);
                if (!string.IsNullOrEmpty(label))
                {
                    ctx.DrawText(label, box.ContentRect.X, ty, style.FontSize, style.IsBold, style.IsItalic, ApplyOpacity(style.Color, opacity), textClip);
                }

                // Small dropdown chevron indicator on right side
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
                var placeholderBg = ApplyOpacity(new RgbaColor(242, 244, 247, 255), opacity);
                var placeholderBorder = ApplyOpacity(new RgbaColor(200, 204, 210, 255), opacity);
                if (style.BackgroundColor.A == 0)
                {
                    ctx.FillRect(rect, placeholderBg, clip);
                }
                ctx.StrokeRect(rect, 1f, placeholderBorder, clip);

                var alt = el.GetAttribute("alt");
                if (!string.IsNullOrEmpty(alt))
                {
                    var textClip = IntersectRect(clip, rect);
                    var fontSize = Math.Min(12f, style.FontSize);
                    ctx.DrawText(alt, rect.X + 4f, rect.Y + 4f, fontSize, false, false, ApplyOpacity(new RgbaColor(90, 96, 106, 255), opacity), textClip);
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
        {
            ctx.FillRect(new LayoutRect(rect.X, rect.Y, rect.Width, style.BorderTopWidth), ApplyOpacity(style.BorderTopColor, opacity), clip);
        }
        if (style.BorderBottomWidth > 0f && HasVisibleBorder(style.BorderBottomStyle) && style.BorderBottomColor.A > 0)
        {
            ctx.FillRect(new LayoutRect(rect.X, rect.Bottom - style.BorderBottomWidth, rect.Width, style.BorderBottomWidth), ApplyOpacity(style.BorderBottomColor, opacity), clip);
        }
        if (style.BorderLeftWidth > 0f && HasVisibleBorder(style.BorderLeftStyle) && style.BorderLeftColor.A > 0)
        {
            ctx.FillRect(new LayoutRect(rect.X, rect.Y, style.BorderLeftWidth, rect.Height), ApplyOpacity(style.BorderLeftColor, opacity), clip);
        }
        if (style.BorderRightWidth > 0f && HasVisibleBorder(style.BorderRightStyle) && style.BorderRightColor.A > 0)
        {
            ctx.FillRect(new LayoutRect(rect.Right - style.BorderRightWidth, rect.Y, style.BorderRightWidth, rect.Height), ApplyOpacity(style.BorderRightColor, opacity), clip);
        }
    }

    private static bool HasVisibleBorder(string? borderStyle) =>
        !string.IsNullOrEmpty(borderStyle) &&
        !string.Equals(borderStyle, "none", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(borderStyle, "hidden", StringComparison.OrdinalIgnoreCase);

    private static RgbaColor ApplyOpacity(RgbaColor color, float opacity)
    {
        if (opacity >= 0.999f)
        {
            return color;
        }
        return new RgbaColor(color.R, color.G, color.B, (byte)Math.Clamp(MathF.Round(color.A * opacity), 0f, 255f));
    }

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
            if ((uint)lx >= (uint)_width || (uint)ly >= (uint)_height || color.A == 0)
            {
                return;
            }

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
            if (outA <= 0.0001f)
            {
                return;
            }

            var invOutA = 1f / outA;
            _pixels[idx] = (byte)Math.Clamp((color.R * srcA + _pixels[idx] * dstA * (1f - srcA)) * invOutA, 0f, 255f);
            _pixels[idx + 1] = (byte)Math.Clamp((color.G * srcA + _pixels[idx + 1] * dstA * (1f - srcA)) * invOutA, 0f, 255f);
            _pixels[idx + 2] = (byte)Math.Clamp((color.B * srcA + _pixels[idx + 2] * dstA * (1f - srcA)) * invOutA, 0f, 255f);
            _pixels[idx + 3] = (byte)Math.Clamp(outA * 255f, 0f, 255f);
        }

        public void FillRect(LayoutRect rect, RgbaColor color, LayoutRect clip)
        {
            var clipped = IntersectRect(rect, clip);
            if (clipped.IsEmpty || color.A == 0)
            {
                return;
            }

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
            if (radius <= 0.5f)
            {
                FillRect(rect, color, clip);
                return;
            }

            var clipped = IntersectRect(rect, clip);
            if (clipped.IsEmpty || color.A == 0)
            {
                return;
            }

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
                    if (d <= 0f)
                    {
                        BlendPixel(x, y, color);
                    }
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
            if (clipped.IsEmpty || color.A == 0)
            {
                return;
            }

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
            if (steps <= 0)
            {
                return;
            }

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
            LayoutRect clip)
        {
            if (string.IsNullOrEmpty(text) || color.A == 0)
            {
                return;
            }

            var scale = BitmapFont.GetScale(fontSize);
            var advance = BitmapFont.GetCharAdvance(' ', fontSize, bold);
            var boldOffset = bold ? Math.Max(1, (int)MathF.Round(scale)) : 0;
            var glyphH = BitmapFont.GlyphHeight * scale;

            // Quick vertical clip rejection
            if (startY + glyphH < clip.Y || startY > clip.Bottom)
            {
                return;
            }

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
                if (penX > clip.Right)
                {
                    break;
                }

                if (c != ' ' && penX + advance + boldOffset >= clip.X)
                {
                    var glyph = BitmapFont.GetGlyph(c);
                    var baseX = (int)MathF.Round(penX);
                    var baseY = (int)MathF.Round(startY);

                    for (var sy = 0; sy < scaledGlyphH; sy++)
                    {
                        var py = baseY + sy;
                        if (py < minClipY || py >= maxClipY)
                        {
                            continue;
                        }

                        var rowIdx = Math.Clamp((int)(sy / scale), 0, BitmapFont.GlyphHeight - 1);
                        var bits = glyph[rowIdx];
                        if (bits == 0)
                        {
                            continue;
                        }

                        // Subtle italic shear (~1px shift at top rows)
                        var shear = italic ? (int)MathF.Round((BitmapFont.GlyphHeight - 1 - rowIdx) * 0.14f * scale) : 0;

                        for (var sx = 0; sx < scaledGlyphW; sx++)
                        {
                            var colIdx = Math.Clamp((int)(sx / scale), 0, BitmapFont.GlyphWidth - 1);
                            if ((bits & (0x80 >> colIdx)) == 0)
                            {
                                continue;
                            }

                            var px = baseX + sx + shear;
                            if (px >= minClipX && px < maxClipX)
                            {
                                BlendPixel(px, py, color);
                            }

                            if (bold)
                            {
                                var bpx = px + boldOffset;
                                if (bpx >= minClipX && bpx < maxClipX)
                                {
                                    BlendPixel(bpx, py, color);
                                }
                            }
                        }
                    }
                }

                penX += advance;
            }
        }

        private static float RoundedBoxDistance(float px, float py, LayoutRect rect, float radius)
        {
            var cx = rect.X + rect.Width * 0.5f;
            var cy = rect.Y + rect.Height * 0.5f;
            var halfW = rect.Width * 0.5f;
            var halfH = rect.Height * 0.5f;
            var qx = MathF.Abs(px - cx) - (halfW - radius);
            var qy = MathF.Abs(py - cy) - (halfH - radius);
            var ox = MathF.Max(qx, 0f);
            var oy = MathF.Max(qy, 0f);
            return MathF.Sqrt(ox * ox + oy * oy) + MathF.Min(MathF.Max(qx, qy), 0f) - radius;
        }
    }
}
