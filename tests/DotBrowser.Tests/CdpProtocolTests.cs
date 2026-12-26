using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DotBrowser.Protocols.Cdp;
using Xunit;

namespace DotBrowser.Tests;

public class CdpProtocolTests
{
    private static async Task<JsonDocument> SendCdpAsync(ClientWebSocket ws, int id, string method, string? paramsJson = null, string? sessionId = null)
    {
        var sb = new StringBuilder();
        sb.Append('{');
        sb.Append($"\"id\":{id},\"method\":\"{method}\"");
        if (sessionId is not null)
            sb.Append($",\"sessionId\":\"{sessionId}\"");
        if (paramsJson is not null)
            sb.Append($",\"params\":{paramsJson}");
        sb.Append('}');

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);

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

            var text = Encoding.UTF8.GetString(ms.ToArray());
            var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.GetInt32() == id)
                return doc;
            doc.Dispose();
        }
    }

    [Fact]
    public async Task CdpServer_SupportsHttpDiscoveryAndPageCommandsOverWebSocket()
    {
        await using var server = new CdpServer(host: "127.0.0.1", port: 0);
        await server.StartAsync();
        Assert.True(server.Port > 0);

        using var http = new HttpClient { BaseAddress = new Uri($"http://{server.Host}:{server.Port}") };

        // /json/version
        var versionJson = await http.GetStringAsync("/json/version");
        using var versionDoc = JsonDocument.Parse(versionJson);
        Assert.True(versionDoc.RootElement.TryGetProperty("webSocketDebuggerUrl", out var browserWsUrlProp));
        var browserWsUrl = browserWsUrlProp.GetString()!;

        // /json/list
        var listJson = await http.GetStringAsync("/json/list");
        using var listDoc = JsonDocument.Parse(listJson);
        Assert.True(listDoc.RootElement.ValueKind == JsonValueKind.Array);
        Assert.True(listDoc.RootElement.GetArrayLength() >= 1);
        var targetId = listDoc.RootElement[0].GetProperty("id").GetString()!;

        // Connect to browser WS and attach to target for sessionId multiplexing
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(browserWsUrl), CancellationToken.None);

        using var attachResp = await SendCdpAsync(ws, 1, "Target.attachToTarget", $"{{\"targetId\":\"{targetId}\",\"flatten\":true}}");
        var sessionId = attachResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;
        Assert.False(string.IsNullOrEmpty(sessionId));

        // Page.navigate to data: URL
        var dataUrl = "data:text/html," + Uri.EscapeDataString("<html><head><title>CDP Test</title></head><body><h1 id='h'>Hello CDP</h1></body></html>");
        using var navResp = await SendCdpAsync(ws, 2, "Page.navigate", $"{{\"url\":\"{dataUrl}\"}}", sessionId);
        Assert.True(navResp.RootElement.TryGetProperty("result", out _));

        // Runtime.evaluate
        using var evalResp = await SendCdpAsync(ws, 3, "Runtime.evaluate", "{\"expression\":\"document.getElementById('h').textContent\",\"returnByValue\":true}", sessionId);
        var evalVal = evalResp.RootElement.GetProperty("result").GetProperty("result").GetProperty("value").GetString();
        Assert.Equal("Hello CDP", evalVal);

        // DOM.getDocument + DOM.querySelector
        using var docResp = await SendCdpAsync(ws, 4, "DOM.getDocument", "{}", sessionId);
        int rootNodeId = docResp.RootElement.GetProperty("result").GetProperty("root").GetProperty("nodeId").GetInt32();
        using var qsResp = await SendCdpAsync(ws, 5, "DOM.querySelector", $"{{\"nodeId\":{rootNodeId},\"selector\":\"#h\"}}", sessionId);
        Assert.True(qsResp.RootElement.GetProperty("result").GetProperty("nodeId").GetInt32() > 0);

        // Page.captureScreenshot
        using var shotResp = await SendCdpAsync(ws, 6, "Page.captureScreenshot", "{\"format\":\"png\"}", sessionId);
        var shotBytes = Convert.FromBase64String(shotResp.RootElement.GetProperty("result").GetProperty("data").GetString()!);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, shotBytes.Take(8).ToArray());

        // Page.printToPDF
        using var pdfResp = await SendCdpAsync(ws, 7, "Page.printToPDF", "{}", sessionId);
        var pdfBytes = Convert.FromBase64String(pdfResp.RootElement.GetProperty("result").GetProperty("data").GetString()!);
        var pdfStr = Encoding.Latin1.GetString(pdfBytes);
        Assert.StartsWith("%PDF-1.4", pdfStr);
        Assert.Contains("%%EOF", pdfStr.TrimEnd());

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task CdpServer_AwaitPromise_UnwrapsFulfilledDelayedAndRejectedPromises()
    {
        await using var server = new CdpServer(host: "127.0.0.1", port: 0);
        await server.StartAsync();

        using var http = new HttpClient { BaseAddress = new Uri($"http://{server.Host}:{server.Port}") };
        var listJson = await http.GetStringAsync("/json/list");
        using var listDoc = JsonDocument.Parse(listJson);
        var targetId = listDoc.RootElement[0].GetProperty("id").GetString()!;

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(server.WebSocketUrl), CancellationToken.None);

        using var attachResp = await SendCdpAsync(ws, 1, "Target.attachToTarget", $"{{\"targetId\":\"{targetId}\",\"flatten\":true}}");
        var sessionId = attachResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;

        // 1. Immediate Promise.resolve('ok')
        using var okResp = await SendCdpAsync(ws, 2, "Runtime.evaluate",
            "{\"expression\":\"Promise.resolve('ok')\",\"returnByValue\":true,\"awaitPromise\":true}", sessionId);
        Assert.Equal("ok", okResp.RootElement.GetProperty("result").GetProperty("result").GetProperty("value").GetString());

        // 2. Delayed promise via setTimeout
        using var delayedResp = await SendCdpAsync(ws, 3, "Runtime.evaluate",
            "{\"expression\":\"new Promise(r => setTimeout(() => r('delayed'), 10))\",\"returnByValue\":true,\"awaitPromise\":true}", sessionId);
        Assert.Equal("delayed", delayedResp.RootElement.GetProperty("result").GetProperty("result").GetProperty("value").GetString());

        // 3. Rejected promise produces exceptionDetails
        using var rejResp = await SendCdpAsync(ws, 4, "Runtime.evaluate",
            "{\"expression\":\"Promise.reject('boom')\",\"returnByValue\":true,\"awaitPromise\":true}", sessionId);
        Assert.True(rejResp.RootElement.GetProperty("result").TryGetProperty("exceptionDetails", out var exDetails));
        Assert.Contains("boom", exDetails.GetProperty("text").GetString());

        // 4. Runtime.callFunctionOn with awaitPromise: true
        using var callResp = await SendCdpAsync(ws, 5, "Runtime.callFunctionOn",
            "{\"functionDeclaration\":\"function() { return Promise.resolve('from-call'); }\",\"returnByValue\":true,\"awaitPromise\":true}", sessionId);
        Assert.Equal("from-call", callResp.RootElement.GetProperty("result").GetProperty("result").GetProperty("value").GetString());

        // 5. Without awaitPromise, subtype is 'promise'
        using var rawResp = await SendCdpAsync(ws, 6, "Runtime.evaluate",
            "{\"expression\":\"Promise.resolve('raw')\",\"returnByValue\":true,\"awaitPromise\":false}", sessionId);
        Assert.Equal("promise", rawResp.RootElement.GetProperty("result").GetProperty("result").GetProperty("subtype").GetString());

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }
}
