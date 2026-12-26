using System.Globalization;
using System.Text;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Rendering;

namespace DotBrowser.Core.Layout;

public static class LayoutEngine
{
    public static LayoutTree ComputeLayout(
        DomDocument document,
        Dictionary<DomElement, ComputedStyle> styles,
        int viewportWidth,
        int viewportHeight)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(styles);

        var vw = Math.Max(1, viewportWidth);
        var vh = Math.Max(1, viewportHeight);

        var rootElement = document.Body ?? document.DocumentElement;
        var rootStyle = rootElement is not null ? GetStyle(rootElement, styles) : new ComputedStyle
        {
            Display = CssDisplay.Block,
            BackgroundColor = RgbaColor.White,
            Color = RgbaColor.Black,
            FontSize = 16f,
            LineHeight = 22.4f
        };

        // Ensure html background propagates if body background is transparent
        var htmlElement = document.DocumentElement;
        var effectiveBg = rootStyle.BackgroundColor;
        if (effectiveBg.A == 0 && htmlElement is not null && styles.TryGetValue(htmlElement, out var htmlStyle) && htmlStyle.BackgroundColor.A > 0)
        {
            effectiveBg = htmlStyle.BackgroundColor;
        }
        if (effectiveBg.A == 0)
        {
            effectiveBg = RgbaColor.White;
        }

        var rootBox = new LayoutBox
        {
            Element = rootElement,
            Style = rootStyle
        };

        if (rootElement is not null && rootStyle.Display != CssDisplay.None)
        {
            LayoutBlockElement(rootBox, rootElement, 0f, 0f, vw, styles, vw, vh, listCounter: 0);
            // Make sure root spans at least the viewport for full-page background
            if (rootBox.Width < vw)
            {
                rootBox.Width = vw;
            }
            if (rootBox.Height < vh)
            {
                rootBox.Height = vh;
            }
            rootBox.UpdateBoxRects();

            // Propagate body/html background onto root when body is rootBox
            if (rootBox.Style.BackgroundColor.A == 0 && effectiveBg.A > 0)
            {
                var bgCopy = CloneStyleWithBg(rootBox.Style, effectiveBg);
                rootBox.Style = bgCopy;
            }
        }
        else
        {
            rootBox.X = 0f;
            rootBox.Y = 0f;
            rootBox.Width = vw;
            rootBox.Height = vh;
            rootBox.UpdateBoxRects();
        }

        var contentWidth = Math.Max(vw, ComputeMaxRight(rootBox));
        var contentHeight = Math.Max(vh, ComputeMaxBottom(rootBox));
        return new LayoutTree(rootBox, contentWidth, contentHeight);
    }

    private static ComputedStyle GetStyle(DomElement element, Dictionary<DomElement, ComputedStyle> styles)
    {
        if (styles.TryGetValue(element, out var style))
        {
            return style;
        }

        return new ComputedStyle
        {
            Display = element.TagName is "div" or "p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6"
                or "section" or "article" or "main" or "header" or "footer" or "nav" or "ul" or "ol"
                or "li" or "hr" or "form" or "body" or "html" or "blockquote" or "pre"
                ? CssDisplay.Block
                : CssDisplay.Inline
        };
    }

    private static ComputedStyle CloneStyleWithBg(ComputedStyle source, RgbaColor bg) => new()
    {
        Display = source.Display,
        Visibility = source.Visibility,
        Position = source.Position,
        Overflow = source.Overflow,
        BoxSizing = source.BoxSizing,
        Opacity = source.Opacity,
        ZIndex = source.ZIndex,
        MarginTop = source.MarginTop,
        MarginRight = source.MarginRight,
        MarginBottom = source.MarginBottom,
        MarginLeft = source.MarginLeft,
        PaddingTop = source.PaddingTop,
        PaddingRight = source.PaddingRight,
        PaddingBottom = source.PaddingBottom,
        PaddingLeft = source.PaddingLeft,
        BorderTopWidth = source.BorderTopWidth,
        BorderRightWidth = source.BorderRightWidth,
        BorderBottomWidth = source.BorderBottomWidth,
        BorderLeftWidth = source.BorderLeftWidth,
        BorderTopColor = source.BorderTopColor,
        BorderRightColor = source.BorderRightColor,
        BorderBottomColor = source.BorderBottomColor,
        BorderLeftColor = source.BorderLeftColor,
        BorderTopStyle = source.BorderTopStyle,
        BorderRightStyle = source.BorderRightStyle,
        BorderBottomStyle = source.BorderBottomStyle,
        BorderLeftStyle = source.BorderLeftStyle,
        BorderRadius = source.BorderRadius,
        Color = source.Color,
        BackgroundColor = bg,
        FontSize = source.FontSize,
        FontWeight = source.FontWeight,
        FontStyle = source.FontStyle,
        FontFamily = source.FontFamily,
        LineHeight = source.LineHeight,
        TextAlign = source.TextAlign,
        TextDecoration = source.TextDecoration,
        TextTransform = source.TextTransform,
        WhiteSpace = source.WhiteSpace
    };

    private static void LayoutBlockElement(
        LayoutBox box,
        DomElement element,
        float containerX,
        float containerY,
        float availableWidth,
        Dictionary<DomElement, ComputedStyle> styles,
        int vw,
        int vh,
        int listCounter)
    {
        var style = box.Style;
        var horizPadBorder = style.PaddingLeft + style.PaddingRight + style.BorderLeftWidth + style.BorderRightWidth;
        var vertPadBorder = style.PaddingTop + style.PaddingBottom + style.BorderTopWidth + style.BorderBottomWidth;

        // Compute outer border-box width
        float borderBoxWidth;
        if (element.TagName == "hr")
        {
            borderBoxWidth = ResolveBoxWidth(style, availableWidth, horizPadBorder) ??
                             Math.Max(0f, availableWidth - style.MarginLeft - style.MarginRight);
        }
        else
        {
            var explicitW = ResolveBoxWidth(style, availableWidth, horizPadBorder);
            borderBoxWidth = explicitW ?? Math.Max(0f, availableWidth - style.MarginLeft - style.MarginRight);
        }

        borderBoxWidth = ClampWidth(borderBoxWidth, style, availableWidth, horizPadBorder);

        // Horizontal position with margin: auto centering
        float boxX;
        if (style.MarginLeftAuto && style.MarginRightAuto)
        {
            boxX = containerX + Math.Max(0f, (availableWidth - borderBoxWidth) * 0.5f);
        }
        else if (style.MarginLeftAuto)
        {
            boxX = containerX + Math.Max(0f, availableWidth - borderBoxWidth - style.MarginRight);
        }
        else
        {
            boxX = containerX + style.MarginLeft;
        }

        var boxY = containerY + style.MarginTop;

        box.X = boxX;
        box.Y = boxY;
        box.Width = borderBoxWidth;

        var contentX = boxX + style.BorderLeftWidth + style.PaddingLeft;
        var contentY = boxY + style.BorderTopWidth + style.PaddingTop;
        var contentWidth = Math.Max(0f, borderBoxWidth - horizPadBorder);

        // Special handling for <hr>
        if (element.TagName == "hr")
        {
            var ruleHeight = Math.Max(1f, style.BorderTopWidth + style.BorderBottomWidth + vertPadBorder);
            box.Height = style.Height.HasValue ? Math.Max(ruleHeight, style.Height.Value) : ruleHeight;
            box.UpdateBoxRects();
            ApplyRelativeOffset(box, style);
            return;
        }

        // List marker for display: list-item
        if (style.Display == CssDisplay.ListItem && !string.Equals(style.ListStyleType, "none", StringComparison.OrdinalIgnoreCase))
        {
            var parentListStyle = element.ParentElement is not null
                ? GetStyle(element.ParentElement, styles).ListStyleType
                : style.ListStyleType;
            var markerType = element.ParentElement?.TagName == "ol"
                ? (string.Equals(parentListStyle, "disc", StringComparison.OrdinalIgnoreCase) ? "decimal" : parentListStyle)
                : style.ListStyleType;

            box.ListMarker = markerType switch
            {
                "decimal" => $"{Math.Max(1, listCounter)}.",
                "lower-alpha" => $"{(char)('a' + ((Math.Max(1, listCounter) - 1) % 26))}.",
                "upper-alpha" => $"{(char)('A' + ((Math.Max(1, listCounter) - 1) % 26))}.",
                "circle" => "o",
                "square" => "-",
                _ => "\u2022"
            };
            var markerWidth = BitmapFont.MeasureTextWidth(box.ListMarker, style.FontSize, style.IsBold);
            box.ListMarkerX = contentX - markerWidth - Math.Max(6f, style.FontSize * 0.4f);
            box.ListMarkerY = contentY;
        }

        // Dispatch by display type
        float innerHeight;
        if (style.Display is CssDisplay.Flex or CssDisplay.InlineFlex)
        {
            innerHeight = LayoutFlexContainer(box, element, contentX, contentY, contentWidth, styles, vw, vh);
        }
        else if (style.Display == CssDisplay.Table)
        {
            innerHeight = LayoutTable(box, element, contentX, contentY, contentWidth, styles, vw, vh);
        }
        else if (IsFormOrReplacedElement(element))
        {
            var intrinsic = MeasureIntrinsicSize(element, style, contentWidth);
            if (!style.Width.HasValue && !style.WidthPercent.HasValue)
            {
                box.Width = ClampWidth(intrinsic.Width, style, availableWidth, horizPadBorder);
            }
            innerHeight = Math.Max(0f, intrinsic.Height - vertPadBorder);
        }
        else
        {
            innerHeight = LayoutBlockChildren(box, element, contentX, contentY, contentWidth, styles, vw, vh);
        }

        // Compute outer height
        float borderBoxHeight;
        var explicitH = ResolveBoxHeight(style, vh, vertPadBorder);
        if (explicitH.HasValue)
        {
            borderBoxHeight = explicitH.Value;
        }
        else
        {
            borderBoxHeight = innerHeight + vertPadBorder;
        }

        borderBoxHeight = ClampHeight(borderBoxHeight, style, vh, vertPadBorder);
        box.Height = borderBoxHeight;
        box.UpdateBoxRects();
        ApplyRelativeOffset(box, style);
    }

    private static float LayoutBlockChildren(
        LayoutBox parentBox,
        DomElement container,
        float contentX,
        float contentY,
        float contentWidth,
        Dictionary<DomElement, ComputedStyle> styles,
        int vw,
        int vh)
    {
        var cursorY = contentY;
        var prevMarginBottom = 0f;
        var hasPrevBlock = false;
        var inlineBuffer = new List<DomNode>();
        var listIndex = 0;

        void FlushInline()
        {
            if (inlineBuffer.Count == 0)
            {
                return;
            }

            if (hasPrevBlock)
            {
                cursorY += prevMarginBottom;
                prevMarginBottom = 0f;
            }

            var usedHeight = LayoutInlineRun(
                parentBox,
                inlineBuffer,
                contentX,
                cursorY,
                contentWidth,
                parentBox.Style,
                styles,
                vw,
                vh);

            if (usedHeight > 0f)
            {
                cursorY += usedHeight;
                hasPrevBlock = false;
            }

            inlineBuffer.Clear();
        }

        for (var i = 0; i < container.ChildNodes.Count; i++)
        {
            var node = container.ChildNodes[i];
            if (node is DomText)
            {
                inlineBuffer.Add(node);
            }
            else if (node is DomElement childEl)
            {
                var childStyle = GetStyle(childEl, styles);
                if (childStyle.Display == CssDisplay.None)
                {
                    continue;
                }

                if (childEl.TagName == "br")
                {
                    inlineBuffer.Add(childEl);
                    continue;
                }

                if (IsBlockFormattedElement(childEl, childStyle))
                {
                    FlushInline();

                    if (childStyle.Display == CssDisplay.ListItem)
                    {
                        listIndex++;
                    }

                    // Simple positive vertical margin collapsing between adjacent block siblings
                    var collapsedGap = hasPrevBlock
                        ? CollapseMargins(prevMarginBottom, childStyle.MarginTop)
                        : childStyle.MarginTop;

                    var childBox = new LayoutBox
                    {
                        Element = childEl,
                        Style = childStyle
                    };

                    // Place box at collapsed top position (subtract MarginTop since LayoutBlockElement adds it)
                    var targetY = cursorY + collapsedGap - childStyle.MarginTop;
                    LayoutBlockElement(childBox, childEl, contentX, targetY, contentWidth, styles, vw, vh, listIndex);
                    parentBox.Children.Add(childBox);

                    cursorY = childBox.Y + childBox.Height;
                    prevMarginBottom = childStyle.MarginBottom;
                    hasPrevBlock = true;
                }
                else
                {
                    inlineBuffer.Add(childEl);
                }
            }
        }

        FlushInline();

        if (hasPrevBlock)
        {
            cursorY += prevMarginBottom;
        }

        return Math.Max(0f, cursorY - contentY);
    }

    private sealed class InlineItem
    {
        public string Text { get; init; } = string.Empty;
        public bool IsWhitespace { get; init; }
        public bool IsLineBreak { get; init; }
        public LayoutBox? AtomicBox { get; init; }
        public ComputedStyle Style { get; init; } = new();
        public DomElement? Element { get; init; }
        public float Width { get; init; }
        public float Height { get; init; }
        public float FontSize { get; init; }
        public bool Bold { get; init; }
        public bool Italic { get; init; }
        public bool Monospace { get; init; }
    }

    private static float LayoutInlineRun(
        LayoutBox parentBox,
        List<DomNode> nodes,
        float startX,
        float startY,
        float maxWidth,
        ComputedStyle containerStyle,
        Dictionary<DomElement, ComputedStyle> styles,
        int vw,
        int vh)
    {
        var items = new List<InlineItem>();
        var preserveWs = containerStyle.WhiteSpace is "pre" or "pre-wrap";

        for (var i = 0; i < nodes.Count; i++)
        {
            CollectInlineItems(nodes[i], containerStyle, parentBox.Element, preserveWs, items, styles, vw, vh);
        }

        if (items.Count == 0)
        {
            return 0f;
        }

        // Trim leading/trailing pure whitespace items in normal mode
        if (!preserveWs)
        {
            while (items.Count > 0 && items[0].IsWhitespace && !items[0].IsLineBreak)
            {
                items.RemoveAt(0);
            }
            while (items.Count > 0 && items[^1].IsWhitespace && !items[^1].IsLineBreak)
            {
                items.RemoveAt(items.Count - 1);
            }
        }

        if (items.Count == 0)
        {
            return 0f;
        }

        // Partition items into wrapped lines
        var lines = new List<List<InlineItem>>();
        var currentLine = new List<InlineItem>();
        var lineWidth = 0f;
        var wrapLimit = maxWidth > 0f ? maxWidth : float.MaxValue;

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.IsLineBreak)
            {
                lines.Add(currentLine);
                currentLine = [];
                lineWidth = 0f;
                continue;
            }

            if (currentLine.Count == 0 && item.IsWhitespace && !preserveWs)
            {
                continue;
            }

            if (currentLine.Count > 0 && !item.IsWhitespace && lineWidth + item.Width > wrapLimit + 0.5f)
            {
                // Drop trailing whitespace on finished line
                while (currentLine.Count > 0 && currentLine[^1].IsWhitespace && !preserveWs)
                {
                    lineWidth -= currentLine[^1].Width;
                    currentLine.RemoveAt(currentLine.Count - 1);
                }

                lines.Add(currentLine);
                currentLine = [];
                lineWidth = 0f;

                if (item.IsWhitespace && !preserveWs)
                {
                    continue;
                }
            }

            currentLine.Add(item);
            lineWidth += item.Width;
        }

        if (currentLine.Count > 0)
        {
            while (currentLine.Count > 0 && currentLine[^1].IsWhitespace && !preserveWs)
            {
                currentLine.RemoveAt(currentLine.Count - 1);
            }
            if (currentLine.Count > 0)
            {
                lines.Add(currentLine);
            }
        }

        if (lines.Count == 0)
        {
            return 0f;
        }

        var cursorY = startY;
        var defaultLineH = Math.Max(containerStyle.LineHeight, BitmapFont.GetLineHeight(containerStyle.FontSize, 1.25f));
        var textAlign = containerStyle.TextAlign.ToLowerInvariant();

        // Track inline element bounding boxes so HitTest & GetBoundingRect work for <a>, <span>, etc.
        var inlineElementRects = new Dictionary<DomElement, (float minX, float minY, float maxX, float maxY, ComputedStyle style)>();

        for (var li = 0; li < lines.Count; li++)
        {
            var line = lines[li];
            if (line.Count == 0)
            {
                cursorY += defaultLineH;
                continue;
            }

            var totalW = 0f;
            var maxH = 0f;
            for (var ii = 0; ii < line.Count; ii++)
            {
                totalW += line[ii].Width;
                if (line[ii].Height > maxH)
                {
                    maxH = line[ii].Height;
                }
            }
            if (maxH <= 0f)
            {
                maxH = defaultLineH;
            }

            var offsetX = textAlign switch
            {
                "center" => Math.Max(0f, (maxWidth - totalW) * 0.5f),
                "right" or "end" => Math.Max(0f, maxWidth - totalW),
                _ => 0f
            };

            var x = startX + offsetX;

            // Merge consecutive text items with matching style/element on the same line
            LayoutTextLine? activeRun = null;

            for (var ii = 0; ii < line.Count; ii++)
            {
                var item = line[ii];
                if (item.AtomicBox is not null)
                {
                    activeRun = null;
                    var box = item.AtomicBox;
                    var targetY = cursorY + Math.Max(0f, (maxH - box.Height) * 0.5f);
                    box.Translate(x - box.X + item.Style.MarginLeft, targetY - box.Y);
                    parentBox.Children.Add(box);
                    x += item.Width;
                    continue;
                }

                var y = cursorY + Math.Max(0f, (maxH - item.Height) * 0.5f);

                if (item.Element is not null && !ReferenceEquals(item.Element, parentBox.Element))
                {
                    if (inlineElementRects.TryGetValue(item.Element, out var existing))
                    {
                        inlineElementRects[item.Element] = (
                            Math.Min(existing.minX, x),
                            Math.Min(existing.minY, y),
                            Math.Max(existing.maxX, x + item.Width),
                            Math.Max(existing.maxY, y + item.Height),
                            existing.style);
                    }
                    else
                    {
                        inlineElementRects[item.Element] = (x, y, x + item.Width, y + item.Height, item.Style);
                    }
                }

                var canMerge = activeRun is not null &&
                    ReferenceEquals(activeRun.Element, item.Element) &&
                    activeRun.Color == item.Style.Color &&
                    Math.Abs(activeRun.FontSize - item.FontSize) < 0.01f &&
                    activeRun.Bold == item.Bold &&
                    activeRun.Italic == item.Italic &&
                    activeRun.Monospace == item.Monospace &&
                    string.Equals(activeRun.TextDecoration, item.Style.TextDecoration, StringComparison.Ordinal);

                if (canMerge && activeRun is not null)
                {
                    activeRun.Text += item.Text;
                    activeRun.Width += item.Width;
                }
                else
                {
                    activeRun = new LayoutTextLine
                    {
                        Text = item.Text,
                        X = x,
                        Y = y,
                        Width = item.Width,
                        Height = item.Height,
                        FontSize = item.FontSize,
                        Bold = item.Bold,
                        Italic = item.Italic,
                        Monospace = item.Monospace,
                        Color = item.Style.Color,
                        TextDecoration = item.Style.TextDecoration,
                        Element = item.Element
                    };
                    parentBox.TextLines.Add(activeRun);
                }

                x += item.Width;
            }

            cursorY += maxH;
        }

        // Create lightweight inline fragment boxes for HitTest / GetBoundingRect / inline background/border
        foreach (var kv in inlineElementRects)
        {
            var el = kv.Key;
            var r = kv.Value;
            var fragBox = new LayoutBox
            {
                Element = el,
                Style = r.style,
                X = r.minX,
                Y = r.minY,
                Width = Math.Max(0f, r.maxX - r.minX),
                Height = Math.Max(0f, r.maxY - r.minY),
                IsInlineFragment = true
            };
            fragBox.UpdateBoxRects();
            parentBox.Children.Add(fragBox);
        }

        return Math.Max(0f, cursorY - startY);
    }

    private static void CollectInlineItems(
        DomNode node,
        ComputedStyle currentStyle,
        DomElement? currentElement,
        bool preserveWs,
        List<InlineItem> items,
        Dictionary<DomElement, ComputedStyle> styles,
        int vw,
        int vh)
    {
        if (node is DomText textNode)
        {
            var raw = textNode.Data;
            if (string.IsNullOrEmpty(raw))
            {
                return;
            }

            var transformed = ApplyTextTransform(raw, currentStyle.TextTransform);
            var fontSize = currentStyle.FontSize;
            var bold = currentStyle.IsBold;
            var italic = currentStyle.IsItalic;
            var mono = IsMonospace(currentStyle.FontFamily);
            var lineH = Math.Max(currentStyle.LineHeight, BitmapFont.GetLineHeight(fontSize, 1.25f));

            if (preserveWs)
            {
                var lineStart = 0;
                for (var idx = 0; idx <= transformed.Length; idx++)
                {
                    if (idx == transformed.Length || transformed[idx] == '\n')
                    {
                        if (idx > lineStart)
                        {
                            var seg = transformed[lineStart..idx].Replace("\r", string.Empty);
                            if (seg.Length > 0)
                            {
                                items.Add(new InlineItem
                                {
                                    Text = seg,
                                    IsWhitespace = false,
                                    Style = currentStyle,
                                    Element = currentElement,
                                    Width = BitmapFont.MeasureTextWidth(seg, fontSize, bold),
                                    Height = lineH,
                                    FontSize = fontSize,
                                    Bold = bold,
                                    Italic = italic,
                                    Monospace = mono
                                });
                            }
                        }

                        if (idx < transformed.Length)
                        {
                            items.Add(new InlineItem { IsLineBreak = true, Height = lineH, Style = currentStyle, Element = currentElement });
                        }

                        lineStart = idx + 1;
                    }
                }
                return;
            }

            // Normal whitespace collapsing & word tokenization
            var pos = 0;
            while (pos < transformed.Length)
            {
                if (char.IsWhiteSpace(transformed[pos]))
                {
                    while (pos < transformed.Length && char.IsWhiteSpace(transformed[pos]))
                    {
                        pos++;
                    }

                    if (items.Count == 0 || !items[^1].IsWhitespace)
                    {
                        items.Add(new InlineItem
                        {
                            Text = " ",
                            IsWhitespace = true,
                            Style = currentStyle,
                            Element = currentElement,
                            Width = BitmapFont.GetCharAdvance(' ', fontSize, bold),
                            Height = lineH,
                            FontSize = fontSize,
                            Bold = bold,
                            Italic = italic,
                            Monospace = mono
                        });
                    }
                }
                else
                {
                    var wordStart = pos;
                    while (pos < transformed.Length && !char.IsWhiteSpace(transformed[pos]))
                    {
                        pos++;
                    }

                    var word = transformed[wordStart..pos];
                    items.Add(new InlineItem
                    {
                        Text = word,
                        IsWhitespace = false,
                        Style = currentStyle,
                        Element = currentElement,
                        Width = BitmapFont.MeasureTextWidth(word, fontSize, bold),
                        Height = lineH,
                        FontSize = fontSize,
                        Bold = bold,
                        Italic = italic,
                        Monospace = mono
                    });
                }
            }
        }
        else if (node is DomElement el)
        {
            var elStyle = GetStyle(el, styles);
            if (elStyle.Display == CssDisplay.None)
            {
                return;
            }

            if (el.TagName == "br")
            {
                items.Add(new InlineItem
                {
                    IsLineBreak = true,
                    Height = Math.Max(currentStyle.LineHeight, BitmapFont.GetLineHeight(currentStyle.FontSize, 1.25f)),
                    Style = elStyle,
                    Element = el
                });
                return;
            }

            if (IsFormOrReplacedElement(el) || elStyle.Display is CssDisplay.InlineBlock or CssDisplay.InlineFlex)
            {
                var atomicBox = new LayoutBox
                {
                    Element = el,
                    Style = elStyle
                };

                if (IsFormOrReplacedElement(el))
                {
                    var intrinsic = MeasureIntrinsicSize(el, elStyle, vw);
                    var horizPadBorder = elStyle.PaddingLeft + elStyle.PaddingRight + elStyle.BorderLeftWidth + elStyle.BorderRightWidth;
                    var vertPadBorder = elStyle.PaddingTop + elStyle.PaddingBottom + elStyle.BorderTopWidth + elStyle.BorderBottomWidth;
                    atomicBox.Width = ResolveBoxWidth(elStyle, vw, horizPadBorder) ?? intrinsic.Width;
                    atomicBox.Height = ResolveBoxHeight(elStyle, vh, vertPadBorder) ?? intrinsic.Height;
                    atomicBox.Width = ClampWidth(atomicBox.Width, elStyle, vw, horizPadBorder);
                    atomicBox.Height = ClampHeight(atomicBox.Height, elStyle, vh, vertPadBorder);
                    atomicBox.UpdateBoxRects();
                }
                else
                {
                    // Shrink-to-fit inline-block / inline-flex
                    var horizPadBorder = elStyle.PaddingLeft + elStyle.PaddingRight + elStyle.BorderLeftWidth + elStyle.BorderRightWidth;
                    var estWidth = ResolveBoxWidth(elStyle, vw, horizPadBorder) ??
                                   Math.Min(vw, EstimateIntrinsicInlineWidth(el, elStyle, styles) + horizPadBorder);
                    LayoutBlockElement(atomicBox, el, 0f, 0f, estWidth + elStyle.MarginLeft + elStyle.MarginRight, styles, vw, vh, 0);
                }

                items.Add(new InlineItem
                {
                    AtomicBox = atomicBox,
                    Style = elStyle,
                    Element = el,
                    Width = atomicBox.Width + elStyle.MarginLeft + elStyle.MarginRight,
                    Height = atomicBox.Height + elStyle.MarginTop + elStyle.MarginBottom
                });
                return;
            }

            var elPreserve = elStyle.WhiteSpace is "pre" or "pre-wrap";
            for (var i = 0; i < el.ChildNodes.Count; i++)
            {
                CollectInlineItems(el.ChildNodes[i], elStyle, el, elPreserve, items, styles, vw, vh);
            }
        }
    }

    private static float LayoutFlexContainer(
        LayoutBox flexBox,
        DomElement container,
        float contentX,
        float contentY,
        float contentWidth,
        Dictionary<DomElement, ComputedStyle> styles,
        int vw,
        int vh)
    {
        var style = flexBox.Style;
        var direction = style.FlexDirection.ToLowerInvariant();
        var isRow = direction is "row" or "row-reverse";
        var isReverse = direction is "row-reverse" or "column-reverse";
        var justify = style.JustifyContent.ToLowerInvariant();
        var alignItems = style.AlignItems.ToLowerInvariant();
        var mainGap = isRow
            ? (style.ColumnGap > 0f ? style.ColumnGap : style.Gap)
            : (style.RowGap > 0f ? style.RowGap : style.Gap);
        var crossGap = isRow
            ? (style.RowGap > 0f ? style.RowGap : style.Gap)
            : (style.ColumnGap > 0f ? style.ColumnGap : style.Gap);
        var shouldWrap = isRow && string.Equals(style.FlexWrap, "wrap", StringComparison.OrdinalIgnoreCase);

        var items = new List<(LayoutBox Box, DomElement Element, ComputedStyle Style, float BaseWidth)>();

        for (var i = 0; i < container.ChildNodes.Count; i++)
        {
            var node = container.ChildNodes[i];
            if (node is DomElement childEl)
            {
                var childStyle = GetStyle(childEl, styles);
                if (childStyle.Display == CssDisplay.None)
                {
                    continue;
                }

                var childBox = new LayoutBox { Element = childEl, Style = childStyle };
                var horizPadBorder = childStyle.PaddingLeft + childStyle.PaddingRight + childStyle.BorderLeftWidth + childStyle.BorderRightWidth;
                float basis;
                if (childStyle.FlexBasis.HasValue)
                {
                    basis = childStyle.FlexBasis.Value;
                }
                else if (isRow)
                {
                    basis = ResolveBoxWidth(childStyle, contentWidth, horizPadBorder) ??
                            (IsFormOrReplacedElement(childEl)
                                ? MeasureIntrinsicSize(childEl, childStyle, contentWidth).Width
                                : EstimateIntrinsicInlineWidth(childEl, childStyle, styles) + horizPadBorder);
                }
                else
                {
                    basis = contentWidth - childStyle.MarginLeft - childStyle.MarginRight;
                }

                items.Add((childBox, childEl, childStyle, Math.Max(0f, basis)));
            }
            else if (node is DomText textNode && !string.IsNullOrWhiteSpace(textNode.Data))
            {
                // Anonymous flex item for loose non-whitespace text
                var anonStyle = new ComputedStyle
                {
                    Display = CssDisplay.Block,
                    Color = style.Color,
                    FontSize = style.FontSize,
                    FontWeight = style.FontWeight,
                    FontStyle = style.FontStyle,
                    FontFamily = style.FontFamily,
                    LineHeight = style.LineHeight
                };
                var anonBox = new LayoutBox { Style = anonStyle, IsAnonymous = true };
                var trimmed = textNode.Data.Trim();
                var w = BitmapFont.MeasureTextWidth(trimmed, anonStyle.FontSize, anonStyle.IsBold);
                var h = Math.Max(anonStyle.LineHeight, BitmapFont.GetLineHeight(anonStyle.FontSize, 1.25f));
                anonBox.Width = w;
                anonBox.Height = h;
                anonBox.TextLines.Add(new LayoutTextLine
                {
                    Text = trimmed,
                    X = 0f,
                    Y = 0f,
                    Width = w,
                    Height = h,
                    FontSize = anonStyle.FontSize,
                    Bold = anonStyle.IsBold,
                    Italic = anonStyle.IsItalic,
                    Monospace = IsMonospace(anonStyle.FontFamily),
                    Color = anonStyle.Color,
                    TextDecoration = anonStyle.TextDecoration,
                    Element = container
                });
                anonBox.UpdateBoxRects();
                items.Add((anonBox, container, anonStyle, w));
            }
        }

        if (items.Count == 0)
        {
            return 0f;
        }

        if (isReverse)
        {
            items.Reverse();
        }

        if (isRow)
        {
            // Partition into lines (single line unless flex-wrap: wrap)
            var lines = new List<List<(LayoutBox Box, DomElement Element, ComputedStyle Style, float BaseWidth)>>();
            if (shouldWrap)
            {
                var line = new List<(LayoutBox Box, DomElement Element, ComputedStyle Style, float BaseWidth)>();
                var used = 0f;
                foreach (var item in items)
                {
                    var itemOuter = item.BaseWidth + item.Style.MarginLeft + item.Style.MarginRight;
                    var needed = line.Count > 0 ? mainGap + itemOuter : itemOuter;
                    if (line.Count > 0 && used + needed > contentWidth + 0.5f)
                    {
                        lines.Add(line);
                        line = [];
                        used = 0f;
                    }
                    line.Add(item);
                    used += line.Count > 1 ? mainGap + itemOuter : itemOuter;
                }
                if (line.Count > 0)
                {
                    lines.Add(line);
                }
            }
            else
            {
                lines.Add(items);
            }

            var cursorY = contentY;
            for (var li = 0; li < lines.Count; li++)
            {
                var line = lines[li];
                var totalBasis = 0f;
                var totalGrow = 0f;
                var totalShrink = 0f;
                var totalMargins = 0f;
                for (var i = 0; i < line.Count; i++)
                {
                    totalBasis += line[i].BaseWidth;
                    totalGrow += line[i].Style.FlexGrow;
                    totalShrink += line[i].Style.FlexShrink;
                    totalMargins += line[i].Style.MarginLeft + line[i].Style.MarginRight;
                }

                var totalGaps = Math.Max(0, line.Count - 1) * mainGap;
                var freeSpace = contentWidth - totalBasis - totalMargins - totalGaps;

                var itemWidths = new float[line.Count];
                for (var i = 0; i < line.Count; i++)
                {
                    var w = line[i].BaseWidth;
                    if (freeSpace > 0f && totalGrow > 0f)
                    {
                        w += freeSpace * (line[i].Style.FlexGrow / totalGrow);
                    }
                    else if (freeSpace < 0f && totalShrink > 0f)
                    {
                        w = Math.Max(0f, w + freeSpace * (line[i].Style.FlexShrink / totalShrink));
                    }
                    itemWidths[i] = w;
                }

                // Layout each item at its final width
                var lineHeight = 0f;
                var usedWidth = totalGaps + totalMargins;
                for (var i = 0; i < line.Count; i++)
                {
                    var item = line[i];
                    if (!item.Box.IsAnonymous)
                    {
                        var itemStyle = item.Style;
                        var savedW = itemStyle.Width;
                        var savedWPct = itemStyle.WidthPercent;
                        LayoutBlockElement(
                            item.Box,
                            item.Element,
                            0f,
                            0f,
                            itemWidths[i] + itemStyle.MarginLeft + itemStyle.MarginRight,
                            styles,
                            vw,
                            vh,
                            0);
                        // Ensure explicit flex width is honored when flex-grow/shrink resized it
                        if ((totalGrow > 0f || freeSpace < 0f) && Math.Abs(item.Box.Width - itemWidths[i]) > 0.5f)
                        {
                            item.Box.Width = itemWidths[i];
                            item.Box.UpdateBoxRects();
                        }
                        _ = savedW;
                        _ = savedWPct;
                    }
                    usedWidth += item.Box.Width;
                    var outerH = item.Box.Height + item.Style.MarginTop + item.Style.MarginBottom;
                    if (outerH > lineHeight)
                    {
                        lineHeight = outerH;
                    }
                }

                var remaining = Math.Max(0f, contentWidth - usedWidth);
                float startOffset = 0f;
                float extraGap = 0f;
                switch (justify)
                {
                    case "flex-end" or "end" or "right":
                        startOffset = remaining;
                        break;
                    case "center":
                        startOffset = remaining * 0.5f;
                        break;
                    case "space-between":
                        if (line.Count > 1)
                        {
                            extraGap = remaining / (line.Count - 1);
                        }
                        break;
                    case "space-around":
                        extraGap = remaining / line.Count;
                        startOffset = extraGap * 0.5f;
                        break;
                    case "space-evenly":
                        extraGap = remaining / (line.Count + 1);
                        startOffset = extraGap;
                        break;
                }

                var cursorX = contentX + startOffset;
                for (var i = 0; i < line.Count; i++)
                {
                    var item = line[i];
                    var align = string.Equals(item.Style.AlignSelf, "auto", StringComparison.OrdinalIgnoreCase)
                        ? alignItems
                        : item.Style.AlignSelf.ToLowerInvariant();

                    var targetX = cursorX + item.Style.MarginLeft;
                    float targetY;
                    switch (align)
                    {
                        case "flex-end" or "end":
                            targetY = cursorY + lineHeight - item.Box.Height - item.Style.MarginBottom;
                            break;
                        case "center":
                            targetY = cursorY + (lineHeight - item.Box.Height) * 0.5f;
                            break;
                        case "stretch":
                            targetY = cursorY + item.Style.MarginTop;
                            var stretchedH = lineHeight - item.Style.MarginTop - item.Style.MarginBottom;
                            if (!item.Style.Height.HasValue && stretchedH > item.Box.Height)
                            {
                                item.Box.Height = stretchedH;
                                item.Box.UpdateBoxRects();
                            }
                            break;
                        default:
                            targetY = cursorY + item.Style.MarginTop;
                            break;
                    }

                    item.Box.Translate(targetX - item.Box.X, targetY - item.Box.Y);
                    flexBox.Children.Add(item.Box);
                    cursorX += item.Style.MarginLeft + item.Box.Width + item.Style.MarginRight + mainGap + extraGap;
                }

                cursorY += lineHeight;
                if (li < lines.Count - 1)
                {
                    cursorY += crossGap;
                }
            }

            return Math.Max(0f, cursorY - contentY);
        }
        else
        {
            // flex-direction: column / column-reverse
            var cursorY = contentY;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (!item.Box.IsAnonymous)
                {
                    LayoutBlockElement(item.Box, item.Element, contentX, cursorY, contentWidth, styles, vw, vh, 0);
                }
                else
                {
                    item.Box.Translate(contentX - item.Box.X, cursorY - item.Box.Y);
                }

                flexBox.Children.Add(item.Box);
                cursorY = item.Box.Y + item.Box.Height + item.Style.MarginBottom;
                if (i < items.Count - 1)
                {
                    cursorY += mainGap;
                }
            }

            var usedHeight = Math.Max(0f, cursorY - contentY);
            if (style.Height.HasValue && style.Height.Value > usedHeight)
            {
                var extra = style.Height.Value - usedHeight;
                var shift = justify switch
                {
                    "flex-end" or "end" => extra,
                    "center" => extra * 0.5f,
                    _ => 0f
                };
                if (shift > 0f)
                {
                    for (var i = 0; i < flexBox.Children.Count; i++)
                    {
                        flexBox.Children[i].Translate(0f, shift);
                    }
                }
            }

            return usedHeight;
        }
    }

    private static float LayoutTable(
        LayoutBox tableBox,
        DomElement tableEl,
        float contentX,
        float contentY,
        float contentWidth,
        Dictionary<DomElement, ComputedStyle> styles,
        int vw,
        int vh)
    {
        var tableStyle = tableBox.Style;
        var collapse = string.Equals(tableStyle.BorderCollapse, "collapse", StringComparison.OrdinalIgnoreCase);
        var spacing = collapse ? 0f : Math.Max(0f, tableStyle.BorderSpacing);

        // Collect all rows across thead/tbody/tfoot or direct tr children
        var rows = new List<(DomElement RowEl, ComputedStyle RowStyle, List<(DomElement CellEl, ComputedStyle CellStyle)> Cells)>();
        CollectTableRows(tableEl, styles, rows);

        if (rows.Count == 0)
        {
            return 0f;
        }

        var numCols = 0;
        for (var r = 0; r < rows.Count; r++)
        {
            if (rows[r].Cells.Count > numCols)
            {
                numCols = rows[r].Cells.Count;
            }
        }

        if (numCols == 0)
        {
            return 0f;
        }

        var totalSpacingX = spacing * (numCols + 1);
        var availCellSpace = Math.Max(0f, contentWidth - totalSpacingX);

        // Determine column widths (respect explicit widths or distribute proportionally to intrinsic widths)
        var colDesired = new float[numCols];
        var colExplicit = new bool[numCols];
        for (var r = 0; r < rows.Count; r++)
        {
            var cells = rows[r].Cells;
            for (var c = 0; c < cells.Count; c++)
            {
                var cellStyle = cells[c].CellStyle;
                var hPad = cellStyle.PaddingLeft + cellStyle.PaddingRight + cellStyle.BorderLeftWidth + cellStyle.BorderRightWidth;
                if (cellStyle.Width.HasValue)
                {
                    colDesired[c] = Math.Max(colDesired[c], cellStyle.Width.Value);
                    colExplicit[c] = true;
                }
                else
                {
                    var est = EstimateIntrinsicInlineWidth(cells[c].CellEl, cellStyle, styles) + hPad;
                    colDesired[c] = Math.Max(colDesired[c], Math.Max(32f, est));
                }
            }
        }

        var colWidths = new float[numCols];
        var sumDesired = 0f;
        for (var c = 0; c < numCols; c++)
        {
            sumDesired += colDesired[c];
        }

        if (sumDesired <= availCellSpace && tableStyle.Width.HasValue)
        {
            // Expand columns proportionally to fill explicit table width
            var scale = sumDesired > 0f ? availCellSpace / sumDesired : 1f;
            for (var c = 0; c < numCols; c++)
            {
                colWidths[c] = colDesired[c] * scale;
            }
        }
        else if (sumDesired > availCellSpace && sumDesired > 0f)
        {
            var scale = availCellSpace / sumDesired;
            for (var c = 0; c < numCols; c++)
            {
                colWidths[c] = colDesired[c] * scale;
            }
        }
        else
        {
            // Equal distribution if small table without explicit widths, else desired
            var equalW = availCellSpace / numCols;
            for (var c = 0; c < numCols; c++)
            {
                colWidths[c] = colExplicit[c] ? colDesired[c] : Math.Max(colDesired[c], equalW * 0.6f);
            }
        }

        var cursorY = contentY + spacing;
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            var rowBox = new LayoutBox
            {
                Element = row.RowEl,
                Style = row.RowStyle,
                X = contentX + spacing,
                Y = cursorY
            };

            var cursorX = contentX + spacing;
            var rowHeight = 0f;

            for (var c = 0; c < row.Cells.Count; c++)
            {
                var cell = row.Cells[c];
                var cellW = colWidths[c];
                var cellBox = new LayoutBox
                {
                    Element = cell.CellEl,
                    Style = cell.CellStyle
                };

                var hPad = cell.CellStyle.PaddingLeft + cell.CellStyle.PaddingRight + cell.CellStyle.BorderLeftWidth + cell.CellStyle.BorderRightWidth;
                var vPad = cell.CellStyle.PaddingTop + cell.CellStyle.PaddingBottom + cell.CellStyle.BorderTopWidth + cell.CellStyle.BorderBottomWidth;

                cellBox.X = cursorX;
                cellBox.Y = cursorY;
                cellBox.Width = cellW;

                var innerH = LayoutBlockChildren(
                    cellBox,
                    cell.CellEl,
                    cursorX + cell.CellStyle.BorderLeftWidth + cell.CellStyle.PaddingLeft,
                    cursorY + cell.CellStyle.BorderTopWidth + cell.CellStyle.PaddingTop,
                    Math.Max(0f, cellW - hPad),
                    styles,
                    vw,
                    vh);

                cellBox.Height = Math.Max(cell.CellStyle.Height ?? 0f, innerH + vPad);
                cellBox.UpdateBoxRects();
                rowBox.Children.Add(cellBox);

                if (cellBox.Height > rowHeight)
                {
                    rowHeight = cellBox.Height;
                }

                cursorX += cellW + spacing;
            }

            // Equalize all cell heights in this row
            for (var c = 0; c < rowBox.Children.Count; c++)
            {
                var cellBox = rowBox.Children[c];
                if (cellBox.Height < rowHeight)
                {
                    cellBox.Height = rowHeight;
                    cellBox.UpdateBoxRects();
                }
            }

            rowBox.Width = Math.Max(0f, cursorX - (contentX + spacing) - spacing);
            rowBox.Height = rowHeight;
            rowBox.UpdateBoxRects();
            tableBox.Children.Add(rowBox);

            cursorY += rowHeight + spacing;
        }

        return Math.Max(0f, cursorY - contentY);
    }

    private static void CollectTableRows(
        DomElement node,
        Dictionary<DomElement, ComputedStyle> styles,
        List<(DomElement RowEl, ComputedStyle RowStyle, List<(DomElement CellEl, ComputedStyle CellStyle)> Cells)> rows)
    {
        for (var i = 0; i < node.ChildNodes.Count; i++)
        {
            if (node.ChildNodes[i] is not DomElement child)
            {
                continue;
            }

            var style = GetStyle(child, styles);
            if (style.Display == CssDisplay.None)
            {
                continue;
            }

            if (style.Display == CssDisplay.TableRow || child.TagName == "tr")
            {
                var cells = new List<(DomElement, ComputedStyle)>();
                for (var j = 0; j < child.ChildNodes.Count; j++)
                {
                    if (child.ChildNodes[j] is DomElement cellEl)
                    {
                        var cellStyle = GetStyle(cellEl, styles);
                        if (cellStyle.Display != CssDisplay.None &&
                            (cellStyle.Display == CssDisplay.TableCell || cellEl.TagName is "td" or "th"))
                        {
                            cells.Add((cellEl, cellStyle));
                        }
                    }
                }
                rows.Add((child, style, cells));
            }
            else if (style.Display is CssDisplay.TableRowGroup or CssDisplay.TableHeaderGroup or CssDisplay.TableFooterGroup ||
                     child.TagName is "thead" or "tbody" or "tfoot")
            {
                CollectTableRows(child, styles, rows);
            }
        }
    }

    private static bool IsBlockFormattedElement(DomElement el, ComputedStyle style)
    {
        if (el.TagName == "hr")
        {
            return true;
        }

        if (style.Display is CssDisplay.Inline or CssDisplay.InlineBlock or CssDisplay.InlineFlex)
        {
            return false;
        }

        return style.IsBlockLevel;
    }

    private static bool IsFormOrReplacedElement(DomElement el) =>
        el.TagName is "input" or "button" or "textarea" or "select" or "img";

    private static (float Width, float Height) MeasureIntrinsicSize(DomElement el, ComputedStyle style, float maxWidth)
    {
        var hPad = style.PaddingLeft + style.PaddingRight + style.BorderLeftWidth + style.BorderRightWidth;
        var vPad = style.PaddingTop + style.PaddingBottom + style.BorderTopWidth + style.BorderBottomWidth;
        var lineH = Math.Max(style.LineHeight, BitmapFont.GetLineHeight(style.FontSize, 1.25f));

        switch (el.TagName)
        {
            case "input":
            {
                var type = (el.GetAttribute("type") ?? "text").ToLowerInvariant();
                if (type == "hidden")
                {
                    return (0f, 0f);
                }
                if (type is "checkbox" or "radio")
                {
                    return (16f, 16f);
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
                    var w = BitmapFont.MeasureTextWidth(label, style.FontSize, style.IsBold) + hPad + 12f;
                    return (Math.Max(48f, w), Math.Max(26f, lineH + vPad));
                }
                var sizeAttr = el.GetAttribute("size");
                var chars = int.TryParse(sizeAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s > 0
                    ? s
                    : 20;
                var inputW = chars * BitmapFont.GetCharAdvance('0', style.FontSize, style.IsBold) + hPad + 6f;
                return (Math.Min(Math.Max(60f, inputW), Math.Max(60f, maxWidth)), Math.Max(26f, lineH + vPad));
            }

            case "button":
            {
                var label = el.TextContent.Trim();
                if (string.IsNullOrEmpty(label))
                {
                    label = "Button";
                }
                var w = BitmapFont.MeasureTextWidth(label, style.FontSize, style.IsBold) + hPad + 12f;
                return (Math.Max(44f, w), Math.Max(26f, lineH + vPad));
            }

            case "textarea":
            {
                var cols = int.TryParse(el.GetAttribute("cols"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) && c > 0 ? c : 28;
                var rows = int.TryParse(el.GetAttribute("rows"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) && r > 0 ? r : 4;
                var w = cols * BitmapFont.GetCharAdvance('0', style.FontSize, style.IsBold) + hPad;
                var h = rows * lineH + vPad;
                return (Math.Min(Math.Max(100f, w), Math.Max(100f, maxWidth)), Math.Max(48f, h));
            }

            case "select":
            {
                var maxLabel = 8f;
                foreach (var opt in el.DescendantElements())
                {
                    if (opt.TagName == "option")
                    {
                        var lw = BitmapFont.MeasureTextWidth(opt.TextContent.Trim(), style.FontSize, style.IsBold);
                        if (lw > maxLabel)
                        {
                            maxLabel = lw;
                        }
                    }
                }
                var w = maxLabel + hPad + 24f; // space for arrow
                return (Math.Max(100f, w), Math.Max(26f, lineH + vPad));
            }

            case "img":
            {
                var hasW = TryParseHtmlDimension(el.GetAttribute("width"), out var attrW);
                var hasH = TryParseHtmlDimension(el.GetAttribute("height"), out var attrH);
                var w = hasW ? attrW : (style.Width ?? 120f);
                var h = hasH ? attrH : (style.Height ?? 80f);
                return (Math.Max(0f, w), Math.Max(0f, h));
            }

            default:
                return (0f, 0f);
        }
    }

    private static bool TryParseHtmlDimension(string? raw, out float value)
    {
        value = 0f;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }
        var trimmed = raw.Trim();
        if (trimmed.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^2].Trim();
        }
        return float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value >= 0f;
    }

    private static float EstimateIntrinsicInlineWidth(DomElement el, ComputedStyle style, Dictionary<DomElement, ComputedStyle> styles)
    {
        if (IsFormOrReplacedElement(el))
        {
            return MeasureIntrinsicSize(el, style, 2000f).Width;
        }

        var text = el.TextContent;
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        var collapsed = CollapseWhitespaceSimple(text);
        var w = BitmapFont.MeasureTextWidth(collapsed, style.FontSize, style.IsBold);
        var hPad = style.PaddingLeft + style.PaddingRight + style.BorderLeftWidth + style.BorderRightWidth;
        return w + hPad;
    }

    private static string CollapseWhitespaceSimple(string input)
    {
        var sb = new StringBuilder(input.Length);
        var inSpace = false;
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (char.IsWhiteSpace(c))
            {
                if (!inSpace)
                {
                    sb.Append(' ');
                    inSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                inSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static float? ResolveBoxWidth(ComputedStyle style, float availableWidth, float horizPadBorder)
    {
        float? raw = null;
        if (style.Width.HasValue)
        {
            raw = style.Width.Value;
        }
        else if (style.WidthPercent.HasValue)
        {
            raw = availableWidth * (style.WidthPercent.Value / 100f);
        }

        if (!raw.HasValue)
        {
            return null;
        }

        if (string.Equals(style.BoxSizing, "border-box", StringComparison.OrdinalIgnoreCase))
        {
            return Math.Max(0f, raw.Value);
        }

        return Math.Max(0f, raw.Value + horizPadBorder);
    }

    private static float? ResolveBoxHeight(ComputedStyle style, int viewportHeight, float vertPadBorder)
    {
        float? raw = null;
        if (style.Height.HasValue)
        {
            raw = style.Height.Value;
        }
        else if (style.HeightPercent.HasValue)
        {
            raw = viewportHeight * (style.HeightPercent.Value / 100f);
        }

        if (!raw.HasValue)
        {
            return null;
        }

        if (string.Equals(style.BoxSizing, "border-box", StringComparison.OrdinalIgnoreCase))
        {
            return Math.Max(0f, raw.Value);
        }

        return Math.Max(0f, raw.Value + vertPadBorder);
    }

    private static float ClampWidth(float width, ComputedStyle style, float availableWidth, float horizPadBorder)
    {
        var isBorderBox = string.Equals(style.BoxSizing, "border-box", StringComparison.OrdinalIgnoreCase);
        if (style.MinWidth.HasValue)
        {
            var minW = isBorderBox ? style.MinWidth.Value : style.MinWidth.Value + horizPadBorder;
            if (width < minW) width = minW;
        }
        if (style.MaxWidth.HasValue)
        {
            var maxW = isBorderBox ? style.MaxWidth.Value : style.MaxWidth.Value + horizPadBorder;
            if (width > maxW) width = maxW;
        }
        _ = availableWidth;
        return Math.Max(0f, width);
    }

    private static float ClampHeight(float height, ComputedStyle style, int viewportHeight, float vertPadBorder)
    {
        var isBorderBox = string.Equals(style.BoxSizing, "border-box", StringComparison.OrdinalIgnoreCase);
        if (style.MinHeight.HasValue)
        {
            var minH = isBorderBox ? style.MinHeight.Value : style.MinHeight.Value + vertPadBorder;
            if (height < minH) height = minH;
        }
        if (style.MaxHeight.HasValue)
        {
            var maxH = isBorderBox ? style.MaxHeight.Value : style.MaxHeight.Value + vertPadBorder;
            if (height > maxH) height = maxH;
        }
        _ = viewportHeight;
        return Math.Max(0f, height);
    }

    private static void ApplyRelativeOffset(LayoutBox box, ComputedStyle style)
    {
        if (!string.Equals(style.Position, "relative", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var dx = style.Left ?? (style.Right.HasValue ? -style.Right.Value : 0f);
        var dy = style.Top ?? (style.Bottom.HasValue ? -style.Bottom.Value : 0f);
        if (Math.Abs(dx) > 0.001f || Math.Abs(dy) > 0.001f)
        {
            box.Translate(dx, dy);
        }
    }

    private static float CollapseMargins(float a, float b)
    {
        if (a >= 0f && b >= 0f)
        {
            return Math.Max(a, b);
        }
        return a + b;
    }

    private static bool IsMonospace(string? fontFamily)
    {
        if (string.IsNullOrEmpty(fontFamily))
        {
            return false;
        }

        return fontFamily.Contains("mono", StringComparison.OrdinalIgnoreCase) ||
               fontFamily.Contains("courier", StringComparison.OrdinalIgnoreCase) ||
               fontFamily.Contains("consolas", StringComparison.OrdinalIgnoreCase);
    }

    private static string ApplyTextTransform(string text, string? transform)
    {
        if (string.IsNullOrEmpty(transform) || string.Equals(transform, "none", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        return transform.ToLowerInvariant() switch
        {
            "uppercase" => text.ToUpperInvariant(),
            "lowercase" => text.ToLowerInvariant(),
            "capitalize" => CapitalizeWords(text),
            _ => text
        };
    }

    private static string CapitalizeWords(string text)
    {
        var chars = text.ToCharArray();
        var atBoundary = true;
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsWhiteSpace(chars[i]))
            {
                atBoundary = true;
            }
            else if (atBoundary)
            {
                chars[i] = char.ToUpperInvariant(chars[i]);
                atBoundary = false;
            }
        }
        return new string(chars);
    }

    private static float ComputeMaxRight(LayoutBox box)
    {
        var max = box.BorderRect.Right;
        for (var i = 0; i < box.Children.Count; i++)
        {
            var r = ComputeMaxRight(box.Children[i]);
            if (r > max) max = r;
        }
        return max;
    }

    private static float ComputeMaxBottom(LayoutBox box)
    {
        var max = box.BorderRect.Bottom;
        for (var i = 0; i < box.Children.Count; i++)
        {
            var b = ComputeMaxBottom(box.Children[i]);
            if (b > max) max = b;
        }
        return max;
    }
}
