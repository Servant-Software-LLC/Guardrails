using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Guardrails.Core.Model;

namespace Guardrails.Core.Execution;

/// <summary>
/// The SECOND projection off the <see cref="IRunObserver"/> seam (plan 34 §5) — the render-FIDELITY
/// stream <c>guardrails attach</c> replays into a real <see cref="IRunObserver"/> (the live table). It is
/// deliberately NOT the same file as <c>events.jsonl</c> (<see cref="RunEventStream"/>'s job): that stream
/// is semantic and low-frequency for a supervising agent, while a renderer needs every call verbatim,
/// including the live-only ones (elapsed time, the guardrail currently executing) a filtered agent stream
/// would starve.
///
/// <para>A DECORATOR, wrapping the real <paramref name="inner"/> observer of a run. Every call is:</para>
/// <list type="number">
///   <item>appended as one JSON line to <c>observer.jsonl</c> in the given directory, naming the member and
///     carrying its arguments — so reading the file back reproduces the exact call sequence, in order, which
///     is the property <c>guardrails attach</c> depends on to drive a REAL <see cref="LiveRunObserver"/> in a
///     second terminal (not a reimplementation of it);</item>
///   <item>forwarded to <paramref name="inner"/> — this decorator must never be the run's only observer.</item>
/// </list>
///
/// <para>Every member is declared EXPLICITLY, not left to the interface's default no-op body: §3 of plan 34
/// names the exact trap — <c>IRunObserver</c>'s default-implemented members mean a decorator that omits one
/// silently swallows that event in every mode, the same defect already fixed four times over
/// (<see cref="IRunObserver.VerifierAdvisoryFound"/>, <see cref="IRunObserver.AttemptModelResolved"/>,
/// <see cref="IRunObserver.WaveGateFinished"/>, <see cref="IRunObserver.WaveBreakdownStarting"/>). A
/// projection whose entire purpose is "record every observed call" cannot itself rely on that default body,
/// or the "every" is false from the day it ships.</para>
///
/// <para>Each call opens, appends, and closes <c>observer.jsonl</c> under one in-process lock — so a line is
/// flushed to disk the moment it is written (no buffered writer straddling calls) and the handle is never
/// held open between calls, letting <c>guardrails attach</c>'s tailing readers open their own read-only,
/// share-everything handle without contending for it.</para>
/// </summary>
public sealed class ObserverProjection : IRunObserver
{
    private const string FileName = "observer.jsonl";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// The member carrying WHEN the recorded call happened. Every line has one (issue #637).
    /// <para><b>Why the line needs its own clock.</b> <c>guardrails attach</c> replays this file into a real
    /// <c>LiveRunObserver</c>, and that observer starts a task's timer from <i>the moment it observes
    /// <c>TaskStarting</c></i>. That is exactly right live and exactly wrong on replay: an operator attaching
    /// to an unattended run saw a task that had been running for twenty minutes show a clock starting from
    /// zero — and re-attaching reset it again. The failure is in the reassuring direction, on the surface
    /// whose first job is answering "is this thing stuck?".</para>
    /// <para>Recording the time HERE rather than having attach infer it from <c>run.json</c> keeps this file
    /// self-sufficient, which is what attach's own design assumes: it replays a recorded call sequence, and a
    /// replay that must consult a second file for its clock is not a replay. It is also the rule #585 already
    /// set for the event stream — a timestamp records when the event OCCURRED, not when a reader got to it.</para>
    /// </summary>
    public const string OccurredAtMember = "at";

    private readonly IRunObserver _inner;
    private readonly string _directory;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _writeLock = new();

    /// <param name="inner">The real observer (live or console) every call is forwarded to, verbatim.</param>
    /// <param name="directory">
    /// The run's <c>logs/&lt;runId&gt;/</c> tree — <c>observer.jsonl</c> is appended to inside it.
    /// </param>
    /// <param name="now">
    /// The occurrence clock stamped onto every line, injectable so a test can assert the recorded value
    /// rather than race one. Defaults to <see cref="DateTimeOffset.UtcNow"/>.
    /// </param>
    public ObserverProjection(IRunObserver inner, string directory, Func<DateTimeOffset>? now = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// The occurrence time recorded on one <c>observer.jsonl</c> line, or <c>null</c> when the line carries
    /// none or carries something unparseable. This lives beside the writer on purpose — the producer and the
    /// reader of a format belong together, and <c>Guardrails.Cli</c> has no <c>InternalsVisibleTo</c>, so a
    /// pure function here is the seam a test can actually reach (<c>ConsoleRunObserver</c>'s precedent).
    ///
    /// <para><b>Null is a first-class answer, not a defect.</b> Every run recorded before #637 has lines
    /// without this member, and those files must still replay — the caller falls back to its own wall clock,
    /// which is precisely today's behaviour. An unparseable value is treated the same way for the same
    /// reason: a replay that refuses to render is worse than one whose clock is no better than it was.</para>
    /// </summary>
    public static DateTimeOffset? OccurredAt(JsonNode? line)
    {
        JsonNode? at = line?[OccurredAtMember];
        if (at is null)
        {
            return null;
        }

        return DateTimeOffset.TryParse(
            at.GetValue<string?>(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out DateTimeOffset parsed)
            ? parsed
            : null;
    }

    public void TaskStarting(TaskNode task)
    {
        Append(new JsonObject { ["member"] = "TaskStarting", ["taskId"] = task.Id });
        _inner.TaskStarting(task);
    }

    /// <summary>
    /// Issue #722 — recorded so a replayed run shows the wait exactly where it happened. Declared
    /// explicitly, like every member here: a default body inherited by this projection would make its own
    /// "every observed call" contract false.
    /// </summary>
    public void TaskWaitingOnWorktree(TaskNode task, string operation)
    {
        Append(new JsonObject
        {
            ["member"] = "TaskWaitingOnWorktree",
            ["taskId"] = task.Id,
            ["operation"] = operation
        });
        _inner.TaskWaitingOnWorktree(task, operation);
    }

    public void AttemptStarting(TaskNode task, int attempt, int budget, int attemptNumber)
    {
        Append(new JsonObject
        {
            ["member"] = "AttemptStarting",
            ["taskId"] = task.Id,
            ["attempt"] = attempt,
            ["budget"] = budget,
            // #798: the journal's number (the attempt-N log dir). OPTIONAL on read — a file written before
            // #798 lacks it, and the replay falls back to `attempt`, which is what those runs displayed.
            ["attemptNumber"] = attemptNumber
        });
        _inner.AttemptStarting(task, attempt, budget, attemptNumber);
    }

    public void AttemptModelResolved(TaskNode task, int attempt, string model, string? requestedModel)
    {
        Append(new JsonObject
        {
            ["member"] = "AttemptModelResolved",
            ["taskId"] = task.Id,
            ["attempt"] = attempt,
            ["model"] = model,
            ["requestedModel"] = requestedModel
        });
        _inner.AttemptModelResolved(task, attempt, model, requestedModel);
    }

    public void AttemptRouteResolved(
        TaskNode task, int attempt, string runner, string model, string? tier, string? requestedTier)
    {
        Append(new JsonObject
        {
            ["member"] = "AttemptRouteResolved",
            ["taskId"] = task.Id,
            ["attempt"] = attempt,
            ["runner"] = runner,
            ["model"] = model,
            ["tier"] = tier,
            ["requestedTier"] = requestedTier
        });
        _inner.AttemptRouteResolved(task, attempt, runner, model, tier, requestedTier);
    }

    /// <summary>
    /// Flattens the WHOLE <see cref="Journal.AttemptRecord"/> onto the line, not just <c>attempt</c>/
    /// <c>outcome</c> — every <c>required</c> member (<c>startedAt</c>/<c>endedAt</c>/<c>logDir</c>
    /// besides the two already carried) plus every optional the record actually holds. A replay
    /// rebuilding this record off the wire (<c>AttachCommand</c>) needs the required five to construct
    /// one at all; omitting even one turns every replay of this attempt into a silently skipped line.
    /// </summary>
    public void AttemptFinished(TaskNode task, Journal.AttemptRecord record)
    {
        Append(new JsonObject
        {
            ["member"] = "AttemptFinished",
            ["taskId"] = task.Id,
            ["attempt"] = record.Attempt,
            ["startedAt"] = JsonValue.Create(record.StartedAt),
            ["endedAt"] = JsonValue.Create(record.EndedAt),
            ["outcome"] = record.Outcome.ToString(),
            ["logDir"] = record.LogDir,
            ["costUsd"] = JsonValue.Create(record.CostUsd),
            ["inputTokens"] = JsonValue.Create(record.Usage?.InputTokens),
            ["outputTokens"] = JsonValue.Create(record.Usage?.OutputTokens),
            ["gateway"] = record.Provenance?.Gateway,
            ["backendModel"] = record.Provenance?.BackendModel,
            ["turns"] = JsonValue.Create(record.Turns),
            ["needsHumanKind"] = record.NeedsHumanKind,
            ["model"] = record.Provenance?.Model,
            ["runner"] = record.Provenance?.Runner,
            ["tier"] = record.Provenance?.Tier,
            ["tierSource"] = record.Provenance?.TierSource?.ToString(),
            // #816: the write-scope facts the record carries, so an attached client rebuilds the same record.
            ["scopeRevertedPaths"] = record.ScopeRevertedPaths is { } reverted
                ? new JsonArray(reverted.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray())
                : null,
            ["writeScopeNotChecked"] = record.WriteScopeNotChecked
        });
        _inner.AttemptFinished(task, record);
    }

    /// <summary>#810: a host sleep, recorded like every other call.</summary>
    public void HostSlept(DateTimeOffset from, DateTimeOffset to, TimeSpan sleptFor, IReadOnlyList<string> inFlight)
    {
        Append(new JsonObject
        {
            ["member"] = "HostSlept",
            ["from"] = JsonValue.Create(from),
            ["to"] = JsonValue.Create(to),
            ["sleptForSeconds"] = JsonValue.Create((long)Math.Round(sleptFor.TotalSeconds)),
            ["inFlight"] = new JsonArray([.. inFlight.Select(x => (JsonNode?)JsonValue.Create(x))])
        });
        _inner.HostSlept(from, to, sleptFor, inFlight);
    }

    /// <summary>#811: the stall watchdog's verdict, recorded like every other call (seconds, not TimeSpan strings).</summary>
    public void AttemptStalled(
        TaskNode task, int attempt, TimeSpan bound, TimeSpan silentFor, int suspendsObserved,
        string? contextManagement, string? contextManagementDetail)
    {
        Append(new JsonObject
        {
            ["member"] = "AttemptStalled",
            ["taskId"] = task.Id,
            ["attempt"] = attempt,
            ["boundSeconds"] = JsonValue.Create((long)Math.Round(bound.TotalSeconds)),
            ["silentSeconds"] = JsonValue.Create((long)Math.Round(silentFor.TotalSeconds)),
            ["suspends"] = suspendsObserved,
            ["contextManagement"] = contextManagement,
            ["contextManagementDetail"] = contextManagementDetail
        });
        _inner.AttemptStalled(task, attempt, bound, silentFor, suspendsObserved, contextManagement, contextManagementDetail);
    }

    /// <summary>
    /// Recorded as its OWN line, not merely forwarded: this class's documented contract above is "every
    /// call is appended … and forwarded" — a run-scoped member that only forwarded would make that "every"
    /// false for the one call that brackets the whole stream.
    /// </summary>
    public void RunFinished(int? exitCode, string? faultKind)
    {
        Append(new JsonObject
        {
            ["member"] = "RunFinished",
            ["exitCode"] = JsonValue.Create(exitCode),
            ["faultKind"] = faultKind
        });
        _inner.RunFinished(exitCode, faultKind);
    }

    public void TaskFinished(TaskResult result)
    {
        Append(new JsonObject
        {
            ["member"] = "TaskFinished",
            ["taskId"] = result.TaskId,
            ["outcome"] = result.Outcome.ToString(),
            ["summary"] = result.Summary
        });
        _inner.TaskFinished(result);
    }

    public void GuardrailFinished(TaskNode task, GuardrailResult result)
    {
        Append(new JsonObject
        {
            ["member"] = "GuardrailFinished",
            ["taskId"] = task.Id,
            ["name"] = result.Name,
            ["passed"] = result.Passed,
            ["reason"] = result.Reason
        });
        _inner.GuardrailFinished(task, result);
    }

    public void PlanHashMismatch(string previousPlanHash)
    {
        Append(new JsonObject { ["member"] = "PlanHashMismatch", ["previousPlanHash"] = previousPlanHash });
        _inner.PlanHashMismatch(previousPlanHash);
    }

    public void ParallelismClampedNoProvider(int requested)
    {
        Append(new JsonObject { ["member"] = "ParallelismClampedNoProvider", ["requested"] = requested });
        _inner.ParallelismClampedNoProvider(requested);
    }

    public void CleanupFailed(string owner, Exception error)
    {
        Append(new JsonObject
        {
            ["member"] = "CleanupFailed",
            ["owner"] = owner,
            ["error"] = error.Message
        });
        _inner.CleanupFailed(owner, error);
    }

    public void PromptPaused(TaskNode task, string reason, TimeSpan backoff, int pauseCount)
    {
        Append(new JsonObject
        {
            ["member"] = "PromptPaused",
            ["taskId"] = task.Id,
            ["reason"] = reason,
            ["backoffSeconds"] = backoff.TotalSeconds,
            ["pauseCount"] = pauseCount
        });
        _inner.PromptPaused(task, reason, backoff, pauseCount);
    }

    public void OutOfScopeStripped(TaskNode task, IReadOnlyList<WriteScopeOffense> stripped)
    {
        var strippedPaths = new JsonArray();
        foreach (WriteScopeOffense offense in stripped)
        {
            strippedPaths.Add(JsonValue.Create(offense.Path));
        }

        Append(new JsonObject
        {
            ["member"] = "OutOfScopeStripped",
            ["taskId"] = task.Id,
            ["strippedPaths"] = strippedPaths
        });
        _inner.OutOfScopeStripped(task, stripped);
    }

    public void OutsideWritesFound(
        TaskNode task, int attempt, IReadOnlyList<Journal.OutsideWrite> writes, IReadOnlyList<string> notChecked)
    {
        Append(new JsonObject
        {
            ["member"] = "OutsideWritesFound",
            ["taskId"] = task.Id,
            ["attempt"] = attempt,
            ["writes"] = System.Text.Json.JsonSerializer.SerializeToNode(writes, Journal.JournalJson.Options),
            ["notChecked"] = System.Text.Json.JsonSerializer.SerializeToNode(notChecked)
        });
        _inner.OutsideWritesFound(task, attempt, writes, notChecked);
    }

    public void WriteScopeNotChecked(TaskNode task, int attempt, string reason)
    {
        Append(new JsonObject
        {
            ["member"] = "WriteScopeNotChecked",
            ["taskId"] = task.Id,
            ["attempt"] = attempt,
            ["reason"] = reason
        });
        _inner.WriteScopeNotChecked(task, attempt, reason);
    }

    public void InterruptedAttemptChangesFound(TaskNode task, IReadOnlyList<WriteScopeOffense> paths, string? patchPath)
    {
        var changed = new JsonArray();
        foreach (WriteScopeOffense offense in paths)
        {
            changed.Add(JsonValue.Create(offense.Path));
        }

        Append(new JsonObject
        {
            ["member"] = "InterruptedAttemptChangesFound",
            ["taskId"] = task.Id,
            ["paths"] = changed,
            ["patchPath"] = patchPath
        });
        _inner.InterruptedAttemptChangesFound(task, paths, patchPath);
    }

    public void DecisionRecorded(DecisionEntry entry)
    {
        Append(new JsonObject
        {
            ["member"] = "DecisionRecorded",
            ["boundary"] = entry.Boundary,
            ["policy"] = entry.Policy,
            ["decision"] = entry.Decision,
            ["subject"] = entry.Subject,
            ["headline"] = entry.Headline
        });
        _inner.DecisionRecorded(entry);
    }

    public void VerifierAdvisoryFound(string taskId, string finding)
    {
        Append(new JsonObject { ["member"] = "VerifierAdvisoryFound", ["taskId"] = taskId, ["finding"] = finding });
        _inner.VerifierAdvisoryFound(taskId, finding);
    }

    public void OverwatchNoVerdict(string taskId, string reason)
    {
        Append(new JsonObject { ["member"] = "OverwatchNoVerdict", ["taskId"] = taskId, ["reason"] = reason });
        _inner.OverwatchNoVerdict(taskId, reason);
    }

    public void WaveStarting(WaveNode wave, int index, int total)
    {
        Append(new JsonObject
        {
            ["member"] = "WaveStarting",
            ["waveDir"] = wave.Dir,
            ["index"] = index,
            ["total"] = total
        });
        _inner.WaveStarting(wave, index, total);
    }

    public void WaveFinished(WaveNode wave, Journal.WaveStatus status, bool skipped)
    {
        Append(new JsonObject
        {
            ["member"] = "WaveFinished",
            ["waveDir"] = wave.Dir,
            ["status"] = status.ToString(),
            ["skipped"] = skipped
        });
        _inner.WaveFinished(wave, status, skipped);
    }

    public void WaveDelivered(WaveNode wave, Journal.WaveDeliveredRecord delivery)
    {
        var covers = new JsonArray();
        foreach (string coveredWave in delivery.Covers)
        {
            covers.Add(JsonValue.Create(coveredWave));
        }

        Append(new JsonObject
        {
            ["member"] = "WaveDelivered",
            ["waveDir"] = wave.Dir,
            ["commit"] = delivery.Commit,
            ["covers"] = covers
        });
        _inner.WaveDelivered(wave, delivery);
    }

    public void WaveGateFinished(
        WaveNode wave, bool isEntryGate, IReadOnlyList<Journal.PlanPreflightCheck> checks)
    {
        var checkArray = new JsonArray();
        foreach (Journal.PlanPreflightCheck check in checks)
        {
            checkArray.Add(new JsonObject
            {
                ["name"] = check.Name,
                ["passed"] = check.Passed,
                ["reason"] = check.Reason
            });
        }

        Append(new JsonObject
        {
            ["member"] = "WaveGateFinished",
            ["waveDir"] = wave.Dir,
            ["isEntryGate"] = isEntryGate,
            ["checks"] = checkArray
        });
        _inner.WaveGateFinished(wave, isEntryGate, checks);
    }

    public void TerminalGateStarting(IReadOnlyList<string> checkNames, DateTimeOffset startedAt)
    {
        Append(new JsonObject
        {
            ["member"] = "TerminalGateStarting",
            ["checkCount"] = checkNames.Count,
            ["startedAt"] = startedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
        });
        _inner.TerminalGateStarting(checkNames, startedAt);
    }

    public void TerminalGateFinished(bool passed, IReadOnlyList<string> failedNames)
    {
        Append(new JsonObject
        {
            ["member"] = "TerminalGateFinished",
            ["passed"] = passed,
            ["failedCount"] = failedNames.Count
        });
        _inner.TerminalGateFinished(passed, failedNames);
    }

    public void WaveBreakdownPaused(
        WaveBreakdownContext context, string reason, TimeSpan wait, int probe,
        DateTimeOffset? resetInstant, TimeSpan waitedSoFar)
    {
        Append(new JsonObject
        {
            ["member"] = "WaveBreakdownPaused",
            ["waveDir"] = context.WaveDir,
            ["probe"] = probe,
            ["waitSeconds"] = wait.TotalSeconds,
            ["hasReset"] = resetInstant is not null
        });
        _inner.WaveBreakdownPaused(context, reason, wait, probe, resetInstant, waitedSoFar);
    }

    public void WaveBreakdownStarting(WaveBreakdownContext context)
    {
        Append(new JsonObject
        {
            ["member"] = "WaveBreakdownStarting",
            ["waveDir"] = context.WaveDir,
            ["index"] = context.Index,
            ["total"] = context.Total
        });
        _inner.WaveBreakdownStarting(context);
    }

    public void WaveBreakdownFinished(
        WaveBreakdownContext context, TimeSpan elapsed, int authoredTaskCount, string? failureKind,
        WaveNode? authoredWave)
    {
        Append(new JsonObject
        {
            ["member"] = "WaveBreakdownFinished",
            ["waveDir"] = context.WaveDir,
            ["elapsedSeconds"] = elapsed.TotalSeconds,
            ["authoredTaskCount"] = authoredTaskCount,
            ["failureKind"] = failureKind,
            ["authoredWaveDir"] = authoredWave?.Dir
        });
        _inner.WaveBreakdownFinished(context, elapsed, authoredTaskCount, failureKind, authoredWave);
    }

    public void SuppliedResourcesCommitted(IReadOnlyList<string> paths, string commit, string by)
    {
        var pathArray = new JsonArray();
        foreach (string path in paths)
        {
            pathArray.Add(JsonValue.Create(path));
        }

        Append(new JsonObject
        {
            ["member"] = "SuppliedResourcesCommitted",
            ["paths"] = pathArray,
            ["commit"] = commit,
            ["by"] = by
        });
        _inner.SuppliedResourcesCommitted(paths, commit, by);
    }

    /// <summary>
    /// Append one compact single-line JSON object to <c>observer.jsonl</c>, opening, writing (with an
    /// explicit flush on close), and closing the handle on EVERY call rather than holding a buffered
    /// writer across calls. Two things depend on that: the line is durable the instant this method
    /// returns ("flushed as it happens"), and no handle is ever held open between calls for a concurrent
    /// tailing reader to contend with. <see cref="FileShare.ReadWrite"/> lets such a reader open its own
    /// handle even in the narrow window this one IS open. The in-process lock serializes concurrent
    /// callers (M4 workers emit events from multiple threads) so lines are never interleaved or lost to a
    /// sharing violation between two writers.
    /// </summary>
    private void Append(JsonObject line)
    {
        // Stamped centrally rather than at each of the member methods: "every line carries one" is then a
        // property of the writer, not a convention fifteen call sites have to keep remembering. Round-trip
        // ("O") so the value survives a parse exactly, offset included.
        line[OccurredAtMember] = JsonValue.Create(_now().ToString("O", CultureInfo.InvariantCulture));

        string json = line.ToJsonString();
        lock (_writeLock)
        {
            Directory.CreateDirectory(_directory);
            string path = Path.Combine(_directory, FileName);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream, Utf8NoBom);
            writer.Write(json);
            writer.Write('\n');
        }
    }
}
