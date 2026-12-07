using CouncilMesh.Core.Protocol;

namespace CouncilMesh.Core;

/// <summary>
/// Finds expert folders under a root (typically a clone of the company's experts repository on a
/// server): every direct, non-hidden subfolder with a CLAUDE.md or an expert.json.
/// </summary>
public static class ExpertScanner
{
    public static IReadOnlyList<ExpertInfo> Scan(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return [];
        try
        {
            return Directory.EnumerateDirectories(root)
                .Where(d => !Path.GetFileName(d).StartsWith('.'))
                .Select(Inspect)
                .OfType<ExpertInfo>()
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The expert in <paramref name="folder"/>, or null when it isn't one.</summary>
    public static ExpertInfo? Inspect(string folder)
    {
        var claudeMd = FindClaudeMd(folder);
        var manifest = ExpertManifest.TryRead(folder);
        if (claudeMd is null && manifest is null) return null;

        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        var name = manifest?.Name is { } n && Naming.IsValid(n) ? n : Naming.Sanitize(leaf);
        return new ExpertInfo(
            leaf, name, manifest?.Description, Naming.IsHexColor(manifest?.Color) ? manifest.Color : null,
            manifest?.Model, manifest?.Effort, manifest?.IsCoordinator ?? false, claudeMd is not null, FindSkills(folder));
    }

    /// <summary>Claude Code accepts project memory both as ./CLAUDE.md and ./.claude/CLAUDE.md.</summary>
    public static string? FindClaudeMd(string folder)
        => new[] { Path.Combine(folder, "CLAUDE.md"), Path.Combine(folder, ".claude", "CLAUDE.md") }.FirstOrDefault(File.Exists);

    public static string SkillsDir(string folder) => Path.Combine(folder, ".claude", "skills");

    public static string? SettingsFile(string folder)
    {
        var path = Path.Combine(folder, ".claude", "settings.json");
        return File.Exists(path) ? path : null;
    }

    private static IReadOnlyList<string> FindSkills(string folder)
    {
        var dir = SkillsDir(folder);
        if (!Directory.Exists(dir)) return [];
        try
        {
            return Directory.EnumerateDirectories(dir)
                .Where(d => File.Exists(Path.Combine(d, "SKILL.md")))
                .Select(Path.GetFileName)
                .OfType<string>()
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
