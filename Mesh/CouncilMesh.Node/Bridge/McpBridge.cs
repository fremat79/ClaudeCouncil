using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using CouncilMesh.Core.Protocol;
using ModelContextProtocol.Protocol;

namespace CouncilMesh.Node.Bridge;

/// <summary>
/// "CouncilMesh.Node mcp": the stdio MCP server Claude Code starts for each agent (the "council"
/// server in the generated mcp.json). It only relays tool calls to the node over the local pipe;
/// the node checks who is calling and talks to the hub.
/// </summary>
public static class McpBridge
{
    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static readonly List<Tool> Tools =
    [
        new()
        {
            Name = BridgeMethods.SendMessage,
            Description = "Send a message to another member of your council, by address (COUNCIL.EXPERT, see list_members). "
                          + "It is queued and delivered even if the member is busy or not running yet. Replies arrive later as a new "
                          + "<council-message> turn: don't wait or poll for them. Put long content (logs, reports) in a shared file "
                          + "with put_file and send its name.",
            InputSchema = Schema("""
                {"type":"object","properties":{
                  "to":{"type":"string","description":"Recipient address, e.g. RELEASE.OPS"},
                  "text":{"type":"string","description":"The message"},
                  "task":{"type":"string","description":"Optional short task id or label, to tie requests and answers together"}},
                 "required":["to","text"]}
                """),
        },
        new()
        {
            Name = BridgeMethods.ListMembers,
            Description = "List the members of your council: address, role, the machine (node) each runs on, state and description.",
            InputSchema = Schema("""{"type":"object","properties":{}}"""),
        },
        new()
        {
            Name = BridgeMethods.PutFile,
            Description = "Save a text file in the council's shared storage (on the hub), readable by every member with get_file. "
                          + "Overwrites a file with the same name.",
            InputSchema = Schema("""
                {"type":"object","properties":{
                  "name":{"type":"string","description":"File name: letters, digits, '.', '-', '_' (no folders), e.g. build-report.md"},
                  "content":{"type":"string","description":"The file content (text)"}},
                 "required":["name","content"]}
                """),
        },
        new()
        {
            Name = BridgeMethods.GetFile,
            Description = "Read a text file from the council's shared storage.",
            InputSchema = Schema("""
                {"type":"object","properties":{"name":{"type":"string","description":"File name"}},"required":["name"]}
                """),
        },
    ];

    public static async Task<int> RunAsync()
    {
        var pipe = Environment.GetEnvironmentVariable(BridgeEnv.Pipe);
        var agent = Environment.GetEnvironmentVariable(BridgeEnv.Agent);
        var token = Environment.GetEnvironmentVariable(BridgeEnv.Token);
        if (string.IsNullOrEmpty(pipe) || string.IsNullOrEmpty(agent) || string.IsNullOrEmpty(token))
        {
            await Console.Error.WriteLineAsync($"mcp mode is started by the node for its agents ({BridgeEnv.Pipe}, {BridgeEnv.Agent}, {BridgeEnv.Token} missing).");
            return 2;
        }

        await using var client = new BridgeClient(pipe, agent, token);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging(); // no providers: stdout belongs to the MCP protocol
        builder.Services.AddMcpServer()
            .WithStdioServerTransport()
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Tools }))
            .WithCallToolHandler(async (ctx, ct) =>
            {
                var p = ctx.Params!;
                if (Tools.All(t => t.Name != p.Name)) return Text($"Unknown tool '{p.Name}'.", error: true);
                JsonElement? args = p.Arguments is null ? null : JsonSerializer.SerializeToElement(p.Arguments);
                var reply = await client.CallAsync(p.Name, args, ct);
                return Text(reply.Text, error: !reply.Ok);
            });
        await builder.Build().RunAsync();
        return 0;
    }

    private static CallToolResult Text(string text, bool error = false)
        => new() { Content = [new TextContentBlock { Text = text }], IsError = error };

    /// <summary>One pipe connection to the node, shared by parallel tool calls (replies matched by id).</summary>
    private sealed class BridgeClient(string pipeName, string agent, string token) : IAsyncDisposable
    {
        private static readonly UTF8Encoding Utf8 = new(false);
        private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(3);

        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly ConcurrentDictionary<int, TaskCompletionSource<BridgeReply>> _pending = new();
        private NamedPipeClientStream? _pipe;
        private StreamWriter? _writer;
        private int _nextId;

        public async Task<BridgeReply> CallAsync(string method, JsonElement? args, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref _nextId);
            var waiting = new TaskCompletionSource<BridgeReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = waiting;
            try
            {
                var line = JsonSerializer.Serialize(new BridgeRequest(id, agent, token, method, args), MeshJson.Options);
                await _lock.WaitAsync(ct);
                try
                {
                    var writer = await ConnectedWriterAsync(ct);
                    await writer.WriteLineAsync(line.AsMemory(), ct);
                    await writer.FlushAsync(ct);
                }
                finally
                {
                    _lock.Release();
                }
                return await waiting.Task.WaitAsync(CallTimeout, ct);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                await ResetAsync();
                return new BridgeReply(id, false, "The council node is unreachable from this session: " + ex.Message);
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        private async Task<StreamWriter> ConnectedWriterAsync(CancellationToken ct)
        {
            if (_writer is not null && _pipe is { IsConnected: true }) return _writer;
            await ResetAsync();
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync(5000, ct);
            }
            catch
            {
                await pipe.DisposeAsync();
                throw;
            }
            _pipe = pipe;
            _writer = new StreamWriter(pipe, Utf8, 4096, leaveOpen: true);
            _ = ReadRepliesAsync(pipe);
            return _writer;
        }

        private async Task ReadRepliesAsync(NamedPipeClientStream pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Utf8, false, 4096, leaveOpen: true);
                while (await reader.ReadLineAsync() is { } line)
                {
                    BridgeReply? reply;
                    try { reply = JsonSerializer.Deserialize<BridgeReply>(line, MeshJson.Options); }
                    catch (JsonException) { continue; }
                    if (reply is not null && _pending.TryRemove(reply.Id, out var waiting)) waiting.TrySetResult(reply);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
            // The node went away: fail the calls still waiting instead of letting them time out.
            foreach (var id in _pending.Keys)
                if (_pending.TryRemove(id, out var w)) w.TrySetException(new IOException("the node closed the connection."));
        }

        private async Task ResetAsync()
        {
            if (_writer is not null) { try { await _writer.DisposeAsync(); } catch (IOException) { } }
            if (_pipe is not null) await _pipe.DisposeAsync();
            _writer = null;
            _pipe = null;
        }

        public async ValueTask DisposeAsync() => await ResetAsync();
    }
}
