using System.Globalization;
using System.Net;

namespace DotBrowser.Core.Network;

public sealed record BrowserCookie(
    string Name,
    string Value,
    string Domain = "",
    string Path = "/",
    bool Secure = false,
    bool HttpOnly = false,
    DateTimeOffset? Expires = null);

public sealed class CookieStore
{
    private readonly Lock _lock = new();

    public CookieContainer Container { get; } = new();

    public void SetCookie(BrowserCookie cookie, Uri? defaultUri = null)
    {
        ArgumentNullException.ThrowIfNull(cookie);
        if (string.IsNullOrWhiteSpace(cookie.Name))
        {
            return;
        }

        var path = string.IsNullOrWhiteSpace(cookie.Path) ? "/" : cookie.Path;
        var domain = cookie.Domain?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(domain))
        {
            if (defaultUri is null || string.IsNullOrEmpty(defaultUri.Host))
            {
                return;
            }
            domain = defaultUri.Host;
        }

        var netCookie = new Cookie(cookie.Name.Trim(), cookie.Value ?? string.Empty, path, domain)
        {
            Secure = cookie.Secure,
            HttpOnly = cookie.HttpOnly,
        };

        if (cookie.Expires.HasValue)
        {
            var utc = cookie.Expires.Value.UtcDateTime;
            if (utc <= DateTime.UtcNow)
            {
                netCookie.Expired = true;
                netCookie.Expires = utc;
            }
            else
            {
                netCookie.Expires = utc;
            }
        }

        lock (_lock)
        {
            try
            {
                if (defaultUri is not null &&
                    (defaultUri.Scheme == Uri.UriSchemeHttp || defaultUri.Scheme == Uri.UriSchemeHttps))
                {
                    Container.Add(defaultUri, netCookie);
                }
                else
                {
                    var scheme = cookie.Secure ? "https" : "http";
                    var host = domain.TrimStart('.');
                    var uri = new Uri($"{scheme}://{host}{path}");
                    Container.Add(uri, netCookie);
                }
            }
            catch (CookieException)
            {
                // Ignore malformed cookies that violate RFC domain/path constraints.
            }
            catch (UriFormatException)
            {
                // Ignore invalid target URIs.
            }
        }
    }

    public void SetCookie(
        string name,
        string value,
        Uri uri,
        bool secure = false,
        bool httpOnly = false,
        DateTimeOffset? expires = null,
        string path = "/")
    {
        ArgumentNullException.ThrowIfNull(uri);
        SetCookie(new BrowserCookie(name, value, uri.Host, path, secure, httpOnly, expires), uri);
    }

    public void SetFromHeader(Uri uri, string setCookieHeader)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (string.IsNullOrWhiteSpace(setCookieHeader))
        {
            return;
        }

        lock (_lock)
        {
            try
            {
                Container.SetCookies(uri, setCookieHeader);
                return;
            }
            catch (CookieException)
            {
                // Fall back to manual parsing for slightly non-standard Set-Cookie headers.
            }
        }

        var parts = setCookieHeader.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return;
        }

        var eqIndex = parts[0].IndexOf('=');
        if (eqIndex <= 0)
        {
            return;
        }

        var name = parts[0][..eqIndex].Trim();
        var value = parts[0][(eqIndex + 1)..].Trim();
        var domain = uri.Host;
        var path = "/";
        var secure = false;
        var httpOnly = false;
        DateTimeOffset? expires = null;

        for (var i = 1; i < parts.Length; i++)
        {
            var attr = parts[i];
            if (string.IsNullOrEmpty(attr))
            {
                continue;
            }

            var attrEq = attr.IndexOf('=');
            var attrName = (attrEq >= 0 ? attr[..attrEq] : attr).Trim();
            var attrValue = attrEq >= 0 ? attr[(attrEq + 1)..].Trim() : string.Empty;

            if (attrName.Equals("domain", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(attrValue))
            {
                domain = attrValue;
            }
            else if (attrName.Equals("path", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(attrValue))
            {
                path = attrValue;
            }
            else if (attrName.Equals("secure", StringComparison.OrdinalIgnoreCase))
            {
                secure = true;
            }
            else if (attrName.Equals("httponly", StringComparison.OrdinalIgnoreCase))
            {
                httpOnly = true;
            }
            else if (attrName.Equals("max-age", StringComparison.OrdinalIgnoreCase) &&
                     long.TryParse(attrValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxAge))
            {
                expires = DateTimeOffset.UtcNow.AddSeconds(maxAge);
            }
            else if (attrName.Equals("expires", StringComparison.OrdinalIgnoreCase) &&
                     DateTimeOffset.TryParse(attrValue, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedExpires))
            {
                expires ??= parsedExpires;
            }
        }

        SetCookie(new BrowserCookie(name, value, domain, path, secure, httpOnly, expires), uri);
    }

    public IReadOnlyList<BrowserCookie> GetCookies(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return [];
        }

        lock (_lock)
        {
            var collection = Container.GetCookies(uri);
            if (collection.Count == 0)
            {
                return [];
            }

            var result = new List<BrowserCookie>(collection.Count);
            foreach (Cookie c in collection)
            {
                if (!c.Expired)
                {
                    result.Add(ToBrowserCookie(c));
                }
            }
            return result;
        }
    }

    public IReadOnlyList<BrowserCookie> GetAllCookies()
    {
        lock (_lock)
        {
            var collection = Container.GetAllCookies();
            if (collection.Count == 0)
            {
                return [];
            }

            var result = new List<BrowserCookie>(collection.Count);
            foreach (Cookie c in collection)
            {
                if (!c.Expired)
                {
                    result.Add(ToBrowserCookie(c));
                }
            }
            return result;
        }
    }

    public string GetCookieHeader(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return string.Empty;
        }

        lock (_lock)
        {
            return Container.GetCookieHeader(uri);
        }
    }

    public void DeleteCookies(string name, string? domain = null, string? path = null)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        lock (_lock)
        {
            var all = Container.GetAllCookies();
            foreach (Cookie c in all)
            {
                if (!c.Name.Equals(name, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(domain))
                {
                    var normalizedTarget = domain.TrimStart('.');
                    var normalizedCookie = c.Domain.TrimStart('.');
                    if (!normalizedCookie.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                if (!string.IsNullOrEmpty(path) && !c.Path.Equals(path, StringComparison.Ordinal))
                {
                    continue;
                }

                c.Expired = true;
                c.Expires = DateTime.UnixEpoch;
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            var all = Container.GetAllCookies();
            foreach (Cookie c in all)
            {
                c.Expired = true;
                c.Expires = DateTime.UnixEpoch;
            }
        }
    }

    private static BrowserCookie ToBrowserCookie(Cookie c)
    {
        DateTimeOffset? expires = c.Expires == DateTime.MinValue
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(c.Expires, DateTimeKind.Utc));

        return new BrowserCookie(
            c.Name,
            c.Value,
            c.Domain,
            c.Path,
            c.Secure,
            c.HttpOnly,
            expires);
    }
}
