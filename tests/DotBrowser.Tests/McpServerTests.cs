using System.Text.Json;
using DotBrowser.Protocols.Mcp;
using Xunit;

namespace DotBrowser.Tests;

public class McpServerTests
{
    [Fact]
    public async Task McpServer_HandlesInitializeToolsListAndBrowserToolCalls()
    {
        var dataUrl = "data:text/html," + Uri.EscapeDataString("""
            <html>
              <head><title>MCP Demo</title></head>
              <body>
                <h1>MCP Heading</h1>
                <input id="name" type="text" aria-label="Name">
                <button id="btn" onclick="document.getElementById('msg').textContent = 'Hello ' + document.getElementById('name').value;">Greet</button>
                <p id="msg">waiting</p>
              </body>
            </html>
            """);

        var requests = string.Join("\n", [
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"ping"}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""",
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"browser_navigate\",\"arguments\":{\"url\":\"" + dataUrl + "\"}}}",
            """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"browser_snapshot","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"browser_fill","arguments":{"selector":"#name","value":"Dot"}}}""",
            """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"browser_click","arguments":{"selector":"#btn"}}}""",
            """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"browser_eval","arguments":{"script":"document.getElementById('msg').textContent"}}}""",
            """{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"browser_markdown","arguments":{}}}""",
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"browser_screenshot","arguments":{}}}"""
        ]) + "\n";

        using var input = new StringReader(requests);
        using var output = new StringWriter();
        using var server = new McpServer();
        await server.RunAsync(input, output);

        var lines = output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var byId = new Dictionary<int, JsonDocument>();
        foreach (var line in lines)
        {
            var doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number)
                byId[idProp.GetInt32()] = doc;
            else
                doc.Dispose();
        }

        try
        {
            Assert.True(byId.ContainsKey(1));
            Assert.True(byId[1].RootElement.GetProperty("result").TryGetProperty("serverInfo", out _));

            Assert.True(byId.ContainsKey(2));
            Assert.True(byId[2].RootElement.TryGetProperty("result", out _));

            // tools/list contains all core tools
            var tools = byId[3].RootElement.GetProperty("result").GetProperty("tools")
                .EnumerateArray()
                .Select(t => t.GetProperty("name").GetString()!)
                .ToHashSet();
            Assert.Contains("browser_navigate", tools);
            Assert.Contains("browser_snapshot", tools);
            Assert.Contains("browser_click", tools);
            Assert.Contains("browser_fill", tools);
            Assert.Contains("browser_eval", tools);
            Assert.Contains("browser_markdown", tools);
            Assert.Contains("browser_screenshot", tools);

            // browser_snapshot contains heading and @e1
            var snapText = byId[5].RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            Assert.Contains("MCP Heading", snapText);
            Assert.Contains("@e1", snapText);

            // browser_eval after fill+click
            var evalText = byId[8].RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            Assert.Contains("Hello Dot", evalText);

            // browser_markdown
            var mdText = byId[9].RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            Assert.Contains("# MCP Heading", mdText);

            // browser_screenshot returns image content block with valid PNG
            var shotContent = byId[10].RootElement.GetProperty("result").GetProperty("content");
            var imageBlock = shotContent.EnumerateArray().First(c => c.GetProperty("type").GetString() == "image");
            Assert.Equal("image/png", imageBlock.GetProperty("mimeType").GetString());
            var pngBytes = Convert.FromBase64String(imageBlock.GetProperty("data").GetString()!);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, pngBytes.Take(8).ToArray());
        }
        finally
        {
            foreach (var doc in byId.Values)
                doc.Dispose();
        }
    }
}
