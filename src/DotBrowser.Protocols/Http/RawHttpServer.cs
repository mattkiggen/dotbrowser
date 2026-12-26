using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace DotBrowser.Protocols.Http;

public sealed class RawHttpRequest
{
    public required string Method { get; init; }
    public required string RawTarget { get; init; }
    public required string Path { get; init; }
    public required string QueryString { get; init; }
    public required Dictionary<string, string> Query { get; init; }
    public required Dictionary<string, string> Headers { get; init; }
    public required byte[] Body { get; init; }
    public string HttpVersion { get; init; } = "HTTP/1.1";

    public string GetHeader(string name) =>
        Headers.TryGetValue(name, out var value) ? value : string.Empty;

    public string GetBodyText() =>
        Body.Length == 0 ? string.Empty : Encoding.UTF8.GetString(Body);

    public bool IsWebSocketUpgrade
    {
        get
        {
            if (!string.Equals(Method, "GET", StringComparison.OrdinalIgnoreCase))
                return false;
            var upgrade = GetHeader("Upgrade");
            var connection = GetHeader("Connection");
            var key = GetHeader("Sec-WebSocket-Key");
            return string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase)
                && connection.Contains("upgrade", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(key);
        }
    }

    public bool WantsKeepAlive
    {
        get
        {
            var connection = GetHeader("Connection");
            if (connection.Contains("close", StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.Equals(HttpVersion, "HTTP/1.0", StringComparison.OrdinalIgnoreCase))
                return connection.Contains("keep-alive", StringComparison.OrdinalIgnoreCase);
            return true;
        }
    }
}

public sealed class RawHttpContext
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    internal RawHttpContext(RawHttpRequest request, Stream stream, ServerSecurityOptions? security = null)
    {
        Request = request;
        _stream = stream;
        _security = security;
    }

    private readonly ServerSecurityOptions? _security;

    public RawHttpRequest Request { get; }
    public bool ResponseStarted { get; private set; }
    public bool UpgradedToWebSocket { get; private set; }

    public Task SendJsonAsync(int statusCode, string json, CancellationToken ct = default) =>
        SendBytesAsync(statusCode, Encoding.UTF8.GetBytes(json), "application/json; charset=utf-8", ct);

    public Task SendTextAsync(int statusCode, string text, string contentType = "text/plain; charset=utf-8", CancellationToken ct = default) =>
        SendBytesAsync(statusCode, Encoding.UTF8.GetBytes(text), contentType, ct);

    public Task SendEmptyAsync(int statusCode, CancellationToken ct = default) =>
        SendBytesAsync(statusCode, [], "text/plain; charset=utf-8", ct);

    public async Task SendBytesAsync(
        int statusCode,
        byte[] body,
        string contentType,
        CancellationToken ct = default,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ResponseStarted) return;
            ResponseStarted = true;

            var reason = GetReasonPhrase(statusCode);
            var sb = new StringBuilder(256);
            sb.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reason).Append("\r\n");
            sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            sb.Append("Connection: ").Append(Request.WantsKeepAlive ? "keep-alive" : "close").Append("\r\n");
            sb.Append("Cache-Control: no-cache\r\n");
            sb.Append("X-Content-Type-Options: nosniff\r\n");
            sb.Append("X-Frame-Options: DENY\r\n");
            var corsOrigin = _security is not null ? _security.GetAllowedCorsOrigin(Request) : "*";
            if (!string.IsNullOrEmpty(corsOrigin))
            {
                sb.Append("Access-Control-Allow-Origin: ").Append(corsOrigin).Append("\r\n");
                sb.Append("Access-Control-Allow-Methods: GET, POST, PUT, DELETE, OPTIONS\r\n");
                sb.Append("Access-Control-Allow-Headers: Content-Type, Authorization, X-DotBrowser-Token\r\n");
            }

            if (extraHeaders is not null)
            {
                foreach (var kv in extraHeaders)
                {
                    sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
                }
            }

            sb.Append("\r\n");
            var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await _stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
            if (body.Length > 0 && !string.Equals(Request.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                await _stream.WriteAsync(body, ct).ConfigureAwait(false);
            }
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<WebSocketConnection> AcceptWebSocketAsync(CancellationToken ct = default)
    {
        var key = Request.GetHeader("Sec-WebSocket-Key").Trim();
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException("Missing Sec-WebSocket-Key header.");

        var acceptValue = ComputeWebSocketAccept(key);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ResponseStarted)
                throw new InvalidOperationException("HTTP response has already started.");

            ResponseStarted = true;
            UpgradedToWebSocket = true;

            var response =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {acceptValue}\r\n" +
                "\r\n";

            var headerBytes = Encoding.ASCII.GetBytes(response);
            await _stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        return new WebSocketConnection(_stream, ownsStream: false);
    }

    public static string ComputeWebSocketAccept(string secWebSocketKey)
    {
        const string guid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        var combined = Encoding.ASCII.GetBytes(secWebSocketKey.Trim() + guid);
        Span<byte> hash = stackalloc byte[20];
        SHA1.HashData(combined, hash);
        return Convert.ToBase64String(hash);
    }

    internal static string GetReasonPhrase(int statusCode) => statusCode switch
    {
        100 => "Continue",
        101 => "Switching Protocols",
        200 => "OK",
        201 => "Created",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        413 => "Payload Too Large",
        426 => "Upgrade Required",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        503 => "Service Unavailable",
        _ => "Unknown"
    };
}

public sealed class RawHttpServer : IAsyncDisposable
{
    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxBodyBytes = 64 * 1024 * 1024;

    private readonly Func<RawHttpContext, CancellationToken, Task> _handler;
    private readonly ServerSecurityOptions _security;
    private readonly List<Task> _clientTasks = [];
    private readonly object _tasksLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public RawHttpServer(
        string host,
        int port,
        Func<RawHttpContext, CancellationToken, Task> handler,
        ServerSecurityOptions? security = null)
    {
        Host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host;
        _configuredPort = port;
        Port = port;
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _security = security ?? new ServerSecurityOptions();
    }

    private readonly int _configuredPort;

    public string Host { get; }
    public int Port { get; private set; }
    public bool IsRunning { get; private set; }
    public bool IsTls => _security.TlsCertificate is not null;
    public string HttpScheme => IsTls ? "https" : "http";
    public string WsScheme => IsTls ? "wss" : "ws";

    public void Start()
    {
        if (IsRunning) return;

        var ip = ResolveIpAddress(Host);
        var listener = new TcpListener(ip, _configuredPort);
        listener.Start();

        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();
        IsRunning = true;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
    }

    public async Task StopAsync()
    {
        if (!IsRunning) return;
        IsRunning = false;

        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }

        Task[] pending;
        lock (_tasksLock)
        {
            pending = _clientTasks.ToArray();
            _clientTasks.Clear();
        }

        if (pending.Length > 0)
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await Task.WhenAll(pending).WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        _cts?.Dispose();
        _cts = null;
        _listener = null;
        _acceptLoop = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private static IPAddress ResolveIpAddress(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return IPAddress.Loopback;
        if (IPAddress.TryParse(host, out var parsed))
            return parsed;
        var addresses = Dns.GetHostAddresses(host);
        return addresses.Length > 0 ? addresses[0] : IPAddress.Loopback;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            client.NoDelay = true;
            var task = Task.Run(() => HandleClientAsync(client, ct));
            lock (_tasksLock)
            {
                _clientTasks.RemoveAll(static t => t.IsCompleted);
                _clientTasks.Add(task);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        await using (var networkStream = client.GetStream())
        {
            Stream stream = networkStream;
            SslStream? sslStream = null;
            if (_security.TlsCertificate is not null)
            {
                sslStream = new SslStream(networkStream, leaveInnerStreamOpen: false);
                try
                {
                    using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    hsCts.CancelAfter(_security.TlsHandshakeTimeout);
                    var serverAuth = new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _security.TlsCertificate,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = _security.EnabledProtocols,
                        CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                    };
                    await sslStream.AuthenticateAsServerAsync(serverAuth, hsCts.Token).ConfigureAwait(false);
                    stream = sslStream;
                }
                catch
                {
                    await sslStream.DisposeAsync().ConfigureAwait(false);
                    return;
                }
            }

            try
            {
            var reader = new BufferedStreamReader(stream);

            while (!ct.IsCancellationRequested)
            {
                RawHttpRequest? request;
                try
                {
                    request = await ReadRequestAsync(reader, stream, ct).ConfigureAwait(false);
                }
                catch (BadHttpRequestException ex)
                {
                    try
                    {
                        var dummy = new RawHttpRequest
                        {
                            Method = "GET",
                            RawTarget = "/",
                            Path = "/",
                            QueryString = string.Empty,
                            Query = new(StringComparer.Ordinal),
                            Headers = new(StringComparer.OrdinalIgnoreCase) { ["Connection"] = "close" },
                            Body = []
                        };
                        var errCtx = new RawHttpContext(dummy, stream, _security);
                        await errCtx.SendTextAsync(ex.StatusCode, ex.Message, "text/plain; charset=utf-8", ct).ConfigureAwait(false);
                    }
                    catch { }
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (request is null) break;

                var context = new RawHttpContext(request, stream, _security);
                try
                {
                    if (string.Equals(request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                    {
                        await context.SendEmptyAsync(204, ct).ConfigureAwait(false);
                    }
                    else if (!_security.IsHostAllowed(request, Host))
                    {
                        await context.SendTextAsync(403, "Forbidden: invalid Host header.", ct: ct).ConfigureAwait(false);
                    }
                    else if (request.IsWebSocketUpgrade && !_security.IsWebSocketOriginAllowed(request, Host))
                    {
                        await context.SendTextAsync(403, "Forbidden: invalid WebSocket Origin.", ct: ct).ConfigureAwait(false);
                    }
                    else if (!_security.IsTokenAuthorized(request))
                    {
                        await context.SendBytesAsync(
                            401,
                            Encoding.UTF8.GetBytes("Unauthorized: missing or invalid auth token."),
                            "text/plain; charset=utf-8",
                            ct,
                            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["WWW-Authenticate"] = "Bearer"
                            }).ConfigureAwait(false);
                    }
                    else
                    {
                        await _handler(context, ct).ConfigureAwait(false);
                        if (!context.ResponseStarted)
                        {
                            await context.SendEmptyAsync(404, ct).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!context.ResponseStarted)
                    {
                        try
                        {
                            await context.SendTextAsync(500, ex.Message, "text/plain; charset=utf-8", ct).ConfigureAwait(false);
                        }
                        catch { }
                    }
                    break;
                }

                if (context.UpgradedToWebSocket || !request.WantsKeepAlive)
                    break;
            }
            }
            finally
            {
                if (sslStream is not null)
                {
                    await sslStream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task<RawHttpRequest?> ReadRequestAsync(BufferedStreamReader reader, Stream rawStream, CancellationToken ct)
    {
        var requestLine = await reader.ReadLineAsync(MaxHeaderBytes, ct).ConfigureAwait(false);
        if (requestLine is null) return null;
        if (requestLine.Length == 0)
        {
            // Tolerate a single leading CRLF on keep-alive connections.
            requestLine = await reader.ReadLineAsync(MaxHeaderBytes, ct).ConfigureAwait(false);
            if (requestLine is null || requestLine.Length == 0) return null;
        }

        var parts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            throw new BadHttpRequestException(400, "Malformed HTTP request line.");

        var method = parts[0];
        var rawTarget = parts[1];
        var version = parts.Length >= 3 ? parts[2] : "HTTP/1.1";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var headerBytes = requestLine.Length + 2;

        while (true)
        {
            var line = await reader.ReadLineAsync(MaxHeaderBytes, ct).ConfigureAwait(false);
            if (line is null)
                throw new BadHttpRequestException(400, "Unexpected EOF while reading headers.");
            if (line.Length == 0)
                break;

            headerBytes += line.Length + 2;
            if (headerBytes > MaxHeaderBytes)
                throw new BadHttpRequestException(413, "Request headers too large.");

            var colon = line.IndexOf(':');
            if (colon <= 0)
                throw new BadHttpRequestException(400, "Malformed HTTP header.");

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (headers.TryGetValue(name, out var existing))
                headers[name] = existing + ", " + value;
            else
                headers[name] = value;
        }

        if (headers.TryGetValue("Expect", out var expect) &&
            expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            var cont = "HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray();
            await rawStream.WriteAsync(cont, ct).ConfigureAwait(false);
            await rawStream.FlushAsync(ct).ConfigureAwait(false);
        }

        byte[] body;
        if (headers.TryGetValue("Transfer-Encoding", out var te) &&
            te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            body = await ReadChunkedBodyAsync(reader, ct).ConfigureAwait(false);
        }
        else if (headers.TryGetValue("Content-Length", out var clStr) &&
                 long.TryParse(clStr, out var contentLength))
        {
            if (contentLength < 0 || contentLength > MaxBodyBytes)
                throw new BadHttpRequestException(413, "Request body too large.");
            body = contentLength == 0 ? [] : await reader.ReadExactAsync((int)contentLength, ct).ConfigureAwait(false);
        }
        else
        {
            body = [];
        }

        ParseTarget(rawTarget, out var path, out var queryString, out var query);

        return new RawHttpRequest
        {
            Method = method,
            RawTarget = rawTarget,
            Path = path,
            QueryString = queryString,
            Query = query,
            Headers = headers,
            Body = body,
            HttpVersion = version
        };
    }

    private static async Task<byte[]> ReadChunkedBodyAsync(BufferedStreamReader reader, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var sizeLine = await reader.ReadLineAsync(1024, ct).ConfigureAwait(false)
                ?? throw new BadHttpRequestException(400, "Unexpected EOF in chunked body.");

            var semi = sizeLine.IndexOf(';');
            var hex = (semi >= 0 ? sizeLine[..semi] : sizeLine).Trim();
            if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var chunkSize) || chunkSize < 0)
                throw new BadHttpRequestException(400, "Invalid chunk size.");

            if (chunkSize == 0)
            {
                // Drain trailing headers until empty line.
                while (true)
                {
                    var trailer = await reader.ReadLineAsync(4096, ct).ConfigureAwait(false);
                    if (trailer is null || trailer.Length == 0) break;
                }
                break;
            }

            if (ms.Length + chunkSize > MaxBodyBytes)
                throw new BadHttpRequestException(413, "Chunked request body too large.");

            var chunk = await reader.ReadExactAsync(chunkSize, ct).ConfigureAwait(false);
            ms.Write(chunk, 0, chunk.Length);

            // Consume trailing CRLF after chunk data.
            _ = await reader.ReadLineAsync(64, ct).ConfigureAwait(false);
        }

        return ms.ToArray();
    }

    private static void ParseTarget(
        string rawTarget,
        out string path,
        out string queryString,
        out Dictionary<string, string> query)
    {
        var target = rawTarget;
        // Handle absolute-form request-target (e.g. http://host:port/path?q=1)
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(target, UriKind.Absolute, out var uri))
                target = uri.PathAndQuery;
        }

        var qIdx = target.IndexOf('?');
        string rawPath;
        if (qIdx >= 0)
        {
            rawPath = target[..qIdx];
            queryString = target[(qIdx + 1)..];
        }
        else
        {
            rawPath = target;
            queryString = string.Empty;
        }

        path = Uri.UnescapeDataString(rawPath);
        query = new Dictionary<string, string>(StringComparer.Ordinal);

        if (queryString.Length > 0)
        {
            foreach (var pair in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq >= 0)
                {
                    var key = DecodeQueryComponent(pair[..eq]);
                    var val = DecodeQueryComponent(pair[(eq + 1)..]);
                    query[key] = val;
                }
                else
                {
                    query[DecodeQueryComponent(pair)] = string.Empty;
                }
            }
        }
    }

    private static string DecodeQueryComponent(string s) =>
        Uri.UnescapeDataString(s.Replace('+', ' '));

    private sealed class BadHttpRequestException(int statusCode, string message) : Exception(message)
    {
        public int StatusCode { get; } = statusCode;
    }

    private sealed class BufferedStreamReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[16 * 1024];
        private int _pos;
        private int _len;

        public async Task<string?> ReadLineAsync(int maxLength, CancellationToken ct)
        {
            using var ms = new MemoryStream(128);
            while (true)
            {
                if (_pos >= _len)
                {
                    _pos = 0;
                    _len = await stream.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                    if (_len == 0)
                    {
                        if (ms.Length == 0) return null;
                        break;
                    }
                }

                var idx = Array.IndexOf(_buffer, (byte)'\n', _pos, _len - _pos);
                if (idx >= 0)
                {
                    var count = idx - _pos;
                    ms.Write(_buffer, _pos, count);
                    _pos = idx + 1;
                    break;
                }

                ms.Write(_buffer, _pos, _len - _pos);
                _pos = _len;
                if (ms.Length > maxLength)
                    throw new BadHttpRequestException(413, "HTTP line too long.");
            }

            var bytes = ms.ToArray();
            var end = bytes.Length;
            if (end > 0 && bytes[end - 1] == (byte)'\r')
                end--;
            return Encoding.ASCII.GetString(bytes, 0, end);
        }

        public async Task<byte[]> ReadExactAsync(int count, CancellationToken ct)
        {
            var result = new byte[count];
            var offset = 0;

            var avail = _len - _pos;
            if (avail > 0)
            {
                var toCopy = Math.Min(avail, count);
                Buffer.BlockCopy(_buffer, _pos, result, 0, toCopy);
                _pos += toCopy;
                offset += toCopy;
            }

            while (offset < count)
            {
                var read = await stream.ReadAsync(result.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException("Unexpected EOF while reading HTTP body.");
                offset += read;
            }

            return result;
        }
    }
}
