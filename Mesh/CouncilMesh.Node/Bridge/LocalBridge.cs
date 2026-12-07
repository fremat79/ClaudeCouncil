using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using CouncilMesh.Core.Protocol;

namespace CouncilMesh.Node.Bridge;

/// <summary>
/// The named pipe the agents' MCP servers connect to. CurrentUserOnly restricts it to the node's
/// own user (an ACL on Windows, socket file permissions on Linux); the per-agent token does the rest.
/// </summary>
public sealed class LocalBridge(NodeContext node, AgentSupervisor supervisor, ILogger<LocalBridge> log) : BackgroundService
{
    private static readonly UTF8Encoding Utf8 = new(false);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        log.LogInformation("Local bridge listening on pipe {Pipe}", node.PipeName);
        while (!stop.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(node.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(stop);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync();
                break;
            }
            catch (IOException ex)
            {
                log.LogWarning("Pipe connection failed: {Message}", ex.Message);
                await pipe.DisposeAsync();
                continue;
            }
            _ = ServeAsync(pipe, stop);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using var _ = pipe;
        using var reader = new StreamReader(pipe, Utf8, false, 4096, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, Utf8, 4096, leaveOpen: true);
        var writeLock = new SemaphoreSlim(1, 1);
        var running = new List<Task>();
        try
        {
            while (await reader.ReadLineAsync(stop) is { } line)
            {
                BridgeRequest? request;
                try { request = JsonSerializer.Deserialize<BridgeRequest>(line, MeshJson.Options); }
                catch (JsonException) { break; }
                if (request is null) break;
                // Claude Code may run tool calls in parallel: answer each as soon as it's done.
                running.Add(AnswerAsync(request));
                running.RemoveAll(t => t.IsCompleted);
            }
            await Task.WhenAll(running);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // the agent's MCP server went away (session ended) or the node is stopping
        }

        async Task AnswerAsync(BridgeRequest request)
        {
            BridgeReply reply;
            try
            {
                reply = await supervisor.HandleBridgeAsync(request, stop);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Bridge call {Method} from {Agent} failed", request.Method, request.Agent);
                reply = new BridgeReply(request.Id, false, "The node failed to handle the call: " + ex.Message);
            }
            await writeLock.WaitAsync(stop);
            try
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply, MeshJson.Options).AsMemory(), stop);
                await writer.FlushAsync(stop);
            }
            finally
            {
                writeLock.Release();
            }
        }
    }
}
