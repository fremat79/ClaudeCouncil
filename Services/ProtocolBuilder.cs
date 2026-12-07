using System.Collections.Generic;
using System.Text;
using ClaudeCouncilManager.Models;

namespace ClaudeCouncilManager.Services;

/// <summary>
/// Renders the council protocol a member receives via <c>--append-system-prompt-file</c>:
/// who it is, who the other members are (with their session addresses), who coordinates,
/// and the messaging rules. The expert's own instructions stay in its CLAUDE.md.
/// </summary>
public static class ProtocolBuilder
{
    public static string Build(
        Council council, Expert self, IReadOnlyList<Expert> members, Expert coordinator, string sharedDir)
    {
        var coordinatorAddress = Naming.SessionName(council.Name, coordinator.Name);
        var isCoordinator = self.Id == coordinator.Id;

        var roleSection = Templates.Load(isCoordinator ? "CoordinatorSection.md" : "MemberSection.md");

        var extra = string.IsNullOrWhiteSpace(council.ExtraInstructions)
            ? ""
            : "\n## Council-specific instructions\n\n" + council.ExtraInstructions.Trim() + "\n";

        return Templates.Load("CouncilProtocol.md")
            .Replace("{{ROLE_SECTION}}", roleSection)
            .Replace("{{EXTRA}}", extra)
            .Replace("{{MEMBERS}}", MemberList(council, self, members, coordinator))
            .Replace("{{COUNCIL}}", council.Name)
            .Replace("{{SELF_NAME}}", self.Name)
            .Replace("{{SELF_ADDRESS}}", Naming.SessionName(council.Name, self.Name))
            .Replace("{{COORDINATOR_ADDRESS}}", coordinatorAddress)
            .Replace("{{WORK_DIR}}", council.WorkingFolder)
            .Replace("{{SHARED_PLACE}}", "the shared folder")
            .Replace("{{TASKS_FILE}}", sharedDir + "\\tasks.md")
            .Replace("{{DECISIONS_FILE}}", sharedDir + "\\decisions.md")
            .Replace("{{LOGBOOK_FILE}}", sharedDir + "\\logbook.md")
            .Replace("{{LIST_TOOL}}", "ListAgents")
            .Replace("{{EVIDENCE}}", "the files in the working folder (for example `git status` / `git diff`)")
            .Replace("{{SHARED_DIR}}", sharedDir);
    }

    /// <summary>
    /// The protocol of a network council member (instructions of its <c>council.start</c>): the
    /// node puts the expert's CLAUDE.md before it. Members talk through the council MCP tools and
    /// share files on the hub, so the coordinator's files are hub files, not paths.
    /// </summary>
    public static string BuildNetwork(Council council, Expert self, IReadOnlyList<Expert> members, Expert coordinator)
    {
        var isCoordinator = self.Id == coordinator.Id;
        var roleSection = Templates.Load(isCoordinator ? "CoordinatorSection.md" : "MemberSection.md");
        var extra = string.IsNullOrWhiteSpace(council.ExtraInstructions)
            ? ""
            : "\n## Council-specific instructions\n\n" + council.ExtraInstructions.Trim() + "\n";

        return Templates.Load("NetworkProtocol.md")
            .Replace("{{ROLE_SECTION}}", roleSection)
            .Replace("{{EXTRA}}", extra)
            .Replace("{{MEMBERS}}", MemberList(council, self, members, coordinator, withNode: true))
            .Replace("{{COUNCIL}}", council.Name)
            .Replace("{{SELF_NAME}}", self.Name)
            .Replace("{{SELF_ADDRESS}}", Naming.SessionName(council.Name, self.Name))
            .Replace("{{SELF_NODE}}", self.Node ?? "?")
            .Replace("{{COORDINATOR_ADDRESS}}", Naming.SessionName(council.Name, coordinator.Name))
            .Replace("{{SHARED_PLACE}}", "the council's shared files (`get_file` / `put_file`)")
            .Replace("{{TASKS_FILE}}", "tasks.md")
            .Replace("{{DECISIONS_FILE}}", "decisions.md")
            .Replace("{{LOGBOOK_FILE}}", "logbook.md")
            .Replace("{{LIST_TOOL}}", "list_members")
            .Replace("{{EVIDENCE}}",
                "the evidence they put in them or in the shared files (command output, logs, diffs): their files are on their own machines");
    }

    /// <summary>A network council with one expert has no protocol, only how the user reaches it.</summary>
    public static string NetworkSolo(Council council, Expert self) =>
        $"""
        # Headless session

        You run as `{Naming.SessionName(council.Name, self.Name)}` on machine `{self.Node}`, without a terminal: the user
        follows your work and writes to you from the Claude Council Manager console. The user's messages
        arrive wrapped in `<council-message from="user">`. Nobody approves tools for you while you work:
        you act only within the permissions of your expert, and you report what was denied.
        """;

    private static string MemberList(Council council, Expert self, IReadOnlyList<Expert> members, Expert coordinator, bool withNode = false)
    {
        var sb = new StringBuilder();
        foreach (var m in members)
        {
            sb.Append("- `").Append(Naming.SessionName(council.Name, m.Name)).Append("` - **").Append(m.Name).Append("**");
            if (withNode) sb.Append(" on `").Append(m.Node).Append('`');
            if (m.Id == coordinator.Id) sb.Append(" (coordinator)");
            if (m.Id == self.Id) sb.Append(" (you)");
            if (!string.IsNullOrWhiteSpace(m.Description))
                sb.Append(": ").Append(m.Description.Trim().ReplaceLineEndings(" "));
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }
}
