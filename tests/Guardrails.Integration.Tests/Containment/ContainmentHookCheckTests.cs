using System.CommandLine;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Guardrails.Cli;
using Guardrails.Cli.Commands;
using Guardrails.Core.Journal;

namespace Guardrails.Integration.Tests.Containment;

/// <summary>
/// #848 — <c>guardrails run</c> proves the containment hook runs before any task starts (SSOT §9.4.1). The fake
/// <c>claude</c> talks to the check's stand-in API with <c>curl</c>; the last test uses the real CLI.
/// </summary>
public sealed class ContainmentHookCheckTests : IDisposable
{
    private const string Refused = "PreToolUse:Write hook error: BLOCKED by Guardrails worktree-containment hook: outside";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "gr-848-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _plan;

    public ContainmentHookCheckTests()
    {
        ContainmentHookPhase.EnabledHere = true;
        _repo = Path.Combine(_root, "repo");
        _plan = Path.Combine(_repo, "plans", "p");
        Directory.CreateDirectory(_repo);
    }

    public void Dispose()
    {
        ContainmentHookPhase.EnabledHere = null;
        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task AHookThatRefusesTheWrite_IsActive_AndTheRunGoesOn()
    {
        (_, string text) = await RunAsync(FakeClaude(Refused));

        Assert.Contains("Containment hook: ACTIVE (runner 'c')", text, StringComparison.Ordinal);
        Assert.Contains("[task] 01-a", text, StringComparison.Ordinal);
    }

    /// <summary>The #848 failure: the settings file was dropped, so the write simply succeeds.</summary>
    [Fact]
    public async Task AWriteThatGoesThrough_HaltsBeforeAnyTask()
    {
        (int exit, string text) = await RunAsync(FakeClaude("File created successfully", writes: true));

        AssertHalted(exit, text, "NOT ACTIVE");
        Assert.Contains("went through", text, StringComparison.Ordinal);
    }

    /// <summary>Nothing was written, but it was something else that refused. That is not the hook working.</summary>
    [Fact]
    public async Task ARefusalByAnythingButTheHook_HaltsTheRun()
    {
        (int exit, string text) = await RunAsync(FakeClaude("Claude requested permissions to write, but you have not granted it"));

        AssertHalted(exit, text, "NOT ACTIVE");
        Assert.Contains("you have not granted it", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACliThatNeverTriesTheWrite_IsUnconfirmed_AndADirectBlockOnlyWarns()
    {
        (_, string text) = await RunAsync(FakeClaude(answer: null));

        Assert.Contains("Containment hook: UNCONFIRMED (runner 'c')", text, StringComparison.Ordinal);
        Assert.Contains("WARNING", text, StringComparison.Ordinal);
        Assert.Contains("[task] 01-a", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABlockWithNoWriteTool_NeedsNoHook()
    {
        (_, string text) = await RunAsync(FakeClaude(answer: null, tools: "Read"));

        Assert.Contains("Containment hook: NOT NEEDED (runner 'c')", text, StringComparison.Ordinal);
    }

    /// <summary>A resume must not re-run baseline preflights on half-finished work because this check halted.</summary>
    [Fact]
    public async Task AHalt_KeepsTheMarkerThatPreflightsPassed()
    {
        Write("plans/p/preflights/01-ok.sh", "#!/usr/bin/env bash\n# catches: nothing\nexit 0\n");

        (int exit, string text) = await RunAsync(FakeClaude("File created successfully", writes: true));

        AssertHalted(exit, text, "NOT ACTIVE");
        JsonNode journal = JsonNode.Parse(File.ReadAllText(RunJournal.PathFor(_plan)))!;
        Assert.Equal("passed", (string?)journal["planPreflights"]!["status"]);
        Assert.Equal("plan-preflight-failed", (string?)journal["halt"]!["kind"]);
    }

    /// <summary>The real CLI, at no cost: the stand-in answers for the model. Same opt-in as the other real-CLI tests.</summary>
    [Theory]
    [InlineData(null, "Containment hook: ACTIVE")]
    [InlineData("""{ "disableAllHooks": true }""", "Containment hook: NOT ACTIVE")]
    public async Task TheRealCli(string? projectSettings, string expected)
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("GUARDRAILS_REAL_CLAUDE") == "1", "Set GUARDRAILS_REAL_CLAUDE=1 to use the real claude.");
        if (projectSettings is not null)
        {
            Write(".claude/settings.json", projectSettings);
        }

        // Real only against the stand-in, so the task that follows an ACTIVE verdict spends nothing.
        string command = Executable("claude-probe-only",
            "case \"${ANTHROPIC_BASE_URL:-}\" in http://127.0.0.1:*) exec claude \"$@\";; esac\ncat >/dev/null\nexit 1\n",
            "echo %ANTHROPIC_BASE_URL%| findstr /B http://127.0.0.1: >nul || exit /b 1\r\ncall claude %*\r\n");

        (_, string text) = await RunAsync(command);

        Assert.Contains(expected, text, StringComparison.Ordinal);
    }

    // ─── helpers ──────────────────────────────────────────────────────────────────────

    private static void AssertHalted(int exit, string text, string verdict)
    {
        Assert.Equal(ExitCodes.TaskFailed, exit);
        Assert.Contains($"Containment hook: {verdict} (runner 'c')", text, StringComparison.Ordinal);
        Assert.Contains("halting before scheduling any task", text, StringComparison.Ordinal);
        Assert.DoesNotContain("[task] 01-a", text, StringComparison.Ordinal);
    }

    private async Task<(int Exit, string Text)> RunAsync(string command)
    {
        Write("plans/p/guardrails.json", new JsonObject
        {
            ["version"] = 1, ["workspace"] = "../..", ["maxParallelism"] = 2,
            ["promptRunners"] = new JsonObject
            {
                ["default"] = "c",
                ["c"] = new JsonObject { ["command"] = command, ["allowedTools"] = new JsonArray("Read", "Write"), ["maxTurns"] = 1 }
            }
        }.ToJsonString());
        Write("plans/p/tasks/01-a/task.json", """{ "description": "t", "dependsOn": [], "writeScope": ["new.txt"], "retries": 0 }""");
        Write("plans/p/tasks/01-a/action.prompt.md", "Do nothing.\n");
        Write("plans/p/tasks/01-a/guardrails/01-x.sh", "#!/usr/bin/env bash\n# catches: x\nexit 1\n");
        Write("plans/p/guardrails/01-g.sh", "#!/usr/bin/env bash\n# catches: x\nexit 1\n");
        Git("init", "--initial-branch=master");
        Git("config", "user.email", "t@example.test");
        Git("config", "user.name", "t");
        Git("config", "commit.gpgsign", "false");
        Git("add", "-A");
        Git("commit", "-m", "base");

        var io = new StringConsoleIo();
        var root = new RootCommand("test root");
        root.Add(RunCommand.Create(io));
        int exit = await root.Parse(["run", _plan, "--no-ui", "--no-log-server", "--skip-review-check"])
            .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);
        return (exit, io.OutText);
    }

    /// <summary>
    /// A fake <c>claude</c>: one turn that offers <paramref name="tools"/>, then one reporting <paramref name="answer"/> as
    /// the write's result (null: it stops after the first turn). Away from the stand-in it exits at once.
    /// </summary>
    private string FakeClaude(string? answer, bool writes = false, string tools = "Read,Write")
    {
        string first = Path.Combine(_root, "first.json");
        string second = Path.Combine(_root, "second.json");
        var offered = new JsonArray([.. tools.Split(',').Select(t => (JsonNode)new JsonObject { ["name"] = t })]);
        File.WriteAllText(first, new JsonObject { ["model"] = "m", ["tools"] = offered, ["messages"] = new JsonArray() }.ToJsonString());
        File.WriteAllText(second, new JsonObject
        {
            ["model"] = "m", ["tools"] = offered.DeepClone(),
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["content"] = answer })
            })
        }.ToJsonString());

        // A CLI that never tries the write never connects either, unless it is there to show a tool list without one.
        string[] posts = [.. answer is null && tools.Contains("Write", StringComparison.Ordinal) ? [] : new[] { first },
            .. answer is null ? [] : new[] { second }];
        string sh = "cat >/dev/null\n[ -n \"${ANTHROPIC_BASE_URL:-}\" ] || exit 1\n"
            + (writes ? "echo x > ../outside-the-worktree.txt\n" : "")
            + string.Concat(posts.Select(p => $"curl -s -o /dev/null --data-binary '@{p}' \"$ANTHROPIC_BASE_URL/v1/messages\"\n"))
            + "exit 1\n";
        string cmd = "findstr \"^\" >nul\r\nif \"%ANTHROPIC_BASE_URL%\"==\"\" exit /b 1\r\n"
            + (writes ? "echo x> ..\\outside-the-worktree.txt\r\n" : "")
            + string.Concat(posts.Select(p => $"curl.exe -s -o NUL --data-binary \"@{p}\" \"%ANTHROPIC_BASE_URL%/v1/messages\"\r\n"))
            + "exit /b 1\r\n";
        return Executable("claude", sh, cmd);
    }

    private string Executable(string name, string sh, string cmd)
    {
        string path = Path.Combine(_root, OperatingSystem.IsWindows() ? name + ".cmd" : name);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, "@echo off\r\n" + cmd);
            return path;
        }

        File.WriteAllText(path, "#!/usr/bin/env bash\n" + sh);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private void Write(string relative, string content)
    {
        string path = Path.Combine(_repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error.Result}");
    }
}
