using System.Net.WebSockets;
using CouncilMesh.Core.Protocol;

namespace CouncilMesh.Hub;

/// <summary>
/// The two WebSocket endpoints. A connection is authenticated by its bearer token before the
/// upgrade, then must open with its hello within <see cref="HelloTimeout"/>.
/// </summary>
public static class Connections
{
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(15);

    public static async Task NodeAsync(HttpContext ctx, Router router, ILogger<Router> log)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        var token = Tokens.FromAuthorizationHeader(ctx.Request.Headers.Authorization);
        var nodeName = token is null ? null : router.NodeForToken(token);
        if (nodeName is null)
        {
            log.LogWarning("Node connection refused from {Ip}: bad token", ctx.Connection.RemoteIpAddress);
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        await RunAsync(ctx, log, MessageTypes.NodeHello, nodeName,
            hello =>
            {
                var body = hello.BodyAs<NodeHelloBody>();
                if (!string.Equals(body.Node, nodeName, StringComparison.OrdinalIgnoreCase))
                    throw new ProtocolException("forbidden", $"This token belongs to node {nodeName}, not {body.Node}.");
                return (nodeName, peer => router.NodeConnectedAsync(peer, body));
            },
            router.FromNodeAsync, router.NodeDisconnectedAsync);
    }

    public static async Task ConsoleAsync(HttpContext ctx, Router router, ILogger<Router> log)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        var token = Tokens.FromAuthorizationHeader(ctx.Request.Headers.Authorization);
        if (token is null || !router.IsConsoleToken(token))
        {
            log.LogWarning("Console connection refused from {Ip}: bad token", ctx.Connection.RemoteIpAddress);
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        await RunAsync(ctx, log, MessageTypes.ConsoleHello, "console",
            hello =>
            {
                var body = hello.BodyAs<ConsoleHelloBody>();
                var name = $"{body.User}@{body.Machine}";
                return (name, peer => router.ConsoleConnectedAsync(peer, body, hello.Id));
            },
            router.FromConsoleAsync, router.ConsoleDisconnectedAsync);
    }

    private static async Task RunAsync(
        HttpContext ctx, ILogger log, string helloType, string label,
        Func<Envelope, (string Name, Func<IPeer, Task> Connected)> onHello,
        Func<IPeer, Envelope, Task> onMessage, Func<IPeer, Task> onDisconnected)
    {
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        await using var socket = new EnvelopeSocket(ws);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);

        string name;
        Func<IPeer, Task> connected;
        try
        {
            using var helloWait = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            helloWait.CancelAfter(HelloTimeout);
            var hello = await socket.ReceiveAsync(helloWait.Token);
            if (hello is null) return;
            if (hello.Type != helloType) throw new ProtocolException("bad_request", $"The first message must be '{helloType}'.");
            (name, connected) = onHello(hello);
        }
        catch (Exception ex) when (ex is ProtocolException or OperationCanceledException or WebSocketException)
        {
            log.LogWarning("{Label} handshake failed: {Message}", label, ex.Message);
            await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, ex is OperationCanceledException ? "hello timeout" : ex.Message);
            return;
        }

        var peer = new SocketPeer(name, socket, lifetime);
        var sendLoop = peer.RunSendLoopAsync();
        await connected(peer);
        log.LogInformation("{Label} {Name} connected from {Ip}", label, name, ctx.Connection.RemoteIpAddress);
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var e = await socket.ReceiveAsync(lifetime.Token);
                if (e is null) break;
                await onMessage(peer, e);
            }
        }
        catch (ProtocolException ex)
        {
            log.LogWarning("{Label} {Name} sent an invalid message: {Message}", label, name, ex.Message);
            peer.Close(ex.Message);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // Connection ended or replaced.
        }
        finally
        {
            await onDisconnected(peer);
            peer.Close("closed");
            await sendLoop;
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, peer.CloseReason ?? "bye");
            log.LogInformation("{Label} {Name} disconnected ({Reason})", label, name, peer.CloseReason);
        }
    }
}
