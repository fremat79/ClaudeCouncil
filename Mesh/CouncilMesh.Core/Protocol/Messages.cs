namespace CouncilMesh.Core.Protocol;

/// <summary>Envelope types. Arrows show who sends them (C = console, H = hub, N = node).</summary>
public static class MessageTypes
{
    // Connection
    public const string NodeHello = "node.hello";         // N→H, first message of a node connection
    public const string ConsoleHello = "console.hello";   // C→H, first message of a console connection
    public const string Snapshot = "hub.snapshot";        // H→C, reply to console.hello
    public const string NodeStatus = "node.status";       // H→C, a node came online / went offline / changed
    public const string NodeEnroll = "node.enroll";       // C→H, create (or rotate) a node's token
    public const string NodeEnrolled = "node.enrolled";   // H→C, the token, shown once

    // Agents
    public const string CouncilStart = "council.start";   // C→H, start (or resume) a council's members
    public const string AgentStart = "agent.start";       // H→N
    public const string AgentStop = "agent.stop";         // C→H→N
    public const string AgentState = "agent.state";       // N→H→C
    public const string AgentEvent = "agent.event";       // N→H→C, what an agent is doing (text, tools, results)

    // Messages between agents (and from the human)
    public const string MsgSend = "msg.send";             // N→H, an agent called send_message
    public const string HumanSay = "human.say";           // C→H, the user writes to an agent
    public const string AgentDeliver = "agent.deliver";   // H→N, inject a message into an agent; the node acks it
    public const string MsgRouted = "msg.routed";         // H→C, a message was queued / delivered / rejected

    // Requests answered with a result (corr = request id)
    public const string MembersList = "members.list";     // N→H, an agent called list_members
    public const string MembersResult = "members.result"; // H→N
    public const string FilePut = "file.put";             // N→H
    public const string FileGet = "file.get";             // N→H
    public const string FileResult = "file.result";       // H→N

    public const string Ack = "ack";
    public const string Error = "error";
}

public static class AgentStates
{
    public const string Starting = "starting";
    public const string Idle = "idle";       // running, waiting for input
    public const string Busy = "busy";       // running a turn
    public const string Stopped = "stopped";
    public const string Failed = "failed";

    public static bool IsRunning(string state) => state is Starting or Idle or Busy;
}

public static class EventKinds
{
    public const string Assistant = "assistant"; // text the agent wrote
    public const string Tool = "tool";           // a tool call (name + short input)
    public const string Result = "result";       // a turn ended
    public const string Denied = "denied";       // a tool call was denied by the permission rules
    public const string Inbound = "inbound";     // a message was injected into the agent
    public const string Error = "error";         // the runtime reported an error (stderr, crash)
}

/// <summary>An expert folder found under a node's experts root.</summary>
public sealed record ExpertInfo(
    string Folder, string Name, string? Description, string? Color, string? Model, string? Effort,
    bool IsCoordinator, bool HasClaudeMd, IReadOnlyList<string> Skills);

public sealed record NodeHelloBody(
    string Node, string Machine, string Os, string NodeVersion, string? ClaudeVersion,
    IReadOnlyList<ExpertInfo> Experts, IReadOnlyList<AgentStateBody> Agents);

public sealed record NodeInfo(
    string Node, bool Online, string? Machine, string? Os, string? NodeVersion, string? ClaudeVersion,
    DateTimeOffset? LastSeen, IReadOnlyList<ExpertInfo> Experts);

public sealed record ConsoleHelloBody(string User, string Machine, string AppVersion);

public sealed record SnapshotBody(
    IReadOnlyList<NodeInfo> Nodes, IReadOnlyList<AgentStateBody> Agents, IReadOnlyList<MsgRoutedBody> RecentMessages);

public sealed record NodeEnrollBody(string Node);
public sealed record NodeEnrolledBody(string Node, string Token);

/// <summary>One member of a council being started, as the console describes it.</summary>
/// <param name="ExpertFolder">The expert's folder name under the node's experts root.</param>
/// <param name="Instructions">The council protocol for this member (the node prepends the expert's CLAUDE.md).</param>
/// <param name="WorkDir">Where the session starts; null = the node's configured folder for this expert.</param>
public sealed record MemberSpec(
    string Expert, string Node, string ExpertFolder, bool IsCoordinator, string? Description,
    string? Model, string? Effort, Guid SessionId, bool Resume, string? WorkDir, string? LlmProfile,
    string Instructions);

/// <summary>Registers the council's members and starts those not running.</summary>
/// <param name="Members">Every member: the hub forgets members not listed (unless running), so list_members and routing see the whole council.</param>
/// <param name="StartOnly">Expert names to start; null = every member. The others are registered, stopped.</param>
public sealed record CouncilStartBody(string Council, IReadOnlyList<MemberSpec> Members, string? InitialPrompt,
    IReadOnlyList<string>? StartOnly = null);

/// <summary>What a node needs to start one agent.</summary>
public sealed record AgentSpec(
    string Address, string Council, string Expert, string ExpertFolder, Guid SessionId, bool Resume,
    string? Model, string? Effort, string? WorkDir, string? LlmProfile, string Instructions, string? InitialPrompt);

public sealed record AgentStopBody(string Address);

public sealed record AgentStateBody(string Address, string Council, string Node, string State, Guid? SessionId, string? Detail);

public sealed record AgentEventBody(string Address, string Kind, string Text);

public sealed record MsgSendBody(string From, string To, string Text, string? Task);

public sealed record HumanSayBody(string To, string Text);

public sealed record DeliverBody(string MessageId, string From, string To, string Text, string? Task, bool FromHuman);

public sealed record MsgRoutedBody(
    string MessageId, string Council, string From, string To, string Text, string? Task,
    string Status, string? Reason, DateTimeOffset At);

public static class MessageStatus
{
    public const string Queued = "queued";
    public const string Delivered = "delivered";
    public const string Rejected = "rejected";
}

public sealed record MembersListBody(string Address);
public sealed record MemberInfo(string Address, string Expert, string Node, bool IsCoordinator, string? Description, string State);
public sealed record MembersResultBody(IReadOnlyList<MemberInfo> Members);

public sealed record FilePutBody(string Address, string Name, string ContentBase64);
public sealed record FileGetBody(string Address, string Name);
public sealed record FileResultBody(string Name, string? ContentBase64, long Size);

public sealed record AckBody(string Id);
public sealed record ErrorBody(string Code, string Message);
