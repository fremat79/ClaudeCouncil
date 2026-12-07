using System.Text.RegularExpressions;
using CouncilMesh.Core;
using CouncilMesh.Core.Protocol;
using Microsoft.Extensions.Options;

namespace CouncilMesh.Hub;

/// <summary>
/// The hub's logic: who is connected, which agents exist (and in which council), and where each
/// message goes. Every call runs under one async lock; sends only queue on the peers.
/// Rules:
/// - only consoles start and stop agents, enroll nodes and write as the human;
/// - a node speaks only for the agents it hosts;
/// - an agent writes only to members of its own council, at most <see cref="HubOptions.MaxMessagesPerMinute"/> a minute;
/// - messages are stored before delivery and stay queued until the target's node acks them.
/// </summary>
public sealed partial class Router
{
    public const string HumanSender = "you";

    private readonly HubStore _store;
    private readonly HubOptions _options;
    private readonly ILogger<Router> _log;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly Dictionary<string, IPeer> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, NodeHelloBody> _nodeInfo = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IPeer, string> _consoles = []; // console → its user (owns the councils it starts first)
    private readonly Dictionary<string, AgentRow> _agents;
    private readonly Dictionary<string, string> _inFlight = new(); // message id -> node it was sent to
    private readonly Dictionary<string, Queue<DateTimeOffset>> _sends = new(StringComparer.OrdinalIgnoreCase);

    public Router(HubStore store, IOptions<HubOptions> options, ILogger<Router> log, TimeProvider? clock = null)
    {
        _store = store;
        _options = options.Value;
        _log = log;
        _clock = clock ?? TimeProvider.System;
        _agents = store.Agents().ToDictionary(a => a.Address, StringComparer.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- authentication

    public string? NodeForToken(string token) => _store.NodeForTokenHash(Tokens.Hash(token));

    public bool IsConsoleToken(string token) => Tokens.Matches(token, _options.ConsoleTokenHashes);

    // ---------------------------------------------------------------- connections

    public Task NodeConnectedAsync(IPeer node, NodeHelloBody hello) => Locked(() =>
    {
        if (_nodes.TryGetValue(node.Name, out var old) && !ReferenceEquals(old, node)) old.Close("replaced by a newer connection");
        _nodes[node.Name] = node;
        _nodeInfo[node.Name] = hello;
        DropInFlight(node.Name);
        _store.NodeSeen(node.Name, hello);
        _store.Audit(node.Name, "node.connected", detail: $"{hello.Machine} · {hello.Os} · node {hello.NodeVersion} · claude {hello.ClaudeVersion ?? "?"}");

        // The node is the authority on what runs on it.
        var reported = hello.Agents.ToDictionary(a => a.Address, StringComparer.OrdinalIgnoreCase);
        foreach (var a in _agents.Values.Where(a => Same(a.Node, node.Name)).ToList())
        {
            if (reported.Remove(a.Address, out var s)) SetState(a, s.State, s.SessionId ?? a.SessionId, s.Detail);
            else if (AgentStates.IsRunning(a.State)) SetState(a, AgentStates.Stopped, a.SessionId, "not running when the node reconnected");
        }
        foreach (var s in reported.Values)
        {
            // Running on the node but unknown here (e.g. the hub's database was reset). Never an
            // address another node hosts: a node speaks only for its own agents.
            var parts = Naming.IsValidAddress(s.Address) ? s.Address.Split('.') : null;
            if (parts is null || !Same(parts[0], s.Council) || _agents.ContainsKey(s.Address))
            {
                _log.LogWarning("Node {Node} reported agent {Address}, which isn't its own: ignored", node.Name, s.Address);
                _store.Audit(node.Name, "agent.claim.refused", s.Council, s.Address);
                continue;
            }
            var row = new AgentRow(s.Address, parts[0], parts[1], node.Name, false, null, s.SessionId, s.State, s.Detail, Now);
            _agents[row.Address] = row;
            _store.UpsertAgent(row);
            Broadcast(Envelope.Create(MessageTypes.AgentState, ToState(row)));
        }

        Broadcast(Envelope.Create(MessageTypes.NodeStatus, NodeInfoFor(node.Name)));
        foreach (var a in _agents.Values.Where(a => Same(a.Node, node.Name) && AgentStates.IsRunning(a.State)).ToList())
            FlushQueue(a);
    });

    public Task NodeDisconnectedAsync(IPeer node) => Locked(() =>
    {
        if (!_nodes.TryGetValue(node.Name, out var current) || !ReferenceEquals(current, node)) return;
        _nodes.Remove(node.Name);
        _nodeInfo.Remove(node.Name);
        DropInFlight(node.Name);
        _store.NodeSeen(node.Name, null);
        _store.Audit(node.Name, "node.disconnected");
        // Agents keep their last state: the node may be reconnecting while they keep running.
        Broadcast(Envelope.Create(MessageTypes.NodeStatus, NodeInfoFor(node.Name)));
    });

    public Task ConsoleConnectedAsync(IPeer console, ConsoleHelloBody hello, string helloId) => Locked(() =>
    {
        _consoles[console] = hello.User;
        _store.Audit(console.Name, "console.connected", detail: $"app {hello.AppVersion}");
        console.TrySend(new Envelope
        {
            Type = MessageTypes.Snapshot,
            Corr = helloId,
            Body = System.Text.Json.JsonSerializer.SerializeToElement(Snapshot(), MeshJson.Options),
        });
    });

    public Task ConsoleDisconnectedAsync(IPeer console) => Locked(() => { _consoles.Remove(console); });

    // ---------------------------------------------------------------- from nodes

    public Task FromNodeAsync(IPeer node, Envelope e) => Locked(() =>
    {
        try
        {
            switch (e.Type)
            {
                case MessageTypes.AgentState: OnAgentState(node, e.BodyAs<AgentStateBody>()); break;
                case MessageTypes.AgentEvent: OnAgentEvent(node, e); break;
                case MessageTypes.MsgSend: OnMsgSend(node, e); break;
                case MessageTypes.Ack: OnDeliveryAck(node, e.BodyAs<AckBody>()); break;
                case MessageTypes.Error: OnNodeError(node, e); break;
                case MessageTypes.MembersList: OnMembersList(node, e); break;
                case MessageTypes.FilePut: OnFilePut(node, e); break;
                case MessageTypes.FileGet: OnFileGet(node, e); break;
                default: throw new ProtocolException("unknown_type", $"Nodes can't send '{e.Type}'.");
            }
        }
        catch (ProtocolException ex)
        {
            _log.LogWarning("Node {Node}: {Type} refused: {Code} {Message}", node.Name, e.Type, ex.Code, ex.Message);
            node.TrySend(e.ErrorReply(ex.Code, ex.Message));
        }
    });

    private void OnAgentState(IPeer node, AgentStateBody s)
    {
        var agent = Owned(node, s.Address);
        var wasRunning = AgentStates.IsRunning(agent.State);
        SetState(agent, s.State, s.SessionId ?? agent.SessionId, s.Detail);
        // Also on every idle: a delivery the node refused (agent restarting) is retried then.
        if ((!wasRunning && AgentStates.IsRunning(s.State)) || s.State == AgentStates.Idle) FlushQueue(_agents[agent.Address]);
        if (s.State is AgentStates.Failed or AgentStates.Stopped)
            _store.Audit(node.Name, "agent." + s.State, agent.Council, agent.Address, s.Detail);
    }

    private void OnAgentEvent(IPeer node, Envelope e)
    {
        var ev = e.BodyAs<AgentEventBody>();
        Owned(node, ev.Address);
        Broadcast(e);
    }

    private void OnMsgSend(IPeer node, Envelope e)
    {
        var m = e.BodyAs<MsgSendBody>();
        var from = Owned(node, m.From);
        if (_store.MessageExists(e.Id))
        {
            node.TrySend(e.Reply(MessageTypes.Ack, new AckBody(e.Id))); // a resend after a reconnect
            return;
        }

        string? refusal = null;
        AgentRow? to = null;
        if (!Naming.IsValidAddress(m.To) || !_agents.TryGetValue(m.To, out to) || !Same(to.Council, from.Council))
            refusal = $"'{m.To}' is not a member of council {from.Council}. Use list_members to see the addresses.";
        else if (m.Text.Length > _options.MaxMessageChars)
            refusal = $"The message is {m.Text.Length} characters (max {_options.MaxMessageChars}). Put long content in a shared file.";
        else if (!WithinRate(from.Address))
            refusal = $"Too many messages: at most {_options.MaxMessagesPerMinute} per minute.";

        var row = new MessageRow(e.Id, from.Council, from.Address, to?.Address ?? m.To, m.Text, m.Task, false,
            refusal is null ? MessageStatus.Queued : MessageStatus.Rejected, refusal, Now, null);
        _store.InsertMessage(row);
        Broadcast(Envelope.Create(MessageTypes.MsgRouted, row.ToRouted(), council: row.Council));
        if (refusal is not null)
        {
            _store.Audit(from.Address, "msg.rejected", from.Council, row.To, refusal);
            node.TrySend(e.ErrorReply("rejected", refusal));
            return;
        }
        node.TrySend(e.Reply(MessageTypes.Ack, new AckBody(e.Id)));
        TryDeliver(row);
    }

    private void OnDeliveryAck(IPeer node, AckBody ack)
    {
        _inFlight.Remove(ack.Id);
        if (_store.MarkDelivered(ack.Id) is { } row)
            Broadcast(Envelope.Create(MessageTypes.MsgRouted, row.ToRouted(), council: row.Council));
    }

    private void OnNodeError(IPeer node, Envelope e)
    {
        // A delivery the node couldn't make (agent not running): the message stays queued.
        if (e.Corr is { } corr && corr.StartsWith(DeliverPrefix, StringComparison.Ordinal))
            _inFlight.Remove(corr[DeliverPrefix.Length..]);
        var err = e.Body is null ? null : e.BodyAs<ErrorBody>();
        _log.LogWarning("Node {Node} reported {Code}: {Message}", node.Name, err?.Code, err?.Message);
    }

    private void OnMembersList(IPeer node, Envelope e)
    {
        var self = Owned(node, e.BodyAs<MembersListBody>().Address);
        var members = _agents.Values.Where(a => Same(a.Council, self.Council))
            .OrderByDescending(a => a.IsCoordinator).ThenBy(a => a.Address, StringComparer.OrdinalIgnoreCase)
            .Select(a => new MemberInfo(a.Address, a.Expert, a.Node, a.IsCoordinator, a.Description,
                _nodes.ContainsKey(a.Node) ? a.State : "offline"))
            .ToList();
        node.TrySend(e.Reply(MessageTypes.MembersResult, new MembersResultBody(members)));
    }

    private void OnFilePut(IPeer node, Envelope e)
    {
        var put = e.BodyAs<FilePutBody>();
        var self = Owned(node, put.Address);
        CheckFileName(put.Name);
        byte[] content;
        try { content = Convert.FromBase64String(put.ContentBase64); }
        catch (FormatException) { throw new ProtocolException("bad_request", "The file content is not valid base64."); }
        if (content.Length > _options.MaxFileBytes)
            throw new ProtocolException("too_large", $"The file is {content.Length} bytes (max {_options.MaxFileBytes}).");
        _store.PutFile(self.Council, put.Name, content, self.Address);
        _store.Audit(self.Address, "file.put", self.Council, put.Name, $"{content.Length} bytes");
        node.TrySend(e.Reply(MessageTypes.FileResult, new FileResultBody(put.Name, null, content.Length)));
    }

    private void OnFileGet(IPeer node, Envelope e)
    {
        var get = e.BodyAs<FileGetBody>();
        var self = Owned(node, get.Address);
        CheckFileName(get.Name);
        var content = _store.GetFile(self.Council, get.Name)
                      ?? throw new ProtocolException("not_found", $"No shared file '{get.Name}' in council {self.Council}.");
        node.TrySend(e.Reply(MessageTypes.FileResult, new FileResultBody(get.Name, Convert.ToBase64String(content), content.Length)));
    }

    // ---------------------------------------------------------------- from consoles

    public Task FromConsoleAsync(IPeer console, Envelope e) => Locked(() =>
    {
        try
        {
            switch (e.Type)
            {
                case MessageTypes.CouncilStart: OnCouncilStart(console, e); break;
                case MessageTypes.AgentStop: OnAgentStop(console, e); break;
                case MessageTypes.HumanSay: OnHumanSay(console, e); break;
                case MessageTypes.NodeEnroll: OnNodeEnroll(console, e); break;
                default: throw new ProtocolException("unknown_type", $"Consoles can't send '{e.Type}'.");
            }
        }
        catch (ProtocolException ex)
        {
            _log.LogWarning("Console {Console}: {Type} refused: {Code} {Message}", console.Name, e.Type, ex.Code, ex.Message);
            console.TrySend(e.ErrorReply(ex.Code, ex.Message));
        }
    });

    private void OnCouncilStart(IPeer console, Envelope e)
    {
        var start = e.BodyAs<CouncilStartBody>();
        if (!Naming.IsValid(start.Council)) throw new ProtocolException("bad_request", $"Invalid council name '{start.Council}'.");
        if (start.Members.Count == 0) throw new ProtocolException("bad_request", "A council needs at least one member.");
        if (start.Members.Count(m => m.IsCoordinator) > 1) throw new ProtocolException("bad_request", "A council has at most one coordinator.");
        foreach (var m in start.Members)
        {
            if (!Naming.IsValid(m.Expert)) throw new ProtocolException("bad_request", $"Invalid expert name '{m.Expert}'.");
            if (!_store.NodeExists(m.Node)) throw new ProtocolException("unknown_node", $"Node '{m.Node}' is not enrolled.");
        }
        var offline = start.Members.Select(m => m.Node).Where(n => !_nodes.ContainsKey(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (offline.Count > 0) throw new ProtocolException("node_offline", "Offline node(s): " + string.Join(", ", offline));
        var addresses = start.Members.Select(m => Naming.SessionName(start.Council, m.Expert)).ToList();
        if (addresses.Distinct(StringComparer.OrdinalIgnoreCase).Count() != addresses.Count)
            throw new ProtocolException("bad_request", "The same expert appears twice.");
        // Two users can each have a council with the same name in their app: on the hub it's one set
        // of addresses, so the first to start it keeps it. Not access control: every console can
        // still follow, stop and talk to any agent.
        var user = _consoles.GetValueOrDefault(console) ?? console.Name;
        if (_store.CouncilOwner(start.Council) is { } owner && !Same(owner.Owner, user))
            throw new ProtocolException("forbidden",
                $"Council {start.Council} on this hub belongs to {owner.Label}. Give your council another name.");
        _store.ClaimCouncil(start.Council, user, console.Name);

        // Members dropped from the council stop being members (only if they aren't running).
        foreach (var gone in _agents.Values.Where(a => Same(a.Council, start.Council) && !addresses.Contains(a.Address, StringComparer.OrdinalIgnoreCase)
                                                      && !AgentStates.IsRunning(a.State)).ToList())
        {
            _agents.Remove(gone.Address);
            _store.DeleteAgent(gone.Address);
        }

        var started = new List<string>();
        foreach (var m in start.Members)
        {
            var address = Naming.SessionName(start.Council, m.Expert);
            _agents.TryGetValue(address, out var existing);
            if (existing is not null && AgentStates.IsRunning(existing.State))
                continue; // already running: Start only opens the missing members (an address can't run twice)
            var startIt = start.StartOnly is null || start.StartOnly.Contains(m.Expert, StringComparer.OrdinalIgnoreCase);
            if (!startIt)
            {
                // Registered (so it can be listed and receive queued messages), not started.
                var registered = new AgentRow(address, start.Council, m.Expert, m.Node, m.IsCoordinator, m.Description,
                    existing?.SessionId ?? m.SessionId, existing?.State ?? AgentStates.Stopped, existing?.Detail, Now);
                _agents[address] = registered;
                _store.UpsertAgent(registered);
                continue;
            }
            var row = new AgentRow(address, start.Council, m.Expert, m.Node, m.IsCoordinator, m.Description, m.SessionId,
                AgentStates.Starting, m.Resume ? "resuming" : null, Now);
            _agents[address] = row;
            _store.UpsertAgent(row);
            Broadcast(Envelope.Create(MessageTypes.AgentState, ToState(row)));

            var withPrompt = m.IsCoordinator || start.Members.Count == 1;
            var spec = new AgentSpec(address, start.Council, m.Expert, m.ExpertFolder, m.SessionId, m.Resume, m.Model, m.Effort,
                m.WorkDir, m.LlmProfile, m.Instructions, withPrompt ? start.InitialPrompt : null);
            if (!_nodes[m.Node].TrySend(Envelope.Create(MessageTypes.AgentStart, spec, council: start.Council, to: address)))
            {
                // The node's connection was dropped: nothing will report this agent, don't leave it "starting".
                SetState(row, AgentStates.Failed, row.SessionId, $"node {m.Node} disconnected before the start");
                continue;
            }
            started.Add(address);
        }
        _store.Audit(console.Name, "council.start", start.Council, detail: started.Count == 0 ? "nothing to start" : string.Join(", ", started));
        console.TrySend(e.Reply(MessageTypes.Ack, new AckBody(e.Id)));
    }

    private void OnAgentStop(IPeer console, Envelope e)
    {
        var stop = e.BodyAs<AgentStopBody>();
        if (!_agents.TryGetValue(stop.Address, out var agent)) throw new ProtocolException("not_found", $"Unknown agent '{stop.Address}'.");
        if (!_nodes.TryGetValue(agent.Node, out var node)) throw new ProtocolException("node_offline", $"Node '{agent.Node}' is offline.");
        node.TrySend(Envelope.Create(MessageTypes.AgentStop, stop, council: agent.Council, to: agent.Address));
        _store.Audit(console.Name, "agent.stop", agent.Council, agent.Address);
        console.TrySend(e.Reply(MessageTypes.Ack, new AckBody(e.Id)));
    }

    private void OnHumanSay(IPeer console, Envelope e)
    {
        var say = e.BodyAs<HumanSayBody>();
        if (!_agents.TryGetValue(say.To, out var to)) throw new ProtocolException("not_found", $"Unknown agent '{say.To}'.");
        if (string.IsNullOrWhiteSpace(say.Text)) throw new ProtocolException("bad_request", "Empty message.");
        if (say.Text.Length > _options.MaxMessageChars) throw new ProtocolException("too_large", "Message too long.");
        var row = new MessageRow(e.Id, to.Council, HumanSender, to.Address, say.Text, null, true, MessageStatus.Queued, null, Now, null);
        if (!_store.MessageExists(row.Id))
        {
            _store.InsertMessage(row);
            Broadcast(Envelope.Create(MessageTypes.MsgRouted, row.ToRouted(), council: row.Council));
            TryDeliver(row);
        }
        console.TrySend(e.Reply(MessageTypes.Ack, new AckBody(e.Id)));
    }

    private void OnNodeEnroll(IPeer console, Envelope e)
    {
        var enroll = e.BodyAs<NodeEnrollBody>();
        if (!Naming.IsValid(enroll.Node)) throw new ProtocolException("bad_request", $"Invalid node name '{enroll.Node}'.");
        var token = Tokens.New();
        _store.SetNodeToken(enroll.Node, Tokens.Hash(token));
        if (_nodes.TryGetValue(enroll.Node, out var connected)) connected.Close("token rotated");
        _store.Audit(console.Name, "node.enroll", subject: enroll.Node);
        console.TrySend(e.Reply(MessageTypes.NodeEnrolled, new NodeEnrolledBody(enroll.Node, token)));
        Broadcast(Envelope.Create(MessageTypes.NodeStatus, NodeInfoFor(enroll.Node)));
    }

    // ---------------------------------------------------------------- delivery

    private const string DeliverPrefix = "d-";

    private void TryDeliver(MessageRow m)
    {
        if (m.Status != MessageStatus.Queued || _inFlight.ContainsKey(m.Id)) return;
        if (!_agents.TryGetValue(m.To, out var target) || !AgentStates.IsRunning(target.State)) return;
        if (!_nodes.TryGetValue(target.Node, out var node)) return;
        var deliver = new Envelope
        {
            Id = DeliverPrefix + m.Id,
            Type = MessageTypes.AgentDeliver,
            Council = m.Council,
            To = m.To,
            Body = System.Text.Json.JsonSerializer.SerializeToElement(
                new DeliverBody(m.Id, m.From, m.To, m.Text, m.Task, m.FromHuman), MeshJson.Options),
        };
        if (node.TrySend(deliver)) _inFlight[m.Id] = node.Name;
    }

    private void FlushQueue(AgentRow agent)
    {
        foreach (var m in _store.QueuedFor(agent.Address)) TryDeliver(m);
    }

    private void DropInFlight(string node)
    {
        foreach (var id in _inFlight.Where(kv => Same(kv.Value, node)).Select(kv => kv.Key).ToList()) _inFlight.Remove(id);
    }

    private bool WithinRate(string sender)
    {
        var now = _clock.GetUtcNow();
        if (!_sends.TryGetValue(sender, out var times)) _sends[sender] = times = new Queue<DateTimeOffset>();
        while (times.Count > 0 && now - times.Peek() > TimeSpan.FromMinutes(1)) times.Dequeue();
        if (times.Count >= _options.MaxMessagesPerMinute) return false;
        times.Enqueue(now);
        return true;
    }

    // ---------------------------------------------------------------- helpers

    private AgentRow Owned(IPeer node, string address)
    {
        if (!_agents.TryGetValue(address, out var agent) || !Same(agent.Node, node.Name))
            throw new ProtocolException("forbidden", $"Agent '{address}' is not hosted by node {node.Name}.");
        return agent;
    }

    private void SetState(AgentRow agent, string state, Guid? sessionId, string? detail)
    {
        var row = agent with { State = state, SessionId = sessionId, Detail = detail, UpdatedAt = Now };
        _agents[row.Address] = row;
        _store.UpsertAgent(row);
        Broadcast(Envelope.Create(MessageTypes.AgentState, ToState(row), council: row.Council));
    }

    private void Broadcast(Envelope e)
    {
        foreach (var c in _consoles.Keys.ToList()) c.TrySend(e);
    }

    internal SnapshotBody Snapshot() => new(
        _store.Nodes().Select(n => NodeInfoFor(n.Name, n)).ToList(),
        _agents.Values.OrderBy(a => a.Address, StringComparer.OrdinalIgnoreCase).Select(ToState).ToList(),
        _store.RecentMessages(_options.SnapshotMessages).Select(m => m.ToRouted()).ToList());

    private NodeInfo NodeInfoFor(string name, NodeRow? row = null)
    {
        row ??= _store.Nodes().FirstOrDefault(n => Same(n.Name, name));
        var online = _nodeInfo.TryGetValue(name, out var live);
        var info = live ?? row?.Info;
        return new NodeInfo(name, online, info?.Machine, info?.Os, info?.NodeVersion, info?.ClaudeVersion,
            online ? Now : row?.LastSeen, info?.Experts ?? []);
    }

    private static AgentStateBody ToState(AgentRow a) => new(a.Address, a.Council, a.Node, a.State, a.SessionId, a.Detail);

    private static void CheckFileName(string name)
    {
        if (!FileName().IsMatch(name))
            throw new ProtocolException("bad_request", "File names: letters, digits, '.', '-', '_' (max 100), no folders.");
    }

    private DateTimeOffset Now => _clock.GetUtcNow();

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private async Task Locked(Action action)
    {
        await _gate.WaitAsync();
        try { action(); }
        finally { _gate.Release(); }
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex FileName();
}
