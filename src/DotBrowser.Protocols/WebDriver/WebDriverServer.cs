using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DotBrowser.Core.Browser;
using DotBrowser.Core.Dom;
using DotBrowser.Core.JavaScript;
using DotBrowser.Core.Network;
using DotBrowser.Protocols.Http;

namespace DotBrowser.Protocols.WebDriver;

public sealed class WebDriverServer : IAsyncDisposable
{
    private const string ElementKey = "element-6066-11e4-a52e-4f735466cecf";

    private readonly BrowserOptions? _defaultOptions;
    private readonly ConcurrentDictionary<string, WebDriverSession> _sessions = new(StringComparer.Ordinal);
    private readonly RawHttpServer _httpServer;

    public WebDriverServer(string host = "127.0.0.1", int port = 4444, BrowserOptions? defaultOptions = null, ServerSecurityOptions? security = null)
    {
        Host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host;
        _defaultOptions = defaultOptions;
        _httpServer = new RawHttpServer(Host, port, HandleRequestAsync, security);
    }

    public string Host { get; }
    public int Port => _httpServer.Port;
    public bool IsRunning => _httpServer.IsRunning;
    public bool IsTls => _httpServer.IsTls;

    public Task StartAsync(CancellationToken ct = default)
    {
        _ = ct;
        _httpServer.Start();
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        foreach (var kv in _sessions)
        {
            kv.Value.Dispose();
        }
        _sessions.Clear();
        await _httpServer.StopAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private async Task HandleRequestAsync(RawHttpContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var method = req.Method.ToUpperInvariant();
        var path = req.Path.TrimEnd('/');
        if (string.IsNullOrEmpty(path)) path = "/";

        try
        {
            // GET /status
            if (method == "GET" && path == "/status")
            {
                await SendValueAsync(ctx, new JsonObject
                {
                    ["ready"] = true,
                    ["message"] = "DotBrowser WebDriver ready"
                }, ct).ConfigureAwait(false);
                return;
            }

            // POST /session
            if (method == "POST" && path == "/session")
            {
                var options = _defaultOptions is null
                    ? new BrowserOptions()
                    : new BrowserOptions
                    {
                        ViewportWidth = _defaultOptions.ViewportWidth,
                        ViewportHeight = _defaultOptions.ViewportHeight,
                        JavaScriptEnabled = _defaultOptions.JavaScriptEnabled,
                        UserAgent = _defaultOptions.UserAgent,
                        Timeout = _defaultOptions.Timeout,
                        AllowFileUrls = _defaultOptions.AllowFileUrls,
                        BlockPrivateIps = _defaultOptions.BlockPrivateIps,
                        MaxResponseBytes = _defaultOptions.MaxResponseBytes,
                        MaxDomNodes = _defaultOptions.MaxDomNodes,
                        ProxyUrl = _defaultOptions.ProxyUrl,
                        ExtraHeaders = new Dictionary<string, string>(_defaultOptions.ExtraHeaders, StringComparer.OrdinalIgnoreCase),
                        BlockedResourceTypes = new HashSet<string>(_defaultOptions.BlockedResourceTypes, StringComparer.OrdinalIgnoreCase)
                    };
                var body = ParseBodyObject(req);
                if (body is not null)
                {
                    TryApplyCapabilities(body, options);
                }

                var context = new BrowserContext(options);
                var page = context.NewPage();
                var sid = Guid.NewGuid().ToString("N");
                var session = new WebDriverSession(sid, context, page);
                _sessions[sid] = session;

                var caps = new JsonObject
                {
                    ["browserName"] = "dotbrowser",
                    ["browserVersion"] = "1.0.0",
                    ["platformName"] = OperatingSystem.IsMacOS() ? "mac" : OperatingSystem.IsLinux() ? "linux" : "windows",
                    ["acceptInsecureCerts"] = true,
                    ["pageLoadStrategy"] = "normal",
                    ["timeouts"] = new JsonObject
                    {
                        ["script"] = session.ScriptTimeoutMs,
                        ["pageLoad"] = session.PageLoadTimeoutMs,
                        ["implicit"] = session.ImplicitTimeoutMs
                    }
                };

                await SendValueAsync(ctx, new JsonObject
                {
                    ["sessionId"] = sid,
                    ["capabilities"] = caps
                }, ct).ConfigureAwait(false);
                return;
            }

            // Route /session/{sid}...
            if (!path.StartsWith("/session/", StringComparison.Ordinal))
            {
                await SendErrorAsync(ctx, 404, "unknown command", $"Unknown command: {method} {path}", ct).ConfigureAwait(false);
                return;
            }

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            // segments[0] == "session", segments[1] == sid
            if (segments.Length < 2)
            {
                await SendErrorAsync(ctx, 404, "unknown command", $"Unknown command: {method} {path}", ct).ConfigureAwait(false);
                return;
            }

            var sessionId = segments[1];
            if (!_sessions.TryGetValue(sessionId, out var sess))
            {
                await SendErrorAsync(ctx, 404, "invalid session id", $"Session not found: {sessionId}", ct).ConfigureAwait(false);
                return;
            }

            // DELETE /session/{sid}
            if (segments.Length == 2 && method == "DELETE")
            {
                if (_sessions.TryRemove(sessionId, out var removed))
                    removed.Dispose();
                await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
                return;
            }

            if (segments.Length == 2)
            {
                await SendErrorAsync(ctx, 405, "unknown method", $"Method not allowed: {method} {path}", ct).ConfigureAwait(false);
                return;
            }

            var sub = segments[2];
            var pageRef = sess.Page;

            switch (sub)
            {
                case "url" when segments.Length == 3 && method == "GET":
                    await SendValueAsync(ctx, JsonValue.Create(pageRef.Url), ct).ConfigureAwait(false);
                    return;

                case "url" when segments.Length == 3 && method == "POST":
                {
                    var url = GetBodyString(req, "url");
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        await SendErrorAsync(ctx, 400, "invalid argument", "Missing 'url' field.", ct).ConfigureAwait(false);
                        return;
                    }
                    await pageRef.NavigateAsync(url, ct).ConfigureAwait(false);
                    sess.ClearElements();
                    await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
                    return;
                }

                case "title" when segments.Length == 3 && method == "GET":
                    await SendValueAsync(ctx, JsonValue.Create(pageRef.Title), ct).ConfigureAwait(false);
                    return;

                case "source" when segments.Length == 3 && method == "GET":
                    await SendValueAsync(ctx, JsonValue.Create(pageRef.GetHtml()), ct).ConfigureAwait(false);
                    return;

                case "back" when segments.Length == 3 && method == "POST":
                    await pageRef.GoBackAsync(ct).ConfigureAwait(false);
                    sess.ClearElements();
                    await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
                    return;

                case "forward" when segments.Length == 3 && method == "POST":
                    await pageRef.GoForwardAsync(ct).ConfigureAwait(false);
                    sess.ClearElements();
                    await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
                    return;

                case "refresh" when segments.Length == 3 && method == "POST":
                    await pageRef.ReloadAsync(ct).ConfigureAwait(false);
                    sess.ClearElements();
                    await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
                    return;

                case "timeouts" when segments.Length == 3 && method == "GET":
                    await SendValueAsync(ctx, new JsonObject
                    {
                        ["script"] = sess.ScriptTimeoutMs,
                        ["pageLoad"] = sess.PageLoadTimeoutMs,
                        ["implicit"] = sess.ImplicitTimeoutMs
                    }, ct).ConfigureAwait(false);
                    return;

                case "timeouts" when segments.Length == 3 && method == "POST":
                {
                    var obj = ParseBodyObject(req);
                    if (obj is not null)
                    {
                        if (TryGetLong(obj, "script", out var s)) sess.ScriptTimeoutMs = s;
                        if (TryGetLong(obj, "pageLoad", out var p)) sess.PageLoadTimeoutMs = p;
                        if (TryGetLong(obj, "implicit", out var imp)) sess.ImplicitTimeoutMs = imp;
                    }
                    await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
                    return;
                }

                case "element" when segments.Length == 3 && method == "POST":
                    await HandleFindElementAsync(ctx, sess, pageRef.Document, req, multiple: false, ct).ConfigureAwait(false);
                    return;

                case "elements" when segments.Length == 3 && method == "POST":
                    await HandleFindElementAsync(ctx, sess, pageRef.Document, req, multiple: true, ct).ConfigureAwait(false);
                    return;

                case "element" when segments.Length >= 5:
                    await HandleElementCommandAsync(ctx, sess, segments[3], segments, method, req, ct).ConfigureAwait(false);
                    return;

                case "execute" when segments.Length == 4 && segments[3] == "sync" && method == "POST":
                {
                    var script = GetBodyString(req, "script") ?? "";
                    var wrapped = BuildExecuteSyncScript(script, req, sess);
                    var val = pageRef.Evaluate(wrapped);
                    var jsonNode = JsValueToJsonNode(val);
                    await SendValueAsync(ctx, jsonNode, ct).ConfigureAwait(false);
                    return;
                }

                case "screenshot" when segments.Length == 3 && method == "GET":
                {
                    var png = pageRef.ScreenshotPng(fullPage: false);
                    await SendValueAsync(ctx, JsonValue.Create(Convert.ToBase64String(png)), ct).ConfigureAwait(false);
                    return;
                }

                case "print" when segments.Length == 3 && method == "POST":
                {
                    var pdf = pageRef.PrintPdf();
                    await SendValueAsync(ctx, JsonValue.Create(Convert.ToBase64String(pdf)), ct).ConfigureAwait(false);
                    return;
                }

                case "window" when segments.Length == 3 && method == "GET":
                    await SendValueAsync(ctx, JsonValue.Create(pageRef.Id), ct).ConfigureAwait(false);
                    return;

                case "window" when segments.Length == 4 && segments[3] == "handles" && method == "GET":
                {
                    var arr = new JsonArray();
                    foreach (var p in sess.Context.Pages) arr.Add((JsonNode?)JsonValue.Create(p.Id));
                    await SendValueAsync(ctx, arr, ct).ConfigureAwait(false);
                    return;
                }

                case "window" when segments.Length == 4 && segments[3] == "rect" && method == "GET":
                    await SendValueAsync(ctx, new JsonObject
                    {
                        ["x"] = 0,
                        ["y"] = 0,
                        ["width"] = pageRef.ViewportWidth,
                        ["height"] = pageRef.ViewportHeight
                    }, ct).ConfigureAwait(false);
                    return;

                case "window" when segments.Length == 4 && segments[3] == "rect" && method == "POST":
                {
                    var obj = ParseBodyObject(req);
                    var w = pageRef.ViewportWidth;
                    var h = pageRef.ViewportHeight;
                    if (obj is not null)
                    {
                        if (TryGetLong(obj, "width", out var nw) && nw > 0) w = (int)nw;
                        if (TryGetLong(obj, "height", out var nh) && nh > 0) h = (int)nh;
                        pageRef.SetViewport(w, h);
                    }
                    await SendValueAsync(ctx, new JsonObject
                    {
                        ["x"] = 0,
                        ["y"] = 0,
                        ["width"] = w,
                        ["height"] = h
                    }, ct).ConfigureAwait(false);
                    return;
                }

                case "window" when segments.Length == 3 && method == "POST":
                {
                    var handle = GetBodyString(req, "handle");
                    var target = !string.IsNullOrEmpty(handle) ? sess.Context.GetPage(handle) : null;
                    if (target is null)
                    {
                        await SendErrorAsync(ctx, 404, "no such window", $"Window not found: {handle}", ct).ConfigureAwait(false);
                        return;
                    }
                    sess.Page = target;
                    await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
                    return;
                }

                case "window" when segments.Length == 3 && method == "DELETE":
                {
                    sess.Context.ClosePage(pageRef.Id);
                    var handles = new JsonArray();
                    foreach (var p in sess.Context.Pages) handles.Add((JsonNode?)JsonValue.Create(p.Id));
                    if (sess.Context.Pages.Count > 0) sess.Page = sess.Context.Pages[0];
                    await SendValueAsync(ctx, handles, ct).ConfigureAwait(false);
                    return;
                }

                case "cookie":
                    await HandleCookieCommandAsync(ctx, sess, segments, method, req, ct).ConfigureAwait(false);
                    return;

                default:
                    await SendErrorAsync(ctx, 404, "unknown command", $"Unknown command: {method} {path}", ct).ConfigureAwait(false);
                    return;
            }
        }
        catch (Exception ex)
        {
            await SendErrorAsync(ctx, 500, "unknown error", ex.Message, ct).ConfigureAwait(false);
        }
    }

    private async Task HandleFindElementAsync(
        RawHttpContext ctx,
        WebDriverSession sess,
        DomNode scope,
        RawHttpRequest req,
        bool multiple,
        CancellationToken ct)
    {
        var strategy = GetBodyString(req, "using") ?? "";
        var value = GetBodyString(req, "value") ?? "";

        var matches = FindElements(scope, strategy, value);
        if (multiple)
        {
            var arr = new JsonArray();
            foreach (var el in matches)
            {
                var eid = sess.RegisterElement(el);
                arr.Add((JsonNode?)new JsonObject { [ElementKey] = eid });
            }
            await SendValueAsync(ctx, arr, ct).ConfigureAwait(false);
            return;
        }

        if (matches.Count == 0)
        {
            await SendErrorAsync(ctx, 404, "no such element", $"Unable to locate element: {strategy} = {value}", ct).ConfigureAwait(false);
            return;
        }

        var id = sess.RegisterElement(matches[0]);
        await SendValueAsync(ctx, new JsonObject { [ElementKey] = id }, ct).ConfigureAwait(false);
    }

    private async Task HandleElementCommandAsync(
        RawHttpContext ctx,
        WebDriverSession sess,
        string elementId,
        string[] segments,
        string method,
        RawHttpRequest req,
        CancellationToken ct)
    {
        var el = sess.GetElement(elementId);
        if (el is null)
        {
            await SendErrorAsync(ctx, 404, "stale element reference", $"Element not found: {elementId}", ct).ConfigureAwait(false);
            return;
        }

        var action = segments[4];
        var page = sess.Page;

        switch (action)
        {
            case "element" when method == "POST":
                await HandleFindElementAsync(ctx, sess, el, req, multiple: false, ct).ConfigureAwait(false);
                return;

            case "elements" when method == "POST":
                await HandleFindElementAsync(ctx, sess, el, req, multiple: true, ct).ConfigureAwait(false);
                return;

            case "click" when method == "POST":
                await page.ClickAsync(BuildUniqueSelector(el), ct).ConfigureAwait(false);
                await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
                return;

            case "value" when method == "POST":
            {
                var text = GetBodyString(req, "text");
                if (text is null)
                {
                    var obj = ParseBodyObject(req);
                    if (obj is not null && obj["value"] is JsonArray arr)
                    {
                        text = string.Concat(arr.Select(n => n?.ToString() ?? ""));
                    }
                }
                text ??= "";
                var current = el.TagName is "input" or "textarea" ? el.Value : el.TextContent;
                await page.FillAsync(BuildUniqueSelector(el), current + text, ct).ConfigureAwait(false);
                await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
                return;
            }

            case "clear" when method == "POST":
                await page.FillAsync(BuildUniqueSelector(el), "", ct).ConfigureAwait(false);
                await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
                return;

            case "text" when method == "GET":
                await SendValueAsync(ctx, JsonValue.Create(HtmlSerializer.GetVisibleText(el)), ct).ConfigureAwait(false);
                return;

            case "attribute" when segments.Length >= 6 && method == "GET":
            {
                var attrName = Uri.UnescapeDataString(segments[5]);
                var val = el.GetAttribute(attrName);
                await SendValueAsync(ctx, val is not null ? JsonValue.Create(val) : null, ct).ConfigureAwait(false);
                return;
            }

            case "property" when segments.Length >= 6 && method == "GET":
            {
                var propName = Uri.UnescapeDataString(segments[5]);
                JsonNode? propVal = propName switch
                {
                    "value" => JsonValue.Create(el.Value),
                    "checked" => JsonValue.Create(el.Checked),
                    "disabled" => JsonValue.Create(el.Disabled),
                    "tagName" => JsonValue.Create(el.UpperTagName),
                    "id" => JsonValue.Create(el.Id),
                    "className" => JsonValue.Create(el.ClassName),
                    "innerHTML" => JsonValue.Create(el.InnerHtml),
                    "outerHTML" => JsonValue.Create(el.OuterHtml),
                    "textContent" => JsonValue.Create(el.TextContent),
                    _ => el.GetAttribute(propName) is string s ? JsonValue.Create(s) : null
                };
                await SendValueAsync(ctx, propVal, ct).ConfigureAwait(false);
                return;
            }

            case "name" when method == "GET":
                await SendValueAsync(ctx, JsonValue.Create(el.TagName), ct).ConfigureAwait(false);
                return;

            case "rect" when method == "GET":
            {
                var tree = page.RenderLayout();
                var rect = tree.GetBoundingRect(el);
                await SendValueAsync(ctx, new JsonObject
                {
                    ["x"] = (double)rect.X,
                    ["y"] = (double)rect.Y,
                    ["width"] = (double)rect.Width,
                    ["height"] = (double)rect.Height
                }, ct).ConfigureAwait(false);
                return;
            }

            case "enabled" when method == "GET":
                await SendValueAsync(ctx, JsonValue.Create(!el.Disabled), ct).ConfigureAwait(false);
                return;

            case "selected" when method == "GET":
                await SendValueAsync(ctx, JsonValue.Create(el.Checked || el.HasAttribute("selected")), ct).ConfigureAwait(false);
                return;

            case "displayed" when method == "GET":
                await SendValueAsync(ctx, JsonValue.Create(!el.HasAttribute("hidden")), ct).ConfigureAwait(false);
                return;

            case "screenshot" when method == "GET":
            {
                var tree = page.RenderLayout();
                var rect = tree.GetBoundingRect(el);
                var png = page.ScreenshotPng(fullPage: false, clip: rect.Width > 0 && rect.Height > 0 ? rect : null);
                await SendValueAsync(ctx, JsonValue.Create(Convert.ToBase64String(png)), ct).ConfigureAwait(false);
                return;
            }

            default:
                await SendErrorAsync(ctx, 404, "unknown command", $"Unknown element command: {action}", ct).ConfigureAwait(false);
                return;
        }
    }

    private async Task HandleCookieCommandAsync(
        RawHttpContext ctx,
        WebDriverSession sess,
        string[] segments,
        string method,
        RawHttpRequest req,
        CancellationToken ct)
    {
        var page = sess.Page;
        Uri? pageUri = Uri.TryCreate(page.Url, UriKind.Absolute, out var u) &&
                       (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            ? u
            : null;

        if (segments.Length == 3 && method == "GET")
        {
            var cookies = pageUri is not null
                ? sess.Context.Cookies.GetCookies(pageUri)
                : sess.Context.Cookies.GetAllCookies();
            var arr = new JsonArray();
            foreach (var c in cookies)
            {
                arr.Add((JsonNode?)CookieToJson(c));
            }
            await SendValueAsync(ctx, arr, ct).ConfigureAwait(false);
            return;
        }

        if (segments.Length == 4 && method == "GET")
        {
            var name = Uri.UnescapeDataString(segments[3]);
            var cookies = pageUri is not null
                ? sess.Context.Cookies.GetCookies(pageUri)
                : sess.Context.Cookies.GetAllCookies();
            var match = cookies.FirstOrDefault(c => c.Name.Equals(name, StringComparison.Ordinal));
            if (match is null)
            {
                await SendErrorAsync(ctx, 404, "no such cookie", $"Cookie not found: {name}", ct).ConfigureAwait(false);
                return;
            }
            await SendValueAsync(ctx, CookieToJson(match), ct).ConfigureAwait(false);
            return;
        }

        if (segments.Length == 3 && method == "POST")
        {
            var body = ParseBodyObject(req);
            var cookieObj = body?["cookie"] as JsonObject;
            if (cookieObj is null)
            {
                await SendErrorAsync(ctx, 400, "invalid argument", "Missing 'cookie' object.", ct).ConfigureAwait(false);
                return;
            }
            var name = cookieObj["name"]?.GetValue<string>() ?? "";
            var value = cookieObj["value"]?.GetValue<string>() ?? "";
            var domain = cookieObj["domain"]?.GetValue<string>() ?? "";
            var path = cookieObj["path"]?.GetValue<string>() ?? "/";
            var secure = cookieObj["secure"]?.GetValue<bool>() ?? false;
            var httpOnly = cookieObj["httpOnly"]?.GetValue<bool>() ?? false;
            DateTimeOffset? expires = null;
            if (TryGetLong(cookieObj, "expiry", out var exp) && exp > 0)
            {
                expires = DateTimeOffset.FromUnixTimeSeconds(exp);
            }
            sess.Context.Cookies.SetCookie(new BrowserCookie(name, value, domain, path, secure, httpOnly, expires), pageUri);
            await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
            return;
        }

        if (segments.Length == 4 && method == "DELETE")
        {
            var name = Uri.UnescapeDataString(segments[3]);
            sess.Context.Cookies.DeleteCookies(name, pageUri?.Host);
            await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
            return;
        }

        if (segments.Length == 3 && method == "DELETE")
        {
            sess.Context.Cookies.Clear();
            await SendValueAsync(ctx, null, ct).ConfigureAwait(false);
            return;
        }

        await SendErrorAsync(ctx, 405, "unknown method", $"Method not allowed: {method}", ct).ConfigureAwait(false);
    }

    private static JsonObject CookieToJson(BrowserCookie c)
    {
        var obj = new JsonObject
        {
            ["name"] = c.Name,
            ["value"] = c.Value,
            ["domain"] = c.Domain,
            ["path"] = c.Path,
            ["secure"] = c.Secure,
            ["httpOnly"] = c.HttpOnly
        };
        if (c.Expires.HasValue)
            obj["expiry"] = c.Expires.Value.ToUnixTimeSeconds();
        return obj;
    }

    private static List<DomElement> FindElements(DomNode scope, string strategy, string value)
    {
        var allElements = CollectElements(scope);
        switch (strategy.Trim().ToLowerInvariant())
        {
            case "css selector":
                return scope switch
                {
                    DomElement el => [.. el.QuerySelectorAll(value)],
                    DomDocument doc => [.. doc.QuerySelectorAll(value)],
                    _ => []
                };

            case "id":
                return allElements.Where(e => e.Id.Equals(value, StringComparison.Ordinal)).ToList();

            case "tag name":
                return allElements.Where(e => e.TagName.Equals(value, StringComparison.OrdinalIgnoreCase)).ToList();

            case "link text":
                return allElements
                    .Where(e => e.TagName == "a" && HtmlSerializer.GetVisibleText(e).Trim().Equals(value.Trim(), StringComparison.Ordinal))
                    .ToList();

            case "partial link text":
                return allElements
                    .Where(e => e.TagName == "a" && HtmlSerializer.GetVisibleText(e).Contains(value, StringComparison.Ordinal))
                    .ToList();

            case "xpath":
                return EvaluateSimpleXPath(scope, allElements, value);

            default:
                return [];
        }
    }

    private static List<DomElement> EvaluateSimpleXPath(DomNode scope, List<DomElement> allElements, string xpath)
    {
        var expr = xpath.Trim();
        if (string.IsNullOrEmpty(expr)) return [];

        // Support //tag, //*, //tag[@attr='val'], //tag[contains(@attr,'val')], //tag[text()='val'], //tag[contains(text(),'val')], //tag[N]
        if (expr.StartsWith("//", StringComparison.Ordinal))
        {
            var body = expr[2..];
            var predicateIdx = body.IndexOf('[');
            string tag = predicateIdx >= 0 ? body[..predicateIdx].Trim() : body.Trim();
            string? predicate = null;
            if (predicateIdx >= 0 && body.EndsWith(']'))
            {
                predicate = body[(predicateIdx + 1)..^1].Trim();
            }

            // Simple path with child slash like //div/a
            if (tag.Contains('/') && predicate is null)
            {
                var css = tag.Replace('/', ' ');
                return scope switch
                {
                    DomElement el => [.. el.QuerySelectorAll(css)],
                    DomDocument doc => [.. doc.QuerySelectorAll(css)],
                    _ => []
                };
            }

            var candidates = tag == "*"
                ? allElements
                : allElements.Where(e => e.TagName.Equals(tag, StringComparison.OrdinalIgnoreCase)).ToList();

            if (string.IsNullOrEmpty(predicate))
                return candidates;

            // Positional predicate: [1], [2], ...
            if (int.TryParse(predicate, out var pos))
            {
                return pos >= 1 && pos <= candidates.Count ? [candidates[pos - 1]] : [];
            }

            // [@attr='val'] or [@attr="val"]
            var attrEq = Regex.Match(predicate, @"^@([a-zA-Z0-9_-]+)\s*=\s*['""]([^'""]*)['""]$");
            if (attrEq.Success)
            {
                var attr = attrEq.Groups[1].Value;
                var val = attrEq.Groups[2].Value;
                return candidates.Where(e => string.Equals(e.GetAttribute(attr), val, StringComparison.Ordinal)).ToList();
            }

            // [@attr]
            var attrHas = Regex.Match(predicate, @"^@([a-zA-Z0-9_-]+)$");
            if (attrHas.Success)
            {
                var attr = attrHas.Groups[1].Value;
                return candidates.Where(e => e.HasAttribute(attr)).ToList();
            }

            // [contains(@attr,'val')]
            var attrContains = Regex.Match(predicate, @"^contains\(\s*@([a-zA-Z0-9_-]+)\s*,\s*['""]([^'""]*)['""]\s*\)$");
            if (attrContains.Success)
            {
                var attr = attrContains.Groups[1].Value;
                var val = attrContains.Groups[2].Value;
                return candidates.Where(e => (e.GetAttribute(attr) ?? "").Contains(val, StringComparison.Ordinal)).ToList();
            }

            // [text()='val']
            var textEq = Regex.Match(predicate, @"^text\(\)\s*=\s*['""]([^'""]*)['""]$");
            if (textEq.Success)
            {
                var val = textEq.Groups[1].Value;
                return candidates.Where(e => e.TextContent.Trim().Equals(val, StringComparison.Ordinal)).ToList();
            }

            // [contains(text(),'val')]
            var textContains = Regex.Match(predicate, @"^contains\(\s*text\(\)\s*,\s*['""]([^'""]*)['""]\s*\)$");
            if (textContains.Success)
            {
                var val = textContains.Groups[1].Value;
                return candidates.Where(e => e.TextContent.Contains(val, StringComparison.Ordinal)).ToList();
            }

            return candidates;
        }

        // Absolute path like /html/body/h1
        if (expr.StartsWith('/'))
        {
            var css = string.Join(" > ", expr.Split('/', StringSplitOptions.RemoveEmptyEntries));
            return scope switch
            {
                DomElement el => [.. el.QuerySelectorAll(css)],
                DomDocument doc => [.. doc.QuerySelectorAll(css)],
                _ => []
            };
        }

        return [];
    }

    private static List<DomElement> CollectElements(DomNode root)
    {
        var list = new List<DomElement>();
        void Walk(DomNode node)
        {
            foreach (var child in node.ChildNodes)
            {
                if (child is DomElement el)
                {
                    list.Add(el);
                }
                Walk(child);
            }
        }
        Walk(root);
        return list;
    }

    private static string BuildExecuteSyncScript(string script, RawHttpRequest req, WebDriverSession sess)
    {
        var obj = ParseBodyObject(req);
        if (obj is null || obj["args"] is not JsonArray args || args.Count == 0)
        {
            return $"(function(){{\n{script}\n}})();";
        }

        var argExprs = new List<string>(args.Count);
        foreach (var arg in args)
        {
            if (arg is JsonObject ao && ao[ElementKey] is JsonValue ev && ev.TryGetValue<string>(out var eid))
            {
                var el = sess.GetElement(eid);
                if (el is not null)
                {
                    var sel = BuildUniqueSelector(el);
                    argExprs.Add($"document.querySelector({JsonValue.Create(sel)!.ToJsonString()})");
                    continue;
                }
            }
            argExprs.Add(arg?.ToJsonString() ?? "null");
        }

        return $"(function(){{\n{script}\n}})({string.Join(", ", argExprs)});";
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

    private static JsonNode? JsValueToJsonNode(JsValue val) => JsValueToJsonNode(val, []);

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

    private static void TryApplyCapabilities(JsonObject body, BrowserOptions options)
    {
        var caps = body["capabilities"] as JsonObject;
        var always = caps?["alwaysMatch"] as JsonObject;
        if (always is null) return;
        if (always["pageLoadStrategy"] is not null) { }
    }

    private static JsonObject? ParseBodyObject(RawHttpRequest req)
    {
        var text = req.GetBodyText();
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text) as JsonObject; } catch { return null; }
    }

    private static string? GetBodyString(RawHttpRequest req, string prop)
    {
        var obj = ParseBodyObject(req);
        if (obj is null || obj[prop] is not JsonValue val) return null;
        return val.TryGetValue<string>(out var s) ? s : val.ToString();
    }

    private static bool TryGetLong(JsonObject obj, string prop, out long value)
    {
        value = 0;
        if (obj[prop] is not JsonValue v) return false;
        if (v.TryGetValue<long>(out var l)) { value = l; return true; }
        if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        if (v.TryGetValue<double>(out var d)) { value = (long)d; return true; }
        return false;
    }

    private static Task SendValueAsync(RawHttpContext ctx, JsonNode? value, CancellationToken ct)
    {
        var root = new JsonObject { ["value"] = value };
        return ctx.SendJsonAsync(200, root.ToJsonString(), ct);
    }

    private static Task SendErrorAsync(RawHttpContext ctx, int statusCode, string error, string message, CancellationToken ct)
    {
        var root = new JsonObject
        {
            ["value"] = new JsonObject
            {
                ["error"] = error,
                ["message"] = message,
                ["stacktrace"] = ""
            }
        };
        return ctx.SendJsonAsync(statusCode, root.ToJsonString(), ct);
    }

    private sealed class WebDriverSession(string id, BrowserContext context, BrowserPage page) : IDisposable
    {
        private int _nextElementId = 1;
        private readonly Dictionary<string, DomElement> _elements = new(StringComparer.Ordinal);

        public string Id { get; } = id;
        public BrowserContext Context { get; } = context;
        public BrowserPage Page { get; set; } = page;
        public long ScriptTimeoutMs { get; set; } = 30_000;
        public long PageLoadTimeoutMs { get; set; } = 300_000;
        public long ImplicitTimeoutMs { get; set; }

        public string RegisterElement(DomElement el)
        {
            var id = $"elem-{_nextElementId++}";
            _elements[id] = el;
            return id;
        }

        public DomElement? GetElement(string id) =>
            _elements.TryGetValue(id, out var el) ? el : null;

        public void ClearElements()
        {
            _elements.Clear();
            _nextElementId = 1;
        }

        public void Dispose() => Context.Dispose();
    }
}
