using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace DotBrowser.Core.Network;

public sealed record NetworkResponse(
    string Url,
    int StatusCode,
    string StatusText,
    string ContentType,
    string Charset,
    byte[] Body,
    IReadOnlyDictionary<string, string> Headers,
    TimeSpan Duration,
    TlsConnectionInfo? TlsInfo = null)
{
    public bool IsSuccessStatusCode => StatusCode is >= 200 and <= 299;

    public bool IsHtml =>
        ContentType.Equals("text/html", StringComparison.OrdinalIgnoreCase) ||
        ContentType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase);

    public bool IsCss =>
        ContentType.Equals("text/css", StringComparison.OrdinalIgnoreCase);

    public bool IsJavaScript =>
        ContentType.Equals("application/javascript", StringComparison.OrdinalIgnoreCase) ||
        ContentType.Equals("text/javascript", StringComparison.OrdinalIgnoreCase) ||
        ContentType.Equals("application/x-javascript", StringComparison.OrdinalIgnoreCase);

    public bool IsJson =>
        ContentType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
        ContentType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);

    public bool IsPlainText =>
        ContentType.Equals("text/plain", StringComparison.OrdinalIgnoreCase);

    public string GetBodyAsString()
    {
        if (Body.Length == 0)
        {
            return string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(Charset))
        {
            try
            {
                var encoding = Encoding.GetEncoding(Charset);
                return encoding.GetString(Body);
            }
            catch (ArgumentException)
            {
                // Fall back to UTF-8 for unknown charset labels.
            }
        }

        return Encoding.UTF8.GetString(Body);
    }
}

public sealed record NetworkLogEntry(
    string Url,
    string Method,
    int StatusCode,
    string ContentType,
    long SizeBytes,
    TimeSpan Duration,
    DateTimeOffset Timestamp,
    string? Error = null);

public sealed record InterceptedRequest(
    string RequestId,
    string Url,
    string Method,
    string ResourceType,
    IReadOnlyDictionary<string, string> Headers,
    string? PostData);

public sealed record InterceptedResponse(
    bool Fail,
    string? ErrorReason,
    int StatusCode,
    string? StatusText,
    IReadOnlyDictionary<string, string>? Headers,
    byte[]? Body,
    string? OverrideUrl = null);

public sealed class BrowserNetworkClient : IDisposable
{
    public const string DefaultUserAgent =
        "Mozilla/5.0 (compatible; DotBrowser/1.0; +https://dotbrowser.dev)";
    public const int MaxLogEntries = 1000;
    public const int MaxCacheEntries = 256;
    public const long MaxCacheBytes = 64L * 1024 * 1024;
    public const long MaxSingleCacheEntryBytes = 8L * 1024 * 1024;

    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _httpClient;
    private readonly Lock _lock = new();
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<CachedHttpEntry>> _httpCacheMap = new(StringComparer.Ordinal);
    private readonly LinkedList<CachedHttpEntry> _httpCacheLru = new();
    private long _httpCacheBytes;
    private readonly Dictionary<string, string> _extraHeaders = new(StringComparer.OrdinalIgnoreCase);

    private sealed class CachedHttpEntry(
        string key,
        NetworkResponse response,
        string? etag,
        DateTimeOffset expiresAtUtc,
        bool mustRevalidate)
    {
        public string Key { get; } = key;
        public NetworkResponse Response { get; set; } = response;
        public string? ETag { get; set; } = etag;
        public DateTimeOffset ExpiresAtUtc { get; set; } = expiresAtUtc;
        public bool MustRevalidate { get; set; } = mustRevalidate;
        public long SizeBytes => Response.Body.Length;
    }
    private readonly List<NetworkLogEntry> _logs = [];
    private long _logSequence;
    private readonly ConcurrentDictionary<string, TlsConnectionInfo> _tlsInfoByAuthority = new(StringComparer.OrdinalIgnoreCase);
    private readonly X509Certificate2Collection? _customCaRoots;
    private string _userAgent;
    private int _maxRedirects;
    private long _nextRequestId;
    private bool _disposed;

    public CookieStore Cookies { get; }
    public TlsOptions Tls { get; }
    public HstsStore Hsts { get; }
    public bool AllowFileUrls { get; set; } = true;
    public bool BlockPrivateIps { get; set; }
    public long MaxResponseBytes { get; set; } = 20 * 1024 * 1024;
    public string? ProxyUrl { get; }
    public HashSet<string> BlockedResourceTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Func<InterceptedRequest, CancellationToken, Task<InterceptedResponse?>>? RequestInterceptor { get; set; }

    public string UserAgent
    {
        get
        {
            lock (_lock)
            {
                return _userAgent;
            }
        }
        set => SetUserAgent(value);
    }

    public TimeSpan Timeout
    {
        get => _httpClient.Timeout;
        set => _httpClient.Timeout = value;
    }

    public int MaxRedirects
    {
        get => _maxRedirects;
        set => _maxRedirects = Math.Max(0, value);
    }

    public IReadOnlyDictionary<string, string> ExtraHeaders
    {
        get
        {
            lock (_lock)
            {
                return new Dictionary<string, string>(_extraHeaders, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    public long LogSequence
    {
        get
        {
            lock (_lock)
            {
                return _logSequence;
            }
        }
    }

    public IReadOnlyList<NetworkLogEntry> Logs
    {
        get
        {
            lock (_lock)
            {
                return [.. _logs];
            }
        }
    }

    public void CopyLogsSince(long afterSequence, List<NetworkLogEntry> destination, int maxEntries = MaxLogEntries)
    {
        ArgumentNullException.ThrowIfNull(destination);
        lock (_lock)
        {
            var delta = _logSequence - afterSequence;
            if (delta <= 0 || _logs.Count == 0)
            {
                return;
            }

            var toCopy = (int)Math.Min(delta, _logs.Count);
            var start = _logs.Count - toCopy;
            for (var i = start; i < _logs.Count; i++)
            {
                destination.Add(_logs[i]);
            }

            if (destination.Count > maxEntries)
            {
                destination.RemoveRange(0, destination.Count - maxEntries);
            }
        }
    }

    public BrowserNetworkClient(
        CookieStore? cookieStore = null,
        TimeSpan? timeout = null,
        string? userAgent = null,
        int maxRedirects = 20,
        string? proxyUrl = null,
        bool allowFileUrls = true,
        bool blockPrivateIps = false,
        long maxResponseBytes = 20 * 1024 * 1024,
        IEnumerable<string>? blockedResourceTypes = null,
        TlsOptions? tlsOptions = null,
        HstsStore? hstsStore = null)
    {
        Cookies = cookieStore ?? new CookieStore();
        Tls = tlsOptions?.Clone() ?? new TlsOptions();
        Hsts = hstsStore ?? new HstsStore();
        _userAgent = string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent;
        _maxRedirects = Math.Max(0, maxRedirects);
        ProxyUrl = string.IsNullOrWhiteSpace(proxyUrl) ? null : proxyUrl.Trim();
        AllowFileUrls = allowFileUrls;
        BlockPrivateIps = blockPrivateIps;
        MaxResponseBytes = Math.Max(1, maxResponseBytes);

        if (blockedResourceTypes is not null)
        {
            foreach (var rt in blockedResourceTypes)
            {
                if (!string.IsNullOrWhiteSpace(rt))
                {
                    BlockedResourceTypes.Add(rt.Trim());
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(Tls.CustomCaBundlePath))
        {
            _customCaRoots = TlsCertificateHelper.LoadCaCertificates(Tls.CustomCaBundlePath);
        }

        var sslOptions = new SslClientAuthenticationOptions
        {
            EnabledSslProtocols = Tls.EnabledProtocols,
            CertificateRevocationCheckMode = Tls.CheckCertificateRevocation
                ? X509RevocationMode.Online
                : X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (sender, cert, chain, errors) =>
            {
                var x509 = cert is X509Certificate2 c2 ? c2 : (cert is not null ? X509CertificateLoader.LoadCertificate(cert.GetRawCertData()) : null);
                var ownsX509 = x509 is not null && !ReferenceEquals(x509, cert);
                try
                {
                    var valid = TlsCertificateHelper.ValidateCertificate(
                        x509,
                        chain,
                        errors,
                        Tls,
                        _customCaRoots,
                        out var errorReason);

                    var hostKey = sender is SslStream sslStream
                        ? sslStream.TargetHostName
                        : sender as string;
                    var info = TlsCertificateHelper.ExtractConnectionInfo(
                        sender as SslStream,
                        x509,
                        errors,
                        valid && errorReason is null,
                        errorReason);
                    if (!string.IsNullOrEmpty(hostKey))
                    {
                        _tlsInfoByAuthority[hostKey] = info;
                    }
                    return valid;
                }
                finally
                {
                    if (ownsX509)
                    {
                        x509!.Dispose();
                    }
                }
            }
        };

        if (!string.IsNullOrWhiteSpace(Tls.ClientCertPath))
        {
            var clientCert = TlsCertificateHelper.LoadServerCertificate(
                Tls.ClientCertPath,
                Tls.ClientKeyPath,
                Tls.ClientCertPassword);
            sslOptions.ClientCertificates = new X509Certificate2Collection(clientCert);
        }

        _handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            CookieContainer = Cookies.Container,
            UseCookies = true,
            // Manual redirect loop enforces BlockPrivateIps, HSTS, and interceptor on every hop.
            AllowAutoRedirect = false,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = sslOptions,
        };

        if (!string.IsNullOrWhiteSpace(ProxyUrl))
        {
            _handler.UseProxy = true;
            _handler.Proxy = new WebProxy(ProxyUrl);
        }

        _httpClient = new HttpClient(_handler, disposeHandler: true)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
    }

    public void SetIgnoreCertificateErrors(bool ignore)
    {
        Tls.IgnoreCertificateErrors = ignore;
    }

    public TlsConnectionInfo? GetLastTlsInfo(Uri uri)
    {
        if (uri is null || string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }
        if (_tlsInfoByAuthority.TryGetValue(uri.Authority, out var byAuth))
        {
            return byAuth;
        }
        if (_tlsInfoByAuthority.TryGetValue(uri.Host, out var byHost))
        {
            return byHost;
        }
        return null;
    }

    /// <summary>
    /// Performs a direct TLS handshake probe to capture exact negotiated protocol, cipher suite,
    /// and certificate details (honoring <see cref="Tls"/> options).
    /// </summary>
    public async Task<TlsConnectionInfo> InspectTlsAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (BlockPrivateIps)
        {
            await ValidatePublicHostAsync(uri, cancellationToken).ConfigureAwait(false);
        }

        var targetHost = uri.Host;
        var port = uri.IsDefaultPort ? 443 : uri.Port;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(targetHost, port, cancellationToken).ConfigureAwait(false);

        TlsConnectionInfo? captured = null;
        await using var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            (sender, cert, chain, errors) =>
            {
                var x509 = cert is X509Certificate2 c2 ? c2 : (cert is not null ? X509CertificateLoader.LoadCertificate(cert.GetRawCertData()) : null);
                var ownsX509 = x509 is not null && !ReferenceEquals(x509, cert);
                try
                {
                    var valid = TlsCertificateHelper.ValidateCertificate(x509, chain, errors, Tls, _customCaRoots, out var err);
                    captured = TlsCertificateHelper.ExtractConnectionInfo(
                        sender as SslStream,
                        x509,
                        errors,
                        valid && err is null,
                        err);
                    return valid;
                }
                finally
                {
                    if (ownsX509) x509!.Dispose();
                }
            });

        var authOptions = new SslClientAuthenticationOptions
        {
            TargetHost = targetHost,
            EnabledSslProtocols = Tls.EnabledProtocols,
            CertificateRevocationCheckMode = Tls.CheckCertificateRevocation
                ? X509RevocationMode.Online
                : X509RevocationMode.NoCheck,
        };
        if (!string.IsNullOrWhiteSpace(Tls.ClientCertPath))
        {
            var clientCert = TlsCertificateHelper.LoadServerCertificate(Tls.ClientCertPath, Tls.ClientKeyPath, Tls.ClientCertPassword);
            authOptions.ClientCertificates = new X509Certificate2Collection(clientCert);
        }

        await ssl.AuthenticateAsClientAsync(authOptions, cancellationToken).ConfigureAwait(false);

        X509Certificate2? remoteCert = null;
        var ownsRemote = false;
        if (ssl.RemoteCertificate is X509Certificate2 rc2)
        {
            remoteCert = rc2;
        }
        else if (ssl.RemoteCertificate is not null)
        {
            remoteCert = X509CertificateLoader.LoadCertificate(ssl.RemoteCertificate.GetRawCertData());
            ownsRemote = true;
        }
        try
        {
            var info = TlsCertificateHelper.ExtractConnectionInfo(
                ssl,
                remoteCert,
                captured is { IsValid: true } ? SslPolicyErrors.None : SslPolicyErrors.RemoteCertificateChainErrors,
                captured?.IsValid ?? true,
                captured?.ValidationError);
            _tlsInfoByAuthority[uri.Authority] = info;
            _tlsInfoByAuthority[uri.Host] = info;
            return info;
        }
        finally
        {
            if (ownsRemote) remoteCert!.Dispose();
        }
    }

    public void SetUserAgent(string userAgent)
    {
        lock (_lock)
        {
            _userAgent = string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent;
        }
    }

    public void SetExtraHeader(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        lock (_lock)
        {
            _extraHeaders[name.Trim()] = value ?? string.Empty;
        }
    }

    public void SetExtraHeaders(IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(headers);
        lock (_lock)
        {
            foreach (var (key, value) in headers)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    _extraHeaders[key.Trim()] = value ?? string.Empty;
                }
            }
        }
    }

    public void ClearExtraHeaders()
    {
        lock (_lock)
        {
            _extraHeaders.Clear();
        }
    }

    public void ClearLogs()
    {
        lock (_lock)
        {
            _logs.Clear();
        }
    }

    public bool IsResourceTypeBlocked(string? resourceType) =>
        !string.IsNullOrWhiteSpace(resourceType) && BlockedResourceTypes.Contains(resourceType.Trim());

    public NetworkResponse FetchSync(
        string url,
        string method = "GET",
        IReadOnlyDictionary<string, string>? headers = null,
        byte[]? body = null,
        string? contentType = null,
        string resourceType = "other",
        string? initiatorUrl = null,
        bool upgradeInsecure = false)
    {
        return FetchAsync(url, method, headers, body, contentType, CancellationToken.None, resourceType, initiatorUrl, upgradeInsecure)
            .GetAwaiter()
            .GetResult();
    }

    public async Task<NetworkResponse> FetchAsync(
        string url,
        string method = "GET",
        IReadOnlyDictionary<string, string>? headers = null,
        byte[]? body = null,
        string? contentType = null,
        CancellationToken cancellationToken = default,
        string resourceType = "other",
        string? initiatorUrl = null,
        bool upgradeInsecure = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalizedUrl = string.IsNullOrWhiteSpace(url) ? "about:blank" : url.Trim();
        var normalizedMethod = string.IsNullOrWhiteSpace(method) ? "GET" : method.Trim().ToUpperInvariant();
        var sw = Stopwatch.StartNew();

        if (IsResourceTypeBlocked(resourceType))
        {
            sw.Stop();
            var blockedResponse = new NetworkResponse(
                normalizedUrl,
                0,
                "Blocked",
                string.Empty,
                string.Empty,
                [],
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                sw.Elapsed);
            RecordLog(normalizedUrl, normalizedMethod, 0, string.Empty, 0, sw.Elapsed, $"Blocked resource type: {resourceType}");
            return blockedResponse;
        }

        // Run CDP/custom request interceptor if registered.
        var interceptor = RequestInterceptor;
        if (interceptor is not null)
        {
            var mergedHeaders = BuildMergedRequestHeaders(headers, contentType);
            string? postData = body is { Length: > 0 } ? Encoding.UTF8.GetString(body) : null;
            var requestId = $"req-{Interlocked.Increment(ref _nextRequestId)}";
            var interceptedReq = new InterceptedRequest(
                requestId,
                normalizedUrl,
                normalizedMethod,
                resourceType,
                mergedHeaders,
                postData);

            var interceptedResp = await interceptor(interceptedReq, cancellationToken).ConfigureAwait(false);
            if (interceptedResp is not null)
            {
                if (interceptedResp.Fail)
                {
                    sw.Stop();
                    var err = interceptedResp.ErrorReason ?? "Request aborted by interceptor.";
                    RecordLog(normalizedUrl, normalizedMethod, 0, string.Empty, 0, sw.Elapsed, err);
                    throw new HttpRequestException(err);
                }

                if (!string.IsNullOrWhiteSpace(interceptedResp.OverrideUrl))
                {
                    normalizedUrl = interceptedResp.OverrideUrl;
                }
                else
                {
                    sw.Stop();
                    var respHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (interceptedResp.Headers is not null)
                    {
                        foreach (var (k, v) in interceptedResp.Headers)
                        {
                            respHeaders[k] = v;
                        }
                    }

                    var (mediaType, charset) = ParseContentTypeHeader(respHeaders, normalizedUrl);
                    var respBody = interceptedResp.Body ?? [];
                    var statusCode = interceptedResp.StatusCode <= 0 ? 200 : interceptedResp.StatusCode;
                    var statusText = string.IsNullOrWhiteSpace(interceptedResp.StatusText) ? "OK" : interceptedResp.StatusText;

                    var fulfilled = new NetworkResponse(
                        normalizedUrl,
                        statusCode,
                        statusText,
                        mediaType,
                        charset,
                        respBody,
                        respHeaders,
                        sw.Elapsed);
                    RecordLog(normalizedUrl, normalizedMethod, statusCode, mediaType, respBody.Length, sw.Elapsed);
                    return fulfilled;
                }
            }
        }

        if (normalizedUrl.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
        {
            sw.Stop();
            var aboutResponse = new NetworkResponse(
                normalizedUrl,
                200,
                "OK",
                "text/html",
                "utf-8",
                Encoding.UTF8.GetBytes("<!DOCTYPE html><html><head></head><body></body></html>"),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["content-type"] = "text/html; charset=utf-8",
                },
                sw.Elapsed);
            RecordLog(normalizedUrl, normalizedMethod, aboutResponse.StatusCode, aboutResponse.ContentType, aboutResponse.Body.Length, sw.Elapsed);
            return aboutResponse;
        }

        if (normalizedUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var dataResponse = HandleDataUrl(normalizedUrl, sw);
            RecordLog(normalizedUrl, normalizedMethod, dataResponse.StatusCode, dataResponse.ContentType, dataResponse.Body.Length, dataResponse.Duration);
            return dataResponse;
        }

        if (normalizedUrl.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!AllowFileUrls)
            {
                sw.Stop();
                const string msg = "file:// URLs are disabled by security policy.";
                RecordLog(normalizedUrl, normalizedMethod, 403, "text/plain", msg.Length, sw.Elapsed, msg);
                throw new UnauthorizedAccessException(msg);
            }

            var fileResponse = HandleFileUrl(normalizedUrl, sw);
            RecordLog(normalizedUrl, normalizedMethod, fileResponse.StatusCode, fileResponse.ContentType, fileResponse.Body.Length, fileResponse.Duration);
            return fileResponse;
        }

        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var currentUri))
        {
            sw.Stop();
            var err = $"Invalid URL: {normalizedUrl}";
            RecordLog(normalizedUrl, normalizedMethod, 0, string.Empty, 0, sw.Elapsed, err);
            throw new ArgumentException(err, nameof(url));
        }

        if (currentUri.Scheme != Uri.UriSchemeHttp && currentUri.Scheme != Uri.UriSchemeHttps)
        {
            sw.Stop();
            var err = $"Unsupported URL scheme: {currentUri.Scheme}";
            RecordLog(normalizedUrl, normalizedMethod, 0, string.Empty, 0, sw.Elapsed, err);
            throw new NotSupportedException(err);
        }

        var initiatorUri = !string.IsNullOrWhiteSpace(initiatorUrl) && Uri.TryCreate(initiatorUrl, UriKind.Absolute, out var parsedInit)
            ? parsedInit
            : null;
        var initiatorIsHttps = initiatorUri is not null && initiatorUri.Scheme == Uri.UriSchemeHttps;

        var currentMethod = normalizedMethod;
        var currentBody = body;
        var currentContentType = contentType;
        var redirectCount = 0;

        while (true)
        {
            // Upgrade HTTP -> HTTPS for HSTS, HttpsOnly, or CSP upgrade-insecure-requests.
            if (currentUri.Scheme == Uri.UriSchemeHttp)
            {
                if (Tls.HttpsOnly || upgradeInsecure)
                {
                    currentUri = HstsStore.UpgradeSchemeToHttps(currentUri);
                }
                else if (Tls.EnforceHsts && Hsts.ShouldUpgrade(currentUri))
                {
                    currentUri = Hsts.UpgradeIfRequired(currentUri);
                }
            }

            // Block active mixed content (HTTP subresource loaded by HTTPS initiator).
            if (Tls.BlockMixedContent &&
                initiatorIsHttps &&
                currentUri.Scheme == Uri.UriSchemeHttp &&
                IsActiveMixedContentType(resourceType))
            {
                sw.Stop();
                var err = $"Blocked mixed content: {resourceType} '{currentUri.AbsoluteUri}'";
                RecordLog(currentUri.AbsoluteUri, currentMethod, 0, string.Empty, 0, sw.Elapsed, err);
                return new NetworkResponse(
                    currentUri.AbsoluteUri,
                    0,
                    "Blocked mixed content",
                    string.Empty,
                    string.Empty,
                    [],
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    sw.Elapsed);
            }

            if (BlockPrivateIps)
            {
                try
                {
                    await ValidatePublicHostAsync(currentUri, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    RecordLog(currentUri.AbsoluteUri, currentMethod, 0, string.Empty, 0, sw.Elapsed, ex.Message);
                    throw;
                }
            }

            CachedHttpEntry? cachedEntry = null;
            if (currentMethod == "GET" && interceptor is null)
            {
                cachedEntry = TryGetCachedEntry(currentUri.AbsoluteUri);
                if (cachedEntry is not null &&
                    !cachedEntry.MustRevalidate &&
                    cachedEntry.ExpiresAtUtc > DateTimeOffset.UtcNow)
                {
                    sw.Stop();
                    var cachedResp = cachedEntry.Response with { Duration = sw.Elapsed };
                    RecordLog(currentUri.AbsoluteUri, currentMethod, cachedResp.StatusCode, cachedResp.ContentType, cachedResp.Body.Length, sw.Elapsed);
                    return cachedResp;
                }
            }

            using var request = new HttpRequestMessage(new HttpMethod(currentMethod), currentUri)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };

            string userAgent;
            Dictionary<string, string>? extraCopy = null;
            lock (_lock)
            {
                userAgent = _userAgent;
                if (_extraHeaders.Count > 0)
                {
                    extraCopy = new Dictionary<string, string>(_extraHeaders, StringComparer.OrdinalIgnoreCase);
                }
            }

            if (!string.IsNullOrWhiteSpace(userAgent))
            {
                request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            }

            request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");

            if (cachedEntry is not null && !string.IsNullOrEmpty(cachedEntry.ETag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", cachedEntry.ETag);
            }

            // Never leak an HTTPS Referer URL to an insecure HTTP destination.
            if (initiatorUri is not null &&
                (initiatorUri.Scheme == Uri.UriSchemeHttp ||
                 (initiatorUri.Scheme == Uri.UriSchemeHttps && currentUri.Scheme == Uri.UriSchemeHttps)))
            {
                var safeReferer = initiatorUri.GetLeftPart(UriPartial.Path);
                if (!string.IsNullOrEmpty(safeReferer))
                {
                    request.Headers.TryAddWithoutValidation("Referer", safeReferer);
                }
            }

            if (extraCopy is not null)
            {
                foreach (var (key, value) in extraCopy)
                {
                    ApplyRequestHeader(request, key, value);
                }
            }

            if (headers is not null)
            {
                foreach (var (key, value) in headers)
                {
                    ApplyRequestHeader(request, key, value);
                }
            }

            if (currentBody is not null && (currentBody.Length > 0 || currentMethod is "POST" or "PUT" or "PATCH"))
            {
                var content = new ByteArrayContent(currentBody);
                if (!string.IsNullOrWhiteSpace(currentContentType))
                {
                    if (MediaTypeHeaderValue.TryParse(currentContentType, out var parsedMediaType))
                    {
                        content.Headers.ContentType = parsedMediaType;
                    }
                    else
                    {
                        content.Headers.TryAddWithoutValidation("Content-Type", currentContentType);
                    }
                }
                request.Content = content;
            }

            HttpResponseMessage httpResponse;
            try
            {
                httpResponse = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                sw.Stop();
                RecordLog(currentUri.AbsoluteUri, currentMethod, 0, string.Empty, 0, sw.Elapsed, ex.Message);
                throw;
            }

            using (httpResponse)
            {
                var statusCode = (int)httpResponse.StatusCode;
                if (statusCode is 301 or 302 or 303 or 307 or 308 &&
                    httpResponse.Headers.Location is { } location &&
                    redirectCount < _maxRedirects)
                {
                    redirectCount++;
                    var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);

                    if (nextUri.Scheme != Uri.UriSchemeHttp && nextUri.Scheme != Uri.UriSchemeHttps)
                    {
                        sw.Stop();
                        var err = $"Blocked redirect to unsupported scheme: {nextUri.Scheme}";
                        RecordLog(nextUri.AbsoluteUri, currentMethod, statusCode, string.Empty, 0, sw.Elapsed, err);
                        throw new NotSupportedException(err);
                    }

                    if (statusCode == 303 ||
                        ((statusCode is 301 or 302) && currentMethod == "POST"))
                    {
                        currentMethod = "GET";
                        currentBody = null;
                        currentContentType = null;
                    }

                    RecordLog(currentUri.AbsoluteUri, normalizedMethod, statusCode, string.Empty, 0, sw.Elapsed);
                    currentUri = nextUri;
                    continue;
                }

                if (statusCode == 304 && cachedEntry is not null)
                {
                    sw.Stop();
                    UpdateCacheFromRevalidation(cachedEntry, httpResponse);
                    var revalidated = cachedEntry.Response with { Duration = sw.Elapsed };
                    RecordLog(currentUri.AbsoluteUri, currentMethod, 304, revalidated.ContentType, 0, sw.Elapsed);
                    return revalidated;
                }

                byte[] responseBytes;
                try
                {
                    responseBytes = await ReadBodyBoundedAsync(httpResponse.Content, MaxResponseBytes, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
                {
                    sw.Stop();
                    RecordLog(currentUri.AbsoluteUri, currentMethod, statusCode, string.Empty, 0, sw.Elapsed, ex.Message);
                    throw;
                }

                sw.Stop();
                var finalUrl = httpResponse.RequestMessage?.RequestUri?.ToString() ?? currentUri.AbsoluteUri;
                var responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var header in httpResponse.Headers)
                {
                    responseHeaders[header.Key] = string.Join(", ", header.Value);
                }

                foreach (var header in httpResponse.Content.Headers)
                {
                    responseHeaders[header.Key] = string.Join(", ", header.Value);
                }

                var mediaType = httpResponse.Content.Headers.ContentType?.MediaType ?? string.Empty;
                var charset = httpResponse.Content.Headers.ContentType?.CharSet ?? string.Empty;

                if (string.IsNullOrEmpty(mediaType))
                {
                    mediaType = InferContentTypeFromPath(finalUrl);
                }

                var statusText = httpResponse.ReasonPhrase ?? httpResponse.StatusCode.ToString();
                TlsConnectionInfo? tlsInfo = null;
                if (Uri.TryCreate(finalUrl, UriKind.Absolute, out var finalUri) &&
                    finalUri.Scheme == Uri.UriSchemeHttps)
                {
                    tlsInfo = GetLastTlsInfo(finalUri);
                    if (Tls.EnforceHsts &&
                        responseHeaders.TryGetValue("Strict-Transport-Security", out var hstsHeader))
                    {
                        var validHttps = tlsInfo is null || tlsInfo.IsValid;
                        Hsts.RecordHeader(finalUri, hstsHeader, validHttps);
                    }
                }

                var networkResponse = new NetworkResponse(
                    finalUrl,
                    statusCode,
                    statusText,
                    mediaType,
                    charset,
                    responseBytes,
                    responseHeaders,
                    sw.Elapsed,
                    tlsInfo);

                if (currentMethod == "GET" && statusCode == 200 && interceptor is null)
                {
                    TryStoreInCache(currentUri.AbsoluteUri, networkResponse, httpResponse, resourceType);
                }

                RecordLog(finalUrl, currentMethod, statusCode, mediaType, responseBytes.Length, sw.Elapsed);
                return networkResponse;
            }
        }
    }

    private static async Task<byte[]> ReadBodyBoundedAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var initialCapacity = 0;
        if (content.Headers.ContentLength is { } declared)
        {
            if (declared > maxBytes)
            {
                throw new HttpRequestException($"Response size ({declared} bytes) exceeds maximum allowed ({maxBytes} bytes).");
            }
            if (declared > 0 && declared <= int.MaxValue)
            {
                initialCapacity = (int)Math.Min(declared, 4L * 1024 * 1024);
            }
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var ms = initialCapacity > 0 ? new MemoryStream(initialCapacity) : new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > maxBytes)
                {
                    throw new HttpRequestException($"Response exceeded maximum allowed size of {maxBytes} bytes.");
                }

                ms.Write(buffer, 0, read);
            }

            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void ClearCache()
    {
        lock (_cacheLock)
        {
            _httpCacheMap.Clear();
            _httpCacheLru.Clear();
            _httpCacheBytes = 0;
        }
    }

    private CachedHttpEntry? TryGetCachedEntry(string key)
    {
        lock (_cacheLock)
        {
            if (!_httpCacheMap.TryGetValue(key, out var node))
            {
                return null;
            }
            _httpCacheLru.Remove(node);
            _httpCacheLru.AddFirst(node);
            return node.Value;
        }
    }

    private void UpdateCacheFromRevalidation(CachedHttpEntry entry, HttpResponseMessage response)
    {
        var cc = response.Headers.CacheControl;
        if (cc is { NoStore: true })
        {
            lock (_cacheLock)
            {
                if (_httpCacheMap.Remove(entry.Key, out var node))
                {
                    _httpCacheLru.Remove(node);
                    _httpCacheBytes -= node.Value.SizeBytes;
                }
            }
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var etag = response.Headers.ETag?.ToString() ?? entry.ETag;
        var maxAge = cc?.MaxAge;
        var mustRevalidate = cc?.NoCache == true;
        var expires = entry.ExpiresAtUtc;
        if (maxAge.HasValue && maxAge.Value > TimeSpan.Zero)
        {
            var capped = maxAge.Value > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : maxAge.Value;
            expires = now + capped;
        }
        else if (response.Content.Headers.Expires is { } exp && exp > now)
        {
            var maxAllowed = now.AddDays(1);
            expires = exp > maxAllowed ? maxAllowed : exp;
        }

        lock (_cacheLock)
        {
            entry.ETag = etag;
            entry.MustRevalidate = mustRevalidate;
            entry.ExpiresAtUtc = expires;
        }
    }

    private void TryStoreInCache(string key, NetworkResponse response, HttpResponseMessage httpResponse, string resourceType)
    {
        if (response.Body.Length > MaxSingleCacheEntryBytes)
        {
            return;
        }

        var cc = httpResponse.Headers.CacheControl;
        if (cc is { NoStore: true })
        {
            return;
        }

        var isImmutable = false;
        if (httpResponse.Headers.TryGetValues("Cache-Control", out var ccValues))
        {
            foreach (var v in ccValues)
            {
                if (v.Contains("immutable", StringComparison.OrdinalIgnoreCase))
                {
                    isImmutable = true;
                    break;
                }
            }
        }

        var now = DateTimeOffset.UtcNow;
        var etag = httpResponse.Headers.ETag?.ToString();
        var maxAge = cc?.MaxAge;
        var expiresHeader = httpResponse.Content.Headers.Expires;
        var hasFutureExpires = expiresHeader.HasValue && expiresHeader.Value > now;
        var mustRevalidate = cc?.NoCache == true;

        var hasCachingHint = isImmutable ||
                             (maxAge.HasValue && maxAge.Value > TimeSpan.Zero) ||
                             hasFutureExpires ||
                             !string.IsNullOrEmpty(etag);

        if (!hasCachingHint)
        {
            return;
        }

        // Do not blindly cache HTML documents without explicit caching directives.
        if (resourceType.Equals("document", StringComparison.OrdinalIgnoreCase) &&
            !isImmutable &&
            (!maxAge.HasValue || maxAge.Value <= TimeSpan.Zero) &&
            !hasFutureExpires &&
            string.IsNullOrEmpty(etag))
        {
            return;
        }

        DateTimeOffset expiresAt;
        if (isImmutable)
        {
            expiresAt = now.AddHours(1);
        }
        else if (maxAge.HasValue && maxAge.Value > TimeSpan.Zero)
        {
            var capped = maxAge.Value > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : maxAge.Value;
            expiresAt = now + capped;
        }
        else if (hasFutureExpires)
        {
            var maxAllowed = now.AddDays(1);
            expiresAt = expiresHeader!.Value > maxAllowed ? maxAllowed : expiresHeader.Value;
        }
        else
        {
            expiresAt = DateTimeOffset.MinValue;
            mustRevalidate = true;
        }

        var newEntry = new CachedHttpEntry(key, response, etag, expiresAt, mustRevalidate);
        lock (_cacheLock)
        {
            if (_httpCacheMap.TryGetValue(key, out var existing))
            {
                _httpCacheLru.Remove(existing);
                _httpCacheBytes -= existing.Value.SizeBytes;
                _httpCacheMap.Remove(key);
            }

            while ((_httpCacheMap.Count >= MaxCacheEntries || _httpCacheBytes + newEntry.SizeBytes > MaxCacheBytes) &&
                   _httpCacheLru.Last is { } oldest)
            {
                _httpCacheLru.RemoveLast();
                _httpCacheMap.Remove(oldest.Value.Key);
                _httpCacheBytes -= oldest.Value.SizeBytes;
            }

            var node = _httpCacheLru.AddFirst(newEntry);
            _httpCacheMap[key] = node;
            _httpCacheBytes += newEntry.SizeBytes;
        }
    }

    private static async Task ValidatePublicHostAsync(Uri uri, CancellationToken cancellationToken)
    {
        var host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new HttpRequestException("Blocked request to empty host.");
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            throw new HttpRequestException($"Blocked request to loopback host '{host}'.");
        }

        if (IPAddress.TryParse(host, out var literalIp))
        {
            if (IsPrivateOrReservedIp(literalIp))
            {
                throw new HttpRequestException($"Blocked request to private/reserved IP address {literalIp}.");
            }
            return;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException)
        {
            throw new HttpRequestException($"Failed to resolve host '{host}': {ex.Message}", ex);
        }

        foreach (var addr in addresses)
        {
            if (IsPrivateOrReservedIp(addr))
            {
                throw new HttpRequestException($"Blocked request to private/reserved IP address {addr} for host '{host}'.");
            }
        }
    }

    public static bool IsPrivateOrReservedIp(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!address.TryWriteBytes(b, out _))
            {
                return true;
            }

            if (b[0] == 0) return true; // 0.0.0.0/8
            if (b[0] == 10) return true; // 10.0.0.0/8
            if (b[0] == 127) return true; // 127.0.0.0/8
            if (b[0] == 169 && b[1] == 254) return true; // 169.254.0.0/16 (link-local & cloud metadata)
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return true; // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 168) return true; // 192.168.0.0/16
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return true; // 100.64.0.0/10 (CGNAT)
            return false;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback))
            {
                return true;
            }

            Span<byte> b = stackalloc byte[16];
            if (!address.TryWriteBytes(b, out _))
            {
                return true;
            }

            if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7 (unique local)
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true; // fe80::/10 (link-local)
            return false;
        }

        return false;
    }

    private Dictionary<string, string> BuildMergedRequestHeaders(
        IReadOnlyDictionary<string, string>? headers,
        string? contentType)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(_userAgent))
            {
                merged["User-Agent"] = _userAgent;
            }
            foreach (var (k, v) in _extraHeaders)
            {
                merged[k] = v;
            }
        }

        if (headers is not null)
        {
            foreach (var (k, v) in headers)
            {
                merged[k] = v;
            }
        }

        if (!string.IsNullOrWhiteSpace(contentType) && !merged.ContainsKey("Content-Type"))
        {
            merged["Content-Type"] = contentType;
        }

        return merged;
    }

    private static (string MediaType, string Charset) ParseContentTypeHeader(
        IReadOnlyDictionary<string, string> headers,
        string url)
    {
        if (headers.TryGetValue("content-type", out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            if (MediaTypeHeaderValue.TryParse(raw, out var parsed))
            {
                return (parsed.MediaType ?? string.Empty, parsed.CharSet ?? "utf-8");
            }

            var semi = raw.IndexOf(';');
            var media = (semi >= 0 ? raw[..semi] : raw).Trim();
            return (media, "utf-8");
        }

        return (InferContentTypeFromPath(url), "utf-8");
    }

    public static string ResolveUrl(string? baseUrl, string? relativeUrl)
    {
        if (string.IsNullOrWhiteSpace(relativeUrl))
        {
            return baseUrl ?? string.Empty;
        }

        var trimmed = relativeUrl.Trim();
        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        // On Unix, Uri.TryCreate parses root-relative paths like "/foo" as file:///foo.
        if (!trimmed.StartsWith('/') && Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
        {
            return absoluteUri.AbsoluteUri;
        }

        if (string.IsNullOrWhiteSpace(baseUrl) ||
            baseUrl.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
            baseUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (trimmed.StartsWith('#'))
        {
            var hashIndex = baseUrl.IndexOf('#');
            var withoutHash = hashIndex >= 0 ? baseUrl[..hashIndex] : baseUrl;
            return withoutHash + trimmed;
        }

        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) &&
            Uri.TryCreate(baseUri, trimmed, out var resolved))
        {
            return resolved.AbsoluteUri;
        }

        return trimmed;
    }

    public static string InferContentTypeFromPath(string pathOrUrl)
    {
        var clean = pathOrUrl;
        var queryIdx = clean.IndexOfAny(['?', '#']);
        if (queryIdx >= 0)
        {
            clean = clean[..queryIdx];
        }

        var ext = Path.GetExtension(clean).ToLowerInvariant();
        return ext switch
        {
            ".html" or ".htm" => "text/html",
            ".xhtml" => "application/xhtml+xml",
            ".css" => "text/css",
            ".js" or ".mjs" or ".cjs" => "application/javascript",
            ".json" => "application/json",
            ".xml" => "application/xml",
            ".svg" => "image/svg+xml",
            ".txt" or ".md" or ".csv" or ".log" => "text/plain",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".webp" => "image/webp",
            ".ico" => "image/x-icon",
            ".pdf" => "application/pdf",
            ".wasm" => "application/wasm",
            _ => "application/octet-stream",
        };
    }

    private static NetworkResponse HandleDataUrl(string dataUrl, Stopwatch sw)
    {
        var commaIndex = dataUrl.IndexOf(',');
        if (commaIndex < 0)
        {
            sw.Stop();
            return new NetworkResponse(
                dataUrl,
                400,
                "Bad Request",
                "text/plain",
                "utf-8",
                Encoding.UTF8.GetBytes("Invalid data URL: missing comma separator"),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                sw.Elapsed);
        }

        var metadata = dataUrl[5..commaIndex];
        var payload = dataUrl[(commaIndex + 1)..];

        var isBase64 = false;
        var contentType = "text/plain";
        var charset = "US-ASCII";

        if (!string.IsNullOrEmpty(metadata))
        {
            var tokens = metadata.Split(';', StringSplitOptions.TrimEntries);
            for (var i = 0; i < tokens.Length; i++)
            {
                var token = tokens[i];
                if (i == 0 && token.Contains('/'))
                {
                    contentType = token;
                    charset = "utf-8";
                }
                else if (token.Equals("base64", StringComparison.OrdinalIgnoreCase))
                {
                    isBase64 = true;
                }
                else if (token.StartsWith("charset=", StringComparison.OrdinalIgnoreCase))
                {
                    charset = token["charset=".Length..].Trim().Trim('"');
                }
            }
        }

        byte[] body;
        try
        {
            if (isBase64)
            {
                var decodedMeta = Uri.UnescapeDataString(payload).Replace(" ", "+");
                body = Convert.FromBase64String(decodedMeta);
            }
            else
            {
                body = PercentDecodeToBytes(payload);
            }
        }
        catch (FormatException ex)
        {
            sw.Stop();
            return new NetworkResponse(
                dataUrl,
                400,
                "Bad Request",
                "text/plain",
                "utf-8",
                Encoding.UTF8.GetBytes($"Invalid data URL payload: {ex.Message}"),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                sw.Elapsed);
        }

        sw.Stop();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["content-type"] = string.IsNullOrEmpty(charset) ? contentType : $"{contentType}; charset={charset}",
        };

        return new NetworkResponse(
            dataUrl,
            200,
            "OK",
            contentType,
            charset,
            body,
            headers,
            sw.Elapsed);
    }

    private NetworkResponse HandleFileUrl(string fileUrl, Stopwatch sw)
    {
        if (!Uri.TryCreate(fileUrl, UriKind.Absolute, out var uri))
        {
            sw.Stop();
            return new NetworkResponse(
                fileUrl,
                400,
                "Bad Request",
                "text/plain",
                "utf-8",
                Encoding.UTF8.GetBytes($"Invalid file URL: {fileUrl}"),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                sw.Elapsed);
        }

        var localPath = uri.LocalPath;
        if (!File.Exists(localPath))
        {
            sw.Stop();
            return new NetworkResponse(
                fileUrl,
                404,
                "Not Found",
                "text/plain",
                "utf-8",
                Encoding.UTF8.GetBytes($"File not found: {localPath}"),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                sw.Elapsed);
        }

        try
        {
            var info = new FileInfo(localPath);
            if (info.Length > MaxResponseBytes)
            {
                sw.Stop();
                return new NetworkResponse(
                    fileUrl,
                    413,
                    "Payload Too Large",
                    "text/plain",
                    "utf-8",
                    Encoding.UTF8.GetBytes($"File size ({info.Length} bytes) exceeds maximum allowed ({MaxResponseBytes} bytes)."),
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    sw.Elapsed);
            }

            var bytes = File.ReadAllBytes(localPath);
            var contentType = InferContentTypeFromPath(localPath);
            var charset = contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                          contentType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
                          contentType.Equals("application/javascript", StringComparison.OrdinalIgnoreCase) ||
                          contentType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
                ? "utf-8"
                : string.Empty;

            sw.Stop();
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["content-type"] = string.IsNullOrEmpty(charset) ? contentType : $"{contentType}; charset={charset}",
                ["content-length"] = bytes.Length.ToString(CultureInfo.InvariantCulture),
            };

            return new NetworkResponse(
                uri.AbsoluteUri,
                200,
                "OK",
                contentType,
                charset,
                bytes,
                headers,
                sw.Elapsed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            sw.Stop();
            return new NetworkResponse(
                fileUrl,
                ex is UnauthorizedAccessException ? 403 : 500,
                ex is UnauthorizedAccessException ? "Forbidden" : "Internal Server Error",
                "text/plain",
                "utf-8",
                Encoding.UTF8.GetBytes(ex.Message),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                sw.Elapsed);
        }
    }

    private static byte[] PercentDecodeToBytes(string input)
    {
        using var ms = new MemoryStream(input.Length);
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch == '%' && i + 2 < input.Length &&
                TryParseHexDigit(input[i + 1], out var hi) &&
                TryParseHexDigit(input[i + 2], out var lo))
            {
                ms.WriteByte((byte)((hi << 4) | lo));
                i += 2;
            }
            else if (ch < 128)
            {
                ms.WriteByte((byte)ch);
            }
            else
            {
                var encoded = Encoding.UTF8.GetBytes(ch.ToString());
                ms.Write(encoded);
            }
        }
        return ms.ToArray();
    }

    private static bool TryParseHexDigit(char c, out int value)
    {
        if (c is >= '0' and <= '9')
        {
            value = c - '0';
            return true;
        }
        if (c is >= 'a' and <= 'f')
        {
            value = c - 'a' + 10;
            return true;
        }
        if (c is >= 'A' and <= 'F')
        {
            value = c - 'A' + 10;
            return true;
        }
        value = 0;
        return false;
    }

    private static bool IsActiveMixedContentType(string resourceType) =>
        resourceType.Equals("script", StringComparison.OrdinalIgnoreCase) ||
        resourceType.Equals("stylesheet", StringComparison.OrdinalIgnoreCase) ||
        resourceType.Equals("xhr", StringComparison.OrdinalIgnoreCase) ||
        resourceType.Equals("fetch", StringComparison.OrdinalIgnoreCase) ||
        resourceType.Equals("iframe", StringComparison.OrdinalIgnoreCase) ||
        resourceType.Equals("font", StringComparison.OrdinalIgnoreCase);

    private static void ApplyRequestHeader(HttpRequestMessage request, string name, string value)
    {
        if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        request.Headers.Remove(name);
        request.Headers.TryAddWithoutValidation(name, value);
    }

    private void RecordLog(
        string url,
        string method,
        int statusCode,
        string contentType,
        long sizeBytes,
        TimeSpan duration,
        string? error = null)
    {
        var entry = new NetworkLogEntry(
            url,
            method,
            statusCode,
            contentType,
            sizeBytes,
            duration,
            DateTimeOffset.UtcNow,
            error);

        lock (_lock)
        {
            _logSequence++;
            _logs.Add(entry);
            if (_logs.Count > MaxLogEntries)
            {
                _logs.RemoveRange(0, _logs.Count - MaxLogEntries);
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
        ClearCache();
        _httpClient.Dispose();
    }
}
