using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeCouncilManager.Services;

/// <summary>
/// Claude Code keeps each conversation as <c>~\.claude\projects\&lt;encoded start folder&gt;\&lt;session id&gt;.jsonl</c>.
/// Checking for that file tells whether a session can still be reopened with <c>--resume</c>;
/// reading it tells which council member it belongs to (the <c>--name</c> it was started with).
/// </summary>
public static class SessionHistory
{
    private static readonly string ProjectsRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");

    // A conversation started without --name has no agent-name entry near the top.
    private const int NameSearchLines = 200;
    // Session metadata entries are one short line; anything longer is conversation content.
    private const int MetadataMaxLength = 4096;
    private const int TitleLength = 100;

    public static bool Exists(Guid sessionId)
    {
        var file = sessionId.ToString() + ".jsonl";
        try
        {
            // The folder name encodes the start folder; searching all of them avoids re-deriving it.
            return Directory.Exists(ProjectsRoot)
                   && Directory.EnumerateDirectories(ProjectsRoot).Any(d => File.Exists(Path.Combine(d, file)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The runs of <paramref name="councilName"/> whose conversations Claude Code still keeps for
    /// <paramref name="workingFolder"/>, newest first. The current run is made of the
    /// <paramref name="currentIds"/> the app launched last; earlier runs are rebuilt from the
    /// transcripts (see <see cref="GroupIntoRuns"/>).
    /// </summary>
    public static IReadOnlyList<CouncilRun> CouncilRuns(string workingFolder, string councilName, IReadOnlySet<Guid> currentIds)
    {
        var dir = Path.Combine(ProjectsRoot, Regex.Replace(Path.TrimEndingDirectorySeparator(workingFolder), "[^A-Za-z0-9]", "-"));
        if (!Directory.Exists(dir)) return [];

        var conversations = Directory.EnumerateFiles(dir, "*.jsonl")
            .Select(f => ReadConversation(f, councilName))
            .OfType<CouncilConversation>()
            .ToList();
        var runs = GroupIntoRuns(conversations.Where(c => !currentIds.Contains(c.Id))).ToList();
        var current = conversations.Where(c => currentIds.Contains(c.Id)).ToList();
        if (current.Count > 0) runs.Add(new CouncilRun(current, IsCurrent: true));
        return runs.OrderByDescending(r => r.StartedUtc).ToList();
    }

    /// <summary>
    /// Members don't write a transcript until their first message, which can come minutes after
    /// the Start, so runs can't be told apart by time alone. In start order, a run collects the
    /// conversations of different experts; the same expert again means the next run began.
    /// </summary>
    private static IEnumerable<CouncilRun> GroupIntoRuns(IEnumerable<CouncilConversation> conversations)
    {
        var run = new List<CouncilConversation>();
        foreach (var c in conversations.OrderBy(c => c.StartedUtc))
        {
            if (run.Any(r => string.Equals(r.ExpertName, c.ExpertName, StringComparison.OrdinalIgnoreCase)))
            {
                yield return new CouncilRun(run, IsCurrent: false);
                run = new List<CouncilConversation>();
            }
            run.Add(c);
        }
        if (run.Count > 0) yield return new CouncilRun(run, IsCurrent: false);
    }

    /// <summary>
    /// The conversation in <paramref name="file"/> if it was started as <c>COUNCIL.EXPERT</c>.
    /// Claude Code records that --name as both agent name and title, so only a different title
    /// (given with /rename) counts as the conversation's own name.
    /// </summary>
    private static CouncilConversation? ReadConversation(string file, string councilName)
    {
        if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var id)) return null;
        var prefix = councilName + ".";
        string? sessionName = null, autoTitle = null, prompt = null, peerPrompt = null;
        var titles = new List<string>();
        DateTime? started = null;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lineNo = 0;
            while (reader.ReadLine() is { } line)
            {
                lineNo++;
                switch (Metadata(line))
                {
                    case ("agent-name", var name):
                        sessionName ??= name;
                        if (sessionName is not null && !sessionName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
                        break;
                    case ("custom-title", { Length: > 0 } title):
                        titles.Add(title);
                        break;
                    case ("ai-title", { Length: > 0 } title):
                        autoTitle = title;
                        break;
                    case (null, _) when started is null || prompt is null:
                        ReadEntry(line, ref started, ref prompt, ref peerPrompt);
                        break;
                }
                if (lineNo == NameSearchLines && sessionName is null) return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (sessionName is null || sessionName.Length <= prefix.Length) return null;

        return new CouncilConversation(
            id,
            ExpertName: sessionName[prefix.Length..],
            Name: titles.LastOrDefault(t => !string.Equals(t, sessionName, StringComparison.OrdinalIgnoreCase)),
            Title: Shorten(autoTitle ?? prompt ?? peerPrompt),
            StartedUtc: started ?? File.GetCreationTimeUtc(file),
            LastActivityUtc: File.GetLastWriteTimeUtc(file));
    }

    /// <summary>
    /// Picks up the first timestamp and the first prompt: what the user typed, or else the first
    /// message from another member (how a member's conversation usually starts).
    /// </summary>
    private static void ReadEntry(string line, ref DateTime? started, ref string? prompt, ref string? peerPrompt)
    {
        var isUser = line.Contains("\"type\":\"user\"", StringComparison.Ordinal);
        if (started is not null && !isUser) return;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (started is null && root.TryGetProperty("timestamp", out var ts) && ts.TryGetDateTime(out var time))
                started = time.ToUniversalTime();
            if (prompt is not null || !isUser || !root.TryGetProperty("type", out var type) || type.GetString() != "user") return;

            if (root.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.Object
                && origin.TryGetProperty("kind", out var kind) && kind.GetString() == "peer")
            {
                if (peerPrompt is null && origin.TryGetProperty("body", out var body)) peerPrompt = body.GetString();
                return;
            }
            if (root.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True) return;
            if (!root.TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var content)) return;

            var text = content.ValueKind == JsonValueKind.String
                ? content.GetString()
                : content.ValueKind == JsonValueKind.Array
                    ? content.EnumerateArray()
                        .Where(p => p.TryGetProperty("type", out var t) && t.GetString() == "text")
                        .Select(p => p.TryGetProperty("text", out var t) ? t.GetString() : null)
                        .FirstOrDefault()
                    : null;
            // Tool results have no text; slash commands and their output come wrapped in <tags>.
            if (!string.IsNullOrWhiteSpace(text) && !text.TrimStart().StartsWith('<')) prompt = text;
        }
        catch (JsonException)
        {
            // A line still being written: the next read gets it whole.
        }
    }

    /// <summary>
    /// The short entries Claude Code writes about the session itself: its --name (agent-name), its
    /// title (custom-title, the --name unless renamed) and the automatic title (ai-title).
    /// (null, null) for any other line.
    /// </summary>
    private static (string? Type, string? Value) Metadata(string line)
    {
        var field = line.Length > MetadataMaxLength ? null
            : line.Contains("\"type\":\"agent-name\"", StringComparison.Ordinal) ? "agentName"
            : line.Contains("\"type\":\"custom-title\"", StringComparison.Ordinal) ? "customTitle"
            : line.Contains("\"type\":\"ai-title\"", StringComparison.Ordinal) ? "aiTitle"
            : null;
        if (field is null) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            // The marker could also sit inside another entry: only the entry's own type counts.
            if (!root.TryGetProperty("type", out var type) || !root.TryGetProperty(field, out var value)) return (null, null);
            return (type.GetString(), value.GetString());
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>First line of <paramref name="text"/>, collapsed and cut to fit a menu entry.</summary>
    private static string? Shorten(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = Regex.Replace(text.Trim().Split('\n', 2)[0], @"\s+", " ").Trim();
        return line.Length <= TitleLength ? line : line[..TitleLength].TrimEnd() + "…";
    }
}

/// <summary>A council member's conversation found in Claude Code's transcripts.</summary>
/// <param name="Name">The name given with /rename, or null.</param>
/// <param name="Title">Claude Code's automatic title, or else the conversation's first prompt.</param>
public sealed record CouncilConversation(
    Guid Id, string ExpertName, string? Name, string? Title, DateTime StartedUtc, DateTime LastActivityUtc);

/// <summary>
/// The conversations a council's members had after one Start. Resume continues the current run;
/// picking an earlier one from the Resume menu makes it current again.
/// </summary>
public sealed record CouncilRun(IReadOnlyList<CouncilConversation> Conversations, bool IsCurrent)
{
    public DateTime StartedUtc => Conversations.Min(c => c.StartedUtc);

    public DateTime LastActivityUtc => Conversations.Max(c => c.LastActivityUtc);

    public CouncilConversation? For(string expertName)
        => Conversations.FirstOrDefault(c => string.Equals(c.ExpertName, expertName, StringComparison.OrdinalIgnoreCase));
}
