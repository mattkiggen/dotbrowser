using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;

namespace DotBrowser.Core.Layout;

public readonly record struct LayoutRect(float X, float Y, float Width, float Height)
{
    public static LayoutRect Empty => new(0f, 0f, 0f, 0f);

    public float Right => X + Width;
    public float Bottom => Y + Height;
    public bool IsEmpty => Width <= 0f || Height <= 0f;

    public bool Contains(float x, float y) =>
        x >= X && x <= Right && y >= Y && y <= Bottom;

    public bool Intersects(LayoutRect other) =>
        X < other.Right && Right > other.X && Y < other.Bottom && Bottom > other.Y;
}

public sealed class LayoutTextLine
{
    public string Text { get; set; } = string.Empty;
    public float X { get; set; }
    public float Y { get; set; }
    public float Width { get; set; }
    public float Height { get; set; }
    public float FontSize { get; set; } = 16f;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Monospace { get; set; }
    public string FontFamily { get; set; } = string.Empty;
    public RgbaColor Color { get; set; } = RgbaColor.Black;
    public string TextDecoration { get; set; } = "none";
    public DomElement? Element { get; set; }
}

public sealed class LayoutBox
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Width { get; set; }
    public float Height { get; set; }

    public LayoutRect ContentRect { get; set; }
    public LayoutRect PaddingRect { get; set; }
    public LayoutRect BorderRect { get; set; }

    public DomElement? Element { get; set; }
    public ComputedStyle Style { get; set; } = new();
    public List<LayoutTextLine> TextLines { get; } = [];
    public List<LayoutBox> Children { get; } = [];

    public string? ListMarker { get; set; }
    public float ListMarkerX { get; set; }
    public float ListMarkerY { get; set; }
    public bool IsAnonymous { get; set; }
    public bool IsInlineFragment { get; set; }
    public bool IsOutOfFlow { get; set; }

    public void UpdateBoxRects()
    {
        BorderRect = new LayoutRect(X, Y, Width, Height);

        var padX = X + Style.BorderLeftWidth;
        var padY = Y + Style.BorderTopWidth;
        var padW = Math.Max(0f, Width - Style.BorderLeftWidth - Style.BorderRightWidth);
        var padH = Math.Max(0f, Height - Style.BorderTopWidth - Style.BorderBottomWidth);
        PaddingRect = new LayoutRect(padX, padY, padW, padH);

        var contentX = padX + Style.PaddingLeft;
        var contentY = padY + Style.PaddingTop;
        var contentW = Math.Max(0f, padW - Style.PaddingLeft - Style.PaddingRight);
        var contentH = Math.Max(0f, padH - Style.PaddingTop - Style.PaddingBottom);
        ContentRect = new LayoutRect(contentX, contentY, contentW, contentH);
    }

    public void Translate(float dx, float dy)
    {
        if (Math.Abs(dx) < 0.001f && Math.Abs(dy) < 0.001f)
        {
            return;
        }

        X += dx;
        Y += dy;
        ContentRect = new LayoutRect(ContentRect.X + dx, ContentRect.Y + dy, ContentRect.Width, ContentRect.Height);
        PaddingRect = new LayoutRect(PaddingRect.X + dx, PaddingRect.Y + dy, PaddingRect.Width, PaddingRect.Height);
        BorderRect = new LayoutRect(BorderRect.X + dx, BorderRect.Y + dy, BorderRect.Width, BorderRect.Height);
        ListMarkerX += dx;
        ListMarkerY += dy;

        for (var i = 0; i < TextLines.Count; i++)
        {
            var line = TextLines[i];
            line.X += dx;
            line.Y += dy;
        }

        for (var i = 0; i < Children.Count; i++)
        {
            Children[i].Translate(dx, dy);
        }
    }

    /// <summary>
    /// Returns children in stable paint order (ascending ZIndex, then DOM order).
    /// Avoids allocating when all children have ZIndex == 0.
    /// </summary>
    public static IReadOnlyList<LayoutBox> GetPaintOrderedChildren(List<LayoutBox> children)
    {
        if (children.Count <= 1)
        {
            return children;
        }

        var hasNonZero = false;
        for (var i = 0; i < children.Count; i++)
        {
            if (children[i].Style.ZIndex != 0)
            {
                hasNonZero = true;
                break;
            }
        }

        if (!hasNonZero)
        {
            return children;
        }

        var indexed = new (LayoutBox Box, int Z, int Index)[children.Count];
        for (var i = 0; i < children.Count; i++)
        {
            indexed[i] = (children[i], children[i].Style.ZIndex, i);
        }

        Array.Sort(indexed, static (a, b) =>
        {
            var c = a.Z.CompareTo(b.Z);
            return c != 0 ? c : a.Index.CompareTo(b.Index);
        });

        var sorted = new LayoutBox[children.Count];
        for (var i = 0; i < indexed.Length; i++)
        {
            sorted[i] = indexed[i].Box;
        }
        return sorted;
    }
}

public sealed class LayoutTree
{
    public LayoutBox Root { get; }
    public float ContentWidth { get; }
    public float ContentHeight { get; }

    public LayoutTree(LayoutBox root, float contentWidth, float contentHeight)
    {
        Root = root;
        ContentWidth = contentWidth;
        ContentHeight = contentHeight;
    }

    public DomElement? HitTest(float x, float y) => HitTestBox(Root, x, y);

    private static DomElement? HitTestBox(LayoutBox box, float x, float y)
    {
        if (box.Style.IsHidden)
        {
            return null;
        }

        // Check children in reverse paint order (highest ZIndex, then later siblings)
        var ordered = LayoutBox.GetPaintOrderedChildren(box.Children);
        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            var hit = HitTestBox(ordered[i], x, y);
            if (hit is not null)
            {
                return hit;
            }
        }

        if (box.Element is not null && !box.IsAnonymous && box.BorderRect.Contains(x, y))
        {
            return box.Element;
        }

        return null;
    }

    public LayoutRect GetBoundingRect(DomElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var found = FindElementRect(Root, element, out var rect);
        return found ? rect : LayoutRect.Empty;
    }

    private static bool FindElementRect(LayoutBox box, DomElement target, out LayoutRect rect)
    {
        if (ReferenceEquals(box.Element, target) && !box.IsAnonymous)
        {
            rect = box.BorderRect;
            return true;
        }

        for (var i = 0; i < box.Children.Count; i++)
        {
            if (FindElementRect(box.Children[i], target, out rect))
            {
                return true;
            }
        }

        rect = LayoutRect.Empty;
        return false;
    }
}
