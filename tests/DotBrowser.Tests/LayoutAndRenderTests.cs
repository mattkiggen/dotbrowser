using System.Buffers.Binary;
using System.Text;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Layout;
using DotBrowser.Core.Rendering;
using Xunit;

namespace DotBrowser.Tests;

public class LayoutAndRenderTests
{
    private static LayoutTree BuildLayout(string html, string css = "", int width = 800, int height = 600)
    {
        var doc = HtmlParser.Parse(html);
        var sheets = string.IsNullOrEmpty(css)
            ? Array.Empty<CssStylesheet>()
            : [CssParser.ParseStylesheet(css)];
        var styles = StyleResolver.ComputeStyles(doc, sheets, width, height);
        return LayoutEngine.ComputeLayout(doc, styles, width, height);
    }

    [Fact]
    public void ComputeLayout_StacksBlocksVerticallyAndComputesGeometry()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body style="margin:0;">
                <div id="a" style="width:200px; height:50px;">A</div>
                <div id="b" style="width:200px; height:80px;">B</div>
              </body>
            </html>
            """);
        var styles = StyleResolver.ComputeStyles(doc, [], 800, 600);
        var tree = LayoutEngine.ComputeLayout(doc, styles, 800, 600);

        var rectA = tree.GetBoundingRect(doc.QuerySelector("#a")!);
        var rectB = tree.GetBoundingRect(doc.QuerySelector("#b")!);

        Assert.Equal(200f, rectA.Width, 1f);
        Assert.Equal(50f, rectA.Height, 1f);
        Assert.Equal(200f, rectB.Width, 1f);
        Assert.Equal(80f, rectB.Height, 1f);
        Assert.True(rectB.Y >= rectA.Y + rectA.Height - 0.5f);
        Assert.True(tree.ContentHeight >= 130f);
    }

    [Fact]
    public void ComputeLayout_SupportsFlexRowWithGap()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body style="margin:0;">
                <div style="display:flex; flex-direction:row; gap:20px; width:400px;">
                  <div id="f1" style="width:100px; height:40px;">1</div>
                  <div id="f2" style="width:100px; height:40px;">2</div>
                </div>
              </body>
            </html>
            """);
        var styles = StyleResolver.ComputeStyles(doc, [], 800, 600);
        var tree = LayoutEngine.ComputeLayout(doc, styles, 800, 600);

        var r1 = tree.GetBoundingRect(doc.QuerySelector("#f1")!);
        var r2 = tree.GetBoundingRect(doc.QuerySelector("#f2")!);

        Assert.Equal(r1.Y, r2.Y, 1f);
        Assert.True(r2.X >= r1.X + r1.Width + 19f);
    }

    [Fact]
    public void ComputeLayout_SupportsTableRowsAndCells()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body style="margin:0;">
                <table>
                  <tr><td id="c1">Alpha</td><td id="c2">Beta</td></tr>
                  <tr><td id="c3">Gamma</td><td id="c4">Delta</td></tr>
                </table>
              </body>
            </html>
            """);
        var styles = StyleResolver.ComputeStyles(doc, [], 800, 600);
        var tree = LayoutEngine.ComputeLayout(doc, styles, 800, 600);

        var c1 = tree.GetBoundingRect(doc.QuerySelector("#c1")!);
        var c2 = tree.GetBoundingRect(doc.QuerySelector("#c2")!);
        var c3 = tree.GetBoundingRect(doc.QuerySelector("#c3")!);

        Assert.True(c2.X > c1.X);
        Assert.Equal(c1.Y, c2.Y, 2f);
        Assert.True(c3.Y > c1.Y);
    }

    [Fact]
    public void HitTest_ReturnsDeepestElementAtPoint()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body style="margin:0;">
                <div id="outer" style="width:300px; height:200px; padding:10px;">
                  <button id="btn" style="width:120px; height:40px;">Click</button>
                </div>
              </body>
            </html>
            """);
        var styles = StyleResolver.ComputeStyles(doc, [], 800, 600);
        var tree = LayoutEngine.ComputeLayout(doc, styles, 800, 600);

        var btn = doc.QuerySelector("#btn")!;
        var btnRect = tree.GetBoundingRect(btn);
        var hit = tree.HitTest(btnRect.X + 5, btnRect.Y + 5);
        Assert.Same(btn, hit);

        var outer = doc.QuerySelector("#outer")!;
        var outerRect = tree.GetBoundingRect(outer);
        var outerHit = tree.HitTest(outerRect.X + 250, outerRect.Y + 150);
        Assert.Same(outer, outerHit);
    }

    [Fact]
    public void RenderAndEncodePng_ProducesValidPngWithExpectedPixelColors()
    {
        var tree = BuildLayout("""
            <html>
              <body style="margin:0; background:#ffffff;">
                <div id="box" style="width:100px; height:60px; background:#ff0000;"></div>
              </body>
            </html>
            """, width: 200, height: 120);

        var image = SoftwareRasterizer.Render(tree, 200, 120);
        Assert.Equal(200, image.Width);
        Assert.Equal(120, image.Height);
        Assert.Equal(200 * 120 * 4, image.RgbaPixels.Length);

        // Pixel inside red box
        int redIdx = (10 * 200 + 10) * 4;
        Assert.Equal(255, image.RgbaPixels[redIdx]);
        Assert.Equal(0, image.RgbaPixels[redIdx + 1]);
        Assert.Equal(0, image.RgbaPixels[redIdx + 2]);

        // Pixel in white background outside box
        int whiteIdx = (100 * 200 + 150) * 4;
        Assert.Equal(255, image.RgbaPixels[whiteIdx]);
        Assert.Equal(255, image.RgbaPixels[whiteIdx + 1]);
        Assert.Equal(255, image.RgbaPixels[whiteIdx + 2]);

        var png = PngEncoder.Encode(image.RgbaPixels, image.Width, image.Height);
        byte[] expectedSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Assert.Equal(expectedSignature, png.Take(8).ToArray());

        // IHDR chunk at byte 8: length=13, type="IHDR", width, height
        Assert.Equal(13u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(8, 4)));
        Assert.Equal("IHDR", Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(200u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(120u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4)));
        Assert.Contains("IEND", Encoding.ASCII.GetString(png, Math.Max(0, png.Length - 20), Math.Min(20, png.Length)));
    }

    [Fact]
    public void RenderPdf_ProducesValidPdf14WithXrefEofAndSelectableText()
    {
        var tree = BuildLayout("""
            <html>
              <body>
                <h1>Quarterly Report</h1>
                <p>Revenue grew significantly.</p>
              </body>
            </html>
            """, width: 800, height: 600);

        var pdfBytes = PdfWriter.RenderPdf(tree, 800, 600);
        Assert.NotEmpty(pdfBytes);

        var pdf = Encoding.Latin1.GetString(pdfBytes);
        Assert.StartsWith("%PDF-1.4", pdf);
        Assert.Contains("xref", pdf);
        Assert.Contains("trailer", pdf);
        Assert.Contains("%%EOF", pdf.TrimEnd());
        Assert.Contains("Quarterly Report", pdf);
        Assert.Contains("Revenue grew significantly.", pdf);
    }
}
