using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ClaudeCouncilManager.ViewModels;
using CouncilMesh.Core.Protocol;

namespace ClaudeCouncilManager.Services;

/// <summary>The hub answered with an error: it refused the request and changed nothing.</summary>
public sealed class HubRejectedException(string message) : InvalidOperationException(message);

/// <summary>One line of a network council's console: something an agent did or a message.</summary>
public sealed record ConsoleEntry(DateTimeOffset At, string Agent, string Kind, string Text, string? To = null)
{
    /// <summary>The expert part of the address ("LEAD" for "REL.LEAD"); the user shows as "you".</summary>
    public string Who => Short(Agent);

    public string? ToWho => To is null ? null : Short(To);

    public string Time => At.ToLocalTime().ToString("HH:mm:ss");

    private static string Short(string address) => address.Contains('.') ? address[(address.IndexOf('.') + 1)..] : address;
}

/// <summary>
/// The app's connection to the Council Mesh hub (network councils): it reconnects on its own,
/// mirrors the hub's view (nodes, agents, recent messages) and keeps each network council's
/// console log. Everything it exposes changes on the UI thread.
/// </summary>
public sealed class HubConnection : ObservableObject
{
    private const int MaxEntriesPerCouncil = 3000;
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly Dispatcher _ui = Application.Current.Dispatcher;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Envelope>> _pending = new();
    private readonly Dictionary<string, AgentStateBody> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ObservableCollection<ConsoleEntry>> _logs = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _loop;
    private volatile EnvelopeSocket? _socket;
    private string _status = "Not configured: set the hub in the Settings tab.";
    private bool _isConnected;

    public ObservableCollection<NodeInfo> Nodes { get; } = new();

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set => SetProperty(ref _isConnected, value);
    }

    private bool _isConfigured;

    /// <summary>A hub address and token are set (network councils are possible).</summary>
    public bool IsConfigured
    {
        get => _isConfigured;
        private set => SetProperty(ref _isConfigured, value);
    }

    /// <summary>Raised (on the UI thread) when nodes or agent states change.</summary>
    public event Action? StateChanged;

    public AgentStateBody? Agent(string address) => _agents.GetValueOrDefault(address);

    public bool IsRunning(string address) => _agents.TryGetValue(address, out var a) && AgentStates.IsRunning(a.State);

    /// <summary>The agents the hub knows for a council (also members since removed, while they run).</summary>
    public IReadOnlyList<AgentStateBody> AgentsOf(string council)
        => _agents.Values.Where(a => string.Equals(a.Council, council, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>The councils the hub has agents for, this user's or anybody else's.</summary>
    public IEnumerable<string> CouncilNames => _agents.Values.Select(a => a.Council).Distinct(StringComparer.OrdinalIgnoreCase);

    public NodeInfo? Node(string name) => Nodes.FirstOrDefault(n => string.Equals(n.Node, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The console log of a council (created empty on first use).</summary>
    public ObservableCollection<ConsoleEntry> Log(string council)
    {
        if (!_logs.TryGetValue(council, out var log)) _logs[council] = log = new ObservableCollection<ConsoleEntry>();
        return log;
    }

    // ---------------------------------------------------------------- connection

    /// <summary>(Re)connects with these settings; an empty URL or token disconnects.</summary>
    public void Configure(string? url, string? token)
    {
        StopLoop();
        IsConfigured = !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(token);
        if (!IsConfigured)
        {
            Status = string.IsNullOrWhiteSpace(url)
                ? "Not configured: set the hub in the Settings tab."
                : "Not connected: paste the hub's console token in the Settings tab and click Connect.";
            StateChanged?.Invoke();
            return;
        }
        token = token!.Trim();
        if (token.Any(ch => ch is < '!' or > '~'))
        {
            Status = "The console token contains characters a token can't have: paste it again.";
            return;
        }
        Uri uri;
        try
        {
            uri = ConsoleUri(url!);
        }
        catch (UriFormatException)
        {
            Status = "Invalid hub address: " + url;
            return;
        }
        _loop = new CancellationTokenSource();
        _ = RunAsync(uri, token, _loop.Token);
    }

    /// <summary>
    /// Ends the current connection at once: its pending requests fail, and its loop, which may
    /// still be unwinding, no longer touches the shared state (a new loop may already own it).
    /// </summary>
    private void StopLoop()
    {
        _loop?.Cancel();
        _loop = null;
        _socket = null;
        FailPending("The hub connection was closed.");
        if (!IsConnected) return;
        IsConnected = false;
        StateChanged?.Invoke();
    }

    private void FailPending(string reason)
    {
        foreach (var id in _pending.Keys)
            if (_pending.TryRemove(id, out var w)) w.TrySetException(new InvalidOperationException(reason));
    }

    /// <summary>hub.company.local:7480, http(s)://… or ws(s)://… → ws(s)://…/ws/console.</summary>
    public static Uri ConsoleUri(string url)
    {
        var u = url.Trim().TrimEnd('/');
        if (!u.Contains("://", StringComparison.Ordinal)) u = "ws://" + u;
        var b = new UriBuilder(u);
        b.Scheme = b.Scheme switch { "http" => "ws", "https" => "wss", var s => s };
        if (b.Scheme is not ("ws" or "wss")) throw new UriFormatException("Use ws://, wss://, http:// or https://.");
        b.Path = b.Path.TrimEnd('/') + "/ws/console";
        return b.Uri;
    }

    /// <summary>
    /// Connects and reconnects until <paramref name="stop"/>. Runs on the UI thread (started there);
    /// once stopped it changes nothing, since <see cref="Configure"/> may have started a new loop.
    /// </summary>
    private async Task RunAsync(Uri uri, string token, CancellationToken stop)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!stop.IsCancellationRequested)
        {
            Status = "Connecting to " + uri.Authority + "…";
            EnvelopeSocket? current = null;
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
                using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    connectTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                    await ws.ConnectAsync(uri, connectTimeout.Token);
                }
                await using var socket = new EnvelopeSocket(ws);
                var hello = Envelope.Create(MessageTypes.ConsoleHello,
                    new ConsoleHelloBody(Environment.UserName, Environment.MachineName, AppVersion));
                await socket.SendAsync(hello, stop);
                current = socket;
                _socket = socket;
                backoff = TimeSpan.FromSeconds(1);

                while (await socket.ReceiveAsync(stop) is { } e)
                {
                    if (e.Corr is { } corr && _pending.TryRemove(corr, out var waiting)) waiting.TrySetResult(e);
                    await _ui.InvokeAsync(() => { if (!stop.IsCancellationRequested) Apply(e, hello.Id); });
                }
                if (!stop.IsCancellationRequested) Status = "The hub closed the connection; reconnecting…";
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Anything else is retried too: a loop that dies silently would leave "Connecting…" forever.
                if (stop.IsCancellationRequested) break;
                var reason = ex.Message.Contains("401") ? "the hub refused the token" : ex.Message;
                Status = $"Not connected ({reason}). Retrying in {backoff.TotalSeconds:0} s…";
            }
            finally
            {
                if (ReferenceEquals(_socket, current)) _socket = null;
                if (!stop.IsCancellationRequested)
                {
                    FailPending("The hub connection dropped.");
                    IsConnected = false;
                    StateChanged?.Invoke();
                }
            }
            try { await Task.Delay(backoff, stop); }
            catch (OperationCanceledException) { break; }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private static string AppVersion =>
        typeof(HubConnection).Assembly.GetName().Version?.ToString() ?? "0";

    // ---------------------------------------------------------------- requests

    /// <summary>Sends and waits for the hub's answer; an error answer becomes an exception with its message.</summary>
    public async Task<Envelope> RequestAsync(Envelope e, TimeSpan? timeout = null)
    {
        var socket = _socket ?? throw new InvalidOperationException("Not connected to the hub: " + Status);
        var waiting = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[e.Id] = waiting;
        try
        {
            await socket.SendAsync(e);
            var reply = await waiting.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(20));
            if (reply.Type == MessageTypes.Error) throw new HubRejectedException(reply.BodyAs<ErrorBody>().Message);
            return reply;
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The hub didn't answer in time.");
        }
        catch (WebSocketException ex)
        {
            throw new InvalidOperationException("The hub connection dropped: " + ex.Message);
        }
        finally
        {
            _pending.TryRemove(e.Id, out _);
        }
    }

    public Task StartCouncilAsync(CouncilStartBody start)
        => RequestAsync(Envelope.Create(MessageTypes.CouncilStart, start, council: start.Council));

    public Task StopAgentAsync(string address)
        => RequestAsync(Envelope.Create(MessageTypes.AgentStop, new AgentStopBody(address)));

    public Task SayAsync(string address, string text)
        => RequestAsync(Envelope.Create(MessageTypes.HumanSay, new HumanSayBody(address, text)));

    /// <summary>Creates (or rotates) a node's token; the hub shows it only this once.</summary>
    public async Task<string> EnrollAsync(string node)
        => (await RequestAsync(Envelope.Create(MessageTypes.NodeEnroll, new NodeEnrollBody(node)))).BodyAs<NodeEnrolledBody>().Token;

    // ---------------------------------------------------------------- incoming (UI thread)

    private void Apply(Envelope e, string helloId)
    {
        try
        {
            switch (e.Type)
            {
                case MessageTypes.Snapshot when e.Corr == helloId:
                    var snapshot = e.BodyAs<SnapshotBody>();
                    Nodes.Clear();
                    foreach (var n in snapshot.Nodes.OrderBy(n => n.Node, StringComparer.OrdinalIgnoreCase)) Nodes.Add(n);
                    _agents.Clear();
                    foreach (var a in snapshot.Agents) _agents[a.Address] = a;
                    foreach (var log in _logs.Values) log.Clear();
                    foreach (var m in snapshot.RecentMessages) AddMessage(m, history: true);
                    IsConnected = true;
                    Status = $"Connected to the hub · {Nodes.Count(n => n.Online)} of {Nodes.Count} nodes online";
                    StateChanged?.Invoke();
                    break;
                case MessageTypes.NodeStatus:
                    var node = e.BodyAs<NodeInfo>();
                    var i = Nodes.ToList().FindIndex(n => string.Equals(n.Node, node.Node, StringComparison.OrdinalIgnoreCase));
                    if (i >= 0) Nodes[i] = node;
                    else Nodes.Add(node);
                    Status = $"Connected to the hub · {Nodes.Count(n => n.Online)} of {Nodes.Count} nodes online";
                    StateChanged?.Invoke();
                    break;
                case MessageTypes.AgentState:
                    var s = e.BodyAs<AgentStateBody>();
                    var before = _agents.GetValueOrDefault(s.Address);
                    _agents[s.Address] = s;
                    if (before?.State != s.State)
                        Add(s.Council, new ConsoleEntry(e.Ts, s.Address, "state", s.State + (s.Detail is null ? "" : " — " + s.Detail)));
                    StateChanged?.Invoke();
                    break;
                case MessageTypes.AgentEvent:
                    var ev = e.BodyAs<AgentEventBody>();
                    Add(e.Council ?? ev.Address.Split('.')[0], new ConsoleEntry(e.Ts, ev.Address, ev.Kind, ev.Text));
                    break;
                case MessageTypes.MsgRouted:
                    AddMessage(e.BodyAs<MsgRoutedBody>());
                    break;
            }
        }
        catch (ProtocolException)
        {
            // a malformed envelope from a newer hub: ignore it
        }
    }

    private void AddMessage(MsgRoutedBody m, bool history = false)
    {
        // Live, a message shows once, when it is sent (or refused): its delivery is already in the
        // recipient's stream. The snapshot carries each message once, with its final status.
        if (m.Status == MessageStatus.Delivered && !history) return;
        var text = m.Status == MessageStatus.Rejected ? $"REFUSED ({m.Reason}): {m.Text}" : m.Text;
        Add(m.Council, new ConsoleEntry(m.At, m.From, "message", text, m.To));
    }

    private void Add(string council, ConsoleEntry entry)
    {
        var log = Log(council);
        log.Add(entry);
        while (log.Count > MaxEntriesPerCouncil) log.RemoveAt(0);
    }
}
