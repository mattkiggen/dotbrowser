using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotBrowser.Core.Browser;
using DotBrowser.Core.Dom;
using DotBrowser.Core.JavaScript;
using DotBrowser.Core.Layout;
using DotBrowser.Core.Network;
using DotBrowser.Protocols.Http;

namespace DotBrowser.Protocols.Cdp;

public sealed class CdpServer : IAsyncDisposable
{
    private readonly BrowserContext _context;
    private readonly bool _ownsContext;
    private readonly string _browserId = Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<string, CdpClientConnection> _connections = new(StringComparer.Ordinal);
    private readonly RawHttpServer _httpServer;

    public CdpServer(string host = "127.0.0.1", int port = 9222, BrowserContext? context = null)
    {
        Host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host;
        _context = context ?? new BrowserContext();
        _ownsContext = context is null;
        _httpServer = new RawHttpServer(Host, port, HandleHttpRequestAsync);
    }

    public string Host { get; }
    public int Port => _httpServer.Port;
    public bool IsRunning => _httpServer.IsRunning;
    public BrowserContext Context => _context;
    public string WebSocketUrl => $"ws://{FormatHostForUrl(Host)}:{Port}/devtools/browser/{_browserId}";

    public Task StartAsync(CancellationToken ct = default)
    {
        _ = ct;
        if (_context.Pages.Count == 0)
        {
            _context.NewPage();
        }
        _httpServer.Start();
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        foreach (var kv in _connections)
        {
            try { await kv.Value.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _connections.Clear();
        await _httpServer.StopAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        if (_ownsContext)
        {
            _context.Dispose();
        }
    }

    private static string FormatHostForUrl(string host) =>
        host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;

    private async Task HandleHttpRequestAsync(RawHttpContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var path = req.Path.TrimEnd('/');
        if (string.IsNullOrEmpty(path)) path = "/";

        // WebSocket upgrades
        if (req.IsWebSocketUpgrade)
        {
            if (path.Equals("/devtools/browser", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/devtools/browser/", StringComparison.OrdinalIgnoreCase))
            {
                var ws = await ctx.AcceptWebSocketAsync(ct).ConfigureAwait(false);
                await RunWebSocketSessionAsync(ws, fixedPage: null, ct).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/devtools/page/", StringComparison.OrdinalIgnoreCase))
            {
                var pageId = path["/devtools/page/".Length..];
                var page = _context.GetPage(pageId);
                if (page is null)
                {
                    await ctx.SendTextAsync(404, $"No such target id: {pageId}", ct: ct).ConfigureAwait(false);
                    return;
                }
                var ws = await ctx.AcceptWebSocketAsync(ct).ConfigureAwait(false);
                await RunWebSocketSessionAsync(ws, fixedPage: page, ct).ConfigureAwait(false);
                return;
            }

            await ctx.SendTextAsync(404, "WebSocket endpoint not found", ct: ct).ConfigureAwait(false);
            return;
        }

        // HTTP discovery endpoints
        switch (path)
        {
            case "/json/version":
                await ctx.SendJsonAsync(200, BuildVersionJson(), ct).ConfigureAwait(false);
                return;

            case "/json":
            case "/json/list":
                await ctx.SendJsonAsync(200, BuildTargetListJson(), ct).ConfigureAwait(false);
                return;

            case "/json/protocol":
                await ctx.SendJsonAsync(200, BuildProtocolJson(), ct).ConfigureAwait(false);
                return;

            case "/json/new":
                if (!req.Method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                    !req.Method.Equals("PUT", StringComparison.OrdinalIgnoreCase) &&
                    !req.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
                {
                    await ctx.SendTextAsync(405, "Method Not Allowed", ct: ct).ConfigureAwait(false);
                    return;
                }
                var targetUrl = req.Query.TryGetValue("url", out var qUrl) ? qUrl :
                                !string.IsNullOrWhiteSpace(req.QueryString) && !req.QueryString.Contains('=')
                                    ? Uri.UnescapeDataString(req.QueryString)
                                    : null;
                var newPage = _context.NewPage();
                if (!string.IsNullOrWhiteSpace(targetUrl) && !targetUrl.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
                {
                    try { await newPage.NavigateAsync(targetUrl, ct).ConfigureAwait(false); } catch { }
                }
                await ctx.SendJsonAsync(200, BuildTargetInfoJsonObject(newPage).ToJsonString(), ct).ConfigureAwait(false);
                return;
        }

        if (path.StartsWith("/json/close/", StringComparison.OrdinalIgnoreCase))
        {
            var id = path["/json/close/".Length..];
            var closed = _context.ClosePage(id);
            if (closed)
                await ctx.SendTextAsync(200, "Target is closing", ct: ct).ConfigureAwait(false);
            else
                await ctx.SendTextAsync(404, $"No such target id: {id}", ct: ct).ConfigureAwait(false);
            return;
        }

        if (path.StartsWith("/json/activate/", StringComparison.OrdinalIgnoreCase))
        {
            var id = path["/json/activate/".Length..];
            var page = _context.GetPage(id);
            if (page is not null)
                await ctx.SendTextAsync(200, "Target activated", ct: ct).ConfigureAwait(false);
            else
                await ctx.SendTextAsync(404, $"No such target id: {id}", ct: ct).ConfigureAwait(false);
            return;
        }

        await ctx.SendTextAsync(404, "Not Found", ct: ct).ConfigureAwait(false);
    }

    private string BuildVersionJson()
    {
        var obj = new JsonObject
        {
            ["Browser"] = "DotBrowser/1.0",
            ["Protocol-Version"] = "1.3",
            ["User-Agent"] = _context.Network.UserAgent,
            ["V8-Version"] = "DotJS/1.0",
            ["WebKit-Version"] = "DotBrowser/1.0",
            ["webSocketDebuggerUrl"] = WebSocketUrl
        };
        return obj.ToJsonString();
    }

    private string BuildTargetListJson()
    {
        var arr = new JsonArray();
        foreach (var page in _context.Pages)
        {
            arr.Add((JsonNode?)BuildTargetInfoJsonObject(page));
        }
        return arr.ToJsonString();
    }

    private JsonObject BuildTargetInfoJsonObject(BrowserPage page)
    {
        var host = FormatHostForUrl(Host);
        var wsUrl = $"ws://{host}:{Port}/devtools/page/{page.Id}";
        return new JsonObject
        {
            ["description"] = "",
            ["devtoolsFrontendUrl"] = $"/devtools/inspector.html?ws={host}:{Port}/devtools/page/{page.Id}",
            ["id"] = page.Id,
            ["title"] = page.Title ?? string.Empty,
            ["type"] = "page",
            ["url"] = page.Url ?? "about:blank",
            ["webSocketDebuggerUrl"] = wsUrl
        };
    }

    private static string BuildProtocolJson()
    {
        var domains = new JsonArray();
        string[] names = ["Browser", "Target", "Page", "Runtime", "DOM", "Input", "Network", "Emulation", "Security", "Log"];
        foreach (var name in names)
        {
            domains.Add((JsonNode?)new JsonObject
            {
                ["domain"] = name,
                ["commands"] = new JsonArray(),
                ["events"] = new JsonArray()
            });
        }
        var root = new JsonObject
        {
            ["version"] = new JsonObject { ["major"] = "1", ["minor"] = "3" },
            ["domains"] = domains
        };
        return root.ToJsonString();
    }

    private async Task RunWebSocketSessionAsync(WebSocketConnection ws, BrowserPage? fixedPage, CancellationToken ct)
    {
        var connId = Guid.NewGuid().ToString("N");
        var conn = new CdpClientConnection(connId, ws, fixedPage);
        _connections[connId] = conn;

        try
        {
            while (!ct.IsCancellationRequested && !ws.IsClosed)
            {
                var message = await ws.ReceiveTextAsync(ct).ConfigureAwait(false);
                if (message is null) break;
                if (string.IsNullOrWhiteSpace(message)) continue;

                JsonDocument? doc = null;
                try
                {
                    doc = JsonDocument.Parse(message);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;

                    if (!root.TryGetProperty("id", out var idEl))
                        continue;

                    var id = idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64() : 0;
                    var method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? "" : "";
                    var sessionId = root.TryGetProperty("sessionId", out var sEl) ? sEl.GetString() : null;
                    var hasParams = root.TryGetProperty("params", out var pEl) && pEl.ValueKind == JsonValueKind.Object;
                    var parameters = hasParams ? pEl.Clone() : JsonDocument.Parse("{}").RootElement;

                    await DispatchCommandAsync(conn, id, method, sessionId, parameters, ct).ConfigureAwait(false);
                }
                catch (JsonException ex)
                {
                    await conn.SendErrorAsync(0, null, -32700, $"Invalid JSON: {ex.Message}", ct).ConfigureAwait(false);
                }
                finally
                {
                    doc?.Dispose();
                }
            }
        }
        finally
        {
            _connections.TryRemove(connId, out _);
            await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task DispatchCommandAsync(
        CdpClientConnection conn,
        long id,
        string method,
        string? sessionId,
        JsonElement p,
        CancellationToken ct)
    {
        try
        {
            var dot = method.IndexOf('.');
            var domain = dot >= 0 ? method[..dot] : method;
            var cmd = dot >= 0 ? method[(dot + 1)..] : "";

            // Browser / Target domain commands work at browser level (and sometimes inside sessions).
            if (domain == "Browser")
            {
                var result = HandleBrowserCommand(cmd, p);
                await conn.SendResultAsync(id, sessionId, result, ct).ConfigureAwait(false);
                return;
            }

            if (domain == "Target")
            {
                await HandleTargetCommandAsync(conn, id, sessionId, cmd, p, ct).ConfigureAwait(false);
                return;
            }

            // Resolve page for page-level commands.
            var page = ResolvePage(conn, sessionId);
            if (page is null && cmd != "enable" && cmd != "disable")
            {
                await conn.SendErrorAsync(id, sessionId, -32000, "No target page attached for session.", ct).ConfigureAwait(false);
                return;
            }

            var sessionState = conn.GetOrCreateSessionState(sessionId ?? page?.Id ?? "");

            switch (domain)
            {
                case "Page":
                    await HandlePageCommandAsync(conn, id, sessionId, page!, sessionState, cmd, p, ct).ConfigureAwait(false);
                    return;

                case "Runtime":
                    var rtResult = HandleRuntimeCommand(page!, sessionState, cmd, p);
                    await conn.SendResultAsync(id, sessionId, rtResult, ct).ConfigureAwait(false);
                    return;

                case "DOM":
                    var domResult = HandleDomCommand(page!, sessionState, cmd, p);
                    await conn.SendResultAsync(id, sessionId, domResult, ct).ConfigureAwait(false);
                    return;

                case "Input":
                    await HandleInputCommandAsync(page!, cmd, p, ct).ConfigureAwait(false);
                    await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                    return;

                case "Network":
                    var netResult = HandleNetworkCommand(page!, cmd, p);
                    await conn.SendResultAsync(id, sessionId, netResult, ct).ConfigureAwait(false);
                    return;

                case "Emulation":
                    HandleEmulationCommand(page!, cmd, p);
                    await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                    return;

                case "Security":
                case "Log":
                case "Performance":
                case "Audits":
                case "Overlay":
                case "CSS":
                case "Debugger":
                case "HeapProfiler":
                case "Profiler":
                case "Accessibility":
                case "Storage":
                case "Fetch":
                case "ServiceWorker":
                case "Tracing":
                    await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                    return;

                default:
                    if (cmd is "enable" or "disable")
                    {
                        await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                        return;
                    }
                    await conn.SendErrorAsync(id, sessionId, -32601, $"'{method}' wasn't found", ct).ConfigureAwait(false);
                    return;
            }
        }
        catch (CdpCommandException ex)
        {
            await conn.SendErrorAsync(id, sessionId, ex.Code, ex.Message, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await conn.SendErrorAsync(id, sessionId, -32000, ex.Message, ct).ConfigureAwait(false);
        }
    }

    private BrowserPage? ResolvePage(CdpClientConnection conn, string? sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId) && conn.AttachedSessions.TryGetValue(sessionId, out var attachedPageId))
            return _context.GetPage(attachedPageId);
        if (conn.FixedPage is not null)
            return conn.FixedPage;
        return _context.Pages.Count > 0 ? _context.Pages[0] : null;
    }

    private JsonObject HandleBrowserCommand(string cmd, JsonElement p) => cmd switch
    {
        "getVersion" => new JsonObject
        {
            ["protocolVersion"] = "1.3",
            ["product"] = "DotBrowser/1.0",
            ["revision"] = "1.0.0",
            ["userAgent"] = _context.Network.UserAgent,
            ["jsVersion"] = "DotJS/1.0"
        },
        "getWindowForTarget" => new JsonObject
        {
            ["windowId"] = 1,
            ["bounds"] = new JsonObject
            {
                ["left"] = 0,
                ["top"] = 0,
                ["width"] = _context.Options.ViewportWidth,
                ["height"] = _context.Options.ViewportHeight,
                ["windowState"] = "normal"
            }
        },
        "close" => new JsonObject(),
        _ => new JsonObject()
    };

    private async Task HandleTargetCommandAsync(
        CdpClientConnection conn,
        long id,
        string? sessionId,
        string cmd,
        JsonElement p,
        CancellationToken ct)
    {
        switch (cmd)
        {
            case "getTargets":
            {
                var infos = new JsonArray();
                foreach (var page in _context.Pages)
                {
                    infos.Add((JsonNode?)BuildTargetDescriptor(page, conn));
                }
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["targetInfos"] = infos }, ct).ConfigureAwait(false);
                return;
            }

            case "getTargetInfo":
            {
                var tid = GetString(p, "targetId");
                var page = !string.IsNullOrEmpty(tid) ? _context.GetPage(tid) : ResolvePage(conn, sessionId);
                if (page is null)
                    throw new CdpCommandException(-32602, "No target with given id found");
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["targetInfo"] = BuildTargetDescriptor(page, conn) }, ct).ConfigureAwait(false);
                return;
            }

            case "createTarget":
            {
                var url = GetString(p, "url");
                var width = GetInt(p, "width", _context.Options.ViewportWidth);
                var height = GetInt(p, "height", _context.Options.ViewportHeight);
                var page = _context.NewPage();
                page.SetViewport(width, height);
                if (!string.IsNullOrWhiteSpace(url) && !url.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
                {
                    try { await page.NavigateAsync(url, ct).ConfigureAwait(false); } catch { }
                }
                var targetInfo = BuildTargetDescriptor(page, conn);
                await conn.SendEventAsync(null, "Target.targetCreated", new JsonObject { ["targetInfo"] = targetInfo }, ct).ConfigureAwait(false);
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["targetId"] = page.Id }, ct).ConfigureAwait(false);
                return;
            }

            case "closeTarget":
            {
                var tid = GetString(p, "targetId");
                var ok = !string.IsNullOrEmpty(tid) && _context.ClosePage(tid);
                if (ok)
                {
                    await conn.SendEventAsync(null, "Target.targetDestroyed", new JsonObject { ["targetId"] = tid }, ct).ConfigureAwait(false);
                }
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["success"] = ok }, ct).ConfigureAwait(false);
                return;
            }

            case "activateTarget":
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;

            case "attachToTarget":
            {
                var tid = GetString(p, "targetId");
                var page = !string.IsNullOrEmpty(tid) ? _context.GetPage(tid) : null;
                if (page is null)
                    throw new CdpCommandException(-32602, $"No target with given id found: {tid}");

                var newSid = $"session-{Guid.NewGuid():N}";
                conn.AttachedSessions[newSid] = page.Id;
                var info = BuildTargetDescriptor(page, conn);

                await conn.SendEventAsync(null, "Target.attachedToTarget", new JsonObject
                {
                    ["sessionId"] = newSid,
                    ["targetInfo"] = info,
                    ["waitingForDebugger"] = false
                }, ct).ConfigureAwait(false);

                await conn.SendResultAsync(id, sessionId, new JsonObject { ["sessionId"] = newSid }, ct).ConfigureAwait(false);
                return;
            }

            case "detachFromTarget":
            {
                var detachSid = GetString(p, "sessionId");
                if (!string.IsNullOrEmpty(detachSid))
                {
                    conn.AttachedSessions.TryRemove(detachSid, out _);
                    await conn.SendEventAsync(null, "Target.detachedFromTarget", new JsonObject
                    {
                        ["sessionId"] = detachSid
                    }, ct).ConfigureAwait(false);
                }
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;
            }

            case "setDiscoverTargets":
            {
                var discover = GetBool(p, "discover");
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                if (discover)
                {
                    foreach (var page in _context.Pages)
                    {
                        await conn.SendEventAsync(null, "Target.targetCreated", new JsonObject
                        {
                            ["targetInfo"] = BuildTargetDescriptor(page, conn)
                        }, ct).ConfigureAwait(false);
                    }
                }
                return;
            }

            case "setAutoAttach":
            {
                var autoAttach = GetBool(p, "autoAttach");
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                if (autoAttach)
                {
                    foreach (var page in _context.Pages)
                    {
                        var newSid = $"session-{Guid.NewGuid():N}";
                        conn.AttachedSessions[newSid] = page.Id;
                        await conn.SendEventAsync(null, "Target.attachedToTarget", new JsonObject
                        {
                            ["sessionId"] = newSid,
                            ["targetInfo"] = BuildTargetDescriptor(page, conn),
                            ["waitingForDebugger"] = false
                        }, ct).ConfigureAwait(false);
                    }
                }
                return;
            }

            case "attachToBrowserTarget":
            {
                var newSid = $"browser-{Guid.NewGuid():N}";
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["sessionId"] = newSid }, ct).ConfigureAwait(false);
                return;
            }

            default:
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;
        }
    }

    private JsonObject BuildTargetDescriptor(BrowserPage page, CdpClientConnection conn) => new()
    {
        ["targetId"] = page.Id,
        ["type"] = "page",
        ["title"] = page.Title ?? string.Empty,
        ["url"] = page.Url ?? "about:blank",
        ["attached"] = conn.AttachedSessions.Values.Contains(page.Id),
        ["canAccessOpener"] = false,
        ["browserContextId"] = _context.Id
    };

    private async Task HandlePageCommandAsync(
        CdpClientConnection conn,
        long id,
        string? sessionId,
        BrowserPage page,
        CdpSessionState state,
        string cmd,
        JsonElement p,
        CancellationToken ct)
    {
        switch (cmd)
        {
            case "enable":
                state.PageEnabled = true;
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;

            case "disable":
                state.PageEnabled = false;
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;

            case "navigate":
            {
                var url = GetString(p, "url") ?? "about:blank";
                var loaderId = Guid.NewGuid().ToString("N");
                var frameId = page.Id;

                await conn.SendEventAsync(sessionId, "Page.frameStartedLoading", new JsonObject
                {
                    ["frameId"] = frameId
                }, ct).ConfigureAwait(false);

                string? errorText = null;
                try
                {
                    await page.NavigateAsync(url, ct).ConfigureAwait(false);
                    state.ClearNodeIds();
                }
                catch (Exception ex)
                {
                    errorText = ex.Message;
                }

                await conn.SendResultAsync(id, sessionId, errorText is null
                    ? new JsonObject { ["frameId"] = frameId, ["loaderId"] = loaderId }
                    : new JsonObject { ["frameId"] = frameId, ["loaderId"] = loaderId, ["errorText"] = errorText }, ct).ConfigureAwait(false);

                await EmitPageNavigationEventsAsync(conn, sessionId, page, loaderId, ct).ConfigureAwait(false);
                return;
            }

            case "reload":
            {
                var loaderId = Guid.NewGuid().ToString("N");
                await conn.SendEventAsync(sessionId, "Page.frameStartedLoading", new JsonObject
                {
                    ["frameId"] = page.Id
                }, ct).ConfigureAwait(false);

                await page.ReloadAsync(ct).ConfigureAwait(false);
                state.ClearNodeIds();

                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                await EmitPageNavigationEventsAsync(conn, sessionId, page, loaderId, ct).ConfigureAwait(false);
                return;
            }

            case "setDocumentContent":
            {
                var html = GetString(p, "html") ?? "";
                var loaderId = Guid.NewGuid().ToString("N");
                await page.SetContentAsync(html, page.Url, ct).ConfigureAwait(false);
                state.ClearNodeIds();
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                await EmitPageNavigationEventsAsync(conn, sessionId, page, loaderId, ct).ConfigureAwait(false);
                return;
            }

            case "getFrameTree":
            {
                var frameObj = new JsonObject
                {
                    ["frame"] = BuildFrameObject(page, "initial")
                };
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["frameTree"] = frameObj }, ct).ConfigureAwait(false);
                return;
            }

            case "captureScreenshot":
            {
                var fullPage = GetBool(p, "captureBeyondViewport") || GetBool(p, "fullPage");
                var png = page.ScreenshotPng(fullPage);
                var data = Convert.ToBase64String(png);
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["data"] = data }, ct).ConfigureAwait(false);
                return;
            }

            case "printToPDF":
            {
                var pdf = page.PrintPdf();
                var data = Convert.ToBase64String(pdf);
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["data"] = data }, ct).ConfigureAwait(false);
                return;
            }

            case "getLayoutMetrics":
            {
                var tree = page.RenderLayout();
                var metrics = new JsonObject
                {
                    ["layoutViewport"] = new JsonObject
                    {
                        ["pageX"] = 0,
                        ["pageY"] = 0,
                        ["clientWidth"] = page.ViewportWidth,
                        ["clientHeight"] = page.ViewportHeight
                    },
                    ["visualViewport"] = new JsonObject
                    {
                        ["offsetX"] = 0,
                        ["offsetY"] = 0,
                        ["pageX"] = 0,
                        ["pageY"] = 0,
                        ["clientWidth"] = page.ViewportWidth,
                        ["clientHeight"] = page.ViewportHeight,
                        ["scale"] = 1
                    },
                    ["contentSize"] = new JsonObject
                    {
                        ["x"] = 0,
                        ["y"] = 0,
                        ["width"] = (double)Math.Max(page.ViewportWidth, tree.ContentWidth),
                        ["height"] = (double)Math.Max(page.ViewportHeight, tree.ContentHeight)
                    },
                    ["cssContentSize"] = new JsonObject
                    {
                        ["x"] = 0,
                        ["y"] = 0,
                        ["width"] = (double)Math.Max(page.ViewportWidth, tree.ContentWidth),
                        ["height"] = (double)Math.Max(page.ViewportHeight, tree.ContentHeight)
                    }
                };
                await conn.SendResultAsync(id, sessionId, metrics, ct).ConfigureAwait(false);
                return;
            }

            case "addScriptToEvaluateOnNewDocument":
            {
                var source = GetString(p, "source") ?? "";
                var scriptId = Guid.NewGuid().ToString("N");
                if (!string.IsNullOrEmpty(source))
                {
                    page.AddInitScript(source);
                }
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["identifier"] = scriptId }, ct).ConfigureAwait(false);
                return;
            }

            case "createIsolatedWorld":
            {
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["executionContextId"] = 1 }, ct).ConfigureAwait(false);
                return;
            }

            case "getNavigationHistory":
            {
                var entry = new JsonObject
                {
                    ["id"] = 1,
                    ["url"] = page.Url,
                    ["userTypedURL"] = page.Url,
                    ["title"] = page.Title,
                    ["transitionType"] = "typed"
                };
                await conn.SendResultAsync(id, sessionId, new JsonObject
                {
                    ["currentIndex"] = 0,
                    ["entries"] = new JsonArray(entry)
                }, ct).ConfigureAwait(false);
                return;
            }

            case "close":
                _context.ClosePage(page.Id);
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;

            default:
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;
        }
    }

    private static async Task EmitPageNavigationEventsAsync(
        CdpClientConnection conn,
        string? sessionId,
        BrowserPage page,
        string loaderId,
        CancellationToken ct)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        await conn.SendEventAsync(sessionId, "Page.frameNavigated", new JsonObject
        {
            ["frame"] = BuildFrameObject(page, loaderId)
        }, ct).ConfigureAwait(false);

        await conn.SendEventAsync(sessionId, "Page.domContentEventFired", new JsonObject
        {
            ["timestamp"] = ts
        }, ct).ConfigureAwait(false);

        await conn.SendEventAsync(sessionId, "Page.loadEventFired", new JsonObject
        {
            ["timestamp"] = ts
        }, ct).ConfigureAwait(false);

        await conn.SendEventAsync(sessionId, "Page.frameStoppedLoading", new JsonObject
        {
            ["frameId"] = page.Id
        }, ct).ConfigureAwait(false);
    }

    private static JsonObject BuildFrameObject(BrowserPage page, string loaderId) => new()
    {
        ["id"] = page.Id,
        ["loaderId"] = loaderId,
        ["url"] = page.Url ?? "about:blank",
        ["domainAndRegistry"] = "",
        ["securityOrigin"] = GetOrigin(page.Url),
        ["mimeType"] = "text/html",
        ["adFrameStatus"] = new JsonObject { ["adFrameType"] = "none" },
        ["secureContextType"] = (page.Url?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ?? false) ? "Secure" : "InsecureScheme",
        ["crossOriginIsolatedContextType"] = "NotIsolated",
        ["gatedAPIFeatures"] = new JsonArray()
    };

    private static string GetOrigin(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return uri.GetLeftPart(UriPartial.Authority);
        }
        return "null";
    }

    private JsonObject HandleRuntimeCommand(BrowserPage page, CdpSessionState state, string cmd, JsonElement p)
    {
        switch (cmd)
        {
            case "enable":
                state.RuntimeEnabled = true;
                return new JsonObject();

            case "disable":
                state.RuntimeEnabled = false;
                return new JsonObject();

            case "evaluate":
            {
                var expr = GetString(p, "expression") ?? "";
                try
                {
                    var val = page.Evaluate(expr);
                    return new JsonObject { ["result"] = ToRemoteObject(val, state) };
                }
                catch (Exception ex)
                {
                    return new JsonObject
                    {
                        ["result"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["subtype"] = "error",
                            ["description"] = ex.Message
                        },
                        ["exceptionDetails"] = new JsonObject
                        {
                            ["exceptionId"] = 1,
                            ["text"] = ex.Message,
                            ["lineNumber"] = 0,
                            ["columnNumber"] = 0
                        }
                    };
                }
            }

            case "callFunctionOn":
            {
                var fnDecl = GetString(p, "functionDeclaration") ?? "function(){}";
                var argsArray = new JsonArray();
                if (p.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var arg in argsEl.EnumerateArray())
                    {
                        if (arg.TryGetProperty("value", out var vEl))
                        {
                            argsArray.Add(JsonNode.Parse(vEl.GetRawText()));
                        }
                        else if (arg.TryGetProperty("unserializableValue", out var uvEl))
                        {
                            argsArray.Add((JsonNode?)JsonValue.Create(uvEl.GetString()));
                        }
                        else
                        {
                            argsArray.Add(null);
                        }
                    }
                }

                var argsLiteral = argsArray.ToJsonString();
                var script = $"({fnDecl}).apply(null, {argsLiteral})";
                try
                {
                    var val = page.Evaluate(script);
                    return new JsonObject { ["result"] = ToRemoteObject(val, state) };
                }
                catch (Exception ex)
                {
                    return new JsonObject
                    {
                        ["result"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["subtype"] = "error",
                            ["description"] = ex.Message
                        },
                        ["exceptionDetails"] = new JsonObject
                        {
                            ["exceptionId"] = 1,
                            ["text"] = ex.Message,
                            ["lineNumber"] = 0,
                            ["columnNumber"] = 0
                        }
                    };
                }
            }

            case "getProperties":
                return new JsonObject { ["result"] = new JsonArray() };

            default:
                return new JsonObject();
        }
    }

    private static JsonObject ToRemoteObject(JsValue val, CdpSessionState state)
    {
        switch (val.Kind)
        {
            case JsValueKind.Undefined:
                return new JsonObject { ["type"] = "undefined" };

            case JsValueKind.Null:
                return new JsonObject
                {
                    ["type"] = "object",
                    ["subtype"] = "null",
                    ["value"] = null
                };

            case JsValueKind.Boolean:
                return new JsonObject
                {
                    ["type"] = "boolean",
                    ["value"] = val.BooleanValue
                };

            case JsValueKind.Number:
                var num = val.NumberValue;
                if (double.IsNaN(num))
                    return new JsonObject { ["type"] = "number", ["unserializableValue"] = "NaN", ["description"] = "NaN" };
                if (double.IsPositiveInfinity(num))
                    return new JsonObject { ["type"] = "number", ["unserializableValue"] = "Infinity", ["description"] = "Infinity" };
                if (double.IsNegativeInfinity(num))
                    return new JsonObject { ["type"] = "number", ["unserializableValue"] = "-Infinity", ["description"] = "-Infinity" };
                return new JsonObject
                {
                    ["type"] = "number",
                    ["value"] = num,
                    ["description"] = num.ToString(CultureInfo.InvariantCulture)
                };

            case JsValueKind.String:
                return new JsonObject
                {
                    ["type"] = "string",
                    ["value"] = val.StringValue ?? string.Empty
                };

            case JsValueKind.Function:
            case JsValueKind.NativeFunction:
                return new JsonObject
                {
                    ["type"] = "function",
                    ["objectId"] = state.RegisterObject(val),
                    ["description"] = "function () { [native code] }"
                };

            case JsValueKind.Array:
            case JsValueKind.Object:
            default:
            {
                var obj = new JsonObject
                {
                    ["type"] = "object",
                    ["objectId"] = state.RegisterObject(val)
                };
                if (val.Kind == JsValueKind.Array) obj["subtype"] = "array";
                var converted = JsValueToJsonNode(val, []);
                if (converted is not null)
                    obj["value"] = converted;
                else
                    obj["description"] = val.ToJsString();
                return obj;
            }
        }
    }

    private static JsonNode? JsValueToJsonNode(JsValue val, HashSet<JsObject> visited)
    {
        switch (val.Kind)
        {
            case JsValueKind.Undefined:
            case JsValueKind.Null:
            case JsValueKind.Function:
            case JsValueKind.NativeFunction:
                return null;

            case JsValueKind.Boolean:
                return JsonValue.Create(val.BooleanValue);

            case JsValueKind.Number:
                return double.IsFinite(val.NumberValue) ? JsonValue.Create(val.NumberValue) : null;

            case JsValueKind.String:
                return JsonValue.Create(val.StringValue ?? string.Empty);

            case JsValueKind.Array:
                if (val.ArrayValue is not { } arr || !visited.Add(arr)) return null;
                try
                {
                    var jsonArr = new JsonArray();
                    foreach (var item in arr.Items)
                    {
                        jsonArr.Add(JsValueToJsonNode(item, visited));
                    }
                    return jsonArr;
                }
                finally
                {
                    visited.Remove(arr);
                }

            case JsValueKind.Object:
                if (val.ObjectValue is not { } jsObj || !visited.Add(jsObj)) return null;
                try
                {
                    var jsonObj = new JsonObject();
                    foreach (var key in jsObj.OwnEnumerableKeys())
                    {
                        var prop = jsObj.GetProperty(key);
                        if (prop.Kind is JsValueKind.Undefined or JsValueKind.Function or JsValueKind.NativeFunction)
                            continue;
                        jsonObj[key] = JsValueToJsonNode(prop, visited);
                    }
                    return jsonObj;
                }
                finally
                {
                    visited.Remove(jsObj);
                }

            default:
                return null;
        }
    }

    private JsonObject HandleDomCommand(BrowserPage page, CdpSessionState state, string cmd, JsonElement p)
    {
        switch (cmd)
        {
            case "enable":
                state.DomEnabled = true;
                return new JsonObject();

            case "disable":
                state.DomEnabled = false;
                return new JsonObject();

            case "getDocument":
            {
                var depth = GetInt(p, "depth", 2);
                var rootNode = BuildDomNodeJson(page.Document, state, depth);
                return new JsonObject { ["root"] = rootNode };
            }

            case "querySelector":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                var selector = GetString(p, "selector") ?? "";
                var scope = state.GetNode(nodeId) ?? page.Document;
                var found = scope switch
                {
                    DomElement el => el.QuerySelector(selector),
                    DomDocument doc => doc.QuerySelector(selector),
                    _ => null
                };
                return new JsonObject { ["nodeId"] = found is not null ? state.GetOrAssignNodeId(found) : 0 };
            }

            case "querySelectorAll":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                var selector = GetString(p, "selector") ?? "";
                var scope = state.GetNode(nodeId) ?? page.Document;
                IReadOnlyList<DomElement> matches = scope switch
                {
                    DomElement el => el.QuerySelectorAll(selector),
                    DomDocument doc => doc.QuerySelectorAll(selector),
                    _ => []
                };
                var ids = new JsonArray();
                foreach (var match in matches)
                {
                    ids.Add((JsonNode?)JsonValue.Create(state.GetOrAssignNodeId(match)));
                }
                return new JsonObject { ["nodeIds"] = ids };
            }

            case "getOuterHTML":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                var node = state.GetNode(nodeId) ?? page.Document;
                var html = node is DomDocument doc ? HtmlSerializer.SerializeOuterHtml(doc) : HtmlSerializer.SerializeOuterHtml(node);
                return new JsonObject { ["outerHTML"] = html };
            }

            case "getAttributes":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                var arr = new JsonArray();
                if (state.GetNode(nodeId) is DomElement el)
                {
                    foreach (var kv in el.Attributes)
                    {
                        arr.Add((JsonNode?)JsonValue.Create(kv.Key));
                        arr.Add((JsonNode?)JsonValue.Create(kv.Value));
                    }
                }
                return new JsonObject { ["attributes"] = arr };
            }

            case "setAttributeValue":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                var name = GetString(p, "name") ?? "";
                var value = GetString(p, "value") ?? "";
                if (state.GetNode(nodeId) is DomElement el && !string.IsNullOrEmpty(name))
                {
                    el.SetAttribute(name, value);
                }
                return new JsonObject();
            }

            case "removeAttribute":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                var name = GetString(p, "name") ?? "";
                if (state.GetNode(nodeId) is DomElement el && !string.IsNullOrEmpty(name))
                {
                    el.RemoveAttribute(name);
                }
                return new JsonObject();
            }

            case "getBoxModel":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                if (state.GetNode(nodeId) is not DomElement el)
                    throw new CdpCommandException(-32000, "Could not find node with given id");

                var tree = page.RenderLayout();
                var rect = tree.GetBoundingRect(el);
                var quad = RectToQuad(rect);
                return new JsonObject
                {
                    ["model"] = new JsonObject
                    {
                        ["content"] = quad,
                        ["padding"] = RectToQuad(rect),
                        ["border"] = RectToQuad(rect),
                        ["margin"] = RectToQuad(rect),
                        ["width"] = (int)Math.Round(rect.Width),
                        ["height"] = (int)Math.Round(rect.Height)
                    }
                };
            }

            case "focus":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                if (state.GetNode(nodeId) is DomElement el)
                {
                    var selector = BuildUniqueSelector(el);
                    if (!string.IsNullOrEmpty(selector))
                    {
                        var escaped = JsonValue.Create(selector)!.ToJsonString();
                        page.Evaluate($"(function(){{ var e = document.querySelector({escaped}); if (e && e.focus) e.focus(); }})()");
                    }
                }
                return new JsonObject();
            }

            case "describeNode":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                var depth = GetInt(p, "depth", 1);
                var node = state.GetNode(nodeId) ?? page.Document;
                return new JsonObject { ["node"] = BuildDomNodeJson(node, state, depth) };
            }

            case "resolveNode":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                var node = state.GetNode(nodeId);
                if (node is null)
                    throw new CdpCommandException(-32000, "No node with given id found");
                return new JsonObject
                {
                    ["object"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["subtype"] = "node",
                        ["objectId"] = $"node-{nodeId}",
                        ["description"] = node is DomElement el ? el.TagName : node.NodeName
                    }
                };
            }

            default:
                return new JsonObject();
        }
    }

    private static JsonArray RectToQuad(LayoutRect r) => new(
        (double)r.X, (double)r.Y,
        (double)(r.X + r.Width), (double)r.Y,
        (double)(r.X + r.Width), (double)(r.Y + r.Height),
        (double)r.X, (double)(r.Y + r.Height));

    private static JsonObject BuildDomNodeJson(DomNode node, CdpSessionState state, int depth)
    {
        var nodeId = state.GetOrAssignNodeId(node);
        var obj = new JsonObject
        {
            ["nodeId"] = nodeId,
            ["backendNodeId"] = nodeId,
            ["nodeType"] = (int)node.NodeType,
            ["nodeName"] = node.NodeName,
            ["localName"] = node is DomElement e ? e.TagName : "",
            ["nodeValue"] = node is DomText t ? t.Data : (node is DomComment c ? c.Data : ""),
            ["childNodeCount"] = node.ChildNodes.Count
        };

        if (node is DomElement el)
        {
            var attrs = new JsonArray();
            foreach (var kv in el.Attributes)
            {
                attrs.Add((JsonNode?)JsonValue.Create(kv.Key));
                attrs.Add((JsonNode?)JsonValue.Create(kv.Value));
            }
            obj["attributes"] = attrs;
        }

        if (node is DomDocument doc)
        {
            obj["documentURL"] = doc.Url ?? "about:blank";
            obj["baseURL"] = doc.Url ?? "about:blank";
        }

        if (depth != 0 && node.ChildNodes.Count > 0)
        {
            var nextDepth = depth < 0 ? -1 : depth - 1;
            var children = new JsonArray();
            foreach (var child in node.ChildNodes)
            {
                children.Add((JsonNode?)BuildDomNodeJson(child, state, nextDepth));
            }
            obj["children"] = children;
        }

        return obj;
    }

    private static async Task HandleInputCommandAsync(BrowserPage page, string cmd, JsonElement p, CancellationToken ct)
    {
        switch (cmd)
        {
            case "dispatchMouseEvent":
            {
                var type = GetString(p, "type") ?? "";
                var x = (float)GetDouble(p, "x", 0);
                var y = (float)GetDouble(p, "y", 0);
                if (type is "mouseReleased" or "mousePressed")
                {
                    if (type == "mouseReleased")
                    {
                        await page.ClickAtAsync(x, y, ct).ConfigureAwait(false);
                    }
                }
                break;
            }

            case "dispatchKeyEvent":
            {
                var type = GetString(p, "type") ?? "";
                if (type is "keyDown" or "rawKeyDown" or "char")
                {
                    var key = GetString(p, "key") ?? GetString(p, "text") ?? "";
                    if (!string.IsNullOrEmpty(key))
                    {
                        await page.PressKeyAsync(key, target: null, ct).ConfigureAwait(false);
                    }
                }
                break;
            }

            case "insertText":
            {
                var text = GetString(p, "text") ?? "";
                foreach (var ch in text)
                {
                    await page.PressKeyAsync(ch.ToString(), target: null, ct).ConfigureAwait(false);
                }
                break;
            }
        }
    }

    private JsonObject HandleNetworkCommand(BrowserPage page, string cmd, JsonElement p)
    {
        switch (cmd)
        {
            case "getCookies":
            case "getAllCookies":
            {
                var arr = new JsonArray();
                IReadOnlyList<BrowserCookie> cookies;
                if (cmd == "getCookies" && Uri.TryCreate(page.Url, UriKind.Absolute, out var pageUri))
                {
                    cookies = _context.Cookies.GetCookies(pageUri);
                }
                else
                {
                    cookies = _context.Cookies.GetAllCookies();
                }

                foreach (var c in cookies)
                {
                    arr.Add((JsonNode?)new JsonObject
                    {
                        ["name"] = c.Name,
                        ["value"] = c.Value,
                        ["domain"] = c.Domain,
                        ["path"] = c.Path,
                        ["secure"] = c.Secure,
                        ["httpOnly"] = c.HttpOnly,
                        ["expires"] = c.Expires.HasValue ? c.Expires.Value.ToUnixTimeSeconds() : -1
                    });
                }
                return new JsonObject { ["cookies"] = arr };
            }

            case "setCookie":
            {
                var ok = TrySetCookie(p, page.Url);
                return new JsonObject { ["success"] = ok };
            }

            case "setCookies":
            {
                if (p.TryGetProperty("cookies", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var cEl in cArr.EnumerateArray())
                    {
                        TrySetCookie(cEl, page.Url);
                    }
                }
                return new JsonObject();
            }

            case "deleteCookies":
            {
                var name = GetString(p, "name");
                var domain = GetString(p, "domain");
                var path = GetString(p, "path");
                if (!string.IsNullOrEmpty(name))
                {
                    _context.Cookies.DeleteCookies(name, domain, path);
                }
                return new JsonObject();
            }

            case "clearBrowserCookies":
                _context.Cookies.Clear();
                return new JsonObject();

            case "setExtraHTTPHeaders":
            {
                if (p.TryGetProperty("headers", out var hEl) && hEl.ValueKind == JsonValueKind.Object)
                {
                    var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in hEl.EnumerateObject())
                    {
                        dict[prop.Name] = prop.Value.GetString() ?? "";
                    }
                    page.SetExtraHeaders(dict);
                }
                return new JsonObject();
            }

            case "setUserAgentOverride":
            {
                var ua = GetString(p, "userAgent");
                if (!string.IsNullOrWhiteSpace(ua))
                {
                    page.SetUserAgent(ua);
                }
                return new JsonObject();
            }

            default:
                return new JsonObject();
        }
    }

    private bool TrySetCookie(JsonElement p, string currentUrl)
    {
        var name = GetString(p, "name");
        var value = GetString(p, "value") ?? "";
        if (string.IsNullOrWhiteSpace(name)) return false;

        var domain = GetString(p, "domain") ?? "";
        var path = GetString(p, "path") ?? "/";
        var secure = GetBool(p, "secure");
        var httpOnly = GetBool(p, "httpOnly");
        DateTimeOffset? expires = null;
        if (p.TryGetProperty("expires", out var expEl) && expEl.ValueKind == JsonValueKind.Number)
        {
            var secs = expEl.GetDouble();
            if (secs > 0)
                expires = DateTimeOffset.FromUnixTimeSeconds((long)secs);
        }

        Uri? uri = null;
        var urlStr = GetString(p, "url") ?? currentUrl;
        if (Uri.TryCreate(urlStr, UriKind.Absolute, out var parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            uri = parsed;
        }

        _context.Cookies.SetCookie(new BrowserCookie(name, value, domain, path, secure, httpOnly, expires), uri);
        return true;
    }

    private static void HandleEmulationCommand(BrowserPage page, string cmd, JsonElement p)
    {
        switch (cmd)
        {
            case "setDeviceMetricsOverride":
                var width = GetInt(p, "width", page.ViewportWidth);
                var height = GetInt(p, "height", page.ViewportHeight);
                if (width > 0 && height > 0)
                {
                    page.SetViewport(width, height);
                }
                break;

            case "setUserAgentOverride":
                var ua = GetString(p, "userAgent");
                if (!string.IsNullOrWhiteSpace(ua))
                {
                    page.SetUserAgent(ua);
                }
                break;
        }
    }

    private static string BuildUniqueSelector(DomElement element)
    {
        var parts = new List<string>();
        DomElement? current = element;
        while (current is not null)
        {
            if (current.ParentElement is null)
            {
                parts.Add(current.TagName);
                break;
            }

            var index = 1;
            foreach (var sibling in current.ParentElement.ElementChildren)
            {
                if (ReferenceEquals(sibling, current)) break;
                index++;
            }
            parts.Add($"{current.TagName}:nth-child({index})");
            current = current.ParentElement;
        }
        parts.Reverse();
        return string.Join(" > ", parts);
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool GetBool(JsonElement el, string prop, bool defaultValue = false)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return defaultValue;
    }

    private static int GetInt(JsonElement el, string prop, int defaultValue)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt32(out var i)) return i;
            return (int)v.GetDouble();
        }
        return defaultValue;
    }

    private static double GetDouble(JsonElement el, string prop, double defaultValue) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : defaultValue;

    private sealed class CdpCommandException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }

    private sealed class CdpSessionState
    {
        private int _nextNodeId = 1;
        private int _nextObjectId = 1;
        private readonly Dictionary<DomNode, int> _nodeToId = [];
        private readonly Dictionary<int, DomNode> _idToNode = [];
        private readonly Dictionary<string, JsValue> _objects = new(StringComparer.Ordinal);

        public bool PageEnabled { get; set; }
        public bool RuntimeEnabled { get; set; }
        public bool DomEnabled { get; set; }

        public int GetOrAssignNodeId(DomNode node)
        {
            if (_nodeToId.TryGetValue(node, out var existing))
                return existing;
            var id = _nextNodeId++;
            _nodeToId[node] = id;
            _idToNode[id] = node;
            return id;
        }

        public DomNode? GetNode(int nodeId) =>
            _idToNode.TryGetValue(nodeId, out var node) ? node : null;

        public void ClearNodeIds()
        {
            _nodeToId.Clear();
            _idToNode.Clear();
            _nextNodeId = 1;
        }

        public string RegisterObject(JsValue value)
        {
            var id = $"obj-{_nextObjectId++}";
            _objects[id] = value;
            return id;
        }
    }

    private sealed class CdpClientConnection(string id, WebSocketConnection ws, BrowserPage? fixedPage) : IAsyncDisposable
    {
        public string Id { get; } = id;
        public WebSocketConnection WebSocket { get; } = ws;
        public BrowserPage? FixedPage { get; } = fixedPage;
        public ConcurrentDictionary<string, string> AttachedSessions { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, CdpSessionState> SessionStates { get; } = new(StringComparer.Ordinal);

        public CdpSessionState GetOrCreateSessionState(string key) =>
            SessionStates.GetOrAdd(key, static _ => new CdpSessionState());

        public Task SendResultAsync(long cmdId, string? sessionId, JsonObject result, CancellationToken ct)
        {
            var msg = new JsonObject
            {
                ["id"] = cmdId,
                ["result"] = result
            };
            if (!string.IsNullOrEmpty(sessionId))
                msg["sessionId"] = sessionId;
            return WebSocket.SendTextAsync(msg.ToJsonString(), ct);
        }

        public Task SendErrorAsync(long cmdId, string? sessionId, int code, string message, CancellationToken ct)
        {
            var msg = new JsonObject
            {
                ["id"] = cmdId,
                ["error"] = new JsonObject
                {
                    ["code"] = code,
                    ["message"] = message
                }
            };
            if (!string.IsNullOrEmpty(sessionId))
                msg["sessionId"] = sessionId;
            return WebSocket.SendTextAsync(msg.ToJsonString(), ct);
        }

        public Task SendEventAsync(string? sessionId, string method, JsonObject @params, CancellationToken ct)
        {
            var msg = new JsonObject
            {
                ["method"] = method,
                ["params"] = @params
            };
            if (!string.IsNullOrEmpty(sessionId))
                msg["sessionId"] = sessionId;
            return WebSocket.SendTextAsync(msg.ToJsonString(), ct);
        }

        public ValueTask DisposeAsync() => WebSocket.DisposeAsync();
    }
}
