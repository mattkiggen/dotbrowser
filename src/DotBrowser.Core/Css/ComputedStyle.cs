using System.Globalization;
using System.Text;
using DotBrowser.Core.Dom;

namespace DotBrowser.Core.Css;

public readonly record struct RgbaColor(byte R, byte G, byte B, byte A)
{
    public static RgbaColor Transparent => new(0, 0, 0, 0);
    public static RgbaColor Black => new(0, 0, 0, 255);
    public static RgbaColor White => new(255, 255, 255, 255);

    public string ToCssString()
    {
        if (A == 255)
        {
            return $"rgb({R}, {G}, {B})";
        }
        var alpha = Math.Round(A / 255.0, 3).ToString(CultureInfo.InvariantCulture);
        return $"rgba({R}, {G}, {B}, {alpha})";
    }

    public static bool TryParse(string? input, out RgbaColor color)
    {
        color = Transparent;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }
        var s = input.Trim().ToLowerInvariant();
        if (s == "transparent")
        {
            color = Transparent;
            return true;
        }
        if (NamedColors.TryGetValue(s, out color))
        {
            return true;
        }
        if (s.StartsWith('#'))
        {
            return TryParseHex(s.AsSpan(1), out color);
        }
        if (s.StartsWith("rgb(", StringComparison.Ordinal) && s.EndsWith(')'))
        {
            return TryParseRgb(s[4..^1], hasAlphaDefault: false, out color);
        }
        if (s.StartsWith("rgba(", StringComparison.Ordinal) && s.EndsWith(')'))
        {
            return TryParseRgb(s[5..^1], hasAlphaDefault: true, out color);
        }
        if (s.StartsWith("hsl(", StringComparison.Ordinal) && s.EndsWith(')'))
        {
            return TryParseHsl(s[4..^1], out color);
        }
        if (s.StartsWith("hsla(", StringComparison.Ordinal) && s.EndsWith(')'))
        {
            return TryParseHsl(s[5..^1], out color);
        }
        return false;
    }

    private static bool TryParseHex(ReadOnlySpan<char> hex, out RgbaColor color)
    {
        color = Transparent;
        if (hex.Length == 3)
        {
            if (TryHexNibble(hex[0], out var r) && TryHexNibble(hex[1], out var g) && TryHexNibble(hex[2], out var b))
            {
                color = new RgbaColor((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), 255);
                return true;
            }
            return false;
        }
        if (hex.Length == 4)
        {
            if (TryHexNibble(hex[0], out var r) && TryHexNibble(hex[1], out var g) &&
                TryHexNibble(hex[2], out var b) && TryHexNibble(hex[3], out var a))
            {
                color = new RgbaColor((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), (byte)(a * 17));
                return true;
            }
            return false;
        }
        if (hex.Length == 6)
        {
            if (byte.TryParse(hex[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
                byte.TryParse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
                byte.TryParse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                color = new RgbaColor(r, g, b, 255);
                return true;
            }
            return false;
        }
        if (hex.Length == 8)
        {
            if (byte.TryParse(hex[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
                byte.TryParse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
                byte.TryParse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b) &&
                byte.TryParse(hex[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var a))
            {
                color = new RgbaColor(r, g, b, a);
                return true;
            }
            return false;
        }
        return false;
    }

    private static bool TryHexNibble(char c, out int value)
    {
        if (c >= '0' && c <= '9') { value = c - '0'; return true; }
        if (c >= 'a' && c <= 'f') { value = 10 + (c - 'a'); return true; }
        if (c >= 'A' && c <= 'F') { value = 10 + (c - 'A'); return true; }
        value = 0;
        return false;
    }

    private static bool TryParseRgb(string inner, bool hasAlphaDefault, out RgbaColor color)
    {
        color = Transparent;
        // Support both comma-separated and CSS Color 4 space/slash syntax
        string? alphaPart = null;
        var slashIdx = inner.IndexOf('/');
        if (slashIdx >= 0)
        {
            alphaPart = inner[(slashIdx + 1)..].Trim();
            inner = inner[..slashIdx].Trim();
        }
        var parts = inner.Contains(',')
            ? inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : inner.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length < 3)
        {
            return false;
        }
        if (!TryParseRgbChannel(parts[0], out var r) ||
            !TryParseRgbChannel(parts[1], out var g) ||
            !TryParseRgbChannel(parts[2], out var b))
        {
            return false;
        }

        byte a = 255;
        if (alphaPart is not null)
        {
            if (!TryParseAlpha(alphaPart, out a))
            {
                return false;
            }
        }
        else if (parts.Length >= 4)
        {
            if (!TryParseAlpha(parts[3], out a))
            {
                return false;
            }
        }
        else if (hasAlphaDefault && parts.Length == 3)
        {
            a = 255;
        }

        color = new RgbaColor(r, g, b, a);
        return true;
    }

    private static bool TryParseRgbChannel(string token, out byte channel)
    {
        channel = 0;
        if (token.EndsWith('%'))
        {
            if (!double.TryParse(token[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
            {
                return false;
            }
            channel = ClampByte(pct * 2.55);
            return true;
        }
        if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
        {
            return false;
        }
        channel = ClampByte(num);
        return true;
    }

    private static bool TryParseHsl(string inner, out RgbaColor color)
    {
        color = Transparent;
        string? alphaPart = null;
        var slashIdx = inner.IndexOf('/');
        if (slashIdx >= 0)
        {
            alphaPart = inner[(slashIdx + 1)..].Trim();
            inner = inner[..slashIdx].Trim();
        }
        var parts = inner.Contains(',')
            ? inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : inner.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length < 3)
        {
            return false;
        }
        if (!TryParseAngleDeg(parts[0], out var h) ||
            !TryParsePercent01(parts[1], out var s) ||
            !TryParsePercent01(parts[2], out var l))
        {
            return false;
        }

        byte a = 255;
        if (alphaPart is not null)
        {
            if (!TryParseAlpha(alphaPart, out a)) return false;
        }
        else if (parts.Length >= 4)
        {
            if (!TryParseAlpha(parts[3], out a)) return false;
        }

        h = ((h % 360.0) + 360.0) % 360.0;
        var c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        var x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        var m = l - c / 2.0;

        double r1, g1, b1;
        if (h < 60) { r1 = c; g1 = x; b1 = 0; }
        else if (h < 120) { r1 = x; g1 = c; b1 = 0; }
        else if (h < 180) { r1 = 0; g1 = c; b1 = x; }
        else if (h < 240) { r1 = 0; g1 = x; b1 = c; }
        else if (h < 300) { r1 = x; g1 = 0; b1 = c; }
        else { r1 = c; g1 = 0; b1 = x; }

        color = new RgbaColor(
            ClampByte((r1 + m) * 255.0),
            ClampByte((g1 + m) * 255.0),
            ClampByte((b1 + m) * 255.0),
            a);
        return true;
    }

    private static bool TryParseAngleDeg(string token, out double deg)
    {
        if (token.EndsWith("deg", StringComparison.Ordinal))
        {
            return double.TryParse(token[..^3], NumberStyles.Float, CultureInfo.InvariantCulture, out deg);
        }
        if (token.EndsWith("rad", StringComparison.Ordinal))
        {
            if (double.TryParse(token[..^3], NumberStyles.Float, CultureInfo.InvariantCulture, out var rad))
            {
                deg = rad * 180.0 / Math.PI;
                return true;
            }
            deg = 0;
            return false;
        }
        if (token.EndsWith("turn", StringComparison.Ordinal))
        {
            if (double.TryParse(token[..^4], NumberStyles.Float, CultureInfo.InvariantCulture, out var turns))
            {
                deg = turns * 360.0;
                return true;
            }
            deg = 0;
            return false;
        }
        if (token.EndsWith("grad", StringComparison.Ordinal))
        {
            if (double.TryParse(token[..^4], NumberStyles.Float, CultureInfo.InvariantCulture, out var grad))
            {
                deg = grad * 0.9;
                return true;
            }
            deg = 0;
            return false;
        }
        return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out deg);
    }

    private static bool TryParsePercent01(string token, out double value)
    {
        value = 0;
        var clean = token.EndsWith('%') ? token[..^1] : token;
        if (!double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
        {
            return false;
        }
        value = Math.Clamp(num / 100.0, 0.0, 1.0);
        return true;
    }

    private static bool TryParseAlpha(string token, out byte alpha)
    {
        alpha = 255;
        if (token.EndsWith('%'))
        {
            if (!double.TryParse(token[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
            {
                return false;
            }
            alpha = ClampByte(pct * 2.55);
            return true;
        }
        if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
        {
            return false;
        }
        alpha = ClampByte(num * 255.0);
        return true;
    }

    private static byte ClampByte(double value) => (byte)Math.Clamp(Math.Round(value), 0.0, 255.0);

    private static readonly Dictionary<string, RgbaColor> NamedColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["black"] = new(0, 0, 0, 255),
        ["silver"] = new(192, 192, 192, 255),
        ["gray"] = new(128, 128, 128, 255),
        ["grey"] = new(128, 128, 128, 255),
        ["white"] = new(255, 255, 255, 255),
        ["maroon"] = new(128, 0, 0, 255),
        ["red"] = new(255, 0, 0, 255),
        ["purple"] = new(128, 0, 128, 255),
        ["fuchsia"] = new(255, 0, 255, 255),
        ["magenta"] = new(255, 0, 255, 255),
        ["green"] = new(0, 128, 0, 255),
        ["lime"] = new(0, 255, 0, 255),
        ["olive"] = new(128, 128, 0, 255),
        ["yellow"] = new(255, 255, 0, 255),
        ["navy"] = new(0, 0, 128, 255),
        ["blue"] = new(0, 0, 255, 255),
        ["teal"] = new(0, 128, 128, 255),
        ["aqua"] = new(0, 255, 255, 255),
        ["cyan"] = new(0, 255, 255, 255),
        ["orange"] = new(255, 165, 0, 255),
        ["aliceblue"] = new(240, 248, 255, 255),
        ["antiquewhite"] = new(250, 235, 215, 255),
        ["beige"] = new(245, 245, 220, 255),
        ["brown"] = new(165, 42, 42, 255),
        ["coral"] = new(255, 127, 80, 255),
        ["cornflowerblue"] = new(100, 149, 237, 255),
        ["crimson"] = new(220, 20, 60, 255),
        ["darkblue"] = new(0, 0, 139, 255),
        ["darkcyan"] = new(0, 139, 139, 255),
        ["darkgray"] = new(169, 169, 169, 255),
        ["darkgrey"] = new(169, 169, 169, 255),
        ["darkgreen"] = new(0, 100, 0, 255),
        ["darkmagenta"] = new(139, 0, 139, 255),
        ["darkorange"] = new(255, 140, 0, 255),
        ["darkred"] = new(139, 0, 0, 255),
        ["darkslateblue"] = new(72, 61, 139, 255),
        ["darkslategray"] = new(47, 79, 79, 255),
        ["darkviolet"] = new(148, 0, 211, 255),
        ["deeppink"] = new(255, 20, 147, 255),
        ["deepskyblue"] = new(0, 191, 255, 255),
        ["dimgray"] = new(105, 105, 105, 255),
        ["dodgerblue"] = new(30, 144, 255, 255),
        ["firebrick"] = new(178, 34, 34, 255),
        ["forestgreen"] = new(34, 139, 34, 255),
        ["gainsboro"] = new(220, 220, 220, 255),
        ["gold"] = new(255, 215, 0, 255),
        ["goldenrod"] = new(218, 165, 32, 255),
        ["greenyellow"] = new(173, 255, 47, 255),
        ["hotpink"] = new(255, 105, 180, 255),
        ["indianred"] = new(205, 92, 92, 255),
        ["indigo"] = new(75, 0, 130, 255),
        ["ivory"] = new(255, 255, 240, 255),
        ["khaki"] = new(240, 230, 140, 255),
        ["lavender"] = new(230, 230, 250, 255),
        ["lightblue"] = new(173, 216, 230, 255),
        ["lightcoral"] = new(240, 128, 128, 255),
        ["lightcyan"] = new(224, 255, 255, 255),
        ["lightgray"] = new(211, 211, 211, 255),
        ["lightgrey"] = new(211, 211, 211, 255),
        ["lightgreen"] = new(144, 238, 144, 255),
        ["lightpink"] = new(255, 182, 193, 255),
        ["lightsalmon"] = new(255, 160, 122, 255),
        ["lightseagreen"] = new(32, 178, 170, 255),
        ["lightskyblue"] = new(135, 206, 250, 255),
        ["lightslategray"] = new(119, 136, 153, 255),
        ["lightsteelblue"] = new(176, 196, 222, 255),
        ["lightyellow"] = new(255, 255, 224, 255),
        ["limegreen"] = new(50, 205, 50, 255),
        ["linen"] = new(250, 240, 230, 255),
        ["mediumblue"] = new(0, 0, 205, 255),
        ["mediumseagreen"] = new(60, 179, 113, 255),
        ["midnightblue"] = new(25, 25, 112, 255),
        ["mintcream"] = new(245, 255, 250, 255),
        ["mistyrose"] = new(255, 228, 225, 255),
        ["moccasin"] = new(255, 228, 181, 255),
        ["navajowhite"] = new(255, 222, 173, 255),
        ["oldlace"] = new(253, 245, 230, 255),
        ["olivedrab"] = new(107, 142, 35, 255),
        ["orangered"] = new(255, 69, 0, 255),
        ["orchid"] = new(218, 112, 214, 255),
        ["palegreen"] = new(152, 251, 152, 255),
        ["paleturquoise"] = new(175, 238, 238, 255),
        ["palevioletred"] = new(219, 112, 147, 255),
        ["peachpuff"] = new(255, 218, 185, 255),
        ["peru"] = new(205, 133, 63, 255),
        ["pink"] = new(255, 192, 203, 255),
        ["plum"] = new(221, 160, 221, 255),
        ["powderblue"] = new(176, 224, 230, 255),
        ["rebeccapurple"] = new(102, 51, 153, 255),
        ["rosybrown"] = new(188, 143, 143, 255),
        ["royalblue"] = new(65, 105, 225, 255),
        ["saddlebrown"] = new(139, 69, 19, 255),
        ["salmon"] = new(250, 128, 114, 255),
        ["sandybrown"] = new(244, 164, 96, 255),
        ["seagreen"] = new(46, 139, 87, 255),
        ["seashell"] = new(255, 245, 238, 255),
        ["sienna"] = new(160, 82, 45, 255),
        ["skyblue"] = new(135, 206, 235, 255),
        ["slateblue"] = new(106, 90, 205, 255),
        ["slategray"] = new(112, 128, 144, 255),
        ["slategrey"] = new(112, 128, 144, 255),
        ["snow"] = new(255, 250, 250, 255),
        ["springgreen"] = new(0, 255, 127, 255),
        ["steelblue"] = new(70, 130, 180, 255),
        ["tan"] = new(210, 180, 140, 255),
        ["thistle"] = new(216, 191, 216, 255),
        ["tomato"] = new(255, 99, 71, 255),
        ["turquoise"] = new(64, 224, 208, 255),
        ["violet"] = new(238, 130, 238, 255),
        ["wheat"] = new(245, 222, 179, 255),
        ["whitesmoke"] = new(245, 245, 245, 255),
        ["yellowgreen"] = new(154, 205, 50, 255)
    };
}

public enum CssDisplay
{
    Block,
    Inline,
    InlineBlock,
    Flex,
    InlineFlex,
    Grid,
    Table,
    TableRow,
    TableCell,
    TableRowGroup,
    TableHeaderGroup,
    TableFooterGroup,
    ListItem,
    None
}

public sealed class ComputedStyle
{
    // Display & positioning
    public CssDisplay Display { get; set; } = CssDisplay.Inline;
    public string Visibility { get; set; } = "visible";
    public string Position { get; set; } = "static";
    public string Overflow { get; set; } = "visible";
    public string BoxSizing { get; set; } = "content-box";
    public float Opacity { get; set; } = 1f;
    public int ZIndex { get; set; }

    // Box dimensions
    public float? Width { get; set; }
    public float? Height { get; set; }
    public float? WidthPercent { get; set; }
    public float? HeightPercent { get; set; }
    public float? MinWidth { get; set; }
    public float? MinHeight { get; set; }
    public float? MaxWidth { get; set; }
    public float? MaxHeight { get; set; }

    // Offsets
    public float? Top { get; set; }
    public float? Right { get; set; }
    public float? Bottom { get; set; }
    public float? Left { get; set; }

    // Margin
    public float MarginTop { get; set; }
    public float MarginRight { get; set; }
    public float MarginBottom { get; set; }
    public float MarginLeft { get; set; }
    public bool MarginLeftAuto { get; set; }
    public bool MarginRightAuto { get; set; }

    // Padding
    public float PaddingTop { get; set; }
    public float PaddingRight { get; set; }
    public float PaddingBottom { get; set; }
    public float PaddingLeft { get; set; }

    // Border
    public float BorderTopWidth { get; set; }
    public float BorderRightWidth { get; set; }
    public float BorderBottomWidth { get; set; }
    public float BorderLeftWidth { get; set; }
    public RgbaColor BorderTopColor { get; set; } = RgbaColor.Black;
    public RgbaColor BorderRightColor { get; set; } = RgbaColor.Black;
    public RgbaColor BorderBottomColor { get; set; } = RgbaColor.Black;
    public RgbaColor BorderLeftColor { get; set; } = RgbaColor.Black;
    public string BorderTopStyle { get; set; } = "none";
    public string BorderRightStyle { get; set; } = "none";
    public string BorderBottomStyle { get; set; } = "none";
    public string BorderLeftStyle { get; set; } = "none";
    public float BorderRadius { get; set; }

    // Color & background
    public RgbaColor Color { get; set; } = RgbaColor.Black;
    public RgbaColor BackgroundColor { get; set; } = RgbaColor.Transparent;

    // Typography
    public float FontSize { get; set; } = 16f;
    public int FontWeight { get; set; } = 400;
    public bool IsBold => FontWeight >= 600;
    public string FontStyle { get; set; } = "normal";
    public bool IsItalic => string.Equals(FontStyle, "italic", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(FontStyle, "oblique", StringComparison.OrdinalIgnoreCase);
    public string FontFamily { get; set; } = "sans-serif";
    public float LineHeight { get; set; } = 19.2f;
    public string TextAlign { get; set; } = "left";
    public string TextDecoration { get; set; } = "none";
    public string TextTransform { get; set; } = "none";
    public string WhiteSpace { get; set; } = "normal";
    public float LetterSpacing { get; set; }
    public string ListStyleType { get; set; } = "disc";

    // Flexbox
    public string FlexDirection { get; set; } = "row";
    public string FlexWrap { get; set; } = "nowrap";
    public string JustifyContent { get; set; } = "flex-start";
    public string AlignItems { get; set; } = "stretch";
    public string AlignSelf { get; set; } = "auto";
    public float FlexGrow { get; set; }
    public float FlexShrink { get; set; } = 1f;
    public float? FlexBasis { get; set; }
    public float Gap { get; set; }
    public float RowGap { get; set; }
    public float ColumnGap { get; set; }

    // Table
    public string BorderCollapse { get; set; } = "separate";
    public float BorderSpacing { get; set; } = 2f;
    public string VerticalAlign { get; set; } = "baseline";

    // Custom properties
    public Dictionary<string, string> CustomProperties { get; } = new(StringComparer.Ordinal);

    public bool IsHidden => Display == CssDisplay.None || string.Equals(Visibility, "hidden", StringComparison.OrdinalIgnoreCase);

    public bool IsBlockLevel => Display is CssDisplay.Block or CssDisplay.Flex or CssDisplay.Grid or
        CssDisplay.Table or CssDisplay.ListItem or CssDisplay.TableRow or
        CssDisplay.TableRowGroup or CssDisplay.TableHeaderGroup or CssDisplay.TableFooterGroup;
}

public static class StyleResolver
{
    private const string UserAgentCss = """
        head, style, script, meta, link, title, noscript, template, param, source, track, base, datalist { display: none; }
        [hidden] { display: none; }
        html, body, div, section, article, main, header, footer, nav, aside, figure, figcaption,
        address, details, summary, dialog, fieldset, legend, hgroup, search, center { display: block; }
        body { margin: 8px; color: #000000; background-color: #ffffff; font-size: 16px; line-height: 1.4; }
        p, blockquote, ul, ol, dl, pre, figure, fieldset { display: block; margin-top: 12px; margin-bottom: 12px; }
        blockquote { margin-left: 40px; margin-right: 40px; }
        h1 { display: block; font-size: 32px; font-weight: bold; margin-top: 16px; margin-bottom: 12px; line-height: 1.25; }
        h2 { display: block; font-size: 24px; font-weight: bold; margin-top: 16px; margin-bottom: 10px; line-height: 1.25; }
        h3 { display: block; font-size: 19px; font-weight: bold; margin-top: 14px; margin-bottom: 8px; line-height: 1.3; }
        h4 { display: block; font-size: 16px; font-weight: bold; margin-top: 12px; margin-bottom: 8px; }
        h5 { display: block; font-size: 13px; font-weight: bold; margin-top: 12px; margin-bottom: 6px; }
        h6 { display: block; font-size: 11px; font-weight: bold; margin-top: 12px; margin-bottom: 6px; }
        pre, code, kbd, samp, tt { font-family: monospace; }
        pre { display: block; white-space: pre; }
        strong, b { font-weight: bold; }
        em, i, cite, dfn, var { font-style: italic; }
        u, ins { text-decoration: underline; }
        s, del, strike { text-decoration: line-through; }
        small { font-size: 13px; }
        mark { background-color: #ffff00; color: #000000; }
        a { color: #0000ee; text-decoration: underline; }
        ul, ol { padding-left: 32px; }
        ul { list-style-type: disc; }
        ol { list-style-type: decimal; }
        li { display: list-item; }
        dt { display: block; font-weight: bold; }
        dd { display: block; margin-left: 40px; }
        hr { display: block; margin-top: 8px; margin-bottom: 8px; border-top: 1px solid #808080; }
        table { display: table; border-collapse: separate; border-spacing: 2px; }
        thead { display: table-header-group; }
        tbody { display: table-row-group; }
        tfoot { display: table-footer-group; }
        tr { display: table-row; }
        th, td { display: table-cell; padding: 4px; vertical-align: middle; }
        th { font-weight: bold; text-align: center; }
        form { display: block; }
        button { display: inline-block; padding: 4px 10px; background-color: #efefef; border: 1px solid #767676; border-radius: 3px; text-align: center; color: #000000; font-size: 14px; }
        input { display: inline-block; padding: 3px 6px; background-color: #ffffff; border: 1px solid #767676; border-radius: 2px; color: #000000; font-size: 14px; }
        textarea { display: inline-block; padding: 4px 6px; background-color: #ffffff; border: 1px solid #767676; border-radius: 2px; color: #000000; font-family: monospace; font-size: 13px; white-space: pre-wrap; }
        select { display: inline-block; padding: 3px 6px; background-color: #ffffff; border: 1px solid #767676; border-radius: 2px; color: #000000; font-size: 14px; }
        img { display: inline-block; }
        center { text-align: center; }
        """;

    private static readonly CssStylesheet UserAgentStylesheet = PrepareUaStylesheet();

    private static CssStylesheet PrepareUaStylesheet()
    {
        var sheet = CssParser.ParseStylesheet(UserAgentCss);
        foreach (var rule in sheet.Rules)
        {
            rule.ParsedSelectors = CssSelector.ParseSelectorList(rule.Selector);
        }
        return sheet;
    }

    private readonly struct MatchedDeclaration
    {
        public string Property { get; init; }
        public string Value { get; init; }
        public int Priority { get; init; } // 0=UA, 1=Author, 2=Inline, 3=UA!imp, 4=Author!imp, 5=Inline!imp
        public CssSpecificity Specificity { get; init; }
        public int Order { get; init; }
    }

    public static Dictionary<DomElement, ComputedStyle> ComputeStyles(
        DomDocument document,
        IReadOnlyList<CssStylesheet> stylesheets,
        int viewportWidth,
        int viewportHeight)
    {
        ArgumentNullException.ThrowIfNull(document);
        var result = new Dictionary<DomElement, ComputedStyle>();

        // Pre-compile active rules for this viewport
        var authorRules = new List<CssRule>();
        if (stylesheets is not null)
        {
            for (var i = 0; i < stylesheets.Count; i++)
            {
                var rules = stylesheets[i].GetMatchingRules(viewportWidth, viewportHeight);
                for (var j = 0; j < rules.Count; j++)
                {
                    var rule = rules[j];
                    rule.ParsedSelectors ??= CssSelector.ParseSelectorList(rule.Selector);
                    if (rule.ParsedSelectors.Count > 0)
                    {
                        authorRules.Add(rule);
                    }
                }
            }
        }

        // Compute root font size first (default 16px)
        var rootFontSize = 16f;
        var rootEl = document.DocumentElement;
        if (rootEl is not null)
        {
            ComputeElementSubtree(rootEl, parentStyle: null, authorRules, viewportWidth, viewportHeight, ref rootFontSize, result);
        }

        return result;
    }

    private static void ComputeElementSubtree(
        DomElement element,
        ComputedStyle? parentStyle,
        List<CssRule> authorRules,
        int viewportWidth,
        int viewportHeight,
        ref float rootFontSize,
        Dictionary<DomElement, ComputedStyle> result)
    {
        var style = new ComputedStyle();

        // 1. Inherit inheritable properties and custom properties from parent
        if (parentStyle is not null)
        {
            style.Color = parentStyle.Color;
            style.FontSize = parentStyle.FontSize;
            style.FontWeight = parentStyle.FontWeight;
            style.FontStyle = parentStyle.FontStyle;
            style.FontFamily = parentStyle.FontFamily;
            style.LineHeight = parentStyle.LineHeight;
            style.TextAlign = parentStyle.TextAlign;
            style.TextTransform = parentStyle.TextTransform;
            style.WhiteSpace = parentStyle.WhiteSpace;
            style.Visibility = parentStyle.Visibility;
            style.LetterSpacing = parentStyle.LetterSpacing;
            style.ListStyleType = parentStyle.ListStyleType;
            style.BorderCollapse = parentStyle.BorderCollapse;
            style.BorderSpacing = parentStyle.BorderSpacing;

            foreach (var kv in parentStyle.CustomProperties)
            {
                style.CustomProperties[kv.Key] = kv.Value;
            }
        }

        // 2. Collect matched declarations
        var matched = new List<MatchedDeclaration>();
        var order = 0;

        CollectMatchingRules(element, UserAgentStylesheet.Rules, isUa: true, matched, ref order);
        CollectMatchingRules(element, authorRules, isUa: false, matched, ref order);

        // HTML presentational hints (low author priority)
        CollectPresentationalHints(element, matched, ref order);

        // Inline style
        var inlineAttr = element.GetAttribute("style");
        if (!string.IsNullOrWhiteSpace(inlineAttr))
        {
            var inlineDecls = CssParser.ParseInlineStyle(inlineAttr);
            for (var i = 0; i < inlineDecls.Count; i++)
            {
                var d = inlineDecls[i];
                matched.Add(new MatchedDeclaration
                {
                    Property = d.Property,
                    Value = d.Value,
                    Priority = d.Important ? 5 : 2,
                    Specificity = CssSpecificity.Zero,
                    Order = order++
                });
            }
        }

        // 3. Sort by cascade: Priority, then Specificity, then source Order
        matched.Sort(static (a, b) =>
        {
            var c = a.Priority.CompareTo(b.Priority);
            if (c != 0) return c;
            c = a.Specificity.CompareTo(b.Specificity);
            if (c != 0) return c;
            return a.Order.CompareTo(b.Order);
        });

        // 4. First pass: apply custom properties (--*)
        for (var i = 0; i < matched.Count; i++)
        {
            var m = matched[i];
            if (m.Property.StartsWith("--", StringComparison.Ordinal))
            {
                style.CustomProperties[m.Property] = m.Value;
            }
        }

        // Resolve custom property values that themselves reference var()
        var keys = new List<string>(style.CustomProperties.Keys);
        foreach (var key in keys)
        {
            style.CustomProperties[key] = ResolveCustomProperties(style.CustomProperties[key], style.CustomProperties, depth: 0);
        }

        // 5. Second pass: apply font-size first so em units resolve correctly
        var parentFontSize = parentStyle?.FontSize ?? 16f;
        var hasExplicitLineHeight = false;
        var lineHeightDecl = string.Empty;

        for (var i = 0; i < matched.Count; i++)
        {
            var m = matched[i];
            if (m.Property == "font-size")
            {
                var resolved = ResolveCustomProperties(m.Value, style.CustomProperties, 0);
                style.FontSize = ParseFontSize(resolved, parentFontSize, rootFontSize, viewportWidth, viewportHeight);
            }
        }
        if (parentStyle is null)
        {
            rootFontSize = style.FontSize;
        }

        // Update default inherited line-height ratio if font-size changed without explicit line-height
        if (parentStyle is not null && Math.Abs(style.FontSize - parentStyle.FontSize) > 0.01f)
        {
            var ratio = parentStyle.FontSize > 0 ? parentStyle.LineHeight / parentStyle.FontSize : 1.2f;
            style.LineHeight = style.FontSize * Math.Clamp(ratio, 1.0f, 3.0f);
        }

        // 6. Apply all other declarations
        for (var i = 0; i < matched.Count; i++)
        {
            var m = matched[i];
            if (m.Property.StartsWith("--", StringComparison.Ordinal) || m.Property == "font-size")
            {
                continue;
            }
            var val = ResolveCustomProperties(m.Value, style.CustomProperties, 0);
            if (m.Property == "line-height")
            {
                hasExplicitLineHeight = true;
                lineHeightDecl = val;
            }
            ApplyDeclaration(style, m.Property, val, parentStyle, rootFontSize, viewportWidth, viewportHeight);
        }

        if (hasExplicitLineHeight)
        {
            ApplyLineHeight(style, lineHeightDecl, rootFontSize, viewportWidth, viewportHeight);
        }

        // Ensure border widths are 0 when border style is none/hidden
        if (style.BorderTopStyle is "none" or "hidden") style.BorderTopWidth = 0;
        if (style.BorderRightStyle is "none" or "hidden") style.BorderRightWidth = 0;
        if (style.BorderBottomStyle is "none" or "hidden") style.BorderBottomWidth = 0;
        if (style.BorderLeftStyle is "none" or "hidden") style.BorderLeftWidth = 0;

        result[element] = style;

        for (var i = 0; i < element.ChildNodes.Count; i++)
        {
            if (element.ChildNodes[i] is DomElement child)
            {
                ComputeElementSubtree(child, style, authorRules, viewportWidth, viewportHeight, ref rootFontSize, result);
            }
        }
    }

    private static void CollectMatchingRules(
        DomElement element,
        List<CssRule> rules,
        bool isUa,
        List<MatchedDeclaration> matched,
        ref int order)
    {
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            var selectors = rule.ParsedSelectors;
            if (selectors is null)
            {
                continue;
            }

            var hasMatch = false;
            var bestSpec = CssSpecificity.Zero;
            for (var s = 0; s < selectors.Count; s++)
            {
                var parsed = selectors[s];
                if (CssSelector.MatchesParsed(element, parsed))
                {
                    if (!hasMatch || parsed.Specificity > bestSpec)
                    {
                        bestSpec = parsed.Specificity;
                    }
                    hasMatch = true;
                }
            }

            if (!hasMatch)
            {
                continue;
            }

            for (var d = 0; d < rule.Declarations.Count; d++)
            {
                var decl = rule.Declarations[d];
                var priority = isUa
                    ? (decl.Important ? 3 : 0)
                    : (decl.Important ? 4 : 1);
                matched.Add(new MatchedDeclaration
                {
                    Property = decl.Property,
                    Value = decl.Value,
                    Priority = priority,
                    Specificity = bestSpec,
                    Order = order++
                });
            }
        }
    }

    private static void CollectPresentationalHints(DomElement element, List<MatchedDeclaration> matched, ref int order)
    {
        var bgcolor = element.GetAttribute("bgcolor");
        if (!string.IsNullOrWhiteSpace(bgcolor))
        {
            matched.Add(new MatchedDeclaration { Property = "background-color", Value = bgcolor, Priority = 0, Order = order++ });
        }
        var align = element.GetAttribute("align");
        if (!string.IsNullOrWhiteSpace(align) && element.TagName != "img")
        {
            matched.Add(new MatchedDeclaration { Property = "text-align", Value = align, Priority = 0, Order = order++ });
        }
        var widthAttr = element.GetAttribute("width");
        if (!string.IsNullOrWhiteSpace(widthAttr) && element.TagName is "img" or "table" or "td" or "th" or "hr")
        {
            var val = widthAttr.EndsWith('%') || widthAttr.EndsWith("px", StringComparison.OrdinalIgnoreCase)
                ? widthAttr
                : widthAttr + "px";
            matched.Add(new MatchedDeclaration { Property = "width", Value = val, Priority = 0, Order = order++ });
        }
        var heightAttr = element.GetAttribute("height");
        if (!string.IsNullOrWhiteSpace(heightAttr) && element.TagName is "img" or "table" or "td" or "th")
        {
            var val = heightAttr.EndsWith('%') || heightAttr.EndsWith("px", StringComparison.OrdinalIgnoreCase)
                ? heightAttr
                : heightAttr + "px";
            matched.Add(new MatchedDeclaration { Property = "height", Value = val, Priority = 0, Order = order++ });
        }
    }

    private static string ResolveCustomProperties(string value, Dictionary<string, string> customProps, int depth)
    {
        if (depth > 8 || !value.Contains("var(", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        var i = 0;
        while (i < value.Length)
        {
            var idx = value.IndexOf("var(", i, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                sb.Append(value, i, value.Length - i);
                break;
            }
            sb.Append(value, i, idx - i);
            i = idx + 4;
            var argStart = i;
            var parenDepth = 1;
            while (i < value.Length && parenDepth > 0)
            {
                if (value[i] == '(') parenDepth++;
                else if (value[i] == ')') parenDepth--;
                if (parenDepth > 0) i++;
            }
            var inner = value[argStart..i].Trim();
            if (i < value.Length && value[i] == ')')
            {
                i++;
            }

            var commaIdx = FindTopLevelComma(inner);
            var varName = (commaIdx >= 0 ? inner[..commaIdx] : inner).Trim();
            var fallback = commaIdx >= 0 ? inner[(commaIdx + 1)..].Trim() : null;

            if (customProps.TryGetValue(varName, out var defined) && !string.IsNullOrWhiteSpace(defined))
            {
                sb.Append(ResolveCustomProperties(defined, customProps, depth + 1));
            }
            else if (fallback is not null)
            {
                sb.Append(ResolveCustomProperties(fallback, customProps, depth + 1));
            }
        }
        return sb.ToString();
    }

    private static int FindTopLevelComma(string input)
    {
        var depth = 0;
        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] == '(') depth++;
            else if (input[i] == ')') depth = Math.Max(0, depth - 1);
            else if (input[i] == ',' && depth == 0) return i;
        }
        return -1;
    }

    private static void ApplyDeclaration(
        ComputedStyle style,
        string prop,
        string rawValue,
        ComputedStyle? parent,
        float rootFontSize,
        int vw,
        int vh)
    {
        var val = rawValue.Trim();
        var lower = val.ToLowerInvariant();

        switch (prop)
        {
            case "display":
                style.Display = lower switch
                {
                    "none" => CssDisplay.None,
                    "block" => CssDisplay.Block,
                    "inline" => CssDisplay.Inline,
                    "inline-block" => CssDisplay.InlineBlock,
                    "flex" => CssDisplay.Flex,
                    "inline-flex" => CssDisplay.InlineFlex,
                    "grid" or "inline-grid" => CssDisplay.Grid,
                    "table" or "inline-table" => CssDisplay.Table,
                    "table-row" => CssDisplay.TableRow,
                    "table-cell" => CssDisplay.TableCell,
                    "table-row-group" => CssDisplay.TableRowGroup,
                    "table-header-group" => CssDisplay.TableHeaderGroup,
                    "table-footer-group" => CssDisplay.TableFooterGroup,
                    "list-item" => CssDisplay.ListItem,
                    _ => style.Display
                };
                break;

            case "visibility":
                if (lower == "inherit" && parent is not null) style.Visibility = parent.Visibility;
                else if (lower is "visible" or "hidden" or "collapse") style.Visibility = lower;
                break;

            case "position":
                if (lower is "static" or "relative" or "absolute" or "fixed" or "sticky") style.Position = lower;
                break;

            case "overflow":
            case "overflow-x":
            case "overflow-y":
                if (lower is "visible" or "hidden" or "scroll" or "auto" or "clip") style.Overflow = lower;
                break;

            case "box-sizing":
                if (lower is "content-box" or "border-box") style.BoxSizing = lower;
                break;

            case "opacity":
                if (float.TryParse(lower, NumberStyles.Float, CultureInfo.InvariantCulture, out var op))
                {
                    style.Opacity = Math.Clamp(op, 0f, 1f);
                }
                break;

            case "z-index":
                if (int.TryParse(lower, NumberStyles.Integer, CultureInfo.InvariantCulture, out var zi))
                {
                    style.ZIndex = zi;
                }
                break;

            case "color":
                if (lower == "inherit" && parent is not null) style.Color = parent.Color;
                else if (lower == "currentcolor") { /* keep inherited color */ }
                else if (RgbaColor.TryParse(val, out var col)) style.Color = col;
                break;

            case "background-color":
                if (lower == "inherit" && parent is not null) style.BackgroundColor = parent.BackgroundColor;
                else if (lower == "currentcolor") style.BackgroundColor = style.Color;
                else if (RgbaColor.TryParse(val, out var bg)) style.BackgroundColor = bg;
                break;

            case "background":
                ApplyBackgroundShorthand(style, val);
                break;

            case "width":
                if (lower == "auto") { style.Width = null; style.WidthPercent = null; }
                else if (TryParsePercent(lower, out var wp)) { style.WidthPercent = wp; style.Width = null; }
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var w)) { style.Width = w; style.WidthPercent = null; }
                break;

            case "height":
                if (lower == "auto") { style.Height = null; style.HeightPercent = null; }
                else if (TryParsePercent(lower, out var hp)) { style.HeightPercent = hp; style.Height = null; }
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var h)) { style.Height = h; style.HeightPercent = null; }
                break;

            case "min-width":
                if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var minW)) style.MinWidth = minW;
                break;

            case "min-height":
                if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var minH)) style.MinHeight = minH;
                break;

            case "max-width":
                if (lower == "none") style.MaxWidth = null;
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var maxW)) style.MaxWidth = maxW;
                break;

            case "max-height":
                if (lower == "none") style.MaxHeight = null;
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var maxH)) style.MaxHeight = maxH;
                break;

            case "top":
                if (lower == "auto") style.Top = null;
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var top)) style.Top = top;
                break;
            case "right":
                if (lower == "auto") style.Right = null;
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var right)) style.Right = right;
                break;
            case "bottom":
                if (lower == "auto") style.Bottom = null;
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var bottom)) style.Bottom = bottom;
                break;
            case "left":
                if (lower == "auto") style.Left = null;
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var left)) style.Left = left;
                break;

            case "margin":
                ApplyMarginShorthand(style, lower, rootFontSize, vw, vh);
                break;
            case "margin-top":
                if (lower == "auto") style.MarginTop = 0;
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var mt)) style.MarginTop = mt;
                break;
            case "margin-right":
                if (lower == "auto") { style.MarginRight = 0; style.MarginRightAuto = true; }
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var mr)) { style.MarginRight = mr; style.MarginRightAuto = false; }
                break;
            case "margin-bottom":
                if (lower == "auto") style.MarginBottom = 0;
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var mb)) style.MarginBottom = mb;
                break;
            case "margin-left":
                if (lower == "auto") { style.MarginLeft = 0; style.MarginLeftAuto = true; }
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var ml)) { style.MarginLeft = ml; style.MarginLeftAuto = false; }
                break;

            case "padding":
                ApplyPaddingShorthand(style, lower, rootFontSize, vw, vh);
                break;
            case "padding-top":
                if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var pt)) style.PaddingTop = Math.Max(0, pt);
                break;
            case "padding-right":
                if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var pr)) style.PaddingRight = Math.Max(0, pr);
                break;
            case "padding-bottom":
                if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var pb)) style.PaddingBottom = Math.Max(0, pb);
                break;
            case "padding-left":
                if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var pl)) style.PaddingLeft = Math.Max(0, pl);
                break;

            case "border":
                ApplyBorderShorthand(style, val, rootFontSize, vw, vh, top: true, right: true, bottom: true, left: true);
                break;
            case "border-top":
                ApplyBorderShorthand(style, val, rootFontSize, vw, vh, top: true, right: false, bottom: false, left: false);
                break;
            case "border-right":
                ApplyBorderShorthand(style, val, rootFontSize, vw, vh, top: false, right: true, bottom: false, left: false);
                break;
            case "border-bottom":
                ApplyBorderShorthand(style, val, rootFontSize, vw, vh, top: false, right: false, bottom: true, left: false);
                break;
            case "border-left":
                ApplyBorderShorthand(style, val, rootFontSize, vw, vh, top: false, right: false, bottom: false, left: true);
                break;
            case "border-width":
                ApplyBorderWidthShorthand(style, lower, rootFontSize, vw, vh);
                break;
            case "border-top-width":
                if (TryParseBorderWidth(lower, style.FontSize, rootFontSize, vw, vh, out var btw)) style.BorderTopWidth = btw;
                break;
            case "border-right-width":
                if (TryParseBorderWidth(lower, style.FontSize, rootFontSize, vw, vh, out var brw)) style.BorderRightWidth = brw;
                break;
            case "border-bottom-width":
                if (TryParseBorderWidth(lower, style.FontSize, rootFontSize, vw, vh, out var bbw)) style.BorderBottomWidth = bbw;
                break;
            case "border-left-width":
                if (TryParseBorderWidth(lower, style.FontSize, rootFontSize, vw, vh, out var blw)) style.BorderLeftWidth = blw;
                break;
            case "border-color":
                ApplyBorderColorShorthand(style, val);
                break;
            case "border-top-color":
                if (RgbaColor.TryParse(val, out var btc)) style.BorderTopColor = btc;
                break;
            case "border-right-color":
                if (RgbaColor.TryParse(val, out var brc)) style.BorderRightColor = brc;
                break;
            case "border-bottom-color":
                if (RgbaColor.TryParse(val, out var bbc)) style.BorderBottomColor = bbc;
                break;
            case "border-left-color":
                if (RgbaColor.TryParse(val, out var blc)) style.BorderLeftColor = blc;
                break;
            case "border-style":
                ApplyBorderStyleShorthand(style, lower);
                break;
            case "border-top-style":
                style.BorderTopStyle = lower;
                break;
            case "border-right-style":
                style.BorderRightStyle = lower;
                break;
            case "border-bottom-style":
                style.BorderBottomStyle = lower;
                break;
            case "border-left-style":
                style.BorderLeftStyle = lower;
                break;
            case "border-radius":
            {
                var first = SplitCssTokens(lower);
                if (first.Count > 0 && TryParseLength(first[0], style.FontSize, rootFontSize, vw, vh, out var br))
                {
                    style.BorderRadius = Math.Max(0, br);
                }
                break;
            }

            case "font-weight":
                style.FontWeight = lower switch
                {
                    "normal" => 400,
                    "bold" => 700,
                    "bolder" => Math.Min(900, (parent?.FontWeight ?? 400) + 300),
                    "lighter" => Math.Max(100, (parent?.FontWeight ?? 400) - 300),
                    "inherit" => parent?.FontWeight ?? 400,
                    _ => int.TryParse(lower, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fw)
                        ? Math.Clamp(fw, 100, 900)
                        : style.FontWeight
                };
                break;

            case "font-style":
                if (lower == "inherit" && parent is not null) style.FontStyle = parent.FontStyle;
                else if (lower is "normal" or "italic" or "oblique") style.FontStyle = lower;
                break;

            case "font-family":
                style.FontFamily = lower == "inherit" && parent is not null ? parent.FontFamily : val;
                break;

            case "font":
                ApplyFontShorthand(style, val, parent?.FontSize ?? 16f, rootFontSize, vw, vh);
                break;

            case "text-align":
                if (lower == "inherit" && parent is not null) style.TextAlign = parent.TextAlign;
                else if (lower is "left" or "right" or "center" or "justify" or "start" or "end")
                {
                    style.TextAlign = lower switch
                    {
                        "start" => "left",
                        "end" => "right",
                        _ => lower
                    };
                }
                break;

            case "text-decoration":
            case "text-decoration-line":
                style.TextDecoration = lower;
                break;

            case "text-transform":
                if (lower == "inherit" && parent is not null) style.TextTransform = parent.TextTransform;
                else if (lower is "none" or "uppercase" or "lowercase" or "capitalize") style.TextTransform = lower;
                break;

            case "white-space":
                if (lower == "inherit" && parent is not null) style.WhiteSpace = parent.WhiteSpace;
                else if (lower is "normal" or "nowrap" or "pre" or "pre-wrap" or "pre-line") style.WhiteSpace = lower;
                break;

            case "letter-spacing":
                if (lower == "normal") style.LetterSpacing = 0;
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var ls)) style.LetterSpacing = ls;
                break;

            case "list-style-type":
                style.ListStyleType = lower;
                break;

            case "list-style":
            {
                var tokens = SplitCssTokens(lower);
                foreach (var t in tokens)
                {
                    if (t is "none" or "disc" or "circle" or "square" or "decimal" or "lower-alpha" or "upper-alpha" or "lower-roman" or "upper-roman")
                    {
                        style.ListStyleType = t;
                    }
                }
                break;
            }

            case "flex-direction":
                if (lower is "row" or "row-reverse" or "column" or "column-reverse") style.FlexDirection = lower;
                break;

            case "flex-wrap":
                if (lower is "nowrap" or "wrap" or "wrap-reverse") style.FlexWrap = lower;
                break;

            case "flex-flow":
                foreach (var t in SplitCssTokens(lower))
                {
                    if (t is "row" or "row-reverse" or "column" or "column-reverse") style.FlexDirection = t;
                    else if (t is "nowrap" or "wrap" or "wrap-reverse") style.FlexWrap = t;
                }
                break;

            case "justify-content":
                style.JustifyContent = lower;
                break;

            case "align-items":
                style.AlignItems = lower;
                break;

            case "align-self":
                style.AlignSelf = lower;
                break;

            case "flex-grow":
                if (float.TryParse(lower, NumberStyles.Float, CultureInfo.InvariantCulture, out var fg)) style.FlexGrow = Math.Max(0, fg);
                break;

            case "flex-shrink":
                if (float.TryParse(lower, NumberStyles.Float, CultureInfo.InvariantCulture, out var fs)) style.FlexShrink = Math.Max(0, fs);
                break;

            case "flex-basis":
                if (lower == "auto") style.FlexBasis = null;
                else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var fb)) style.FlexBasis = fb;
                break;

            case "flex":
                ApplyFlexShorthand(style, lower, rootFontSize, vw, vh);
                break;

            case "gap":
            {
                var tokens = SplitCssTokens(lower);
                if (tokens.Count >= 1 && TryParseLength(tokens[0], style.FontSize, rootFontSize, vw, vh, out var g1))
                {
                    style.Gap = Math.Max(0, g1);
                    style.RowGap = style.Gap;
                    style.ColumnGap = style.Gap;
                }
                if (tokens.Count >= 2 && TryParseLength(tokens[1], style.FontSize, rootFontSize, vw, vh, out var g2))
                {
                    style.ColumnGap = Math.Max(0, g2);
                }
                break;
            }
            case "row-gap":
                if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var rg))
                {
                    style.RowGap = Math.Max(0, rg);
                    style.Gap = style.RowGap;
                }
                break;
            case "column-gap":
                if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var cg))
                {
                    style.ColumnGap = Math.Max(0, cg);
                    if (style.Gap == 0) style.Gap = style.ColumnGap;
                }
                break;

            case "border-collapse":
                if (lower is "collapse" or "separate") style.BorderCollapse = lower;
                break;

            case "border-spacing":
                if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var bs)) style.BorderSpacing = Math.Max(0, bs);
                break;

            case "vertical-align":
                style.VerticalAlign = lower;
                break;
        }
    }

    private static void ApplyLineHeight(ComputedStyle style, string value, float rootFontSize, int vw, int vh)
    {
        var lower = value.Trim().ToLowerInvariant();
        if (lower == "normal")
        {
            style.LineHeight = style.FontSize * 1.25f;
        }
        else if (TryParsePercent(lower, out var pct))
        {
            style.LineHeight = style.FontSize * pct;
        }
        else if (float.TryParse(lower, NumberStyles.Float, CultureInfo.InvariantCulture, out var multiplier))
        {
            style.LineHeight = style.FontSize * Math.Max(0.5f, multiplier);
        }
        else if (TryParseLength(lower, style.FontSize, rootFontSize, vw, vh, out var px))
        {
            style.LineHeight = Math.Max(1f, px);
        }
    }

    private static float ParseFontSize(string value, float parentFontSize, float rootFontSize, int vw, int vh)
    {
        var lower = value.Trim().ToLowerInvariant();
        switch (lower)
        {
            case "inherit": return parentFontSize;
            case "xx-small": return 9f;
            case "x-small": return 10f;
            case "small": return 13f;
            case "medium": return 16f;
            case "large": return 18f;
            case "x-large": return 24f;
            case "xx-large": return 32f;
            case "larger": return parentFontSize * 1.2f;
            case "smaller": return Math.Max(8f, parentFontSize / 1.2f);
        }
        if (TryParsePercent(lower, out var pct))
        {
            return Math.Max(1f, parentFontSize * pct);
        }
        if (TryParseLength(lower, parentFontSize, rootFontSize, vw, vh, out var px))
        {
            return Math.Max(1f, px);
        }
        return parentFontSize;
    }

    private static void ApplyMarginShorthand(ComputedStyle style, string value, float rootFontSize, int vw, int vh)
    {
        var tokens = SplitCssTokens(value);
        if (tokens.Count == 0) return;

        var t = tokens[0];
        var r = tokens.Count >= 2 ? tokens[1] : t;
        var b = tokens.Count >= 3 ? tokens[2] : t;
        var l = tokens.Count >= 4 ? tokens[3] : r;

        style.MarginTop = t == "auto" ? 0 : TryParseLength(t, style.FontSize, rootFontSize, vw, vh, out var mt) ? mt : style.MarginTop;
        if (r == "auto") { style.MarginRight = 0; style.MarginRightAuto = true; }
        else if (TryParseLength(r, style.FontSize, rootFontSize, vw, vh, out var mr)) { style.MarginRight = mr; style.MarginRightAuto = false; }
        style.MarginBottom = b == "auto" ? 0 : TryParseLength(b, style.FontSize, rootFontSize, vw, vh, out var mb) ? mb : style.MarginBottom;
        if (l == "auto") { style.MarginLeft = 0; style.MarginLeftAuto = true; }
        else if (TryParseLength(l, style.FontSize, rootFontSize, vw, vh, out var ml)) { style.MarginLeft = ml; style.MarginLeftAuto = false; }
    }

    private static void ApplyPaddingShorthand(ComputedStyle style, string value, float rootFontSize, int vw, int vh)
    {
        var tokens = SplitCssTokens(value);
        if (tokens.Count == 0) return;

        var t = tokens[0];
        var r = tokens.Count >= 2 ? tokens[1] : t;
        var b = tokens.Count >= 3 ? tokens[2] : t;
        var l = tokens.Count >= 4 ? tokens[3] : r;

        if (TryParseLength(t, style.FontSize, rootFontSize, vw, vh, out var pt)) style.PaddingTop = Math.Max(0, pt);
        if (TryParseLength(r, style.FontSize, rootFontSize, vw, vh, out var pr)) style.PaddingRight = Math.Max(0, pr);
        if (TryParseLength(b, style.FontSize, rootFontSize, vw, vh, out var pb)) style.PaddingBottom = Math.Max(0, pb);
        if (TryParseLength(l, style.FontSize, rootFontSize, vw, vh, out var pl)) style.PaddingLeft = Math.Max(0, pl);
    }

    private static void ApplyBorderShorthand(ComputedStyle style, string value, float rootFontSize, int vw, int vh,
        bool top, bool right, bool bottom, bool left)
    {
        var lower = value.Trim().ToLowerInvariant();
        if (lower == "none" || lower == "0")
        {
            if (top) { style.BorderTopWidth = 0; style.BorderTopStyle = "none"; }
            if (right) { style.BorderRightWidth = 0; style.BorderRightStyle = "none"; }
            if (bottom) { style.BorderBottomWidth = 0; style.BorderBottomStyle = "none"; }
            if (left) { style.BorderLeftWidth = 0; style.BorderLeftStyle = "none"; }
            return;
        }

        var tokens = SplitCssTokens(value);
        float width = 1f;
        var bStyle = "none";
        var color = style.Color;
        var hasWidth = false;

        foreach (var token in tokens)
        {
            var tl = token.ToLowerInvariant();
            if (tl is "none" or "hidden" or "solid" or "dashed" or "dotted" or "double" or "groove" or "ridge" or "inset" or "outset")
            {
                bStyle = tl;
            }
            else if (TryParseBorderWidth(tl, style.FontSize, rootFontSize, vw, vh, out var w))
            {
                width = w;
                hasWidth = true;
            }
            else if (RgbaColor.TryParse(token, out var col))
            {
                color = col;
            }
        }

        if (bStyle is "none" or "hidden" && !hasWidth)
        {
            width = 0;
        }

        if (top) { style.BorderTopWidth = width; style.BorderTopStyle = bStyle; style.BorderTopColor = color; }
        if (right) { style.BorderRightWidth = width; style.BorderRightStyle = bStyle; style.BorderRightColor = color; }
        if (bottom) { style.BorderBottomWidth = width; style.BorderBottomStyle = bStyle; style.BorderBottomColor = color; }
        if (left) { style.BorderLeftWidth = width; style.BorderLeftStyle = bStyle; style.BorderLeftColor = color; }
    }

    private static void ApplyBorderWidthShorthand(ComputedStyle style, string value, float rootFontSize, int vw, int vh)
    {
        var tokens = SplitCssTokens(value);
        if (tokens.Count == 0) return;
        var t = tokens[0];
        var r = tokens.Count >= 2 ? tokens[1] : t;
        var b = tokens.Count >= 3 ? tokens[2] : t;
        var l = tokens.Count >= 4 ? tokens[3] : r;

        if (TryParseBorderWidth(t, style.FontSize, rootFontSize, vw, vh, out var btw)) style.BorderTopWidth = btw;
        if (TryParseBorderWidth(r, style.FontSize, rootFontSize, vw, vh, out var brw)) style.BorderRightWidth = brw;
        if (TryParseBorderWidth(b, style.FontSize, rootFontSize, vw, vh, out var bbw)) style.BorderBottomWidth = bbw;
        if (TryParseBorderWidth(l, style.FontSize, rootFontSize, vw, vh, out var blw)) style.BorderLeftWidth = blw;
    }

    private static void ApplyBorderColorShorthand(ComputedStyle style, string value)
    {
        var tokens = SplitCssTokens(value);
        if (tokens.Count == 0) return;
        var t = tokens[0];
        var r = tokens.Count >= 2 ? tokens[1] : t;
        var b = tokens.Count >= 3 ? tokens[2] : t;
        var l = tokens.Count >= 4 ? tokens[3] : r;

        if (RgbaColor.TryParse(t, out var btc)) style.BorderTopColor = btc;
        if (RgbaColor.TryParse(r, out var brc)) style.BorderRightColor = brc;
        if (RgbaColor.TryParse(b, out var bbc)) style.BorderBottomColor = bbc;
        if (RgbaColor.TryParse(l, out var blc)) style.BorderLeftColor = blc;
    }

    private static void ApplyBorderStyleShorthand(ComputedStyle style, string value)
    {
        var tokens = SplitCssTokens(value);
        if (tokens.Count == 0) return;
        var t = tokens[0];
        var r = tokens.Count >= 2 ? tokens[1] : t;
        var b = tokens.Count >= 3 ? tokens[2] : t;
        var l = tokens.Count >= 4 ? tokens[3] : r;

        style.BorderTopStyle = t;
        style.BorderRightStyle = r;
        style.BorderBottomStyle = b;
        style.BorderLeftStyle = l;
    }

    private static void ApplyBackgroundShorthand(ComputedStyle style, string value)
    {
        var lower = value.Trim().ToLowerInvariant();
        if (lower == "none")
        {
            style.BackgroundColor = RgbaColor.Transparent;
            return;
        }
        var tokens = SplitCssTokens(value);
        foreach (var token in tokens)
        {
            if (RgbaColor.TryParse(token, out var col))
            {
                style.BackgroundColor = col;
                return;
            }
        }
    }

    private static void ApplyFontShorthand(ComputedStyle style, string value, float parentFontSize, float rootFontSize, int vw, int vh)
    {
        var tokens = SplitCssTokens(value);
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var tl = t.ToLowerInvariant();
            if (tl is "italic" or "oblique")
            {
                style.FontStyle = tl;
            }
            else if (tl == "bold")
            {
                style.FontWeight = 700;
            }
            else if (int.TryParse(tl, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fw) && fw is >= 100 and <= 900)
            {
                style.FontWeight = fw;
            }
            else if (char.IsAsciiDigit(tl[0]))
            {
                var slash = t.IndexOf('/');
                if (slash >= 0)
                {
                    style.FontSize = ParseFontSize(t[..slash], parentFontSize, rootFontSize, vw, vh);
                    ApplyLineHeight(style, t[(slash + 1)..], rootFontSize, vw, vh);
                }
                else
                {
                    style.FontSize = ParseFontSize(t, parentFontSize, rootFontSize, vw, vh);
                }
                if (i + 1 < tokens.Count)
                {
                    style.FontFamily = string.Join(' ', tokens.GetRange(i + 1, tokens.Count - i - 1));
                }
                break;
            }
        }
    }

    private static void ApplyFlexShorthand(ComputedStyle style, string value, float rootFontSize, int vw, int vh)
    {
        if (value == "none")
        {
            style.FlexGrow = 0;
            style.FlexShrink = 0;
            style.FlexBasis = null;
            return;
        }
        if (value == "auto")
        {
            style.FlexGrow = 1;
            style.FlexShrink = 1;
            style.FlexBasis = null;
            return;
        }
        var tokens = SplitCssTokens(value);
        if (tokens.Count == 1 && float.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var g))
        {
            style.FlexGrow = Math.Max(0, g);
            style.FlexShrink = 1;
            style.FlexBasis = 0;
            return;
        }
        if (tokens.Count >= 1 && float.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var grow))
        {
            style.FlexGrow = Math.Max(0, grow);
        }
        if (tokens.Count >= 2 && float.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var shrink))
        {
            style.FlexShrink = Math.Max(0, shrink);
        }
        if (tokens.Count >= 3 && TryParseLength(tokens[2], style.FontSize, rootFontSize, vw, vh, out var basis))
        {
            style.FlexBasis = basis;
        }
    }

    private static bool TryParseBorderWidth(string token, float fontSize, float rootFontSize, int vw, int vh, out float width)
    {
        switch (token)
        {
            case "thin": width = 1f; return true;
            case "medium": width = 3f; return true;
            case "thick": width = 5f; return true;
            default:
                if (TryParseLength(token, fontSize, rootFontSize, vw, vh, out var px))
                {
                    width = Math.Max(0, px);
                    return true;
                }
                width = 0;
                return false;
        }
    }

    private static bool TryParsePercent(string token, out float ratio)
    {
        ratio = 0;
        if (!token.EndsWith('%'))
        {
            return false;
        }
        if (float.TryParse(token[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
        {
            ratio = num / 100f;
            return true;
        }
        return false;
    }

    internal static bool TryParseLength(string token, float fontSize, float rootFontSize, int vw, int vh, out float px)
    {
        px = 0;
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }
        if (token == "0")
        {
            return true;
        }
        if (token.EndsWith("px", StringComparison.Ordinal))
        {
            return float.TryParse(token[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out px);
        }
        if (token.EndsWith("rem", StringComparison.Ordinal))
        {
            if (float.TryParse(token[..^3], NumberStyles.Float, CultureInfo.InvariantCulture, out var rem))
            {
                px = rem * rootFontSize;
                return true;
            }
            return false;
        }
        if (token.EndsWith("em", StringComparison.Ordinal))
        {
            if (float.TryParse(token[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var em))
            {
                px = em * fontSize;
                return true;
            }
            return false;
        }
        if (token.EndsWith("pt", StringComparison.Ordinal))
        {
            if (float.TryParse(token[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var pt))
            {
                px = pt * (96f / 72f);
                return true;
            }
            return false;
        }
        if (token.EndsWith("pc", StringComparison.Ordinal))
        {
            if (float.TryParse(token[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var pc))
            {
                px = pc * 16f;
                return true;
            }
            return false;
        }
        if (token.EndsWith("in", StringComparison.Ordinal))
        {
            if (float.TryParse(token[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var inch))
            {
                px = inch * 96f;
                return true;
            }
            return false;
        }
        if (token.EndsWith("cm", StringComparison.Ordinal))
        {
            if (float.TryParse(token[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var cm))
            {
                px = cm * (96f / 2.54f);
                return true;
            }
            return false;
        }
        if (token.EndsWith("mm", StringComparison.Ordinal))
        {
            if (float.TryParse(token[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var mm))
            {
                px = mm * (96f / 25.4f);
                return true;
            }
            return false;
        }
        if (token.EndsWith("vw", StringComparison.Ordinal))
        {
            if (float.TryParse(token[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                px = v * vw / 100f;
                return true;
            }
            return false;
        }
        if (token.EndsWith("vh", StringComparison.Ordinal))
        {
            if (float.TryParse(token[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                px = v * vh / 100f;
                return true;
            }
            return false;
        }
        if (token.EndsWith("vmin", StringComparison.Ordinal))
        {
            if (float.TryParse(token[..^4], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                px = v * Math.Min(vw, vh) / 100f;
                return true;
            }
            return false;
        }
        if (token.EndsWith("vmax", StringComparison.Ordinal))
        {
            if (float.TryParse(token[..^4], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                px = v * Math.Max(vw, vh) / 100f;
                return true;
            }
            return false;
        }
        return false;
    }

    private static List<string> SplitCssTokens(string input)
    {
        var tokens = new List<string>();
        var i = 0;
        var len = input.Length;
        while (i < len)
        {
            while (i < len && char.IsWhiteSpace(input[i])) i++;
            if (i >= len) break;
            var start = i;
            var depth = 0;
            while (i < len)
            {
                var ch = input[i];
                if (ch is '"' or '\'')
                {
                    var quote = ch;
                    i++;
                    while (i < len && input[i] != quote)
                    {
                        if (input[i] == '\\' && i + 1 < len) i++;
                        i++;
                    }
                    if (i < len) i++;
                    continue;
                }
                if (ch == '(') depth++;
                else if (ch == ')') depth = Math.Max(0, depth - 1);
                else if (char.IsWhiteSpace(ch) && depth == 0) break;
                i++;
            }
            tokens.Add(input[start..i]);
        }
        return tokens;
    }
}
