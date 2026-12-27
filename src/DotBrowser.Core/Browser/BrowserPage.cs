using System.Diagnostics;
using System.Net;
using System.Text;
using DotBrowser.Core.Css;
using DotBrowser.Core.Dom;
using DotBrowser.Core.Extraction;
using DotBrowser.Core.JavaScript;
using DotBrowser.Core.Layout;
using DotBrowser.Core.Network;
using DotBrowser.Core.Rendering;

namespace DotBrowser.Core.Browser;

public sealed class BrowserPage
{
    private const int MaxPendingNavigations = 10;
    private const int MaxIframeDepth = 3;
    private const int MaxHistoryEntries = 50;
    private const int MaxHistoryInlineHtmlEntries = 5;
    private const int MaxConsoleLogs = 1000;
    private const int MaxNetworkLogs = 1000;

    private readonly List<HistoryEntry> _history = [];
    private int _historyIndex = -1;

    private readonly List<JsConsoleEntry> _consoleLogs = [];
    private readonly List<NetworkLogEntry> _networkLogs = [];
    private readonly List<string> _initScripts = [];
    private readonly List<CssStylesheet> _stylesheets = [];
    private readonly Dictionary<DomElement, CssStylesheet> _linkStylesheets = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DomElement, (string Source, CssStylesheet Sheet)> _styleSheetCache = new(ReferenceEqualityComparer.Instance);
    private bool _stylesDirty = true;
    private bool _imagesLoaded;
    private bool _loadExternalResourcesForCurrentDoc;
    private readonly Dictionary<DomElement, RasterImage> _images = [];
    private readonly HashSet<DomElement> _executedScripts = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<DomElement> _loadedLinks = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<DomElement> _pendingScripts = new();
    private readonly Queue<DomElement> _pendingLinks = new();
    private DomElement? _currentScript;

    private JsRuntime? _jsRuntime;
    private JsHostCallbacks? _jsCallbacks;
    private Dictionary<DomElement, ComputedStyle>? _cachedStyles;
    private LayoutTree? _cachedLayout;
    private AccessibilitySnapshot? _lastSnapshot;
    private string? _pendingNavigationUrl;
    private bool _pendingReload;
    private int _pendingHistoryDelta;
    private int _inFlightRequests;
    private long _lastNetworkActivityTicks = Stopwatch.GetTimestamp();

    private sealed record HistoryEntry(string Url, string? InlineHtml);

    public string Id { get; }
    public BrowserContext Context { get; }
    public string Url { get; private set; } = "about:blank";
    public string Title => Document.Title;
    public int StatusCode { get; private set; } = 200;
    public int ViewportWidth { get; private set; }
    public int ViewportHeight { get; private set; }
    public float ScrollX { get; private set; }
    public float ScrollY { get; private set; }
    public bool JavaScriptEnabled { get; set; }
    public DomDocument Document { get; private set; }
    public TlsConnectionInfo? TlsInfo { get; private set; }
    public bool UpgradeInsecureRequests { get; private set; }
    private bool _cspBlockScripts;

    public IReadOnlyList<JsConsoleEntry> ConsoleLogs => _consoleLogs;
    public IReadOnlyList<NetworkLogEntry> NetworkLogs => _networkLogs;
    public IReadOnlyList<CssStylesheet> Stylesheets
    {
        get
        {
            if (_stylesDirty)
            {
                RebuildActiveStylesheets();
            }
            return _stylesheets;
        }
    }
    public IReadOnlyDictionary<DomElement, RasterImage> Images => _images;
    public bool CanGoBack => _historyIndex > 0;
    public bool CanGoForward => _historyIndex >= 0 && _historyIndex < _history.Count - 1;

    internal BrowserPage(BrowserContext context, string id)
    {
        Context = context;
        Id = id;
        ViewportWidth = Math.Max(1, context.Options.ViewportWidth);
        ViewportHeight = Math.Max(1, context.Options.ViewportHeight);
        JavaScriptEnabled = context.Options.JavaScriptEnabled;
        Document = HtmlParser.Parse("<!DOCTYPE html><html><head></head><body></body></html>", "about:blank", context.Options.MaxDomNodes);
    }

    public async Task NavigateAsync(string url, CancellationToken cancellationToken = default)
    {
        var resolved = BrowserNetworkClient.ResolveUrl(Url, url);
        if (string.IsNullOrWhiteSpace(resolved))
        {
            resolved = "about:blank";
        }

        await NavigateInternalAsync(resolved, addToHistory: true, redirectDepth: 0, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SetContentAsync(string html, string url = "about:blank", CancellationToken cancellationToken = default)
    {
        var normalizedUrl = string.IsNullOrWhiteSpace(url) ? "about:blank" : url;
        Url = normalizedUrl;
        StatusCode = 200;
        PushHistory(normalizedUrl, html);
        await LoadHtmlDocumentAsync(html ?? string.Empty, normalizedUrl, loadExternalResources: !normalizedUrl.StartsWith("about:", StringComparison.OrdinalIgnoreCase), redirectDepth: 0, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        if (_historyIndex >= 0 && _historyIndex < _history.Count)
        {
            var current = _history[_historyIndex];
            if (current.InlineHtml is not null)
            {
                await LoadHtmlDocumentAsync(current.InlineHtml, current.Url, loadExternalResources: !current.Url.StartsWith("about:", StringComparison.OrdinalIgnoreCase), redirectDepth: 0, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
        }

        await NavigateInternalAsync(Url, addToHistory: false, redirectDepth: 0, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> GoBackAsync(CancellationToken cancellationToken = default)
    {
        if (!CanGoBack)
        {
            return false;
        }

        _historyIndex--;
        await LoadHistoryEntryAsync(_history[_historyIndex], cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> GoForwardAsync(CancellationToken cancellationToken = default)
    {
        if (!CanGoForward)
        {
            return false;
        }

        _historyIndex++;
        await LoadHistoryEntryAsync(_history[_historyIndex], cancellationToken).ConfigureAwait(false);
        return true;
    }

    public void SetViewport(int width, int height)
    {
        ViewportWidth = Math.Max(1, width);
        ViewportHeight = Math.Max(1, height);
        InvalidateLayout();
    }

    public void AddInitScript(string script)
    {
        if (!string.IsNullOrEmpty(script))
        {
            _initScripts.Add(script);
        }
    }

    public void SetExtraHeaders(IReadOnlyDictionary<string, string> headers)
    {
        Context.Network.SetExtraHeaders(headers);
    }

    public void SetUserAgent(string userAgent)
    {
        Context.Network.SetUserAgent(userAgent);
    }

    public JsValue Evaluate(string script, bool awaitPromise = false)
    {
        EnsureJsRuntime();
        var result = _jsRuntime!.Evaluate(script);
        if (awaitPromise)
        {
            result = _jsRuntime.UnwrapPromise(result);
        }
        _jsRuntime.DrainMicrotasksAndTimers();
        InvalidateLayout();
        return result;
    }

    public string EvaluateToJson(string script)
    {
        EnsureJsRuntime();
        var result = _jsRuntime!.Evaluate(script);
        _jsRuntime.DrainMicrotasksAndTimers();
        InvalidateLayout();
        return _jsRuntime.ToJsonString(result);
    }

    public DomElement? ResolveTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        var trimmed = target.Trim();
        if (trimmed.StartsWith("@e", StringComparison.OrdinalIgnoreCase))
        {
            if (_lastSnapshot is not null &&
                _lastSnapshot.ElementRefs.TryGetValue(trimmed, out var cachedEl))
            {
                return cachedEl;
            }

            var fresh = GetAccessibilitySnapshot();
            if (fresh.ElementRefs.TryGetValue(trimmed, out var freshEl))
            {
                return freshEl;
            }

            return null;
        }

        return CssSelector.QuerySelector(Document, trimmed);
    }

    public async Task<bool> ClickAsync(string target, CancellationToken cancellationToken = default)
    {
        var element = ResolveTarget(target);
        if (element is null)
        {
            return false;
        }

        await ActivateElementAsync(element, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> ClickAtAsync(float x, float y, CancellationToken cancellationToken = default)
    {
        var layout = RenderLayout();
        var element = layout.HitTest(x, y);
        if (element is null)
        {
            return false;
        }

        await ActivateElementAsync(element, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public Task<bool> FillAsync(string target, string value, CancellationToken cancellationToken = default)
    {
        var element = ResolveTarget(target);
        if (element is null)
        {
            return Task.FromResult(false);
        }

        DispatchEventIfEnabled(element, "focus", bubbles: false, cancelable: false);
        element.Value = value ?? string.Empty;
        DispatchEventIfEnabled(element, "input", bubbles: true, cancelable: false);
        DispatchEventIfEnabled(element, "change", bubbles: true, cancelable: false);
        DrainJsAndInvalidate();
        return Task.FromResult(true);
    }

    public Task<bool> SelectOptionAsync(string target, string valueOrLabel, CancellationToken cancellationToken = default)
    {
        var element = ResolveTarget(target);
        if (element is null || element.TagName != "select")
        {
            return Task.FromResult(false);
        }

        var options = CssSelector.QuerySelectorAll(element, "option");
        DomElement? matched = null;

        foreach (var opt in options)
        {
            var optVal = opt.GetAttribute("value");
            if (optVal is not null && optVal.Equals(valueOrLabel, StringComparison.Ordinal))
            {
                matched = opt;
                break;
            }
        }

        if (matched is null)
        {
            foreach (var opt in options)
            {
                var optText = opt.TextContent.Trim();
                if (optText.Equals(valueOrLabel, StringComparison.OrdinalIgnoreCase))
                {
                    matched = opt;
                    break;
                }
            }
        }

        if (matched is null)
        {
            return Task.FromResult(false);
        }

        foreach (var opt in options)
        {
            if (ReferenceEquals(opt, matched))
            {
                opt.SetAttribute("selected", string.Empty);
            }
            else
            {
                opt.RemoveAttribute("selected");
            }
        }

        element.Value = matched.GetAttribute("value") ?? matched.TextContent.Trim();
        DispatchEventIfEnabled(element, "input", bubbles: true, cancelable: false);
        DispatchEventIfEnabled(element, "change", bubbles: true, cancelable: false);
        DrainJsAndInvalidate();
        return Task.FromResult(true);
    }

    public async Task PressKeyAsync(string key, string? target = null, CancellationToken cancellationToken = default)
    {
        var el = !string.IsNullOrWhiteSpace(target)
            ? ResolveTarget(target)
            : Document.Body ?? Document.DocumentElement;

        if (el is null)
        {
            return;
        }

        var keyDownPrevented = DispatchEventIfEnabled(el, "keydown", bubbles: true, cancelable: true);
        if (!keyDownPrevented && (key.Length == 1 || key.Equals("Enter", StringComparison.OrdinalIgnoreCase)))
        {
            DispatchEventIfEnabled(el, "keypress", bubbles: true, cancelable: true);
        }
        DispatchEventIfEnabled(el, "keyup", bubbles: true, cancelable: true);

        if (!keyDownPrevented &&
            key.Equals("Enter", StringComparison.OrdinalIgnoreCase) &&
            el.TagName == "input")
        {
            var form = FindEnclosingTag(el, "form");
            if (form is not null)
            {
                await SubmitFormAsync(form, el, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        DrainJsAndInvalidate();
        await ProcessPendingNavigationAsync(redirectDepth: 0, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> HoverAsync(string target, CancellationToken cancellationToken = default)
    {
        var element = ResolveTarget(target);
        if (element is null)
        {
            return Task.FromResult(false);
        }

        DispatchEventIfEnabled(element, "pointerover", bubbles: true, cancelable: true);
        DispatchEventIfEnabled(element, "pointerenter", bubbles: false, cancelable: false);
        DispatchEventIfEnabled(element, "mouseover", bubbles: true, cancelable: true);
        DispatchEventIfEnabled(element, "mouseenter", bubbles: false, cancelable: false);
        DispatchEventIfEnabled(element, "mousemove", bubbles: true, cancelable: true);
        DrainJsAndInvalidate();
        return Task.FromResult(true);
    }

    public Task ScrollAsync(float deltaX, float deltaY, string? target = null, CancellationToken cancellationToken = default)
    {
        ScrollX = Math.Max(0, ScrollX + deltaX);
        ScrollY = Math.Max(0, ScrollY + deltaY);

        var el = !string.IsNullOrWhiteSpace(target)
            ? ResolveTarget(target)
            : (DomNode?)Document;

        if (el is not null)
        {
            DispatchEventIfEnabled(el, "scroll", bubbles: el is DomDocument, cancelable: false);
        }

        DrainJsAndInvalidate();
        return Task.CompletedTask;
    }

    public async Task<DomElement?> WaitForSelectorAsync(string selector, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(0, timeout.TotalSeconds) * Stopwatch.Frequency);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = CssSelector.QuerySelector(Document, selector);
            if (match is not null)
            {
                return match;
            }

            if (Stopwatch.GetTimestamp() >= deadline)
            {
                return null;
            }

            DrainJsAndInvalidate();
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> WaitForTextAsync(string text, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(0, timeout.TotalSeconds) * Stopwatch.Frequency);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GetText().Contains(text, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (Stopwatch.GetTimestamp() >= deadline)
            {
                return false;
            }

            DrainJsAndInvalidate();
            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> WaitForNetworkIdleAsync(TimeSpan idleWindow, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(0, timeout.TotalSeconds) * Stopwatch.Frequency);
        var idleTicks = (long)(Math.Max(0, idleWindow.TotalSeconds) * Stopwatch.Frequency);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = Stopwatch.GetTimestamp();
            var lastActivity = Volatile.Read(ref _lastNetworkActivityTicks);
            if (Volatile.Read(ref _inFlightRequests) == 0 && (now - lastActivity) >= idleTicks)
            {
                return true;
            }

            if (now >= deadline)
            {
                return false;
            }

            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    public LayoutTree RenderLayout()
    {
        if (_cachedLayout is not null)
        {
            return _cachedLayout;
        }

        var styles = EnsureStyles();
        _cachedLayout = LayoutEngine.ComputeLayout(Document, styles, ViewportWidth, ViewportHeight);
        return _cachedLayout;
    }

    public byte[] ScreenshotPng(bool fullPage = false, LayoutRect? clip = null)
    {
        EnsureImagesLoaded();
        var layout = RenderLayout();
        var image = SoftwareRasterizer.Render(layout, ViewportWidth, ViewportHeight, fullPage, clip, _images);
        return PngEncoder.Encode(image.RgbaPixels, image.Width, image.Height);
    }

    public byte[] PrintPdf()
    {
        EnsureImagesLoaded();
        var layout = RenderLayout();
        return PdfWriter.RenderPdf(layout, ViewportWidth, ViewportHeight, _images);
    }

    private void EnsureImagesLoaded()
    {
        if (_imagesLoaded)
        {
            return;
        }
        LoadImagesAsync(_loadExternalResourcesForCurrentDoc, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }

    public string ToMarkdown(bool mainContentOnly = false) => MarkdownConverter.Convert(Document, Url, mainContentOnly);

    public string GetHtml() => HtmlSerializer.SerializeOuterHtml(Document);

    public string GetText() => HtmlSerializer.GetVisibleText(Document);

    public IReadOnlyList<PageLink> GetLinks()
    {
        var anchors = CssSelector.QuerySelectorAll(Document, "a[href]");
        var links = new List<PageLink>(anchors.Count);
        foreach (var a in anchors)
        {
            var rawHref = a.GetAttribute("href");
            if (string.IsNullOrWhiteSpace(rawHref))
            {
                continue;
            }

            var resolved = BrowserNetworkClient.ResolveUrl(Url, rawHref);
            var text = HtmlSerializer.GetVisibleText(a).Trim();
            links.Add(new PageLink(text, resolved));
        }
        return links;
    }

    public AccessibilitySnapshot GetAccessibilitySnapshot(bool interactiveOnly = false)
    {
        var styles = EnsureStyles();
        var snapshot = AccessibilityTree.Capture(Document, styles, interactiveOnly);
        _lastSnapshot = snapshot;
        return snapshot;
    }

    public string GetAccessibilitySnapshotDiff(bool interactiveOnly = false)
    {
        var styles = EnsureStyles();
        var previous = _lastSnapshot;
        var current = AccessibilityTree.Capture(Document, styles, interactiveOnly);
        _lastSnapshot = current;
        return AccessibilityTree.Diff(previous, current);
    }

    public string Extract(string specJson) => StructuredExtractor.ExtractJson(Document, specJson, Url);

    private async Task LoadHistoryEntryAsync(HistoryEntry entry, CancellationToken cancellationToken)
    {
        if (entry.InlineHtml is not null)
        {
            Url = entry.Url;
            StatusCode = 200;
            await LoadHtmlDocumentAsync(entry.InlineHtml, entry.Url, loadExternalResources: !entry.Url.StartsWith("about:", StringComparison.OrdinalIgnoreCase), redirectDepth: 0, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await NavigateInternalAsync(entry.Url, addToHistory: false, redirectDepth: 0, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task NavigateInternalAsync(
        string url,
        bool addToHistory,
        int redirectDepth,
        CancellationToken cancellationToken)
    {
        // Release the previous page's JS heap, DOM, images, and stylesheets before fetching
        // so peak memory does not hold old + new pages simultaneously.
        ReleaseCurrentPageState();
        var response = await FetchTrackedAsync(url, "GET", resourceType: "document", cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        await LoadNetworkResponseAsync(response, addToHistory, redirectDepth, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task LoadNetworkResponseAsync(
        NetworkResponse response,
        bool addToHistory,
        int redirectDepth,
        CancellationToken cancellationToken)
    {
        var finalUrl = response.Url;
        var statusCode = response.StatusCode;
        var tlsInfo = response.TlsInfo;
        var headers = response.Headers;
        var isPlainOrJson = response.IsPlainText || response.IsJson;
        var bodyText = response.GetBodyAsString();
        // Drop reference to the raw NetworkResponse byte[] before parsing/executing JS.
        response = null!;

        Url = finalUrl;
        StatusCode = statusCode;
        TlsInfo = tlsInfo;
        ParseCspDirectives(headers);

        if (addToHistory)
        {
            PushHistory(finalUrl, inlineHtml: null);
        }

        string html;
        if (isPlainOrJson)
        {
            var encoded = WebUtility.HtmlEncode(bodyText);
            var titleEncoded = WebUtility.HtmlEncode(finalUrl);
            html = $"<!DOCTYPE html><html><head><title>{titleEncoded}</title></head><body><pre>{encoded}</pre></body></html>";
        }
        else
        {
            html = bodyText;
        }
        bodyText = null!;

        await LoadHtmlDocumentAsync(html, finalUrl, loadExternalResources: true, redirectDepth, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task LoadHtmlDocumentAsync(
        string html,
        string baseUrl,
        bool loadExternalResources,
        int redirectDepth,
        CancellationToken cancellationToken)
    {
        ReleaseCurrentPageState();
        _loadExternalResourcesForCurrentDoc = loadExternalResources;
        Document = HtmlParser.Parse(html, baseUrl, Context.Options.MaxDomNodes);
        _executedScripts.Clear();
        _loadedLinks.Clear();
        _pendingScripts.Clear();
        _pendingLinks.Clear();
        _currentScript = null;
        _consoleLogs.Clear();
        _lastSnapshot = null;
        _pendingNavigationUrl = null;
        _pendingReload = false;
        _pendingHistoryDelta = 0;
        ScrollX = 0;
        ScrollY = 0;
        InvalidateLayout();

        await LoadStylesheetsAsync(loadExternalResources, cancellationToken).ConfigureAwait(false);
        await LoadIframesAsync(Document, baseUrl, depth: 0, loadExternalResources, cancellationToken).ConfigureAwait(false);

        if (JavaScriptEnabled)
        {
            InitializeJsRuntime();
            if (!_cspBlockScripts)
            {
                RunInitScripts();
                await ExecuteScriptsAsync(loadExternalResources, cancellationToken).ConfigureAwait(false);
                await DrainJsAndInvalidateAsync(cancellationToken).ConfigureAwait(false);

                DispatchEventIfEnabled(Document, "DOMContentLoaded", bubbles: true, cancelable: false);
                DispatchEventIfEnabled(Document, "load", bubbles: false, cancelable: false);
                await DrainJsAndInvalidateAsync(cancellationToken).ConfigureAwait(false);

                await ProcessPendingDynamicResourcesAsync(loadExternalResources, cancellationToken).ConfigureAwait(false);
            }

            await ProcessPendingNavigationAsync(redirectDepth, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _jsRuntime = null;
            _jsCallbacks = null;
        }

        if (Context.Options.AutoLoadImages)
        {
            await LoadImagesAsync(loadExternalResources, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task LoadStylesheetsAsync(bool loadExternalResources, CancellationToken cancellationToken)
    {
        if (loadExternalResources && !Context.Network.IsResourceTypeBlocked("stylesheet"))
        {
            var linkEls = CssSelector.QuerySelectorAll(Document, "link[rel][href]");
            var pending = new List<(DomElement Element, string Url)>();
            foreach (var linkEl in linkEls)
            {
                var rel = linkEl.GetAttribute("rel") ?? string.Empty;
                if (!rel.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Any(r => r.Equals("stylesheet", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var href = linkEl.GetAttribute("href");
                if (string.IsNullOrWhiteSpace(href))
                {
                    continue;
                }

                pending.Add((linkEl, BrowserNetworkClient.ResolveUrl(Url, href)));
            }

            if (pending.Count > 0)
            {
                using var gate = new SemaphoreSlim(8, 8);
                var tasks = new Task<DynamicFetchResult>[pending.Count];
                for (var i = 0; i < pending.Count; i++)
                {
                    tasks[i] = FetchDynamicResourceAsync(pending[i].Element, pending[i].Url, "stylesheet", gate, cancellationToken);
                }

                var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                for (var i = 0; i < results.Length; i++)
                {
                    var res = results[i];
                    results[i] = null!;
                    if (res.Response is { IsSuccessStatusCode: true } resp)
                    {
                        var cssText = resp.GetBodyAsString();
                        if (!string.IsNullOrWhiteSpace(cssText))
                        {
                            _linkStylesheets[res.Element] = CssParser.ParseStylesheet(cssText);
                        }
                    }
                    else if (res.Error is not null)
                    {
                        AddConsoleLog("warn", $"Failed to load stylesheet {res.ResolvedUrl}: {res.Error}");
                    }
                }
            }
        }

        _stylesDirty = true;
        RebuildActiveStylesheets();
    }

    private async Task LoadImagesAsync(bool loadExternalResources, CancellationToken cancellationToken)
    {
        _imagesLoaded = true;
        if (Context.Network.IsResourceTypeBlocked("image"))
        {
            return;
        }

        var imgEls = CssSelector.QuerySelectorAll(Document, "img[src]");
        var pending = new List<(DomElement Element, string Url)>();
        foreach (var imgEl in imgEls)
        {
            var src = imgEl.GetAttribute("src");
            if (string.IsNullOrWhiteSpace(src))
            {
                continue;
            }

            if (!loadExternalResources && !src.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            pending.Add((imgEl, BrowserNetworkClient.ResolveUrl(Url, src)));
        }

        if (pending.Count == 0)
        {
            return;
        }

        using var gate = new SemaphoreSlim(8, 8);
        var tasks = new Task<DynamicFetchResult>[pending.Count];
        for (var i = 0; i < pending.Count; i++)
        {
            tasks[i] = FetchDynamicResourceAsync(pending[i].Element, pending[i].Url, "image", gate, cancellationToken);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        for (var i = 0; i < results.Length; i++)
        {
            var res = results[i];
            results[i] = null!;
            if (res.Response is { IsSuccessStatusCode: true, Body.Length: > 0 } resp)
            {
                var decoded = ImageDecoder.Decode(resp.Body, resp.ContentType);
                if (decoded is not null)
                {
                    _images[res.Element] = decoded;
                }
            }
            else if (res.Error is not null)
            {
                AddConsoleLog("warn", $"Failed to load image {res.ResolvedUrl}: {res.Error}");
            }
        }
    }

    private async Task LoadIframesAsync(
        DomDocument ownerDoc,
        string baseUrl,
        int depth,
        bool loadExternalResources,
        CancellationToken cancellationToken)
    {
        if (depth >= MaxIframeDepth)
        {
            return;
        }

        var iframes = CssSelector.QuerySelectorAll(ownerDoc, "iframe");
        var pending = new List<(DomElement Element, string Url)>();
        var srcdocDocs = new List<(DomDocument Doc, string BaseUrl)>();

        foreach (var iframe in iframes)
        {
            // Per HTML5, <noscript> contents are inert when scripting is enabled.
            if (JavaScriptEnabled && FindEnclosingTag(iframe, "noscript") is not null)
            {
                continue;
            }

            var srcdoc = iframe.GetAttribute("srcdoc");
            if (srcdoc is not null)
            {
                var childDoc = HtmlParser.Parse(srcdoc, baseUrl, Context.Options.MaxDomNodes);
                iframe.ContentDocument = childDoc;
                srcdocDocs.Add((childDoc, baseUrl));
                continue;
            }

            var src = iframe.GetAttribute("src");
            if (string.IsNullOrWhiteSpace(src) || src.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase))
            {
                iframe.ContentDocument = HtmlParser.Parse("<!DOCTYPE html><html><head></head><body></body></html>", "about:blank", Context.Options.MaxDomNodes);
                continue;
            }

            if (!loadExternalResources)
            {
                continue;
            }

            pending.Add((iframe, BrowserNetworkClient.ResolveUrl(baseUrl, src)));
        }

        foreach (var (childDoc, childBase) in srcdocDocs)
        {
            await LoadIframesAsync(childDoc, childBase, depth + 1, loadExternalResources, cancellationToken)
                .ConfigureAwait(false);
        }

        if (pending.Count == 0)
        {
            return;
        }

        using var gate = new SemaphoreSlim(4, 4);
        var tasks = new Task<DynamicFetchResult>[pending.Count];
        for (var i = 0; i < pending.Count; i++)
        {
            tasks[i] = FetchDynamicResourceAsync(pending[i].Element, pending[i].Url, "iframe", gate, cancellationToken);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        for (var i = 0; i < results.Length; i++)
        {
            var res = results[i];
            results[i] = null!;
            if (res.Response is { IsSuccessStatusCode: true } resp)
            {
                var childHtml = (resp.IsPlainText || resp.IsJson)
                    ? $"<!DOCTYPE html><html><body><pre>{WebUtility.HtmlEncode(resp.GetBodyAsString())}</pre></body></html>"
                    : resp.GetBodyAsString();
                var childDoc = HtmlParser.Parse(childHtml, resp.Url, Context.Options.MaxDomNodes);
                res.Element.ContentDocument = childDoc;
                await LoadIframesAsync(childDoc, resp.Url, depth + 1, loadExternalResources: true, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (res.Error is not null)
            {
                AddConsoleLog("warn", $"Failed to load iframe {res.ResolvedUrl}: {res.Error}");
            }
        }
    }

    private void InitializeJsRuntime()
    {
        _jsRuntime = new JsRuntime(host: null, maxSteps: 5_000_000, sharedScriptCache: Context.ScriptCache);
        _jsCallbacks = new JsHostCallbacks
        {
            OnConsole = entry =>
            {
                _consoleLogs.Add(entry);
                if (_consoleLogs.Count > MaxConsoleLogs)
                {
                    _consoleLogs.RemoveRange(0, _consoleLogs.Count - MaxConsoleLogs);
                }
            },
            OnNavigate = targetUrl => _pendingNavigationUrl = targetUrl,
            OnReload = () => _pendingReload = true,
            OnHistoryGo = delta => _pendingHistoryDelta = delta,
            FetchSync = (fetchUrl, method, headers, body) =>
            {
                var resolved = BrowserNetworkClient.ResolveUrl(Url, fetchUrl);
                var bodyBytes = body is not null ? Encoding.UTF8.GetBytes(body) : null;
                var contentType = FindContentTypeHeader(headers);

                var beforeSeq = Context.Network.LogSequence;
                Interlocked.Increment(ref _inFlightRequests);
                Volatile.Write(ref _lastNetworkActivityTicks, Stopwatch.GetTimestamp());
                NetworkResponse resp;
                try
                {
                    resp = Context.Network.FetchSync(
                        resolved,
                        method,
                        headers,
                        bodyBytes,
                        contentType,
                        resourceType: "fetch",
                        initiatorUrl: Url,
                        upgradeInsecure: UpgradeInsecureRequests);
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlightRequests);
                    Volatile.Write(ref _lastNetworkActivityTicks, Stopwatch.GetTimestamp());
                    CaptureNewNetworkLogs(beforeSeq);
                }

                var respHeaders = resp.Headers is Dictionary<string, string> d
                    ? d
                    : new Dictionary<string, string>(resp.Headers, StringComparer.OrdinalIgnoreCase);

                return new JsFetchResponse(resp.StatusCode, resp.StatusText, resp.GetBodyAsString(), respHeaders, resp.Url);
            },
            FetchAsync = async (fetchUrl, method, headers, body) =>
            {
                var resolved = BrowserNetworkClient.ResolveUrl(Url, fetchUrl);
                var bodyBytes = body is not null ? Encoding.UTF8.GetBytes(body) : null;
                var contentType = FindContentTypeHeader(headers);

                var resp = await FetchTrackedAsync(
                        resolved,
                        method,
                        headers,
                        bodyBytes,
                        contentType,
                        resourceType: "fetch")
                    .ConfigureAwait(false);

                var respHeaders = resp.Headers is Dictionary<string, string> d
                    ? d
                    : new Dictionary<string, string>(resp.Headers, StringComparer.OrdinalIgnoreCase);

                return new JsFetchResponse(resp.StatusCode, resp.StatusText, resp.GetBodyAsString(), respHeaders, resp.Url);
            },
            GetBoundingClientRect = hostObj =>
            {
                if (hostObj is DomElement domEl)
                {
                    var rect = RenderLayout().GetBoundingRect(domEl);
                    return (rect.X, rect.Y, rect.Width, rect.Height);
                }
                return (0, 0, 0, 0);
            },
            GetViewportSize = () => (ViewportWidth, ViewportHeight),
            GetUrl = () => Url,
            GetUserAgent = () => Context.Network.UserAgent,
            GetCookies = () =>
            {
                if (Uri.TryCreate(Url, UriKind.Absolute, out var uri))
                {
                    return Context.Cookies.GetScriptCookieHeader(uri);
                }
                return string.Empty;
            },
            SetCookie = header =>
            {
                if (Uri.TryCreate(Url, UriKind.Absolute, out var uri))
                {
                    Context.Cookies.SetFromHeader(uri, header, fromScript: true);
                }
            },
            OnAlert = message => AddConsoleLog("info", $"[alert] {message}"),
            OnDomMutated = () =>
            {
                _stylesDirty = true;
                InvalidateLayout();
            },
            GetStorageBucket = (origin, isSession) => Context.GetStorageBucket(origin, isSession),
            GetComputedStyleProperty = (el, propName) =>
            {
                var styles = EnsureStyles();
                return styles.TryGetValue(el, out var style) ? style.GetCssPropertyValue(propName) : string.Empty;
            },
            GetCurrentScript = () => _currentScript,
            OnElementInserted = el =>
            {
                if (el.TagName == "script" && !_executedScripts.Contains(el))
                {
                    _pendingScripts.Enqueue(el);
                }
                else if (el.TagName == "style")
                {
                    _stylesDirty = true;
                    InvalidateLayout();
                }
                else if (el.TagName == "link" &&
                         !_loadedLinks.Contains(el) &&
                         (el.GetAttribute("rel") ?? string.Empty)
                             .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                             .Any(r => r.Equals("stylesheet", StringComparison.OrdinalIgnoreCase)))
                {
                    _pendingLinks.Enqueue(el);
                }
            },
        };

        DomBindings.Attach(_jsRuntime, Document, _jsCallbacks);
    }

    private void EnsureJsRuntime()
    {
        if (_jsRuntime is null)
        {
            InitializeJsRuntime();
        }
    }

    private void RunInitScripts()
    {
        if (_jsRuntime is null)
        {
            return;
        }

        foreach (var script in _initScripts)
        {
            ExecuteScriptSafely(script, "<init>");
        }
    }

    private async Task ExecuteScriptsAsync(bool loadExternalResources, CancellationToken cancellationToken)
    {
        if (_jsRuntime is null)
        {
            return;
        }

        var scripts = CssSelector.QuerySelectorAll(Document, "script");
        var externalToPrefetch = new List<(DomElement Element, string Url)>();
        if (loadExternalResources && !Context.Network.IsResourceTypeBlocked("script"))
        {
            foreach (var scriptEl in scripts)
            {
                if (scriptEl.HasAttribute("nomodule") || !IsExecutableScriptType(scriptEl.GetAttribute("type")))
                {
                    continue;
                }
                var src = scriptEl.GetAttribute("src");
                if (!string.IsNullOrWhiteSpace(src))
                {
                    externalToPrefetch.Add((scriptEl, BrowserNetworkClient.ResolveUrl(Url, src)));
                }
            }
        }

        Dictionary<DomElement, DynamicFetchResult>? prefetched = null;
        if (externalToPrefetch.Count > 1)
        {
            using var gate = new SemaphoreSlim(8, 8);
            var tasks = new Task<DynamicFetchResult>[externalToPrefetch.Count];
            for (var i = 0; i < externalToPrefetch.Count; i++)
            {
                tasks[i] = FetchDynamicResourceAsync(externalToPrefetch[i].Element, externalToPrefetch[i].Url, "script", gate, cancellationToken);
            }

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            prefetched = new Dictionary<DomElement, DynamicFetchResult>(results.Length, ReferenceEqualityComparer.Instance);
            for (var i = 0; i < results.Length; i++)
            {
                prefetched[results[i].Element] = results[i];
                results[i] = null!;
            }
        }

        foreach (var scriptEl in scripts)
        {
            if (prefetched is not null && prefetched.Remove(scriptEl, out var res))
            {
                if (!_executedScripts.Add(scriptEl)) continue;
                var prevScript = _currentScript;
                _currentScript = scriptEl;
                try
                {
                    if (res.Response is { IsSuccessStatusCode: true } resp)
                    {
                        var source = resp.GetBodyAsString();
                        var resUrl = res.ResolvedUrl;
                        res = null!;
                        ExecuteScriptSafely(source, resUrl);
                        DispatchEventIfEnabled(scriptEl, "load", bubbles: false, cancelable: false);
                    }
                    else
                    {
                        var detail = res.Error ?? (res.Response is not null ? $"HTTP {res.Response.StatusCode}" : "unknown error");
                        AddConsoleLog("warn", $"Failed to load script {res.ResolvedUrl}: {detail}");
                        DispatchEventIfEnabled(scriptEl, "error", bubbles: false, cancelable: false);
                    }
                }
                finally
                {
                    _currentScript = prevScript;
                }
            }
            else
            {
                await ExecuteScriptElementAsync(scriptEl, loadExternalResources, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string? FindContentTypeHeader(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return null;
        }
        foreach (var (k, v) in headers)
        {
            if (k.Equals("content-type", StringComparison.OrdinalIgnoreCase))
            {
                return v;
            }
        }
        return null;
    }

    private async Task ExecuteScriptElementAsync(DomElement scriptEl, bool loadExternalResources, CancellationToken cancellationToken)
    {
        if (_jsRuntime is null || !_executedScripts.Add(scriptEl))
        {
            return;
        }

        if (scriptEl.HasAttribute("nomodule") || !IsExecutableScriptType(scriptEl.GetAttribute("type")))
        {
            return;
        }

        var prevScript = _currentScript;
        _currentScript = scriptEl;
        try
        {
            var src = scriptEl.GetAttribute("src");
            if (!string.IsNullOrWhiteSpace(src))
            {
                if (!loadExternalResources || Context.Network.IsResourceTypeBlocked("script"))
                {
                    return;
                }

                var resolved = BrowserNetworkClient.ResolveUrl(Url, src);
                try
                {
                    var resp = await FetchTrackedAsync(resolved, "GET", resourceType: "script", cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        ExecuteScriptSafely(resp.GetBodyAsString(), resolved);
                        DispatchEventIfEnabled(scriptEl, "load", bubbles: false, cancelable: false);
                    }
                    else
                    {
                        AddConsoleLog("warn", $"Script {resolved} returned HTTP {resp.StatusCode}");
                        DispatchEventIfEnabled(scriptEl, "error", bubbles: false, cancelable: false);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or NotSupportedException or ArgumentException or UnauthorizedAccessException)
                {
                    AddConsoleLog("warn", $"Failed to load script {resolved}: {ex.Message}");
                    DispatchEventIfEnabled(scriptEl, "error", bubbles: false, cancelable: false);
                }
            }
            else
            {
                var inline = scriptEl.TextContent;
                if (!string.IsNullOrWhiteSpace(inline))
                {
                    ExecuteScriptSafely(inline, Url);
                }
            }
        }
        finally
        {
            _currentScript = prevScript;
        }
    }

    private sealed record DynamicFetchResult(
        DomElement Element,
        string ResolvedUrl,
        NetworkResponse? Response,
        string? Error);

    private async Task<DynamicFetchResult> FetchDynamicResourceAsync(
        DomElement element,
        string resolvedUrl,
        string resourceType,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var resp = await FetchTrackedAsync(resolvedUrl, "GET", resourceType: resourceType, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return new DynamicFetchResult(element, resolvedUrl, resp, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or NotSupportedException or ArgumentException or UnauthorizedAccessException)
        {
            return new DynamicFetchResult(element, resolvedUrl, null, ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ProcessPendingDynamicResourcesAsync(bool loadExternalResources, CancellationToken cancellationToken)
    {
        if (!loadExternalResources || _jsRuntime is null)
        {
            return;
        }

        const int maxRounds = 24;
        const int maxDurationMs = 12_000;
        const int maxConcurrency = 8;

        var budget = Stopwatch.StartNew();
        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        for (var round = 0; round < maxRounds && budget.ElapsedMilliseconds < maxDurationMs; round++)
        {
            var linksBatch = new List<(DomElement Element, string Url)>();
            while (_pendingLinks.Count > 0)
            {
                var linkEl = _pendingLinks.Dequeue();
                if (_loadedLinks.Contains(linkEl)) continue;
                var href = linkEl.GetAttribute("href");
                if (string.IsNullOrWhiteSpace(href))
                {
                    continue;
                }
                _loadedLinks.Add(linkEl);
                if (Context.Network.IsResourceTypeBlocked("stylesheet"))
                {
                    continue;
                }
                linksBatch.Add((linkEl, BrowserNetworkClient.ResolveUrl(Url, href)));
            }

            var scriptItems = new List<(DomElement Element, string? Url)>();
            var externalScriptFetches = new List<(DomElement Element, string Url)>();
            while (_pendingScripts.Count > 0)
            {
                var scriptEl = _pendingScripts.Dequeue();
                if (_executedScripts.Contains(scriptEl)) continue;
                if (scriptEl.HasAttribute("nomodule") || !IsExecutableScriptType(scriptEl.GetAttribute("type")))
                {
                    _executedScripts.Add(scriptEl);
                    continue;
                }

                var src = scriptEl.GetAttribute("src");
                if (!string.IsNullOrWhiteSpace(src))
                {
                    if (Context.Network.IsResourceTypeBlocked("script"))
                    {
                        _executedScripts.Add(scriptEl);
                        continue;
                    }
                    var resolved = BrowserNetworkClient.ResolveUrl(Url, src);
                    scriptItems.Add((scriptEl, resolved));
                    externalScriptFetches.Add((scriptEl, resolved));
                }
                else
                {
                    scriptItems.Add((scriptEl, null));
                }
            }

            if (linksBatch.Count == 0 && scriptItems.Count == 0)
            {
                if (_jsRuntime.HasPendingDueTasks(JsRuntime.DefaultMaxTimerAdvanceMs) || _jsRuntime.HasPendingAsyncFetches)
                {
                    await DrainJsAndInvalidateAsync(cancellationToken).ConfigureAwait(false);
                    if (_pendingLinks.Count > 0 || _pendingScripts.Count > 0)
                    {
                        continue;
                    }
                }
                break;
            }

            // Fetch all pending stylesheets and external scripts in parallel with bounded concurrency.
            var linkTasks = new Task<DynamicFetchResult>[linksBatch.Count];
            for (var i = 0; i < linksBatch.Count; i++)
            {
                linkTasks[i] = FetchDynamicResourceAsync(
                    linksBatch[i].Element,
                    linksBatch[i].Url,
                    "stylesheet",
                    gate,
                    cancellationToken);
            }

            var scriptTasks = new Task<DynamicFetchResult>[externalScriptFetches.Count];
            for (var i = 0; i < externalScriptFetches.Count; i++)
            {
                scriptTasks[i] = FetchDynamicResourceAsync(
                    externalScriptFetches[i].Element,
                    externalScriptFetches[i].Url,
                    "script",
                    gate,
                    cancellationToken);
            }

            var linkResults = linkTasks.Length > 0 ? await Task.WhenAll(linkTasks).ConfigureAwait(false) : [];
            var scriptResults = scriptTasks.Length > 0 ? await Task.WhenAll(scriptTasks).ConfigureAwait(false) : [];

            var scriptResultMap = new Dictionary<DomElement, DynamicFetchResult>(scriptResults.Length, ReferenceEqualityComparer.Instance);
            foreach (var sr in scriptResults)
            {
                scriptResultMap[sr.Element] = sr;
            }

            // Apply fetched stylesheets and dispatch load/error in queue order.
            for (var i = 0; i < linkResults.Length; i++)
            {
                var res = linkResults[i];
                linkResults[i] = null!;
                if (res.Response is { IsSuccessStatusCode: true } resp)
                {
                    var cssText = resp.GetBodyAsString();
                    if (!string.IsNullOrWhiteSpace(cssText))
                    {
                        _linkStylesheets[res.Element] = CssParser.ParseStylesheet(cssText);
                        _stylesDirty = true;
                        InvalidateLayout();
                    }
                    DispatchEventIfEnabled(res.Element, "load", bubbles: false, cancelable: false);
                }
                else
                {
                    if (res.Error is not null)
                    {
                        AddConsoleLog("warn", $"Failed to load stylesheet {res.ResolvedUrl}: {res.Error}");
                    }
                    DispatchEventIfEnabled(res.Element, "error", bubbles: false, cancelable: false);
                }
            }
            linkResults = [];

            // Execute inline & fetched external scripts in exact original queue order.
            foreach (var (scriptEl, resolvedUrl) in scriptItems)
            {
                if (!_executedScripts.Add(scriptEl)) continue;
                var prevScript = _currentScript;
                _currentScript = scriptEl;
                try
                {
                    if (resolvedUrl is null)
                    {
                        var inline = scriptEl.TextContent;
                        if (!string.IsNullOrWhiteSpace(inline))
                        {
                            ExecuteScriptSafely(inline, Url);
                        }
                    }
                    else if (scriptResultMap.Remove(scriptEl, out var res))
                    {
                        if (res.Response is { IsSuccessStatusCode: true } resp)
                        {
                            var scriptSource = resp.GetBodyAsString();
                            var resUrl = res.ResolvedUrl;
                            res = null!;
                            ExecuteScriptSafely(scriptSource, resUrl);
                            DispatchEventIfEnabled(scriptEl, "load", bubbles: false, cancelable: false);
                        }
                        else
                        {
                            var detail = res.Error ?? (res.Response is not null ? $"HTTP {res.Response.StatusCode}" : "unknown error");
                            AddConsoleLog("warn", $"Failed to load script {res.ResolvedUrl}: {detail}");
                            DispatchEventIfEnabled(scriptEl, "error", bubbles: false, cancelable: false);
                        }
                    }
                }
                finally
                {
                    _currentScript = prevScript;
                }
            }
            scriptResults = [];
            scriptResultMap.Clear();

            await DrainJsAndInvalidateAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void ExecuteScriptSafely(string code, string source)
    {
        if (_jsRuntime is null)
        {
            return;
        }

        try
        {
            _jsRuntime.Evaluate(code);
        }
        catch (Exception ex)
        {
            AddConsoleLog("error", $"Script error in {source}: {ex.Message}");
        }
    }

    private static bool IsExecutableScriptType(string? typeAttr)
    {
        if (string.IsNullOrWhiteSpace(typeAttr))
        {
            return true;
        }

        var normalized = typeAttr.Trim().ToLowerInvariant();
        return normalized is "text/javascript" or "application/javascript" or "text/ecmascript"
            or "application/ecmascript" or "module";
    }

    private async Task ActivateElementAsync(DomElement element, CancellationToken cancellationToken)
    {
        var defaultPrevented = DispatchEventIfEnabled(element, "click", bubbles: true, cancelable: true);
        if (defaultPrevented)
        {
            DrainJsAndInvalidate();
            await ProcessPendingNavigationAsync(redirectDepth: 0, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Handle <label for="..."> forwarding to control.
        if (element.TagName == "label")
        {
            var forId = element.GetAttribute("for");
            if (!string.IsNullOrEmpty(forId))
            {
                var target = Document.GetElementById(forId);
                if (target is not null && !ReferenceEquals(target, element))
                {
                    await ActivateElementAsync(target, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
        }

        if (element.TagName == "input")
        {
            var inputType = (element.GetAttribute("type") ?? "text").ToLowerInvariant();
            if (inputType == "checkbox")
            {
                element.Checked = !element.Checked;
                DispatchEventIfEnabled(element, "input", bubbles: true, cancelable: false);
                DispatchEventIfEnabled(element, "change", bubbles: true, cancelable: false);
                DrainJsAndInvalidate();
                return;
            }

            if (inputType == "radio")
            {
                var name = element.GetAttribute("name");
                if (!string.IsNullOrEmpty(name))
                {
                    var scope = (DomNode?)FindEnclosingTag(element, "form") ?? Document;
                    foreach (var other in CssSelector.QuerySelectorAll(scope, "input[type=\"radio\"]"))
                    {
                        if (string.Equals(other.GetAttribute("name"), name, StringComparison.Ordinal))
                        {
                            other.Checked = false;
                        }
                    }
                }
                element.Checked = true;
                DispatchEventIfEnabled(element, "input", bubbles: true, cancelable: false);
                DispatchEventIfEnabled(element, "change", bubbles: true, cancelable: false);
                DrainJsAndInvalidate();
                return;
            }

            if (inputType == "submit")
            {
                var form = FindEnclosingTag(element, "form");
                if (form is not null)
                {
                    await SubmitFormAsync(form, element, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }

            if (inputType == "reset")
            {
                var form = FindEnclosingTag(element, "form");
                if (form is not null)
                {
                    ResetForm(form);
                    return;
                }
            }
        }

        if (element.TagName == "button")
        {
            var btnType = (element.GetAttribute("type") ?? "submit").ToLowerInvariant();
            var form = FindEnclosingTag(element, "form");
            if (form is not null)
            {
                if (btnType == "reset")
                {
                    ResetForm(form);
                    return;
                }
                if (btnType != "button")
                {
                    await SubmitFormAsync(form, element, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
        }

        var anchor = element.TagName == "a" && element.HasAttribute("href")
            ? element
            : FindEnclosingTag(element, "a");

        if (anchor is not null)
        {
            var href = anchor.GetAttribute("href");
            if (!string.IsNullOrWhiteSpace(href))
            {
                if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
                {
                    if (JavaScriptEnabled)
                    {
                        var jsCode = Uri.UnescapeDataString(href["javascript:".Length..]);
                        ExecuteScriptSafely(jsCode, href);
                        DrainJsAndInvalidate();
                        await ProcessPendingNavigationAsync(redirectDepth: 0, cancellationToken).ConfigureAwait(false);
                    }
                    return;
                }

                if (!href.StartsWith('#'))
                {
                    var resolved = BrowserNetworkClient.ResolveUrl(Url, href);
                    await NavigateInternalAsync(resolved, addToHistory: true, redirectDepth: 0, cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
            }
        }

        DrainJsAndInvalidate();
        await ProcessPendingNavigationAsync(redirectDepth: 0, cancellationToken).ConfigureAwait(false);
    }

    private async Task SubmitFormAsync(DomElement form, DomElement? submitter, CancellationToken cancellationToken)
    {
        var prevented = DispatchEventIfEnabled(form, "submit", bubbles: true, cancelable: true);
        if (prevented)
        {
            DrainJsAndInvalidate();
            await ProcessPendingNavigationAsync(redirectDepth: 0, cancellationToken).ConfigureAwait(false);
            return;
        }

        var pairs = CollectFormData(form, submitter);
        var encodedPairs = string.Join('&', pairs.Select(p =>
            $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));

        var method = (form.GetAttribute("method") ?? "GET").Trim().ToUpperInvariant();
        var actionAttr = form.GetAttribute("action");
        var actionUrl = string.IsNullOrWhiteSpace(actionAttr)
            ? Url
            : BrowserNetworkClient.ResolveUrl(Url, actionAttr);

        if (method == "POST")
        {
            var bodyBytes = Encoding.UTF8.GetBytes(encodedPairs);
            var response = await FetchTrackedAsync(
                    actionUrl,
                    "POST",
                    body: bodyBytes,
                    contentType: "application/x-www-form-urlencoded",
                    resourceType: "document",
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await LoadNetworkResponseAsync(response, addToHistory: true, redirectDepth: 0, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var hashIdx = actionUrl.IndexOf('#');
            var fragment = hashIdx >= 0 ? actionUrl[hashIdx..] : string.Empty;
            var withoutHash = hashIdx >= 0 ? actionUrl[..hashIdx] : actionUrl;
            var queryIdx = withoutHash.IndexOf('?');
            var baseUrl = queryIdx >= 0 ? withoutHash[..queryIdx] : withoutHash;

            var targetUrl = string.IsNullOrEmpty(encodedPairs)
                ? baseUrl + fragment
                : $"{baseUrl}?{encodedPairs}{fragment}";

            await NavigateInternalAsync(targetUrl, addToHistory: true, redirectDepth: 0, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static List<KeyValuePair<string, string>> CollectFormData(DomElement form, DomElement? submitter)
    {
        var result = new List<KeyValuePair<string, string>>();
        var controls = CssSelector.QuerySelectorAll(form, "input, textarea, select, button");

        foreach (var ctrl in controls)
        {
            if (ctrl.Disabled)
            {
                continue;
            }

            var name = ctrl.GetAttribute("name");
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            if (ctrl.TagName == "input")
            {
                var type = (ctrl.GetAttribute("type") ?? "text").ToLowerInvariant();
                if (type is "button" or "reset" or "file" or "image")
                {
                    continue;
                }
                if (type == "submit" && !ReferenceEquals(ctrl, submitter))
                {
                    continue;
                }
                if (type is "checkbox" or "radio")
                {
                    if (!ctrl.Checked)
                    {
                        continue;
                    }
                    var val = ctrl.GetAttribute("value");
                    result.Add(new KeyValuePair<string, string>(name, string.IsNullOrEmpty(val) ? "on" : val));
                    continue;
                }
                result.Add(new KeyValuePair<string, string>(name, ctrl.Value));
            }
            else if (ctrl.TagName == "button")
            {
                if (ReferenceEquals(ctrl, submitter))
                {
                    result.Add(new KeyValuePair<string, string>(name, ctrl.GetAttribute("value") ?? string.Empty));
                }
            }
            else if (ctrl.TagName == "textarea")
            {
                result.Add(new KeyValuePair<string, string>(name, ctrl.Value));
            }
            else if (ctrl.TagName == "select")
            {
                result.Add(new KeyValuePair<string, string>(name, ctrl.Value));
            }
        }

        return result;
    }

    private void ResetForm(DomElement form)
    {
        foreach (var ctrl in CssSelector.QuerySelectorAll(form, "input, textarea, select"))
        {
            if (ctrl.TagName == "input")
            {
                var type = (ctrl.GetAttribute("type") ?? "text").ToLowerInvariant();
                if (type is "checkbox" or "radio")
                {
                    ctrl.Checked = ctrl.HasAttribute("checked");
                }
                else
                {
                    ctrl.Value = ctrl.GetAttribute("value") ?? string.Empty;
                }
            }
            else if (ctrl.TagName == "textarea")
            {
                ctrl.Value = ctrl.TextContent;
            }
        }
        DispatchEventIfEnabled(form, "reset", bubbles: true, cancelable: false);
        DrainJsAndInvalidate();
    }

    private async Task ProcessPendingNavigationAsync(int redirectDepth, CancellationToken cancellationToken)
    {
        if (redirectDepth >= MaxPendingNavigations)
        {
            return;
        }

        if (_pendingReload)
        {
            _pendingReload = false;
            await ReloadAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_pendingHistoryDelta != 0)
        {
            var delta = _pendingHistoryDelta;
            _pendingHistoryDelta = 0;
            var targetIdx = _historyIndex + delta;
            if (targetIdx >= 0 && targetIdx < _history.Count)
            {
                _historyIndex = targetIdx;
                await LoadHistoryEntryAsync(_history[_historyIndex], cancellationToken).ConfigureAwait(false);
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(_pendingNavigationUrl))
        {
            var nextUrl = BrowserNetworkClient.ResolveUrl(Url, _pendingNavigationUrl);
            _pendingNavigationUrl = null;
            await NavigateInternalAsync(nextUrl, addToHistory: true, redirectDepth + 1, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private bool DispatchEventIfEnabled(DomNode target, string eventType, bool bubbles, bool cancelable)
    {
        if (!JavaScriptEnabled || _jsRuntime is null)
        {
            return false;
        }

        try
        {
            return DomBindings.DispatchDomEvent(_jsRuntime, target, eventType, bubbles, cancelable);
        }
        catch (Exception ex)
        {
            AddConsoleLog("error", $"Event '{eventType}' error: {ex.Message}");
            return false;
        }
    }

    private async Task DrainJsAndInvalidateAsync(CancellationToken cancellationToken)
    {
        if (_jsRuntime is null)
        {
            _stylesDirty = true;
            InvalidateLayout();
            return;
        }

        var budget = Stopwatch.StartNew();
        const int maxAsyncWaitMs = 8_000;
        const int maxDrainRounds = 64;

        for (var round = 0; round < maxDrainRounds; round++)
        {
            DrainJsAndInvalidate();

            if (!_jsRuntime.HasPendingAsyncFetches)
            {
                break;
            }

            var remainingMs = maxAsyncWaitMs - (int)budget.ElapsedMilliseconds;
            if (remainingMs <= 0)
            {
                break;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(remainingMs);
            try
            {
                await _jsRuntime.WaitForAnyPendingAsyncFetchAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                _jsRuntime.DrainCompletedAsyncFetches();
            }
            catch (Exception ex)
            {
                AddConsoleLog("error", $"Async fetch error: {ex.Message}");
            }
        }

        DrainJsAndInvalidate();
    }

    private void DrainJsAndInvalidate()
    {
        if (_jsRuntime is not null)
        {
            try
            {
                _jsRuntime.DrainMicrotasksAndTimers(256, JsRuntime.DefaultMaxTimerAdvanceMs);
            }
            catch (Exception ex)
            {
                AddConsoleLog("error", $"Microtask/timer error: {ex.Message}");
            }
        }
        _stylesDirty = true;
        InvalidateLayout();
    }

    private void RebuildActiveStylesheets()
    {
        _stylesheets.Clear();
        var activeStyleElements = new HashSet<DomElement>(ReferenceEqualityComparer.Instance);

        foreach (var el in CssSelector.QuerySelectorAll(Document, "style, link[rel][href]"))
        {
            if (el.TagName == "style")
            {
                activeStyleElements.Add(el);
                var cssText = el.DynamicStyleRules is { } rules
                    ? string.Join('\n', rules)
                    : el.TextContent;

                if (!string.IsNullOrWhiteSpace(cssText))
                {
                    if (!_styleSheetCache.TryGetValue(el, out var cached) ||
                        !string.Equals(cached.Source, cssText, StringComparison.Ordinal))
                    {
                        cached = (cssText, CssParser.ParseStylesheet(cssText));
                        _styleSheetCache[el] = cached;
                    }
                    _stylesheets.Add(cached.Sheet);
                }
                else
                {
                    _styleSheetCache.Remove(el);
                }
            }
            else if (el.TagName == "link" && _linkStylesheets.TryGetValue(el, out var linkSheet))
            {
                _stylesheets.Add(linkSheet);
            }
        }

        // Drop cache entries for removed <style> elements to avoid retaining detached DOM nodes.
        if (_styleSheetCache.Count > activeStyleElements.Count)
        {
            List<DomElement>? toRemove = null;
            foreach (var key in _styleSheetCache.Keys)
            {
                if (!activeStyleElements.Contains(key))
                {
                    (toRemove ??= []).Add(key);
                }
            }
            if (toRemove is not null)
            {
                foreach (var key in toRemove)
                {
                    _styleSheetCache.Remove(key);
                }
            }
        }

        _stylesDirty = false;
    }

    private Dictionary<DomElement, ComputedStyle> EnsureStyles()
    {
        if (_stylesDirty)
        {
            RebuildActiveStylesheets();
        }
        if (_cachedStyles is null)
        {
            _cachedStyles = StyleResolver.ComputeStyles(Document, _stylesheets, ViewportWidth, ViewportHeight);
        }
        return _cachedStyles;
    }

    private void InvalidateLayout()
    {
        _cachedStyles = null;
        _cachedLayout = null;
    }

    internal void Release()
    {
        ReleaseCurrentPageState();
        _networkLogs.Clear();
        _history.Clear();
        _historyIndex = -1;
    }

    private void ReleaseCurrentPageState()
    {
        var oldRuntime = _jsRuntime;
        _jsRuntime = null;
        _jsCallbacks = null;
        if (oldRuntime is not null)
        {
            DomBindings.Detach(oldRuntime);
        }

        _currentScript = null;
        _cachedStyles = null;
        _cachedLayout = null;
        _lastSnapshot = null;
        _pendingNavigationUrl = null;
        _pendingReload = false;
        _pendingHistoryDelta = 0;
        _stylesheets.Clear();
        _linkStylesheets.Clear();
        _styleSheetCache.Clear();
        _images.Clear();
        _executedScripts.Clear();
        _loadedLinks.Clear();
        _pendingScripts.Clear();
        _pendingLinks.Clear();
        _consoleLogs.Clear();
        _stylesDirty = true;
        _imagesLoaded = false;
        _loadExternalResourcesForCurrentDoc = false;
        ScrollX = 0;
        ScrollY = 0;
        Document = new DomDocument(Url);
    }

    private void AddConsoleLog(string level, string text)
    {
        _consoleLogs.Add(new JsConsoleEntry(level, text, DateTimeOffset.UtcNow));
        if (_consoleLogs.Count > MaxConsoleLogs)
        {
            _consoleLogs.RemoveRange(0, _consoleLogs.Count - MaxConsoleLogs);
        }
    }

    private void PushHistory(string url, string? inlineHtml)
    {
        if (_historyIndex < _history.Count - 1)
        {
            _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
        }
        _history.Add(new HistoryEntry(url, inlineHtml));
        if (_history.Count > MaxHistoryEntries)
        {
            _history.RemoveAt(0);
        }

        // Drop inline HTML bodies from older history entries to bound retained memory.
        var inlineCutoff = _history.Count - MaxHistoryInlineHtmlEntries;
        for (var i = 0; i < inlineCutoff; i++)
        {
            if (_history[i].InlineHtml is not null)
            {
                _history[i] = _history[i] with { InlineHtml = null };
            }
        }

        _historyIndex = _history.Count - 1;
    }

    private async Task<NetworkResponse> FetchTrackedAsync(
        string url,
        string method,
        IReadOnlyDictionary<string, string>? headers = null,
        byte[]? body = null,
        string? contentType = null,
        string resourceType = "other",
        CancellationToken cancellationToken = default)
    {
        var beforeSeq = Context.Network.LogSequence;
        Interlocked.Increment(ref _inFlightRequests);
        Volatile.Write(ref _lastNetworkActivityTicks, Stopwatch.GetTimestamp());
        try
        {
            var initiator = resourceType.Equals("document", StringComparison.OrdinalIgnoreCase) ? null : Url;
            return await Context.Network.FetchAsync(
                    url,
                    method,
                    headers,
                    body,
                    contentType,
                    cancellationToken,
                    resourceType,
                    initiatorUrl: initiator,
                    upgradeInsecure: UpgradeInsecureRequests)
                .ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightRequests);
            Volatile.Write(ref _lastNetworkActivityTicks, Stopwatch.GetTimestamp());
            CaptureNewNetworkLogs(beforeSeq);
        }
    }

    private void CaptureNewNetworkLogs(long afterSequence)
    {
        Context.Network.CopyLogsSince(afterSequence, _networkLogs, MaxNetworkLogs);
    }

    private void ParseCspDirectives(IReadOnlyDictionary<string, string> headers)
    {
        UpgradeInsecureRequests = false;
        _cspBlockScripts = false;

        if (!headers.TryGetValue("Content-Security-Policy", out var csp) || string.IsNullOrWhiteSpace(csp))
        {
            return;
        }

        var directives = csp.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var directive in directives)
        {
            if (directive.Equals("upgrade-insecure-requests", StringComparison.OrdinalIgnoreCase))
            {
                UpgradeInsecureRequests = true;
            }
            else if (directive.StartsWith("script-src", StringComparison.OrdinalIgnoreCase))
            {
                var parts = directive.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 2 && parts[1].Equals("'none'", StringComparison.OrdinalIgnoreCase))
                {
                    _cspBlockScripts = true;
                }
            }
        }
    }

    private static DomElement? FindEnclosingTag(DomElement start, string tagName)
    {
        var current = start.ParentNode;
        while (current is DomElement el)
        {
            if (el.TagName == tagName)
            {
                return el;
            }
            current = el.ParentNode;
        }
        return null;
    }
}
