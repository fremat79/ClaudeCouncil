using CouncilMesh.Core;
using CouncilMesh.Node;
using CouncilMesh.Node.Bridge;
using CouncilMesh.Node.Runtime;
using Microsoft.Extensions.Options;

// CouncilMesh.Node          the node service (console, Windows service or systemd unit)
// CouncilMesh.Node mcp      the "council" MCP server of one agent session (started by Claude Code)
// CouncilMesh.Node check    prints the configuration and what this node offers, then exits
if (args is ["mcp", ..]) return await McpBridge.RunAsync();
var check = args is ["check", ..];

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = check ? args[1..] : args,
    ContentRootPath = AppContext.BaseDirectory, // services start in system32 / "/" otherwise
});
builder.Configuration.AddEnvironmentVariables("CouncilMesh__"); // e.g. CouncilMesh__Node__Token
builder.Services.Configure<NodeOptions>(builder.Configuration.GetSection("Node"));
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(40)); // agents get 10 s to finish
builder.Services.AddWindowsService(o => o.ServiceName = "CouncilMeshNode");
builder.Services.AddSystemd();

builder.Services.AddSingleton<NodeContext>();
builder.Services.AddSingleton<Func<IAgentRuntime>>(sp =>
{
    var node = sp.GetRequiredService<NodeContext>();
    return () => new ClaudeCodeRuntime(node.Options.ClaudePath, node.ClaudeConfigDir, node.Options.PermissionMode);
});
builder.Services.AddSingleton<HubClient>();
builder.Services.AddSingleton<AgentSupervisor>();
builder.Services.AddSingleton<LocalBridge>();
// Stopped in reverse order: the agents stop (and report it) while the hub is still connected.
builder.Services.AddHostedService(sp => sp.GetRequiredService<HubClient>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<LocalBridge>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentSupervisor>());

var host = builder.Build();

if (check)
{
    var node = host.Services.GetRequiredService<NodeContext>();
    var o = node.Options;
    Console.WriteLine($"Node          {node.Name}");
    Console.WriteLine($"Hub           {o.HubUrl}  (token {(string.IsNullOrWhiteSpace(o.Token) ? "MISSING" : "set")})");
    Console.WriteLine($"Claude Code   {o.ClaudePath}: {node.ClaudeVersion ?? "NOT FOUND (a native install is required)"}");
    Console.WriteLine($"Config dir    {node.ClaudeConfigDir ?? "the service user's ~/.claude"}");
    Console.WriteLine($"Permissions   {o.PermissionMode}");
    Console.WriteLine($"Work folder   {node.DefaultWorkDir}");
    foreach (var (expert, dir) in o.ExpertWorkDirs)
        Console.WriteLine($"              {expert} → {NodeContext.Full(dir)}{(Directory.Exists(NodeContext.Full(dir)) ? "" : "  (MISSING)")}");
    Console.WriteLine("LLM profiles  (* = DefaultLlmProfile, the one agents use)");
    foreach (var (name, p) in o.LlmProfiles)
        Console.WriteLine($"            {(name == o.DefaultLlmProfile ? "* " : "  ")}{name}: {p.BaseUrl ?? "Claude Code's own login"}{(p.Model is null ? "" : $", model {p.Model}")}");
    var experts = ExpertScanner.Scan(node.ExpertsRoot);
    Console.WriteLine($"Experts       {node.ExpertsRoot}: {(experts.Count == 0 ? "none" : experts.Count.ToString())}");
    foreach (var e in experts)
        Console.WriteLine($"              {e.Folder}{(e.IsCoordinator ? " ★" : "")}{(e.HasClaudeMd ? "" : "  (no CLAUDE.md)")}"
                          + (e.Skills.Count == 0 ? "" : $"  skills: {string.Join(", ", e.Skills)}")
                          + (ExpertScanner.SettingsFile(Path.Combine(node.ExpertsRoot, e.Folder)) is null ? "  (no .claude/settings.json: only read-only tools)" : ""));
    return 0;
}

await host.RunAsync();
return 0;
