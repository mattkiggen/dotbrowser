namespace DotBrowser.Core.Rendering;

/// <summary>
/// Lazy cross-platform system TrueType (.ttf) font registry with seamless fallback
/// to <see cref="BitmapFont"/> when no system fonts are available.
/// </summary>
public static class FontRegistry
{
    private static readonly Lazy<LoadedFonts> Fonts = new(LoadSystemFonts, LazyThreadSafetyMode.ExecutionAndPublication);

    private sealed class LoadedFonts
    {
        public TrueTypeFont? SansRegular { get; init; }
        public TrueTypeFont? SansBold { get; init; }
        public TrueTypeFont? SansItalic { get; init; }
        public TrueTypeFont? SansBoldItalic { get; init; }

        public TrueTypeFont? MonoRegular { get; init; }
        public TrueTypeFont? MonoBold { get; init; }
        public TrueTypeFont? MonoItalic { get; init; }
        public TrueTypeFont? MonoBoldItalic { get; init; }

        public TrueTypeFont? SerifRegular { get; init; }
        public TrueTypeFont? SerifBold { get; init; }
        public TrueTypeFont? SerifItalic { get; init; }
        public TrueTypeFont? SerifBoldItalic { get; init; }
    }

    public static TrueTypeFont? ResolveFont(string? fontFamily, bool bold, bool italic, bool monospace = false)
    {
        var f = Fonts.Value;
        var kind = ClassifyFamily(fontFamily, monospace);

        return kind switch
        {
            FamilyKind.Mono => SelectStyle(f.MonoRegular, f.MonoBold, f.MonoItalic, f.MonoBoldItalic, bold, italic)
                ?? SelectStyle(f.SansRegular, f.SansBold, f.SansItalic, f.SansBoldItalic, bold, italic),
            FamilyKind.Serif => SelectStyle(f.SerifRegular, f.SerifBold, f.SerifItalic, f.SerifBoldItalic, bold, italic)
                ?? SelectStyle(f.SansRegular, f.SansBold, f.SansItalic, f.SansBoldItalic, bold, italic),
            _ => SelectStyle(f.SansRegular, f.SansBold, f.SansItalic, f.SansBoldItalic, bold, italic)
                ?? SelectStyle(f.SerifRegular, f.SerifBold, f.SerifItalic, f.SerifBoldItalic, bold, italic)
                ?? SelectStyle(f.MonoRegular, f.MonoBold, f.MonoItalic, f.MonoBoldItalic, bold, italic)
        };
    }

    public static float MeasureTextWidth(
        string text,
        float fontSize,
        bool bold = false,
        bool italic = false,
        bool monospace = false,
        string? fontFamily = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        var font = ResolveFont(fontFamily, bold, italic, monospace);
        if (font is not null)
        {
            return font.MeasureTextWidth(text, fontSize);
        }

        return BitmapFont.MeasureTextWidth(text, fontSize, bold);
    }

    public static float GetCharAdvance(
        char c,
        float fontSize,
        bool bold = false,
        bool italic = false,
        bool monospace = false,
        string? fontFamily = null)
    {
        var font = ResolveFont(fontFamily, bold, italic, monospace);
        if (font is not null)
        {
            var gid = font.GetGlyphId(c);
            return font.GetAdvanceWidth(gid, fontSize);
        }

        return BitmapFont.GetCharAdvance(c, fontSize, bold);
    }

    public static float GetLineHeight(
        float fontSize,
        float lineHeightMultiplier = 1.35f,
        bool bold = false,
        bool italic = false,
        bool monospace = false,
        string? fontFamily = null)
    {
        var font = ResolveFont(fontFamily, bold, italic, monospace);
        if (font is not null)
        {
            return font.GetLineHeight(fontSize, lineHeightMultiplier);
        }

        return BitmapFont.GetLineHeight(fontSize, lineHeightMultiplier);
    }

    public static float GetAscender(
        float fontSize,
        bool bold = false,
        bool italic = false,
        bool monospace = false,
        string? fontFamily = null)
    {
        var font = ResolveFont(fontFamily, bold, italic, monospace);
        if (font is not null)
        {
            return font.GetAscender(fontSize);
        }

        return BitmapFont.GetScale(fontSize) * 11f;
    }

    private enum FamilyKind { Sans, Serif, Mono }

    private static FamilyKind ClassifyFamily(string? fontFamily, bool monospaceHint)
    {
        if (monospaceHint)
        {
            return FamilyKind.Mono;
        }

        if (string.IsNullOrWhiteSpace(fontFamily))
        {
            return FamilyKind.Sans;
        }

        var lower = fontFamily.ToLowerInvariant();
        if (lower.Contains("mono", StringComparison.Ordinal) ||
            lower.Contains("courier", StringComparison.Ordinal) ||
            lower.Contains("consolas", StringComparison.Ordinal) ||
            lower.Contains("menlo", StringComparison.Ordinal) ||
            lower.Contains("fira code", StringComparison.Ordinal))
        {
            return FamilyKind.Mono;
        }

        if (lower.Contains("georgia", StringComparison.Ordinal) ||
            lower.Contains("times", StringComparison.Ordinal) ||
            lower.Contains("garamond", StringComparison.Ordinal) ||
            lower.Contains("palatino", StringComparison.Ordinal) ||
            (lower.Contains("serif", StringComparison.Ordinal) && !lower.Contains("sans-serif", StringComparison.Ordinal)))
        {
            return FamilyKind.Serif;
        }

        return FamilyKind.Sans;
    }

    private static TrueTypeFont? SelectStyle(
        TrueTypeFont? regular,
        TrueTypeFont? boldFont,
        TrueTypeFont? italicFont,
        TrueTypeFont? boldItalicFont,
        bool bold,
        bool italic)
    {
        if (bold && italic) return boldItalicFont ?? boldFont ?? italicFont ?? regular;
        if (bold) return boldFont ?? regular;
        if (italic) return italicFont ?? regular;
        return regular;
    }

    private static LoadedFonts LoadSystemFonts()
    {
        var sansRegular = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Arial.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
            "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf",
            "C:\\Windows\\Fonts\\arial.ttf");

        var sansBold = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Arial Bold.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
            "/usr/share/fonts/truetype/noto/NotoSans-Bold.ttf",
            "C:\\Windows\\Fonts\\arialbd.ttf");

        var sansItalic = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Arial Italic.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationSans-Italic.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSans-Oblique.ttf",
            "C:\\Windows\\Fonts\\ariali.ttf");

        var sansBoldItalic = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Arial Bold Italic.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationSans-BoldItalic.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSans-BoldOblique.ttf",
            "C:\\Windows\\Fonts\\arialbi.ttf");

        var monoRegular = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Courier New.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationMono-Regular.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
            "C:\\Windows\\Fonts\\cour.ttf");

        var monoBold = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Courier New Bold.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationMono-Bold.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSansMono-Bold.ttf",
            "C:\\Windows\\Fonts\\courbd.ttf");

        var monoItalic = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Courier New Italic.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationMono-Italic.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSansMono-Oblique.ttf",
            "C:\\Windows\\Fonts\\couri.ttf");

        var monoBoldItalic = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Courier New Bold Italic.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationMono-BoldItalic.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSansMono-BoldOblique.ttf",
            "C:\\Windows\\Fonts\\courbi.ttf");

        var serifRegular = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Georgia.ttf",
            "/System/Library/Fonts/Supplemental/Times New Roman.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationSerif-Regular.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSerif.ttf",
            "C:\\Windows\\Fonts\\georgia.ttf",
            "C:\\Windows\\Fonts\\times.ttf");

        var serifBold = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Georgia Bold.ttf",
            "/System/Library/Fonts/Supplemental/Times New Roman Bold.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationSerif-Bold.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSerif-Bold.ttf",
            "C:\\Windows\\Fonts\\georgiab.ttf",
            "C:\\Windows\\Fonts\\timesbd.ttf");

        var serifItalic = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Georgia Italic.ttf",
            "/System/Library/Fonts/Supplemental/Times New Roman Italic.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationSerif-Italic.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSerif-Oblique.ttf",
            "C:\\Windows\\Fonts\\georgiai.ttf",
            "C:\\Windows\\Fonts\\timesi.ttf");

        var serifBoldItalic = TryLoadFirst(
            "/System/Library/Fonts/Supplemental/Georgia Bold Italic.ttf",
            "/System/Library/Fonts/Supplemental/Times New Roman Bold Italic.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationSerif-BoldItalic.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSerif-BoldOblique.ttf",
            "C:\\Windows\\Fonts\\georgiaz.ttf",
            "C:\\Windows\\Fonts\\timesbi.ttf");

        return new LoadedFonts
        {
            SansRegular = sansRegular,
            SansBold = sansBold,
            SansItalic = sansItalic,
            SansBoldItalic = sansBoldItalic,
            MonoRegular = monoRegular,
            MonoBold = monoBold,
            MonoItalic = monoItalic,
            MonoBoldItalic = monoBoldItalic,
            SerifRegular = serifRegular,
            SerifBold = serifBold,
            SerifItalic = serifItalic,
            SerifBoldItalic = serifBoldItalic
        };
    }

    private static TrueTypeFont? TryLoadFirst(params string[] paths)
    {
        for (var i = 0; i < paths.Length; i++)
        {
            var font = TrueTypeFont.TryLoadFromFile(paths[i]);
            if (font is not null)
            {
                return font;
            }
        }
        return null;
    }
}
