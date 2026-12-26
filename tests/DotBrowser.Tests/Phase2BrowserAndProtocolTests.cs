using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DotBrowser.Core.Browser;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Extraction;
using DotBrowser.Core.Network;
using DotBrowser.Protocols.Cdp;
using DotBrowser.Protocols.Mcp;
using Xunit;

namespace DotBrowser.Tests;

public class Phase2BrowserAndProtocolTests
{
    private static async Task<JsonDocument> SendCdpAsync(
        ClientWebSocket ws,
        int id,
        string method,
        string? paramsJson = null,
        string? sessionId = null,
        List<JsonDocument>? collectedEvents = null)
    {
        var sb = new StringBuilder();
        sb.Append('{');
        sb.Append($"\"id\":{id},\"method\":\"{method}\"");
        if (sessionId is not null)
            sb.Append($",\"sessionId\":\"{sessionId}\"");
        if (paramsJson is not null)
            sb.Append($",\"params\":{paramsJson}");
        sb.Append('}');

        await ws.SendAsync(Encoding.UTF8.GetBytes(sb.ToString()), WebSocketMessageType.Text, true, CancellationToken.None);
        return await WaitForCdpResponseAsync(ws, id, collectedEvents);
    }

    private static async Task<JsonDocument> WaitForCdpResponseAsync(
        ClientWebSocket ws,
        int id,
        List<JsonDocument>? collectedEvents = null)
    {
        var buffer = new byte[65536];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var doc = JsonDocument.Parse(Encoding.UTF8.GetString(ms.ToArray()));
            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.GetInt32() == id)
                return doc;

            if (collectedEvents is not null)
                collectedEvents.Add(doc);
            else
                doc.Dispose();
        }
    }

    private static async Task<JsonDocument> WaitForCdpEventAsync(
        ClientWebSocket ws,
        string eventMethod,
        List<JsonDocument> collectedEvents)
    {
        for (int i = 0; i < collectedEvents.Count; i++)
        {
            var ev = collectedEvents[i];
            if (ev.RootElement.TryGetProperty("method", out var m) && m.GetString() == eventMethod)
            {
                collectedEvents.RemoveAt(i);
                return ev;
            }
        }

        var buffer = new byte[65536];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var doc = JsonDocument.Parse(Encoding.UTF8.GetString(ms.ToArray()));
            if (doc.RootElement.TryGetProperty("method", out var m) && m.GetString() == eventMethod)
                return doc;
            collectedEvents.Add(doc);
        }
    }

    [Fact]
    public void ReadabilityMarkdown_AndAccessibilityDiff_WorkCleanly()
    {
        var doc = HtmlParser.Parse("""
            <html>
              <body>
                <nav><a href="/a">Home</a><a href="/b">About</a></nav>
                <main>
                  <h1>Article Title</h1>
                  <p>This is the primary readable body content with plenty of real words for readability extraction.</p>
                </main>
                <footer>Copyright 2026 Boilerplate Footer</footer>
              </body>
            </html>
            """);

        var fullMd = MarkdownConverter.Convert(doc, "https://example.com/", mainContentOnly: false);
        var mainMd = MarkdownConverter.Convert(doc, "https://example.com/", mainContentOnly: true);

        Assert.Contains("Boilerplate Footer", fullMd);
        Assert.Contains("Article Title", mainMd);
        Assert.Contains("primary readable body content", mainMd);
        Assert.DoesNotContain("Boilerplate Footer", mainMd);
        Assert.DoesNotContain("[Home]", mainMd);

        var snap1 = AccessibilityTree.Capture(HtmlParser.Parse("<html><body><button>Save</button></body></html>"));
        var snap2 = AccessibilityTree.Capture(HtmlParser.Parse("<html><body><button>Save</button><button>Cancel</button></body></html>"));
        var diff = AccessibilityTree.Diff(snap1, snap2);
        Assert.Contains("Cancel", diff);
    }

    [Fact]
    public void StorageState_RoundTripsCookiesAndPerOriginLocalStorage()
    {
        using var ctx1 = new BrowserContext();
        ctx1.Cookies.SetCookie(new BrowserCookie("session", "xyz", "example.com", "/"));
        var originBucket = ctx1.GetStorageBucket("https://example.com", isSession: false);
        originBucket["theme"] = "dark";

        var json = ctx1.ExportStorageStateJson();
        using var parsed = JsonDocument.Parse(json);
        Assert.True(parsed.RootElement.TryGetProperty("cookies", out _));
        Assert.True(parsed.RootElement.TryGetProperty("origins", out _));

        using var ctx2 = new BrowserContext();
        ctx2.ImportStorageStateJson(json);
        Assert.Equal("dark", ctx2.GetStorageBucket("https://example.com", isSession: false)["theme"]);
        Assert.Contains(ctx2.Cookies.GetAllCookies(), c => c.Name == "session" && c.Value == "xyz");
    }

    [Fact]
    public async Task SecurityOptions_BlockPrivateIpsFileUrlsAndResourceTypes()
    {
        using var ctx = new BrowserContext(new BrowserOptions
        {
            AllowFileUrls = false,
            BlockPrivateIps = true,
            BlockedResourceTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "stylesheet" }
        });

        await Assert.ThrowsAnyAsync<Exception>(() => ctx.Network.FetchAsync("http://127.0.0.1:1/"));
        await Assert.ThrowsAnyAsync<Exception>(() => ctx.Network.FetchAsync("http://169.254.169.254/latest/meta-data/"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ctx.Network.FetchAsync("file:///etc/hosts"));
        Assert.True(ctx.Network.IsResourceTypeBlocked("stylesheet"));
        Assert.False(ctx.Network.IsResourceTypeBlocked("document"));
    }

    [Fact]
    public async Task BrowserPage_SupportsHoverScrollWaitForSelectorAndDiff()
    {
        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        await page.SetContentAsync("""
            <html>
              <body>
                <button id="hov" onmouseover="window.__hovered = true;">Hover Me</button>
                <div id="tall" style="height:2000px;">Tall</div>
                <script>
                  setTimeout(() => {
                    const p = document.createElement('p');
                    p.id = 'late';
                    p.textContent = 'Arrived';
                    document.body.appendChild(p);
                  }, 20);
                </script>
              </body>
            </html>
            """);

        await page.HoverAsync("#hov");
        Assert.Equal("true", page.Evaluate("String(window.__hovered === true)").ToJsString());

        await page.ScrollAsync(0, 250);
        Assert.True(page.ScrollY >= 200f);

        var late = await page.WaitForSelectorAsync("#late", TimeSpan.FromSeconds(2));
        Assert.NotNull(late);
        Assert.Equal("Arrived", late!.TextContent);

        var diff = page.GetAccessibilitySnapshotDiff();
        Assert.NotEmpty(diff);
    }

    [Fact]
    public async Task CdpServer_SupportsRemoteObjectsDomResolveContextIsolationAndFetchIntercept()
    {
        await using var server = new CdpServer(host: "127.0.0.1", port: 0);
        await server.StartAsync();

        using var http = new HttpClient { BaseAddress = new Uri($"http://{server.Host}:{server.Port}") };
        using var versionDoc = JsonDocument.Parse(await http.GetStringAsync("/json/version"));
        var wsUrl = versionDoc.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!;

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(wsUrl), CancellationToken.None);
        var events = new List<JsonDocument>();

        try
        {
            // Isolated BrowserContext
            using var createCtxResp = await SendCdpAsync(ws, 1, "Target.createBrowserContext", "{}", collectedEvents: events);
            var ctxId = createCtxResp.RootElement.GetProperty("result").GetProperty("browserContextId").GetString()!;
            Assert.False(string.IsNullOrEmpty(ctxId));

            using var createTargetResp = await SendCdpAsync(ws, 2, "Target.createTarget", $"{{\"url\":\"about:blank\",\"browserContextId\":\"{ctxId}\"}}", collectedEvents: events);
            var targetId = createTargetResp.RootElement.GetProperty("result").GetProperty("targetId").GetString()!;

            using var attachResp = await SendCdpAsync(ws, 3, "Target.attachToTarget", $"{{\"targetId\":\"{targetId}\",\"flatten\":true}}", collectedEvents: events);
            var sid = attachResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;

            // Runtime.enable emits executionContextCreated
            using var rtEnable = await SendCdpAsync(ws, 4, "Runtime.enable", "{}", sid, events);
            using var ctxEv = await WaitForCdpEventAsync(ws, "Runtime.executionContextCreated", events);
            Assert.Equal("Runtime.executionContextCreated", ctxEv.RootElement.GetProperty("method").GetString());

            // Fetch interception fulfills synthetic URL
            using var fetchEnable = await SendCdpAsync(ws, 5, "Fetch.enable", "{\"patterns\":[{\"urlPattern\":\"*intercepted.test*\"}]}", sid, events);
            var navBytes = Encoding.UTF8.GetBytes("{\"id\":6,\"sessionId\":\"" + sid + "\",\"method\":\"Page.navigate\",\"params\":{\"url\":\"http://intercepted.test/hello\"}}");
            await ws.SendAsync(navBytes, WebSocketMessageType.Text, true, CancellationToken.None);

            using var pausedEv = await WaitForCdpEventAsync(ws, "Fetch.requestPaused", events);
            var requestId = pausedEv.RootElement.GetProperty("params").GetProperty("requestId").GetString()!;
            var bodyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("<html><body><h1 id='msg'>Intercepted!</h1></body></html>"));
            using var fulfillResp = await SendCdpAsync(ws, 7, "Fetch.fulfillRequest", $"{{\"requestId\":\"{requestId}\",\"responseCode\":200,\"responseHeaders\":[{{\"name\":\"Content-Type\",\"value\":\"text/html\"}}],\"body\":\"{bodyB64}\"}}", sid, events);
            using var navResp = await WaitForCdpResponseAsync(ws, 6, events);

            // Runtime RemoteObject handle table + getProperties + callFunctionOn + releaseObject
            using var evalObj = await SendCdpAsync(ws, 8, "Runtime.evaluate", "{\"expression\":\"({ x: 10, y: 32 })\",\"returnByValue\":false}", sid, events);
            var objectId = evalObj.RootElement.GetProperty("result").GetProperty("result").GetProperty("objectId").GetString()!;
            Assert.False(string.IsNullOrEmpty(objectId));

            using var propsResp = await SendCdpAsync(ws, 9, "Runtime.getProperties", $"{{\"objectId\":\"{objectId}\"}}", sid, events);
            var propNames = propsResp.RootElement.GetProperty("result").GetProperty("result")
                .EnumerateArray().Select(p => p.GetProperty("name").GetString()).ToList();
            Assert.Contains("x", propNames);
            Assert.Contains("y", propNames);

            using var callResp = await SendCdpAsync(ws, 10, "Runtime.callFunctionOn", $"{{\"objectId\":\"{objectId}\",\"functionDeclaration\":\"function() {{ return this.x + this.y; }}\",\"returnByValue\":true}}", sid, events);
            Assert.Equal(42, callResp.RootElement.GetProperty("result").GetProperty("result").GetProperty("value").GetInt32());

            using var relResp = await SendCdpAsync(ws, 11, "Runtime.releaseObject", $"{{\"objectId\":\"{objectId}\"}}", sid, events);

            // DOM.getDocument + querySelector + describeNode + resolveNode
            using var docResp = await SendCdpAsync(ws, 12, "DOM.getDocument", "{}", sid, events);
            int rootId = docResp.RootElement.GetProperty("result").GetProperty("root").GetProperty("nodeId").GetInt32();
            using var qsResp = await SendCdpAsync(ws, 13, "DOM.querySelector", $"{{\"nodeId\":{rootId},\"selector\":\"#msg\"}}", sid, events);
            int nodeId = qsResp.RootElement.GetProperty("result").GetProperty("nodeId").GetInt32();
            Assert.True(nodeId > 0);

            using var descResp = await SendCdpAsync(ws, 14, "DOM.describeNode", $"{{\"nodeId\":{nodeId}}}", sid, events);
            Assert.Equal("H1", descResp.RootElement.GetProperty("result").GetProperty("node").GetProperty("nodeName").GetString());

            using var resolveResp = await SendCdpAsync(ws, 15, "DOM.resolveNode", $"{{\"nodeId\":{nodeId}}}", sid, events);
            var domObjId = resolveResp.RootElement.GetProperty("result").GetProperty("object").GetProperty("objectId").GetString()!;
            Assert.False(string.IsNullOrEmpty(domObjId));

            using var disposeResp = await SendCdpAsync(ws, 16, "Target.disposeBrowserContext", $"{{\"browserContextId\":\"{ctxId}\"}}", collectedEvents: events);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
        finally
        {
            foreach (var ev in events)
                ev.Dispose();
        }
    }

    [Fact]
    public async Task McpServer_Exposes25ToolsSupportsMainOnlyDiffAndHttpMode()
    {
        var html = "<html><body><nav>Menu</nav><main><h1>MCP2</h1><p>Main article text.</p></main><footer>Foot</footer></body></html>";
        var dataUrl = "data:text/html," + Uri.EscapeDataString(html);

        var requests = string.Join("\n", [
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"browser_navigate\",\"arguments\":{\"url\":\"" + dataUrl + "\"}}}",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"browser_markdown","arguments":{"mainOnly":true}}}""",
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"browser_snapshot","arguments":{"diff":true}}}""",
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"browser_set_viewport","arguments":{"width":640,"height":480}}}""",
            """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"browser_scroll","arguments":{"deltaY":120}}}""",
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"browser_network","arguments":{}}}"""
        ]) + "\n";

        using (var stdioServer = new McpServer())
        {
            using var input = new StringReader(requests);
            using var output = new StringWriter();
            await stdioServer.RunAsync(input, output);

            var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var byId = lines.Select(l => JsonDocument.Parse(l))
                .ToDictionary(d => d.RootElement.GetProperty("id").GetInt32());
            try
            {
                var tools = byId[1].RootElement.GetProperty("result").GetProperty("tools")
                    .EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToHashSet();
                Assert.Equal(26, tools.Count);
                Assert.Contains("browser_wait", tools);
                Assert.Contains("browser_press_key", tools);
                Assert.Contains("browser_hover", tools);
                Assert.Contains("browser_scroll", tools);
                Assert.Contains("browser_cookies", tools);
                Assert.Contains("browser_network", tools);
                Assert.Contains("browser_set_viewport", tools);

                var mainMd = byId[3].RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
                Assert.Contains("MCP2", mainMd);
                Assert.DoesNotContain("Foot", mainMd);
            }
            finally
            {
                foreach (var d in byId.Values) d.Dispose();
            }
        }

        // HTTP MCP server mode: GET /health + POST /mcp
        using var httpMcp = new McpServer();
        var started = new TaskCompletionSource<int>();
        httpMcp.HttpStarted += p => started.TrySetResult(p);
        using var cts = new CancellationTokenSource();
        var runTask = httpMcp.RunHttpAsync("127.0.0.1", 0, cts.Token);
        try
        {
            int port = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var health = await client.GetAsync("/health");
            health.EnsureSuccessStatusCode();

            var mcpResp = await client.PostAsync(
                "/mcp",
                new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json"));
            mcpResp.EnsureSuccessStatusCode();
            using var pingDoc = JsonDocument.Parse(await mcpResp.Content.ReadAsStringAsync());
            Assert.True(pingDoc.RootElement.TryGetProperty("result", out _));
        }
        finally
        {
            cts.Cancel();
            try { await runTask; } catch { }
        }
    }
}
