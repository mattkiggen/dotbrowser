using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DotBrowser.Protocols.Http;

public sealed class ServerSecurityOptions
{
    public X509Certificate2? TlsCertificate { get; set; }
    public SslProtocols EnabledProtocols { get; set; } = SslProtocols.Tls12 | SslProtocols.Tls13;
    public string? AuthToken { get; set; }
    public bool ValidateHostHeader { get; set; } = true;
    public HashSet<string>? AllowedOrigins { get; set; }
    public TimeSpan TlsHandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public bool IsTokenAuthorized(RawHttpRequest request)
    {
        if (string.IsNullOrEmpty(AuthToken))
        {
            return true;
        }

        string? provided = null;
        var authHeader = request.GetHeader("Authorization");
        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            provided = authHeader["Bearer ".Length..].Trim();
        }

        if (string.IsNullOrEmpty(provided))
        {
            var tokenHeader = request.GetHeader("X-DotBrowser-Token");
            if (!string.IsNullOrEmpty(tokenHeader))
            {
                provided = tokenHeader.Trim();
            }
        }

        if (string.IsNullOrEmpty(provided) && request.Query.TryGetValue("token", out var qToken))
        {
            provided = qToken;
        }

        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(AuthToken);
        var actualBytes = Encoding.UTF8.GetBytes(provided);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    public bool IsHostAllowed(RawHttpRequest request, string boundHost)
    {
        if (!ValidateHostHeader || !IsLoopbackHost(boundHost))
        {
            return true;
        }

        var hostHeader = request.GetHeader("Host");
        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            return true;
        }

        var hostOnly = ExtractHostWithoutPort(hostHeader.Trim());
        if (IsLoopbackHost(hostOnly))
        {
            return true;
        }

        return hostOnly.Equals(boundHost, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsWebSocketOriginAllowed(RawHttpRequest request, string boundHost)
    {
        var origin = request.GetHeader("Origin");
        if (string.IsNullOrWhiteSpace(origin))
        {
            // Non-browser automation clients (Playwright, Bun, curl, etc.) usually omit Origin.
            return true;
        }

        if (AllowedOrigins is { Count: > 0 })
        {
            return AllowedOrigins.Contains(origin.Trim());
        }

        if (!ValidateHostHeader || !IsLoopbackHost(boundHost))
        {
            return true;
        }

        if (Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var originUri))
        {
            return IsLoopbackHost(originUri.Host);
        }

        return false;
    }

    public string? GetAllowedCorsOrigin(RawHttpRequest request)
    {
        var origin = request.GetHeader("Origin");
        if (AllowedOrigins is { Count: > 0 })
        {
            if (!string.IsNullOrWhiteSpace(origin) && AllowedOrigins.Contains(origin.Trim()))
            {
                return origin.Trim();
            }
            return null;
        }

        // Only emit wildcard CORS when no auth token is configured.
        return string.IsNullOrEmpty(AuthToken) ? "*" : null;
    }

    private static bool IsLoopbackHost(string host)
    {
        var h = host.Trim().Trim('[', ']');
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            h.Equals("127.0.0.1", StringComparison.Ordinal) ||
            h.Equals("::1", StringComparison.Ordinal))
        {
            return true;
        }

        return IPAddress.TryParse(h, out var ip) && IPAddress.IsLoopback(ip);
    }

    private static string ExtractHostWithoutPort(string hostHeader)
    {
        if (hostHeader.StartsWith('['))
        {
            var close = hostHeader.IndexOf(']');
            return close > 0 ? hostHeader[1..close] : hostHeader;
        }

        var colon = hostHeader.LastIndexOf(':');
        return colon > 0 ? hostHeader[..colon] : hostHeader;
    }
}
