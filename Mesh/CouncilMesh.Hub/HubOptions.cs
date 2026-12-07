namespace CouncilMesh.Hub;

/// <summary>The "Hub" section of appsettings.json (or CouncilMesh environment overrides).</summary>
public sealed class HubOptions
{
    /// <summary>Folder for hub.db; relative paths are resolved against the hub's folder.</summary>
    public string DataDir { get; set; } = "data";

    /// <summary>
    /// SHA-256 hashes (hex) of the tokens consoles authenticate with. Generate one with
    /// <c>CouncilMesh.Hub new-token</c>: the token goes into the app's settings, the hash here.
    /// </summary>
    public List<string> ConsoleTokenHashes { get; set; } = [];

    /// <summary>Messages an agent may send per minute before further ones are rejected (loop guard).</summary>
    public int MaxMessagesPerMinute { get; set; } = 30;

    /// <summary>Longest message text accepted, in characters.</summary>
    public int MaxMessageChars { get; set; } = 64 * 1024;

    /// <summary>Largest file accepted in a council's shared area, in bytes.</summary>
    public int MaxFileBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>How many recent messages a console receives when it connects.</summary>
    public int SnapshotMessages { get; set; } = 200;
}
