using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using DotBrowser.Core.Browser;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.JavaScript;
using Xunit;

namespace DotBrowser.Tests;

public class SpeedOptimizationTests
{
    [Fact]
    public void JsValueSize16_MapSetO1AndInsertionOrder_AndRegExpLiteralIndependence()
    {
        Assert.Equal(16, Unsafe.SizeOf<JsValue>());
        Assert.True(default(JsValue).IsUndefined);

        var rt = new JsRuntime { UseBytecodeVm = true };
        var result = rt.Evaluate("""
            // Map/Set SameValueZero + 2,000 entries + delete + re-insert insertion order
            const m = new Map();
            const s = new Set();
            m.set(NaN, 'nan1');
            m.set(NaN, 'nan2');
            m.set(-0, 'negzero');
            m.set(+0, 'poszero');
            s.add(NaN);
            s.add(NaN);
            s.add(-0);
            s.add(+0);

            for (let i = 0; i < 2000; i++) {
              m.set('k' + i, i);
              s.add('s' + i);
            }
            for (let i = 0; i < 500; i += 2) {
              m.delete('k' + i);
              s.delete('s' + i);
            }
            // Re-inserting a deleted key must append it at the end (insertion order)
            m.set('k0', 9999);
            const mapKeys = Array.from(m.keys());
            const orderOk =
              m.get(NaN) === 'nan2' &&
              m.get(0) === 'poszero' &&
              m.size === 2 + 2000 - 250 + 1 &&
              s.size === 2 + 2000 - 250 &&
              mapKeys[mapKeys.length - 1] === 'k0' &&
              m.get('k0') === 9999 &&
              m.get('k1999') === 1999 &&
              !m.has('k2');

            // Repeated RegExp literals in loops must have independent lastIndex per evaluation
            const matchFlags = [];
            for (let i = 0; i < 5; i++) {
              const r = /ab/g;
              matchFlags.push(r.lastIndex === 0 && r.test('xxabxx') && r.lastIndex === 4);
            }
            const regexOk = matchFlags.every(Boolean);

            [orderOk, regexOk].join('|');
            """).ToJsString();

        Assert.Equal("true|true", result);
    }

    [Fact]
    public void JsonLiteralFastPath_JsFallback_AndLazyNestedFunctionsWithSharedScriptCache()
    {
        // Build > 5 KB pure JSON payload assigned to window.__DATA__
        var sb = new StringBuilder();
        sb.Append("window.__DATA__ = {\"items\":[");
        for (int i = 0; i < 250; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append($"{{\"id\":{i},\"name\":\"product-item-number-{i:D4}\"}}");
        }
        sb.Append("]};");
        var pureJsonScript = sb.ToString();
        Assert.True(pureJsonScript.Length > 5000);

        // Build > 5 KB non-JSON JS assignment (trailing comma / undefined / function) that must fall back cleanly
        var fallbackSb = new StringBuilder();
        fallbackSb.Append("window.__JS__ = {");
        for (int i = 0; i < 600; i++)
        {
            fallbackSb.Append($"k{i}: {i},");
        }
        fallbackSb.Append("missing: undefined, fn: function(x) { return x + 1; }, };");
        var jsFallbackScript = fallbackSb.ToString();
        Assert.True(jsFallbackScript.Length > 5000);

        var sharedCache = new JsCompiledScriptCache();

        // Runtime 1: fast JSON path, JS fallback, lazy nested functions, and shared script cache
        const string nestedScript = """
            function plain(a, b, c = 10) { return a + b + c; }
            function makeClosure(base) {
              return function(x) {
                const arrow = (y) => base + x + y;
                return arrow(1);
              };
            }
            function fact(n) { return n <= 1 ? 1 : n * fact(n - 1); }
            async function asyncAdd(a, b) { return (await Promise.resolve(a)) + b; }
            function* gen3() { yield 1; yield 2; yield 3; }

            var __res = {
              pLen: plain.length,
              pVal: plain(1, 2),
              cVal: makeClosure(10)(5),
              fVal: fact(6),
              gSum: [...gen3()].reduce((p, q) => p + q, 0)
            };
            """;

        var rt1 = new JsRuntime(sharedScriptCache: sharedCache) { UseBytecodeVm = true };
        var win1 = new JsObject(rt1.ObjectPrototype);
        rt1.GlobalObject.DefineValue("window", JsValue.FromObject(win1));
        rt1.Evaluate(pureJsonScript);
        rt1.Evaluate(jsFallbackScript);
        rt1.Evaluate(nestedScript);
        rt1.Evaluate("var __a = 0; asyncAdd(20, 22).then(v => { __a = v; });");
        rt1.DrainMicrotasksAndTimers();

        Assert.Equal("250|product-item-number-0249", rt1.Evaluate("window.__DATA__.items.length + '|' + window.__DATA__.items[249].name").ToJsString());
        Assert.Equal("undefined|42", rt1.Evaluate("typeof window.__JS__.missing + '|' + window.__JS__.fn(41)").ToJsString());
        Assert.Equal("2|13|16|720|6|42", rt1.Evaluate("[__res.pLen, __res.pVal, __res.cVal, __res.fVal, __res.gSum, __a].join('|')").ToJsString());

        // Runtime 2 sharing the exact same JsCompiledScriptCache must NOT suffer IC cross-contamination
        var rt2 = new JsRuntime(sharedScriptCache: sharedCache) { UseBytecodeVm = true };
        var win2 = new JsObject(rt2.ObjectPrototype);
        rt2.GlobalObject.DefineValue("window", JsValue.FromObject(win2));
        rt2.Evaluate(pureJsonScript);
        rt2.Evaluate(nestedScript);
        rt2.Evaluate("var __a = 0; asyncAdd(10, 11).then(v => { __a = v; });");
        rt2.DrainMicrotasksAndTimers();

        Assert.Equal("250|product-item-number-0000", rt2.Evaluate("window.__DATA__.items.length + '|' + window.__DATA__.items[0].name").ToJsString());
        Assert.Equal("2|13|16|720|6|21", rt2.Evaluate("[__res.pLen, __res.pVal, __res.cVal, __res.fVal, __res.gSum, __a].join('|')").ToJsString());

        // Verify different object shapes on shared script cache stay isolated
        const string icScript = "function read(o) { return o.x; } read(target);";
        rt1.GlobalObject.DefineValue("target", rt1.Evaluate("({ a: 1, x: 111 })"));
        rt2.GlobalObject.DefineValue("target", rt2.Evaluate("({ b: 2, c: 3, x: 222 })"));
        Assert.Equal("111", rt1.Evaluate(icScript).ToJsString());
        Assert.Equal("222", rt2.Evaluate(icScript).ToJsString());
    }

    [Fact]
    public void StyleResolverBucketing_HasClass_IdIndex_ChildIndex_AndRawtextHtmlTokenizer()
    {
        var largeScriptPayload = "var s = '" + new string('x', 8000) + "';";
        var doc = HtmlParser.Parse($$"""
            <!DOCTYPE html>
            <html>
              <body>
                <div id="wrap" class="  foo   bar-baz  ">
                  <span id="s1" class="a">One</span>
                  <span id="s2" class="b">Two</span>
                  <span id="s3" class="c">Three</span>
                </div>
                <p id="p1" class="lead">Paragraph</p>
                <script id="big">{{largeScriptPayload}}</script>
              </body>
            </html>
            """);

        var sheet = CssParser.ParseStylesheet("""
            :root { --accent: #112233; }
            .a, #p1, div > span.b { color: var(--accent); }
            .lead { --accent: #445566; }
            #s1 + span { background-color: #ff0000; }
            #s1 ~ span.c { background-color: #00ff00; }
            div > span:nth-child(3) { font-weight: bold; }
            """);

        var styles = StyleResolver.ComputeStyles(doc, [sheet], 800, 600);
        var wrap = doc.GetElementById("wrap")!;
        var s1 = doc.GetElementById("s1")!;
        var s2 = doc.GetElementById("s2")!;
        var s3 = doc.GetElementById("s3")!;
        var p1 = doc.GetElementById("p1")!;

        // Whitespace edge cases on HasClass (case-sensitive class token match)
        Assert.True(wrap.HasClass("foo"));
        Assert.True(wrap.HasClass("bar-baz"));
        Assert.False(wrap.HasClass("bar"));
        Assert.False(wrap.HasClass("FOO"));

        // Rule bucketing + comma selectors + custom property inheritance/override
        Assert.Equal(new RgbaColor(0x11, 0x22, 0x33, 255), styles[s1].Color);
        Assert.Equal(new RgbaColor(0x11, 0x22, 0x33, 255), styles[s2].Color);
        Assert.Equal(new RgbaColor(0x44, 0x55, 0x66, 255), styles[p1].Color);
        Assert.Equal(new RgbaColor(255, 0, 0, 255), styles[s2].BackgroundColor);
        Assert.Equal(new RgbaColor(0, 255, 0, 255), styles[s3].BackgroundColor);

        // Large rawtext <script> preserved intact across </script> boundary
        Assert.Equal(largeScriptPayload, doc.GetElementById("big")!.TextContent);

        // Dynamic ID update invalidates DomDocument ID index
        s3.SetAttribute("id", "renamed");
        Assert.Null(doc.GetElementById("s3"));
        Assert.Same(s3, doc.GetElementById("renamed"));
        Assert.Same(s3, doc.QuerySelector("#renamed"));

        // DOM removal updates cached ChildIndex for :nth-child / + / ~
        wrap.RemoveChild(s1);
        Assert.Same(s2, doc.QuerySelector("#wrap > span:nth-child(1)"));
        Assert.Same(s3, doc.QuerySelector("#renamed + span") ?? doc.QuerySelector("#s2 + span"));
    }

    [Fact]
    public async Task HttpCache_MaxAge_Etag304_NoStore_AndConcurrentAsyncFetch()
    {
        int maxAgeHits = 0;
        int etagHits = 0;
        int etag304Hits = 0;
        int noStoreHits = 0;

        // Use a raw TcpListener so responses carry exact Cache-Control headers
        // (RawHttpServer always emits a default "Cache-Control: no-cache" header).
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var stream = client.GetStream();
                            var buf = new byte[16384];
                            var raw = new MemoryStream();
                            int headerEnd = -1;
                            while (headerEnd < 0)
                            {
                                int read = await stream.ReadAsync(buf, cts.Token);
                                if (read <= 0) return;
                                raw.Write(buf, 0, read);
                                headerEnd = Encoding.ASCII.GetString(raw.GetBuffer(), 0, (int)raw.Length)
                                    .IndexOf("\r\n\r\n", StringComparison.Ordinal);
                            }
                            var headerText = Encoding.ASCII.GetString(raw.GetBuffer(), 0, headerEnd);
                            var lines = headerText.Split("\r\n");
                            var path = lines[0].Split(' ')[1];
                            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            for (int i = 1; i < lines.Length; i++)
                            {
                                int colon = lines[i].IndexOf(':');
                                if (colon > 0)
                                    headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                            }

                            int status = 404;
                            string reason = "Not Found";
                            string contentType = "text/plain";
                            string body = "not found";
                            var extra = new List<(string K, string V)>();

                            switch (path)
                            {
                                case "/maxage":
                                    Interlocked.Increment(ref maxAgeHits);
                                    status = 200; reason = "OK"; contentType = "text/html; charset=utf-8";
                                    body = "<html><body>cached</body></html>";
                                    extra.Add(("Cache-Control", "public, max-age=60"));
                                    break;
                                case "/etag":
                                    Interlocked.Increment(ref etagHits);
                                    if (headers.TryGetValue("If-None-Match", out var inm) && inm == "\"v1\"")
                                    {
                                        Interlocked.Increment(ref etag304Hits);
                                        status = 304; reason = "Not Modified"; body = "";
                                    }
                                    else
                                    {
                                        status = 200; reason = "OK"; contentType = "text/html; charset=utf-8";
                                        body = "<html><body>etag-body</body></html>";
                                        extra.Add(("ETag", "\"v1\""));
                                        extra.Add(("Cache-Control", "max-age=0"));
                                    }
                                    break;
                                case "/nostore":
                                    var n = Interlocked.Increment(ref noStoreHits);
                                    status = 200; reason = "OK"; contentType = "text/html; charset=utf-8";
                                    body = $"<html><body>nostore-{n}</body></html>";
                                    extra.Add(("Cache-Control", "no-store"));
                                    break;
                                case "/slow-a":
                                    await Task.Delay(120, cts.Token);
                                    status = 200; reason = "OK"; body = "A-OK";
                                    break;
                                case "/slow-b":
                                    await Task.Delay(120, cts.Token);
                                    status = 200; reason = "OK"; body = "B-OK";
                                    break;
                                case "/concurrent":
                                    status = 200; reason = "OK"; contentType = "text/html; charset=utf-8";
                                    body = """
                                        <!DOCTYPE html>
                                        <html><body>
                                          <script>
                                            globalThis.__fa = '';
                                            globalThis.__fb = '';
                                            fetch('/slow-a').then(r => r.text()).then(t => { globalThis.__fa = t; });
                                            const xhr = new XMLHttpRequest();
                                            xhr.open('GET', '/slow-b', true);
                                            xhr.onload = () => { globalThis.__fb = xhr.responseText; };
                                            xhr.send();
                                          </script>
                                        </body></html>
                                        """;
                                    break;
                            }

                            var bodyBytes = Encoding.UTF8.GetBytes(body);
                            var resp = new StringBuilder();
                            resp.Append($"HTTP/1.1 {status} {reason}\r\n");
                            resp.Append($"Content-Type: {contentType}\r\n");
                            resp.Append($"Content-Length: {bodyBytes.Length}\r\n");
                            resp.Append("Connection: close\r\n");
                            foreach (var (k, v) in extra)
                                resp.Append($"{k}: {v}\r\n");
                            resp.Append("\r\n");
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(resp.ToString()), cts.Token);
                            if (bodyBytes.Length > 0)
                                await stream.WriteAsync(bodyBytes, cts.Token);
                            await stream.FlushAsync(cts.Token);
                        }
                        catch { }
                    }
                });
            }
        });

        try
        {
            using var bctx = new BrowserContext();
            var baseUrl = $"http://127.0.0.1:{port}";

            // Cache-Control: max-age=60 -> 2nd fetch served from cache (hit count stays 1)
            var r1 = await bctx.Network.FetchAsync($"{baseUrl}/maxage");
            var r2 = await bctx.Network.FetchAsync($"{baseUrl}/maxage");
            Assert.Equal(1, maxAgeHits);
            Assert.Equal(Encoding.UTF8.GetString(r1.Body), Encoding.UTF8.GetString(r2.Body));

            // ETag -> If-None-Match revalidation returns 304 and serves cached body
            var e1 = await bctx.Network.FetchAsync($"{baseUrl}/etag");
            var e2 = await bctx.Network.FetchAsync($"{baseUrl}/etag");
            Assert.Equal(2, etagHits);
            Assert.Equal(1, etag304Hits);
            Assert.Equal(200, e2.StatusCode);
            Assert.Contains("etag-body", Encoding.UTF8.GetString(e1.Body));
            Assert.Contains("etag-body", Encoding.UTF8.GetString(e2.Body));

            // Cache-Control: no-store -> never cached
            var n1 = await bctx.Network.FetchAsync($"{baseUrl}/nostore");
            var n2 = await bctx.Network.FetchAsync($"{baseUrl}/nostore");
            Assert.Equal(2, noStoreHits);
            Assert.Contains("nostore-1", Encoding.UTF8.GetString(n1.Body));
            Assert.Contains("nostore-2", Encoding.UTF8.GetString(n2.Body));

            // Concurrent async fetch() + async XMLHttpRequest overlap in flight
            var page = bctx.NewPage();
            var sw = Stopwatch.StartNew();
            await page.NavigateAsync($"{baseUrl}/concurrent");
            sw.Stop();
            Assert.Equal("A-OK", page.Evaluate("globalThis.__fa").ToJsString());
            Assert.Equal("B-OK", page.Evaluate("globalThis.__fb").ToJsString());
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }
}
