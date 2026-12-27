using System.Text;
using System.Text.Json;
using DotBrowser.Core.JavaScript;
using DotBrowser.Core.Network;

namespace DotBrowser.Core.Browser;

public sealed record PageLink(string Text, string Href);

public sealed class BrowserOptions
{
    public int ViewportWidth { get; set; } = 1280;
    public int ViewportHeight { get; set; } = 720;
    public bool JavaScriptEnabled { get; set; } = true;
    public string UserAgent { get; set; } = BrowserNetworkClient.DefaultUserAgent;
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
    public Dictionary<string, string> ExtraHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Phase 2 security, hardening & proxy options
    public bool AllowFileUrls { get; set; } = true;
    public bool BlockPrivateIps { get; set; }
    public long MaxResponseBytes { get; set; } = 20 * 1024 * 1024;
    public int MaxDomNodes { get; set; } = 100_000;
    public string? ProxyUrl { get; set; }
    public HashSet<string> BlockedResourceTypes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public TlsOptions Tls { get; set; } = new();
    public bool AutoLoadImages { get; set; }
}

public sealed class BrowserContext : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<BrowserPage> _pages = [];
    private readonly Dictionary<string, Dictionary<string, string>> _localStorage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _sessionStorage = new(StringComparer.OrdinalIgnoreCase);
    private int _nextPageNumber;
    private bool _disposed;

    public string Id { get; }
    public BrowserOptions Options { get; }
    public CookieStore Cookies { get; }
    public HstsStore Hsts { get; }
    public BrowserNetworkClient Network { get; }
    public JsCompiledScriptCache ScriptCache { get; } = new();

    public IReadOnlyList<BrowserPage> Pages
    {
        get
        {
            lock (_lock)
            {
                return [.. _pages];
            }
        }
    }

    public BrowserContext(BrowserOptions? options = null)
    {
        Id = $"ctx-{Guid.NewGuid():N}";
        Options = options ?? new BrowserOptions();
        Cookies = new CookieStore();
        Hsts = new HstsStore();
        Network = new BrowserNetworkClient(
            cookieStore: Cookies,
            timeout: Options.Timeout,
            userAgent: Options.UserAgent,
            proxyUrl: Options.ProxyUrl,
            allowFileUrls: Options.AllowFileUrls,
            blockPrivateIps: Options.BlockPrivateIps,
            maxResponseBytes: Options.MaxResponseBytes,
            blockedResourceTypes: Options.BlockedResourceTypes,
            tlsOptions: Options.Tls,
            hstsStore: Hsts);
        if (Options.ExtraHeaders.Count > 0)
        {
            Network.SetExtraHeaders(Options.ExtraHeaders);
        }
    }

    public BrowserPage NewPage(string? id = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_lock)
        {
            var pageId = string.IsNullOrWhiteSpace(id)
                ? $"page-{Interlocked.Increment(ref _nextPageNumber)}"
                : id;

            var page = new BrowserPage(this, pageId);
            _pages.Add(page);
            return page;
        }
    }

    public BrowserPage? GetPage(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        lock (_lock)
        {
            return _pages.Find(p => p.Id.Equals(id, StringComparison.Ordinal));
        }
    }

    public bool ClosePage(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        BrowserPage? removed;
        lock (_lock)
        {
            var idx = _pages.FindIndex(p => p.Id.Equals(id, StringComparison.Ordinal));
            if (idx < 0)
            {
                return false;
            }
            removed = _pages[idx];
            _pages.RemoveAt(idx);
        }
        removed.Release();
        return true;
    }

    public Dictionary<string, string> GetStorageBucket(string origin, bool isSession)
    {
        var key = string.IsNullOrWhiteSpace(origin) ? "null" : origin.Trim();
        lock (_lock)
        {
            var map = isSession ? _sessionStorage : _localStorage;
            if (!map.TryGetValue(key, out var bucket))
            {
                bucket = new Dictionary<string, string>(StringComparer.Ordinal);
                map[key] = bucket;
            }
            return bucket;
        }
    }

    public string ExportStorageStateJson()
    {
        var cookies = Cookies.GetAllCookies();
        List<(string Origin, List<(string Name, string Value)> Items)> originsSnapshot;
        lock (_lock)
        {
            originsSnapshot = new List<(string, List<(string, string)>)>(_localStorage.Count);
            foreach (var (origin, bucket) in _localStorage)
            {
                if (bucket.Count == 0)
                {
                    continue;
                }
                var items = new List<(string, string)>(bucket.Count);
                foreach (var (name, value) in bucket)
                {
                    items.Add((name, value));
                }
                originsSnapshot.Add((origin, items));
            }
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();

            writer.WriteStartArray("cookies");
            foreach (var cookie in cookies)
            {
                writer.WriteStartObject();
                writer.WriteString("name", cookie.Name);
                writer.WriteString("value", cookie.Value);
                writer.WriteString("domain", cookie.Domain);
                writer.WriteString("path", cookie.Path);
                writer.WriteNumber("expires", cookie.Expires.HasValue ? cookie.Expires.Value.ToUnixTimeSeconds() : -1);
                writer.WriteBoolean("httpOnly", cookie.HttpOnly);
                writer.WriteBoolean("secure", cookie.Secure);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("origins");
            foreach (var (origin, items) in originsSnapshot)
            {
                writer.WriteStartObject();
                writer.WriteString("origin", origin);
                writer.WriteStartArray("localStorage");
                foreach (var (name, value) in items)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", name);
                    writer.WriteString("value", value);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public void ImportStorageStateJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("cookies", out var cookiesProp) && cookiesProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in cookiesProp.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var value = item.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
                var domain = item.TryGetProperty("domain", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? string.Empty : string.Empty;
                var path = item.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "/" : "/";
                var httpOnly = item.TryGetProperty("httpOnly", out var ho) && ho.ValueKind == JsonValueKind.True;
                var secure = item.TryGetProperty("secure", out var sec) && sec.ValueKind == JsonValueKind.True;

                DateTimeOffset? expires = null;
                if (item.TryGetProperty("expires", out var exp) && exp.ValueKind == JsonValueKind.Number)
                {
                    var ts = exp.GetDouble();
                    if (ts > 0)
                    {
                        expires = DateTimeOffset.FromUnixTimeSeconds((long)ts);
                    }
                }

                Cookies.SetCookie(new BrowserCookie(name, value, domain, path, secure, httpOnly, expires));
            }
        }

        if (root.TryGetProperty("origins", out var originsProp) && originsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var originEntry in originsProp.EnumerateArray())
            {
                if (originEntry.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var origin = originEntry.TryGetProperty("origin", out var o) && o.ValueKind == JsonValueKind.String
                    ? o.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(origin))
                {
                    continue;
                }

                if (!originEntry.TryGetProperty("localStorage", out var lsProp) || lsProp.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var bucket = GetStorageBucket(origin, isSession: false);
                foreach (var kv in lsProp.EnumerateArray())
                {
                    if (kv.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    var name = kv.TryGetProperty("name", out var kn) && kn.ValueKind == JsonValueKind.String ? kn.GetString() : null;
                    if (name is null)
                    {
                        continue;
                    }
                    var value = kv.TryGetProperty("value", out var kvVal) && kvVal.ValueKind == JsonValueKind.String ? kvVal.GetString() ?? string.Empty : string.Empty;
                    bucket[name] = value;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        BrowserPage[] pagesToRelease;
        lock (_lock)
        {
            pagesToRelease = [.. _pages];
            _pages.Clear();
            _localStorage.Clear();
            _sessionStorage.Clear();
        }
        foreach (var page in pagesToRelease)
        {
            page.Release();
        }
        ScriptCache.Clear();
        Network.Dispose();
    }
}
