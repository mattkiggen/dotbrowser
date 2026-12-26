using DotBrowser.Core.Rendering;
using Xunit;

namespace DotBrowser.Tests;

public class TrueTypeFontTests
{
    [Fact]
    public void FontRegistry_LoadsSystemFontsAndResolvesStyles()
    {
        var sans = FontRegistry.ResolveFont("Helvetica, Arial, sans-serif", bold: false, italic: false);
        var bold = FontRegistry.ResolveFont("Helvetica, Arial, sans-serif", bold: true, italic: false);
        var mono = FontRegistry.ResolveFont("Courier New, monospace", bold: false, italic: false);

        Assert.NotNull(sans);
        Assert.NotNull(bold);
        Assert.NotNull(mono);
        Assert.NotSame(sans, bold);
        Assert.NotSame(sans, mono);
    }

    [Fact]
    public void TrueTypeFont_HasProportionalMetrics()
    {
        var narrow = FontRegistry.MeasureTextWidth("iiii", 16f, bold: false, italic: false, monospace: false, "Arial, sans-serif");
        var wide = FontRegistry.MeasureTextWidth("WWWW", 16f, bold: false, italic: false, monospace: false, "Arial, sans-serif");
        Assert.True(narrow > 0f);
        Assert.True(wide > narrow * 1.5f, $"Expected proportional metrics: narrow={narrow}, wide={wide}");
    }

    [Fact]
    public void TrueTypeFont_RasterizesAccentedAndCompoundGlyphsWithAntiAliasing()
    {
        var font = FontRegistry.ResolveFont("Arial, sans-serif", bold: false, italic: false);
        Assert.NotNull(font);

        foreach (var ch in new[] { 'A', 'e', 'é', 'ü', '€', '4' })
        {
            var gid = font!.GetGlyphId(ch);
            Assert.True(gid > 0, $"Expected glyph id > 0 for '{ch}'");

            var glyph = font.RasterizeGlyph(gid, 24f);
            Assert.True(glyph.Width > 0 && glyph.Height > 0, $"Expected non-empty bitmap for '{ch}'");
            Assert.Contains(glyph.Alpha, a => a > 0 && a < 255);
            Assert.Contains(glyph.Alpha, a => a == 255);
        }
    }
}
