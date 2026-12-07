using System.Buffers;
using System.Net.WebSockets;
using System.Text;

namespace CouncilMesh.Core.Protocol;

/// <summary>
/// Envelopes over a WebSocket: one envelope per text message. Sends are serialized (a WebSocket
/// allows only one send at a time); receives must come from a single loop.
/// </summary>
public sealed class EnvelopeSocket(WebSocket socket, int maxMessageBytes = EnvelopeSocket.DefaultMaxMessageBytes) : IAsyncDisposable
{
    public const int DefaultMaxMessageBytes = 8 * 1024 * 1024;

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public WebSocketState State => socket.State;

    public async Task SendAsync(Envelope envelope, CancellationToken ct = default)
    {
        var bytes = Encoding.UTF8.GetBytes(envelope.Serialize());
        if (bytes.Length > maxMessageBytes)
            throw new ProtocolException("too_large", $"Envelope '{envelope.Type}' is {bytes.Length} bytes (max {maxMessageBytes}).");
        await _sendLock.WaitAsync(ct);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>The next envelope, or null once the other side closed the connection.</summary>
    public async Task<Envelope?> ReceiveAsync(CancellationToken ct = default)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            using var message = new MemoryStream();
            while (true)
            {
                var r = await socket.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    if (socket.State == WebSocketState.CloseReceived)
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
                    return null;
                }
                if (r.MessageType != WebSocketMessageType.Text)
                    throw new ProtocolException("bad_frame", "Only text messages are accepted.");
                message.Write(buffer, 0, r.Count);
                if (message.Length > maxMessageBytes)
                    throw new ProtocolException("too_large", $"Message larger than {maxMessageBytes} bytes.");
                if (r.EndOfMessage) break;
            }
            return Envelope.Deserialize(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken ct = default)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseAsync(status, reason.Length > 120 ? reason[..120] : reason, ct);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Already gone.
        }
    }

    public ValueTask DisposeAsync()
    {
        socket.Dispose();
        _sendLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
