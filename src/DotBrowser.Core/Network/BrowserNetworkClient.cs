using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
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
    TimeSpan Duration)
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

public sealed class BrowserNetworkClient : IDisposable
{
    public const string DefaultUserAgent =
        "Mozilla/5.0 (compatible; DotBrowser/1.0; +https://dotbrowser.dev)";

    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _httpClient;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _extraHeaders = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<NetworkLogEntry> _logs = [];
    private string _userAgent;
    private bool _disposed;

    public CookieStore Cookies { get; }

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
        get => _handler.MaxAutomaticRedirections;
        set => _handler.MaxAutomaticRedirections = Math.Max(1, value);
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

    public BrowserNetworkClient(
        CookieStore? cookieStore = null,
        TimeSpan? timeout = null,
        string? userAgent = null,
        int maxRedirects = 20)
    {
        Cookies = cookieStore ?? new CookieStore();
        _userAgent = string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent;

        _handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            CookieContainer = Cookies.Container,
            UseCookies = true,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = Math.Max(1, maxRedirects),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };

        _httpClient = new HttpClient(_handler, disposeHandler: true)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        };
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

    public NetworkResponse FetchSync(
        string url,
        string method = "GET",
        IReadOnlyDictionary<string, string>? headers = null,
        byte[]? body = null,
        string? contentType = null)
    {
        return FetchAsync(url, method, headers, body, contentType, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }

    public async Task<NetworkResponse> FetchAsync(
        string url,
        string method = "GET",
        IReadOnlyDictionary<string, string>? headers = null,
        byte[]? body = null,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalizedUrl = string.IsNullOrWhiteSpace(url) ? "about:blank" : url.Trim();
        var normalizedMethod = string.IsNullOrWhiteSpace(method) ? "GET" : method.Trim().ToUpperInvariant();
        var sw = Stopwatch.StartNew();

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
            var fileResponse = HandleFileUrl(normalizedUrl, sw);
            RecordLog(normalizedUrl, normalizedMethod, fileResponse.StatusCode, fileResponse.ContentType, fileResponse.Body.Length, fileResponse.Duration);
            return fileResponse;
        }

        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri))
        {
            sw.Stop();
            var err = $"Invalid URL: {normalizedUrl}";
            RecordLog(normalizedUrl, normalizedMethod, 0, string.Empty, 0, sw.Elapsed, err);
            throw new ArgumentException(err, nameof(url));
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            sw.Stop();
            var err = $"Unsupported URL scheme: {uri.Scheme}";
            RecordLog(normalizedUrl, normalizedMethod, 0, string.Empty, 0, sw.Elapsed, err);
            throw new NotSupportedException(err);
        }

        using var request = new HttpRequestMessage(new HttpMethod(normalizedMethod), uri);

        string userAgent;
        Dictionary<string, string> extraCopy;
        lock (_lock)
        {
            userAgent = _userAgent;
            extraCopy = new Dictionary<string, string>(_extraHeaders, StringComparer.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }

        request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");

        foreach (var (key, value) in extraCopy)
        {
            ApplyRequestHeader(request, key, value);
        }

        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                ApplyRequestHeader(request, key, value);
            }
        }

        if (body is not null && (body.Length > 0 || normalizedMethod is "POST" or "PUT" or "PATCH"))
        {
            var content = new ByteArrayContent(body);
            if (!string.IsNullOrWhiteSpace(contentType))
            {
                if (MediaTypeHeaderValue.TryParse(contentType, out var parsedMediaType))
                {
                    content.Headers.ContentType = parsedMediaType;
                }
                else
                {
                    content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                }
            }
            request.Content = content;
        }

        try
        {
            using var httpResponse = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            var responseBytes = await httpResponse.Content.ReadAsByteArrayAsync(cancellationToken)
                .ConfigureAwait(false);
            sw.Stop();

            var finalUrl = httpResponse.RequestMessage?.RequestUri?.ToString() ?? normalizedUrl;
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

            var statusCode = (int)httpResponse.StatusCode;
            var statusText = httpResponse.ReasonPhrase ?? httpResponse.StatusCode.ToString();

            var networkResponse = new NetworkResponse(
                finalUrl,
                statusCode,
                statusText,
                mediaType,
                charset,
                responseBytes,
                responseHeaders,
                sw.Elapsed);

            RecordLog(finalUrl, normalizedMethod, statusCode, mediaType, responseBytes.Length, sw.Elapsed);
            return networkResponse;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            sw.Stop();
            RecordLog(normalizedUrl, normalizedMethod, 0, string.Empty, 0, sw.Elapsed, ex.Message);
            throw;
        }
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

    private static NetworkResponse HandleFileUrl(string fileUrl, Stopwatch sw)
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
                ["content-length"] = bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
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
            _logs.Add(entry);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _httpClient.Dispose();
    }
}
