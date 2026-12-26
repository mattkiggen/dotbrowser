using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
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
    private readonly ConcurrentDictionary<string, BrowserContext> _contexts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _pageToContext = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CdpClientConnection> _connections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FetchInterceptorRegistration> _fetchRegistrations = new(StringComparer.Ordinal);
    private readonly RawHttpServer _httpServer;
    private long _nextFetchRequestId;

    public CdpServer(string host = "127.0.0.1", int port = 9222, BrowserContext? context = null, ServerSecurityOptions? security = null)
    {
        Host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host;
        _context = context ?? new BrowserContext();
        _ownsContext = context is null;
        _contexts[_context.Id] = _context;
        foreach (var p in _context.Pages)
        {
            _pageToContext[p.Id] = _context.Id;
        }
        _httpServer = new RawHttpServer(Host, port, HandleHttpRequestAsync, security);
    }

    public string Host { get; }
    public int Port => _httpServer.Port;
    public bool IsRunning => _httpServer.IsRunning;
    public bool IsTls => _httpServer.IsTls;
    public BrowserContext Context => _context;
    public string WebSocketUrl => $"{_httpServer.WsScheme}://{FormatHostForUrl(Host)}:{Port}/devtools/browser/{_browserId}";

    public Task StartAsync(CancellationToken ct = default)
    {
        _ = ct;
        if (_context.Pages.Count == 0)
        {
            var p = _context.NewPage();
            _pageToContext[p.Id] = _context.Id;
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
        _fetchRegistrations.Clear();
        await _httpServer.StopAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        foreach (var kv in _contexts)
        {
            if (kv.Key == _context.Id && !_ownsContext) continue;
            try { kv.Value.Dispose(); } catch { }
        }
        _contexts.Clear();
        _pageToContext.Clear();
    }

    private static string FormatHostForUrl(string host) =>
        host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;

    private BrowserContext CreateIsolatedContext()
    {
        var opts = new BrowserOptions
        {
            ViewportWidth = _context.Options.ViewportWidth,
            ViewportHeight = _context.Options.ViewportHeight,
            JavaScriptEnabled = _context.Options.JavaScriptEnabled,
            UserAgent = _context.Options.UserAgent,
            Timeout = _context.Options.Timeout,
            AllowFileUrls = _context.Options.AllowFileUrls,
            BlockPrivateIps = _context.Options.BlockPrivateIps,
            MaxResponseBytes = _context.Options.MaxResponseBytes,
            MaxDomNodes = _context.Options.MaxDomNodes,
            ProxyUrl = _context.Options.ProxyUrl,
            ExtraHeaders = new Dictionary<string, string>(_context.Options.ExtraHeaders, StringComparer.OrdinalIgnoreCase),
            BlockedResourceTypes = new HashSet<string>(_context.Options.BlockedResourceTypes, StringComparer.OrdinalIgnoreCase)
        };
        var ctx = new BrowserContext(opts);
        _contexts[ctx.Id] = ctx;
        return ctx;
    }

    private (BrowserContext Context, BrowserPage Page)? FindPage(string? pageId)
    {
        if (string.IsNullOrEmpty(pageId)) return null;
        if (_pageToContext.TryGetValue(pageId, out var ctxId) &&
            _contexts.TryGetValue(ctxId, out var knownCtx))
        {
            var p = knownCtx.GetPage(pageId);
            if (p is not null) return (knownCtx, p);
        }

        foreach (var kv in _contexts)
        {
            var p = kv.Value.GetPage(pageId);
            if (p is not null)
            {
                _pageToContext[pageId] = kv.Key;
                return (kv.Value, p);
            }
        }
        return null;
    }

    private List<(BrowserContext Context, BrowserPage Page)> GetAllPages()
    {
        var result = new List<(BrowserContext, BrowserPage)>();
        foreach (var kv in _contexts)
        {
            foreach (var p in kv.Value.Pages)
            {
                _pageToContext[p.Id] = kv.Key;
                result.Add((kv.Value, p));
            }
        }
        return result;
    }

    private BrowserPage CreatePageInContext(BrowserContext ctx)
    {
        var page = ctx.NewPage();
        _pageToContext[page.Id] = ctx.Id;
        return page;
    }

    private bool ClosePageById(string pageId)
    {
        var found = FindPage(pageId);
        if (found is null) return false;
        _pageToContext.TryRemove(pageId, out _);
        return found.Value.Context.ClosePage(pageId);
    }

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
                await RunWebSocketSessionAsync(ws, fixedPage: null, fixedContext: null, ct).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/devtools/page/", StringComparison.OrdinalIgnoreCase))
            {
                var pageId = path["/devtools/page/".Length..];
                var found = FindPage(pageId);
                if (found is null)
                {
                    await ctx.SendTextAsync(404, $"No such target id: {pageId}", ct: ct).ConfigureAwait(false);
                    return;
                }
                var ws = await ctx.AcceptWebSocketAsync(ct).ConfigureAwait(false);
                await RunWebSocketSessionAsync(ws, fixedPage: found.Value.Page, fixedContext: found.Value.Context, ct).ConfigureAwait(false);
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
                var newPage = CreatePageInContext(_context);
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
            var closed = ClosePageById(id);
            if (closed)
                await ctx.SendTextAsync(200, "Target is closing", ct: ct).ConfigureAwait(false);
            else
                await ctx.SendTextAsync(404, $"No such target id: {id}", ct: ct).ConfigureAwait(false);
            return;
        }

        if (path.StartsWith("/json/activate/", StringComparison.OrdinalIgnoreCase))
        {
            var id = path["/json/activate/".Length..];
            var found = FindPage(id);
            if (found is not null)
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
        foreach (var (_, page) in GetAllPages())
        {
            arr.Add((JsonNode?)BuildTargetInfoJsonObject(page));
        }
        return arr.ToJsonString();
    }

    private JsonObject BuildTargetInfoJsonObject(BrowserPage page)
    {
        var host = FormatHostForUrl(Host);
        var wsUrl = $"{_httpServer.WsScheme}://{host}:{Port}/devtools/page/{page.Id}";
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
        string[] names = ["Browser", "Target", "Page", "Runtime", "DOM", "Input", "Network", "Emulation", "Fetch", "Security", "Log"];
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

    private async Task RunWebSocketSessionAsync(
        WebSocketConnection ws,
        BrowserPage? fixedPage,
        BrowserContext? fixedContext,
        CancellationToken ct)
    {
        var connId = Guid.NewGuid().ToString("N");
        var conn = new CdpClientConnection(connId, ws, fixedPage, fixedContext);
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

                    if (HasActiveFetchForConnection(connId) &&
                        method is "Page.navigate" or "Page.reload" or "Page.setDocumentContent" or "Target.createTarget")
                    {
                        var clonedParams = parameters;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await DispatchCommandAsync(conn, id, method, sessionId, clonedParams, ct).ConfigureAwait(false);
                            }
                            catch { }
                        }, ct);
                    }
                    else
                    {
                        await DispatchCommandAsync(conn, id, method, sessionId, parameters, ct).ConfigureAwait(false);
                    }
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
            conn.CancelAllPendingFetches();
            DetachConnectionFetchInterceptors(connId);
            _connections.TryRemove(connId, out _);
            await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    private bool HasActiveFetchForConnection(string connId)
    {
        foreach (var kv in _fetchRegistrations)
        {
            if (kv.Value.Connection.Id == connId) return true;
        }
        return false;
    }

    private void DetachConnectionFetchInterceptors(string connId)
    {
        var keys = _fetchRegistrations.Where(kv => kv.Value.Connection.Id == connId).Select(kv => kv.Key).ToList();
        foreach (var k in keys)
        {
            if (_fetchRegistrations.TryRemove(k, out var reg))
            {
                UpdateContextInterceptor(reg.Context);
            }
        }
    }

    private void UpdateContextInterceptor(BrowserContext context)
    {
        var hasAny = _fetchRegistrations.Values.Any(r => r.Context.Id == context.Id);
        if (!hasAny)
        {
            context.Network.RequestInterceptor = null;
            return;
        }

        context.Network.RequestInterceptor = async (req, ct) =>
        {
            FetchInterceptorRegistration? matched = null;
            foreach (var reg in _fetchRegistrations.Values)
            {
                if (reg.Context.Id == context.Id && reg.Matches(req))
                {
                    matched = reg;
                    break;
                }
            }

            if (matched is null) return null;

            var reqId = $"interception-{Interlocked.Increment(ref _nextFetchRequestId)}";
            var tcs = new TaskCompletionSource<InterceptedResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
            matched.Connection.PendingFetches[reqId] = tcs;

            var headersObj = new JsonObject();
            foreach (var kv in req.Headers)
            {
                headersObj[kv.Key] = kv.Value;
            }

            var reqObj = new JsonObject
            {
                ["url"] = req.Url,
                ["method"] = req.Method,
                ["headers"] = headersObj
            };
            if (req.PostData is not null)
            {
                reqObj["postData"] = req.PostData;
            }

            var pausedParams = new JsonObject
            {
                ["requestId"] = reqId,
                ["request"] = reqObj,
                ["frameId"] = matched.FrameId,
                ["resourceType"] = MapCdpResourceType(req.ResourceType)
            };

            try
            {
                await matched.Connection.SendEventAsync(matched.SessionId, "Fetch.requestPaused", pausedParams, ct).ConfigureAwait(false);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
            finally
            {
                matched.Connection.PendingFetches.TryRemove(reqId, out _);
            }
        };
    }

    private static string MapCdpResourceType(string resourceType) => resourceType.ToLowerInvariant() switch
    {
        "document" => "Document",
        "stylesheet" => "Stylesheet",
        "script" => "Script",
        "image" => "Image",
        "font" => "Font",
        "media" => "Media",
        "xhr" or "fetch" => "XHR",
        _ => "Other"
    };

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

            if (domain == "Browser")
            {
                var result = HandleBrowserCommand(cmd);
                await conn.SendResultAsync(id, sessionId, result, ct).ConfigureAwait(false);
                return;
            }

            if (domain == "Target")
            {
                await HandleTargetCommandAsync(conn, id, sessionId, cmd, p, ct).ConfigureAwait(false);
                return;
            }

            var resolved = ResolveTarget(conn, sessionId);
            if (resolved is null && cmd != "enable" && cmd != "disable")
            {
                await conn.SendErrorAsync(id, sessionId, -32000, "No target page attached for session.", ct).ConfigureAwait(false);
                return;
            }

            var page = resolved?.Page;
            var pageCtx = resolved?.Context ?? _context;
            var sessionState = conn.GetOrCreateSessionState(sessionId ?? page?.Id ?? "");

            switch (domain)
            {
                case "Page":
                    await HandlePageCommandAsync(conn, id, sessionId, page!, sessionState, cmd, p, ct).ConfigureAwait(false);
                    return;

                case "Runtime":
                    await HandleRuntimeCommandAsync(conn, id, sessionId, page!, sessionState, cmd, p, ct).ConfigureAwait(false);
                    return;

                case "DOM":
                    var domResult = await HandleDomCommandAsync(page!, sessionState, cmd, p, ct).ConfigureAwait(false);
                    await conn.SendResultAsync(id, sessionId, domResult, ct).ConfigureAwait(false);
                    return;

                case "Input":
                    await HandleInputCommandAsync(page!, cmd, p, ct).ConfigureAwait(false);
                    await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                    return;

                case "Network":
                    var netResult = HandleNetworkCommand(pageCtx, page!, cmd, p);
                    await conn.SendResultAsync(id, sessionId, netResult, ct).ConfigureAwait(false);
                    return;

                case "Emulation":
                    HandleEmulationCommand(page!, cmd, p);
                    await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                    return;

                case "Fetch":
                    var fetchResult = HandleFetchCommand(conn, sessionId, pageCtx, page!, cmd, p);
                    await conn.SendResultAsync(id, sessionId, fetchResult, ct).ConfigureAwait(false);
                    return;

                case "Security":
                    await HandleSecurityCommandAsync(conn, id, sessionId, page!, cmd, p, ct).ConfigureAwait(false);
                    return;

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

    private async Task HandleSecurityCommandAsync(
        CdpClientConnection conn,
        long id,
        string? sessionId,
        BrowserPage page,
        string cmd,
        JsonElement p,
        CancellationToken ct)
    {
        switch (cmd)
        {
            case "setIgnoreCertificateErrors":
            {
                var ignore = p.ValueKind == JsonValueKind.Object &&
                             p.TryGetProperty("ignore", out var igEl) &&
                             igEl.ValueKind == JsonValueKind.True;
                foreach (var ctx in _contexts.Values)
                {
                    ctx.Network.SetIgnoreCertificateErrors(ignore);
                }
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;
            }

            case "enable":
            {
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                var isHttps = page.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                var securityState = !isHttps
                    ? (page.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "insecure" : "neutral")
                    : (page.TlsInfo is { IsValid: false } ? "insecure" : "secure");
                await conn.SendEventAsync(sessionId, "Security.securityStateChanged", new JsonObject
                {
                    ["securityState"] = securityState,
                    ["schemeIsCryptographic"] = isHttps,
                    ["summary"] = page.TlsInfo is { } ti
                        ? $"{ti.Protocol} {ti.CipherSuite} ({ti.Subject})"
                        : (isHttps ? "HTTPS connection" : "Non-HTTPS connection")
                }, ct).ConfigureAwait(false);
                return;
            }

            default:
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;
        }
    }

    private (BrowserContext Context, BrowserPage Page)? ResolveTarget(CdpClientConnection conn, string? sessionId)
    {
        if (!string.IsNullOrEmpty(sessionId) && conn.AttachedSessions.TryGetValue(sessionId, out var attachedPageId))
            return FindPage(attachedPageId);
        if (conn.FixedPage is not null && conn.FixedContext is not null)
            return (conn.FixedContext, conn.FixedPage);
        var all = GetAllPages();
        return all.Count > 0 ? all[0] : null;
    }

    private JsonObject HandleBrowserCommand(string cmd) => cmd switch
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
            case "createBrowserContext":
            {
                var isolated = CreateIsolatedContext();
                await conn.SendResultAsync(id, sessionId, new JsonObject
                {
                    ["browserContextId"] = isolated.Id
                }, ct).ConfigureAwait(false);
                return;
            }

            case "disposeBrowserContext":
            {
                var ctxId = GetString(p, "browserContextId");
                if (!string.IsNullOrEmpty(ctxId) && ctxId != _context.Id &&
                    _contexts.TryRemove(ctxId, out var disposedCtx))
                {
                    foreach (var pg in disposedCtx.Pages)
                    {
                        _pageToContext.TryRemove(pg.Id, out _);
                        await conn.SendEventAsync(null, "Target.targetDestroyed", new JsonObject { ["targetId"] = pg.Id }, ct).ConfigureAwait(false);
                    }
                    disposedCtx.Dispose();
                }
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;
            }

            case "getBrowserContexts":
            {
                var arr = new JsonArray();
                foreach (var kv in _contexts)
                {
                    if (kv.Key != _context.Id)
                    {
                        arr.Add((JsonNode?)JsonValue.Create(kv.Key));
                    }
                }
                await conn.SendResultAsync(id, sessionId, new JsonObject
                {
                    ["browserContextIds"] = arr
                }, ct).ConfigureAwait(false);
                return;
            }

            case "getTargets":
            {
                var infos = new JsonArray();
                foreach (var (ctx, page) in GetAllPages())
                {
                    infos.Add((JsonNode?)BuildTargetDescriptor(ctx, page, conn));
                }
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["targetInfos"] = infos }, ct).ConfigureAwait(false);
                return;
            }

            case "getTargetInfo":
            {
                var tid = GetString(p, "targetId");
                var target = !string.IsNullOrEmpty(tid) ? FindPage(tid) : ResolveTarget(conn, sessionId);
                if (target is null)
                    throw new CdpCommandException(-32602, "No target with given id found");
                await conn.SendResultAsync(id, sessionId, new JsonObject
                {
                    ["targetInfo"] = BuildTargetDescriptor(target.Value.Context, target.Value.Page, conn)
                }, ct).ConfigureAwait(false);
                return;
            }

            case "createTarget":
            {
                var url = GetString(p, "url");
                var ctxId = GetString(p, "browserContextId");
                BrowserContext targetCtx = _context;
                if (!string.IsNullOrEmpty(ctxId) && _contexts.TryGetValue(ctxId, out var matchedCtx))
                {
                    targetCtx = matchedCtx;
                }

                var width = GetInt(p, "width", targetCtx.Options.ViewportWidth);
                var height = GetInt(p, "height", targetCtx.Options.ViewportHeight);
                var page = CreatePageInContext(targetCtx);
                page.SetViewport(width, height);
                if (!string.IsNullOrWhiteSpace(url) && !url.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
                {
                    try { await page.NavigateAsync(url, ct).ConfigureAwait(false); } catch { }
                }
                var targetInfo = BuildTargetDescriptor(targetCtx, page, conn);
                await conn.SendEventAsync(null, "Target.targetCreated", new JsonObject { ["targetInfo"] = targetInfo }, ct).ConfigureAwait(false);
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["targetId"] = page.Id }, ct).ConfigureAwait(false);
                return;
            }

            case "closeTarget":
            {
                var tid = GetString(p, "targetId");
                var ok = !string.IsNullOrEmpty(tid) && ClosePageById(tid);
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
                var found = FindPage(tid);
                if (found is null)
                    throw new CdpCommandException(-32602, $"No target with given id found: {tid}");

                var newSid = $"session-{Guid.NewGuid():N}";
                conn.AttachedSessions[newSid] = found.Value.Page.Id;
                var info = BuildTargetDescriptor(found.Value.Context, found.Value.Page, conn);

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
                    foreach (var (ctx, page) in GetAllPages())
                    {
                        await conn.SendEventAsync(null, "Target.targetCreated", new JsonObject
                        {
                            ["targetInfo"] = BuildTargetDescriptor(ctx, page, conn)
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
                    foreach (var (ctx, page) in GetAllPages())
                    {
                        var newSid = $"session-{Guid.NewGuid():N}";
                        conn.AttachedSessions[newSid] = page.Id;
                        await conn.SendEventAsync(null, "Target.attachedToTarget", new JsonObject
                        {
                            ["sessionId"] = newSid,
                            ["targetInfo"] = BuildTargetDescriptor(ctx, page, conn),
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

    private static JsonObject BuildTargetDescriptor(BrowserContext ctx, BrowserPage page, CdpClientConnection conn) => new()
    {
        ["targetId"] = page.Id,
        ["type"] = "page",
        ["title"] = page.Title ?? string.Empty,
        ["url"] = page.Url ?? "about:blank",
        ["attached"] = conn.AttachedSessions.Values.Contains(page.Id),
        ["canAccessOpener"] = false,
        ["browserContextId"] = ctx.Id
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

                await conn.SendEventAsync(sessionId, "Page.frameAttached", new JsonObject
                {
                    ["frameId"] = frameId,
                    ["parentFrameId"] = ""
                }, ct).ConfigureAwait(false);

                await conn.SendEventAsync(sessionId, "Page.frameStartedLoading", new JsonObject
                {
                    ["frameId"] = frameId
                }, ct).ConfigureAwait(false);

                string? errorText = null;
                try
                {
                    await page.NavigateAsync(url, ct).ConfigureAwait(false);
                    await ResetSessionAfterNavigationAsync(conn, sessionId, page, state, ct).ConfigureAwait(false);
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
                await ResetSessionAfterNavigationAsync(conn, sessionId, page, state, ct).ConfigureAwait(false);

                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                await EmitPageNavigationEventsAsync(conn, sessionId, page, loaderId, ct).ConfigureAwait(false);
                return;
            }

            case "setDocumentContent":
            {
                var html = GetString(p, "html") ?? "";
                var loaderId = Guid.NewGuid().ToString("N");
                await page.SetContentAsync(html, page.Url, ct).ConfigureAwait(false);
                await ResetSessionAfterNavigationAsync(conn, sessionId, page, state, ct).ConfigureAwait(false);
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
                await conn.SendResultAsync(id, sessionId, new JsonObject { ["executionContextId"] = state.ExecutionContextId }, ct).ConfigureAwait(false);
                return;
            }

            case "bringToFront":
            case "handleJavaScriptDialog":
            case "setLifecycleEventsEnabled":
            case "stopLoading":
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;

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
                    ["entries"] = new JsonArray((JsonNode?)entry)
                }, ct).ConfigureAwait(false);
                return;
            }

            case "close":
                ClosePageById(page.Id);
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;

            default:
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;
        }
    }

    private static async Task ResetSessionAfterNavigationAsync(
        CdpClientConnection conn,
        string? sessionId,
        BrowserPage page,
        CdpSessionState state,
        CancellationToken ct)
    {
        var oldCtxId = state.ExecutionContextId;
        state.ClearNodeIds();
        state.ClearObjects();
        var newCtxId = state.NextExecutionContext();

        if (state.RuntimeEnabled)
        {
            await conn.SendEventAsync(sessionId, "Runtime.executionContextDestroyed", new JsonObject
            {
                ["executionContextId"] = oldCtxId
            }, ct).ConfigureAwait(false);

            await EmitExecutionContextCreatedAsync(conn, sessionId, page, newCtxId, ct).ConfigureAwait(false);
        }
    }

    private static Task EmitExecutionContextCreatedAsync(
        CdpClientConnection conn,
        string? sessionId,
        BrowserPage page,
        int executionContextId,
        CancellationToken ct)
    {
        return conn.SendEventAsync(sessionId, "Runtime.executionContextCreated", new JsonObject
        {
            ["context"] = new JsonObject
            {
                ["id"] = executionContextId,
                ["origin"] = GetOrigin(page.Url),
                ["name"] = "",
                ["uniqueId"] = $"{page.Id}-{executionContextId}",
                ["auxData"] = new JsonObject
                {
                    ["isDefault"] = true,
                    ["type"] = "default",
                    ["frameId"] = page.Id
                }
            }
        }, ct);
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

        await conn.SendEventAsync(sessionId, "Page.lifecycleEvent", new JsonObject
        {
            ["frameId"] = page.Id,
            ["loaderId"] = loaderId,
            ["name"] = "DOMContentLoaded",
            ["timestamp"] = ts
        }, ct).ConfigureAwait(false);

        await conn.SendEventAsync(sessionId, "Page.domContentEventFired", new JsonObject
        {
            ["timestamp"] = ts
        }, ct).ConfigureAwait(false);

        await conn.SendEventAsync(sessionId, "Page.lifecycleEvent", new JsonObject
        {
            ["frameId"] = page.Id,
            ["loaderId"] = loaderId,
            ["name"] = "load",
            ["timestamp"] = ts
        }, ct).ConfigureAwait(false);

        await conn.SendEventAsync(sessionId, "Page.loadEventFired", new JsonObject
        {
            ["timestamp"] = ts
        }, ct).ConfigureAwait(false);

        await conn.SendEventAsync(sessionId, "Page.lifecycleEvent", new JsonObject
        {
            ["frameId"] = page.Id,
            ["loaderId"] = loaderId,
            ["name"] = "networkIdle",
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

    private async Task HandleRuntimeCommandAsync(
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
                state.RuntimeEnabled = true;
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                await EmitExecutionContextCreatedAsync(conn, sessionId, page, state.ExecutionContextId, ct).ConfigureAwait(false);
                return;

            case "disable":
                state.RuntimeEnabled = false;
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;

            case "evaluate":
            {
                var expr = GetString(p, "expression") ?? "";
                var objectGroup = GetString(p, "objectGroup");
                var returnByValue = GetBool(p, "returnByValue");
                var awaitPromise = GetBool(p, "awaitPromise");
                try
                {
                    var val = page.Evaluate(expr, awaitPromise);
                    await conn.SendResultAsync(id, sessionId, new JsonObject
                    {
                        ["result"] = ToRemoteObject(val, state, objectGroup, returnByValue)
                    }, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await conn.SendResultAsync(id, sessionId, BuildExceptionResult(ex.Message), ct).ConfigureAwait(false);
                }
                return;
            }

            case "callFunctionOn":
            {
                var fnDecl = GetString(p, "functionDeclaration") ?? "function(){}";
                var objectId = GetString(p, "objectId");
                var objectGroup = GetString(p, "objectGroup");
                var returnByValue = GetBool(p, "returnByValue");
                var awaitPromise = GetBool(p, "awaitPromise");

                var thisExpr = "null";
                if (!string.IsNullOrEmpty(objectId))
                {
                    var domNode = state.GetObjectNode(objectId);
                    if (domNode is DomElement el)
                    {
                        var sel = BuildUniqueSelector(el);
                        thisExpr = $"document.querySelector({JsonValue.Create(sel)!.ToJsonString()})";
                    }
                    else if (domNode is DomDocument)
                    {
                        thisExpr = "document";
                    }
                    else if (state.TryGetObject(objectId, out var targetVal))
                    {
                        thisExpr = JsValueToJsLiteral(targetVal);
                    }
                }

                var argsExprs = new List<string>();
                if (p.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var arg in argsEl.EnumerateArray())
                    {
                        if (arg.TryGetProperty("objectId", out var argObjIdEl) && argObjIdEl.ValueKind == JsonValueKind.String)
                        {
                            var argObjId = argObjIdEl.GetString()!;
                            var argNode = state.GetObjectNode(argObjId);
                            if (argNode is DomElement argEl)
                            {
                                var sel = BuildUniqueSelector(argEl);
                                argsExprs.Add($"document.querySelector({JsonValue.Create(sel)!.ToJsonString()})");
                                continue;
                            }
                            if (argNode is DomDocument)
                            {
                                argsExprs.Add("document");
                                continue;
                            }
                            if (state.TryGetObject(argObjId, out var argVal))
                            {
                                argsExprs.Add(JsValueToJsLiteral(argVal));
                                continue;
                            }
                        }

                        if (arg.TryGetProperty("value", out var vEl))
                        {
                            argsExprs.Add(vEl.GetRawText());
                        }
                        else if (arg.TryGetProperty("unserializableValue", out var uvEl))
                        {
                            argsExprs.Add(uvEl.GetString() ?? "undefined");
                        }
                        else
                        {
                            argsExprs.Add("undefined");
                        }
                    }
                }

                var script = $"({fnDecl}).call({thisExpr}{(argsExprs.Count > 0 ? ", " + string.Join(", ", argsExprs) : "")})";
                try
                {
                    var val = page.Evaluate(script, awaitPromise);
                    await conn.SendResultAsync(id, sessionId, new JsonObject
                    {
                        ["result"] = ToRemoteObject(val, state, objectGroup, returnByValue)
                    }, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await conn.SendResultAsync(id, sessionId, BuildExceptionResult(ex.Message), ct).ConfigureAwait(false);
                }
                return;
            }

            case "getProperties":
            {
                var objectId = GetString(p, "objectId") ?? "";
                var ownProperties = GetBool(p, "ownProperties", true);
                var resultArr = new JsonArray();

                if (state.GetObjectNode(objectId) is DomNode node)
                {
                    resultArr.Add((JsonNode?)PropertyDescriptor("nodeName", ToRemoteObject(JsValue.FromString(node.NodeName), state)));
                    resultArr.Add((JsonNode?)PropertyDescriptor("nodeType", ToRemoteObject(JsValue.FromNumber((int)node.NodeType), state)));
                    if (node is DomElement el)
                    {
                        resultArr.Add((JsonNode?)PropertyDescriptor("tagName", ToRemoteObject(JsValue.FromString(el.UpperTagName), state)));
                        resultArr.Add((JsonNode?)PropertyDescriptor("id", ToRemoteObject(JsValue.FromString(el.Id), state)));
                        resultArr.Add((JsonNode?)PropertyDescriptor("className", ToRemoteObject(JsValue.FromString(el.ClassName), state)));
                    }
                    resultArr.Add((JsonNode?)PropertyDescriptor("textContent", ToRemoteObject(JsValue.FromString(node.TextContent), state)));
                }
                else if (state.TryGetObject(objectId, out var targetVal) && targetVal.ObjectValue is { } jsObj)
                {
                    var keys = ownProperties ? jsObj.OwnEnumerableKeys() : jsObj.AllEnumerableKeys();
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var key in keys)
                    {
                        if (!seen.Add(key)) continue;
                        var propVal = jsObj.GetProperty(key);
                        resultArr.Add((JsonNode?)PropertyDescriptor(key, ToRemoteObject(propVal, state), isOwn: jsObj.HasOwnProperty(key)));
                    }
                    if (jsObj is JsArray jsArr && !seen.Contains("length"))
                    {
                        resultArr.Add((JsonNode?)PropertyDescriptor("length", ToRemoteObject(JsValue.FromNumber(jsArr.Length), state), enumerable: false));
                    }
                }

                await conn.SendResultAsync(id, sessionId, new JsonObject { ["result"] = resultArr }, ct).ConfigureAwait(false);
                return;
            }

            case "releaseObject":
            {
                var objectId = GetString(p, "objectId");
                if (!string.IsNullOrEmpty(objectId))
                {
                    state.ReleaseObject(objectId);
                }
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;
            }

            case "releaseObjectGroup":
            {
                var objectGroup = GetString(p, "objectGroup");
                if (!string.IsNullOrEmpty(objectGroup))
                {
                    state.ReleaseObjectGroup(objectGroup);
                }
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;
            }

            default:
                await conn.SendResultAsync(id, sessionId, new JsonObject(), ct).ConfigureAwait(false);
                return;
        }
    }

    private static JsonObject PropertyDescriptor(string name, JsonObject value, bool isOwn = true, bool enumerable = true) => new()
    {
        ["name"] = name,
        ["value"] = value,
        ["writable"] = true,
        ["enumerable"] = enumerable,
        ["configurable"] = true,
        ["isOwn"] = isOwn
    };

    private static JsonObject BuildExceptionResult(string message) => new()
    {
        ["result"] = new JsonObject
        {
            ["type"] = "object",
            ["subtype"] = "error",
            ["description"] = message
        },
        ["exceptionDetails"] = new JsonObject
        {
            ["exceptionId"] = 1,
            ["text"] = message,
            ["lineNumber"] = 0,
            ["columnNumber"] = 0
        }
    };

    private static string JsValueToJsLiteral(JsValue val)
    {
        switch (val.Kind)
        {
            case JsValueKind.Undefined:
                return "undefined";
            case JsValueKind.Null:
                return "null";
            case JsValueKind.Boolean:
                return val.BooleanValue ? "true" : "false";
            case JsValueKind.Number:
                if (double.IsNaN(val.NumberValue)) return "NaN";
                if (double.IsPositiveInfinity(val.NumberValue)) return "Infinity";
                if (double.IsNegativeInfinity(val.NumberValue)) return "-Infinity";
                return val.NumberValue.ToString(CultureInfo.InvariantCulture);
            case JsValueKind.String:
                return JsonValue.Create(val.StringValue ?? string.Empty)!.ToJsonString();
            case JsValueKind.Array:
            case JsValueKind.Object:
                return JsValueToJsonNode(val, [])?.ToJsonString() ?? "null";
            default:
                return "undefined";
        }
    }

    private static JsonObject ToRemoteObject(
        JsValue val,
        CdpSessionState state,
        string? objectGroup = null,
        bool returnByValue = false)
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
                    ["objectId"] = state.RegisterObject(val, objectGroup),
                    ["description"] = val.ToJsString()
                };

            case JsValueKind.Array:
            case JsValueKind.Object:
            default:
            {
                var obj = new JsonObject
                {
                    ["type"] = "object",
                    ["objectId"] = state.RegisterObject(val, objectGroup)
                };
                if (val.Kind == JsValueKind.Array)
                {
                    obj["subtype"] = "array";
                    obj["className"] = "Array";
                }
                else if (val.Kind == JsValueKind.Object && val.ObjectValue?.ClassName == "Promise")
                {
                    obj["subtype"] = "promise";
                    obj["className"] = "Promise";
                    obj["description"] = "Promise";
                    return obj;
                }
                else
                {
                    obj["className"] = val.ObjectValue?.ClassName ?? "Object";
                }

                var converted = JsValueToJsonNode(val, []);
                if (converted is not null && (returnByValue || val.Kind is JsValueKind.Array or JsValueKind.Object))
                {
                    obj["value"] = converted;
                }
                else
                {
                    obj["description"] = val.ToJsString();
                }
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

    private async Task<JsonObject> HandleDomCommandAsync(
        BrowserPage page,
        CdpSessionState state,
        string cmd,
        JsonElement p,
        CancellationToken ct)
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
                var node = ResolveDomNode(state, p) ?? page.Document;
                var html = HtmlSerializer.SerializeOuterHtml(node);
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

            case "setNodeValue":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                var value = GetString(p, "value") ?? "";
                var node = state.GetNode(nodeId);
                if (node is DomText textNode)
                    textNode.Data = value;
                else if (node is DomComment commentNode)
                    commentNode.Data = value;
                return new JsonObject();
            }

            case "removeNode":
            {
                var nodeId = GetInt(p, "nodeId", 0);
                var node = state.GetNode(nodeId);
                node?.Remove();
                return new JsonObject();
            }

            case "scrollIntoViewIfNeeded":
            {
                if (ResolveDomNode(state, p) is DomElement el)
                {
                    var tree = page.RenderLayout();
                    var rect = tree.GetBoundingRect(el);
                    if (rect.Width > 0 || rect.Height > 0)
                    {
                        await page.ScrollAsync(0, rect.Y, target: null, ct).ConfigureAwait(false);
                    }
                }
                return new JsonObject();
            }

            case "getBoxModel":
            {
                if (ResolveDomNode(state, p) is not DomElement el)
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
                if (ResolveDomNode(state, p) is DomElement el)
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
                var depth = GetInt(p, "depth", 1);
                var node = ResolveDomNode(state, p) ?? page.Document;
                return new JsonObject { ["node"] = BuildDomNodeJson(node, state, depth) };
            }

            case "resolveNode":
            {
                var node = ResolveDomNode(state, p);
                if (node is null)
                    throw new CdpCommandException(-32000, "No node with given id found");

                var objectGroup = GetString(p, "objectGroup");
                var objectId = state.RegisterObjectNode(node, objectGroup);
                return new JsonObject
                {
                    ["object"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["subtype"] = "node",
                        ["className"] = node is DomElement el ? $"HTML{char.ToUpperInvariant(el.TagName[0])}{el.TagName[1..]}Element" : "Node",
                        ["objectId"] = objectId,
                        ["description"] = node is DomElement e ? e.TagName : node.NodeName
                    }
                };
            }

            case "requestNode":
            {
                var objectId = GetString(p, "objectId") ?? "";
                var node = state.GetObjectNode(objectId);
                if (node is null)
                    throw new CdpCommandException(-32000, "Could not find node with given object id");
                return new JsonObject { ["nodeId"] = state.GetOrAssignNodeId(node) };
            }

            default:
                return new JsonObject();
        }
    }

    private static DomNode? ResolveDomNode(CdpSessionState state, JsonElement p)
    {
        var objectId = GetString(p, "objectId");
        if (!string.IsNullOrEmpty(objectId))
        {
            var byObj = state.GetObjectNode(objectId);
            if (byObj is not null) return byObj;
        }
        var nodeId = GetInt(p, "nodeId", GetInt(p, "backendNodeId", 0));
        return nodeId > 0 ? state.GetNode(nodeId) : null;
    }

    private JsonObject HandleFetchCommand(
        CdpClientConnection conn,
        string? sessionId,
        BrowserContext pageCtx,
        BrowserPage page,
        string cmd,
        JsonElement p)
    {
        var regKey = $"{conn.Id}:{sessionId ?? page.Id}";

        switch (cmd)
        {
            case "enable":
            {
                var patterns = new List<FetchPattern>();
                if (p.TryGetProperty("patterns", out var patArr) && patArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var pat in patArr.EnumerateArray())
                    {
                        var urlPattern = GetString(pat, "urlPattern") ?? "*";
                        var resourceType = GetString(pat, "resourceType");
                        patterns.Add(new FetchPattern(urlPattern, resourceType));
                    }
                }
                if (patterns.Count == 0)
                {
                    patterns.Add(new FetchPattern("*", null));
                }

                _fetchRegistrations[regKey] = new FetchInterceptorRegistration(conn, sessionId, pageCtx, page.Id, patterns);
                UpdateContextInterceptor(pageCtx);
                return new JsonObject();
            }

            case "disable":
            {
                conn.CancelAllPendingFetches();
                if (_fetchRegistrations.TryRemove(regKey, out var removed))
                {
                    UpdateContextInterceptor(removed.Context);
                }
                return new JsonObject();
            }

            case "continueRequest":
            {
                var requestId = GetString(p, "requestId") ?? "";
                if (conn.PendingFetches.TryRemove(requestId, out var tcs))
                {
                    var overrideUrl = GetString(p, "url");
                    Dictionary<string, string>? headers = null;
                    if (p.TryGetProperty("headers", out var hArr) && hArr.ValueKind == JsonValueKind.Array)
                    {
                        headers = ParseHeaderArray(hArr);
                    }
                    if (overrideUrl is not null || headers is not null)
                    {
                        tcs.TrySetResult(new InterceptedResponse(
                            Fail: false,
                            ErrorReason: null,
                            StatusCode: 0,
                            StatusText: null,
                            Headers: headers,
                            Body: null,
                            OverrideUrl: overrideUrl));
                    }
                    else
                    {
                        tcs.TrySetResult(null);
                    }
                }
                return new JsonObject();
            }

            case "failRequest":
            {
                var requestId = GetString(p, "requestId") ?? "";
                var errorReason = GetString(p, "errorReason") ?? "Failed";
                if (conn.PendingFetches.TryRemove(requestId, out var tcs))
                {
                    tcs.TrySetResult(new InterceptedResponse(
                        Fail: true,
                        ErrorReason: errorReason,
                        StatusCode: 0,
                        StatusText: null,
                        Headers: null,
                        Body: null));
                }
                return new JsonObject();
            }

            case "fulfillRequest":
            {
                var requestId = GetString(p, "requestId") ?? "";
                var responseCode = GetInt(p, "responseCode", 200);
                var responsePhrase = GetString(p, "responsePhrase") ?? RawHttpContext.GetReasonPhrase(responseCode);
                Dictionary<string, string>? headers = null;
                if (p.TryGetProperty("responseHeaders", out var hArr) && hArr.ValueKind == JsonValueKind.Array)
                {
                    headers = ParseHeaderArray(hArr);
                }
                byte[]? body = null;
                var bodyStr = GetString(p, "body");
                if (bodyStr is not null)
                {
                    try
                    {
                        body = Convert.FromBase64String(bodyStr);
                    }
                    catch (FormatException)
                    {
                        body = Encoding.UTF8.GetBytes(bodyStr);
                    }
                }

                if (conn.PendingFetches.TryRemove(requestId, out var tcs))
                {
                    tcs.TrySetResult(new InterceptedResponse(
                        Fail: false,
                        ErrorReason: null,
                        StatusCode: responseCode,
                        StatusText: responsePhrase,
                        Headers: headers,
                        Body: body));
                }
                return new JsonObject();
            }

            default:
                return new JsonObject();
        }
    }

    private static Dictionary<string, string> ParseHeaderArray(JsonElement arr)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in arr.EnumerateArray())
        {
            var name = GetString(item, "name");
            var val = GetString(item, "value") ?? "";
            if (!string.IsNullOrWhiteSpace(name))
            {
                dict[name] = val;
            }
        }
        return dict;
    }

    private static JsonArray RectToQuad(LayoutRect r) => new(
        (JsonNode?)JsonValue.Create((double)r.X), (JsonNode?)JsonValue.Create((double)r.Y),
        (JsonNode?)JsonValue.Create((double)(r.X + r.Width)), (JsonNode?)JsonValue.Create((double)r.Y),
        (JsonNode?)JsonValue.Create((double)(r.X + r.Width)), (JsonNode?)JsonValue.Create((double)(r.Y + r.Height)),
        (JsonNode?)JsonValue.Create((double)r.X), (JsonNode?)JsonValue.Create((double)(r.Y + r.Height)));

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
                if (type == "mouseReleased")
                {
                    await page.ClickAtAsync(x, y, ct).ConfigureAwait(false);
                }
                else if (type == "mouseWheel")
                {
                    var dx = (float)GetDouble(p, "deltaX", 0);
                    var dy = (float)GetDouble(p, "deltaY", 0);
                    await page.ScrollAsync(dx, dy, target: null, ct).ConfigureAwait(false);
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

    private static JsonObject HandleNetworkCommand(BrowserContext pageCtx, BrowserPage page, string cmd, JsonElement p)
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
                    cookies = pageCtx.Cookies.GetCookies(pageUri);
                }
                else
                {
                    cookies = pageCtx.Cookies.GetAllCookies();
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
                var ok = TrySetCookie(pageCtx, p, page.Url);
                return new JsonObject { ["success"] = ok };
            }

            case "setCookies":
            {
                if (p.TryGetProperty("cookies", out var cArr) && cArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var cEl in cArr.EnumerateArray())
                    {
                        TrySetCookie(pageCtx, cEl, page.Url);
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
                    pageCtx.Cookies.DeleteCookies(name, domain, path);
                }
                return new JsonObject();
            }

            case "clearBrowserCookies":
                pageCtx.Cookies.Clear();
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

    private static bool TrySetCookie(BrowserContext pageCtx, JsonElement p, string currentUrl)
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

        pageCtx.Cookies.SetCookie(new BrowserCookie(name, value, domain, path, secure, httpOnly, expires), uri);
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

    private static bool WildcardMatch(string pattern, string input)
    {
        if (pattern == "*") return true;
        var pi = 0;
        var ii = 0;
        var starIdx = -1;
        var matchIdx = 0;

        while (ii < input.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || char.ToLowerInvariant(pattern[pi]) == char.ToLowerInvariant(input[ii])))
            {
                pi++;
                ii++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                starIdx = pi++;
                matchIdx = ii;
            }
            else if (starIdx != -1)
            {
                pi = starIdx + 1;
                ii = ++matchIdx;
            }
            else
            {
                return false;
            }
        }

        while (pi < pattern.Length && pattern[pi] == '*') pi++;
        return pi == pattern.Length;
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

    private sealed record FetchPattern(string UrlPattern, string? ResourceType);

    private sealed class FetchInterceptorRegistration(
        CdpClientConnection connection,
        string? sessionId,
        BrowserContext context,
        string frameId,
        List<FetchPattern> patterns)
    {
        public CdpClientConnection Connection { get; } = connection;
        public string? SessionId { get; } = sessionId;
        public BrowserContext Context { get; } = context;
        public string FrameId { get; } = frameId;
        public List<FetchPattern> Patterns { get; } = patterns;

        public bool Matches(InterceptedRequest req)
        {
            foreach (var p in Patterns)
            {
                if (!WildcardMatch(p.UrlPattern, req.Url)) continue;
                if (!string.IsNullOrEmpty(p.ResourceType) &&
                    !string.Equals(p.ResourceType, req.ResourceType, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(p.ResourceType, MapCdpResourceType(req.ResourceType), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                return true;
            }
            return false;
        }
    }

    private sealed class CdpCommandException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }

    private sealed class CdpSessionState
    {
        private int _nextNodeId = 1;
        private int _nextObjectId = 1;
        private int _executionContextId = 1;
        private readonly Dictionary<DomNode, int> _nodeToId = [];
        private readonly Dictionary<int, DomNode> _idToNode = [];
        private readonly Dictionary<string, (JsValue Value, string? Group)> _objects = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (DomNode Node, string? Group)> _objectNodes = new(StringComparer.Ordinal);

        public bool PageEnabled { get; set; }
        public bool RuntimeEnabled { get; set; }
        public bool DomEnabled { get; set; }
        public int ExecutionContextId => _executionContextId;

        public int NextExecutionContext() => ++_executionContextId;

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

        public string RegisterObject(JsValue value, string? objectGroup = null)
        {
            var id = $"obj-{_nextObjectId++}";
            _objects[id] = (value, objectGroup);
            return id;
        }

        public string RegisterObjectNode(DomNode node, string? objectGroup = null)
        {
            var id = $"node-{_nextObjectId++}";
            _objectNodes[id] = (node, objectGroup);
            return id;
        }

        public bool TryGetObject(string objectId, out JsValue value)
        {
            if (_objects.TryGetValue(objectId, out var entry))
            {
                value = entry.Value;
                return true;
            }
            value = JsValue.Undefined;
            return false;
        }

        public DomNode? GetObjectNode(string objectId) =>
            _objectNodes.TryGetValue(objectId, out var entry) ? entry.Node : null;

        public void ReleaseObject(string objectId)
        {
            _objects.Remove(objectId);
            _objectNodes.Remove(objectId);
        }

        public void ReleaseObjectGroup(string objectGroup)
        {
            var objKeys = _objects.Where(kv => kv.Value.Group == objectGroup).Select(kv => kv.Key).ToList();
            foreach (var k in objKeys) _objects.Remove(k);

            var nodeKeys = _objectNodes.Where(kv => kv.Value.Group == objectGroup).Select(kv => kv.Key).ToList();
            foreach (var k in nodeKeys) _objectNodes.Remove(k);
        }

        public void ClearObjects()
        {
            _objects.Clear();
            _objectNodes.Clear();
            _nextObjectId = 1;
        }
    }

    private sealed class CdpClientConnection(
        string id,
        WebSocketConnection ws,
        BrowserPage? fixedPage,
        BrowserContext? fixedContext) : IAsyncDisposable
    {
        public string Id { get; } = id;
        public WebSocketConnection WebSocket { get; } = ws;
        public BrowserPage? FixedPage { get; } = fixedPage;
        public BrowserContext? FixedContext { get; } = fixedContext;
        public ConcurrentDictionary<string, string> AttachedSessions { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, CdpSessionState> SessionStates { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, TaskCompletionSource<InterceptedResponse?>> PendingFetches { get; } = new(StringComparer.Ordinal);

        public CdpSessionState GetOrCreateSessionState(string key) =>
            SessionStates.GetOrAdd(key, static _ => new CdpSessionState());

        public void CancelAllPendingFetches()
        {
            foreach (var kv in PendingFetches)
            {
                kv.Value.TrySetResult(null);
            }
            PendingFetches.Clear();
        }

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

        public ValueTask DisposeAsync()
        {
            CancelAllPendingFetches();
            return WebSocket.DisposeAsync();
        }
    }
}
