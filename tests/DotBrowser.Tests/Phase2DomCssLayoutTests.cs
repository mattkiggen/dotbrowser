using System.Text;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Layout;
using DotBrowser.Core.Rendering;
using Xunit;

namespace DotBrowser.Tests;

public class Phase2DomCssLayoutTests
{
    [Fact]
    public void HtmlParser_EnforcesMaxNodesLimit()
    {
        var sb = new StringBuilder("<div>");
        for (int i = 0; i < 100; i++)
            sb.Append($"<span>{i}</span>");
        sb.Append("</div>");

        var doc = HtmlParser.Parse(sb.ToString(), "about:blank", maxNodes: 25);
        var spans = doc.QuerySelectorAll("span");
        Assert.True(spans.Count <= 25, $"Expected <= 25 spans, got {spans.Count}");
    }

    [Fact]
    public void Css_SupportsCalcGridPositionZIndexShadowsGradientAndGetCssPropertyValue()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body style="margin:0;">
                <div id="g" style="display:grid; grid-template-columns: repeat(2, 1fr); gap: 10px; width: calc(200px + 50%);">
                  <div id="c1" style="height:30px; box-shadow: 2px 4px 6px rgba(0,0,0,0.5); background: linear-gradient(90deg, #ff0000 0%, #0000ff 100%);">A</div>
                  <div id="c2" style="height:30px; position:relative; top:5px; left:10px; z-index:10;">B</div>
                </div>
              </body>
            </html>
            """);

        var styles = StyleResolver.ComputeStyles(doc, [], 400, 600);
        var g = doc.QuerySelector("#g")!;
        var c1 = doc.QuerySelector("#c1")!;
        var c2 = doc.QuerySelector("#c2")!;

        Assert.Equal(CssDisplay.Grid, styles[g].Display);
        Assert.Equal("grid", styles[g].GetCssPropertyValue("display"));
        Assert.NotEmpty(styles[c1].BoxShadows);
        Assert.NotNull(styles[c1].BackgroundGradient);
        Assert.Equal(5f, styles[c2].Top);
        Assert.Equal(10f, styles[c2].Left);
        Assert.Equal("10", styles[c2].GetCssPropertyValue("z-index"));

        var tree = LayoutEngine.ComputeLayout(doc, styles, 400, 600);
        var rg = tree.GetBoundingRect(g);
        var r1 = tree.GetBoundingRect(c1);
        var r2 = tree.GetBoundingRect(c2);

        // calc(200px + 50%) of 400px = 400px
        Assert.Equal(400f, rg.Width, 2f);
        // 2-column grid puts c2 to the right of c1
        Assert.True(r2.X > r1.X + r1.Width * 0.5f);
        // position: relative top:5px shifts c2 down relative to c1
        Assert.True(r2.Y >= r1.Y + 4f);
    }

    [Fact]
    public void Layout_SupportsAbsoluteFixedZIndexHitTestAndFloat()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body style="margin:0;">
                <div id="stage" style="position:relative; width:300px; height:200px;">
                  <div id="low" style="position:absolute; top:10px; left:10px; width:100px; height:100px; z-index:1;"></div>
                  <div id="high" style="position:absolute; top:10px; left:10px; width:100px; height:100px; z-index:5;"></div>
                  <div id="fix" style="position:fixed; top:5px; right:5px; width:40px; height:20px;"></div>
                </div>
                <div style="width:200px;">
                  <div id="fl" style="float:left; width:80px; height:40px;">L</div>
                  <div id="fr" style="float:right; width:80px; height:40px;">R</div>
                  <div id="clr" style="clear:both; height:20px;">C</div>
                </div>
              </body>
            </html>
            """);

        var styles = StyleResolver.ComputeStyles(doc, [], 400, 300);
        var tree = LayoutEngine.ComputeLayout(doc, styles, 400, 300);

        var low = doc.QuerySelector("#low")!;
        var high = doc.QuerySelector("#high")!;
        var fix = doc.QuerySelector("#fix")!;
        var fl = doc.QuerySelector("#fl")!;
        var fr = doc.QuerySelector("#fr")!;
        var clr = doc.QuerySelector("#clr")!;

        Assert.Same(high, tree.HitTest(30, 30));
        var fixRect = tree.GetBoundingRect(fix);
        Assert.Equal(5f, fixRect.Y, 1f);
        Assert.Equal(355f, fixRect.X, 1f);

        var flRect = tree.GetBoundingRect(fl);
        var frRect = tree.GetBoundingRect(fr);
        var clrRect = tree.GetBoundingRect(clr);
        Assert.True(frRect.X > flRect.X);
        Assert.True(clrRect.Y >= flRect.Y + flRect.Height - 1f);
        Assert.NotNull(low);
    }

    [Fact]
    public void ImageDecoder_DecodesPngBmpAndSvg()
    {
        // Round-trip PNG via PngEncoder -> ImageDecoder
        var pixels = new byte[4 * 2 * 4];
        for (int i = 0; i < 4 * 2; i++)
        {
            pixels[i * 4] = 200;
            pixels[i * 4 + 1] = 100;
            pixels[i * 4 + 2] = 50;
            pixels[i * 4 + 3] = 255;
        }
        var png = PngEncoder.Encode(pixels, 4, 2);
        var decodedPng = ImageDecoder.Decode(png, "image/png");
        Assert.NotNull(decodedPng);
        Assert.Equal(4, decodedPng!.Width);
        Assert.Equal(2, decodedPng.Height);
        Assert.Equal(200, decodedPng.RgbaPixels[0]);
        Assert.Equal(100, decodedPng.RgbaPixels[1]);
        Assert.Equal(50, decodedPng.RgbaPixels[2]);

        // 2x2 uncompressed 24-bit BMP (BGR rows padded to 4 bytes)
        var bmp = new byte[54 + 16];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), bmp.Length);
        BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18, 4), 2);
        BitConverter.TryWriteBytes(bmp.AsSpan(22, 4), 2);
        BitConverter.TryWriteBytes(bmp.AsSpan(26, 2), (short)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28, 2), (short)24);
        // Bottom row: red (BGR = 0,0,255)
        bmp[54] = 0; bmp[55] = 0; bmp[56] = 255;
        bmp[57] = 0; bmp[58] = 0; bmp[59] = 255;
        // Top row: blue (BGR = 255,0,0)
        bmp[62] = 255; bmp[63] = 0; bmp[64] = 0;
        bmp[65] = 255; bmp[66] = 0; bmp[67] = 0;
        var decodedBmp = ImageDecoder.Decode(bmp, "image/bmp");
        Assert.NotNull(decodedBmp);
        Assert.Equal(2, decodedBmp!.Width);
        Assert.Equal(2, decodedBmp.Height);
        Assert.Equal(0, decodedBmp.RgbaPixels[0]);
        Assert.Equal(255, decodedBmp.RgbaPixels[2]);

        // Basic SVG
        var svg = Encoding.UTF8.GetBytes("""<svg width="20" height="20"><rect x="0" y="0" width="20" height="20" fill="#00ff00"/><circle cx="10" cy="10" r="4" fill="#ff0000"/></svg>""");
        var decodedSvg = ImageDecoder.Decode(svg, "image/svg+xml");
        Assert.NotNull(decodedSvg);
        Assert.Equal(20, decodedSvg!.Width);
        Assert.Equal(20, decodedSvg.Height);
        // Corner pixel should be green
        Assert.Equal(255, decodedSvg.RgbaPixels[1]);
        // Center pixel should be red
        int center = (10 * 20 + 10) * 4;
        Assert.Equal(255, decodedSvg.RgbaPixels[center]);
    }

    [Fact]
    public void RasterizerAndPdf_EmbedDecodedImagesAndPaintGradientAndLatin1()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body style="margin:0; background:#ffffff;">
                <div style="width:120px; height:40px; background:linear-gradient(90deg, #ff0000 0%, #0000ff 100%); box-shadow: 2px 2px 4px rgba(0,0,0,0.4);"></div>
                <p style="font-size:18px;">Café €10 ± 2°</p>
                <img id="pic" width="16" height="16" src="x.png">
              </body>
            </html>
            """);
        var styles = StyleResolver.ComputeStyles(doc, [], 200, 120);
        var tree = LayoutEngine.ComputeLayout(doc, styles, 200, 120);

        var imgBytes = new byte[16 * 16 * 4];
        for (int i = 0; i < 16 * 16; i++)
        {
            imgBytes[i * 4] = 10;
            imgBytes[i * 4 + 1] = 220;
            imgBytes[i * 4 + 2] = 30;
            imgBytes[i * 4 + 3] = 255;
        }
        var images = new Dictionary<DomElement, RasterImage>
        {
            [doc.QuerySelector("#pic")!] = new RasterImage(imgBytes, 16, 16)
        };

        var rendered = SoftwareRasterizer.Render(tree, 200, 120, images: images);
        // Gradient left side should be redder than right side
        int leftIdx = (10 * 200 + 5) * 4;
        int rightIdx = (10 * 200 + 115) * 4;
        Assert.True(rendered.RgbaPixels[leftIdx] > rendered.RgbaPixels[rightIdx]);
        Assert.True(rendered.RgbaPixels[rightIdx + 2] > rendered.RgbaPixels[leftIdx + 2]);

        var pdf = PdfWriter.RenderPdf(tree, 200, 120, images: images);
        var pdfStr = Encoding.Latin1.GetString(pdf);
        Assert.StartsWith("%PDF-1.4", pdfStr);
        Assert.Contains("/XObject", pdfStr);
        Assert.Contains("/Subtype /Image", pdfStr);
        Assert.Contains("%%EOF", pdfStr.TrimEnd());
    }
}
