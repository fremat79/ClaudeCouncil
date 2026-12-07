using System.Text.Json;

namespace CouncilMesh.Node.Bridge;

/// <summary>
/// The local link between an agent's MCP server ("CouncilMesh.Node mcp", started by Claude Code)
/// and the node service: one JSON object per line over a named pipe that only the node's user can
/// open. Every request carries the agent's address and the token the node generated for it, so a
/// session can only act as itself.
/// </summary>
public sealed record BridgeRequest(int Id, string Agent, string Token, string Method, JsonElement? Args);

public sealed record BridgeReply(int Id, bool Ok, string Text);

public static class BridgeMethods
{
    public const string SendMessage = "send_message";
    public const string ListMembers = "list_members";
    public const string PutFile = "put_file";
    public const string GetFile = "get_file";
}

/// <summary>Environment variables the node puts in each agent's MCP configuration.</summary>
public static class BridgeEnv
{
    public const string Pipe = "COUNCILMESH_PIPE";
    public const string Agent = "COUNCILMESH_AGENT";
    public const string Token = "COUNCILMESH_TOKEN";
}
