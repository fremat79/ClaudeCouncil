namespace CouncilMesh.Node;

/// <summary>The "Node" section of appsettings.json (environment overrides: CouncilMesh__Node__Token, …).</summary>
public sealed class NodeOptions
{
    /// <summary>This node's name, as enrolled on the hub (e.g. JENKINS01).</summary>
    public string Name { get; set; } = Environment.MachineName;

    /// <summary>The hub, e.g. wss://hub.company.local:7480 (ws:// only for local tests).</summary>
    public string HubUrl { get; set; } = "ws://localhost:7480";

    /// <summary>The node token the console got when enrolling this node. Prefer the environment variable.</summary>
    public string Token { get; set; } = "";

    /// <summary>Folder holding the expert folders (a clone of the experts' git repository).</summary>
    public string ExpertsRoot { get; set; } = "experts";

    /// <summary>Where sessions start when neither the council nor <see cref="ExpertWorkDirs"/> says otherwise.</summary>
    public string DefaultWorkDir { get; set; } = "work";

    /// <summary>Per-expert working folder on this machine (expert folder name → path), e.g. OPS → /var/lib/jenkins.</summary>
    public Dictionary<string, string> ExpertWorkDirs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Generated files (instructions, MCP config) per council; relative to the node's folder.</summary>
    public string RuntimeDir { get; set; } = "runtime";

    /// <summary>The claude executable (native install).</summary>
    public string ClaudePath { get; set; } = "claude";

    /// <summary>
    /// CLAUDE_CONFIG_DIR for the sessions. Set it on a machine where the service user also uses Claude
    /// Code: otherwise sessions inherit that user's skills, plugins and settings.
    /// </summary>
    public string? ClaudeConfigDir { get; set; }

    /// <summary>Always dontAsk in v1: agents act only within their settings.json allow rules.</summary>
    public string PermissionMode { get; set; } = "dontAsk";

    public string DefaultLlmProfile { get; set; } = "default";

    /// <summary>Model endpoints (name → profile). "default" with no values = Claude Code's own login.</summary>
    public Dictionary<string, LlmProfile> LlmProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Which model endpoint a session uses. Empty = Claude Code's own authentication (claude.ai or
/// ANTHROPIC_API_KEY of the service user). With BaseUrl: a gateway or a local server that speaks
/// the Anthropic Messages API (e.g. LiteLLM, Ollama).
/// </summary>
public sealed class LlmProfile
{
    public string? BaseUrl { get; set; }
    public string? AuthToken { get; set; }
    public string? ApiKey { get; set; }

    /// <summary>Model for the session (overrides the expert's model) and for Claude Code's model aliases.</summary>
    public string? Model { get; set; }

    /// <summary>Turns off telemetry, error reporting and update checks (recommended with a local model).</summary>
    public bool DisableNonessentialTraffic { get; set; }

    /// <summary>Extra environment variables for the session.</summary>
    public Dictionary<string, string> Env { get; set; } = [];

    public IEnumerable<KeyValuePair<string, string?>> Environment()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl)) yield return new("ANTHROPIC_BASE_URL", BaseUrl);
        if (!string.IsNullOrWhiteSpace(AuthToken)) yield return new("ANTHROPIC_AUTH_TOKEN", AuthToken);
        if (!string.IsNullOrWhiteSpace(ApiKey)) yield return new("ANTHROPIC_API_KEY", ApiKey);
        if (!string.IsNullOrWhiteSpace(Model))
        {
            yield return new("ANTHROPIC_MODEL", Model);
            yield return new("ANTHROPIC_DEFAULT_OPUS_MODEL", Model);
            yield return new("ANTHROPIC_DEFAULT_SONNET_MODEL", Model);
            yield return new("ANTHROPIC_DEFAULT_HAIKU_MODEL", Model);
        }
        if (DisableNonessentialTraffic) yield return new("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "1");
        foreach (var kv in Env) yield return new(kv.Key, kv.Value);
    }
}
