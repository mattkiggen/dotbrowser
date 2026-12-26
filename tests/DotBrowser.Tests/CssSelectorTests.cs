using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using Xunit;

namespace DotBrowser.Tests;

public class CssSelectorTests
{
    [Fact]
    public void Matches_SupportsCombinators()
    {
        var doc = HtmlParser.Parse("""
            <div class="root">
              <p id="p1" class="lead">One</p>
              <section>
                <p id="p2">Two</p>
              </section>
              <span id="s1">S1</span>
              <span id="s2">S2</span>
            </div>
            """);

        var p1 = doc.QuerySelector("#p1")!;
        var p2 = doc.QuerySelector("#p2")!;
        var s1 = doc.QuerySelector("#s1")!;
        var s2 = doc.QuerySelector("#s2")!;

        Assert.True(CssSelector.Matches(p1, ".root > p.lead"));
        Assert.False(CssSelector.Matches(p2, ".root > p"));
        Assert.True(CssSelector.Matches(p2, ".root p"));
        Assert.True(CssSelector.Matches(s2, "span + span"));
        Assert.False(CssSelector.Matches(s1, "span + span"));
        Assert.True(CssSelector.Matches(s2, "p.lead ~ span"));
        Assert.Equal(2, CssSelector.QuerySelectorAll(doc, ".root > span").Count);
        Assert.Equal(3, CssSelector.QuerySelectorAll(doc, "p, #s2").Count);
    }

    [Fact]
    public void Matches_SupportsAttributeSelectorsAndCaseInsensitiveFlag()
    {
        var doc = HtmlParser.Parse("""
            <div>
              <a id="a1" href="https://Example.COM/docs/start" data-tags="alpha beta gamma" lang="en-US" title="Hello World">link</a>
              <a id="a2" href="http://other.org/page" data-tags="delta" lang="fr">other</a>
            </div>
            """);

        var a1 = doc.QuerySelector("#a1")!;
        Assert.True(CssSelector.Matches(a1, "a[href]"));
        Assert.True(CssSelector.Matches(a1, "a[lang='en-US']"));
        Assert.True(CssSelector.Matches(a1, "a[lang|='en']"));
        Assert.True(CssSelector.Matches(a1, "a[data-tags~='beta']"));
        Assert.False(CssSelector.Matches(a1, "a[data-tags~='bet']"));
        Assert.True(CssSelector.Matches(a1, "a[href^='https://']"));
        Assert.True(CssSelector.Matches(a1, "a[href$='/start']"));
        Assert.True(CssSelector.Matches(a1, "a[href*='example.com' i]"));
        Assert.False(CssSelector.Matches(a1, "a[href*='example.com']"));
        Assert.True(CssSelector.Matches(a1, "a[title*='WORLD' i]"));
    }

    [Fact]
    public void Matches_SupportsStructuralAndLogicalPseudoClasses()
    {
        var doc = HtmlParser.Parse("""
            <ul>
              <li class="item">1</li>
              <li class="item special">2</li>
              <li class="item">3</li>
              <li class="item">4</li>
            </ul>
            <div><span class="only">alone</span></div>
            <input id="chk" type="checkbox" checked>
            <input id="dis" type="text" disabled>
            <p id="empty"></p>
            """);

        Assert.Equal("1", CssSelector.QuerySelector(doc, "li:first-child")!.TextContent);
        Assert.Equal("4", CssSelector.QuerySelector(doc, "li:last-child")!.TextContent);
        Assert.Equal("2", CssSelector.QuerySelector(doc, "li:nth-child(2)")!.TextContent);
        Assert.Equal(2, CssSelector.QuerySelectorAll(doc, "li:nth-child(odd)").Count);
        Assert.Equal(2, CssSelector.QuerySelectorAll(doc, "li:nth-child(even)").Count);
        Assert.Equal(2, CssSelector.QuerySelectorAll(doc, "li:nth-child(2n+1)").Count);
        Assert.Equal(3, CssSelector.QuerySelectorAll(doc, "li:not(.special)").Count);
        Assert.True(CssSelector.Matches(doc.QuerySelector(".only")!, ":only-child"));
        Assert.True(CssSelector.Matches(doc.QuerySelector("#empty")!, "p:empty"));
        Assert.True(CssSelector.Matches(doc.QuerySelector("#chk")!, "input:checked"));
        Assert.True(CssSelector.Matches(doc.QuerySelector("#chk")!, "input:enabled"));
        Assert.True(CssSelector.Matches(doc.QuerySelector("#dis")!, "input:disabled"));
        Assert.True(CssSelector.Matches(doc.DocumentElement!, ":root"));
        Assert.Single(CssSelector.QuerySelectorAll(doc, "li:is(.special)"));
    }

    [Fact]
    public void StyleResolver_AppliesSpecificityCascadeAndImportant()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body>
                <p id="target" class="lead" style="color: #0000ff;">Hello</p>
                <p id="imp" class="warn">Important</p>
              </body>
            </html>
            """);

        var sheet = CssParser.ParseStylesheet("""
            p { color: #ff0000; font-size: 14px; }
            .lead { color: #00ff00; }
            #target { color: #112233; }
            .warn { color: #ff00ff !important; }
            #imp { color: #000000; }
            """);

        var styles = StyleResolver.ComputeStyles(doc, [sheet], 800, 600);
        var target = doc.QuerySelector("#target")!;
        var imp = doc.QuerySelector("#imp")!;

        // Inline style beats #id selector
        Assert.Equal(new RgbaColor(0, 0, 255, 255), styles[target].Color);
        Assert.Equal(14f, styles[target].FontSize);

        // !important beats higher specificity non-important rule
        Assert.Equal(new RgbaColor(255, 0, 255, 255), styles[imp].Color);
    }

    [Fact]
    public void StyleResolver_ResolvesCustomPropertiesWithInheritanceAndFallback()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body>
                <div class="box"><span class="label">Text</span></div>
              </body>
            </html>
            """);

        var sheet = CssParser.ParseStylesheet("""
            :root { --brand: #123456; --pad: 12px; }
            .box { padding-top: var(--pad); color: var(--brand); }
            .label { color: var(--brand); background-color: var(--missing, #abcdef); }
            """);

        var styles = StyleResolver.ComputeStyles(doc, [sheet], 1024, 768);
        var box = doc.QuerySelector(".box")!;
        var label = doc.QuerySelector(".label")!;

        Assert.Equal(new RgbaColor(0x12, 0x34, 0x56, 0xff), styles[box].Color);
        Assert.Equal(new RgbaColor(0x12, 0x34, 0x56, 0xff), styles[label].Color);
        Assert.Equal(new RgbaColor(0xab, 0xcd, 0xef, 0xff), styles[label].BackgroundColor);
    }

    [Fact]
    public void StyleResolver_EvaluatesMediaQueries()
    {
        var doc = HtmlParser.Parse("<html><body><div id='m'>x</div></body></html>");
        var sheet = CssParser.ParseStylesheet("""
            #m { color: #111111; }
            @media screen and (min-width: 800px) {
              #m { color: #222222; }
            }
            @media (max-width: 500px) {
              #m { color: #333333; }
            }
            """);

        var wide = StyleResolver.ComputeStyles(doc, [sheet], 1024, 768);
        var narrow = StyleResolver.ComputeStyles(doc, [sheet], 400, 768);
        var el = doc.QuerySelector("#m")!;

        Assert.Equal(new RgbaColor(0x22, 0x22, 0x22, 0xff), wide[el].Color);
        Assert.Equal(new RgbaColor(0x33, 0x33, 0x33, 0xff), narrow[el].Color);
    }

    [Theory]
    [InlineData("#fff", 255, 255, 255, 255)]
    [InlineData("#f008", 255, 0, 0, 136)]
    [InlineData("#112233", 0x11, 0x22, 0x33, 255)]
    [InlineData("#11223380", 0x11, 0x22, 0x33, 0x80)]
    [InlineData("rgb(10, 20, 30)", 10, 20, 30, 255)]
    [InlineData("rgba(10, 20, 30, 0.5)", 10, 20, 30, 128)]
    [InlineData("transparent", 0, 0, 0, 0)]
    [InlineData("red", 255, 0, 0, 255)]
    [InlineData("blue", 0, 0, 255, 255)]
    [InlineData("hsl(0, 100%, 50%)", 255, 0, 0, 255)]
    public void RgbaColor_TryParse_HandlesAllSupportedFormats(string input, byte r, byte g, byte b, byte a)
    {
        Assert.True(RgbaColor.TryParse(input, out var color));
        Assert.Equal(r, color.R);
        Assert.Equal(g, color.G);
        Assert.Equal(b, color.B);
        Assert.InRange(color.A, Math.Max(0, a - 1), Math.Min(255, a + 1));
    }

    [Fact]
    public void CssParser_ParseInlineStyle_ParsesMultipleDeclarations()
    {
        var decls = CssParser.ParseInlineStyle("display: flex; color: #ff0000 !important; margin: 10px 20px;");
        Assert.True(decls.Count >= 3);
    }
}
