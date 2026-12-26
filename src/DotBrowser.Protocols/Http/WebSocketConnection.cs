using System.Buffers.Binary;
using System.Text;

namespace DotBrowser.Protocols.Http;

public enum WebSocketMessageType
{
    Text = 1,
    Binary = 2,
    Close = 8
}

public readonly record struct WebSocketMessage(WebSocketMessageType Type, byte[] Payload)
{
    public string GetText() => Encoding.UTF8.GetString(Payload);
}

public sealed class WebSocketConnection : IAsyncDisposable
{
    private const int MaxMessageSize = 64 * 1024 * 1024;
    private const byte OpContinuation = 0x0;
    private const byte OpText = 0x1;
    private const byte OpBinary = 0x2;
    private const byte OpClose = 0x8;
    private const byte OpPing = 0x9;
    private const byte OpPong = 0xA;

    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _closed;

    public WebSocketConnection(Stream stream, bool ownsStream = true)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _ownsStream = ownsStream;
    }

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public async Task<WebSocketMessage?> ReceiveMessageAsync(CancellationToken ct = default)
    {
        MemoryStream? fragmentBuffer = null;
        WebSocketMessageType fragmentType = WebSocketMessageType.Text;

        while (!ct.IsCancellationRequested && !IsClosed)
        {
            var header = new byte[2];
            if (!await ReadExactOrEofAsync(header, ct).ConfigureAwait(false))
            {
                MarkClosed();
                return null;
            }

            var fin = (header[0] & 0x80) != 0;
            var opcode = (byte)(header[0] & 0x0F);
            var masked = (header[1] & 0x80) != 0;
            long payloadLen = header[1] & 0x7F;

            if (payloadLen == 126)
            {
                var ext = new byte[2];
                if (!await ReadExactOrEofAsync(ext, ct).ConfigureAwait(false))
                {
                    MarkClosed();
                    return null;
                }
                payloadLen = BinaryPrimitives.ReadUInt16BigEndian(ext);
            }
            else if (payloadLen == 127)
            {
                var ext = new byte[8];
                if (!await ReadExactOrEofAsync(ext, ct).ConfigureAwait(false))
                {
                    MarkClosed();
                    return null;
                }
                var len64 = BinaryPrimitives.ReadUInt64BigEndian(ext);
                if (len64 > MaxMessageSize)
                {
                    await CloseAsync(1009, "Message too big", ct).ConfigureAwait(false);
                    return null;
                }
                payloadLen = (long)len64;
            }

            if (payloadLen > MaxMessageSize)
            {
                await CloseAsync(1009, "Message too big", ct).ConfigureAwait(false);
                return null;
            }

            byte[]? maskKey = null;
            if (masked)
            {
                maskKey = new byte[4];
                if (!await ReadExactOrEofAsync(maskKey, ct).ConfigureAwait(false))
                {
                    MarkClosed();
                    return null;
                }
            }

            var payload = payloadLen == 0 ? [] : new byte[(int)payloadLen];
            if (payload.Length > 0 && !await ReadExactOrEofAsync(payload, ct).ConfigureAwait(false))
            {
                MarkClosed();
                return null;
            }

            if (maskKey is not null)
            {
                for (var i = 0; i < payload.Length; i++)
                {
                    payload[i] ^= maskKey[i & 3];
                }
            }

            switch (opcode)
            {
                case OpPing:
                    try
                    {
                        await SendFrameAsync(OpPong, payload, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        MarkClosed();
                        return null;
                    }
                    continue;

                case OpPong:
                    continue;

                case OpClose:
                    if (Interlocked.Exchange(ref _closed, 1) == 0)
                    {
                        try
                        {
                            var replyPayload = payload.Length >= 2 ? payload[..2] : [];
                            await SendFrameAsync(OpClose, replyPayload, CancellationToken.None, ignoreClosed: true).ConfigureAwait(false);
                        }
                        catch { }
                    }
                    fragmentBuffer?.Dispose();
                    return null;

                case OpText:
                case OpBinary:
                    var msgType = opcode == OpText ? WebSocketMessageType.Text : WebSocketMessageType.Binary;
                    if (fin && fragmentBuffer is null)
                        return new WebSocketMessage(msgType, payload);

                    fragmentBuffer?.Dispose();
                    fragmentBuffer = new MemoryStream(payload.Length);
                    fragmentBuffer.Write(payload, 0, payload.Length);
                    fragmentType = msgType;
                    if (fin)
                    {
                        var complete = fragmentBuffer.ToArray();
                        fragmentBuffer.Dispose();
                        return new WebSocketMessage(fragmentType, complete);
                    }
                    break;

                case OpContinuation:
                    if (fragmentBuffer is null)
                        continue;
                    if (fragmentBuffer.Length + payload.Length > MaxMessageSize)
                    {
                        fragmentBuffer.Dispose();
                        await CloseAsync(1009, "Message too big", ct).ConfigureAwait(false);
                        return null;
                    }
                    fragmentBuffer.Write(payload, 0, payload.Length);
                    if (fin)
                    {
                        var complete = fragmentBuffer.ToArray();
                        fragmentBuffer.Dispose();
                        return new WebSocketMessage(fragmentType, complete);
                    }
                    break;

                default:
                    await CloseAsync(1002, "Unsupported opcode", ct).ConfigureAwait(false);
                    fragmentBuffer?.Dispose();
                    return null;
            }
        }

        fragmentBuffer?.Dispose();
        return null;
    }

    public async Task<string?> ReceiveTextAsync(CancellationToken ct = default)
    {
        var msg = await ReceiveMessageAsync(ct).ConfigureAwait(false);
        return msg?.GetText();
    }

    public Task SendTextAsync(string text, CancellationToken ct = default)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return SendFrameAsync(OpText, bytes, ct);
    }

    public Task SendBinaryAsync(byte[] data, CancellationToken ct = default) =>
        SendFrameAsync(OpBinary, data, ct);

    public Task SendPingAsync(byte[]? data = null, CancellationToken ct = default) =>
        SendFrameAsync(OpPing, data ?? [], ct);

    public async Task CloseAsync(ushort statusCode = 1000, string reason = "", CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;

        var reasonBytes = string.IsNullOrEmpty(reason) ? [] : Encoding.UTF8.GetBytes(reason);
        var payload = new byte[2 + reasonBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(payload, statusCode);
        if (reasonBytes.Length > 0)
            Buffer.BlockCopy(reasonBytes, 0, payload, 2, reasonBytes.Length);

        try
        {
            await SendFrameAsync(OpClose, payload, ct, ignoreClosed: true).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task SendFrameAsync(byte opcode, byte[] payload, CancellationToken ct, bool ignoreClosed = false)
    {
        if (!ignoreClosed && IsClosed)
            throw new IOException("WebSocket connection is closed.");

        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!ignoreClosed && IsClosed)
                throw new IOException("WebSocket connection is closed.");

            var headerLen = payload.Length <= 125 ? 2 : payload.Length <= 65535 ? 4 : 10;
            var header = new byte[headerLen];
            header[0] = (byte)(0x80 | opcode);

            if (payload.Length <= 125)
            {
                header[1] = (byte)payload.Length;
            }
            else if (payload.Length <= 65535)
            {
                header[1] = 126;
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2, 2), (ushort)payload.Length);
            }
            else
            {
                header[1] = 127;
                BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(2, 8), (ulong)payload.Length);
            }

            await _stream.WriteAsync(header, ct).ConfigureAwait(false);
            if (payload.Length > 0)
            {
                await _stream.WriteAsync(payload, ct).ConfigureAwait(false);
            }
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task<bool> ReadExactOrEofAsync(byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            int read;
            try
            {
                read = await _stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    private void MarkClosed() => Interlocked.Exchange(ref _closed, 1);

    public async ValueTask DisposeAsync()
    {
        await CloseAsync(1000, "Normal closure").ConfigureAwait(false);
        if (_ownsStream)
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        _sendLock.Dispose();
    }
}
