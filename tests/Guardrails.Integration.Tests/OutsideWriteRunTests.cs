using System.CommandLine;
using System.Text.Json.Nodes;
using Guardrails.Cli;
using Guardrails.Cli.Commands;
using Guardrails.Core.Execution;
using Guardrails.Core.Io;
using Guardrails.Core.Journal;
using Guardrails.Core.Model;

namespace Guardrails.Integration.Tests;

/// <summary>#848 — a real <c>guardrails run</c> reports writes outside a task's worktree, and changes nothing else (SSOT §9.4.2).</summary>
public sealed class OutsideWriteRunTests : IDisposable
{
    private static readonly bool Ps = OperatingSystem.IsWindows();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "gr-owr-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _plan;

    public OutsideWriteRunTests()
    {
        _repo = Path.Combine(_root, "repo");
        _plan = Path.Combine(_repo, "plan");
    }

    public void Dispose() => SafeDelete.DeleteDirectory(_root);

    [Fact]
    public async Task AnActionAndACheckThatWriteIntoTheCheckout_AreNamed_AndTheRunStillSucceeds()
    {
        CreatePlan(parallelism: 2, actionWrites: "from-action.txt", checkWrites: "from-check.txt");

        string output = await RunAsync();

        string[] lines = output.ReplaceLineEndings("\n").Split('\n');
        Assert.Contains("Outside write: 01-only attempt 1, action: added from-action.txt [checkout]", lines);
        Assert.Contains("Outside write: 01-only attempt 1, check 01-check: added from-check.txt [checkout]", lines);

        JsonNode status = await StatusAsync();
        Assert.True((bool)status["succeeded"]!);
        JsonArray writes = status["outsideWrites"]!.AsArray();
        Assert.Equal(["from-action.txt", "from-check.txt"], writes.Select(w => (string?)w!["path"]));
        Assert.Equal([null, "01-check"], writes.Select(w => (string?)w!["check"]));
        Assert.Equal("01-only", (string?)writes[0]!["task"]);
        Assert.Equal("checkout", (string?)writes[0]!["where"]);
        Assert.Empty(writes[0]!["alsoRunning"]!.AsArray());
        Assert.Empty(status["outsideWritesNotChecked"]!.AsArray());
    }

    /// <summary>Empty and absent mean different things: watched and clean, or not watched at all.</summary>
    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    public async Task ACleanRun_SaysEmpty_AndASerialRun_SaysNothing(int parallelism, bool watched)
    {
        CreatePlan(parallelism, actionWrites: null, checkWrites: null);

        string output = await RunAsync();

        Assert.DoesNotContain("Outside write", output, StringComparison.Ordinal);
        JsonNode status = await StatusAsync();
        Assert.True((bool)status["succeeded"]!);
        Assert.Equal(watched, status["outsideWrites"] is JsonArray { Count: 0 });
        Assert.Equal(!watched, status["outsideWrites"] is null);
    }

    [Trait("Category", "RunEvents")]
    [Fact]
    public void TheReport_SurvivesAProjectionAndAReplay()
    {
        var task = new TaskNode
        {
            Id = "01-only", Directory = "/fake", Description = "fixture",
            Action = new ActionDefinition { Path = "action.sh", Kind = ActionKind.Script }, Guardrails = []
        };
        Directory.CreateDirectory(_root);
        new ObserverProjection(IRunObserver.Null, _root).OutsideWritesFound(task, 3,
            [new OutsideWrite
            {
                Task = task.Id, Attempt = 3, Check = "02-lint", At = DateTimeOffset.UnixEpoch, Where = "git",
                Path = "hooks/pre-commit", Change = "added", AlsoRunning = ["02-other"]
            }],
            ["plan: gone"]);

        var console = new StringWriter();
        AttachCommand.Dispatch(
            JsonNode.Parse(File.ReadAllLines(Directory.EnumerateFiles(_root, "*.jsonl").Single()).Single())!,
            new ConsoleRunObserver(console), new Dictionary<string, TaskNode> { [task.Id] = task });

        Assert.Equal(
            "Outside write: 01-only attempt 3, check 02-lint: added hooks/pre-commit [git] (also running: 02-other)\n" +
            "Outside writes NOT CHECKED: 01-only attempt 3: plan: gone\n",
            console.ToString().ReplaceLineEndings("\n"));
    }

    private void CreatePlan(int parallelism, string? actionWrites, string? checkWrites)
    {
        string task = Path.Combine(_plan, "tasks", "01-only");
        Write(Path.Combine(_plan, "guardrails.json"),
            $$"""{ "version": 1, "workspace": "..", "defaultRetries": 0, "maxParallelism": {{parallelism}} }""");
        Write(Path.Combine(task, "task.json"), """{ "description": "writes a file", "writeScope": ["made.txt"], "dependsOn": [] }""");
        Script(Path.Combine(task, "action"), Writing("$GUARDRAILS_WORKSPACE/made.txt", "$env:GUARDRAILS_WORKSPACE/made.txt") + Outside(actionWrites));
        Script(Path.Combine(task, "guardrails", "01-check"), "# catches: nothing, this is a fixture\n" + Outside(checkWrites));
        Git("init");
        Git("config", "user.email", "test@guardrails.local");
        Git("config", "user.name", "Guardrails Test");
        Git("add", ".");
        Git("commit", "-m", "start");
    }

    private string Outside(string? file) => file is null ? "" : Writing(Path.Combine(_repo, file), Path.Combine(_repo, file));

    private static string Writing(string sh, string ps) => Ps ? $"Set-Content -Path \"{ps}\" -Value x\n" : $"printf x > \"{sh}\"\n";

    private static void Script(string stem, string body)
    {
        string path = stem + (Ps ? ".ps1" : ".sh");
        Write(path, Ps ? body + "exit 0\n" : "#!/usr/bin/env bash\n" + body + "exit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void Git(params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git", args) { WorkingDirectory = _repo, RedirectStandardOutput = true };
        using System.Diagnostics.Process git = System.Diagnostics.Process.Start(start)!;
        git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        Assert.Equal(0, git.ExitCode);
    }

    private async Task<string> RunAsync()
    {
        var io = new StringConsoleIo();
        var root = new RootCommand("test root");
        root.Add(RunCommand.Create(io));
        int exit = await root.Parse(["run", _plan, "--no-ui", "--no-log-server"])
            .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(exit == ExitCodes.Success, io.OutText + io.ErrorText);
        return io.OutText;
    }

    private async Task<JsonNode> StatusAsync()
    {
        var io = new StringConsoleIo();
        var root = new RootCommand("test root");
        root.Add(StatusCommand.Create(io));
        await root.Parse(["status", _plan, "--json"]).InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);
        return JsonNode.Parse(io.OutText)!;
    }
}
