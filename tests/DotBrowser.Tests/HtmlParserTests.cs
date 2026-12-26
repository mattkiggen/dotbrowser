using DotBrowser.Core.Dom;
using Xunit;

namespace DotBrowser.Tests;

public class HtmlParserTests
{
    [Fact]
    public void Parse_CreatesDocumentStructureAutomatically()
    {
        var doc = HtmlParser.Parse("<h1>Hello</h1><p>World</p>");
        Assert.NotNull(doc.DocumentElement);
        Assert.Equal("html", doc.DocumentElement!.TagName);
        Assert.NotNull(doc.Head);
        Assert.NotNull(doc.Body);

        var h1 = doc.QuerySelector("h1");
        var p = doc.QuerySelector("p");
        Assert.NotNull(h1);
        Assert.NotNull(p);
        Assert.Equal("Hello", h1!.TextContent);
        Assert.Equal("World", p!.TextContent);
    }

    [Fact]
    public void Parse_HandlesDoctypeAndComments()
    {
        var doc = HtmlParser.Parse("<!DOCTYPE html><!-- header --><html><body><!-- inside --><div id=\"a\">ok</div></body></html>", "https://example.com/");
        Assert.Equal("https://example.com/", doc.Url);
        Assert.Contains(doc.ChildNodes, n => n.NodeType == DomNodeType.DocumentType);
        Assert.Contains(doc.ChildNodes, n => n.NodeType == DomNodeType.Comment);
        Assert.NotNull(doc.Body);
        Assert.Contains(doc.Body!.ChildNodes, n => n.NodeType == DomNodeType.Comment);
    }

    [Fact]
    public void Parse_DecodesNamedDecimalAndHexEntities()
    {
        var doc = HtmlParser.Parse("<p data-q=\"a&quot;b&amp;c\">&lt;tag&gt; &copy; &#65; &#x42; &nbsp;end</p>");
        var p = doc.QuerySelector("p")!;
        Assert.Equal("a\"b&c", p.GetAttribute("data-q"));
        var text = p.TextContent;
        Assert.Contains("<tag>", text);
        Assert.Contains("\u00A9", text);
        Assert.Contains("A", text);
        Assert.Contains("B", text);
        Assert.Contains("end", text);
    }

    [Fact]
    public void Parse_HandlesVoidElementsWithoutSwallowingSiblings()
    {
        var doc = HtmlParser.Parse("<div><meta charset=\"utf-8\"><br><hr><img src=\"x.png\" alt=\"x\"><input type=\"text\" value=\"hi\"><span>after</span></div>");
        var div = doc.QuerySelector("div")!;
        var span = div.QuerySelector("span");
        Assert.NotNull(span);
        Assert.Equal("after", span!.TextContent);
        var br = div.QuerySelector("br")!;
        Assert.Empty(br.ChildNodes);
        var input = div.QuerySelector("input")!;
        Assert.Equal("hi", input.GetAttribute("value"));
        Assert.Equal("hi", input.Value);
    }

    [Fact]
    public void Parse_HandlesImplicitAutoClosingForParagraphsAndLists()
    {
        var doc = HtmlParser.Parse("<p>First<p>Second<div>Block</div><ul><li>One<li>Two</ul><dl><dt>Term<dd>Def</dl><select><option value=\"1\">One<option value=\"2\">Two</select>");
        Assert.Equal(2, doc.QuerySelectorAll("p").Count);
        Assert.Equal("First", doc.QuerySelectorAll("p")[0].TextContent);
        Assert.Equal("Second", doc.QuerySelectorAll("p")[1].TextContent);
        Assert.NotNull(doc.QuerySelector("div"));

        var items = doc.QuerySelectorAll("li");
        Assert.Equal(2, items.Count);
        Assert.Equal("One", items[0].TextContent);
        Assert.Equal("Two", items[1].TextContent);

        Assert.Equal("Term", doc.QuerySelector("dt")!.TextContent);
        Assert.Equal("Def", doc.QuerySelector("dd")!.TextContent);

        var options = doc.QuerySelectorAll("option");
        Assert.Equal(2, options.Count);
        Assert.Equal("One", options[0].TextContent);
        Assert.Equal("Two", options[1].TextContent);
    }

    [Fact]
    public void Parse_HandlesImplicitAutoClosingForTables()
    {
        var doc = HtmlParser.Parse("<table><tr><th>H1<th>H2<tr><td>C1<td>C2</table>");
        Assert.Equal(2, doc.QuerySelectorAll("tr").Count);
        Assert.Equal(2, doc.QuerySelectorAll("th").Count);
        Assert.Equal(2, doc.QuerySelectorAll("td").Count);
        Assert.Equal("H1", doc.QuerySelectorAll("th")[0].TextContent);
        Assert.Equal("C2", doc.QuerySelectorAll("td")[1].TextContent);
    }

    [Fact]
    public void Parse_HandlesRawtextScriptAndStyle()
    {
        var doc = HtmlParser.Parse("<html><head><style>.a > .b { content: \"<div>\"; }</style></head><body><script>if (a < b && c > d) { var s = \"<p>no</p>\"; }</script><p id=\"real\">yes</p></body></html>");
        var style = doc.QuerySelector("style")!;
        Assert.Contains(".a > .b", style.TextContent);
        Assert.Contains("<div>", style.TextContent);

        var script = doc.QuerySelector("script")!;
        Assert.Contains("a < b && c > d", script.TextContent);
        Assert.Contains("<p>no</p>", script.TextContent);

        var real = doc.QuerySelector("#real")!;
        Assert.Equal("yes", real.TextContent);
    }

    [Fact]
    public void Parse_HandlesRawtextTextareaAndTitle()
    {
        var doc = HtmlParser.Parse("<html><head><title>A &amp; B</title></head><body><textarea><b>raw</b> &lt;ok&gt;</textarea></body></html>");
        Assert.Equal("A & B", doc.Title);
        var ta = doc.QuerySelector("textarea")!;
        Assert.Contains("<b>raw</b>", ta.TextContent);
        Assert.Contains("<ok>", ta.TextContent);
    }

    [Fact]
    public void Parse_HandlesAttributeQuotingStyles()
    {
        var doc = HtmlParser.Parse("<div id=\"d1\" class='c1 c2' data-x=plain disabled></div>");
        var div = doc.QuerySelector("div")!;
        Assert.Equal("d1", div.Id);
        Assert.Equal("c1 c2", div.ClassName);
        Assert.Equal("plain", div.GetAttribute("data-x"));
        Assert.True(div.HasAttribute("disabled"));
        Assert.True(div.Disabled);
    }

    [Fact]
    public void ParseFragment_ParsesMultipleRootNodesWithoutWrappingInHtml()
    {
        var owner = HtmlParser.Parse("<html><body></body></html>");
        var frag = HtmlParser.ParseFragment("<li class=\"a\">One</li><li class=\"b\">Two</li>", owner);
        Assert.Equal(DomNodeType.DocumentFragment, frag.NodeType);
        Assert.Equal(2, frag.ChildNodes.Count);
        var first = Assert.IsType<DomElement>(frag.ChildNodes[0]);
        var second = Assert.IsType<DomElement>(frag.ChildNodes[1]);
        Assert.Equal("li", first.TagName);
        Assert.Equal("One", first.TextContent);
        Assert.Equal("li", second.TagName);
        Assert.Equal("Two", second.TextContent);
    }

    [Fact]
    public void Serializer_RoundTripsOuterAndInnerHtml()
    {
        var doc = HtmlParser.Parse("<div id=\"box\" class=\"card\"><p>Hello &amp; welcome</p><br></div>");
        var div = doc.QuerySelector("#box")!;
        var inner = HtmlSerializer.SerializeInnerHtml(div);
        var outer = HtmlSerializer.SerializeOuterHtml(div);

        Assert.Contains("<p>Hello &amp; welcome</p>", inner);
        Assert.StartsWith("<div", outer);
        Assert.EndsWith("</div>", outer);
        Assert.Contains("id=\"box\"", outer);
    }

    [Fact]
    public void GetVisibleText_SkipsScriptStyleNoscriptTemplateHeadAndHidden()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <head><title>Secret Title</title><style>body { color: red; }</style></head>
              <body>
                <script>var hidden = 1;</script>
                <noscript>No JS</noscript>
                <template><span>Template Text</span></template>
                <div hidden>Hidden Attr</div>
                <h1>Visible Title</h1>
                <p>Hello <b>World</b></p>
              </body>
            </html>
            """);

        var text = HtmlSerializer.GetVisibleText(doc);
        Assert.Contains("Visible Title", text);
        Assert.Contains("Hello World", text);
        Assert.DoesNotContain("Secret Title", text);
        Assert.DoesNotContain("color: red", text);
        Assert.DoesNotContain("var hidden", text);
        Assert.DoesNotContain("No JS", text);
        Assert.DoesNotContain("Template Text", text);
        Assert.DoesNotContain("Hidden Attr", text);
    }
}
