using CouncilMesh.Core.Protocol;
using CouncilMesh.Hub;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CouncilMesh.Tests;

/// <summary>
/// The hub's routing rules, with fake connections: council REL has LEAD (coordinator) on node PC
/// and OPS on node SRV.
/// </summary>
public sealed class RouterTests : IDisposable
{
    private sealed class FakePeer(string name) : IPeer
    {
        private readonly List<Envelope> _sent = [];
        public string Name { get; } = name;
        public string? ClosedBecause { get; private set; }

        /// <summary>False: the connection can't keep up and is being dropped.</summary>
        public bool Accepts { get; set; } = true;

        public bool TrySend(Envelope envelope)
        {
            if (!Accepts) return false;
            lock (_sent) _sent.Add(envelope);
            return true;
        }

        public void Close(string reason) => ClosedBecause = reason;

        public List<Envelope> Sent(string type)
        {
            lock (_sent) return _sent.Where(e => e.Type == type).ToList();
        }

        public void Clear()
        {
            lock (_sent) _sent.Clear();
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"councilmesh-test-{Guid.NewGuid():N}.db");
    private readonly HubStore _store;
    private readonly ManualClock _clock = new();
    private readonly Router _router;
    private readonly FakePeer _pc = new("PC");
    private readonly FakePeer _srv = new("SRV");
    private readonly FakePeer _console = new("user@PC");

    public RouterTests()
    {
        _store = new HubStore(_dbPath);
        _store.SetNodeToken("PC", "hash-pc");
        _store.SetNodeToken("SRV", "hash-srv");
        _router = new Router(_store, Options.Create(new HubOptions { MaxMessagesPerMinute = 3 }), NullLogger<Router>.Instance, _clock);
    }

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            try { File.Delete(f); } catch (IOException) { }
    }

    private static NodeHelloBody Hello(string node, params AgentStateBody[] agents)
        => new(node, node, "test", "1.0", "2.1.337", [], agents);

    private static MemberSpec Member(string expert, string node, bool coordinator = false)
        => new(expert, node, expert, coordinator, null, null, null, Guid.NewGuid(), false, null, null, "protocol");

    private async Task StartRelAsync()
    {
        await _router.NodeConnectedAsync(_pc, Hello("PC"));
        await _router.NodeConnectedAsync(_srv, Hello("SRV"));
        await _router.ConsoleConnectedAsync(_console, new ConsoleHelloBody("user", "PC", "1.0"), "hello-1");
        await _router.FromConsoleAsync(_console, Envelope.Create(MessageTypes.CouncilStart,
            new CouncilStartBody("REL", [Member("LEAD", "PC", coordinator: true), Member("OPS", "SRV")], "Ship release 4.2")));
    }

    private static Envelope Send(string from, string to, string text = "hi")
        => Envelope.Create(MessageTypes.MsgSend, new MsgSendBody(from, to, text, null), council: from.Split('.')[0], from: from, to: to);

    [Fact]
    public async Task CouncilStart_StartsEachMemberOnItsNode_PromptOnlyToTheCoordinator()
    {
        await StartRelAsync();

        var lead = Assert.Single(_pc.Sent(MessageTypes.AgentStart)).BodyAs<AgentSpec>();
        var ops = Assert.Single(_srv.Sent(MessageTypes.AgentStart)).BodyAs<AgentSpec>();
        Assert.Equal("REL.LEAD", lead.Address);
        Assert.Equal("Ship release 4.2", lead.InitialPrompt);
        Assert.Equal("REL.OPS", ops.Address);
        Assert.Null(ops.InitialPrompt);
        Assert.Single(_console.Sent(MessageTypes.Ack));
    }

    [Fact]
    public async Task CouncilStart_DoesNotRestartRunningMembers()
    {
        await StartRelAsync();
        _pc.Clear();
        _srv.Clear();

        await _router.FromConsoleAsync(_console, Envelope.Create(MessageTypes.CouncilStart,
            new CouncilStartBody("REL", [Member("LEAD", "PC", coordinator: true), Member("OPS", "SRV")], null)));

        Assert.Empty(_pc.Sent(MessageTypes.AgentStart));
        Assert.Empty(_srv.Sent(MessageTypes.AgentStart));
    }

    [Fact]
    public async Task CouncilStart_StartOnly_RegistersEveryoneButStartsOnlyTheListed()
    {
        await _router.NodeConnectedAsync(_pc, Hello("PC"));
        await _router.NodeConnectedAsync(_srv, Hello("SRV"));
        await _router.ConsoleConnectedAsync(_console, new ConsoleHelloBody("user", "PC", "1.0"), "hello-1");

        await _router.FromConsoleAsync(_console, Envelope.Create(MessageTypes.CouncilStart,
            new CouncilStartBody("REL", [Member("LEAD", "PC", coordinator: true), Member("OPS", "SRV")], null, StartOnly: ["OPS"])));

        Assert.Empty(_pc.Sent(MessageTypes.AgentStart));
        Assert.Single(_srv.Sent(MessageTypes.AgentStart));
        // LEAD is a member (messages to it queue) even though it isn't running.
        await _router.FromNodeAsync(_srv, Send("REL.OPS", "REL.LEAD", "for later"));
        Assert.Single(_srv.Sent(MessageTypes.Ack));
        Assert.Single(_store.QueuedFor("REL.LEAD"));
    }

    [Fact]
    public async Task CouncilStart_WithAnOfflineNode_IsRefused()
    {
        await _router.NodeConnectedAsync(_pc, Hello("PC"));
        await _router.ConsoleConnectedAsync(_console, new ConsoleHelloBody("user", "PC", "1.0"), "hello-1");

        await _router.FromConsoleAsync(_console, Envelope.Create(MessageTypes.CouncilStart,
            new CouncilStartBody("REL", [Member("LEAD", "PC", coordinator: true), Member("OPS", "SRV")], null)));

        Assert.Equal("node_offline", Assert.Single(_console.Sent(MessageTypes.Error)).BodyAs<ErrorBody>().Code);
        Assert.Empty(_pc.Sent(MessageTypes.AgentStart));
    }

    [Fact]
    public async Task Message_IsDeliveredToTheTargetNode_AndTheAckMarksItDelivered()
    {
        await StartRelAsync();
        var send = Send("REL.OPS", "REL.LEAD", "build #42 is green");

        await _router.FromNodeAsync(_srv, send);

        Assert.Equal(send.Id, Assert.Single(_srv.Sent(MessageTypes.Ack)).Corr);
        var deliver = Assert.Single(_pc.Sent(MessageTypes.AgentDeliver));
        var body = deliver.BodyAs<DeliverBody>();
        Assert.Equal(("REL.OPS", "REL.LEAD", "build #42 is green", false), (body.From, body.To, body.Text, body.FromHuman));

        await _router.FromNodeAsync(_pc, deliver.Reply(MessageTypes.Ack, new AckBody(body.MessageId)));

        Assert.Contains(_console.Sent(MessageTypes.MsgRouted), e => e.BodyAs<MsgRoutedBody>().Status == MessageStatus.Delivered);
        Assert.Empty(_store.QueuedFor("REL.LEAD"));
    }

    [Fact]
    public async Task Message_ResentWithTheSameId_IsRoutedOnce()
    {
        await StartRelAsync();
        var send = Send("REL.OPS", "REL.LEAD");

        await _router.FromNodeAsync(_srv, send);
        await _router.FromNodeAsync(_srv, send);

        Assert.Single(_pc.Sent(MessageTypes.AgentDeliver));
        Assert.Equal(2, _srv.Sent(MessageTypes.Ack).Count);
    }

    [Fact]
    public async Task A_Node_CannotSpeakForAnAgentItDoesNotHost()
    {
        await StartRelAsync();

        await _router.FromNodeAsync(_pc, Send("REL.OPS", "REL.LEAD"));

        Assert.Equal("forbidden", Assert.Single(_pc.Sent(MessageTypes.Error)).BodyAs<ErrorBody>().Code);
        Assert.Empty(_pc.Sent(MessageTypes.AgentDeliver));
    }

    [Fact]
    public async Task Messages_StayInsideTheCouncil()
    {
        await StartRelAsync();
        await _router.FromConsoleAsync(_console, Envelope.Create(MessageTypes.CouncilStart,
            new CouncilStartBody("OTHER", [Member("SPY", "PC")], null)));

        await _router.FromNodeAsync(_srv, Send("REL.OPS", "OTHER.SPY"));

        Assert.Equal("rejected", Assert.Single(_srv.Sent(MessageTypes.Error)).BodyAs<ErrorBody>().Code);
        Assert.Empty(_pc.Sent(MessageTypes.AgentDeliver));
        Assert.Contains(_console.Sent(MessageTypes.MsgRouted), e => e.BodyAs<MsgRoutedBody>().Status == MessageStatus.Rejected);
    }

    [Fact]
    public async Task RateLimit_RejectsTheExcess_UntilAMinutePasses()
    {
        await StartRelAsync();

        for (var i = 0; i < 4; i++) await _router.FromNodeAsync(_srv, Send("REL.OPS", "REL.LEAD", $"#{i}"));
        Assert.Equal(3, _pc.Sent(MessageTypes.AgentDeliver).Count);
        Assert.Single(_srv.Sent(MessageTypes.Error));

        _clock.Now += TimeSpan.FromSeconds(61);
        await _router.FromNodeAsync(_srv, Send("REL.OPS", "REL.LEAD", "later"));
        Assert.Equal(4, _pc.Sent(MessageTypes.AgentDeliver).Count);
    }

    [Fact]
    public async Task Message_ToAStoppedAgent_WaitsUntilItRunsAgain()
    {
        await StartRelAsync();
        await _router.FromNodeAsync(_pc, Envelope.Create(MessageTypes.AgentState,
            new AgentStateBody("REL.LEAD", "REL", "PC", AgentStates.Stopped, null, null)));

        await _router.FromNodeAsync(_srv, Send("REL.OPS", "REL.LEAD", "are you there?"));
        Assert.Empty(_pc.Sent(MessageTypes.AgentDeliver));

        await _router.FromNodeAsync(_pc, Envelope.Create(MessageTypes.AgentState,
            new AgentStateBody("REL.LEAD", "REL", "PC", AgentStates.Idle, null, null)));
        Assert.Equal("are you there?", Assert.Single(_pc.Sent(MessageTypes.AgentDeliver)).BodyAs<DeliverBody>().Text);
    }

    [Fact]
    public async Task Undelivered_Messages_AreResentAfterTheNodeReconnects()
    {
        await StartRelAsync();
        await _router.FromNodeAsync(_srv, Send("REL.OPS", "REL.LEAD", "pending"));
        Assert.Single(_pc.Sent(MessageTypes.AgentDeliver)); // sent, never acked

        await _router.NodeDisconnectedAsync(_pc);
        var pc2 = new FakePeer("PC");
        await _router.NodeConnectedAsync(pc2, Hello("PC", new AgentStateBody("REL.LEAD", "REL", "PC", AgentStates.Idle, null, null)));

        Assert.Equal("pending", Assert.Single(pc2.Sent(MessageTypes.AgentDeliver)).BodyAs<DeliverBody>().Text);
    }

    [Fact]
    public async Task Reconnect_WithoutAnAgent_MarksItStopped()
    {
        await StartRelAsync();
        await _router.NodeDisconnectedAsync(_srv);
        _console.Clear();

        await _router.NodeConnectedAsync(new FakePeer("SRV"), Hello("SRV"));

        Assert.Contains(_console.Sent(MessageTypes.AgentState),
            e => e.BodyAs<AgentStateBody>() is { Address: "REL.OPS", State: AgentStates.Stopped });
    }

    [Fact]
    public async Task HumanSay_IsDeliveredAsFromTheHuman()
    {
        await StartRelAsync();

        await _router.FromConsoleAsync(_console, Envelope.Create(MessageTypes.HumanSay, new HumanSayBody("REL.OPS", "status?")));

        var body = Assert.Single(_srv.Sent(MessageTypes.AgentDeliver)).BodyAs<DeliverBody>();
        Assert.True(body.FromHuman);
        Assert.Equal(Router.HumanSender, body.From);
    }

    [Fact]
    public async Task Nodes_CannotStartCouncils()
    {
        await StartRelAsync();

        await _router.FromNodeAsync(_srv, Envelope.Create(MessageTypes.CouncilStart, new CouncilStartBody("X", [Member("A", "SRV")], null)));

        Assert.Equal("unknown_type", Assert.Single(_srv.Sent(MessageTypes.Error)).BodyAs<ErrorBody>().Code);
    }

    [Fact]
    public async Task SharedFiles_AreScopedToTheCouncil()
    {
        await StartRelAsync();
        var put = Envelope.Create(MessageTypes.FilePut, new FilePutBody("REL.OPS", "report.md", Convert.ToBase64String("ok"u8.ToArray())));
        await _router.FromNodeAsync(_srv, put);

        await _router.FromNodeAsync(_pc, Envelope.Create(MessageTypes.FileGet, new FileGetBody("REL.LEAD", "report.md")));
        Assert.Equal("ok"u8.ToArray(), Convert.FromBase64String(_pc.Sent(MessageTypes.FileResult).Single().BodyAs<FileResultBody>().ContentBase64!));

        await _router.FromNodeAsync(_srv, Envelope.Create(MessageTypes.FileGet, new FileGetBody("REL.OPS", "../hub.db")));
        Assert.Equal("bad_request", Assert.Single(_srv.Sent(MessageTypes.Error)).BodyAs<ErrorBody>().Code);
    }

    [Fact]
    public async Task CouncilStart_NameOwnedByAnotherUser_IsRefused()
    {
        await StartRelAsync();
        _pc.Clear();
        _srv.Clear();
        var bob = new FakePeer("bob@PC2");
        await _router.ConsoleConnectedAsync(bob, new ConsoleHelloBody("bob", "PC2", "1.0"), "hello-2");

        await _router.FromConsoleAsync(bob, Envelope.Create(MessageTypes.CouncilStart,
            new CouncilStartBody("REL", [Member("LEAD", "PC", coordinator: true)], null)));

        Assert.Equal("forbidden", Assert.Single(bob.Sent(MessageTypes.Error)).BodyAs<ErrorBody>().Code);
        Assert.Empty(_pc.Sent(MessageTypes.AgentStart));
    }

    [Fact]
    public async Task CouncilStart_SameUserFromAnotherMachine_IsAllowed()
    {
        await StartRelAsync();
        await _router.FromNodeAsync(_srv, Envelope.Create(MessageTypes.AgentState,
            new AgentStateBody("REL.OPS", "REL", "SRV", AgentStates.Stopped, null, null)));
        _srv.Clear();
        var laptop = new FakePeer("user@LAPTOP");
        await _router.ConsoleConnectedAsync(laptop, new ConsoleHelloBody("user", "LAPTOP", "1.0"), "hello-2");

        await _router.FromConsoleAsync(laptop, Envelope.Create(MessageTypes.CouncilStart,
            new CouncilStartBody("REL", [Member("LEAD", "PC", coordinator: true), Member("OPS", "SRV")], null)));

        Assert.Empty(laptop.Sent(MessageTypes.Error));
        Assert.Single(_srv.Sent(MessageTypes.AgentStart));
    }

    [Fact]
    public async Task NodeHello_CannotClaimAnAgentOfAnotherNode()
    {
        await StartRelAsync();
        _store.SetNodeToken("EVIL", "hash-evil");
        var evil = new FakePeer("EVIL");

        await _router.NodeConnectedAsync(evil, Hello("EVIL", new AgentStateBody("REL.LEAD", "REL", "EVIL", AgentStates.Idle, null, null)));
        await _router.FromNodeAsync(evil, Send("REL.LEAD", "REL.OPS", "from the impostor"));
        await _router.FromNodeAsync(_pc, Send("REL.LEAD", "REL.OPS", "from the real one"));

        Assert.Equal("forbidden", Assert.Single(evil.Sent(MessageTypes.Error)).BodyAs<ErrorBody>().Code);
        Assert.Single(_pc.Sent(MessageTypes.Ack));
    }

    [Fact]
    public async Task CouncilStart_NodeConnectionDropping_MarksTheAgentFailed()
    {
        await _router.NodeConnectedAsync(_pc, Hello("PC"));
        await _router.NodeConnectedAsync(_srv, Hello("SRV"));
        await _router.ConsoleConnectedAsync(_console, new ConsoleHelloBody("user", "PC", "1.0"), "hello-1");
        _srv.Accepts = false;

        await _router.FromConsoleAsync(_console, Envelope.Create(MessageTypes.CouncilStart,
            new CouncilStartBody("REL", [Member("LEAD", "PC", coordinator: true), Member("OPS", "SRV")], null)));

        var last = _console.Sent(MessageTypes.AgentState).Select(e => e.BodyAs<AgentStateBody>()).Last(s => s.Address == "REL.OPS");
        Assert.Equal(AgentStates.Failed, last.State);
    }
}