using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Guardrails.Cli;
using Guardrails.Cli.Commands;
using Guardrails.Core.Execution;
using Guardrails.Core.Journal;
using JournalTaskStatus = Guardrails.Core.Journal.TaskStatus;

namespace Guardrails.Integration.Tests;

/// <summary>#852 — <c>guardrails status --json</c>, the contract outer harnesses read (SSOT §12.6).</summary>
public sealed class StatusJsonTests
{
    private const string RunId = "2026-12-31T21-53-12Z-a8e4";

    private static readonly DateTimeOffset At = new(2026, 12, 31, 21, 53, 12, TimeSpan.Zero);

    /// <summary>The case from the issue: what a re-plan loop needs to know about a task that stopped.</summary>
    [Fact]
    public async Task AnEscalatedTask_CarriesItsKindAndTheAgentsOwnWords()
    {
        using StatePlanBuilder plan = TwoTaskPlan();
        WriteJournal(plan, Ended(), new()
        {
            ["01-first"] = Settled(JournalTaskStatus.NeedsHuman, AttemptOutcome.NeedsHuman, kind: "blocked-work"),
            ["02-second"] = new() { Status = JournalTaskStatus.Blocked }
        });
        WriteEvents(plan,
            """{"kind":"task-settled","taskId":"01-first","question":"an older question"}""",
            """{"kind":"task-settled","taskId":"01-first","question":"orders/report.py is \"out of scope\""}""",
            """{"kind":"task-settled","taskId":"01-first","ques""");

        JsonNode status = await StatusAsync(plan.PlanDir);

        Assert.Equal(1, (int)status["schemaVersion"]!);
        Assert.Equal(RunId, (string?)status["run"]);
        Assert.Equal("ended", (string?)status["state"]);
        Assert.False((bool)status["succeeded"]!);
        JsonNode first = status["tasks"]![0]!;
        Assert.Equal("01-first", (string?)first["id"]);
        Assert.Equal("needs-human", (string?)first["outcome"]);
        Assert.Equal("blocked-work", (string?)first["kind"]);
        Assert.Equal("orders/report.py is \"out of scope\"", (string?)first["claim"]);
        Assert.Equal("local/m", (string?)first["model"]);
        Assert.Equal(1, (int)first["attempts"]!);
        Assert.Equal(Path.GetFullPath(Path.Combine(plan.PlanDir, "logs/r/a/attempt-1")), (string?)first["logDir"]);
        Assert.Equal("blocked", (string?)status["tasks"]![1]!["outcome"]);
    }

    /// <summary>Stopped by its checks, not by its agent: the checks are listed and no claim is invented.</summary>
    [Fact]
    public async Task ATaskThatRanOutOfRetries_ListsItsFailedChecks_AndClaimsNothing()
    {
        using StatePlanBuilder plan = TwoTaskPlan();
        WriteJournal(plan, Ended(), new()
        {
            ["01-first"] = Settled(JournalTaskStatus.NeedsHuman, AttemptOutcome.GuardrailFailed, failed: "01-tests-pass"),
            ["02-second"] = new() { Status = JournalTaskStatus.Blocked }
        });
        WriteEvents(plan, """{"kind":"task-settled","taskId":"01-first","question":"from an earlier attempt"}""");

        JsonNode first = (await StatusAsync(plan.PlanDir))["tasks"]![0]!;

        Assert.Equal("guardrail-failed", (string?)first["lastAttemptOutcome"]);
        Assert.Equal("01-tests-pass", (string?)first["failedGuardrails"]![0]!["name"]);
        Assert.Equal("2 failed", (string?)first["failedGuardrails"]![0]!["reason"]);
        Assert.Null(first["kind"]);
        Assert.Null(first["claim"]);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)] // every task is green, and the whole-repo gate is not
    public async Task SucceededMeansEveryTaskAndEveryGate(bool gateFailed, bool expected)
    {
        using StatePlanBuilder plan = TwoTaskPlan();
        WriteJournal(plan, Ended(), AllGreen(), gateFailed
            ? new RunHalt
            {
                Kind = RunHaltKind.PlanGuardrailFailed, HaltedAt = At, Headline = "gate failed",
                FailedChecks = [new FailedGuardrail { Name = "01-suite", Reason = "red" }]
            }
            : null);

        JsonNode status = await StatusAsync(plan.PlanDir);

        Assert.Equal(expected, (bool)status["succeeded"]!);
        Assert.Equal(gateFailed ? "plan-guardrail-failed" : null, (string?)status["halt"]?["kind"]);
    }

    /// <summary>A live run's tasks can all be green before its last gate has run.</summary>
    [Fact]
    public async Task ARunThatIsStillGoing_HasNotSucceededYet()
    {
        using StatePlanBuilder plan = TwoTaskPlan();
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        WriteJournal(plan, new RunOwner { Pid = self.Id, ProcessStartedAt = self.StartTime, Host = RunLiveness.ThisHost() }, AllGreen());

        JsonNode status = await StatusAsync(plan.PlanDir);

        Assert.Equal("running", (string?)status["state"]);
        Assert.False((bool)status["succeeded"]!);
    }

    [Fact]
    public async Task APlanNeverRun_ListsItsTasksAsPending()
    {
        using StatePlanBuilder plan = TwoTaskPlan();

        JsonNode status = await StatusAsync(plan.PlanDir);

        Assert.Equal("not-run", (string?)status["state"]);
        Assert.All(status["tasks"]!.AsArray(), task => Assert.Equal("pending", (string?)task!["outcome"]));
    }

    [Fact]
    public async Task APlanThatCannotBeLoaded_IsStillJson_AndExitsOne()
    {
        JsonNode status = await StatusAsync(Path.Combine(Path.GetTempPath(), "no-such-plan-852"), ExitCodes.HarnessError);

        Assert.Contains("GR1001", (string?)status["details"]![0], StringComparison.Ordinal);
    }

    /// <summary>Notices go to stderr, so stdout parses. Giving the plan's <c>.md</c> prints one.</summary>
    [Fact]
    public async Task ANotice_StaysOutOfTheJson()
    {
        using StatePlanBuilder plan = TwoTaskPlan();
        string source = plan.PlanDir + ".md";
        File.WriteAllText(source, "# plan\n");
        try
        {
            Assert.Equal("not-run", (string?)(await StatusAsync(source))["state"]);
        }
        finally
        {
            File.Delete(source);
        }
    }

    // ─── helpers ──────────────────────────────────────────────────────────────────────

    private static async Task<JsonNode> StatusAsync(string folder, int expectedExit = ExitCodes.Success)
    {
        var io = new StringConsoleIo();
        var root = new RootCommand("test root");
        root.Add(StatusCommand.Create(io));
        Assert.Equal(expectedExit, await root.Parse(["status", folder, "--json"])
            .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken));
        return JsonNode.Parse(io.OutText)!;
    }

    private static StatePlanBuilder TwoTaskPlan() =>
        new StatePlanBuilder().AddTask("01-first").AddTask("02-second", dependsOn: "01-first");

    private static RunOwner Ended() =>
        new() { Pid = 1, ProcessStartedAt = At, Host = RunLiveness.ThisHost(), FinishedAt = At.AddMinutes(5) };

    private static Dictionary<string, TaskJournalEntry> AllGreen() => new()
    {
        ["01-first"] = Settled(JournalTaskStatus.Succeeded, AttemptOutcome.Succeeded),
        ["02-second"] = Settled(JournalTaskStatus.Succeeded, AttemptOutcome.Succeeded)
    };

    private static TaskJournalEntry Settled(JournalTaskStatus status, AttemptOutcome outcome, string? kind = null, string? failed = null) => new()
    {
        Status = status,
        Attempts =
        [
            new AttemptRecord
            {
                Attempt = 1, StartedAt = At, EndedAt = At, Outcome = outcome, LogDir = "logs/r/a/attempt-1", NeedsHumanKind = kind,
                FailedGuardrails = failed is null ? [] : [new FailedGuardrail { Name = failed, Reason = "2 failed" }],
                Provenance = new AttemptProvenance { Model = "local/m" }
            }
        ]
    };

    private static void WriteJournal(
        StatePlanBuilder plan, RunOwner owner, Dictionary<string, TaskJournalEntry> tasks, RunHalt? halt = null)
    {
        var document = new JournalDocument { RunId = RunId, PlanHash = "sha256:test", Tasks = tasks, Owner = owner, Halt = halt };
        string path = RunJournal.PathFor(plan.PlanDir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(document, JournalJson.Options));
    }

    private static void WriteEvents(StatePlanBuilder plan, params string[] lines)
    {
        string folder = Directory.CreateDirectory(Path.Combine(plan.PlanDir, "logs", RunId)).FullName;
        File.WriteAllText(Path.Combine(folder, "events.jsonl"), string.Join('\n', lines));
    }
}
