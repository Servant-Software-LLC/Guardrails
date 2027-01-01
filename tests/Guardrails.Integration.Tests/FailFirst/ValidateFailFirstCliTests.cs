using System.CommandLine;
using System.Diagnostics;
using Guardrails.Cli.Commands;

namespace Guardrails.Integration.Tests.FailFirst;

/// <summary>#850 — <c>guardrails validate --fail-first</c> runs a plan's checks on the base commit (SSOT §12.5).</summary>
public sealed class ValidateFailFirstCliTests : IDisposable
{
    private const string Fails = "test -f \"$GUARDRAILS_WORKSPACE/new.txt\"";
    private const string Passes = "test -f \"$GUARDRAILS_WORKSPACE/app.txt\"";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "gr-850-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _plan;

    public ValidateFailFirstCliTests()
    {
        _repo = Path.Combine(_root, "repo");
        _plan = Path.Combine(_repo, "plans", "p");
        Directory.CreateDirectory(_repo);
        File.WriteAllText(Path.Combine(_repo, "app.txt"), "app\n");
        Git("init", "--initial-branch=master");
        Git("config", "user.email", "t@example.test");
        Git("config", "user.name", "t");
        Git("config", "commit.gpgsign", "false");
        Git("add", "-A");
        Git("commit", "-m", "base");
        Write("guardrails.json", """{ "version": 1, "workspace": "../..", "maxParallelism": 2 }""");
    }

    public void Dispose()
    {
        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task AGoodPlanPasses_AndLeavesTheCheckoutAndTheWorktreeListAlone()
    {
        Task("01-a", ("01-new", Fails));
        Gate("01-gate", Fails);
        string before = Git("status", "--porcelain", "-uall");

        (int exit, string text) = await Validate();

        Assert.True(exit == 0, text);
        Assert.EndsWith("OK: plan is valid.", text.TrimEnd(), StringComparison.Ordinal);
        Assert.Equal(before, Git("status", "--porcelain", "-uall"));
        Assert.Single(Git("worktree", "list").Trim().Split('\n'));
    }

    [Fact]
    public async Task ATaskWithNoFailingCheck_IsAnError_AndNamesTheCheckThatPasses()
    {
        Task("01-a", ("01-old", Passes));
        Gate("01-gate", Fails);

        (int exit, string text) = await Validate();

        Assert.Equal(1, exit);
        Assert.Contains("ERROR GR2092", text, StringComparison.Ordinal);
        Assert.Contains("WARNING GR2094", text, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(_plan, "tasks", "01-a", "guardrails", "01-old.sh"), text, StringComparison.Ordinal);
        Assert.DoesNotContain("GR2093", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneFailingCheckIsEnough_TheOtherIsOnlyAWarning()
    {
        Task("01-a", ("01-old", Passes), ("02-new", Fails));
        Gate("01-gate", Fails);

        (int exit, string text) = await Validate();

        Assert.True(exit == 0, text);
        Assert.Contains("WARNING GR2094", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoFailingGate_IsAnError()
    {
        Task("01-a", ("01-new", Fails));
        Gate("01-gate", Passes);

        (int exit, string text) = await Validate();

        Assert.Equal(1, exit);
        Assert.Contains("ERROR GR2093", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADeclaredPassIsAccepted_ButDeclaringEverythingIsWarned()
    {
        Task("01-a", ("01-old", Passes), ("02-new", Fails));
        Declare("01-a", "01-old", "\"regression guard\"");
        Task("02-b", ("01-old", Passes));
        Declare("02-b", "01-old", "\"pure refactor\"");
        Gate("01-gate", Fails);

        (int exit, string text) = await Validate();

        Assert.True(exit == 0, text);
        Assert.DoesNotContain("GR2094", text, StringComparison.Ordinal);
        Assert.Contains("WARNING GR2097", text, StringComparison.Ordinal);
        Assert.Contains("02-b", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADeclaredPassThatFails_IsAnError_AndDoesNotCountAsTheFailingCheck()
    {
        Task("01-a", ("01-x", Fails));
        Declare("01-a", "01-x", "\"the suite is green\"");
        Gate("01-gate", Fails);

        (int exit, string text) = await Validate();

        Assert.Equal(1, exit);
        Assert.Contains("ERROR GR2095", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("\"  \"")]
    public async Task ADeclarationWithoutAReason_IsAnError_EvenInPlainValidate(string value)
    {
        Task("01-a", ("01-x", Fails));
        Declare("01-a", "01-x", value);

        (int exit, string text) = await Validate(failFirst: false);

        Assert.Equal(1, exit);
        Assert.Contains("GR2098", text, StringComparison.Ordinal);
    }

    /// <summary>A missing tool makes every check fail, which a naive version reports as a perfect plan.</summary>
    [Theory]
    [InlineData("no-such-tool-850 --run")]
    [InlineData("exit 126")]
    [InlineData("sleep 30")]
    public async Task ACheckThatGivesNoVerdict_IsInconclusive_NeverAFailure(string body)
    {
        Task("01-a", ("01-x", body));
        File.WriteAllText(Check("01-a", "01-x") + ".json", """{ "timeoutSeconds": 2 }""");
        Gate("01-gate", Fails);

        (int exit, string text) = await Validate();

        Assert.Equal(1, exit);
        Assert.Contains("ERROR GR2096", text, StringComparison.Ordinal);
        Assert.Contains("INCONCLUSIVE", text, StringComparison.Ordinal);
        Assert.DoesNotContain("FAILED:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("GR2092", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailingPreflight_StopsThePass()
    {
        Task("01-a", ("01-x", Passes));
        Gate("01-gate", Fails);
        Write("preflights/01-tools.sh", "# catches: missing tools\ntest -d node_modules || exit 1\n");

        (int exit, string text) = await Validate();

        Assert.Equal(1, exit);
        Assert.Contains("ERROR GR2096", text, StringComparison.Ordinal);
        Assert.Contains("INCONCLUSIVE", text, StringComparison.Ordinal);
        Assert.DoesNotContain("GR2092", text, StringComparison.Ordinal);
    }

    /// <summary>The base is the COMMIT: work already in the checkout must not make a check look like it passes on the base.</summary>
    [Fact]
    public async Task UncommittedWorkInTheCheckout_IsNotPartOfTheBase()
    {
        File.WriteAllText(Path.Combine(_repo, "new.txt"), "done\n");
        Task("01-a", ("01-new", Fails));
        Gate("01-gate", Fails);

        (int exit, string text) = await Validate();

        Assert.True(exit == 0, text);
    }

    /// <summary>One task's leftovers must not decide another's result, whichever order they run in.</summary>
    [Fact]
    public async Task WhatOneTasksChecksLeaveBehind_IsGoneForTheNext()
    {
        Write("guardrails.json", """{ "version": 1, "workspace": "../..", "maxParallelism": 1 }""");
        Task("01-a", ("01-new", "echo x > new.txt\nrm app.txt\nexit 1"));
        Task("02-b", ("01-new", Fails), ("02-old", Passes));
        Gate("01-gate", Fails);

        (int exit, string text) = await Validate();

        Assert.True(exit == 0, text);
        Assert.Contains("02-b/02-old: passes", text, StringComparison.Ordinal);
    }

    /// <summary>"workspace" naming a subfolder: a parallel run ignores it and uses the whole worktree, a serial run honours it.</summary>
    [Theory]
    [InlineData(2, "test -f app.txt")]
    [InlineData(1, "test -f ../app.txt && test ! -f app.txt")]
    public async Task TheWorkspaceIsTheOneARunWouldUse(int maxParallelism, string seesApp)
    {
        Write("guardrails.json", $$"""{ "version": 1, "workspace": "..", "maxParallelism": {{maxParallelism}} }""");
        Task("01-a", ("01-old", seesApp), ("02-new", "exit 1"));
        Gate("01-gate", "exit 1");

        (int exit, string text) = await Validate();

        Assert.True(exit == 0, text);
        Assert.Contains("01-a/01-old: passes", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACheckSeesTheSeededState()
    {
        Write("state/seed.json", """{ "k": "seeded" }""");
        Task("01-a", ("01-new", "grep -q seeded \"$GUARDRAILS_STATE_IN\" || exit 0\n" + Fails));
        Gate("01-gate", Fails);

        (int exit, string text) = await Validate();

        Assert.True(exit == 0, text);
    }

    [Fact]
    public async Task PlainValidate_StartsNoPlanScript()
    {
        string marker = Path.Combine(_root, "ran").Replace('\\', '/');
        Task("01-a", ("01-x", $"touch '{marker}'\nexit 1"));
        Gate("01-gate", Fails);

        (int exit, string text) = await Validate(failFirst: false);
        Assert.True(exit == 0, text);
        Assert.False(File.Exists(marker), "plain validate ran a check");

        // The same plan with the flag does run it, so the marker can appear.
        await Validate();
        Assert.True(File.Exists(marker), "the control never ran");
    }

    [Fact]
    public async Task OutsideAGitRepository_ItSaysItCouldNotTell()
    {
        Task("01-a", ("01-x", Fails));
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        Write("guardrails.json",
            $$"""{ "version": 1, "workspace": "{{outside.Replace('\\', '/')}}", "maxParallelism": 1 }""");

        (int exit, string text) = await Validate();

        Assert.Equal(1, exit);
        Assert.Contains("GR2096", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyTheNextWaveIsChecked()
    {
        Write("wave-01-first/tasks/01-a/task.json", """{ "description": "t", "dependsOn": [], "writeScope": ["new.txt"] }""");
        Write("wave-01-first/tasks/01-a/action.sh", "exit 0\n");
        Write("wave-01-first/tasks/01-a/guardrails/01-new.sh", Header + Fails + End);
        Write("wave-01-first/guardrails/01-gate.sh", Header + Fails + End);
        Write("wave-02-second/tasks/01-b/task.json", """{ "description": "t", "dependsOn": [], "writeScope": ["new.txt"] }""");
        Write("wave-02-second/tasks/01-b/action.sh", "exit 0\n");
        Write("wave-02-second/tasks/01-b/guardrails/01-old.sh", Header + Passes + End);
        Write("wave-02-second/guardrails/01-gate.sh", Header + Passes + End);

        (int exit, string text) = await Validate();

        Assert.True(exit == 0, text);
        Assert.Contains("only 'wave-01-first' was checked", text, StringComparison.Ordinal);
    }

    /// <summary>Ctrl+C: the worktrees go, and the checkout is as it was.</summary>
    [Fact]
    public async Task ACancelledPass_RemovesItsWorktrees()
    {
        string marker = Path.Combine(_root, "started").Replace('\\', '/');
        Task("01-a", ("01-x", $"touch '{marker}'\nsleep 60"));
        Gate("01-gate", Fails);
        string before = Git("status", "--porcelain", "-uall");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        Task<(int Exit, string Text)> run = Validate(token: cts.Token);
        for (int i = 0; i < 600 && !File.Exists(marker); i++)
        {
            await System.Threading.Tasks.Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.True(File.Exists(marker), "the check never started");
        await cts.CancelAsync();
        (int exit, string text) = await run;

        Assert.Equal(1, exit);
        Assert.Contains("CANCELLED", text, StringComparison.Ordinal);
        Assert.DoesNotContain("OK:", text, StringComparison.Ordinal);
        Assert.Single(Git("worktree", "list").Trim().Split('\n'));
        Assert.Equal(before, Git("status", "--porcelain", "-uall"));
    }

    /// <summary><c>guardrails breakdown</c> runs the same pass on what the session authored.</summary>
    [Theory]
    [InlineData(Passes, 0, "ERROR GR2092", "checks that cannot show the work was done")]
    [InlineData(Fails, 1, "Fail-first: running", "OK: authored and validated")]
    public async Task Breakdown_RefusesAPlanWhoseChecksAlreadyPass(string check, int ok, string expected, string verdict)
    {
        Task("01-a", ("01-x", check));
        Gate("01-gate", Fails);
        string authored = Path.Combine(_root, "authored");
        Directory.Move(_plan, authored);

        string config = Path.Combine(_root, "config");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "guardrails.json"), $$"""
            { "version": 1, "promptRunners": { "default": "claude", "claude": { "command": "{{FakeAuthor(authored).Replace("\\", "\\\\")}}" } } }
            """);
        string source = Path.Combine(_repo, "plan.md");
        File.WriteAllText(source, "# Plan\n\n- Make new.txt.\n");

        var io = new StringConsoleIo();
        var root = new RootCommand("test root");
        root.Add(BreakdownCommand.Create(io));
        int exit = await root
            .Parse(["breakdown", source, "--out", _plan, "--runner-config", Path.Combine(config, "guardrails.json")])
            .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.True((exit == 0) == (ok == 1), io.OutText);
        Assert.Contains(expected, io.OutText, StringComparison.Ordinal);
        Assert.Contains(verdict, io.OutText, StringComparison.Ordinal);
    }

    /// <summary>A fake <c>claude</c> that "authors" the plan by copying a prepared folder into place.</summary>
    private string FakeAuthor(string authored)
    {
        const string done =
            """{"type":"result","subtype":"success","is_error":false,"result":"done","total_cost_usd":0,"num_turns":1}""";
        string stream = Path.Combine(_root, "stream.jsonl");
        File.WriteAllText(stream, done + "\n");
        if (OperatingSystem.IsWindows())
        {
            string cmd = Path.Combine(_root, "claude.cmd");
            File.WriteAllText(cmd,
                $"@echo off\r\nxcopy /E /I /Q /Y \"{authored}\" \"{_plan}\" >nul\r\ntype \"{stream}\"\r\nexit /b 0\r\n");
            return cmd;
        }

        string sh = Path.Combine(_root, "claude");
        File.WriteAllText(sh,
            $"#!/usr/bin/env bash\ncat > /dev/null\nmkdir -p '{_plan}'\ncp -R '{authored}/.' '{_plan}'\ncat '{stream}'\nexit 0\n");
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return sh;
    }

    // ─── helpers ──────────────────────────────────────────────────────────────────────

    private const string Header = "#!/usr/bin/env bash\n# catches: the work is missing\n";
    private const string End = "\nexit $?\n";

    private async Task<(int Exit, string Text)> Validate(bool failFirst = true, CancellationToken? token = null)
    {
        var io = new StringConsoleIo();
        var root = new RootCommand("test root");
        root.Add(ValidateCommand.Create(io));
        string[] args = failFirst ? ["validate", _plan, "--fail-first"] : ["validate", _plan];
        var config = new InvocationConfiguration { EnableDefaultExceptionHandler = false };
        int exit = await root.Parse(args).InvokeAsync(config, token ?? TestContext.Current.CancellationToken);
        return (exit, io.OutText);
    }

    private void Task(string id, params (string Name, string Body)[] checks)
    {
        string after = id == "02-b" ? "\"01-a\"" : "";
        Write($"tasks/{id}/task.json", $$"""{ "description": "t", "dependsOn": [{{after}}], "writeScope": ["new.txt"] }""");
        Write($"tasks/{id}/action.sh", "exit 0\n");
        foreach ((string name, string body) in checks)
        {
            Write($"tasks/{id}/guardrails/{name}.sh", Header + body + End);
        }
    }

    private void Gate(string name, string body) => Write($"guardrails/{name}.sh", Header + body + End);

    private string Check(string task, string name) => Path.Combine(_plan, "tasks", task, "guardrails", name);

    private void Declare(string task, string name, string json) =>
        File.WriteAllText(Check(task, name) + ".json", $$"""{ "passesOnBase": {{json}} }""");

    private void Write(string relative, string content)
    {
        string path = Path.Combine(_plan, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string Git(params string[] args)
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
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error.Result}");
        return output;
    }
}
