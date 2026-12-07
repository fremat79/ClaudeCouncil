namespace CouncilMesh.Node.Runtime;

/// <summary>
/// Everything a runtime needs to start one agent, independent of the engine. The instructions
/// file already holds the expert's CLAUDE.md followed by the council protocol.
/// </summary>
public sealed record AgentLaunch(
    string Address,
    string ExpertDir,
    string WorkDir,
    string InstructionsFile,
    string McpConfigFile,
    string? SettingsFile,
    Guid SessionId,
    bool Resume,
    string? Model,
    string? Effort,
    LlmProfile? Llm,
    string? InitialPrompt);

/// <summary>What the agent is doing. <see cref="Kind"/> is one of the protocol's EventKinds, or Busy/Idle.</summary>
public sealed record RuntimeEvent(string Kind, string Text)
{
    public const string Busy = "busy";
    public const string Idle = "idle";
}

/// <summary>
/// An agent engine. The node only needs to start it, give it new user turns, follow what it does
/// and stop it; the engine decides how. Claude Code is the first implementation; another engine
/// (e.g. one driving a local model directly) plugs in here without touching hub, protocol or app.
/// The council tools reach the engine as an MCP server (<see cref="AgentLaunch.McpConfigFile"/>).
/// </summary>
public interface IAgentRuntime : IAsyncDisposable
{
    event Action<RuntimeEvent>? EventRaised;

    /// <summary>The engine's process once started (the node kills orphans left by a crash with it).</summary>
    int? ProcessId { get; }

    Task StartAsync(AgentLaunch launch, CancellationToken ct);

    /// <summary>Adds a user turn. Engines queue it if a turn is running.</summary>
    Task SendAsync(string text, CancellationToken ct);

    /// <summary>Stops the agent; its conversation stays resumable.</summary>
    Task StopAsync(TimeSpan grace);

    /// <summary>Completes when the agent exits; the result is null for a clean exit, otherwise the error.</summary>
    Task<string?> Completion { get; }
}
