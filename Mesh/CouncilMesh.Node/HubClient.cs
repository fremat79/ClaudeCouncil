using System.Collections.Concurrent;
using System.Net.WebSockets;
using CouncilMesh.Core.Protocol;

namespace CouncilMesh.Node;

/// <summary>What the hub connection needs from the rest of the node.</summary>
public interface INodeHandler
{
    /// <summary>The hello sent on every (re)connection: experts and the agents running right now.</summary>
    NodeHelloBody Hello();

    /// <summary>An envelope from the hub that isn't a reply to one of our requests.</summary>
    Task HandleAsync(Envelope envelope, CancellationToken ct);
}

public sealed class HubUnavailableException(string message) : Exception(message);

/// <summary>
/// The node's connection to the hub: outbound only (servers need no open port), reconnecting
/// with backoff. Requests that expect an answer (ack, error, result) wait on their id.
/// </summary>
public sealed class HubClient(NodeContext node, ILogger<HubClient> log) : BackgroundService
{
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<Envelope>> _pending = new();
    private INodeHandler? _handler;
    private volatile EnvelopeSocket? _socket;

    public bool IsConnected => _socket is not null;

    public void Attach(INodeHandler handler) => _handler = handler;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var o = node.Options;
        if (string.IsNullOrWhiteSpace(o.Token))
        {
            log.LogError("Node:Token is empty. Enroll this node from Claude Council Manager and set the token (env CouncilMesh__Node__Token).");
            return;
        }
        var handler = _handler ?? throw new InvalidOperationException("No handler attached to the hub client.");
        var uri = new Uri(new Uri(o.HubUrl.TrimEnd('/') + "/"), "ws/node");
        var backoff = TimeSpan.FromSeconds(1);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("Authorization", "Bearer " + o.Token);
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
                await ws.ConnectAsync(uri, stop);
                await using var socket = new EnvelopeSocket(ws);
                await socket.SendAsync(Envelope.Create(MessageTypes.NodeHello, handler.Hello()), stop);
                _socket = socket;
                backoff = TimeSpan.FromSeconds(1);
                log.LogInformation("Connected to the hub {Uri} as {Node}", uri, node.Name);

                while (true)
                {
                    var e = await socket.ReceiveAsync(stop);
                    if (e is null) break;
                    if (e.Corr is { } corr && _pending.TryRemove(corr, out var waiting))
                    {
                        waiting.TrySetResult(e);
                        continue;
                    }
                    try
                    {
                        await handler.HandleAsync(e, stop);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogError(ex, "Handling {Type} failed", e.Type);
                        await TrySendAsync(e.ErrorReply("node_error", ex.Message));
                    }
                }
                log.LogWarning("The hub closed the connection");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is WebSocketException or ProtocolException or HttpRequestException or IOException)
            {
                var hint = ex.Message.Contains("401") ? " (token refused: enroll the node again)" : "";
                log.LogWarning("Hub connection failed: {Message}{Hint}. Retrying in {Delay}s", ex.Message, hint, backoff.TotalSeconds);
            }
            finally
            {
                _socket = null;
                foreach (var id in _pending.Keys)
                    if (_pending.TryRemove(id, out var w)) w.TrySetException(new HubUnavailableException("The hub connection dropped."));
            }

            try { await Task.Delay(backoff, stop); }
            catch (OperationCanceledException) { break; }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    /// <summary>Sends without waiting for an answer; false when the hub is unreachable.</summary>
    public async Task<bool> TrySendAsync(Envelope e)
    {
        var socket = _socket;
        if (socket is null) return false;
        try
        {
            await socket.SendAsync(e);
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Sends and waits for the reply (ack, error or result) to this envelope.</summary>
    public async Task<Envelope> RequestAsync(Envelope e, TimeSpan timeout, CancellationToken ct = default)
    {
        var waiting = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[e.Id] = waiting;
        try
        {
            if (!await TrySendAsync(e)) throw new HubUnavailableException("The hub is unreachable right now; try again later.");
            return await waiting.Task.WaitAsync(timeout, ct);
        }
        catch (TimeoutException)
        {
            throw new HubUnavailableException("The hub didn't answer in time.");
        }
        finally
        {
            _pending.TryRemove(e.Id, out _);
        }
    }
}
