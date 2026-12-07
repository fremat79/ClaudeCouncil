using CouncilMesh.Hub;
using Microsoft.Extensions.Options;

// `CouncilMesh.Hub new-token`: prints a console token and the hash that goes into Hub:ConsoleTokenHashes.
if (args is ["new-token", ..])
{
    var token = Tokens.New();
    Console.WriteLine($"Token (put it in Claude Council Manager → Settings → Hub): {token}");
    Console.WriteLine($"Hash  (add it to Hub:ConsoleTokenHashes in appsettings.json): {Tokens.Hash(token)}");
    return;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory, // services start in system32 / "/" otherwise
});
builder.Host.UseWindowsService(o => o.ServiceName = "CouncilMeshHub");
builder.Host.UseSystemd();
builder.Services.Configure<HubOptions>(builder.Configuration.GetSection("Hub"));
builder.Services.AddSingleton(sp =>
{
    var o = sp.GetRequiredService<IOptions<HubOptions>>().Value;
    var dir = Path.IsPathRooted(o.DataDir) ? o.DataDir : Path.Combine(builder.Environment.ContentRootPath, o.DataDir);
    return new HubStore(Path.Combine(dir, "hub.db"));
});
builder.Services.AddSingleton<Router>();

var app = builder.Build();

var hubOptions = app.Services.GetRequiredService<IOptions<HubOptions>>().Value;
if (hubOptions.ConsoleTokenHashes.Count == 0)
    app.Logger.LogWarning("No Hub:ConsoleTokenHashes configured: no console can connect. Run 'CouncilMesh.Hub new-token'.");

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
app.MapGet("/", () => "Council Mesh hub");
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.Map("/ws/node", Connections.NodeAsync);
app.Map("/ws/console", Connections.ConsoleAsync);

app.Run();
