using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CouncilMesh.Core.Protocol;

namespace CouncilMesh.Node.Runtime;

/// <summary>
/// Claude Code in headless streaming mode: <c>claude -p --input-format stream-json
/// --output-format stream-json</c> keeps one session open, reads user turns from stdin (queued
/// while a turn runs) and reports every step on stdout, each turn ending with a <c>result</c>.
/// Verified on Windows and Linux with Claude Code 2.1.337 (see the Phase 0 notes):
/// - the expert's CLAUDE.md is not loaded from --add-dir on Windows in -p mode, so the node puts
///   it in the instructions file (--append-system-prompt-file); skills do load from --add-dir;
/// - --strict-mcp-config keeps the service user's own MCP servers and connectors out.
/// </summary>
public sealed class ClaudeCodeRuntime(string claudePath, string? claudeConfigDir, string permissionMode) : IAgentRuntime
{
    // Variables a parent Claude Code session would leave in our environment (when the node runs
    // inside one, e.g. during development); a session must not think it is a child of another.
    private static readonly string[] ParentVariables =
    [
        "CLAUDECODE", "CLAUDE_PID", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_SESSION_ID", "CLAUDE_CODE_CHILD_SESSION",
        "CLAUDE_CODE_CHILD_NOTES_DIR", "CLAUDE_CODE_MESSAGING_SOCKET", "CLAUDE_CODE_MESSAGING_TOKEN",
        "CLAUDE_CODE_SESSION_ATTENDED", "CLAUDE_CODE_STARTER_READS_FOLDER_SETTINGS",
        // The instructions file already holds the expert's CLAUDE.md: loading it from --add-dir too
        // (Linux does, with this variable) would give the model the same rules twice.
        "CLAUDE_CODE_ADDITIONAL_DIRECTORIES_CLAUDE_MD",
    ];

    private const int StderrTail = 20;

    private Process? _process;
    private readonly TaskCompletionSource<string?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Queue<string> _stderr = new();
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private int _pendingTurns;
    private volatile bool _stopping;

    public event Action<RuntimeEvent>? EventRaised;

    public Task<string?> Completion => _completion.Task;

    public int? ProcessId => _process?.Id;

    public static IReadOnlyList<string> BuildArguments(AgentLaunch l, string permissionMode)
    {
        var a = new List<string>
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--name", l.Address,
            l.Resume ? "--resume" : "--session-id", l.SessionId.ToString(),
            "--permission-mode", permissionMode,
            "--strict-mcp-config", "--mcp-config", l.McpConfigFile,
            // dontAsk denies whatever no rule allows: the council tools must work without the
            // expert's settings.json having to list them.
            "--allowedTools", "mcp__council",
            "--append-system-prompt-file", l.InstructionsFile,
            "--add-dir", l.ExpertDir,
        };
        if (l.SettingsFile is not null) a.AddRange(["--settings", l.SettingsFile]);
        // A profile's model wins: an expert written for "opus" can't ask a local server for it.
        var model = !string.IsNullOrWhiteSpace(l.Llm?.Model) ? l.Llm.Model : l.Model;
        if (!string.IsNullOrWhiteSpace(model)) a.AddRange(["--model", model.Trim()]);
        if (!string.IsNullOrWhiteSpace(l.Effort)) a.AddRange(["--effort", l.Effort.Trim()]);
        return a;
    }

    public Task StartAsync(AgentLaunch launch, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(claudePath)
        {
            WorkingDirectory = launch.WorkDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in BuildArguments(launch, permissionMode)) psi.ArgumentList.Add(arg);
        foreach (var v in ParentVariables) psi.Environment.Remove(v);
        if (!string.IsNullOrWhiteSpace(claudeConfigDir)) psi.Environment["CLAUDE_CONFIG_DIR"] = claudeConfigDir;
        if (launch.Llm is not null)
            foreach (var (k, v) in launch.Llm.Environment()) psi.Environment[k] = v;

        try
        {
            _process = Process.Start(psi) ?? throw new InvalidOperationException("claude didn't start.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"Can't start '{claudePath}': {ex.Message}", ex);
        }

        _ = Task.Run(ReadStdoutAsync, CancellationToken.None);
        _ = Task.Run(ReadStderrAsync, CancellationToken.None);
        _ = WatchExitAsync();
        return string.IsNullOrWhiteSpace(launch.InitialPrompt) ? Task.CompletedTask : SendAsync(launch.InitialPrompt, ct);
    }

    public async Task SendAsync(string text, CancellationToken ct)
    {
        var process = _process ?? throw new InvalidOperationException("The agent isn't running.");
        var line = new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = text },
        }.ToJsonString();
        await _stdinLock.WaitAsync(ct);
        try
        {
            if (process.HasExited) throw new InvalidOperationException("The agent isn't running.");
            await process.StandardInput.WriteLineAsync(line.AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException("The agent isn't running: " + ex.Message, ex);
        }
        finally
        {
            _stdinLock.Release();
        }
        if (Interlocked.Increment(ref _pendingTurns) == 1) Raise(RuntimeEvent.Busy, "");
    }

    public async Task StopAsync(TimeSpan grace)
    {
        _stopping = true;
        var process = _process;
        if (process is null || process.HasExited) return;
        try
        {
            // Closing stdin ends the session cleanly once the current step is done.
            await _stdinLock.WaitAsync();
            try { process.StandardInput.Close(); }
            finally { _stdinLock.Release(); }
            using var cts = new CancellationTokenSource(grace);
            await process.WaitForExitAsync(cts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }

    private async Task ReadStdoutAsync()
    {
        var reader = _process!.StandardOutput;
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            JsonNode? e;
            try { e = JsonNode.Parse(line); }
            catch (JsonException) { continue; }
            if (e is not null) Translate(e);
        }
    }

    private void Translate(JsonNode e)
    {
        switch ((string?)e["type"])
        {
            case "assistant":
                foreach (var c in e["message"]?["content"]?.AsArray() ?? [])
                {
                    switch ((string?)c?["type"])
                    {
                        case "text" when (string?)c["text"] is { Length: > 0 } text:
                            Raise(EventKinds.Assistant, text);
                            break;
                        case "tool_use":
                            Raise(EventKinds.Tool, $"{c["name"]} {Shorten(c["input"]?.ToJsonString() ?? "", 400)}");
                            break;
                    }
                }
                break;
            case "system" when (string?)e["subtype"] == "permission_denied":
                Raise(EventKinds.Denied, (string?)e["message"] ?? $"{e["tool_name"]} denied");
                break;
            case "result":
                var summary = (string?)e["result"] ?? (string?)e["subtype"] ?? "";
                if ((bool?)e["is_error"] == true) Raise(EventKinds.Error, Shorten(summary, 2000));
                Raise(EventKinds.Result, Shorten(summary, 2000));
                if (Interlocked.Decrement(ref _pendingTurns) <= 0)
                {
                    Interlocked.Exchange(ref _pendingTurns, 0);
                    Raise(RuntimeEvent.Idle, "");
                }
                break;
        }
    }

    private async Task ReadStderrAsync()
    {
        var reader = _process!.StandardError;
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            lock (_stderr)
            {
                _stderr.Enqueue(line);
                while (_stderr.Count > StderrTail) _stderr.Dequeue();
            }
        }
    }

    private async Task WatchExitAsync()
    {
        var process = _process!;
        await process.WaitForExitAsync();
        await Task.Delay(200); // let the readers drain the last lines
        string? error = null;
        if (!_stopping && process.ExitCode != 0)
        {
            string tail;
            lock (_stderr) tail = string.Join("\n", _stderr);
            error = $"claude exited with code {process.ExitCode}." + (tail.Length > 0 ? "\n" + tail : "");
        }
        _completion.TrySetResult(error);
    }

    private void Raise(string kind, string text) => EventRaised?.Invoke(new RuntimeEvent(kind, text));

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    public async ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false }) await StopAsync(TimeSpan.FromSeconds(5));
        _process?.Dispose();
        _stdinLock.Dispose();
    }
}
