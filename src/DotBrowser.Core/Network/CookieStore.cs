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
    DateTimeOffset? Expires = null,
    string SameSite = "");

public sealed class CookieStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _sameSiteMap = new(StringComparer.OrdinalIgnoreCase);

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

        if (cookie.Secure && defaultUri is not null &&
            defaultUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(cookie.SameSite))
            {
                _sameSiteMap[MakeKey(cookie.Name.Trim(), domain, path)] = cookie.SameSite.Trim();
            }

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

    public void SetFromHeader(Uri uri, string setCookieHeader, bool fromScript = false)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (string.IsNullOrWhiteSpace(setCookieHeader))
        {
            return;
        }

        var parsedSameSite = ExtractSameSite(setCookieHeader);
        var hasSecure = HasSecureAttribute(setCookieHeader);
        if (fromScript && hasSecure && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!fromScript)
        {
            lock (_lock)
            {
                try
                {
                    Container.SetCookies(uri, setCookieHeader);
                    if (!string.IsNullOrEmpty(parsedSameSite))
                    {
                        var eq = setCookieHeader.IndexOf('=');
                        if (eq > 0)
                        {
                            var cname = setCookieHeader[..eq].Trim();
                            _sameSiteMap[MakeKey(cname, uri.Host, "/")] = parsedSameSite;
                        }
                    }
                    return;
                }
                catch (CookieException)
                {
                    // Fall back to manual parsing for slightly non-standard Set-Cookie headers.
                }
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
        var sameSite = string.Empty;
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
            else if (attrName.Equals("samesite", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(attrValue))
            {
                sameSite = attrValue;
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

        if (fromScript && (httpOnly || (secure && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))))
        {
            return;
        }

        SetCookie(new BrowserCookie(name, value, domain, path, secure, httpOnly, expires, sameSite), uri);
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

    public string GetScriptCookieHeader(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return string.Empty;
        }

        var isHttps = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        lock (_lock)
        {
            var collection = Container.GetCookies(uri);
            if (collection.Count == 0)
            {
                return string.Empty;
            }

            var pairs = new List<string>(collection.Count);
            foreach (Cookie c in collection)
            {
                if (c.Expired || c.HttpOnly)
                {
                    continue;
                }
                if (c.Secure && !isHttps)
                {
                    continue;
                }
                pairs.Add($"{c.Name}={c.Value}");
            }
            return string.Join("; ", pairs);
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

    private BrowserCookie ToBrowserCookie(Cookie c)
    {
        DateTimeOffset? expires = c.Expires == DateTime.MinValue
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(c.Expires, DateTimeKind.Utc));

        _sameSiteMap.TryGetValue(MakeKey(c.Name, c.Domain, c.Path), out var sameSite);

        return new BrowserCookie(
            c.Name,
            c.Value,
            c.Domain,
            c.Path,
            c.Secure,
            c.HttpOnly,
            expires,
            sameSite ?? string.Empty);
    }

    private static string MakeKey(string name, string domain, string path) =>
        $"{name}|{domain.TrimStart('.')}|{path}";

    private static bool HasSecureAttribute(string header)
    {
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        for (var i = 1; i < parts.Length; i++)
        {
            if (parts[i].Equals("secure", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string ExtractSameSite(string header)
    {
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        for (var i = 1; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq > 0 && parts[i][..eq].Trim().Equals("samesite", StringComparison.OrdinalIgnoreCase))
            {
                return parts[i][(eq + 1)..].Trim();
            }
        }
        return string.Empty;
    }
}
