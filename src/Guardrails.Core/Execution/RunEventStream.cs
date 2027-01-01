using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Guardrails.Core.Model;

namespace Guardrails.Core.Execution;

/// <summary>
/// The semantic, low-frequency, agent-facing run-event projection off the one emission seam (plan 34):
/// a DECORATOR that sits beside every other <see cref="IRunObserver"/> in the chain and appends one JSON
/// object per line to <c>events.jsonl</c> in the directory it is constructed with (the run's own log
/// directory, <c>logs/&lt;runId&gt;/</c>), stamping each row with the run id it is constructed with
/// explicitly — since no member of <see cref="IRunObserver"/> carries one separately. A supervising agent filters rows on
/// FIELDS (<c>taskId</c>, <c>attempt</c>, …), so a row whose <c>kind</c> it does not recognise is still a
/// visible line rather than an invisible one — the property that would have prevented all three of the
/// stdout-grep failures in issue #585.
///
/// <para><b>Every member is overridden here</b> — including the ones <see cref="IRunObserver"/> gives an
/// empty default body — because a decorator that leaves even one to the interface default silently
/// swallows that event: the trap <see cref="IRunObserver"/> documents on
/// <see cref="IRunObserver.AttemptModelResolved"/>, <see cref="IRunObserver.WaveGateFinished"/>,
/// <see cref="IRunObserver.VerifierAdvisoryFound"/> and <see cref="IRunObserver.WaveBreakdownStarting"/>.
/// Every member forwards to the inner observer; the members that also append a row are the task/attempt
/// LIFECYCLE ones listed below.</para>
///
/// <para><b>Emitted kinds</b> (issue #595 — the original shipped only <c>attempt-finished</c>, which left
/// a consumer unable to tell a healthy run that has not finished its first attempt from a run that never
/// started, the very ambiguity #585 exists to remove):
/// <list type="bullet">
///   <item><c>task-waiting-on-worktree</c> — a dequeued task is waiting on the git that builds its
///         worktree, carrying the <c>operation</c> in words. An OBSERVATION with a start time and no
///         paired "finished" row (the task's own <c>task-started</c> ends it) — never a verdict, because
///         the harness cannot tell a slow git from a hung one (issue #722).</item>
///   <item><c>task-started</c> — a task entered execution. The FIRST of these is a run's liveness proof.</item>
///   <item><c>attempt-started</c> — an attempt began: <c>attempt</c> (the journal's number, the same as its
///         <c>attempt-finished</c> row and its <c>attempt-N</c> log dir), plus <c>runAttempt</c>/<c>budget</c>, its
///         position within this run's budget (#798).</item>
///   <item><c>guardrail-finished</c> — one guardrail settled: <c>guardrail</c>, <c>passed</c>, and on
///         failure the <c>detail</c> a supervisor would otherwise open <c>feedback.md</c> to read.</item>
///   <item><c>attempt-finished</c> — an attempt settled, carrying the journal's own attempt record
///         (<see cref="Journal.AttemptRecord"/>): <c>outcome</c>, <c>costUsd</c>, <c>turns</c>,
///         <c>model</c>/<c>tier</c>/<c>runner</c>, <c>startedAt</c>/<c>endedAt</c>, and
///         <c>needsHumanKind</c>.</item>
///   <item><c>attempt-stalled</c> — the stall watchdog killed an attempt's session (#811): <c>attempt</c>,
///         <c>boundSeconds</c>, <c>silentSeconds</c>, <c>suspends</c> (host suspends it discounted), and, when the
///         session's context management failed, <c>contextManagement</c> (<c>compaction-failed</c>) with the runner's
///         error text in <c>detail</c>. Written before the attempt's own <c>attempt-finished</c> row.</item>
///   <item><c>host-slept</c> — the host was asleep (#810): <c>from</c>, <c>to</c>, <c>sleptForSeconds</c>, and
///         <c>inFlight</c>, the attempts that were running. Run-scoped: no <c>taskId</c>.</item>
///   <item><c>task-settled</c> — a task reached a terminal outcome.</item>
///   <item><c>run-finished</c> — the run itself reached a terminal outcome, carrying <c>exitCode</c> and
///         <c>faultKind</c>. It is run-scoped, not task-scoped, so it carries no <c>taskId</c>.</item>
///   <item><c>observer-fault</c> — an observer threw and was isolated (#803); see <see cref="ObserverFaulted"/>.
///         Run-scoped, no <c>taskId</c>.</item>
/// </list></para>
///
/// <para><b>Row shape.</b> The row is the telemetry corpus row (<see cref="Telemetry.TelemetryRow"/>)
/// emitted LIVE rather than at settle: <c>runId</c>/<c>taskId</c>/<c>attempt</c>/<c>outcome</c> are the
/// same fields, the same wire tokens (<see cref="Journal.JournalJson.OutcomeToken"/>), that the settled
/// row carries. <c>kind</c>, <c>at</c> and <c>bracket</c> exist only because a live stream needs them
/// and a settled row does not: <c>kind</c> discriminates the event, <c>at</c> is when it was observed,
/// and <c>bracket</c> (design §4.2) is what makes the delivery key <c>(runId, bracket, seq)</c> rather
/// than <c>(runId, seq)</c> — <c>seq</c> restarts at 1 in every new process, so a resumed run re-emits
/// <c>seq: 1</c> under the SAME <c>runId</c>, and a receiver deduplicating on <c>(runId, seq)</c> alone
/// would silently discard an entire resumed run. Fields that do not apply to a kind are OMITTED rather
/// than written null, so a consumer testing for a field's presence gets a straight answer.</para>
///
/// <para><b>The wire copy</b> a webhook dispatcher receives through <c>onRow</c> (issue #585 layer 3,
/// design §3.1) differs from this file's line in EXACTLY ONE field, and only ever <c>detail</c> — and
/// only when the row HAS one: withheld by default, or capped when <c>includeDetail</c> opts in (§6.3).
/// Every other field, including <c>bracket</c> itself, is byte-identical between the two.</para>
/// </summary>
public sealed class RunEventStream : IRunObserver
{
    private static readonly JsonSerializerOptions LineOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,

        // A row carries only the fields its kind defines: `task-started` has no attempt, `guardrail-finished`
        // no outcome. Writing them as explicit nulls would make "absent" and "null" indistinguishable to a
        // consumer filtering on FIELDS, which is this stream's whole contract.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IRunObserver _inner;
    private readonly string _directory;
    private readonly string _runId;
    private readonly Action<EventDelivery>? _onRow;
    private readonly bool _includeDetail;
    private readonly object _gate = new();

    /// <summary>The last <c>seq</c> assigned. Mutated only inside <see cref="_gate"/>.</summary>
    private int _seq;

    /// <summary>
    /// <c>&lt;unix-ms&gt;-&lt;4 lowercase hex&gt;</c>, generated ONCE per process here in the constructor
    /// and stamped on every row (design §4.2). The millisecond prefix is what lets a receiver ORDER two
    /// brackets across a resume; the random suffix is what keeps two processes that start in the same
    /// millisecond distinct. Deliberately NOT a timestamp anyone should compute elapsed time from — same
    /// reason <see cref="EventRow.At"/> is not.
    /// </summary>
    private readonly string _bracket;

    /// <param name="inner">The real observer every event is forwarded to.</param>
    /// <param name="directory">The run's log directory; events land in <c>events.jsonl</c> underneath it.</param>
    /// <param name="runId">
    /// The run's own id, as the composition root already knows it — never derived from
    /// <paramref name="directory"/>'s name, which merely resembles it.
    /// </param>
    /// <param name="onRow">
    /// OPTIONAL second destination for each row (#585 layer 3): the delivery the webhook dispatcher queues.
    /// Invoked on the RUN's own thread, INSIDE the append lock, so it MUST return in microseconds and MUST
    /// NOT throw — a throw here would propagate into a Scheduler worker while holding <c>_gate</c>, and a
    /// delivery mechanism is never permitted to affect the run (§8.3). Enqueue and return; a full queue is a
    /// recorded DROP, never a wait. Null = no webhook endpoint, and the byte-identical behavior of today.
    /// </param>
    /// <param name="includeDetail">
    /// Whether <paramref name="onRow"/>'s copy carries the free-text <c>detail</c> field (§8.3). The
    /// events.jsonl row is NEVER affected either way.
    /// </param>
    public RunEventStream(
        IRunObserver inner, string directory, string runId,
        Action<EventDelivery>? onRow = null, bool includeDetail = false)
    {
        _inner = inner;
        _directory = directory;
        _runId = runId;
        _onRow = onRow;
        _includeDetail = includeDetail;
        _bracket = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Random.Shared.Next(0x1_0000):x4}";
    }

    /// <summary>
    /// The wire token for the issue-#722 waiting row. Public because <c>guardrails status</c> is its one
    /// READER, and a hand-copied literal there is exactly how a reader comes to disagree with the writer it
    /// is reading.
    /// </summary>
    public const string WaitingOnWorktreeKind = "task-waiting-on-worktree";

    /// <inheritdoc/>
    public void TaskStarting(TaskNode task)
    {
        _inner.TaskStarting(task);

        AppendLine(new EventRow
        {
            Kind = "task-started",
            RunId = _runId,
            TaskId = task.Id
        });
    }

    /// <summary>
    /// Issue #722. The row states WHAT is being waited on and — through the envelope's <c>at</c> — WHEN the
    /// wait began, and nothing else: no outcome, no detail, nothing a consumer could mistake for the
    /// harness's own judgement about a wait it is not entitled to judge.
    /// </summary>
    public void TaskWaitingOnWorktree(TaskNode task, string operation)
    {
        _inner.TaskWaitingOnWorktree(task, operation);

        AppendLine(new EventRow
        {
            Kind = WaitingOnWorktreeKind,
            RunId = _runId,
            TaskId = task.Id,
            Operation = operation
        });
    }

    /// <inheritdoc/>
    public void AttemptStarting(TaskNode task, int attempt, int budget, int attemptNumber)
    {
        _inner.AttemptStarting(task, attempt, budget, attemptNumber);

        AppendLine(new EventRow
        {
            Kind = "attempt-started",
            RunId = _runId,
            TaskId = task.Id,
            // #798: `attempt` is the JOURNAL number — the same value the matching attempt-finished row carries
            // and the N of the attempt-N log dir. Before #798 it was the per-run index, so on a resumed task the
            // two rows of ONE attempt disagreed. The per-run position rides beside the budget it counts against.
            Attempt = attemptNumber,
            RunAttempt = attempt,
            Budget = budget
        });
    }

    /// <inheritdoc/>
    public void AttemptModelResolved(TaskNode task, int attempt, string model, string? requestedModel) =>
        _inner.AttemptModelResolved(task, attempt, model, requestedModel);

    /// <inheritdoc/>
    public void AttemptRouteResolved(
        TaskNode task, int attempt, string runner, string model, string? tier, string? requestedTier) =>
        _inner.AttemptRouteResolved(task, attempt, runner, model, tier, requestedTier);

    /// <inheritdoc/>
    public void AttemptFinished(TaskNode task, Journal.AttemptRecord record)
    {
        _inner.AttemptFinished(task, record);

        AppendLine(new EventRow
        {
            Kind = "attempt-finished",
            RunId = _runId,
            TaskId = task.Id,
            Attempt = record.Attempt,
            Outcome = Journal.JournalJson.OutcomeToken(record.Outcome),
            CostUsd = record.CostUsd,
            // #782 §4: a gateway attempt has no cost, so its token usage and gateway ride beside it — a consumer
            // must never read the absent cost as "free".
            Tokens = record.Usage is { } usage ? (long)usage.InputTokens + usage.OutputTokens : null,
            Gateway = record.Provenance?.Gateway,
            Turns = record.Turns,
            // #817: absent when the session compacted nothing.
            Compactions = record.Provenance?.Compactions,
            CompactionFailures = record.Provenance?.CompactionFailures,
            Model = record.Provenance?.Model,
            Tier = record.Provenance?.Tier,
            Runner = record.Provenance?.Runner,
            StartedAt = record.StartedAt,
            EndedAt = record.EndedAt,
            NeedsHumanKind = record.NeedsHumanKind
        });
    }

    /// <inheritdoc/>
    public void AttemptStalled(
        TaskNode task, int attempt, TimeSpan bound, TimeSpan silentFor, int suspendsObserved,
        string? contextManagement, string? contextManagementDetail)
    {
        _inner.AttemptStalled(task, attempt, bound, silentFor, suspendsObserved, contextManagement, contextManagementDetail);

        AppendLine(new EventRow
        {
            Kind = AttemptStalledKind,
            RunId = _runId,
            TaskId = task.Id,
            Attempt = attempt,
            BoundSeconds = (long)Math.Round(bound.TotalSeconds),
            SilentSeconds = (long)Math.Round(silentFor.TotalSeconds),
            Suspends = suspendsObserved,
            ContextManagement = contextManagement,

            // The runner's own error text rides in `detail`, which the webhook copy withholds by default (§8.3).
            Detail = contextManagementDetail
        });
    }

    /// <inheritdoc/>
    public void HostSlept(DateTimeOffset from, DateTimeOffset to, TimeSpan sleptFor, IReadOnlyList<string> inFlight)
    {
        _inner.HostSlept(from, to, sleptFor, inFlight);

        AppendLine(new EventRow
        {
            Kind = HostSleptKind,
            RunId = _runId,
            TaskId = null,
            From = from,
            To = to,
            SleptForSeconds = (long)Math.Round(sleptFor.TotalSeconds),
            InFlight = inFlight.Count > 0 ? inFlight : null
        });
    }

    /// <summary>The wire token for the #810 host-sleep row.</summary>
    public const string HostSleptKind = "host-slept";

    /// <summary>The wire token for the #811 stall-verdict row.</summary>
    public const string AttemptStalledKind = "attempt-stalled";

    /// <inheritdoc/>
    public void RunFinished(int? exitCode, string? faultKind)
    {
        _inner.RunFinished(exitCode, faultKind);

        AppendLine(new EventRow
        {
            Kind = "run-finished",
            RunId = _runId,
            TaskId = null,
            ExitCode = exitCode,
            FaultKind = faultKind
        });
    }

    /// <inheritdoc/>
    public void TaskFinished(TaskResult result)
    {
        _inner.TaskFinished(result);

        AppendLine(new EventRow
        {
            Kind = "task-settled",
            RunId = _runId,
            TaskId = result.TaskId,
            Outcome = TaskOutcomeToken(result.Outcome),
            Detail = result.Summary,

            // #606: the needs-human question, on the row whose `outcome` already means a human is needed —
            // so no consumer has to pattern-match a summary string to find it. Present only on that
            // outcome; every other settle leaves it absent rather than empty.
            Question = result.NeedsHumanQuestion
        });
    }

    /// <inheritdoc/>
    public void GuardrailFinished(TaskNode task, GuardrailResult result)
    {
        _inner.GuardrailFinished(task, result);

        AppendLine(new EventRow
        {
            Kind = "guardrail-finished",
            RunId = _runId,
            TaskId = task.Id,
            Guardrail = result.Name,
            Passed = result.Passed,

            // Only on failure: the reason is what a supervisor would otherwise open feedback.md to read,
            // and a passing guardrail has nothing to say that `passed: true` does not already carry.
            Detail = result.Passed ? null : result.Reason
        });
    }

    /// <inheritdoc/>
    public void PlanHashMismatch(string previousPlanHash) => _inner.PlanHashMismatch(previousPlanHash);

    /// <inheritdoc/>
    public void ParallelismClampedNoProvider(int requested) => _inner.ParallelismClampedNoProvider(requested);

    /// <inheritdoc/>
    public void CleanupFailed(string owner, Exception error) => _inner.CleanupFailed(owner, error);

    /// <inheritdoc/>
    public void PromptPaused(TaskNode task, string reason, TimeSpan backoff, int pauseCount) =>
        _inner.PromptPaused(task, reason, backoff, pauseCount);

    /// <inheritdoc/>
    public void OutOfScopeStripped(TaskNode task, IReadOnlyList<WriteScopeOffense> stripped) =>
        _inner.OutOfScopeStripped(task, stripped);

    /// <inheritdoc/>
    public void OutsideWritesFound(
        TaskNode task, int attempt, IReadOnlyList<Guardrails.Core.Journal.OutsideWrite> writes, IReadOnlyList<string> notChecked) =>
        _inner.OutsideWritesFound(task, attempt, writes, notChecked);

    /// <inheritdoc/>
    public void WriteScopeNotChecked(TaskNode task, int attempt, string reason) =>
        _inner.WriteScopeNotChecked(task, attempt, reason);

    /// <inheritdoc/>
    public void InterruptedAttemptChangesFound(TaskNode task, IReadOnlyList<WriteScopeOffense> paths, string? patchPath) =>
        _inner.InterruptedAttemptChangesFound(task, paths, patchPath);

    /// <inheritdoc/>
    public void DecisionRecorded(DecisionEntry entry) => _inner.DecisionRecorded(entry);

    /// <inheritdoc/>
    public void VerifierAdvisoryFound(string taskId, string finding) => _inner.VerifierAdvisoryFound(taskId, finding);

    /// <inheritdoc/>
    public void OverwatchNoVerdict(string taskId, string reason) => _inner.OverwatchNoVerdict(taskId, reason);

    /// <inheritdoc/>
    public void WaveStarting(Model.WaveNode wave, int index, int total) => _inner.WaveStarting(wave, index, total);

    /// <inheritdoc/>
    public void WaveFinished(Model.WaveNode wave, Journal.WaveStatus status, bool skipped) =>
        _inner.WaveFinished(wave, status, skipped);

    /// <summary>
    /// Forwards only — DECIDED (design 39 §5): a delivery's durable, machine-readable record is
    /// <c>run.json</c>'s <c>waves.&lt;dir&gt;.delivered</c>, persisted before this event is raised, and
    /// <c>events.jsonl</c> gains no <c>wave-delivered</c> kind.
    /// </summary>
    public void WaveDelivered(Model.WaveNode wave, Journal.WaveDeliveredRecord delivery) =>
        _inner.WaveDelivered(wave, delivery);

    /// <inheritdoc/>
    public void WaveGateFinished(
        Model.WaveNode wave, bool isEntryGate, IReadOnlyList<Journal.PlanPreflightCheck> checks) =>
        _inner.WaveGateFinished(wave, isEntryGate, checks);

    /// <inheritdoc/>
    public void TerminalGateStarting(IReadOnlyList<string> checkNames, DateTimeOffset startedAt) =>
        _inner.TerminalGateStarting(checkNames, startedAt);

    public void TerminalGateFinished(bool passed, IReadOnlyList<string> failedNames) =>
        _inner.TerminalGateFinished(passed, failedNames);

    public void WaveBreakdownPaused(
        WaveBreakdownContext context, string reason, TimeSpan wait, int probe,
        DateTimeOffset? resetInstant, TimeSpan waitedSoFar) =>
        _inner.WaveBreakdownPaused(context, reason, wait, probe, resetInstant, waitedSoFar);

    public void WaveBreakdownStarting(WaveBreakdownContext context) => _inner.WaveBreakdownStarting(context);

    /// <inheritdoc/>
    public void WaveBreakdownFinished(
        WaveBreakdownContext context, TimeSpan elapsed, int authoredTaskCount, string? failureKind,
        Model.WaveNode? authoredWave) =>
        _inner.WaveBreakdownFinished(context, elapsed, authoredTaskCount, failureKind, authoredWave);

    /// <inheritdoc/>
    public void SuppliedResourcesCommitted(IReadOnlyList<string> paths, string commit, string by)
    {
        _inner.SuppliedResourcesCommitted(paths, commit, by);

        AppendLine(new EventRow
        {
            Kind = "supplied-resources-committed",
            RunId = _runId,
            TaskId = null,
            Paths = paths,
            Commit = commit,
            By = by
        });
    }

    /// <summary>The wire token for an observer fault (#803).</summary>
    public const string ObserverFaultKind = "observer-fault";

    /// <summary>
    /// Record that an observer threw (#803): an <c>observer-fault</c> row, run-scoped (no <c>taskId</c>), carrying
    /// the observer's name, the callback, the exception's TYPE NAME only (never its message, for the reason
    /// <c>run-finished</c>'s <c>faultKind</c> gives), and whether this fault disabled the observer. Not an
    /// <see cref="IRunObserver"/> member: it is raised by <see cref="FaultIsolatingObserver"/>'s sink, beside the
    /// chain rather than through it, so a fault is recorded even when the link that faulted is this one.
    /// </summary>
    public void ObserverFaulted(ObserverFault fault)
    {
        AppendLine(new EventRow
        {
            Kind = ObserverFaultKind,
            RunId = _runId,
            TaskId = null,
            Observer = fault.Observer,
            Callback = fault.Callback,
            FaultKind = fault.Error.GetType().Name,
            Disabled = fault.Disabled
        });
    }

    /// <summary>
    /// Appends <paramref name="row"/> as one complete JSON line to <c>events.jsonl</c>, flushed
    /// immediately so a consumer tailing the file sees it without waiting for the run to end. Guarded by
    /// <see cref="_gate"/>: <see cref="IRunObserver"/> requires thread-safety (M4 workers emit events
    /// concurrently), and an unguarded append from two threads could interleave and tear a line — a
    /// projection whose whole point is one-parseable-object-per-line cannot afford that.
    ///
    /// <para><c>Seq</c> and <c>At</c> are stamped HERE, inside the lock, rather than by the caller: both
    /// are ordering-relevant (<c>seq</c> is the field a supervisor keys retry/ordering on, per #585 layer
    /// 3), and stamping either outside the lock would let concurrent M4 workers race both the value they
    /// get and the order two rows land in the file.</para>
    /// </summary>
    private void AppendLine(EventRow row)
    {
        lock (_gate)
        {
            EventRow stamped = row with { Seq = ++_seq, At = DateTimeOffset.UtcNow, Bracket = _bracket };
            string line = JsonSerializer.Serialize(stamped, LineOptions);

            Directory.CreateDirectory(_directory);
            File.AppendAllText(Path.Combine(_directory, "events.jsonl"), line + "\n", Utf8NoBom);

            if (_onRow is not null)
            {
                // The wire copy differs from the file line in EXACTLY ONE field, and only ever `detail`
                // (§8.3) — and only when the row HAS one. A null stays null, so a task-started /
                // attempt-started / run-finished / PASSING guardrail-finished row serializes to a
                // byte-identical string, and a receiver never sees a withheld marker where there was
                // nothing to withhold.
                EventRow wire = stamped.Detail is null
                    ? stamped
                    : stamped with { Detail = _includeDetail ? CapDetail(stamped.Detail) : DetailWithheld };

                string wireLine = ReferenceEquals(wire, stamped) ? line : JsonSerializer.Serialize(wire, LineOptions);

                // The contract on `onRow`'s doc comment says the callback must not throw. A public
                // delegate parameter cannot ENFORCE that — a test double or a future second consumer can
                // throw — and a throw escaping here would propagate into a Scheduler worker while holding
                // `_gate`. Belt as well as braces.
                try
                {
                    _onRow(new EventDelivery($"{_runId}:{_bracket}:{stamped.Seq}", stamped.Kind, wireLine));
                }
                catch (Exception)
                {
                    // A delivery mechanism may never affect the run (§8.3): swallow, don't rethrow, don't log.
                }
            }
        }
    }

    /// <summary>
    /// The fixed marker a withheld <c>detail</c> carries on the wire (design §6.3) — PRESENT on the wire
    /// row rather than the field being omitted, so a receiver can never read "withheld" as "the guardrail
    /// had nothing to say". A §8.3 WIRE concept that lives here, in the row WRITER, rather than in
    /// <see cref="GuardrailFailureReason"/> or the dispatcher: this class already owns the row shape, so
    /// design §10 has it also own the wire copy's shape, as its one deliberate seam-crossing.
    /// </summary>
    private const string DetailWithheld = "(detail withheld; pass --on-event-detail)";

    /// <summary>
    /// <paramref name="detail"/> unchanged when it is at most <see cref="GuardrailFailureReason.MaxChars"/>
    /// characters; otherwise the FIRST <see cref="GuardrailFailureReason.MaxChars"/> characters followed
    /// by <c>…[truncated]</c> (design §6.3). References the constant rather than copying the literal
    /// <c>2000</c> — task 02 promoted it to <c>internal const</c> precisely so the number has one owner.
    /// Lives beside <see cref="DetailWithheld"/> for the same seam-crossing reason given there.
    /// </summary>
    private static string CapDetail(string detail) =>
        detail.Length <= GuardrailFailureReason.MaxChars
            ? detail
            : detail[..GuardrailFailureReason.MaxChars] + "…[truncated]";

    /// <summary>
    /// The kebab wire token for a <see cref="TaskOutcome"/>, matching
    /// <see cref="Journal.JournalJson.OutcomeToken"/>'s spelling of the members the two enums share, so a
    /// consumer filtering <c>outcome</c> across <c>attempt-finished</c> and <c>task-settled</c> rows sees
    /// ONE vocabulary (issue #585: "do NOT invent a second vocabulary").
    ///
    /// <para>Local to this projection rather than added to <c>JournalJson</c>: that class tokenizes
    /// <c>Guardrails.Core.Journal</c>'s own enums, and <see cref="TaskOutcome"/> lives in
    /// <c>Guardrails.Core.Execution</c> — reaching down for it there would invert the layering.
    /// <see cref="ObserverProjection"/> deliberately differs (it writes <c>ToString()</c>): that stream
    /// mirrors observer CALLS for a renderer, this one is a semantic stream for an agent.</para>
    /// </summary>
    private static string TaskOutcomeToken(TaskOutcome outcome) => outcome switch
    {
        TaskOutcome.Succeeded => "succeeded",
        TaskOutcome.ActionFailed => "action-failed",
        TaskOutcome.GuardrailFailed => "guardrail-failed",
        TaskOutcome.InvalidFragment => "invalid-fragment",
        TaskOutcome.NeedsHuman => "needs-human",
        TaskOutcome.RateLimited => "rate-limited",
        TaskOutcome.Blocked => "blocked",
        TaskOutcome.Skipped => "skipped",
        TaskOutcome.Cancelled => "cancelled",
        TaskOutcome.TransientPause => "transient-pause",

        // Throwing beats emitting a silently-wrong token: an unmapped member means the enum grew and this
        // switch did not, and a stream nobody can trust is worse than a run that says so.
        _ => throw new JsonException($"Unhandled task outcome '{outcome}'.")
    };

    /// <summary>
    /// One row of <c>events.jsonl</c>. <c>Kind</c>/<c>Seq</c>/<c>At</c>/<c>RunId</c> are on every row; the
    /// rest apply per kind and are omitted when null (see <see cref="LineOptions"/>). <c>TaskId</c> is
    /// <c>required</c> but nullable rather than merely optional (<see cref="int?"/>-style): every kind but
    /// <c>run-finished</c> is task-scoped, so every call site must make an explicit choice, and a future
    /// kind cannot silently omit it the way an un-set optional field would let it.
    /// </summary>
    private sealed record EventRow
    {
        public required string Kind { get; init; }

        /// <summary>Monotonic, 1-based, per-process. Stamped by <see cref="AppendLine"/>, never by a caller.</summary>
        public int Seq { get; init; }

        /// <summary>Stamped by <see cref="AppendLine"/>, never by a caller — see its doc comment.</summary>
        public DateTimeOffset At { get; init; }

        /// <summary>
        /// Stamped by <see cref="AppendLine"/> from <see cref="_bracket"/>, generated once per process —
        /// see that field's doc comment. On every row, like <see cref="Seq"/> and <see cref="At"/>.
        /// </summary>
        public string? Bracket { get; init; }

        public required string RunId { get; init; }

        /// <summary>Every kind but <c>run-finished</c>, which is run-scoped rather than task-scoped.</summary>
        public required string? TaskId { get; init; }

        /// <summary><c>attempt-started</c> and <c>attempt-finished</c>.</summary>
        public int? Attempt { get; init; }

        /// <summary><c>attempt-finished</c> (an <see cref="Journal.AttemptOutcome"/>) and <c>task-settled</c> (a <see cref="TaskOutcome"/>).</summary>
        public string? Outcome { get; init; }

        /// <summary><c>attempt-started</c>: the attempt budget this attempt counts against.</summary>
        public int? Budget { get; init; }

        /// <summary>
        /// <c>attempt-started</c>: this attempt's 1-based position within THIS run's <see cref="Budget"/> (#798) —
        /// restarts at 1 on a resume, unlike <see cref="Attempt"/>, which is the journal's number.
        /// </summary>
        public int? RunAttempt { get; init; }

        /// <summary><c>guardrail-finished</c>: the guardrail's name.</summary>
        public string? Guardrail { get; init; }

        /// <summary><c>guardrail-finished</c>: whether it passed.</summary>
        public bool? Passed { get; init; }

        /// <summary>Human-readable context — a failing guardrail's reason, or a settled task's summary.</summary>
        public string? Detail { get; init; }

        /// <summary>
        /// <c>task-settled</c> with a <c>needs-human</c> outcome: the question the agent asked (#606).
        ///
        /// <para>
        /// <b>Delivered by default, unlike <see cref="Detail"/>.</b> That is the whole point of it being a
        /// separate field rather than a widening. <see cref="Detail"/> is uncapped and #179 deliberately
        /// routes assertion text and stack traces into it, so it is withheld from webhook deliveries; a
        /// question is written by the HARNESS for a human and carries no tool output, which is a different
        /// risk profile. Without this, a supervisor learned that a task needed a human and not what was
        /// asked, and had to go read <c>events.jsonl</c> off the filesystem — the read #585 exists to
        /// remove.
        /// </para>
        /// </summary>
        public string? Question { get; init; }

        /// <summary><c>run-finished</c>: the process exit code, when the run reached one.</summary>
        public int? ExitCode { get; init; }

        /// <summary><c>run-finished</c> and <c>observer-fault</c>: the fault's TYPE NAME only — never its message (see <see cref="RunFinished"/>).</summary>
        public string? FaultKind { get; init; }

        /// <summary><c>attempt-finished</c>: <see cref="Journal.AttemptRecord.CostUsd"/>.</summary>
        public decimal? CostUsd { get; init; }

        /// <summary>
        /// <c>attempt-finished</c>: the attempt's input plus output tokens (<see cref="Journal.AttemptRecord.Usage"/>),
        /// when reported. For a gateway attempt (#782 §4) this is the spend figure, since its cost is null.
        /// </summary>
        public long? Tokens { get; init; }

        /// <summary><c>attempt-finished</c>: the claude gateway the attempt went through (#782), when it did.</summary>
        public string? Gateway { get; init; }

        /// <summary><c>attempt-finished</c>: <see cref="Journal.AttemptRecord.Turns"/>.</summary>
        public int? Turns { get; init; }

        /// <summary><c>attempt-finished</c>: <see cref="Journal.AttemptRecord.Provenance"/>'s <c>Compactions</c> (#817).</summary>
        public int? Compactions { get; init; }

        /// <summary><c>attempt-finished</c>: <see cref="Journal.AttemptRecord.Provenance"/>'s <c>CompactionFailures</c> (#817).</summary>
        public int? CompactionFailures { get; init; }

        /// <summary><c>attempt-finished</c>: <see cref="Journal.AttemptRecord.Provenance"/>'s <c>Model</c>.</summary>
        public string? Model { get; init; }

        /// <summary><c>attempt-finished</c>: <see cref="Journal.AttemptRecord.Provenance"/>'s <c>Tier</c>.</summary>
        public string? Tier { get; init; }

        /// <summary><c>attempt-finished</c>: <see cref="Journal.AttemptRecord.Provenance"/>'s <c>Runner</c>.</summary>
        public string? Runner { get; init; }

        /// <summary><c>attempt-finished</c>: <see cref="Journal.AttemptRecord.StartedAt"/>.</summary>
        public DateTimeOffset? StartedAt { get; init; }

        /// <summary><c>attempt-finished</c>: <see cref="Journal.AttemptRecord.EndedAt"/>.</summary>
        public DateTimeOffset? EndedAt { get; init; }

        /// <summary><c>attempt-finished</c>: <see cref="Journal.AttemptRecord.NeedsHumanKind"/>.</summary>
        public string? NeedsHumanKind { get; init; }

        /// <summary>
        /// <c>task-waiting-on-worktree</c>: the git being waited on, in words a human reads (#722). Free
        /// text composed by the HARNESS about its own work — it names no path and echoes no tool output,
        /// unlike <see cref="Detail"/>, which is why it is not withheld on the wire.
        /// </summary>
        public string? Operation { get; init; }

        /// <summary><c>supplied-resources-committed</c>: the workspace-relative destinations that landed.</summary>
        public IReadOnlyList<string>? Paths { get; init; }

        /// <summary><c>supplied-resources-committed</c>: the SHA the drain committed them in.</summary>
        public string? Commit { get; init; }

        /// <summary><c>host-slept</c>: the last check before the sleep (#810).</summary>
        public DateTimeOffset? From { get; init; }

        /// <summary><c>host-slept</c>: the first check after the sleep.</summary>
        public DateTimeOffset? To { get; init; }

        /// <summary><c>host-slept</c>: how long the host was asleep, in whole seconds.</summary>
        public long? SleptForSeconds { get; init; }

        /// <summary><c>host-slept</c>: the attempts in flight, as <c>&lt;task&gt;/attempt-&lt;N&gt;</c>; omitted when none was.</summary>
        public IReadOnlyList<string>? InFlight { get; init; }

        /// <summary><c>attempt-stalled</c>: the silence bound the watchdog enforced, in whole seconds (#811).</summary>
        public long? BoundSeconds { get; init; }

        /// <summary><c>attempt-stalled</c>: how long the session had produced no progress when it was killed, in whole seconds.</summary>
        public long? SilentSeconds { get; init; }

        /// <summary><c>attempt-stalled</c>: host suspends the watchdog discounted (#517); 0 when none.</summary>
        public int? Suspends { get; init; }

        /// <summary><c>attempt-stalled</c>: a context-management failure seen in the session (<c>compaction-failed</c>), when one was.</summary>
        public string? ContextManagement { get; init; }

        /// <summary><c>observer-fault</c>: the name of the observer that threw (#803).</summary>
        public string? Observer { get; init; }

        /// <summary><c>observer-fault</c>: the <see cref="IRunObserver"/> member it threw from.</summary>
        public string? Callback { get; init; }

        /// <summary><c>observer-fault</c>: true when this fault disabled the observer for the rest of the run.</summary>
        public bool? Disabled { get; init; }

        /// <summary><c>supplied-resources-committed</c>: the supplier (design 41 §6) — <c>operator</c>, <c>overwatcher</c>, or <c>task:&lt;folder&gt;</c>.</summary>
        public string? By { get; init; }
    }
}

/// <summary>
/// One row on its way OFF the machine (§8.3). Carries the three values the delivery's headers need
/// alongside the body, so the dispatcher never re-parses the JSON it was just handed — which would be a
/// third serialization round-trip per row and a failure mode nobody has specified.
/// </summary>
public readonly record struct EventDelivery(string DeliveryId, string Kind, string JsonLine);
