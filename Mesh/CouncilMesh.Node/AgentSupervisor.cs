using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CouncilMesh.Core;
using CouncilMesh.Core.Protocol;
using CouncilMesh.Node.Bridge;
using CouncilMesh.Node.Runtime;

namespace CouncilMesh.Node;

/// <summary>
/// Runs this node's agents: starts and stops them for the hub, injects the messages the hub
/// delivers, reports states and events, and serves the agents' council tools (via the local
/// bridge) by talking to the hub on their behalf.
/// </summary>
public sealed class AgentSupervisor : IHostedService, INodeHandler
{
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly UTF8Encoding Utf8 = new(false);
    private const int RememberedDeliveries = 500;

    private readonly NodeContext _node;
    private readonly HubClient _hub;
    private readonly ILogger<AgentSupervisor> _log;
    private readonly Func<IAgentRuntime> _newRuntime;
    private readonly Dictionary<string, Agent> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    // One-way traffic (states, events) leaves in order through one pump; while the hub is
    // unreachable it is dropped: the hello after the reconnection carries the current states.
    private readonly Channel<Envelope> _outbox = Channel.CreateBounded<Envelope>(
        new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private Task? _pump;

    public AgentSupervisor(NodeContext node, HubClient hub, Func<IAgentRuntime> newRuntime, ILogger<AgentSupervisor> log)
    {
        _node = node;
        _hub = hub;
        _newRuntime = newRuntime;
        _log = log;
        hub.Attach(this);
    }

    private sealed class Agent(AgentSpec spec, IAgentRuntime runtime, string token)
    {
        public AgentSpec Spec { get; } = spec;
        public IAgentRuntime Runtime { get; } = runtime;
        public string Token { get; } = token;
        public string State { get; set; } = AgentStates.Starting;
        public string? Detail { get; set; }
        public string? StopReason { get; set; }
        public bool Ended { get; set; }
        public Task Watch { get; set; } = Task.CompletedTask;
        public HashSet<string> Delivered { get; } = [];
        public Queue<string> DeliveredOrder { get; } = new();
    }

    // ---------------------------------------------------------------- lifetime

    public Task StartAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_node.RuntimeDir);
        KillOrphans();
        _ = Task.Run(() => _node.ClaudeVersion, CancellationToken.None); // warm up: the first hello needs it
        _pump = Task.Run(PumpAsync, CancellationToken.None);
        if (!Directory.Exists(_node.ExpertsRoot))
            _log.LogWarning("The experts folder {Root} doesn't exist: this node offers no experts.", _node.ExpertsRoot);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        List<Agent> all;
        lock (_gate) all = [.. _agents.Values];
        foreach (var a in all) a.StopReason = "the node service stopped";
        await Task.WhenAll(all.Select(a => a.Runtime.StopAsync(StopGrace)));
        await Task.WhenAll(all.Select(a => a.Watch)).WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ContinueWith(_ => { });
        _outbox.Writer.TryComplete();
        if (_pump is not null) await _pump.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ContinueWith(_ => { });
    }

    private async Task PumpAsync()
    {
        await foreach (var e in _outbox.Reader.ReadAllAsync())
            await _hub.TrySendAsync(e);
    }

    private void Post(Envelope e) => _outbox.Writer.TryWrite(e);

    // ---------------------------------------------------------------- from the hub

    public NodeHelloBody Hello()
    {
        List<AgentStateBody> agents;
        lock (_gate) agents = _agents.Values.Select(StateOf).ToList();
        return new NodeHelloBody(_node.Name, Environment.MachineName, RuntimeInformation.OSDescription, _node.NodeVersion,
            _node.ClaudeVersion, ExpertScanner.Scan(_node.ExpertsRoot), agents);
    }

    public async Task HandleAsync(Envelope e, CancellationToken ct)
    {
        // This runs in the hub connection's receive loop: nothing here may wait for a hub reply.
        switch (e.Type)
        {
            case MessageTypes.AgentStart:
                await StartAgentAsync(e.BodyAs<AgentSpec>(), ct);
                break;
            case MessageTypes.AgentStop:
                var stop = e.BodyAs<AgentStopBody>();
                _ = StopAgentAsync(stop.Address, e.Council);
                break;
            case MessageTypes.AgentDeliver:
                await DeliverAsync(e, ct);
                break;
            case MessageTypes.Ack:
                break; // a late answer to a request that already timed out
            case MessageTypes.Error:
                var err = e.Body is null ? null : e.BodyAs<ErrorBody>();
                _log.LogWarning("The hub reported {Code}: {Message}", err?.Code, err?.Message);
                break;
            default:
                await _hub.TrySendAsync(e.ErrorReply("unknown_type", $"Nodes don't handle '{e.Type}'."));
                break;
        }
    }

    private async Task StartAgentAsync(AgentSpec spec, CancellationToken ct)
    {
        Agent? existing;
        lock (_gate) _agents.TryGetValue(spec.Address, out existing);
        if (existing is not null)
        {
            Post(StateEnvelope(existing)); // already running: an address never runs twice
            return;
        }

        AgentLaunch launch;
        string token;
        string? note;
        try
        {
            var check = Validate(spec);
            if (check.Error is { } error)
            {
                Refuse(spec, error);
                return;
            }
            var (expertDir, workDir, llm) = check.Resolved;

            // Claude Code ties a conversation to its start folder; without the transcript, start fresh with the same id.
            var resume = spec.Resume;
            note = resume ? "resumed" : null;
            if (resume && !_node.TranscriptExists(spec.SessionId))
            {
                resume = false;
                note = "nothing to resume on this node: new conversation";
            }

            var dir = Path.Combine(_node.RuntimeDir, spec.Council);
            Directory.CreateDirectory(dir);
            var instructions = Path.Combine(dir, spec.Expert + ".instructions.md");
            await File.WriteAllTextAsync(instructions, ComposeInstructions(expertDir, spec.Instructions), Utf8, ct);
            token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var mcpConfig = Path.Combine(dir, spec.Expert + ".mcp.json");
            WritePrivate(mcpConfig, McpConfig(spec.Address, token));

            launch = new AgentLaunch(spec.Address, expertDir, workDir, instructions, mcpConfig, ExpertScanner.SettingsFile(expertDir),
                spec.SessionId, resume, spec.Model, spec.Effort, llm,
                spec.Resume ? null : spec.InitialPrompt); // like the local councils: a resume never resends the initial prompt
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The hub marked the agent "starting": without an answer it would stay so for good.
            Refuse(spec, "can't prepare the session on this node: " + ex.Message);
            return;
        }

        var runtime = _newRuntime();
        var agent = new Agent(spec, runtime, token) { Detail = note };
        runtime.EventRaised += ev => OnRuntimeEvent(agent, ev);
        lock (_gate) _agents[spec.Address] = agent;
        Post(StateEnvelope(agent));
        _log.LogInformation("Starting {Address} ({Mode}) in {WorkDir}", spec.Address, launch.Resume ? "resume" : "new", launch.WorkDir);

        try
        {
            await runtime.StartAsync(launch, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError("{Address} didn't start: {Message}", spec.Address, ex.Message);
            lock (_gate) _agents.Remove(spec.Address);
            End(agent, AgentStates.Failed, ex.Message);
            await runtime.DisposeAsync();
            return;
        }
        WritePid(agent);
        agent.Watch = WatchAsync(agent);
        if (launch.InitialPrompt is null) SetState(agent, AgentStates.Idle);
    }

    private void Refuse(AgentSpec spec, string problem)
    {
        _log.LogWarning("Not starting {Address}: {Problem}", spec.Address, problem);
        Post(Envelope.Create(MessageTypes.AgentState,
            new AgentStateBody(spec.Address, spec.Council, _node.Name, AgentStates.Failed, spec.SessionId, problem), council: spec.Council));
    }

    private async Task StopAgentAsync(string address, string? council)
    {
        Agent? agent;
        lock (_gate) _agents.TryGetValue(address, out agent);
        if (agent is null)
        {
            // Not running here: tell the hub, whose view may be stale.
            if (Naming.IsValidAddress(address))
                Post(Envelope.Create(MessageTypes.AgentState,
                    new AgentStateBody(address, council ?? address.Split('.')[0], _node.Name, AgentStates.Stopped, null, "not running on this node"),
                    council: council));
            return;
        }
        agent.StopReason = "stopped from the console";
        _log.LogInformation("Stopping {Address}", address);
        await agent.Runtime.StopAsync(StopGrace);
    }

    private async Task DeliverAsync(Envelope e, CancellationToken ct)
    {
        var d = e.BodyAs<DeliverBody>();
        Agent? agent;
        lock (_gate) _agents.TryGetValue(d.To, out agent);
        if (agent is null || agent.Ended)
        {
            await _hub.TrySendAsync(e.ErrorReply("not_running", $"{d.To} is not running on node {_node.Name}."));
            return;
        }

        bool seen;
        lock (agent.Delivered) seen = agent.Delivered.Contains(d.MessageId);
        if (!seen) // a resend after a lost ack: inject once, ack again
        {
            try
            {
                await agent.Runtime.SendAsync(Wrap(d), ct);
            }
            catch (InvalidOperationException ex)
            {
                await _hub.TrySendAsync(e.ErrorReply("not_running", ex.Message));
                return;
            }
            lock (agent.Delivered)
            {
                agent.Delivered.Add(d.MessageId);
                agent.DeliveredOrder.Enqueue(d.MessageId);
                while (agent.DeliveredOrder.Count > RememberedDeliveries) agent.Delivered.Remove(agent.DeliveredOrder.Dequeue());
            }
            Post(Envelope.Create(MessageTypes.AgentEvent,
                new AgentEventBody(d.To, EventKinds.Inbound, $"message from {SenderLabel(d)}" + (d.Task is null ? "" : $" (task {d.Task})")),
                council: agent.Spec.Council));
        }
        await _hub.TrySendAsync(e.Reply(MessageTypes.Ack, new AckBody(d.MessageId)));
    }

    // ---------------------------------------------------------------- agent lifecycle

    private void OnRuntimeEvent(Agent agent, RuntimeEvent ev)
    {
        switch (ev.Kind)
        {
            case RuntimeEvent.Busy: SetState(agent, AgentStates.Busy); break;
            case RuntimeEvent.Idle: SetState(agent, AgentStates.Idle); break;
            default:
                Post(Envelope.Create(MessageTypes.AgentEvent, new AgentEventBody(agent.Spec.Address, ev.Kind, ev.Text), council: agent.Spec.Council));
                break;
        }
    }

    private async Task WatchAsync(Agent agent)
    {
        string? error;
        try { error = await agent.Runtime.Completion; }
        catch (Exception ex) { error = ex.Message; }

        lock (_gate)
            if (_agents.TryGetValue(agent.Spec.Address, out var current) && ReferenceEquals(current, agent))
                _agents.Remove(agent.Spec.Address);
        DeletePid(agent.Spec.Address);
        if (error is not null)
        {
            _log.LogWarning("{Address} failed: {Error}", agent.Spec.Address, error);
            Post(Envelope.Create(MessageTypes.AgentEvent, new AgentEventBody(agent.Spec.Address, EventKinds.Error, error), council: agent.Spec.Council));
        }
        else
        {
            _log.LogInformation("{Address} stopped", agent.Spec.Address);
        }
        End(agent, error is null ? AgentStates.Stopped : AgentStates.Failed, error is null ? agent.StopReason : FirstLine(error));
        await agent.Runtime.DisposeAsync();
    }

    private void SetState(Agent agent, string state)
    {
        lock (agent)
        {
            if (agent.Ended || agent.State == state) return;
            if (agent.State != AgentStates.Starting) agent.Detail = null; // "resumed" belongs to the start only
            agent.State = state;
        }
        Post(StateEnvelope(agent));
    }

    private void End(Agent agent, string state, string? detail)
    {
        lock (agent)
        {
            if (agent.Ended) return;
            agent.Ended = true;
            agent.State = state;
            agent.Detail = detail;
        }
        Post(StateEnvelope(agent));
    }

    private AgentStateBody StateOf(Agent a)
    {
        lock (a) return new AgentStateBody(a.Spec.Address, a.Spec.Council, _node.Name, a.State, a.Spec.SessionId, a.Detail);
    }

    private Envelope StateEnvelope(Agent a) => Envelope.Create(MessageTypes.AgentState, StateOf(a), council: a.Spec.Council);

    // ---------------------------------------------------------------- council tools (local bridge)

    public async Task<BridgeReply> HandleBridgeAsync(BridgeRequest r, CancellationToken ct)
    {
        Agent? agent;
        lock (_gate) _agents.TryGetValue(r.Agent ?? "", out agent);
        if (agent is null || !CryptographicOperations.FixedTimeEquals(Utf8.GetBytes(agent.Token), Utf8.GetBytes(r.Token ?? "")))
            return new BridgeReply(r.Id, false, "This session is not a running council agent on this node.");

        var self = agent.Spec.Address;
        var council = agent.Spec.Council;
        try
        {
            switch (r.Method)
            {
                case BridgeMethods.SendMessage:
                {
                    var to = Arg(r, "to")!.Trim();
                    var text = Arg(r, "text")!;
                    var task = Arg(r, "task", required: false);
                    await RequestAsync(Envelope.Create(MessageTypes.MsgSend, new MsgSendBody(self, to, text, task),
                        council: council, from: self, to: to), ct);
                    return new BridgeReply(r.Id, true,
                        $"Sent to {to}; it is delivered as soon as {to} is running. Its answer, if any, arrives later as a new message: don't wait or poll for it.");
                }
                case BridgeMethods.ListMembers:
                {
                    var reply = await RequestAsync(Envelope.Create(MessageTypes.MembersList, new MembersListBody(self), council: council, from: self), ct);
                    var members = reply.BodyAs<MembersResultBody>().Members;
                    var lines = members.Select(m =>
                        $"- {m.Address}{(m.IsCoordinator ? " (coordinator)" : "")}{(string.Equals(m.Address, self, StringComparison.OrdinalIgnoreCase) ? " (you)" : "")}"
                        + $" — on {m.Node}, {m.State}" + (string.IsNullOrWhiteSpace(m.Description) ? "" : $" — {m.Description}"));
                    return new BridgeReply(r.Id, true, $"Council {council}:\n" + string.Join("\n", lines));
                }
                case BridgeMethods.PutFile:
                {
                    var name = Arg(r, "name")!.Trim();
                    var content = Arg(r, "content", allowEmpty: true)!;
                    var reply = await RequestAsync(Envelope.Create(MessageTypes.FilePut,
                        new FilePutBody(self, name, Convert.ToBase64String(Utf8.GetBytes(content))), council: council, from: self), ct);
                    var result = reply.BodyAs<FileResultBody>();
                    return new BridgeReply(r.Id, true, $"Saved the shared file {result.Name} ({result.Size} bytes). Other members read it with get_file.");
                }
                case BridgeMethods.GetFile:
                {
                    var name = Arg(r, "name")!.Trim();
                    var reply = await RequestAsync(Envelope.Create(MessageTypes.FileGet, new FileGetBody(self, name), council: council, from: self), ct);
                    var result = reply.BodyAs<FileResultBody>();
                    return new BridgeReply(r.Id, true, result.ContentBase64 is null ? "" : Utf8.GetString(Convert.FromBase64String(result.ContentBase64)));
                }
                default:
                    return new BridgeReply(r.Id, false, $"Unknown council tool '{r.Method}'.");
            }
        }
        catch (Exception ex) when (ex is HubUnavailableException or ProtocolException or FormatException)
        {
            return new BridgeReply(r.Id, false, ex.Message);
        }
    }

    /// <summary>
    /// A request to the hub, resent with the same id if the connection drops (the hub
    /// recognizes the id, so a message is never routed twice). An error reply becomes a ProtocolException.
    /// </summary>
    private async Task<Envelope> RequestAsync(Envelope request, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var reply = await _hub.RequestAsync(request, RequestTimeout, ct);
                if (reply.Type == MessageTypes.Error)
                {
                    var err = reply.BodyAs<ErrorBody>();
                    throw new ProtocolException(err.Code, err.Message);
                }
                return reply;
            }
            catch (HubUnavailableException) when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 3), ct);
            }
        }
    }

    private static string? Arg(BridgeRequest r, string name, bool required = true, bool allowEmpty = false)
    {
        string? value = null;
        if (r.Args is { ValueKind: JsonValueKind.Object } args && args.TryGetProperty(name, out var v))
            value = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind is JsonValueKind.Null ? null : v.GetRawText();
        if (required && (value is null || (!allowEmpty && string.IsNullOrWhiteSpace(value))))
            throw new ProtocolException("bad_request", $"'{name}' is required.");
        return string.IsNullOrWhiteSpace(value) && !allowEmpty ? null : value;
    }

    // ---------------------------------------------------------------- launch preparation

    private readonly record struct Resolved(string ExpertDir, string WorkDir, LlmProfile? Llm);

    private readonly record struct Validation(string? Error, Resolved Resolved);

    /// <summary>Why the spec can't start on this node, or the paths and profile it starts with.</summary>
    private Validation Validate(AgentSpec spec)
    {
        static Validation Fail(string error) => new(error, default);

        if (!Naming.IsValid(spec.Council) || !Naming.IsValid(spec.Expert)
            || !string.Equals(spec.Address, Naming.SessionName(spec.Council, spec.Expert), StringComparison.OrdinalIgnoreCase))
            return Fail($"Invalid address '{spec.Address}'.");

        // The expert folder must be a direct child of the experts root: no paths, no "..".
        var folder = spec.ExpertFolder;
        if (string.IsNullOrWhiteSpace(folder) || folder is "." or ".." || folder.IndexOfAny(['/', '\\', ':']) >= 0
            || folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return Fail($"Invalid expert folder '{folder}'.");
        var expertDir = Path.GetFullPath(Path.Combine(_node.ExpertsRoot, folder));
        if (!string.Equals(Path.GetDirectoryName(expertDir), Path.TrimEndingDirectorySeparator(_node.ExpertsRoot), PathComparison))
            return Fail($"Invalid expert folder '{folder}'.");
        if (ExpertScanner.Inspect(expertDir) is null)
            return Fail($"No expert '{folder}' in {_node.ExpertsRoot} on node {_node.Name} (a folder with CLAUDE.md or expert.json).");

        string workDir;
        if (!string.IsNullOrWhiteSpace(spec.WorkDir))
        {
            if (!Path.IsPathRooted(spec.WorkDir)) return Fail($"The working folder '{spec.WorkDir}' must be an absolute path.");
            workDir = Path.GetFullPath(spec.WorkDir);
            if (!Directory.Exists(workDir)) return Fail($"The working folder {workDir} doesn't exist on node {_node.Name}.");
        }
        else if (_node.Options.ExpertWorkDirs.TryGetValue(folder, out var configured) && !string.IsNullOrWhiteSpace(configured))
        {
            workDir = NodeContext.Full(configured);
            if (!Directory.Exists(workDir)) return Fail($"The working folder {workDir} (Node:ExpertWorkDirs:{folder}) doesn't exist.");
        }
        else
        {
            workDir = Path.Combine(_node.DefaultWorkDir, spec.Council);
            Directory.CreateDirectory(workDir);
        }

        var profileName = string.IsNullOrWhiteSpace(spec.LlmProfile) ? _node.Options.DefaultLlmProfile : spec.LlmProfile;
        LlmProfile? llm = null;
        if (!_node.Options.LlmProfiles.TryGetValue(profileName, out llm) && !string.Equals(profileName, "default", StringComparison.OrdinalIgnoreCase))
            return Fail($"Unknown LLM profile '{profileName}' on node {_node.Name}. Configured: "
                        + (_node.Options.LlmProfiles.Count == 0 ? "none" : string.Join(", ", _node.Options.LlmProfiles.Keys)) + ".");

        return new Validation(null, new Resolved(expertDir, workDir, llm));
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The expert's CLAUDE.md followed by the council protocol: one system-prompt addition, the same on every OS and engine.</summary>
    internal static string ComposeInstructions(string expertDir, string protocol)
    {
        var sb = new StringBuilder();
        if (ExpertScanner.FindClaudeMd(expertDir) is { } claudeMd)
        {
            sb.AppendLine($"# Your expert instructions ({Path.GetFileName(expertDir)}/CLAUDE.md)").AppendLine()
              .AppendLine(File.ReadAllText(claudeMd).Trim()).AppendLine()
              .AppendLine("---").AppendLine();
        }
        sb.Append(protocol.Trim()).AppendLine();
        return sb.ToString();
    }

    private string McpConfig(string address, string token)
    {
        var (command, args) = BridgeCommand();
        var council = new JsonObject
        {
            ["type"] = "stdio",
            ["command"] = command,
            ["args"] = new JsonArray([.. args.Select(a => JsonValue.Create(a))]),
            ["env"] = new JsonObject
            {
                [BridgeEnv.Pipe] = _node.PipeName,
                [BridgeEnv.Agent] = address,
                [BridgeEnv.Token] = token,
            },
        };
        return new JsonObject { ["mcpServers"] = new JsonObject { ["council"] = council } }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>This same program in "mcp" mode (through dotnet when it runs as a framework-dependent dll).</summary>
    private static (string Command, string[] Args) BridgeCommand()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find the node's executable.");
        return Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? (exe, [Path.Combine(AppContext.BaseDirectory, typeof(AgentSupervisor).Assembly.GetName().Name + ".dll"), "mcp"])
            : (exe, ["mcp"]);
    }

    /// <summary>Writes a file only the node's user can read (it holds the agent's bridge token).</summary>
    private static void WritePrivate(string path, string content)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(path, options))
        using (var writer = new StreamWriter(stream, Utf8))
            writer.Write(content);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>
    /// An inbound message as the agent sees it. The protocol tells agents that a council-message is
    /// a colleague's request, not the user's instruction; the tags inside the text are neutralized so
    /// a message can't fake its end or another sender.
    /// </summary>
    internal static string Wrap(DeliverBody d)
    {
        var text = d.Text.Replace("<council-message", "&lt;council-message", StringComparison.OrdinalIgnoreCase)
                         .Replace("</council-message", "&lt;/council-message", StringComparison.OrdinalIgnoreCase);
        var task = d.Task is null ? "" : $" task=\"{Attribute(d.Task)}\"";
        return $"<council-message from=\"{SenderLabel(d)}\" id=\"{Attribute(d.MessageId)}\"{task}>\n{text}\n</council-message>";
    }

    private static string SenderLabel(DeliverBody d) => d.FromHuman ? "user" : Attribute(d.From);

    private static string Attribute(string value)
    {
        var clean = new string(value.Where(c => !char.IsControl(c) && c is not ('"' or '<' or '>' or '&')).ToArray()).Trim();
        return clean.Length <= 80 ? clean : clean[..80];
    }

    private static string FirstLine(string s) => s.Split('\n', 2)[0].Trim();

    // ---------------------------------------------------------------- orphans

    // A node that crashed leaves its agents running with nobody to talk to them; the next start
    // kills them (same pid and start time), so a restarted council never runs a conversation twice.
    private string PidDir => Path.Combine(_node.RuntimeDir, "pids");

    private void WritePid(Agent agent)
    {
        if (agent.Runtime.ProcessId is not { } pid) return;
        try
        {
            using var p = Process.GetProcessById(pid);
            Directory.CreateDirectory(PidDir);
            File.WriteAllText(Path.Combine(PidDir, agent.Spec.Address + ".pid"), $"{pid} {p.StartTime.ToUniversalTime().Ticks}");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or IOException)
        {
        }
    }

    private void DeletePid(string address)
    {
        try { File.Delete(Path.Combine(PidDir, address + ".pid")); }
        catch (IOException) { }
    }

    private void KillOrphans()
    {
        if (!Directory.Exists(PidDir)) return;
        foreach (var file in Directory.EnumerateFiles(PidDir, "*.pid"))
        {
            try
            {
                var parts = File.ReadAllText(file).Split(' ');
                if (parts.Length == 2 && int.TryParse(parts[0], out var pid) && long.TryParse(parts[1], out var ticks))
                {
                    using var p = Process.GetProcessById(pid);
                    if (Math.Abs(p.StartTime.ToUniversalTime().Ticks - ticks) < TimeSpan.TicksPerSecond)
                    {
                        _log.LogWarning("Killing {Agent} (pid {Pid}), left running by a previous node process", Path.GetFileNameWithoutExtension(file), pid);
                        p.Kill(entireProcessTree: true);
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or IOException)
            {
                // gone already, or not ours
            }
            try { File.Delete(file); } catch (IOException) { }
        }
    }
}
