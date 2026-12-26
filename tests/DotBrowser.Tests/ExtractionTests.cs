using System.Text.Json;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Extraction;
using Xunit;

namespace DotBrowser.Tests;

public class ExtractionTests
{
    [Fact]
    public void MarkdownConverter_FormatsGfmElementsAndResolvesUrls()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <head><style>body { margin: 0; }</style></head>
              <body>
                <script>ignored();</script>
                <h1>Main Title</h1>
                <p>Hello <strong>bold</strong> and <em>italic</em> with <code>x = 1</code>.</p>
                <p>Visit <a href="/docs/intro">Docs</a> or see <img src="/logo.png" alt="Logo"></p>
                <ul><li>One</li><li>Two</li></ul>
                <blockquote><p>Quoted text</p></blockquote>
                <pre><code>console.log(1);</code></pre>
                <table>
                  <thead><tr><th>Key</th><th>Val</th></tr></thead>
                  <tbody><tr><td>A</td><td>1</td></tr></tbody>
                </table>
                <hr>
              </body>
            </html>
            """);

        var md = MarkdownConverter.Convert(doc, "https://example.com/app/");
        Assert.Contains("# Main Title", md);
        Assert.Contains("**bold**", md);
        Assert.Contains("*italic*", md);
        Assert.Contains("`x = 1`", md);
        Assert.Contains("[Docs](https://example.com/docs/intro)", md);
        Assert.Contains("![Logo](https://example.com/logo.png)", md);
        Assert.Contains("- One", md);
        Assert.Contains("> Quoted text", md);
        Assert.Contains("```", md);
        Assert.Contains("console.log(1);", md);
        Assert.Contains("| Key | Val |", md);
        Assert.Contains("---", md);
        Assert.DoesNotContain("ignored()", md);
        Assert.DoesNotContain("margin: 0", md);
    }

    [Fact]
    public void AccessibilityTree_CapturesRolesNamesAndInteractiveRefs()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body>
                <nav><a href="/home">Home</a></nav>
                <main>
                  <h1>Dashboard</h1>
                  <form>
                    <input type="text" placeholder="Search" aria-label="Search box">
                    <button type="submit">Go</button>
                  </form>
                </main>
              </body>
            </html>
            """);

        var styles = StyleResolver.ComputeStyles(doc, [], 1024, 768);
        var snap = AccessibilityTree.Capture(doc, styles);

        Assert.NotEmpty(snap.ElementRefs);
        Assert.Contains("@e1", snap.TextTree);
        Assert.Contains("Dashboard", snap.TextTree);
        Assert.Contains("Home", snap.TextTree);
        Assert.Contains("Search box", snap.TextTree);
        Assert.Contains("Go", snap.TextTree);

        // Verify valid JSON output
        using var json = JsonDocument.Parse(snap.Json);
        Assert.Equal(JsonValueKind.Object, json.RootElement.ValueKind);

        // Verify refs map back to real DOM elements
        var interactiveTags = snap.ElementRefs.Values.Select(e => e.TagName).ToList();
        Assert.Contains("a", interactiveTags);
        Assert.Contains("input", interactiveTags);
        Assert.Contains("button", interactiveTags);

        var interactiveOnly = AccessibilityTree.Capture(doc, styles, interactiveOnly: true);
        Assert.Equal(snap.ElementRefs.Count, interactiveOnly.ElementRefs.Count);
    }

    [Fact]
    public void StructuredExtractor_ExtractsShorthandAndNestedObjectSpecs()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body>
                <h1>Catalog</h1>
                <a class="hero" href="/featured">Featured</a>
                <ul>
                  <li class="item"><span class="name">Widget</span><a class="url" href="/p/1">Buy 1</a></li>
                  <li class="item"><span class="name">Gadget</span><a class="url" href="/p/2">Buy 2</a></li>
                </ul>
              </body>
            </html>
            """);

        var spec = """
            {
              "title": "h1",
              "heroHref": "a.hero@href",
              "items": {
                "selector": "li.item",
                "all": true,
                "fields": {
                  "name": ".name",
                  "link": "a.url@href"
                }
              }
            }
            """;

        var jsonText = StructuredExtractor.ExtractJson(doc, spec, "https://shop.example/");
        using var parsed = JsonDocument.Parse(jsonText);
        var root = parsed.RootElement;

        Assert.Equal("Catalog", root.GetProperty("title").GetString());
        Assert.Equal("https://shop.example/featured", root.GetProperty("heroHref").GetString());
        var items = root.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal("Widget", items[0].GetProperty("name").GetString());
        Assert.Equal("https://shop.example/p/1", items[0].GetProperty("link").GetString());
        Assert.Equal("Gadget", items[1].GetProperty("name").GetString());
        Assert.Equal("https://shop.example/p/2", items[1].GetProperty("link").GetString());
    }
}
