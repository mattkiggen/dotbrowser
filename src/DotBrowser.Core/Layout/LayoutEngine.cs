using System.Globalization;
using System.Text;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Rendering;

namespace DotBrowser.Core.Layout;

public static class LayoutEngine
{
    private readonly struct PendingPositioned
    {
        public required LayoutBox ParentBox { get; init; }
        public required DomElement Element { get; init; }
        public required ComputedStyle Style { get; init; }
        public required bool IsFixed { get; init; }
    }

    private sealed class LayoutContext
    {
        public required Dictionary<DomElement, ComputedStyle> Styles { get; init; }
        public required int ViewportWidth { get; init; }
        public required int ViewportHeight { get; init; }
        public List<PendingPositioned> FixedElements { get; } = [];
        public Dictionary<DomElement, float> IntrinsicWidthCache { get; } = [];
    }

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

        var ctx = new LayoutContext
        {
            Styles = styles,
            ViewportWidth = vw,
            ViewportHeight = vh
        };

        var rootElement = document.Body ?? document.DocumentElement;
        var rootStyle = rootElement is not null ? GetStyle(rootElement, styles) : new ComputedStyle
        {
            Display = CssDisplay.Block,
            BackgroundColor = RgbaColor.White,
            Color = RgbaColor.Black,
            FontSize = 16f,
            LineHeight = 22.4f
        };

        var htmlElement = document.DocumentElement;
        var effectiveBg = rootStyle.BackgroundColor;
        if (effectiveBg.A == 0 && htmlElement is not null && styles.TryGetValue(htmlElement, out var htmlStyle) && htmlStyle.BackgroundColor.A > 0)
        {
            effectiveBg = htmlStyle.BackgroundColor;
        }
        if (effectiveBg.A == 0 && rootStyle.BackgroundGradient is null)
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
            LayoutBlockElement(rootBox, rootElement, 0f, 0f, vw, ctx, listCounter: 0, positionedAncestor: null, explicitContainingHeight: vh);
            if (rootBox.Width < vw)
            {
                rootBox.Width = vw;
            }
            if (rootBox.Height < vh)
            {
                rootBox.Height = vh;
            }
            rootBox.UpdateBoxRects();

            if (rootBox.Style.BackgroundColor.A == 0 && rootBox.Style.BackgroundGradient is null && effectiveBg.A > 0)
            {
                rootBox.Style = CloneStyleWithBg(rootBox.Style, effectiveBg);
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

        // Layout position: fixed elements against the viewport
        var viewportRect = new LayoutRect(0f, 0f, vw, vh);
        for (var i = 0; i < ctx.FixedElements.Count; i++)
        {
            var fixedItem = ctx.FixedElements[i];
            var fixedBox = LayoutOutOfFlowBox(fixedItem.Element, fixedItem.Style, viewportRect, ctx, rootBox);
            rootBox.Children.Add(fixedBox);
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

    private static bool IsPositioned(ComputedStyle style) =>
        style.Position is not ("static" or "") &&
        !string.IsNullOrEmpty(style.Position);

    private static bool IsAbsoluteOrFixed(ComputedStyle style) =>
        string.Equals(style.Position, "absolute", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(style.Position, "fixed", StringComparison.OrdinalIgnoreCase);

    private static ComputedStyle CloneStyleWithBg(ComputedStyle source, RgbaColor bg)
    {
        var copy = new ComputedStyle
        {
            Display = source.Display,
            Visibility = source.Visibility,
            Position = source.Position,
            Float = source.Float,
            Clear = source.Clear,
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
            BackgroundGradient = source.BackgroundGradient,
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
        copy.BoxShadows.AddRange(source.BoxShadows);
        return copy;
    }

    private static void LayoutBlockElement(
        LayoutBox box,
        DomElement element,
        float containerX,
        float containerY,
        float availableWidth,
        LayoutContext ctx,
        int listCounter,
        LayoutBox? positionedAncestor,
        float? explicitContainingHeight = null,
        float? forcedBorderBoxWidth = null,
        float? forcedBorderBoxHeight = null)
    {
        var style = box.Style;
        var horizPadBorder = style.PaddingLeft + style.PaddingRight + style.BorderLeftWidth + style.BorderRightWidth;
        var vertPadBorder = style.PaddingTop + style.PaddingBottom + style.BorderTopWidth + style.BorderBottomWidth;
        var pctHeightBase = explicitContainingHeight;

        float borderBoxWidth;
        if (forcedBorderBoxWidth.HasValue)
        {
            borderBoxWidth = forcedBorderBoxWidth.Value;
        }
        else if (element.TagName == "hr")
        {
            borderBoxWidth = ResolveBoxWidth(style, availableWidth, horizPadBorder) ??
                             Math.Max(0f, availableWidth - style.MarginLeft - style.MarginRight);
        }
        else
        {
            var explicitW = ResolveBoxWidth(style, availableWidth, horizPadBorder);
            borderBoxWidth = explicitW ?? Math.Max(0f, availableWidth - style.MarginLeft - style.MarginRight);
        }

        borderBoxWidth = ClampWidth(borderBoxWidth, style, horizPadBorder);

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

        if (element.TagName == "hr")
        {
            var ruleHeight = Math.Max(1f, style.BorderTopWidth + style.BorderBottomWidth + vertPadBorder);
            box.Height = style.Height.HasValue ? Math.Max(ruleHeight, style.Height.Value) : ruleHeight;
            box.UpdateBoxRects();
            ApplyRelativeOffset(box, style);
            return;
        }

        if (style.Display == CssDisplay.ListItem && !string.Equals(style.ListStyleType, "none", StringComparison.OrdinalIgnoreCase))
        {
            var parentListStyle = element.ParentElement is not null
                ? GetStyle(element.ParentElement, ctx.Styles).ListStyleType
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
            var markerWidth = FontRegistry.MeasureTextWidth(box.ListMarker, style.FontSize, style.IsBold, style.IsItalic, IsMonospace(style.FontFamily), style.FontFamily);
            box.ListMarkerX = contentX - markerWidth - Math.Max(6f, style.FontSize * 0.4f);
            box.ListMarkerY = contentY;
        }

        // If this box establishes a containing block for position: absolute descendants
        var nextPosAncestor = IsPositioned(style) ? box : positionedAncestor;
        List<PendingPositioned>? localAbsolutes = null;
        if (IsPositioned(style))
        {
            localAbsolutes = [];
        }

        var explicitH = forcedBorderBoxHeight ?? ResolveBoxHeight(style, pctHeightBase, vertPadBorder);
        var childContainingHeight = explicitH.HasValue ? Math.Max(0f, explicitH.Value - vertPadBorder) : (float?)null;

        float innerHeight;
        if (style.Display is CssDisplay.Flex or CssDisplay.InlineFlex)
        {
            innerHeight = LayoutFlexContainer(box, element, contentX, contentY, contentWidth, ctx, nextPosAncestor, localAbsolutes, childContainingHeight);
        }
        else if (style.Display == CssDisplay.Grid)
        {
            innerHeight = LayoutGridContainer(box, element, contentX, contentY, contentWidth, ctx, nextPosAncestor, localAbsolutes);
        }
        else if (style.Display == CssDisplay.Table)
        {
            innerHeight = LayoutTable(box, element, contentX, contentY, contentWidth, ctx, nextPosAncestor);
        }
        else if (IsFormOrReplacedElement(element))
        {
            var intrinsic = MeasureIntrinsicSize(element, style, contentWidth);
            if (!forcedBorderBoxWidth.HasValue && !style.Width.HasValue && !style.WidthPercent.HasValue)
            {
                box.Width = ClampWidth(intrinsic.Width, style, horizPadBorder);
            }
            innerHeight = Math.Max(0f, intrinsic.Height - vertPadBorder);
        }
        else
        {
            innerHeight = LayoutBlockChildren(box, element, contentX, contentY, contentWidth, ctx, nextPosAncestor, localAbsolutes, childContainingHeight);
        }

        var borderBoxHeight = explicitH ?? (innerHeight + vertPadBorder);
        borderBoxHeight = ClampHeight(borderBoxHeight, style, vertPadBorder);
        box.Height = borderBoxHeight;
        box.UpdateBoxRects();

        // Now that this box has final dimensions, lay out any position: absolute descendants anchored to it
        if (localAbsolutes is { Count: > 0 })
        {
            var containingRect = box.PaddingRect;
            for (var i = 0; i < localAbsolutes.Count; i++)
            {
                var item = localAbsolutes[i];
                var absBox = LayoutOutOfFlowBox(item.Element, item.Style, containingRect, ctx, box);
                item.ParentBox.Children.Add(absBox);
            }
        }

        ApplyRelativeOffset(box, style);
    }

    private static LayoutBox LayoutOutOfFlowBox(
        DomElement element,
        ComputedStyle style,
        LayoutRect containingRect,
        LayoutContext ctx,
        LayoutBox positionedAncestor)
    {
        var box = new LayoutBox
        {
            Element = element,
            Style = style,
            IsOutOfFlow = true
        };

        var hPadBorder = style.PaddingLeft + style.PaddingRight + style.BorderLeftWidth + style.BorderRightWidth;
        var vPadBorder = style.PaddingTop + style.PaddingBottom + style.BorderTopWidth + style.BorderBottomWidth;

        // Determine width: explicit -> left+right stretch -> shrink-to-fit
        float width;
        var explicitW = ResolveBoxWidth(style, containingRect.Width, hPadBorder);
        if (explicitW.HasValue)
        {
            width = explicitW.Value;
        }
        else if (style.Left.HasValue && style.Right.HasValue)
        {
            width = Math.Max(0f, containingRect.Width - style.Left.Value - style.Right.Value - style.MarginLeft - style.MarginRight);
        }
        else if (IsFormOrReplacedElement(element))
        {
            width = MeasureIntrinsicSize(element, style, containingRect.Width).Width;
        }
        else
        {
            width = Math.Min(containingRect.Width, Math.Max(0f, EstimateIntrinsicInlineWidth(element, style, ctx)));
        }

        width = ClampWidth(width, style, hPadBorder);

        // Compute X coordinate relative to containing block
        float targetX;
        if (style.Left.HasValue)
        {
            targetX = containingRect.X + style.Left.Value + style.MarginLeft;
        }
        else if (style.Right.HasValue)
        {
            targetX = containingRect.Right - style.Right.Value - width - style.MarginRight;
        }
        else
        {
            targetX = containingRect.X + style.MarginLeft;
        }

        // Compute Y coordinate relative to containing block
        float? explicitH = ResolveBoxHeight(style, containingRect.Height, vPadBorder);
        if (!explicitH.HasValue && style.Top.HasValue && style.Bottom.HasValue)
        {
            explicitH = Math.Max(0f, containingRect.Height - style.Top.Value - style.Bottom.Value - style.MarginTop - style.MarginBottom);
        }

        // Layout children at temporary origin (0, 0) with resolved width
        var savedLeft = style.MarginLeft;
        var savedTop = style.MarginTop;
        style.MarginLeft = 0f;
        style.MarginTop = 0f;
        LayoutBlockElement(box, element, 0f, 0f, width, ctx, listCounter: 0, positionedAncestor: positionedAncestor, explicitContainingHeight: containingRect.Height);
        style.MarginLeft = savedLeft;
        style.MarginTop = savedTop;

        if (explicitH.HasValue)
        {
            box.Height = ClampHeight(explicitH.Value, style, vPadBorder);
            box.UpdateBoxRects();
        }

        float targetY;
        if (style.Top.HasValue)
        {
            targetY = containingRect.Y + style.Top.Value + style.MarginTop;
        }
        else if (style.Bottom.HasValue)
        {
            targetY = containingRect.Bottom - style.Bottom.Value - box.Height - style.MarginBottom;
        }
        else
        {
            targetY = containingRect.Y + style.MarginTop;
        }

        // Undo relative offset if any and move to exact out-of-flow coordinates
        box.Translate(targetX - box.X, targetY - box.Y);
        return box;
    }

    private static float LayoutBlockChildren(
        LayoutBox parentBox,
        DomElement container,
        float contentX,
        float contentY,
        float contentWidth,
        LayoutContext ctx,
        LayoutBox? positionedAncestor,
        List<PendingPositioned>? localAbsolutes,
        float? explicitContainingHeight = null)
    {
        var cursorY = contentY;
        var prevMarginBottom = 0f;
        var hasPrevBlock = false;
        var inlineBuffer = new List<DomNode>();
        var listIndex = 0;

        var leftFloats = new List<LayoutRect>();
        var rightFloats = new List<LayoutRect>();

        (float leftEdge, float rightEdge) GetAvailableSpanAt(float y, float minHeight)
        {
            var left = contentX;
            var right = contentX + contentWidth;
            var bandBottom = y + Math.Max(1f, minHeight);

            for (var i = 0; i < leftFloats.Count; i++)
            {
                var f = leftFloats[i];
                if (f.Bottom > y && f.Y < bandBottom && f.Right > left)
                {
                    left = f.Right;
                }
            }
            for (var i = 0; i < rightFloats.Count; i++)
            {
                var f = rightFloats[i];
                if (f.Bottom > y && f.Y < bandBottom && f.X < right)
                {
                    right = f.X;
                }
            }
            return (left, Math.Max(left, right));
        }

        float ClearFloats(float y, string clearMode)
        {
            var result = y;
            if (clearMode is "left" or "both")
            {
                for (var i = 0; i < leftFloats.Count; i++)
                {
                    if (leftFloats[i].Bottom > result) result = leftFloats[i].Bottom;
                }
            }
            if (clearMode is "right" or "both")
            {
                for (var i = 0; i < rightFloats.Count; i++)
                {
                    if (rightFloats[i].Bottom > result) result = rightFloats[i].Bottom;
                }
            }
            return result;
        }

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

            var (spanLeft, spanRight) = GetAvailableSpanAt(cursorY, parentBox.Style.FontSize);
            var usedHeight = LayoutInlineRun(
                parentBox,
                inlineBuffer,
                spanLeft,
                cursorY,
                Math.Max(0f, spanRight - spanLeft),
                parentBox.Style,
                ctx,
                positionedAncestor);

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
                var childStyle = GetStyle(childEl, ctx.Styles);
                if (childStyle.Display == CssDisplay.None)
                {
                    continue;
                }

                // Out-of-flow absolute / fixed positioning
                if (IsAbsoluteOrFixed(childStyle))
                {
                    FlushInline();
                    var isFixed = string.Equals(childStyle.Position, "fixed", StringComparison.OrdinalIgnoreCase);
                    if (isFixed)
                    {
                        ctx.FixedElements.Add(new PendingPositioned
                        {
                            ParentBox = parentBox,
                            Element = childEl,
                            Style = childStyle,
                            IsFixed = true
                        });
                    }
                    else if (localAbsolutes is not null)
                    {
                        localAbsolutes.Add(new PendingPositioned
                        {
                            ParentBox = parentBox,
                            Element = childEl,
                            Style = childStyle,
                            IsFixed = false
                        });
                    }
                    else
                    {
                        // Anchor directly to viewport if no positioned ancestor exists
                        var absBox = LayoutOutOfFlowBox(childEl, childStyle, new LayoutRect(0f, 0f, ctx.ViewportWidth, ctx.ViewportHeight), ctx, parentBox);
                        parentBox.Children.Add(absBox);
                    }
                    continue;
                }

                // Floated elements (float: left / right)
                var floatMode = childStyle.Float.ToLowerInvariant();
                if (floatMode is "left" or "right")
                {
                    FlushInline();
                    var clearMode = childStyle.Clear.ToLowerInvariant();
                    var floatY = clearMode is "left" or "right" or "both"
                        ? ClearFloats(cursorY, clearMode)
                        : cursorY;

                    var hPadBorder = childStyle.PaddingLeft + childStyle.PaddingRight + childStyle.BorderLeftWidth + childStyle.BorderRightWidth;
                    var floatWidth = ResolveBoxWidth(childStyle, contentWidth, hPadBorder) ??
                                     (IsFormOrReplacedElement(childEl)
                                         ? MeasureIntrinsicSize(childEl, childStyle, contentWidth).Width
                                         : Math.Min(contentWidth, EstimateIntrinsicInlineWidth(childEl, childStyle, ctx)));
                    floatWidth = ClampWidth(floatWidth, childStyle, hPadBorder);
                    var outerFloatW = floatWidth + childStyle.MarginLeft + childStyle.MarginRight;

                    // Drop below blocking floats if not enough horizontal space remains
                    var (spanLeft, spanRight) = GetAvailableSpanAt(floatY, childStyle.FontSize);
                    var safety = 0;
                    while (outerFloatW > (spanRight - spanLeft) + 0.5f && (spanLeft > contentX || spanRight < contentX + contentWidth) && safety++ < 20)
                    {
                        var nextY = float.MaxValue;
                        for (var fi = 0; fi < leftFloats.Count; fi++)
                        {
                            if (leftFloats[fi].Bottom > floatY && leftFloats[fi].Bottom < nextY) nextY = leftFloats[fi].Bottom;
                        }
                        for (var fi = 0; fi < rightFloats.Count; fi++)
                        {
                            if (rightFloats[fi].Bottom > floatY && rightFloats[fi].Bottom < nextY) nextY = rightFloats[fi].Bottom;
                        }
                        if (nextY == float.MaxValue) break;
                        floatY = nextY;
                        (spanLeft, spanRight) = GetAvailableSpanAt(floatY, childStyle.FontSize);
                    }

                    var floatBox = new LayoutBox { Element = childEl, Style = childStyle };
                    var targetX = floatMode == "left"
                        ? spanLeft
                        : Math.Max(spanLeft, spanRight - outerFloatW);

                    LayoutBlockElement(floatBox, childEl, targetX, floatY, outerFloatW, ctx, 0, positionedAncestor);
                    parentBox.Children.Add(floatBox);

                    var occupied = new LayoutRect(
                        floatBox.X - childStyle.MarginLeft,
                        floatBox.Y - childStyle.MarginTop,
                        floatBox.Width + childStyle.MarginLeft + childStyle.MarginRight,
                        floatBox.Height + childStyle.MarginTop + childStyle.MarginBottom);

                    if (floatMode == "left")
                    {
                        leftFloats.Add(occupied);
                    }
                    else
                    {
                        rightFloats.Add(occupied);
                    }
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

                    var clearMode = childStyle.Clear.ToLowerInvariant();
                    if (clearMode is "left" or "right" or "both")
                    {
                        var cleared = ClearFloats(cursorY, clearMode);
                        if (cleared > cursorY)
                        {
                            cursorY = cleared;
                            prevMarginBottom = 0f;
                            hasPrevBlock = false;
                        }
                    }

                    if (childStyle.Display == CssDisplay.ListItem)
                    {
                        listIndex++;
                    }

                    var collapsedGap = hasPrevBlock
                        ? CollapseMargins(prevMarginBottom, childStyle.MarginTop)
                        : childStyle.MarginTop;

                    var childBox = new LayoutBox
                    {
                        Element = childEl,
                        Style = childStyle
                    };

                    var targetY = cursorY + collapsedGap - childStyle.MarginTop;
                    LayoutBlockElement(childBox, childEl, contentX, targetY, contentWidth, ctx, listIndex, positionedAncestor, explicitContainingHeight);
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

        // Ensure block formatting context encloses floats
        var floatBottom = ClearFloats(cursorY, "both");
        if (floatBottom > cursorY)
        {
            cursorY = floatBottom;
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
        LayoutContext ctx,
        LayoutBox? positionedAncestor)
    {
        var items = new List<InlineItem>();
        var preserveWs = containerStyle.WhiteSpace is "pre" or "pre-wrap";

        for (var i = 0; i < nodes.Count; i++)
        {
            CollectInlineItems(nodes[i], containerStyle, parentBox.Element, preserveWs, items, ctx, positionedAncestor);
        }

        if (items.Count == 0)
        {
            return 0f;
        }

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
        var defaultLineH = Math.Max(containerStyle.LineHeight, FontRegistry.GetLineHeight(containerStyle.FontSize, 1.25f, containerStyle.IsBold, containerStyle.IsItalic, IsMonospace(containerStyle.FontFamily), containerStyle.FontFamily));
        var textAlign = containerStyle.TextAlign.ToLowerInvariant();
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
                if (line[ii].Height > maxH) maxH = line[ii].Height;
            }
            if (maxH <= 0f) maxH = defaultLineH;

            var offsetX = textAlign switch
            {
                "center" => Math.Max(0f, (maxWidth - totalW) * 0.5f),
                "right" or "end" => Math.Max(0f, maxWidth - totalW),
                _ => 0f
            };

            var x = startX + offsetX;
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
                    ApplyRelativeOffset(box, item.Style);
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
                    string.Equals(activeRun.FontFamily, item.Style.FontFamily, StringComparison.Ordinal) &&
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
                        FontFamily = item.Style.FontFamily,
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

        foreach (var kv in inlineElementRects)
        {
            var r = kv.Value;
            var fragBox = new LayoutBox
            {
                Element = kv.Key,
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
        LayoutContext ctx,
        LayoutBox? positionedAncestor)
    {
        if (node is DomText textNode)
        {
            var raw = textNode.Data;
            if (string.IsNullOrEmpty(raw)) return;

            var transformed = ApplyTextTransform(raw, currentStyle.TextTransform);
            var fontSize = currentStyle.FontSize;
            var bold = currentStyle.IsBold;
            var italic = currentStyle.IsItalic;
            var mono = IsMonospace(currentStyle.FontFamily);
            var lineH = Math.Max(currentStyle.LineHeight, FontRegistry.GetLineHeight(fontSize, 1.25f, bold, italic, mono, currentStyle.FontFamily));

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
                                    Width = FontRegistry.MeasureTextWidth(seg, fontSize, bold, italic, mono, currentStyle.FontFamily),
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

            var pos = 0;
            while (pos < transformed.Length)
            {
                if (char.IsWhiteSpace(transformed[pos]))
                {
                    while (pos < transformed.Length && char.IsWhiteSpace(transformed[pos])) pos++;
                    if (items.Count == 0 || !items[^1].IsWhitespace)
                    {
                        items.Add(new InlineItem
                        {
                            Text = " ",
                            IsWhitespace = true,
                            Style = currentStyle,
                            Element = currentElement,
                            Width = FontRegistry.GetCharAdvance(' ', fontSize, bold, italic, mono, currentStyle.FontFamily),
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
                    while (pos < transformed.Length && !char.IsWhiteSpace(transformed[pos])) pos++;
                    var word = transformed[wordStart..pos];
                    items.Add(new InlineItem
                    {
                        Text = word,
                        IsWhitespace = false,
                        Style = currentStyle,
                        Element = currentElement,
                        Width = FontRegistry.MeasureTextWidth(word, fontSize, bold, italic, mono, currentStyle.FontFamily),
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
            var elStyle = GetStyle(el, ctx.Styles);
            if (elStyle.Display == CssDisplay.None) return;

            if (el.TagName == "br")
            {
                items.Add(new InlineItem
                {
                    IsLineBreak = true,
                    Height = Math.Max(currentStyle.LineHeight, FontRegistry.GetLineHeight(currentStyle.FontSize, 1.25f, currentStyle.IsBold, currentStyle.IsItalic, IsMonospace(currentStyle.FontFamily), currentStyle.FontFamily)),
                    Style = elStyle,
                    Element = el
                });
                return;
            }

            if (IsFormOrReplacedElement(el) || elStyle.Display is CssDisplay.InlineBlock or CssDisplay.InlineFlex)
            {
                var atomicBox = new LayoutBox { Element = el, Style = elStyle };

                if (IsFormOrReplacedElement(el))
                {
                    var intrinsic = MeasureIntrinsicSize(el, elStyle, ctx.ViewportWidth);
                    var horizPadBorder = elStyle.PaddingLeft + elStyle.PaddingRight + elStyle.BorderLeftWidth + elStyle.BorderRightWidth;
                    var vertPadBorder = elStyle.PaddingTop + elStyle.PaddingBottom + elStyle.BorderTopWidth + elStyle.BorderBottomWidth;
                    atomicBox.Width = ResolveBoxWidth(elStyle, ctx.ViewportWidth, horizPadBorder) ?? intrinsic.Width;
                    atomicBox.Height = ResolveBoxHeight(elStyle, null, vertPadBorder) ?? intrinsic.Height;
                    atomicBox.Width = ClampWidth(atomicBox.Width, elStyle, horizPadBorder);
                    atomicBox.Height = ClampHeight(atomicBox.Height, elStyle, vertPadBorder);
                    atomicBox.UpdateBoxRects();
                }
                else
                {
                    var horizPadBorder = elStyle.PaddingLeft + elStyle.PaddingRight + elStyle.BorderLeftWidth + elStyle.BorderRightWidth;
                    var estWidth = ResolveBoxWidth(elStyle, ctx.ViewportWidth, horizPadBorder) ??
                                   Math.Min(ctx.ViewportWidth, EstimateIntrinsicInlineWidth(el, elStyle, ctx));
                    LayoutBlockElement(atomicBox, el, 0f, 0f, estWidth + elStyle.MarginLeft + elStyle.MarginRight, ctx, 0, positionedAncestor);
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
                CollectInlineItems(el.ChildNodes[i], elStyle, el, elPreserve, items, ctx, positionedAncestor);
            }
        }
    }

    private static float LayoutGridContainer(
        LayoutBox gridBox,
        DomElement container,
        float contentX,
        float contentY,
        float contentWidth,
        LayoutContext ctx,
        LayoutBox? positionedAncestor,
        List<PendingPositioned>? localAbsolutes)
    {
        var style = gridBox.Style;
        var colGap = style.ColumnGap > 0f ? style.ColumnGap : style.Gap;
        var rowGap = style.RowGap > 0f ? style.RowGap : style.Gap;

        var children = new List<(DomElement Element, ComputedStyle Style)>();
        for (var i = 0; i < container.ChildNodes.Count; i++)
        {
            if (container.ChildNodes[i] is not DomElement childEl) continue;
            var childStyle = GetStyle(childEl, ctx.Styles);
            if (childStyle.Display == CssDisplay.None) continue;

            if (IsAbsoluteOrFixed(childStyle))
            {
                if (string.Equals(childStyle.Position, "fixed", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.FixedElements.Add(new PendingPositioned { ParentBox = gridBox, Element = childEl, Style = childStyle, IsFixed = true });
                }
                else if (localAbsolutes is not null)
                {
                    localAbsolutes.Add(new PendingPositioned { ParentBox = gridBox, Element = childEl, Style = childStyle, IsFixed = false });
                }
                continue;
            }
            children.Add((childEl, childStyle));
        }

        if (children.Count == 0)
        {
            return 0f;
        }

        // Parse grid-template-columns tracks
        var colTracks = ParseGridTracks(style.GridTemplateColumns);
        if (colTracks.Count == 0)
        {
            colTracks.Add(new GridTrack { Kind = GridTrackKind.Fr, Value = 1f });
        }

        var numCols = colTracks.Count;
        var totalColGaps = Math.Max(0, numCols - 1) * colGap;
        var colWidths = ResolveTrackSizes(colTracks, Math.Max(0f, contentWidth - totalColGaps));

        // Parse optional grid-template-rows tracks
        var rowTracks = ParseGridTracks(style.GridTemplateRows);

        // Place children into grid cells with optional grid-column/grid-row placement or span
        var placements = new List<(LayoutBox Box, DomElement El, ComputedStyle Style, int Row, int Col, int RowSpan, int ColSpan)>();
        var occupied = new HashSet<(int Row, int Col)>();
        var maxRow = 0;
        var cursorRow = 0;
        var cursorCol = 0;

        for (var i = 0; i < children.Count; i++)
        {
            var (el, childStyle) = children[i];
            var (hasColStart, colStart, colSpan) = ParseGridPlacement(childStyle.GridColumn, numCols);
            var (hasRowStart, rowStart, rowSpan) = ParseGridPlacement(childStyle.GridRow, 100);

            int r, c;
            if (hasRowStart && hasColStart)
            {
                r = rowStart;
                c = Math.Clamp(colStart, 0, numCols - 1);
            }
            else if (hasColStart)
            {
                c = Math.Clamp(colStart, 0, numCols - 1);
                r = cursorRow;
                while (IsRegionOccupied(occupied, r, c, rowSpan, Math.Min(colSpan, numCols - c))) r++;
            }
            else
            {
                r = hasRowStart ? rowStart : cursorRow;
                c = hasRowStart ? 0 : cursorCol;
                var effectiveColSpan = Math.Min(colSpan, numCols);
                while (true)
                {
                    if (c + effectiveColSpan > numCols)
                    {
                        r++;
                        c = 0;
                    }
                    if (!IsRegionOccupied(occupied, r, c, rowSpan, effectiveColSpan))
                    {
                        break;
                    }
                    c++;
                }
            }

            colSpan = Math.Min(colSpan, numCols - c);
            for (var rr = r; rr < r + rowSpan; rr++)
            {
                for (var cc = c; cc < c + colSpan; cc++)
                {
                    occupied.Add((rr, cc));
                }
            }

            if (r + rowSpan > maxRow) maxRow = r + rowSpan;

            var childBox = new LayoutBox { Element = el, Style = childStyle };
            placements.Add((childBox, el, childStyle, r, c, rowSpan, colSpan));

            if (!hasRowStart && !hasColStart)
            {
                cursorRow = r;
                cursorCol = c + colSpan;
                if (cursorCol >= numCols)
                {
                    cursorCol = 0;
                    cursorRow++;
                }
            }
        }

        // Precompute column X offsets
        var colX = new float[numCols];
        var cx = contentX;
        for (var c = 0; c < numCols; c++)
        {
            colX[c] = cx;
            cx += colWidths[c] + colGap;
        }

        // Layout each child within its spanned track width and track intrinsic row heights
        var rowHeights = new float[maxRow];
        for (var r = 0; r < maxRow; r++)
        {
            if (r < rowTracks.Count && rowTracks[r].Kind == GridTrackKind.Px)
            {
                rowHeights[r] = rowTracks[r].Value;
            }
        }

        for (var i = 0; i < placements.Count; i++)
        {
            var p = placements[i];
            var cellW = 0f;
            for (var cc = p.Col; cc < p.Col + p.ColSpan; cc++)
            {
                cellW += colWidths[cc];
            }
            cellW += Math.Max(0, p.ColSpan - 1) * colGap;

            LayoutBlockElement(p.Box, p.El, 0f, 0f, cellW, ctx, 0, positionedAncestor);
            var itemOuterH = p.Box.Height + p.Style.MarginTop + p.Style.MarginBottom;
            if (p.RowSpan == 1 && itemOuterH > rowHeights[p.Row])
            {
                rowHeights[p.Row] = itemOuterH;
            }
            else if (p.RowSpan > 1)
            {
                var currentSpanH = 0f;
                for (var rr = p.Row; rr < p.Row + p.RowSpan; rr++) currentSpanH += rowHeights[rr];
                currentSpanH += (p.RowSpan - 1) * rowGap;
                if (itemOuterH > currentSpanH)
                {
                    rowHeights[p.Row + p.RowSpan - 1] += itemOuterH - currentSpanH;
                }
            }
        }

        // Precompute row Y offsets
        var rowY = new float[maxRow];
        var cy = contentY;
        for (var r = 0; r < maxRow; r++)
        {
            rowY[r] = cy;
            cy += rowHeights[r] + rowGap;
        }

        // Position all placed boxes
        var stretch = string.Equals(style.AlignItems, "stretch", StringComparison.OrdinalIgnoreCase);
        for (var i = 0; i < placements.Count; i++)
        {
            var p = placements[i];
            var cellH = 0f;
            for (var rr = p.Row; rr < p.Row + p.RowSpan; rr++) cellH += rowHeights[rr];
            cellH += Math.Max(0, p.RowSpan - 1) * rowGap;

            var targetX = colX[p.Col] + p.Style.MarginLeft;
            var targetY = rowY[p.Row] + p.Style.MarginTop;
            p.Box.Translate(targetX - p.Box.X, targetY - p.Box.Y);

            if (stretch && !p.Style.Height.HasValue && !p.Style.HeightPercent.HasValue)
            {
                var stretchedH = cellH - p.Style.MarginTop - p.Style.MarginBottom;
                if (stretchedH > p.Box.Height)
                {
                    p.Box.Height = stretchedH;
                    p.Box.UpdateBoxRects();
                }
            }

            ApplyRelativeOffset(p.Box, p.Style);
            gridBox.Children.Add(p.Box);
        }

        return maxRow > 0 ? Math.Max(0f, (cy - rowGap) - contentY) : 0f;
    }

    private enum GridTrackKind { Px, Percent, Fr, Auto }

    private readonly struct GridTrack
    {
        public GridTrackKind Kind { get; init; }
        public float Value { get; init; }
    }

    private static List<GridTrack> ParseGridTracks(string? template)
    {
        var tracks = new List<GridTrack>();
        if (string.IsNullOrWhiteSpace(template) || string.Equals(template.Trim(), "none", StringComparison.OrdinalIgnoreCase))
        {
            return tracks;
        }

        var tokens = SplitGridTemplateTokens(template.Trim());
        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i].Trim();
            if (tok.StartsWith("repeat(", StringComparison.OrdinalIgnoreCase) && tok.EndsWith(')'))
            {
                var inner = tok[7..^1];
                var comma = inner.IndexOf(',');
                if (comma > 0 &&
                    int.TryParse(inner[..comma].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) &&
                    count > 0 && count <= 100)
                {
                    var subTracks = ParseGridTracks(inner[(comma + 1)..]);
                    for (var rep = 0; rep < count; rep++)
                    {
                        tracks.AddRange(subTracks);
                    }
                }
                continue;
            }

            if (tok.StartsWith("minmax(", StringComparison.OrdinalIgnoreCase) && tok.EndsWith(')'))
            {
                var inner = tok[7..^1];
                var comma = inner.IndexOf(',');
                tok = comma > 0 ? inner[(comma + 1)..].Trim() : "1fr";
            }

            var lower = tok.ToLowerInvariant();
            if (lower.EndsWith("fr", StringComparison.Ordinal) &&
                float.TryParse(lower[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var fr))
            {
                tracks.Add(new GridTrack { Kind = GridTrackKind.Fr, Value = Math.Max(0f, fr) });
            }
            else if (lower.EndsWith('%') &&
                float.TryParse(lower[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
            {
                tracks.Add(new GridTrack { Kind = GridTrackKind.Percent, Value = Math.Max(0f, pct / 100f) });
            }
            else if (lower.EndsWith("px", StringComparison.Ordinal) &&
                float.TryParse(lower[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
            {
                tracks.Add(new GridTrack { Kind = GridTrackKind.Px, Value = Math.Max(0f, px) });
            }
            else if (float.TryParse(lower, NumberStyles.Float, CultureInfo.InvariantCulture, out var bare))
            {
                tracks.Add(new GridTrack { Kind = GridTrackKind.Px, Value = Math.Max(0f, bare) });
            }
            else
            {
                tracks.Add(new GridTrack { Kind = GridTrackKind.Auto, Value = 1f });
            }
        }

        return tracks;
    }

    private static List<string> SplitGridTemplateTokens(string input)
    {
        var list = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;
            else if (char.IsWhiteSpace(c) && depth == 0)
            {
                if (i > start) list.Add(input[start..i]);
                start = i + 1;
            }
        }
        if (start < input.Length) list.Add(input[start..]);
        return list;
    }

    private static float[] ResolveTrackSizes(List<GridTrack> tracks, float availableSpace)
    {
        var sizes = new float[tracks.Count];
        var fixedUsed = 0f;
        var totalFr = 0f;
        var autoCount = 0;

        for (var i = 0; i < tracks.Count; i++)
        {
            switch (tracks[i].Kind)
            {
                case GridTrackKind.Px:
                    sizes[i] = tracks[i].Value;
                    fixedUsed += sizes[i];
                    break;
                case GridTrackKind.Percent:
                    sizes[i] = availableSpace * tracks[i].Value;
                    fixedUsed += sizes[i];
                    break;
                case GridTrackKind.Fr:
                    totalFr += tracks[i].Value;
                    break;
                case GridTrackKind.Auto:
                    autoCount++;
                    break;
            }
        }

        var remaining = Math.Max(0f, availableSpace - fixedUsed);
        if (totalFr > 0f)
        {
            for (var i = 0; i < tracks.Count; i++)
            {
                if (tracks[i].Kind == GridTrackKind.Fr)
                {
                    sizes[i] = remaining * (tracks[i].Value / totalFr);
                }
                else if (tracks[i].Kind == GridTrackKind.Auto)
                {
                    sizes[i] = Math.Max(0f, remaining / (totalFr + autoCount));
                }
            }
        }
        else if (autoCount > 0)
        {
            var autoSize = remaining / autoCount;
            for (var i = 0; i < tracks.Count; i++)
            {
                if (tracks[i].Kind == GridTrackKind.Auto)
                {
                    sizes[i] = autoSize;
                }
            }
        }

        return sizes;
    }

    private static (bool HasStart, int Start, int Span) ParseGridPlacement(string? raw, int trackCount)
    {
        if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
        {
            return (false, 0, 1);
        }

        var parts = raw.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var hasStart = false;
        var start = 0;
        var span = 1;

        if (parts.Length >= 1)
        {
            if (parts[0].StartsWith("span ", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(parts[0][5..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s > 0)
                {
                    span = s;
                }
            }
            else if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var line))
            {
                hasStart = true;
                start = line > 0 ? line - 1 : Math.Max(0, trackCount + line);
            }
        }

        if (parts.Length >= 2)
        {
            if (parts[1].StartsWith("span ", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(parts[1][5..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s > 0)
                {
                    span = s;
                }
            }
            else if (hasStart && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var endLine))
            {
                var end = endLine > 0 ? endLine - 1 : Math.Max(0, trackCount + 1 + endLine);
                span = Math.Max(1, end - start);
            }
        }

        return (hasStart, start, Math.Max(1, span));
    }

    private static bool IsRegionOccupied(HashSet<(int Row, int Col)> occupied, int r, int c, int rowSpan, int colSpan)
    {
        for (var rr = r; rr < r + rowSpan; rr++)
        {
            for (var cc = c; cc < c + colSpan; cc++)
            {
                if (occupied.Contains((rr, cc))) return true;
            }
        }
        return false;
    }

    private static float LayoutFlexContainer(
        LayoutBox flexBox,
        DomElement container,
        float contentX,
        float contentY,
        float contentWidth,
        LayoutContext ctx,
        LayoutBox? positionedAncestor,
        List<PendingPositioned>? localAbsolutes,
        float? explicitInnerHeight = null)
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
                var childStyle = GetStyle(childEl, ctx.Styles);
                if (childStyle.Display == CssDisplay.None) continue;

                if (IsAbsoluteOrFixed(childStyle))
                {
                    if (string.Equals(childStyle.Position, "fixed", StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.FixedElements.Add(new PendingPositioned { ParentBox = flexBox, Element = childEl, Style = childStyle, IsFixed = true });
                    }
                    else if (localAbsolutes is not null)
                    {
                        localAbsolutes.Add(new PendingPositioned { ParentBox = flexBox, Element = childEl, Style = childStyle, IsFixed = false });
                    }
                    continue;
                }

                var childBox = new LayoutBox { Element = childEl, Style = childStyle };
                var horizPadBorder = childStyle.PaddingLeft + childStyle.PaddingRight + childStyle.BorderLeftWidth + childStyle.BorderRightWidth;
                float basis;
                if (childStyle.FlexBasis.HasValue)
                {
                    basis = string.Equals(childStyle.BoxSizing, "border-box", StringComparison.OrdinalIgnoreCase)
                        ? Math.Max(0f, childStyle.FlexBasis.Value)
                        : Math.Max(0f, childStyle.FlexBasis.Value + horizPadBorder);
                }
                else if (isRow)
                {
                    basis = ResolveBoxWidth(childStyle, contentWidth, horizPadBorder) ??
                            (IsFormOrReplacedElement(childEl)
                                ? MeasureIntrinsicSize(childEl, childStyle, contentWidth).Width
                                : EstimateIntrinsicInlineWidth(childEl, childStyle, ctx));
                }
                else
                {
                    basis = contentWidth - childStyle.MarginLeft - childStyle.MarginRight;
                }

                items.Add((childBox, childEl, childStyle, Math.Max(0f, basis)));
            }
            else if (node is DomText textNode && !string.IsNullOrWhiteSpace(textNode.Data))
            {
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
                var anonMono = IsMonospace(anonStyle.FontFamily);
                var w = FontRegistry.MeasureTextWidth(trimmed, anonStyle.FontSize, anonStyle.IsBold, anonStyle.IsItalic, anonMono, anonStyle.FontFamily);
                var h = Math.Max(anonStyle.LineHeight, FontRegistry.GetLineHeight(anonStyle.FontSize, 1.25f, anonStyle.IsBold, anonStyle.IsItalic, anonMono, anonStyle.FontFamily));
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
                    Monospace = anonMono,
                    FontFamily = anonStyle.FontFamily,
                    Color = anonStyle.Color,
                    TextDecoration = anonStyle.TextDecoration,
                    Element = container
                });
                anonBox.UpdateBoxRects();
                items.Add((anonBox, container, anonStyle, w));
            }
        }

        if (items.Count == 0) return 0f;
        if (isReverse) items.Reverse();

        if (isRow)
        {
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
                if (line.Count > 0) lines.Add(line);
            }
            else
            {
                lines.Add(items);
            }

            var cursorY = contentY;
            for (var li = 0; li < lines.Count; li++)
            {
                var line = lines[li];
                var totalGaps = Math.Max(0, line.Count - 1) * mainGap;
                var totalMargins = 0f;
                var itemWidths = new float[line.Count];
                var itemMinWidths = new float[line.Count];
                var itemMaxWidths = new float[line.Count];
                var frozen = new bool[line.Count];

                for (var i = 0; i < line.Count; i++)
                {
                    var itemStyle = line[i].Style;
                    var itemHPadBorder = itemStyle.PaddingLeft + itemStyle.PaddingRight + itemStyle.BorderLeftWidth + itemStyle.BorderRightWidth;
                    var isBorderBox = string.Equals(itemStyle.BoxSizing, "border-box", StringComparison.OrdinalIgnoreCase);
                    totalMargins += itemStyle.MarginLeft + itemStyle.MarginRight;

                    var minW = 0f;
                    if (itemStyle.MinWidth.HasValue)
                    {
                        minW = isBorderBox ? itemStyle.MinWidth.Value : itemStyle.MinWidth.Value + itemHPadBorder;
                    }
                    else if (itemStyle.Overflow is not ("hidden" or "clip"))
                    {
                        // CSS Flexbox automatic min-width for non-shrinking controls / nowrap items
                        var el = line[i].Element;
                        var isNonShrinkableControl = el.TagName == "button" ||
                            (el.TagName == "input" && (el.GetAttribute("type") ?? "text").ToLowerInvariant() is "submit" or "button" or "reset");
                        if (isNonShrinkableControl || string.Equals(itemStyle.WhiteSpace, "nowrap", StringComparison.OrdinalIgnoreCase))
                        {
                            minW = line[i].BaseWidth;
                        }
                    }

                    var maxW = float.PositiveInfinity;
                    if (itemStyle.MaxWidth.HasValue)
                    {
                        maxW = isBorderBox ? itemStyle.MaxWidth.Value : itemStyle.MaxWidth.Value + itemHPadBorder;
                    }

                    itemMinWidths[i] = Math.Max(0f, minW);
                    itemMaxWidths[i] = Math.Max(itemMinWidths[i], maxW);
                    itemWidths[i] = Math.Clamp(line[i].BaseWidth, itemMinWidths[i], itemMaxWidths[i]);
                }

                // CSS Flexbox §9.7 iterative grow/shrink with min/max clamping
                var initialUsed = totalGaps + totalMargins;
                for (var i = 0; i < line.Count; i++) initialUsed += itemWidths[i];
                var initialFree = contentWidth - initialUsed;

                if (Math.Abs(initialFree) > 0.5f)
                {
                    var isGrowing = initialFree > 0f;
                    for (var pass = 0; pass < 4; pass++)
                    {
                        var curUsed = totalGaps + totalMargins;
                        for (var i = 0; i < line.Count; i++) curUsed += itemWidths[i];
                        var free = contentWidth - curUsed;
                        if (Math.Abs(free) <= 0.5f) break;

                        var totalFactor = 0f;
                        for (var i = 0; i < line.Count; i++)
                        {
                            if (frozen[i]) continue;
                            var factor = isGrowing
                                ? line[i].Style.FlexGrow
                                : line[i].Style.FlexShrink * Math.Max(1f, line[i].BaseWidth);
                            totalFactor += factor;
                        }
                        if (totalFactor <= 0f) break;

                        var anyClamped = false;
                        for (var i = 0; i < line.Count; i++)
                        {
                            if (frozen[i]) continue;
                            var factor = isGrowing
                                ? line[i].Style.FlexGrow
                                : line[i].Style.FlexShrink * Math.Max(1f, line[i].BaseWidth);
                            if (factor <= 0f)
                            {
                                frozen[i] = true;
                                continue;
                            }

                            var target = itemWidths[i] + free * (factor / totalFactor);
                            var clamped = Math.Clamp(target, itemMinWidths[i], itemMaxWidths[i]);
                            if (Math.Abs(clamped - target) > 0.01f)
                            {
                                itemWidths[i] = clamped;
                                frozen[i] = true;
                                anyClamped = true;
                            }
                        }

                        if (!anyClamped)
                        {
                            for (var i = 0; i < line.Count; i++)
                            {
                                if (frozen[i]) continue;
                                var factor = isGrowing
                                    ? line[i].Style.FlexGrow
                                    : line[i].Style.FlexShrink * Math.Max(1f, line[i].BaseWidth);
                                if (factor > 0f)
                                {
                                    itemWidths[i] = Math.Clamp(itemWidths[i] + free * (factor / totalFactor), itemMinWidths[i], itemMaxWidths[i]);
                                }
                            }
                            break;
                        }
                    }
                }

                var lineHeight = 0f;
                var usedWidth = totalGaps + totalMargins;
                for (var i = 0; i < line.Count; i++)
                {
                    var item = line[i];
                    if (!item.Box.IsAnonymous)
                    {
                        var hasFlexSizing = item.Style.FlexGrow > 0f || (initialFree < 0f && item.Style.FlexShrink > 0f);
                        LayoutBlockElement(
                            item.Box,
                            item.Element,
                            0f,
                            0f,
                            itemWidths[i] + item.Style.MarginLeft + item.Style.MarginRight,
                            ctx,
                            0,
                            positionedAncestor,
                            explicitContainingHeight: explicitInnerHeight,
                            forcedBorderBoxWidth: hasFlexSizing ? itemWidths[i] : null);
                    }
                    usedWidth += item.Box.Width;
                    var outerH = item.Box.Height + item.Style.MarginTop + item.Style.MarginBottom;
                    if (outerH > lineHeight) lineHeight = outerH;
                }

                // Single-line flex row honors explicit container height for cross-axis alignment
                if (lines.Count == 1 && explicitInnerHeight.HasValue && explicitInnerHeight.Value > lineHeight)
                {
                    lineHeight = explicitInnerHeight.Value;
                }

                // Distribute remaining space to auto margins before justify-content (CSS Flexbox §8.1)
                var remaining = Math.Max(0f, contentWidth - usedWidth);
                var autoMarginCount = 0;
                for (var i = 0; i < line.Count; i++)
                {
                    if (line[i].Style.MarginLeftAuto) autoMarginCount++;
                    if (line[i].Style.MarginRightAuto) autoMarginCount++;
                }

                float autoMarginShare = 0f;
                float startOffset = 0f;
                float extraGap = 0f;
                if (autoMarginCount > 0 && remaining > 0f)
                {
                    autoMarginShare = remaining / autoMarginCount;
                }
                else
                {
                    switch (justify)
                    {
                        case "flex-end" or "end" or "right": startOffset = remaining; break;
                        case "center": startOffset = remaining * 0.5f; break;
                        case "space-between":
                            if (line.Count > 1) extraGap = remaining / (line.Count - 1);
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
                }

                var cursorX = contentX + startOffset;
                for (var i = 0; i < line.Count; i++)
                {
                    var item = line[i];
                    var align = string.Equals(item.Style.AlignSelf, "auto", StringComparison.OrdinalIgnoreCase)
                        ? alignItems
                        : item.Style.AlignSelf.ToLowerInvariant();

                    var leftMargin = item.Style.MarginLeftAuto ? autoMarginShare : item.Style.MarginLeft;
                    var rightMargin = item.Style.MarginRightAuto ? autoMarginShare : item.Style.MarginRight;
                    var targetX = cursorX + leftMargin;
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
                            var canStretchHeight = !item.Style.Height.HasValue && (!item.Style.HeightPercent.HasValue || !explicitInnerHeight.HasValue);
                            if (canStretchHeight && stretchedH > item.Box.Height + 0.5f)
                            {
                                if (!item.Box.IsAnonymous && item.Style.Display is CssDisplay.Flex or CssDisplay.InlineFlex)
                                {
                                    var finalW = item.Box.Width;
                                    var relayoutBox = new LayoutBox { Element = item.Element, Style = item.Style };
                                    LayoutBlockElement(
                                        relayoutBox,
                                        item.Element,
                                        0f,
                                        0f,
                                        finalW + item.Style.MarginLeft + item.Style.MarginRight,
                                        ctx,
                                        0,
                                        positionedAncestor,
                                        explicitContainingHeight: explicitInnerHeight,
                                        forcedBorderBoxWidth: finalW,
                                        forcedBorderBoxHeight: stretchedH);
                                    item = (relayoutBox, item.Element, item.Style, item.BaseWidth);
                                }
                                else
                                {
                                    item.Box.Height = stretchedH;
                                    item.Box.UpdateBoxRects();
                                }
                            }
                            break;
                        default:
                            targetY = cursorY + item.Style.MarginTop;
                            break;
                    }

                    item.Box.Translate(targetX - item.Box.X, targetY - item.Box.Y);
                    ApplyRelativeOffset(item.Box, item.Style);
                    flexBox.Children.Add(item.Box);
                    cursorX += leftMargin + item.Box.Width + rightMargin + mainGap + extraGap;
                }

                cursorY += lineHeight;
                if (li < lines.Count - 1) cursorY += crossGap;
            }

            return Math.Max(0f, cursorY - contentY);
        }
        else
        {
            var cursorY = contentY;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (!item.Box.IsAnonymous)
                {
                    LayoutBlockElement(item.Box, item.Element, contentX, cursorY, contentWidth, ctx, 0, positionedAncestor);
                }
                else
                {
                    item.Box.Translate(contentX - item.Box.X, cursorY - item.Box.Y);
                }

                flexBox.Children.Add(item.Box);
                cursorY = item.Box.Y + item.Box.Height + item.Style.MarginBottom;
                if (i < items.Count - 1) cursorY += mainGap;
            }

            var usedHeight = Math.Max(0f, cursorY - contentY);
            var targetMainHeight = explicitInnerHeight ?? style.Height;
            if (targetMainHeight.HasValue && targetMainHeight.Value > usedHeight)
            {
                var extra = targetMainHeight.Value - usedHeight;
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
        LayoutContext ctx,
        LayoutBox? positionedAncestor)
    {
        var tableStyle = tableBox.Style;
        var collapse = string.Equals(tableStyle.BorderCollapse, "collapse", StringComparison.OrdinalIgnoreCase);
        var spacing = collapse ? 0f : Math.Max(0f, tableStyle.BorderSpacing);

        var rows = new List<(DomElement RowEl, ComputedStyle RowStyle, List<(DomElement CellEl, ComputedStyle CellStyle)> Cells)>();
        CollectTableRows(tableEl, ctx.Styles, rows);
        if (rows.Count == 0) return 0f;

        var numCols = 0;
        for (var r = 0; r < rows.Count; r++)
        {
            if (rows[r].Cells.Count > numCols) numCols = rows[r].Cells.Count;
        }
        if (numCols == 0) return 0f;

        var totalSpacingX = spacing * (numCols + 1);
        var availCellSpace = Math.Max(0f, contentWidth - totalSpacingX);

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
                    var est = EstimateIntrinsicInlineWidth(cells[c].CellEl, cellStyle, ctx);
                    colDesired[c] = Math.Max(colDesired[c], Math.Max(32f, est));
                }
            }
        }

        var colWidths = new float[numCols];
        var sumDesired = 0f;
        for (var c = 0; c < numCols; c++) sumDesired += colDesired[c];

        if ((sumDesired <= availCellSpace && tableStyle.Width.HasValue) || (sumDesired > availCellSpace && sumDesired > 0f))
        {
            var scale = sumDesired > 0f ? availCellSpace / sumDesired : 1f;
            for (var c = 0; c < numCols; c++) colWidths[c] = colDesired[c] * scale;
        }
        else
        {
            var equalW = availCellSpace / numCols;
            for (var c = 0; c < numCols; c++) colWidths[c] = colExplicit[c] ? colDesired[c] : Math.Max(colDesired[c], equalW * 0.6f);
        }

        var cursorY = contentY + spacing;
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            var rowBox = new LayoutBox { Element = row.RowEl, Style = row.RowStyle, X = contentX + spacing, Y = cursorY };

            var cursorX = contentX + spacing;
            var rowHeight = 0f;

            for (var c = 0; c < row.Cells.Count; c++)
            {
                var cell = row.Cells[c];
                var cellW = colWidths[c];
                var cellBox = new LayoutBox { Element = cell.CellEl, Style = cell.CellStyle };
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
                    ctx,
                    positionedAncestor,
                    localAbsolutes: null);

                cellBox.Height = Math.Max(cell.CellStyle.Height ?? 0f, innerH + vPad);
                cellBox.UpdateBoxRects();
                rowBox.Children.Add(cellBox);

                if (cellBox.Height > rowHeight) rowHeight = cellBox.Height;
                cursorX += cellW + spacing;
            }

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
            if (node.ChildNodes[i] is not DomElement child) continue;
            var style = GetStyle(child, styles);
            if (style.Display == CssDisplay.None) continue;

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
        if (el.TagName == "hr") return true;
        if (style.Display is CssDisplay.Inline or CssDisplay.InlineBlock or CssDisplay.InlineFlex) return false;
        return style.IsBlockLevel;
    }

    private static bool IsFormOrReplacedElement(DomElement el) =>
        el.TagName is "input" or "button" or "textarea" or "select" or "img";

    private static (float Width, float Height) MeasureIntrinsicSize(DomElement el, ComputedStyle style, float maxWidth)
    {
        var hPad = style.PaddingLeft + style.PaddingRight + style.BorderLeftWidth + style.BorderRightWidth;
        var vPad = style.PaddingTop + style.PaddingBottom + style.BorderTopWidth + style.BorderBottomWidth;
        var mono = IsMonospace(style.FontFamily);
        var lineH = Math.Max(style.LineHeight, FontRegistry.GetLineHeight(style.FontSize, 1.25f, style.IsBold, style.IsItalic, mono, style.FontFamily));

        switch (el.TagName)
        {
            case "input":
            {
                var type = (el.GetAttribute("type") ?? "text").ToLowerInvariant();
                if (type == "hidden") return (0f, 0f);
                if (type is "checkbox" or "radio") return (16f, 16f);
                if (type is "submit" or "button" or "reset")
                {
                    var label = el.Value;
                    if (string.IsNullOrEmpty(label))
                    {
                        label = type switch { "submit" => "Submit", "reset" => "Reset", _ => "Button" };
                    }
                    var w = FontRegistry.MeasureTextWidth(label, style.FontSize, style.IsBold, style.IsItalic, mono, style.FontFamily) + hPad + 12f;
                    return (Math.Max(48f, w), Math.Max(26f, lineH + vPad));
                }
                var chars = int.TryParse(el.GetAttribute("size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s > 0 ? s : 20;
                var inputW = chars * FontRegistry.GetCharAdvance('0', style.FontSize, style.IsBold, style.IsItalic, mono, style.FontFamily) + hPad + 6f;
                return (Math.Min(Math.Max(60f, inputW), Math.Max(60f, maxWidth)), Math.Max(26f, lineH + vPad));
            }
            case "button":
            {
                var label = CollapseWhitespaceSimple(el.TextContent);
                if (string.IsNullOrEmpty(label)) label = "Button";
                var w = FontRegistry.MeasureTextWidth(label, style.FontSize, style.IsBold, style.IsItalic, mono, style.FontFamily) + hPad + 12f;
                return (Math.Max(44f, w), Math.Max(26f, lineH + vPad));
            }
            case "textarea":
            {
                var cols = int.TryParse(el.GetAttribute("cols"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) && c > 0 ? c : 28;
                var rows = int.TryParse(el.GetAttribute("rows"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) && r > 0 ? r : 4;
                var w = cols * FontRegistry.GetCharAdvance('0', style.FontSize, style.IsBold, style.IsItalic, mono, style.FontFamily) + hPad;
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
                        var lw = FontRegistry.MeasureTextWidth(opt.TextContent.Trim(), style.FontSize, style.IsBold, style.IsItalic, mono, style.FontFamily);
                        if (lw > maxLabel) maxLabel = lw;
                    }
                }
                return (Math.Max(100f, maxLabel + hPad + 24f), Math.Max(26f, lineH + vPad));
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
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.EndsWith("px", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[..^2].Trim();
        return float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value >= 0f;
    }

    private static float EstimateIntrinsicInlineWidth(DomElement el, ComputedStyle style, LayoutContext ctx)
    {
        if (ctx.IntrinsicWidthCache.TryGetValue(el, out var cached))
        {
            return cached;
        }

        var hPad = style.PaddingLeft + style.PaddingRight + style.BorderLeftWidth + style.BorderRightWidth;
        float result;

        if (style.Width.HasValue)
        {
            var explicitW = string.Equals(style.BoxSizing, "border-box", StringComparison.OrdinalIgnoreCase)
                ? Math.Max(0f, style.Width.Value)
                : Math.Max(0f, style.Width.Value + hPad);
            result = ClampWidth(explicitW, style, hPad);
        }
        else if (IsFormOrReplacedElement(el))
        {
            result = ClampWidth(MeasureIntrinsicSize(el, style, ctx.ViewportWidth).Width, style, hPad);
        }
        else if (style.Display is CssDisplay.Flex or CssDisplay.InlineFlex)
        {
            var dir = style.FlexDirection.ToLowerInvariant();
            var isRow = dir is "row" or "row-reverse";
            var mainGap = isRow
                ? (style.ColumnGap > 0f ? style.ColumnGap : style.Gap)
                : 0f;

            var innerW = 0f;
            var childCount = 0;
            for (var i = 0; i < el.ChildNodes.Count; i++)
            {
                var node = el.ChildNodes[i];
                float childW = 0f;
                if (node is DomElement childEl)
                {
                    var cs = GetStyle(childEl, ctx.Styles);
                    if (cs.Display == CssDisplay.None || IsAbsoluteOrFixed(cs)) continue;
                    childW = EstimateIntrinsicInlineWidth(childEl, cs, ctx) + cs.MarginLeft + cs.MarginRight;
                }
                else if (node is DomText tn && !string.IsNullOrWhiteSpace(tn.Data))
                {
                    var collapsed = CollapseWhitespaceSimple(tn.Data);
                    childW = FontRegistry.MeasureTextWidth(collapsed, style.FontSize, style.IsBold, style.IsItalic, IsMonospace(style.FontFamily), style.FontFamily);
                }
                else
                {
                    continue;
                }

                if (isRow)
                {
                    innerW += childW;
                    childCount++;
                }
                else if (childW > innerW)
                {
                    innerW = childW;
                }
            }

            if (isRow && childCount > 1)
            {
                innerW += (childCount - 1) * mainGap;
            }
            result = ClampWidth(innerW + hPad, style, hPad);
        }
        else
        {
            var maxLineW = 0f;
            var currentLineW = 0f;
            var hadNonSpace = false;

            for (var i = 0; i < el.ChildNodes.Count; i++)
            {
                var node = el.ChildNodes[i];
                if (node is DomText tn)
                {
                    if (string.IsNullOrEmpty(tn.Data)) continue;
                    var collapsed = CollapseWhitespaceSimple(tn.Data);
                    if (collapsed.Length > 0)
                    {
                        var tw = FontRegistry.MeasureTextWidth(collapsed, style.FontSize, style.IsBold, style.IsItalic, IsMonospace(style.FontFamily), style.FontFamily);
                        if (hadNonSpace && char.IsWhiteSpace(tn.Data[0]))
                        {
                            tw += FontRegistry.GetCharAdvance(' ', style.FontSize, style.IsBold, style.IsItalic, IsMonospace(style.FontFamily), style.FontFamily);
                        }
                        currentLineW += tw;
                        hadNonSpace = true;
                    }
                }
                else if (node is DomElement childEl)
                {
                    var cs = GetStyle(childEl, ctx.Styles);
                    if (cs.Display == CssDisplay.None || IsAbsoluteOrFixed(cs)) continue;

                    if (childEl.TagName == "br")
                    {
                        if (currentLineW > maxLineW) maxLineW = currentLineW;
                        currentLineW = 0f;
                        hadNonSpace = false;
                        continue;
                    }

                    var cw = EstimateIntrinsicInlineWidth(childEl, cs, ctx) + cs.MarginLeft + cs.MarginRight;
                    if (IsBlockFormattedElement(childEl, cs))
                    {
                        if (currentLineW > maxLineW) maxLineW = currentLineW;
                        currentLineW = 0f;
                        hadNonSpace = false;
                        if (cw > maxLineW) maxLineW = cw;
                    }
                    else
                    {
                        currentLineW += cw;
                        hadNonSpace = true;
                    }
                }
            }

            if (currentLineW > maxLineW) maxLineW = currentLineW;
            result = ClampWidth(maxLineW + hPad, style, hPad);
        }

        ctx.IntrinsicWidthCache[el] = result;
        return result;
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

    private static float? ResolveBoxWidth(ComputedStyle style, float availableWidth, float horizPadBorder)
    {
        float? raw = null;
        if (style.Width.HasValue) raw = style.Width.Value;
        else if (style.WidthPercent.HasValue) raw = availableWidth * style.WidthPercent.Value;
        if (!raw.HasValue) return null;

        return string.Equals(style.BoxSizing, "border-box", StringComparison.OrdinalIgnoreCase)
            ? Math.Max(0f, raw.Value)
            : Math.Max(0f, raw.Value + horizPadBorder);
    }

    private static float? ResolveBoxHeight(ComputedStyle style, float? containingHeight, float vertPadBorder)
    {
        float? raw = null;
        if (style.Height.HasValue) raw = style.Height.Value;
        else if (style.HeightPercent.HasValue && containingHeight.HasValue) raw = containingHeight.Value * style.HeightPercent.Value;
        if (!raw.HasValue) return null;

        return string.Equals(style.BoxSizing, "border-box", StringComparison.OrdinalIgnoreCase)
            ? Math.Max(0f, raw.Value)
            : Math.Max(0f, raw.Value + vertPadBorder);
    }

    private static float ClampWidth(float width, ComputedStyle style, float horizPadBorder)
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
        return Math.Max(0f, width);
    }

    private static float ClampHeight(float height, ComputedStyle style, float vertPadBorder)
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
        return Math.Max(0f, height);
    }

    private static void ApplyRelativeOffset(LayoutBox box, ComputedStyle style)
    {
        if (!string.Equals(style.Position, "relative", StringComparison.OrdinalIgnoreCase)) return;

        var dx = style.Left ?? (style.Right.HasValue ? -style.Right.Value : 0f);
        var dy = style.Top ?? (style.Bottom.HasValue ? -style.Bottom.Value : 0f);
        if (Math.Abs(dx) > 0.001f || Math.Abs(dy) > 0.001f)
        {
            box.Translate(dx, dy);
        }
    }

    private static float CollapseMargins(float a, float b) => a >= 0f && b >= 0f ? Math.Max(a, b) : a + b;

    private static bool IsMonospace(string? fontFamily) =>
        !string.IsNullOrEmpty(fontFamily) &&
        (fontFamily.Contains("mono", StringComparison.OrdinalIgnoreCase) ||
         fontFamily.Contains("courier", StringComparison.OrdinalIgnoreCase) ||
         fontFamily.Contains("consolas", StringComparison.OrdinalIgnoreCase));

    private static string ApplyTextTransform(string text, string? transform)
    {
        if (string.IsNullOrEmpty(transform) || string.Equals(transform, "none", StringComparison.OrdinalIgnoreCase)) return text;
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
            if (char.IsWhiteSpace(chars[i])) atBoundary = true;
            else if (atBoundary) { chars[i] = char.ToUpperInvariant(chars[i]); atBoundary = false; }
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
