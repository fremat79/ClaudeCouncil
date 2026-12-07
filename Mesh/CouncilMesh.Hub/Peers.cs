using System.Net.WebSockets;
using System.Threading.Channels;
using CouncilMesh.Core.Protocol;

namespace CouncilMesh.Hub;

/// <summary>A connected node or console, as the router sees it.</summary>
public interface IPeer
{
    /// <summary>The node name, or a console's user and machine.</summary>
    string Name { get; }

    /// <summary>Queues an envelope; false (and the connection is dropped) when the peer can't keep up.</summary>
    bool TrySend(Envelope envelope);

    /// <summary>Ends the connection (e.g. replaced by a newer one, or its token was rotated).</summary>
    void Close(string reason);
}

/// <summary>
/// A WebSocket peer: sends go through a bounded queue drained by one loop, so the router never
/// waits on a slow network while it holds its lock.
/// </summary>
public sealed class SocketPeer(string name, EnvelopeSocket socket, CancellationTokenSource lifetime) : IPeer
{
    private readonly Channel<Envelope> _outbox = Channel.CreateBounded<Envelope>(
        new BoundedChannelOptions(10_000) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    public string Name { get; } = name;
    public string? CloseReason { get; private set; }

    public bool TrySend(Envelope envelope)
    {
        if (_outbox.Writer.TryWrite(envelope)) return true;
        Close("send queue full");
        return false;
    }

    public void Close(string reason)
    {
        CloseReason ??= reason;
        _outbox.Writer.TryComplete();
        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task RunSendLoopAsync()
    {
        try
        {
            await foreach (var e in _outbox.Reader.ReadAllAsync(lifetime.Token))
                await socket.SendAsync(e, lifetime.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // Connection ending.
        }
    }
}
