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
}

public sealed class BrowserContext : IDisposable
{
    private readonly Lock _lock = new();
    private readonly List<BrowserPage> _pages = [];
    private int _nextPageNumber;
    private bool _disposed;

    public string Id { get; }
    public BrowserOptions Options { get; }
    public CookieStore Cookies { get; }
    public BrowserNetworkClient Network { get; }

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
        Network = new BrowserNetworkClient(Cookies, Options.Timeout, Options.UserAgent);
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

        lock (_lock)
        {
            var idx = _pages.FindIndex(p => p.Id.Equals(id, StringComparison.Ordinal));
            if (idx < 0)
            {
                return false;
            }
            _pages.RemoveAt(idx);
            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        lock (_lock)
        {
            _pages.Clear();
        }
        Network.Dispose();
    }
}
