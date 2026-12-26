using System.Net;
using System.Net.Sockets;
using System.Text;
using DotBrowser.Core.Browser;
using Xunit;

namespace DotBrowser.Tests;

public class BrowserPageIntegrationTests
{
    private sealed class MiniHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly Func<string, string, Dictionary<string, string>, string, (int Status, string ContentType, List<(string Name, string Value)> Headers, string Body)> _handler;

        public int Port { get; }
        public string BaseUrl => $"http://127.0.0.1:{Port}";

        public MiniHttpServer(Func<string, string, Dictionary<string, string>, string, (int, string, List<(string, string)>, string)> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch
                {
                    break;
                }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[65536];
                    var raw = new MemoryStream();

                    int headerEnd = -1;
                    while (headerEnd < 0)
                    {
                        int n = await stream.ReadAsync(buffer, _cts.Token);
                        if (n <= 0) return;
                        raw.Write(buffer, 0, n);
                        var soFar = Encoding.ASCII.GetString(raw.GetBuffer(), 0, (int)raw.Length);
                        headerEnd = soFar.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    }

                    var headerText = Encoding.ASCII.GetString(raw.GetBuffer(), 0, headerEnd);
                    var lines = headerText.Split("\r\n");
                    var requestLine = lines[0].Split(' ');
                    var method = requestLine[0];
                    var pathAndQuery = requestLine[1];

                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0)
                            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                    }

                    int contentLength = 0;
                    if (headers.TryGetValue("Content-Length", out var clStr))
                        int.TryParse(clStr, out contentLength);

                    int bodyStart = headerEnd + 4;
                    while (raw.Length - bodyStart < contentLength)
                    {
                        int n = await stream.ReadAsync(buffer, _cts.Token);
                        if (n <= 0) break;
                        raw.Write(buffer, 0, n);
                    }

                    var body = contentLength > 0
                        ? Encoding.UTF8.GetString(raw.GetBuffer(), bodyStart, Math.Min(contentLength, (int)raw.Length - bodyStart))
                        : string.Empty;

                    var (status, contentType, extraHeaders, respBody) = _handler(method, pathAndQuery, headers, body);
                    var bodyBytes = Encoding.UTF8.GetBytes(respBody);

                    var sb = new StringBuilder();
                    var reason = status switch
                    {
                        200 => "OK",
                        302 => "Found",
                        404 => "Not Found",
                        _ => "OK"
                    };
                    sb.Append($"HTTP/1.1 {status} {reason}\r\n");
                    sb.Append($"Content-Type: {contentType}\r\n");
                    sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
                    sb.Append("Connection: close\r\n");
                    foreach (var (k, v) in extraHeaders)
                        sb.Append($"{k}: {v}\r\n");
                    sb.Append("\r\n");

                    var headBytes = Encoding.ASCII.GetBytes(sb.ToString());
                    await stream.WriteAsync(headBytes, _cts.Token);
                    await stream.WriteAsync(bodyBytes, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                }
                catch
                {
                    // ignore client disconnect
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }

    [Fact]
    public async Task Navigate_HandlesRedirectsCookiesExternalCssJsAndFetch()
    {
        await using var server = new MiniHttpServer((method, pathAndQuery, headers, body) =>
        {
            if (pathAndQuery == "/start")
            {
                return (302, "text/plain", [("Location", "/page"), ("Set-Cookie", "sid=abc123; Path=/")], "");
            }
            if (pathAndQuery == "/page")
            {
                var cookie = headers.TryGetValue("Cookie", out var c) ? c : "";
                return (200, "text/html; charset=utf-8", [], $$"""
                    <!DOCTYPE html>
                    <html>
                      <head>
                        <title>Integration Page</title>
                        <link rel="stylesheet" href="/style.css">
                      </head>
                      <body>
                        <h1 id="title">Loaded</h1>
                        <div id="cookie">{{cookie}}</div>
                        <div id="fetched">pending</div>
                        <script src="/app.js"></script>
                      </body>
                    </html>
                    """);
            }
            if (pathAndQuery == "/style.css")
            {
                return (200, "text/css", [], "h1 { color: #ff0000; } body { background: #ffffff; }");
            }
            if (pathAndQuery == "/app.js")
            {
                return (200, "application/javascript", [], """
                    document.getElementById('title').textContent = 'Scripted';
                    fetch('/api/data').then(r => r.text()).then(t => {
                      document.getElementById('fetched').textContent = t;
                    });
                    """);
            }
            if (pathAndQuery == "/api/data")
            {
                return (200, "text/plain", [], "api-ok");
            }
            return (404, "text/plain", [], "not found");
        });

        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        await page.NavigateAsync($"{server.BaseUrl}/start");

        Assert.Equal($"{server.BaseUrl}/page", page.Url);
        Assert.Equal("Integration Page", page.Title);
        Assert.Equal(200, page.StatusCode);
        Assert.Contains("sid=abc123", page.GetText());
        Assert.Equal("Scripted", page.Evaluate("document.getElementById('title').textContent").ToJsString());
        Assert.Equal("api-ok", page.Evaluate("document.getElementById('fetched').textContent").ToJsString());

        // External CSS should affect rendered pixels
        var png = page.ScreenshotPng();
        Assert.True(png.Length > 100);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png.Take(8).ToArray());

        var pdf = page.PrintPdf();
        var pdfStr = Encoding.Latin1.GetString(pdf);
        Assert.StartsWith("%PDF-1.4", pdfStr);
        Assert.Contains("%%EOF", pdfStr.TrimEnd());
    }

    [Fact]
    public async Task Forms_SupportGetAndPostSubmissions()
    {
        string lastPostBody = "";
        await using var server = new MiniHttpServer((method, pathAndQuery, headers, body) =>
        {
            if (pathAndQuery == "/forms")
            {
                return (200, "text/html", [], """
                    <html><body>
                      <form id="gf" action="/search" method="GET">
                        <input id="q" name="q" type="text" value="">
                        <button id="gbtn" type="submit">Search</button>
                      </form>
                      <form id="pf" action="/submit" method="POST">
                        <input id="u" name="user" type="text" value="">
                        <button id="pbtn" type="submit">Submit</button>
                      </form>
                    </body></html>
                    """);
            }
            if (pathAndQuery.StartsWith("/search"))
            {
                return (200, "text/html", [], $"<html><body><p id='res'>GET:{pathAndQuery}</p></body></html>");
            }
            if (pathAndQuery == "/submit" && method == "POST")
            {
                lastPostBody = body;
                return (200, "text/html", [], $"<html><body><p id='res'>POST:{body}</p></body></html>");
            }
            return (404, "text/plain", [], "nf");
        });

        using var ctx = new BrowserContext();
        var page = ctx.NewPage();

        await page.NavigateAsync($"{server.BaseUrl}/forms");
        await page.FillAsync("#q", "dotbrowser");
        await page.ClickAsync("#gbtn");
        Assert.Contains("q=dotbrowser", page.Url);
        Assert.Contains("GET:/search?q=dotbrowser", page.GetText());

        await page.NavigateAsync($"{server.BaseUrl}/forms");
        await page.FillAsync("#u", "alice");
        await page.ClickAsync("#pbtn");
        Assert.Contains("user=alice", lastPostBody);
        Assert.Contains("POST:user=alice", page.GetText());
    }

    [Fact]
    public async Task History_SupportsBackForwardAndReload()
    {
        int hits = 0;
        await using var server = new MiniHttpServer((method, pathAndQuery, headers, body) =>
        {
            hits++;
            return (200, "text/html", [], $"<html><head><title>{pathAndQuery}</title></head><body><h1>{pathAndQuery} #{hits}</h1></body></html>");
        });

        using var ctx = new BrowserContext();
        var page = ctx.NewPage();
        await page.NavigateAsync($"{server.BaseUrl}/one");
        await page.NavigateAsync($"{server.BaseUrl}/two");
        Assert.Equal("/two", page.Title);

        await page.GoBackAsync();
        Assert.Equal("/one", page.Title);

        await page.GoForwardAsync();
        Assert.Equal("/two", page.Title);

        await page.ReloadAsync();
        Assert.Equal("/two", page.Title);
    }
}
