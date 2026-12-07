using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CouncilMesh.Core;
using Microsoft.Extensions.Options;

namespace CouncilMesh.Node;

/// <summary>Resolved paths and facts about this node, computed once at startup.</summary>
public sealed partial class NodeContext
{
    public NodeOptions Options { get; }
    public string ExpertsRoot { get; }
    public string RuntimeDir { get; }
    public string DefaultWorkDir { get; }

    /// <summary>The node's name (Node:Name, or the machine name).</summary>
    public string Name { get; }

    /// <summary>CLAUDE_CONFIG_DIR for the sessions, resolved; null = the service user's ~/.claude.</summary>
    public string? ClaudeConfigDir { get; }

    /// <summary>The local pipe the agents' MCP bridges use to reach this node (random per start).</summary>
    public string PipeName { get; }

    public string NodeVersion { get; } =
        typeof(NodeContext).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    private readonly Lazy<string?> _claudeVersion;
    public string? ClaudeVersion => _claudeVersion.Value;

    public NodeContext(IOptions<NodeOptions> options)
    {
        Options = options.Value;
        ExpertsRoot = Full(Options.ExpertsRoot);
        RuntimeDir = Full(Options.RuntimeDir);
        DefaultWorkDir = Full(Options.DefaultWorkDir);
        Name = Naming.IsValid(Options.Name) ? Options.Name : Naming.Sanitize(Environment.MachineName);
        ClaudeConfigDir = string.IsNullOrWhiteSpace(Options.ClaudeConfigDir) ? null : Full(Options.ClaudeConfigDir);
        PipeName = "councilmesh-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        _claudeVersion = new Lazy<string?>(() => ReadClaudeVersion(Options.ClaudePath));
    }

    public static string Full(string path)
        => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path));

    /// <summary>Whether Claude Code still has the transcript of <paramref name="sessionId"/> (so --resume can work).</summary>
    public bool TranscriptExists(Guid sessionId)
    {
        var configDir = ClaudeConfigDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        var projects = Path.Combine(configDir, "projects");
        var file = sessionId + ".jsonl";
        try
        {
            return Directory.Exists(projects) && Directory.EnumerateDirectories(projects).Any(d => File.Exists(Path.Combine(d, file)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? ReadClaudeVersion(string claudePath)
    {
        try
        {
            var psi = new ProcessStartInfo(claudePath, "--version")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(15_000)) { p.Kill(true); return null; }
            return VersionPattern().Match(output) is { Success: true } m ? m.Value : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex VersionPattern();
}
