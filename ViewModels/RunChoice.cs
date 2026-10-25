using System;
using System.Linq;
using ClaudeCouncilManager.Services;

namespace ClaudeCouncilManager.ViewModels;

/// <summary>
/// An entry of the Resume menu on a council card: one run of the council, described by its
/// lead's conversation (the coordinator's, or the only expert's). Without a <see cref="Run"/> it
/// is just a status line, such as "Looking for conversations…".
/// </summary>
public sealed class RunChoice
{
    private RunChoice(CouncilViewModel council, CouncilRun? run, string header, string? title, string? details)
    {
        Council = council;
        Run = run;
        Header = header;
        Title = title;
        Details = details;
    }

    public static RunChoice Status(CouncilViewModel council, string text) => new(council, null, text, null, null);

    public static RunChoice For(CouncilViewModel council, CouncilRun run, string? leadName)
    {
        var lead = (leadName is null ? null : run.For(leadName)) ?? run.Conversations.MinBy(c => c.StartedUtc)!;
        var experts = string.Join(", ", run.Conversations.OrderBy(c => c.StartedUtc).Select(c => c.ExpertName));
        var details = $"{Local(run.StartedUtc)} · last activity {Local(run.LastActivityUtc)} · {experts}";
        return new RunChoice(council, run, lead.Name ?? lead.Id.ToString(), lead.Title, details);
    }

    public CouncilViewModel Council { get; }

    public CouncilRun? Run { get; }

    /// <summary>The run the app launched last: the plain Resume button continues it.</summary>
    public bool IsCurrent => Run?.IsCurrent == true;

    /// <summary>The name given with /rename to the lead's conversation, or else its session id.</summary>
    public string Header { get; }

    /// <summary>Claude Code's automatic title of the lead's conversation, or its first prompt.</summary>
    public string? Title { get; }

    public string? Details { get; }

    /// <summary>What screen readers (and UI automation) read for the menu entry.</summary>
    public override string ToString() => Header;

    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}
