using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Guardrails.Core.Graph;
using Guardrails.Core.Io;
using Guardrails.Core.Journal;
using Guardrails.Core.Model;
using Guardrails.Core.Prompts;
using Guardrails.Core.State;
using JournalTaskStatus = Guardrails.Core.Journal.TaskStatus;

namespace Guardrails.Core.Execution;

/// <summary>
/// Runs ONE task through its retry lifecycle (SSOT §3/§6/§7/§8): for each attempt —
/// snapshot state, run the action (a failed action skips guardrails), run guardrails
/// (failFast per config), merge the fragment only after every guardrail passes. On
/// failure, compose <c>feedback.md</c> (the next attempt receives its path via
/// <c>GUARDRAILS_FEEDBACK</c>) and retry until the budget — <c>1 + retries</c> — is
/// exhausted, which journals the task <c>needs-human</c>. Cancellation journals the
/// task back to <c>pending</c> so a resumed run picks it up cleanly.
/// </summary>
/// <remarks>
/// The per-attempt machinery is delegated to focused collaborators in this namespace:
/// <see cref="ActionRunner"/> (action dispatch + prompt action), <see cref="GuardrailRunner"/>
/// (guardrail pass), and <see cref="DependencyContextBuilder"/> (prompt-context provenance).
/// This type owns the attempt loop, journal transitions, and the env/cwd/timeout contract.
/// </remarks>
public sealed class TaskExecutor : ITaskExecutor
{
    private readonly PlanDefinition _plan;
    private readonly StateManager _stateManager;
    private readonly RunJournal _journal;
    private readonly IRunObserver _observer;
    private readonly ActionRunner _actionRunner;
    private readonly GuardrailRunner _guardrailRunner;
    private readonly IReVerifier _reVerifier;
    private readonly AttemptJournaler _journaler;
    private readonly DependencyGraph _graph;
    private readonly IReadOnlyDictionary<string, TaskNode> _tasksById;
    private readonly Overwatch? _overwatch;

    // #810: the run's host-sleep monitor, or null (tests, the re-validate path). The executor reports each detected sleep
    // (run.json's in-flight markers + the observer) and states awake and wall time in an attempt's summary.
    private readonly HostSleepMonitor? _hostSleep;
    private readonly Func<TimeSpan, CancellationToken, Task> _transientDelay;

    /// <summary>
    /// The set of <c>(runner, model)</c> pairs already resolved this run (plan 30 §3.4) — keyed on the
    /// SAME recorded form <see cref="BuildProvenance"/> writes to <see cref="Journal.AttemptProvenance.Model"/>
    /// (<see cref="PromptExecutionSupport.ResolvedModelForDisplay"/>'s output), so two routes that both
    /// name no model collapse onto the one sentinel key rather than counting as different routes.
    ///
    /// <para>One <see cref="TaskExecutor"/> serves the whole run and parallel workers call into it
    /// concurrently, so a plain <see cref="HashSet{T}"/> with a check-then-add would let two simultaneous
    /// first attempts on one route both observe "not present" and both record cold. A
    /// <see cref="ConcurrentDictionary{TKey,TValue}"/>'s <c>TryAdd</c> is the atomic first-writer-wins
    /// primitive that makes exactly one attempt per route cold per run, even under a race — which of the
    /// two racers wins is unspecified and acceptable.</para>
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _invokedRoutes = new(StringComparer.Ordinal);

    public TaskExecutor(
        PlanDefinition plan,
        ProcessRunner processRunner,
        InterpreterMap interpreterMap,
        StateManager stateManager,
        RunJournal journal,
        IRunObserver observer,
        PromptRunnerRegistry? promptRunners = null,
        Overwatch? overwatch = null,
        Func<TimeSpan, CancellationToken, Task>? transientDelay = null,
        HostSleepMonitor? hostSleep = null)
    {
        _plan = plan;
        _stateManager = stateManager;
        _journal = journal;
        _observer = observer;
        _overwatch = overwatch;
        // Injected so concurrency tests gate the transient backoff deterministically (no real sleeps);
        // production waits with Task.Delay (issue #115).
        _transientDelay = transientDelay ?? Task.Delay;

        _graph = new DependencyGraph(plan.Tasks);
        _tasksById = plan.Tasks.ToDictionary(t => t.Id, StringComparer.Ordinal);

        var scriptRunner = new ScriptUnitRunner(processRunner, interpreterMap);
        var promptSupport = new PromptExecutionSupport(promptRunners);
        var dependencyContext = new DependencyContextBuilder(plan, journal, _graph, _tasksById);

        _actionRunner = new ActionRunner(plan, scriptRunner, promptSupport, dependencyContext, ResolveTimeout);
        _guardrailRunner = new GuardrailRunner(plan, observer, scriptRunner, promptSupport, ResolveTimeout);
        // The task-preflight slot (design-of-record 09-preflight-first-class, deliverable 5) reuses the
        // same attempt-decoupled re-verify seam SchedulerFactory wires into the Scheduler for the
        // per-union re-verify — built here from the same processRunner/interpreterMap so it is wired
        // unconditionally in BOTH serial and worktree mode (TaskExecutor is constructed once per run).
        _reVerifier = new GuardrailReVerifier(processRunner, interpreterMap);
        _journaler = new AttemptJournaler(stateManager, journal, observer);

        _hostSleep = hostSleep;
        if (hostSleep is not null)
        {
            hostSleep.Slept += OnHostSlept;

            // #810 review B1/B2: every attempt append and settle checks first, so a sleep that ended moments ago is on
            // the in-flight marker (and moves onto the record) whichever path settles the attempt. Invoked by the
            // journal OUTSIDE its own lock: the heartbeat takes the monitor's lock and then the journal's, never the
            // reverse.
            journal.BeforeAttemptRecorded = () => hostSleep.Check();
        }
    }

    /// <summary>
    /// #810: a host sleep was detected (on the heartbeat, or by this executor's own check at an attempt boundary). Add it
    /// to every in-flight attempt's <c>sleptSeconds</c> in <c>run.json</c>, then tell the observer which attempts it
    /// covered. Runs inside the monitor's lock, so a check that returns has already seen this recorded.
    /// </summary>
    private void OnHostSlept(HostSleepEvent sleep)
    {
        IReadOnlyList<(string TaskId, int Attempt)> touched = _journal.AddSleepToInFlightAttempts(sleep.SleptFor);

        // A gap under the threshold still counts toward the attempt's sleep (above); only a real sleep is announced.
        if (sleep.Reported)
        {
            _observer.HostSlept(
                sleep.From, sleep.To, sleep.SleptFor, [.. touched.Select(t => $"{t.TaskId}/attempt-{t.Attempt}")]);
        }
    }

    /// <summary>
    /// #810: an attempt's clock in both measures, on the monitor's own clocks, or all zero without a monitor (then no
    /// clause is written).
    /// </summary>
    private (TimeSpan Wall, TimeSpan Slept, TimeSpan Awake) AttemptClock(HostSleepMark? start) =>
        _hostSleep is { } monitor && start is { } mark ? monitor.Since(mark) : default;

    /// <summary>
    /// #810: <paramref name="cause"/> with both clocks, when the host slept during <paramref name="span"/>. A timeout LEADS
    /// with its awake time, because that is what the timeout measured and the runner's own wording (one line or several)
    /// follows it: <c>timed out after 1h00m awake (8h48m wall; host slept 7h48m): claude timed out</c>. Anything else gets
    /// a trailing clause: <c>claude exited 1; host slept 2h00m during the attempt (10m00s awake, 2h10m wall)</c>.
    /// Unchanged when the host did not sleep. Sleep does not count against the attempt timeout (SSOT §7).
    /// </summary>
    internal static string WithSleep(
        string cause, (TimeSpan Wall, TimeSpan Slept, TimeSpan Awake) clock, bool timedOut, string span = "the attempt") =>
        clock.Slept <= TimeSpan.Zero ? cause
        : timedOut
            ? $"timed out after {FormatDuration(clock.Awake)} awake ({FormatDuration(clock.Wall)} wall; host slept {FormatDuration(clock.Slept)}): {cause}"
            : $"{cause.TrimEnd('.')}; host slept {FormatDuration(clock.Slept)} during {span} ({FormatDuration(clock.Awake)} awake, {FormatDuration(clock.Wall)} wall)";

    /// <inheritdoc />
    public async Task<TaskResult> ExecuteAsync(TaskNode task, WorktreeHandle worktree, CancellationToken cancellationToken)
    {
        var taskStartedAt = DateTimeOffset.UtcNow;
        HostSleepMark? taskSleepMark = _hostSleep?.Mark();
        // #848: another task must not be blamed for what this one, its checks or its retries do in this worktree.
        using IDisposable? inUse = IsRealGitSegment(worktree) ? _outsideWrites?.Enter(worktree.WorktreePath) : null;
        _observer.TaskStarting(task);

        // Task-level preflight slot (design-of-record 09-preflight-first-class, deliverable 5): a JIT
        // dependency-delivery gate — tasks/<id>/preflights/, when present, is evaluated in the
        // CONSUMER's own effective workspace (the segment worktree at taskBase in worktree mode, the
        // plan workspace in serial mode) BEFORE the attempt loop AND before MarkRunning, so a RED
        // preflight settles straight from `pending` to `needs-human` without ever recording a
        // transient `running` status or burning a retry attempt (the no-burn property, both modes).
        // A GREEN preflight (or no preflights/ folder at all) falls through to the unchanged attempt
        // loop below.
        if (task.Preflights.Count > 0)
        {
            ReVerifyResult preflightResult = await _reVerifier
                .ReVerifyAsync(EffectiveWorkspace(worktree), task.Preflights, cancellationToken)
                .ConfigureAwait(false);

            if (!preflightResult.Passed)
            {
                // D6: journal a real AttemptRecord carrying Outcome = TaskPreflightFailed and the failed
                // preflight check names + reasons, so run.json shows WHAT gate failed and WHY (SSOT §7 —
                // "a per-attempt outcome inside tasks{}"). This does NOT burn a retry: the action never
                // runs and the retry budget is never consulted (we return BEFORE the attempt loop AND
                // before MarkRunning), so the no-burn property is preserved STRUCTURALLY — the recorded
                // attempt simply is not counted against a budget nothing reads here.
                int preflightAttempt = _journal.NextAttemptNumber(task.Id);
                IReadOnlyList<FailedGuardrail> failedChecks = preflightResult.FailedGuardrails
                    .Select(g => new FailedGuardrail { Name = g.Name, Reason = g.Reason ?? "preflight check failed" })
                    .ToList();

                AttemptResult preflightSettle = _journaler.TaskPreflightFailed(
                    task,
                    preflightAttempt,
                    taskStartedAt,
                    RelativeLogDir(task.Id, preflightAttempt),
                    AttemptLogDir(task.Id, preflightAttempt),
                    failedChecks);

                // TaskFinished is fired by the Scheduler's OnSettledAsync for every settled result (as it
                // is for the other ExecuteAsync early-returns — needs-human / permission-wall), so it is
                // deliberately NOT called here to avoid a duplicate observer notification.
                return preflightSettle.Result;
            }
        }

        _journal.MarkRunning(task.Id);

        int budget = 1 + (task.Retries ?? _plan.Config.DefaultRetries);
        // #269 WEAK-2: the cumulative extra attempts every overwatcher grant combined has added to `budget`,
        // hard-capped at MaxCumulativeGrantedRetries so repeated grants can never grow the budget without limit.
        int grantedRetriesTotal = 0;
        string? feedbackPath = null;
        TaskResult last = null!;

        // Tracks permission walls across attempts (issues #86 / #104): a call the runtime refuses
        // because its target is not granted. A .claude/ wall is structural (halts on the FIRST hit); any
        // other path, or any command, refused across repeated attempts halts on the repeat — both settle
        // needs-human EARLY rather than burning the rest of the budget on the identical, un-retryable wall.
        // Which attempts each may settle is outcome-aware (#325 / #708): see RunAttemptAsync.
        var permissionWalls = new PermissionWallTracker();

        // #707: every path this task has written OUTSIDE its writeScope, across attempts. A path that recurs is a
        // scope gap no retry can clear, because every retry is handed the same scope. The write-scope analogue of
        // the permission-wall tracker above, and deliberately a separate record: the wall tracker reads what the
        // RUNTIME refused, this reads what the write-scope CHECK found.
        var pathsWrittenOutOfScope = new HashSet<string>(StringComparer.Ordinal);

        // #816: an attempt of this task that never ENDED in an earlier process left out-of-scope changes that
        // PrepareRun found at run start (it reports them, never reverts them); hand that list to the first attempt.
        // Combined with — never replacing — the task's own latest previous-attempt feedback, when it has one (#816 third
        // review): the interrupted attempt wrote none, but an earlier settled attempt's feedback.md is still the
        // agent's best statement of what went wrong last time.
        if (_interruptedAttemptFeedback.TryRemove(task.Id, out string? interruptedFeedback))
        {
            feedbackPath = CombineWithLatestFeedback(task, interruptedFeedback, feedbackPath);
        }

        // One transient-pause budget per task (issue #115): a rate limit pauses+re-runs WITHOUT
        // consuming the retry budget, bounded by the cumulative wall-clock pause budget.
        // #511 gives that budget a SECOND horizon: a limit that names its reset ("resets 8:30pm") is a
        // quota window measured in hours, not a blip, so it polls toward the reset instead of hammering a
        // 60s ceiling for the whole budget. Same class, same door, one extra pair of config keys.
        var backoff = new TransientBackoff(
            TimeSpan.FromSeconds(_plan.Config.TransientPauseBudgetSeconds),
            _transientDelay,
            probeInterval: TimeSpan.FromMinutes(_plan.Config.ProviderProbeIntervalMinutes),
            providerWaitBound: TimeSpan.FromHours(_plan.Config.MaxProviderWaitHours));
        int timeoutRetries = 0;
        // #815 review W4: consecutive stalls in which the session produced NO progress at all. Two in a row settle
        // needs-human (the runner or its backend is not answering); any other attempt outcome resets it.
        int silentStalls = 0;
        // #800: consecutive attempts that ended in Claude Code's autocompact thrash. Two in a row settle needs-human with
        // the operator's context levers; any other outcome resets it (the #174 no-op short-circuit shape).
        int thrashes = 0;
        // One auto-escalation counter for turn-budget exhaustion (issue #129 / #94), mirroring the
        // timeout clock: after a max-turns termination the NEXT attempt's turn budget is raised so the
        // retry does not hit the identical wall. A same-budget retry just re-exhausts at the same cap.
        int maxTurnsRetries = 0;
        // One escalation counter for guardrail-failed attempts (issue #228): a guardrail failure indicts
        // the MODEL's work, not the infrastructure around it, so — unlike the two counters above —
        // it climbs the escalation ladder for the NEXT attempt's route instead of widening a clock or a
        // turn budget. A timeout, a max-turns stop, a transient pause, or a permission wall never
        // increments it; each of those already has its own counter and its own remedy.
        int guardrailFailedRetries = 0;

        // #174 / #182 no-op-deadlock short-circuit: the previous guardrail-failed attempt's no-op flag,
        // failure fingerprint, and (serial mode) action-output fingerprint. When the CURRENT attempt is
        // ALSO a no-op with the IDENTICAL guardrail fingerprint — plus, in serial mode, an identical
        // action-output fingerprint — a further attempt provably cannot differ, so escalate to
        // needs-human immediately instead of exhausting the budget. Null until the first guardrail
        // failure. Whether the SERIAL gate applies is fixed for the whole task by the worktree handle:
        // a real git segment uses the worktree gate (taskBase file diff), else the serial gate.
        bool isRealGitSegment = IsRealGitSegment(worktree);
        bool previousAttemptWasNoOp = false;
        string? previousFailureFingerprint = null;
        string? previousActionOutputFingerprint = null;

        for (int attemptIndex = 1; attemptIndex <= budget; attemptIndex++)
        {
            bool isFinal = attemptIndex == budget;

            // #798: the JOURNAL's number for this attempt — the N of its attempt-N log dir and of the record it
            // settles as — computed BEFORE anyone is told the attempt started, so the console, run.json's
            // in-flight marker and the log folder all name the same attempt. It differs from attemptIndex on
            // every resumed task (a resume grants a fresh per-run budget; attempt history survives it). The
            // marker is written first, so an operator who reads the console line finds run.json already agreeing.
            int journalAttempt = _journal.NextAttemptNumber(task.Id);

            // #810 review B1: a sleep that ended before this attempt starts is charged to whatever was in flight then,
            // so check BEFORE the new marker exists.
            _hostSleep?.Check();
            MarkInFlight(task.Id, journalAttempt, InFlightPhase.Action);
            _observer.AttemptStarting(task, attemptIndex, budget, journalAttempt);

            // #269 overwatcher: fires AT MOST ONCE per attempt (Decision C). A short-circuit consult
            // (a floor boundary) takes precedence over the eager consult so both never fire the same attempt.
            bool overwatchConsulted = false;

            // Inner pause loop: re-run the SAME attempt across transient pauses without consuming the
            // retry budget. attemptNumber is re-read each time (NextAttemptNumber is pure until an
            // attempt is actually recorded), so a paused retry reuses the same attempt-N log dir.
            AttemptResult attempt;
            bool rerunAfterPause = false;
            while (true)
            {
                int attemptNumber = _journal.NextAttemptNumber(task.Id);
                if (rerunAfterPause)
                {
                    // #798: a transient pause re-runs the SAME attempt (NextAttemptNumber is pure until one is
                    // recorded), so this re-marks the same number back into the action phase; the journal keeps
                    // the marker's original startedAt because the number did not change.
                    MarkInFlight(task.Id, attemptNumber, InFlightPhase.Action);
                }

                attempt = await RunAttemptAsync(
                    task, worktree, attemptNumber, feedbackPath, isFinal, timeoutRetries, maxTurnsRetries,
                    guardrailFailedRetries, permissionWalls, pathsWrittenOutOfScope, cancellationToken, silentStalls, thrashes)
                    .ConfigureAwait(false);

                if (attempt.Result.Outcome != TaskOutcome.TransientPause)
                {
                    break;
                }

                // Cancellation during a pause: journal back to pending (resume re-runs), like any
                // mid-attempt cancellation — NOT a rate-limit halt.
                //
                // #532: no provenance passed here, deliberately. This is the PRE-attempt cancel — we are
                // between attempts inside a transient backoff, no route has been resolved on this pass
                // and no model has run, which is why costUsd is null too. The route lives in
                // RunAttemptAsync, and reaching for it here would be a second derivation of a decision
                // that must have exactly one. The mid-attempt cancels, which CAN carry real spend, are
                // the two Cancelled call sites inside RunAttemptAsync and they now pass it.
                if (cancellationToken.IsCancellationRequested)
                {
                    int n = _journal.NextAttemptNumber(task.Id);
                    AttemptResult cancelled = _journaler.Cancelled(
                        task, n, DateTimeOffset.UtcNow, RelativeLogDir(task.Id, n),
                        new ProcessResult { ExitCode = 0, StandardOutput = "", StandardError = "", TimedOut = false, Duration = TimeSpan.Zero },
                        costUsd: null);
                    return cancelled.Result;
                }

                // Transient: pause (bounded backoff) and re-run, unless the whole-task pause budget is
                // spent — then settle needs-human with a DISTINCT rate-limit reason ("re-run later"),
                // NOT a generic failure. This is the named bound on "a rate limit never needs-human".
                if (!backoff.CanPauseAgain())
                {
                    int n = _journal.NextAttemptNumber(task.Id);
                    AttemptResult exhausted = _journaler.RateLimitExhausted(
                        task, n, DateTimeOffset.UtcNow,
                        RelativeLogDir(task.Id, n), AttemptLogDir(task.Id, n),
                        attempt.TransientReason ?? "transient infrastructure error",
                        backoff.Elapsed);
                    return exhausted.Result;
                }

                string reason = attempt.TransientReason ?? "transient infrastructure error";
                TimeSpan delay = backoff.NextDelay(attempt.TransientResetHint);
                int pauseOrdinal = backoff.PauseCount + 1;

                // #515: journal the pause WHERE IT HAPPENS, not only where the budget runs out. Before this,
                // a transient that paused and then RESOLVED — the #115 happy path — reached the observer and
                // nothing else: run.json carried no trace, so "did this run hit provider trouble?" was
                // unanswerable the moment the console scrolled away, and the feature's own trade (pause
                // WITHOUT burning retry budget, because a provider stall is not the task's fault) was
                // unauditable. Only the EXHAUSTED path below recorded anything.
                //
                // BEFORE the wait, deliberately: a run killed mid-pause must still say it was pausing and
                // why, and recording on the far side of the delay would lose exactly the long pauses that
                // matter most. The journal persists atomically per call, so the entry is on disk before the
                // first second of the backoff elapses.
                _journal.RecordTransientPause(task.Id, new TransientPauseRecord
                {
                    Pause = pauseOrdinal,
                    // The attempt this pause suspends — it re-runs under the SAME number (that IS the
                    // no-retry-consumed contract), so this is not a forward reference to a new attempt.
                    Attempt = attemptNumber,
                    At = DateTimeOffset.UtcNow,
                    Reason = reason,
                    WaitSeconds = delay.TotalSeconds,
                    // #511: NextDelay above has just chosen a horizon; record which, so a reader of
                    // run.json can tell a blip being ridden out from a quota window being waited on.
                    Horizon = backoff.LastHorizon == TransientHorizon.Poll ? "poll" : "exponential",
                    ResetHint = attempt.TransientResetHint
                });

                // #798: the attempt is waiting, not running its action — say so in run.json. The re-run's re-mark
                // (top of this loop) moves it back to the action phase under the same number and startedAt.
                MarkInFlight(task.Id, attemptNumber, InFlightPhase.Paused);
                _observer.PromptPaused(task, reason, delay, pauseOrdinal);
                await backoff.PauseAsync(cancellationToken, attempt.TransientResetHint).ConfigureAwait(false);
                rerunAfterPause = true;
            }

            last = attempt.Result;
            silentStalls = attempt.SilentStall ? silentStalls + 1 : 0;
            // #817 review W3: ONE count of consecutive context-pressure attempts, #800's give-up and #817's thrash alike, so
            // two in a row in any combination settle needs-human and neither resets the other's count.
            thrashes = attempt.ContextExhausted || attempt.ContextThrash ? thrashes + 1 : 0;

            // A timeout outcome means the task needed more clock; count it so the NEXT attempt's
            // timeout is extended (issue #119) — a same-clock retry just re-times-out.
            // #817: except when the attempt was diagnosed as CONTEXT THRASH (here and for max-turns below): its budget was
            // spent re-reading what compaction dropped, so more clock or more turns would only compact more. The #800
            // precedent: a context-exhausted attempt never extends the clock either.
            if (attempt.Outcome is AttemptOutcome.Timeout && !attempt.ContextThrash)
            {
                timeoutRetries++;
            }

            // A max-turns outcome means the task needed more TURNS; count it so the NEXT attempt's
            // turn budget is raised (issue #129 / #94) — a same-budget retry just re-exhausts.
            if (attempt.Outcome is AttemptOutcome.MaxTurns && !attempt.ContextThrash)
            {
                maxTurnsRetries++;
            }

            // A guardrail-failed outcome indicts the MODEL's work, not the infrastructure around it;
            // count it so the NEXT attempt's route climbs the escalation ladder (issue #228) — a
            // same-rung retry just re-attempts the identical model against the same guardrails.
            //
            // #538 split three non-guardrail failures out of GuardrailFailed so the JOURNAL stops
            // misnaming them. They are listed here EXPLICITLY so that split changes nothing about
            // escalation: all three were counted before and are counted now. That is deliberate rather
            // than incidental — a write outside the declared scope, a harness-write request the model
            // shaped wrongly, and an action that staged nothing all indict the model's work exactly as
            // the comment above describes. Changing which outcomes climb the ladder is a separate
            // decision from fixing what the record says, and #538 is only the second one.
            if (attempt.Outcome is AttemptOutcome.GuardrailFailed
                or AttemptOutcome.HarnessWriteRejected
                or AttemptOutcome.WriteScopeViolation
                or AttemptOutcome.StagingFailed)
            {
                guardrailFailedRetries++;
            }

            // On success, stamp the summary with how long the task took (including any retries)
            // and the wall-clock completion time, so an unattended/overnight run can be reviewed
            // in the morning. Display-only — the journal already records per-attempt start/end.
            if (attempt.Result.Outcome is TaskOutcome.Succeeded)
            {
                // A class-(b) transient that PAUSED at least once and then cleared within budget (issue #115)
                // is surfaced as a resolved-transient signal on the success (doc 12 §4.2): the executor already
                // re-ran the paused attempt to green, so the autonomous layer records `blocker-retried` from
                // this WITHOUT re-running any wait. Null when the task never paused (backoff untouched).
                ResolvedTransient? resolvedTransient = backoff.PauseCount > 0
                    ? new ResolvedTransient { Pauses = backoff.PauseCount, Waited = backoff.Elapsed }
                    : null;

                return attempt.Result with
                {
                    // taskStartedAt is UTC; the subtraction is drift-free elapsed wall time.
                    // DateTimeOffset.Now (local) is used only for the human-readable HH:mm:ss
                    // stamp — intentional so the display matches the developer's clock.
                    Summary = WithSleep(
                                  $"{attempt.Result.Summary}; took {FormatDuration(DateTimeOffset.UtcNow - taskStartedAt)}",
                                  AttemptClock(taskSleepMark), timedOut: false, span: "the task") + ", " +
                              $"done {DateTimeOffset.Now:HH:mm:ss}",
                    ResolvedTransient = resolvedTransient
                };
            }

            // Other terminal outcomes do not retry: cancellation, plus the needs-human escalations that
            // skip the remaining budget — the prompt-action needsHuman short-circuit (SSOT §9), the
            // permission-wall halt (issues #86 / #104 / #325 / #708: a #86 repeated-refusal halt on an
            // attempt whose action failed or, for a write path, whose guardrails failed, or an outcome-aware
            // structural .claude/ halt on a non-converged attempt), and the §6.2 no-route settle (#201) that
            // never launched an attempt at all, all of which surface as TaskOutcome.NeedsHuman.
            if (attempt.Result.Outcome is TaskOutcome.Cancelled or TaskOutcome.NeedsHuman)
            {
                // #269 overwatcher: a PERMISSION WALL (a floor boundary that may fire on attempt 1) gets a
                // diagnose-only consult that ENRICHES the halt (never grants — a wall needs a config/
                // permission change, not a guidance/budget lever). An AGENT-emitted needsHuman is left
                // untouched: the human is already being asked, exactly as the terminal triage skips it.
                if (attempt.Outcome == AttemptOutcome.PermissionDenied && _overwatch is not null)
                {
                    OverwatchDecision wallDecision = await _overwatch.EvaluateAsync(
                        OverwatchTrigger.PermissionWall, task, _plan, attemptIndex, TaskLevelLogDir(task.Id),
                        _journal, _observer, cancellationToken).ConfigureAwait(false);
                    if (wallDecision.RichHaltSummary is { } wallRich)
                    {
                        return attempt.Result with { Summary = $"{attempt.Result.Summary} — {wallRich}" };
                    }
                }

                return attempt.Result;
            }

            feedbackPath = attempt.FeedbackPath;

            // Two sibling "a further attempt provably cannot converge" short-circuits, settling
            // needs-human NOW (on the 2nd guardrail-failed attempt) instead of reproducing the identical
            // failure through the rest of the budget. Both REQUIRE a byte-identical guardrail failure
            // across the two attempts — the load-bearing "nothing converged" evidence — and differ only
            // in the SECOND piece of evidence that the retry is pointless:
            //
            //   * #174 / #182 (no-op deadlock): the action made NO observable change (a no-op cannot fix
            //     a guardrail failure it did not cause — e.g. a terminal integrationGate no-op against an
            //     AI-merge artifact). "No observable change" differs by mode:
            //       - WORKTREE (#174): exit 0, no fragment, no file diff vs taskBase — ActionWasNoOp
            //         already encodes all three, so the worktree gate needs nothing more.
            //       - SERIAL (#182): no taskBase to diff, so ActionWasNoOp encodes only exit 0 + no
            //         fragment; the serial gate ADDS a byte-identical action-output requirement (the
            //         proxy for "the action behaved identically").
            //   * #264 (deterministic-script reproduction): the action is a `script` whose recorded
            //     output reproduced BYTE-IDENTICALLY across the two attempts — positive evidence the
            //     script is DETERMINISTIC, so re-running the unchanged script is provably pointless (no
            //     agent self-corrects between attempts). A script that WROTE FILES is not a no-op (its
            //     segment diff is non-empty), so #174 never fires for it in worktree mode; #264 is its
            //     sibling for exactly that gap. Scoped to worktree mode — a serial deterministic script
            //     is already a no-op under #182's serial model — and the byte-identical action-output
            //     requirement IS the flaky/nondeterministic-script escape hatch (a script whose output
            //     differs across attempts keeps its full budget, because a retry genuinely might pass).
            //
            // RecordSettle flips the task to needs-human without a synthetic attempt — the same shape the
            // budget-exhaustion path settles to. The tracking below is carried only across guardrail
            // failures, so a non-guardrail failure (action failure / timeout / invalid fragment) never
            // participates.
            bool actionOutputReproduced =
                previousActionOutputFingerprint is not null
                && string.Equals(attempt.ActionOutputFingerprint, previousActionOutputFingerprint, StringComparison.Ordinal);

            bool guardrailFailureReproduced =
                attempt.GuardrailFailureFingerprint is { Length: > 0 }
                && string.Equals(attempt.GuardrailFailureFingerprint, previousFailureFingerprint, StringComparison.Ordinal);

            // #174 / #182: the worktree gate proves "no change" via the taskBase file diff (isRealGitSegment);
            // serial requires byte-identical action output too.
            bool noOpDeadlock =
                attempt.ActionWasNoOp
                && previousAttemptWasNoOp
                && (isRealGitSegment || actionOutputReproduced);

            // #264: a deterministic script (worktree mode) whose action output reproduced byte-identically.
            bool deterministicScriptReproduced =
                task.Action.Kind == ActionKind.Script
                && isRealGitSegment
                && actionOutputReproduced;

            if (!isFinal && guardrailFailureReproduced && (noOpDeadlock || deterministicScriptReproduced))
            {
                // #269 overwatcher (a FLOOR boundary): the deterministic short-circuit is about to fire. The
                // overwatcher may UN-HALT it ONLY by applying a SANCTIONED change (guidance/budget) that makes
                // the next attempt materially different — so #174/#264's "no observable change + byte-identical
                // failure" no longer describes it. With NO sanctioned change (the default, and always
                // non-interactive/`halt`) the floor stands and the task halts, now with a richer diagnosis.
                OverwatchTrigger scTrigger = noOpDeadlock ? OverwatchTrigger.NoOpDeadlock : OverwatchTrigger.DeterministicScript;
                OverwatchDecision scDecision = _overwatch is not null
                    ? await _overwatch.EvaluateAsync(
                        scTrigger, task, _plan, attemptIndex, TaskLevelLogDir(task.Id), _journal, _observer, cancellationToken)
                        .ConfigureAwait(false)
                    : OverwatchDecision.NoAction;
                overwatchConsulted = true;

                if (scDecision.Kind == OverwatchDecisionKind.Grant)
                {
                    // Un-halt: apply the sanctioned change and FALL THROUGH to the normal carry-forward + F2
                    // reset + next attempt. The floor did not fire because its precondition (a byte-identical
                    // no-op) will no longer hold once the injected guidance/budget lands.
                    ApplyOverwatchGrant(scDecision, ref feedbackPath, ref budget, ref grantedRetriesTotal, task);
                }
                else
                {
                    _journal.RecordSettle(task.Id, JournalTaskStatus.NeedsHuman, null);

                    // A no-op deadlock keeps its established wording (it did LITERALLY nothing); a script
                    // that DID work but reproduced identically (#264) gets the deterministic-script wording.
                    // When both hold (a no-op script), the more specific no-op message wins.
                    string why = noOpDeadlock
                        ? "action is a no-op and the guardrail failure is unchanged; retrying will not " +
                          "help, escalating to needs-human"
                        : "the script action reproduced byte-identical output and the guardrail failure is " +
                          "unchanged; retrying will not help, escalating to needs-human";
                    string richSuffix = scDecision.RichHaltSummary is { } r ? $"; {r}" : "";

                    return last with
                    {
                        Outcome = TaskOutcome.NeedsHuman,
                        Summary = $"{last.Summary} — {why}{richSuffix} (after {attemptIndex} identical attempt(s))"
                    };
                }
            }

            // #269 overwatcher EAGER trigger (Decision C): a NON-final failing attempt at attempt ≥ 2 that
            // did NOT hit a floor boundary this attempt. This is the advisory core — it NEVER gates a task the
            // deterministic policy would keep retrying (a non-grant outcome is advisory, the loop continues);
            // it may only ENRICH the next attempt with a sanctioned allowlist change (guidance/budget). Fires
            // at most once per attempt (skipped when the short-circuit already consulted).
            if (!overwatchConsulted && _overwatch is not null && !isFinal && attemptIndex >= 2)
            {
                OverwatchDecision eager = await _overwatch.EvaluateAsync(
                    OverwatchTrigger.EagerAttempt, task, _plan, attemptIndex, TaskLevelLogDir(task.Id),
                    _journal, _observer, cancellationToken).ConfigureAwait(false);
                overwatchConsulted = true;

                if (eager.Kind == OverwatchDecisionKind.Grant)
                {
                    ApplyOverwatchGrant(eager, ref feedbackPath, ref budget, ref grantedRetriesTotal, task);
                }
            }

            // Carry this attempt's no-op + fingerprint signals forward for the next iteration's
            // comparison. A non-guardrail failure (null fingerprint) clears the tracking so a later
            // guardrail failure is only matched against another guardrail failure. The action-output
            // fingerprint feeds the serial gate; it is irrelevant to (and ignored by) the worktree gate.
            previousAttemptWasNoOp = attempt.ActionWasNoOp && attempt.GuardrailFailureFingerprint is not null;
            previousFailureFingerprint = attempt.GuardrailFailureFingerprint;
            previousActionOutputFingerprint = attempt.GuardrailFailureFingerprint is not null
                ? attempt.ActionOutputFingerprint
                : null;

            // §3.5: clear the per-task staging tree before the next attempt so a failed action
            // (whose move never ran) cannot leak attempt N's staged scaffolding into attempt N+1.
            // The StagingMover already deletes staging after a successful move; this covers the
            // action-failed path and does NOT depend on staging being git-untracked. Runs in BOTH
            // modes (serial has no F2 reset). Re-created empty at the top of the next attempt.
            if (!isFinal && task.StagingOutputs is { Count: > 0 })
            {
                ClearStagingTree(EffectiveWorkspace(worktree), task.Id);
            }

            // F2: in worktree mode, reset the segment to taskBase + clean before the next attempt
            // so attempt N+1 starts on a pristine tree and never inherits attempt N's WIP (the
            // wip.txt-survives defect). Failure-kind-agnostic: EVERY non-final worktree attempt resets,
            // which is exactly why the timeout / max-turns feedback above discloses the rollback via the
            // SAME WorktreeWillReset predicate — the claim and the reset are guaranteed to agree (#167).
            if (WorktreeWillReset(worktree, isFinal))
            {
                GitWorktreeProvider.ResetSegment(worktree.WorktreePath, worktree.TaskBase);
            }
        }

        // Budget exhausted → needs-human via exhaustion. This is the §9.2.1 TERMINAL case of the overwatcher
        // — it subsumes the shipped advisory triage (plan 08 §9): the overwatcher delegates to the composed
        // NeedsHumanTriage (unchanged feedback.md/triage.json) and records the halt to decisions[] +
        // overwatch.jsonl. Advisory: EvaluateTerminalAsync swallows a thrown/errored triage internally.
        string? triageFeedbackPath = null;
        if (_overwatch is not null)
        {
            try
            {
                triageFeedbackPath = await _overwatch.EvaluateTerminalAsync(
                    task, _plan, TaskLevelLogDir(task.Id), _plan.PlanDirectory, _plan.Workspace,
                    _journal, _observer, _plan.Config.TriageAutoFile, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Overwatch/triage is advisory — exceptions must never abort the run or change the verdict.
            }
        }

        string exhaustedSuffix = $" — needs human after {budget} attempt(s)";
        if (triageFeedbackPath is not null)
            exhaustedSuffix += $"; triage: {triageFeedbackPath}";

        return last with { Summary = $"{last.Summary}{exhaustedSuffix}" };
    }

    /// <summary>
    /// Re-validate-only (issue #102): run JUST this task's guardrails against the tree the caller
    /// names, spawning NO action/agent attempt. The intended caller is a human who hand-fixed a
    /// <c>needs-human</c> task and wants to confirm the gate now passes WITHOUT burning an
    /// agent attempt that might redo expensive work or overwrite the fix.
    /// <list type="bullet">
    ///   <item>Guardrails run with cwd = the plan <see cref="PlanDefinition.Workspace"/> (the user's
    ///     own checkout where the fix lives) by DEFAULT. In worktree mode the CLI instead supplies the
    ///     plan branch's tree as <paramref name="workspaceOverride"/>, for a task whose work is already
    ///     integrated there (issue #456) — the checkout never held that work, so grading it would be
    ///     meaningless. See that parameter.</item>
    ///   <item>The <c>GUARDRAILS_ACTION_*</c> pointers are deliberately ABSENT: no action ran, so a
    ///     verify-don't-replay guardrail (#62) that requires recorded action output fails honestly
    ///     rather than passing vacuously. <c>GUARDRAILS_STATE_IN</c> is a fresh snapshot of the
    ///     current <c>state.json</c>; no fragment is produced or merged (the human's artifact is the
    ///     deliverable, not new state).</item>
    ///   <item>All pass ⇒ a synthetic <see cref="AttemptOutcome.Succeeded"/> attempt is journaled and
    ///     the task settles <see cref="TaskOutcome.Succeeded"/> (state.json unchanged). Any fail ⇒
    ///     a <c>feedback.md</c> is written and the task settles <see cref="TaskOutcome.GuardrailFailed"/>;
    ///     the journal status stays non-green so the next normal <c>run</c> still re-attempts it.</item>
    /// </list>
    /// Prompt guardrails are fully supported (same <see cref="GuardrailRunner"/> as a normal attempt);
    /// they are NEVER silently skipped.
    /// </summary>
    /// <param name="workspaceOverride">
    /// The tree to verify in, when the caller has one (issue #456). Null — the ordinary serial case —
    /// keeps the plan workspace, where a human's in-place fix lives. The CLI supplies a path only for a
    /// WORKTREE-mode task whose work is already integrated on the plan branch: there the fix was never in
    /// the operator's checkout to begin with, so verifying against the plan-branch tree is the correct
    /// subject rather than a meaningless one.
    /// </param>
    public async Task<TaskResult> RevalidateAsync(
        TaskNode task, CancellationToken cancellationToken, string? workspaceOverride = null)
    {
        var startedAt = DateTimeOffset.UtcNow;
        _observer.TaskStarting(task);

        int attemptNumber = _journal.NextAttemptNumber(task.Id);
        string logDir = AttemptLogDir(task.Id, attemptNumber);
        Directory.CreateDirectory(logDir);
        string relativeLogDir = RelativeLogDir(task.Id, attemptNumber);

        string snapshotPath = _stateManager.CreateSnapshot(logDir);
        // cwd = the plan workspace where a human's in-place fix lives (issue #134 / #102), UNLESS the
        // caller named a tree (issue #456). Worktree mode is no longer refused outright: when the task's
        // work is ALREADY integrated on the plan branch, the checkout never held it, so the CLI verifies
        // against the plan-branch tree and passes that path here.
        string workspace = workspaceOverride ?? ResolveRevalidateWorkingDirectory(task);

        // The guardrail env WITHOUT GUARDRAILS_STATE_OUT (no action) and WITHOUT the
        // GUARDRAILS_ACTION_* pointers: there is no recorded action output to verify against, so a
        // guardrail that reads them sees them absent (a verify-don't-replay guardrail then fails
        // honestly — never a vacuous pass). GUARDRAILS_STATE_IN is the fresh snapshot.
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GUARDRAILS_PLAN_DIR"] = _plan.PlanDirectory,
            ["GUARDRAILS_TASK_ID"] = task.Id,
            ["GUARDRAILS_TASK_DIR"] = task.Directory,
            ["GUARDRAILS_ATTEMPT"] = attemptNumber.ToString(),
            ["GUARDRAILS_STATE_IN"] = snapshotPath,
            ["GUARDRAILS_LOG_DIR"] = logDir
        };
        foreach (KeyValuePair<string, string> extra in task.Action.Env)
        {
            env[extra.Key] = extra.Value;
        }

        // No action attempt here, so there is no ACTOR route to thread and none is invented (#201/§6.5).
        // The judge still RESOLVES — rule 1's frontmatter pin, §6.5.1's floor and the default pointer all
        // apply with no actor rung to key off — it simply resolves against nothing on the rules that need one.
        // BOTH attempt records below therefore carry that resolution as a judge-only provenance
        // (JudgeOnlyProvenance): a revalidate graded by a model must say WHICH model graded it.
        GuardrailRunResult guardrails = await _guardrailRunner.RunAsync(
            task, workspace, env, snapshotPath, logDir, route: null, cancellationToken).ConfigureAwait(false);

        if (cancellationToken.IsCancellationRequested)
        {
            return new TaskResult
            {
                TaskId = task.Id,
                Outcome = TaskOutcome.Cancelled,
                Guardrails = guardrails.Results,
                Summary = "revalidate cancelled"
            };
        }

        if (guardrails.AnyFailed)
        {
            IReadOnlyList<GuardrailResult> failed = guardrails.Results.Where(g => !g.Passed).ToList();
            string feedback = RetryPolicy.ForGuardrailFailures(task, attemptNumber, guardrails.Results);
            AtomicFile.WriteAllText(Path.Combine(logDir, "feedback.md"), feedback);

            var failedRecord = new AttemptRecord
            {
                Attempt = attemptNumber,
                StartedAt = startedAt,
                EndedAt = DateTimeOffset.UtcNow,
                ActionExitCode = null,
                Outcome = AttemptOutcome.GuardrailFailed,
                FailedGuardrails = failed
                    .Select(g => new FailedGuardrail { Name = g.Name, Reason = g.Reason ?? "guardrail failed" })
                    .ToList(),
                // Plan 30 §3.4: a revalidate runs NO action — the human's in-place fix is the "attempt" —
                // so the ACTION half is absent and only the guardrail pass, which genuinely ran and was
                // measured inside GuardrailRunner, is recorded. Half-populated on purpose, and the same
                // shape the in-between attempt settles carry with the halves swapped. Null-guarded rather
                // than assumed: AttemptSegments must never be built out of two nulls.
                Segments = guardrails.GuardrailMs is { } failedMs
                    ? new AttemptSegments { GuardrailMs = failedMs }
                    : null,
                LogDir = relativeLogDir,
                Provenance = JudgeOnlyProvenance(guardrails.Judge)
            };
            // NeedsHuman, not pending: the gate still does not pass, so the task stays a non-green
            // halt the human must keep working on — exactly as a normal failed attempt would leave it.
            _journal.RecordAttempt(task.Id, failedRecord, JournalTaskStatus.NeedsHuman);
            _observer.AttemptFinished(task, failedRecord);

            var result = new TaskResult
            {
                TaskId = task.Id,
                Outcome = TaskOutcome.GuardrailFailed,
                Guardrails = guardrails.Results,
                Summary = $"revalidate: guardrail(s) still failing: {string.Join(", ", failed.Select(g => g.Name))}"
            };
            _observer.TaskFinished(result);
            return result;
        }

        // All guardrails pass against the current workspace. Journal a synthetic succeeded attempt —
        // no fragment merge (state.json is untouched: the artifact is the deliverable, and any state
        // earlier attempts contributed is already merged).
        var record = new AttemptRecord
        {
            Attempt = attemptNumber,
            StartedAt = startedAt,
            EndedAt = DateTimeOffset.UtcNow,
            ActionExitCode = null,
            Outcome = AttemptOutcome.Succeeded,
            // Plan 30 §3.4: the guardrail half only, for the reason given at the failed sibling above.
            Segments = guardrails.GuardrailMs is { } okMs
                ? new AttemptSegments { GuardrailMs = okMs }
                : null,
            LogDir = relativeLogDir,
            Provenance = JudgeOnlyProvenance(guardrails.Judge)
        };
        // §7.2 (#274 Part A): a revalidate that flips the task to succeeded also stamps its definition
        // hash, so a subsequent resume detects a later definition edit rather than skipping stale.
        // Plan 32 §5.2: the pin captured at load, never a disk recompute — no fallback, ever.
        _journal.RecordAttempt(
            task.Id, record, JournalTaskStatus.Succeeded, definitionHash: task.DefinitionHashAtLoad);
        _observer.AttemptFinished(task, record);

        var ok = new TaskResult
        {
            TaskId = task.Id,
            Outcome = TaskOutcome.Succeeded,
            Guardrails = guardrails.Results,
            Summary = $"revalidate ok: {guardrails.Results.Count} guardrail(s) passed against current workspace (no agent attempt)"
        };
        _observer.TaskFinished(ok);
        return ok;
    }

    /// <summary>
    /// Compact human-readable duration for the success summary: <c>43s</c>, <c>2m13s</c>,
    /// <c>1h04m</c>. Sub-minute keeps one decimal under 10s (<c>3.4s</c>) and whole seconds above.
    /// </summary>
    internal static string FormatDuration(TimeSpan d)
    {
        if (d < TimeSpan.Zero)
        {
            d = TimeSpan.Zero;
        }

        if (d.TotalHours >= 1)
        {
            return $"{(int)d.TotalHours}h{d.Minutes:D2}m";
        }

        if (d.TotalMinutes >= 1)
        {
            return $"{(int)d.TotalMinutes}m{d.Seconds:D2}s";
        }

        return d.TotalSeconds < 10
            ? $"{d.TotalSeconds:0.#}s"
            : $"{(int)d.TotalSeconds}s";
    }

    /// <summary>
    /// One attempt, bracketed by its write-scope BASE (issue #816): the segment's taskBase in worktree mode, or — in
    /// serial mode — a snapshot of the workspace taken immediately before the attempt (<see cref="ScopeDiffBase"/>),
    /// released when the attempt returns. Serial mode used to run no write-scope check at all; the snapshot is what
    /// gives it a base to diff against.
    /// </summary>
    private async Task<AttemptResult> RunAttemptAsync(
        TaskNode task,
        WorktreeHandle worktree,
        int attemptNumber,
        string? previousFeedbackPath,
        bool isFinal,
        int timeoutRetries,
        int maxTurnsRetries,
        int guardrailFailedRetries,
        PermissionWallTracker permissionWalls,
        HashSet<string> pathsWrittenOutOfScope,
        CancellationToken cancellationToken,
        int priorSilentStalls = 0,
        int priorThrashes = 0)
    {
        string? unavailable = null;
        string? snapshotFailure = null;
        ScopeDiffBase? scopeBase;
        if (IsRealGitSegment(worktree))
        {
            scopeBase = ScopeDiffBase.ForSegment(worktree.WorktreePath, worktree.TaskBase);
        }
        else if ((unavailable = SerialScopeUnavailableReason()) is null)
        {
            scopeBase = ScopeDiffBase.TryCaptureSerial(
                _plan.Workspace, _plan.PlanDirectory, out snapshotFailure, cancellationToken);
            unavailable = snapshotFailure;
            if (scopeBase is not null)
            {
                // #816 review Q2b: journal the snapshot, so a resume after a kill/crash/host-sleep can diff against it.
                _journal.SetScopeSnapshotTree(task.Id, scopeBase.Base);
                AttemptArtifacts.WriteRawCaptureSkippedNote(AttemptLogDir(task.Id, attemptNumber), scopeBase.RawCaptureSkipped);
            }
        }
        else
        {
            scopeBase = null;
        }

        var scopeNotes = new AttemptScopeAnnotation { NotChecked = snapshotFailure };
        if (scopeBase is not null)
        {
            scopeNotes.AddNestedReposSkipped(scopeBase.SkippedNestedRepos);
        }

        // #816 second review (WEAK A): the journaler reads these facts when it builds this attempt's record, so
        // run.json and AttemptFinished carry them — they are all settled before any journaler call.
        _journaler.BeginScopeAnnotation(task.Id, scopeNotes);
        using (scopeBase)
        {
            AttemptResult attempt;
            try
            {
                attempt = await RunAttemptCoreAsync(
                    task, worktree, attemptNumber, previousFeedbackPath, isFinal, timeoutRetries, maxTurnsRetries,
                    guardrailFailedRetries, permissionWalls, pathsWrittenOutOfScope, cancellationToken,
                    priorSilentStalls, priorThrashes, scopeBase, unavailable, scopeNotes).ConfigureAwait(false);
            }
            finally
            {
                _journaler.EndScopeAnnotation(task.Id);
            }

            if (scopeBase?.IndexFile is not null)
            {
                // The attempt ENDED — its own end-of-attempt check ran — so the snapshot is no longer an open question.
                _journal.SetScopeSnapshotTree(task.Id, null);
            }

            // #816 review WEAK 6: a scope check that could not run, or a revert that failed, is loud — the console,
            // the attempt log and the attempt's own summary — never only a file.
            if (scopeNotes.NotChecked is { } notChecked && attempt.Result.Outcome != TaskOutcome.TransientPause)
            {
                _observer.WriteScopeNotChecked(task, attemptNumber, notChecked);
                AttemptArtifacts.WriteScopeUncheckedNote(AttemptLogDir(task.Id, attemptNumber), notChecked);
                attempt = attempt with
                {
                    Result = attempt.Result with
                    {
                        Summary = AppendClause(attempt.Result.Summary, $"write scope NOT checked this attempt: {notChecked}")
                    }
                };
            }

            // #827: commit-less nested repos every harness add left out are named, never a silent skip.
            // Worktree mode: the segment commit (Integrate) runs AFTER this attempt and leaves such a repo out, i.e. the
            // work inside it is NOT delivered. That must be named even when no writeScope was enforced and no check ran,
            // so the same detection is asked here, independent of the scope check.
            bool segmentMode = IsRealGitSegment(worktree);
            if (segmentMode && attempt.Result.Outcome != TaskOutcome.TransientPause)
            {
                try
                {
                    scopeNotes.AddNestedReposSkipped(SegmentStaging.FindCommitlessNestedRepos(worktree.WorktreePath));
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    // Diagnostics only: the staging itself fails loudly if git cannot cope.
                }
            }

            if (scopeNotes.NestedReposSkipped.Count > 0 && attempt.Result.Outcome != TaskOutcome.TransientPause)
            {
                AttemptArtifacts.WriteNestedReposSkippedNote(AttemptLogDir(task.Id, attemptNumber), scopeNotes.NestedReposSkipped);
                string repos = string.Join(", ", scopeNotes.NestedReposSkipped);
                attempt = attempt with
                {
                    Result = attempt.Result with
                    {
                        Summary = AppendClause(
                            attempt.Result.Summary,
                            segmentMode
                                ? $"WARNING: untracked nested git repo(s) with no commit will NOT be committed or delivered with this task's work (git cannot stage one; commit inside to include): {repos}"
                                : $"left out of write-scope staging (untracked nested git repo with no commit; git cannot stage one): {repos}")
                    }
                };
            }

            // #816 fifth review: a worktree-mode revert that REMOVED a link (a directory the attempt or its guardrails
            // replaced with a link out of the segment) names every one — never a silent structural change.
            if (scopeNotes.RemovedLinks.Count > 0 && attempt.Result.Outcome != TaskOutcome.TransientPause)
            {
                string links = string.Join(", ", scopeNotes.RemovedLinks.Distinct(StringComparer.Ordinal));
                AttemptArtifacts.WriteRemovedLinksNote(AttemptLogDir(task.Id, attemptNumber), links);
                attempt = attempt with
                {
                    Result = attempt.Result with
                    {
                        Summary = AppendClause(
                            attempt.Result.Summary, $"removed link(s) out of the worktree before reverting under them: {links}")
                    }
                };
            }

            return attempt;
        }
    }

    /// <summary>
    /// #816 second review (WEAK B): run-start handling of an attempt that never ENDED in an earlier process (the
    /// harness was killed, crashed, or the host slept), found as a leftover <c>scopeSnapshotTree</c> in the journal.
    /// Runs before any task is dispatched, so nothing this run does can be mistaken for it. In SERIAL mode the
    /// workspace is diffed against that snapshot and every out-of-scope difference is REPORTED — kept as a patch in
    /// the task's log dir, announced loudly (<see cref="IRunObserver.InterruptedAttemptChangesFound"/>) and handed to
    /// that task's first attempt as feedback — but NOT reverted: the harness cannot tell the dead attempt's writes
    /// from a human's post-crash fix or a <c>git pull</c>. The field is cleared in EVERY mode (a worktree resume never
    /// reuses the old segment, so there is nothing to diff there).
    /// </summary>
    public void PrepareRun(bool worktreeMode)
    {
        if (worktreeMode)
        {
            StartOutsideWriteWatch();
        }

        foreach (TaskNode task in _plan.Tasks)
        {
            if (!_journal.Document.Tasks.TryGetValue(task.Id, out TaskJournalEntry? entry)
                || entry.ScopeSnapshotTree is not { Length: > 0 } tree)
            {
                continue;
            }

            try
            {
                if (!worktreeMode)
                {
                    ReportInterruptedAttempt(task, tree);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _observer.WriteScopeNotChecked(
                    task, _journal.NextAttemptNumber(task.Id), $"the interrupted earlier attempt could not be checked: {ex.Message}");
            }
            finally
            {
                _journal.SetScopeSnapshotTree(task.Id, null);
            }
        }
    }

    private void ReportInterruptedAttempt(TaskNode task, string tree)
    {
        int nextAttempt = _journal.NextAttemptNumber(task.Id);
        if (SerialScopeUnavailableReason() is { } unavailable)
        {
            _observer.WriteScopeNotChecked(task, nextAttempt, unavailable);
            return;
        }

        using ScopeDiffBase? interrupted = ScopeDiffBase.TryFromSerialTree(
            _plan.Workspace, _plan.PlanDirectory, tree, out string? failure);
        if (interrupted is null)
        {
            _observer.WriteScopeNotChecked(task, nextAttempt, $"the interrupted earlier attempt could not be checked: {failure}");
            return;
        }

        WriteScopeCheckResult check = WriteScopeCheck.Check(
            interrupted, WithImplicitStagingScope(task.WriteScope ?? [], task.StagingOutputs));
        if (check.OffendingPaths.FirstOrDefault(o => o.Status == '?') is { } gitError)
        {
            _observer.WriteScopeNotChecked(task, nextAttempt, $"the interrupted earlier attempt could not be checked: {gitError.Path}");
            return;
        }

        if (check.OffendingPaths.Count == 0)
        {
            return;
        }

        string logDir = TaskLevelLogDir(task.Id);
        string? patchPath = AttemptArtifacts.WriteOutOfScopePatch(
            logDir, WriteScopeCheck.CaptureOffendingPatch(interrupted, check.OffendingPaths));
        _observer.InterruptedAttemptChangesFound(task, check.OffendingPaths, patchPath);

        Directory.CreateDirectory(logDir);
        string feedback = Path.Combine(logDir, "interrupted-attempt-scope.md");
        AtomicFile.WriteAllText(feedback, RetryPolicy.ForInterruptedAttemptChanges(task, check, patchPath));
        _interruptedAttemptFeedback[task.Id] = feedback;
    }

    /// <summary>
    /// #816 third review: the interrupted-attempt notice PLUS the feedback the next attempt would otherwise have been
    /// given — <paramref name="currentFeedback"/> if set, else the latest journaled attempt's own <c>feedback.md</c> —
    /// written as one file beside the notice, and its path returned. The notice alone when there is nothing to add.
    /// </summary>
    private string CombineWithLatestFeedback(TaskNode task, string interruptedFeedback, string? currentFeedback)
    {
        string? previous = currentFeedback;
        if (previous is null
            && _journal.Document.Tasks.TryGetValue(task.Id, out TaskJournalEntry? entry)
            && entry.Attempts.Count > 0)
        {
            previous = Path.Combine(
                _plan.PlanDirectory, entry.Attempts[^1].LogDir.Replace('/', Path.DirectorySeparatorChar), "feedback.md");
        }

        if (previous is null || !File.Exists(previous))
        {
            return interruptedFeedback;
        }

        try
        {
            string combined = Path.Combine(Path.GetDirectoryName(interruptedFeedback)!, "interrupted-attempt-feedback.md");
            AtomicFile.WriteAllText(
                combined,
                File.ReadAllText(interruptedFeedback) + "\n---\n\n# The latest recorded attempt's feedback\n\n" +
                File.ReadAllText(previous));
            return combined;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return interruptedFeedback;
        }
    }

    /// <summary>#848, SSOT §9.4.2. Null in serial mode, where a task's workspace IS the checkout, and when git failed.</summary>
    private OutsideWriteWatch? _outsideWrites;

    private void StartOutsideWriteWatch()
    {
        try
        {
            _outsideWrites = new OutsideWriteWatch(_plan.Workspace, _plan.PlanDirectory);
            _journal.RecordOutsideWrites([], []);
        }
        catch (InvalidOperationException)
        {
            // Not a git checkout: nothing is watched, and the absent outsideWrites says so.
        }
    }

    /// <summary>A report only: nothing here changes the attempt (#848).</summary>
    private void ReportOutsideWrites(TaskNode task, int attempt, OutsideWriteWatch.Window? window, string? check)
    {
        if (window is null)
        {
            return;
        }

        (IReadOnlyList<OutsideWrite> writes, IReadOnlyList<string> notChecked) = window.Since(check);
        if (writes.Count == 0 && notChecked.Count == 0)
        {
            return;
        }

        string by = check is null ? "action" : $"check {check}";
        _journal.RecordOutsideWrites(writes, [.. notChecked.Select(reason => $"{task.Id} attempt {attempt}, {by}: {reason}")]);
        _observer.OutsideWritesFound(task, attempt, writes, notChecked);
    }

    /// <summary>#816: run-start interrupted-attempt reports, consumed by each task's first attempt (see PrepareRun).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _interruptedAttemptFeedback =
        new(StringComparer.Ordinal);


    /// <summary>
    /// Join <paramref name="clause"/> onto a summary with "; " (#816 review NIT 12): a summary that already ends in a
    /// sentence (the context-lever text does) loses its full stop first, so the join never reads ".;".
    /// </summary>
    internal static string AppendClause(string? summary, string clause)
    {
        string head = (summary ?? "").TrimEnd();
        if (head.Length == 0)
        {
            return clause;
        }

        return (head.EndsWith('.') && !head.EndsWith("..", StringComparison.Ordinal) ? head[..^1] : head) + "; " + clause;
    }

    /// <summary>
    /// #816: why serial mode cannot snapshot the workspace for the write-scope check, or null when it can — asked of
    /// git once per executor (the workspace cannot change during a run).
    /// </summary>
    private string? SerialScopeUnavailableReason()
    {
        if (!_serialScopeProbed)
        {
            _serialScopeUnavailable = ScopeDiffBase.SerialUnavailableReason(_plan.Workspace);
            _serialScopeProbed = true;
        }

        return _serialScopeUnavailable;
    }

    private bool _serialScopeProbed;
    private string? _serialScopeUnavailable;

    private async Task<AttemptResult> RunAttemptCoreAsync(
        TaskNode task,
        WorktreeHandle worktree,
        int attemptNumber,
        string? previousFeedbackPath,
        bool isFinal,
        int timeoutRetries,
        int maxTurnsRetries,
        int guardrailFailedRetries,
        PermissionWallTracker permissionWalls,
        HashSet<string> pathsWrittenOutOfScope,
        CancellationToken cancellationToken,
        int priorSilentStalls,
        int priorThrashes,
        ScopeDiffBase? scopeBase,
        string? scopeUnavailableReason,
        AttemptScopeAnnotation scopeNotes)
    {
        var startedAt = DateTimeOffset.UtcNow;
        HostSleepMark? sleepMark = _hostSleep?.Mark();
        string logDir = AttemptLogDir(task.Id, attemptNumber);
        Directory.CreateDirectory(logDir);
        string relativeLogDir = RelativeLogDir(task.Id, attemptNumber);

        // #201 / DoR §6: THE attempt-launch resolution — which promptRunners block, model, effort and
        // rung this attempt runs on. Resolved HERE, once, immediately before THIS attempt launches
        // (retries included), and the ONE result feeds BOTH the provenance built below and the model the
        // invocation actually runs on (threaded into the ActionRunner call). One resolution, two
        // consumers — never two derivations that agree only by construction, which is the drift #198's
        // provenance and #200's argv override used to have.
        //
        // §6.2's no-route outcome (nothing serves the rung, at it or above it) is settled just below,
        // BEFORE anything launches. Quietly turning it into a legacy launch is the silent fallback D30
        // severed, so it gets its own branch rather than being papered over.
        TierResolution? route = ResolveRoute(task, guardrailFailedRetries);

        // #198: the provenance the harness knows BEFORE the attempt runs — the resolved route, the
        // segment worktree + base commit, and (#382) the declared/injected tool grants. Written to the
        // attempt log dir as a machine-readable header artifact regardless of outcome, and carried onto
        // the journal AttemptRecord on the success paths below.
        Journal.AttemptProvenance? provenance = BuildProvenance(task, worktree, route);
        AttemptArtifacts.WriteProvenance(logDir, provenance);
        // #382: the same grant split, in prose, at the head of the attempt's own log dir — a human
        // reading logs sees what the harness ADDED to what the plan DECLARED without querying run.json.
        WriteToolGrantHeader(logDir, provenance);
        // #201 / DoR §6.2: the same ROUTE, in prose, beside it — plus the two lines §6.2 requires to be
        // LOUD (a climb, and a binding D28 costly ceiling once this task is on a re-attempt). Built from
        // the SAME `route` and the SAME provenance object resolved above: a disclosure that resolved
        // again would be the third derivation of a decision that must have exactly one.
        WriteRouteDisclosure(logDir, attemptNumber, route, provenance);

        // #201 / DoR §6.2: NO candidate block exists at the requested rung or at any stronger one.
        // Settle needs-human HERE — above the state snapshot, the environment and the runner call —
        // journalling the distinct AttemptOutcome.NoRoute (§12.4) so a human, and #9 triage, reads a
        // routing CONFIG gap rather than a generic action failure. A no-route DISCOVERED AFTER an
        // attempt ran on some fallback is not a no-route, it is a silent fallback wearing the name, and
        // there is nothing to fall back TO: D30 makes legacy the no-RUNG path and this the no-CANDIDATE
        // path, so the runner's own model is out, and a costly block a ceiling excluded is out too —
        // that floor constrains what the HARNESS may choose, and only a human's pin crosses it (D22).
        // No retry either: resolution is a pure function of the tag and the registry, so every further
        // attempt resolves identically. The provenance built above rides the record — `tierSource` says
        // WHERE the unservable rung was asked for, while `provenance.tier`, the rung SERVED, is absent
        // because none was.
        if (route is { NoRoute: true })
        {
            return _journaler.NoRoute(
                task, attemptNumber, startedAt, relativeLogDir, logDir, provenance, NoRouteReason(route));
        }

        // #524: the SAME route, announced to the observers, at LAUNCH. `AttemptModelResolved` below
        // cannot fire until the runner has reported what it ran on, so a surface fed only from it reads
        // a placeholder for the whole attempt (MEASURED at 14m02s and longer on plan 24's run.json), and
        // a §6.2 climb resolved above reaches no console surface at all — only attempt-route.log. Raised
        // here, after the no-route branch has settled and before the action launches, off the SAME
        // `route` and `provenance` the disclosure above was written from: nothing is re-derived and no
        // new plumbing exists. The guard is the precondition, not defensiveness — `RunnerName` is null
        // for no-route and `provenance.Model` is null for a script attempt (ResolveRoute returns null
        // outright there, so no second Kind test is needed), and with nothing to name there is no route
        // to disclose. `route.Climbed` is the ONLY owner of the climb predicate: `requestedTier` is
        // written only when the climb actually moved the rung, so its presence stays the signal.
        if (route is { RunnerName: { } runnerName } && provenance?.Model is { } routeModel)
        {
            _observer.AttemptRouteResolved(
                task, attemptNumber, runnerName, routeModel,
                route.Tier, route.Climbed ? route.RequestedTier : null);
        }

        string snapshotPath = _stateManager.CreateSnapshot(logDir);
        string fragmentOutPath = Path.Combine(logDir, "action-out-fragment.json");

        // Staging (SSOT §3.5, issue #130): when the task declares stagingOutputs, the action writes
        // its .claude/-destined deliverable to a pre-created staging dir under the EFFECTIVE
        // workspace (the segment worktree in worktree mode, the plan workspace in serial mode); the
        // harness moves it into the real .claude/ path after the action succeeds and before the
        // write-scope check and guardrails. Null when the task declares no staging.
        string effectiveWorkspace = EffectiveWorkspace(worktree);
        string? stagingDir = task.StagingOutputs is { Count: > 0 }
            ? StagingDirFor(effectiveWorkspace, task.Id)
            : null;
        if (stagingDir is not null)
        {
            // Pre-created (unlike STATE_OUT) so the action can Write into it without first creating
            // the tree, and a pre-created empty dir is the "stage here" signal.
            Directory.CreateDirectory(stagingDir);
        }

        IReadOnlyDictionary<string, string> env = BuildEnvironment(
            task, attemptNumber, logDir, snapshotPath, fragmentOutPath, previousFeedbackPath,
            worktree.WorktreePath, stagingDir);
        // cwd = the EFFECTIVE workspace (issue #134): the segment worktree in worktree mode, the plan
        // workspace in serial mode — matching GUARDRAILS_WORKSPACE and EffectiveWorkspace exactly, so
        // a write relative to cwd lands in the segment that Integrate commits (not the user's checkout).
        string workspace = ResolveWorkingDirectory(task, worktree);

        // --- action (script or prompt) --------------------------------------------------
        // Timeout extension (issue #119): after a timeout, each retry gets a longer clock — a
        // same-clock retry just re-times-out. The factor grows 1× → 1.5× → 2.25× …, capped, so a
        // genuinely heavy task is given the wall-clock it demonstrably needs without unbounded growth.
        double timeoutMultiplier = TimeoutMultiplierFor(timeoutRetries);
        // Turn-budget extension (issue #129 / #94): after a max-turns termination, each retry gets a
        // larger turn budget — a same-budget retry just re-exhausts at the same cap. Same growth shape
        // and cap as the timeout clock; applied only to prompt actions (scripts have no turn budget).
        double maxTurnsMultiplier = MaxTurnsMultiplierFor(maxTurnsRetries);
        // Worktree containment hook (issue #199/#192): non-null ONLY for a real segment worktree — a
        // prompt action/guardrail then gets a generated PreToolUse hook hard-enforcing the OUTER
        // containment boundary (WorktreeContainmentHook), on top of the write-scope CHECK's post-hoc
        // diff (the INNER boundary, unaffected). Null in serial mode: no isolated tree to contain to.
        string? worktreeRootForHook = IsRealGitSegment(worktree) ? worktree.WorktreePath : null;
        // #706: the ENFORCED write scope, resolved ONCE and read twice — rendered into the composed prompt by
        // the action runner, and handed to the write-scope check after the action. It is the declared
        // writeScope plus the implicit stagingOutputs destinations (SSOT §3.4/§3.5), i.e. exactly the array
        // the check gates on, so the agent is shown the rule it will be judged by rather than an author's
        // copy of it (in plan 40 that copy named no path at all). #389: a null scope coalesces to [] so the
        // staging destinations still fold in. #816: non-null whenever there is a base to diff against — a real
        // segment, or a serial-mode snapshot of the workspace (ScopeDiffBase). Null only where no retrospective check
        // can run (a serial workspace that is not a git top level), where a section headed "harness-enforced" would
        // be false; that attempt's log dir says so (write-scope-check.log).
        IReadOnlyList<string> scopeWithStaging = WithImplicitStagingScope(task.WriteScope ?? [], task.StagingOutputs);
        IReadOnlyList<string>? enforcedWriteScope = scopeBase is not null ? scopeWithStaging : null;
        if (scopeBase is null && scopeUnavailableReason is not null)
        {
            AttemptArtifacts.WriteScopeUncheckedNote(logDir, scopeUnavailableReason);
        }
        // `route` is the SAME object the provenance above was built from (#201): the model recorded and
        // the model run are one resolution, read twice.
        //
        // Plan 30 §3.4: the ACTION half of the attempt's segmented duration is MEASURED here, around the
        // call, and never read back off the returned ProcessResult — ActionRun.AsProcessResult sets
        // `Duration = TimeSpan.Zero` for a prompt action deliberately (it synthesizes that result for the
        // log artifacts and has no child-process clock to report), so reading it would hand every prompt
        // attempt a confident `0`: a wrong number wearing a measurement's clothes. The guardrail half is
        // measured inside GuardrailRunner for the mirror-image reason — see the clock there.
        // #764 (SSOT §9.9): an action dispatched to an UNCONTAINED writer (a runner that writes files with no
        // §9.4 hook — today `cursor`, under --force, with the plan directory granted by --add-dir) could rewrite
        // the guardrails about to grade it. Snapshot the task's own definition files now; checked right after.
        TaskDefinitionTamperCheck? tamperCheck =
            task.Action.Kind == ActionKind.Prompt
            && DispatchBlockFor(task, route) is { } dispatchBlock
            && PromptRunnerKinds.IsUncontainedWriter(dispatchBlock.Kind)
                ? TaskDefinitionTamperCheck.Begin(task)
                : null;

        // #848: compared after the action and after each check, until this attempt is over.
        using OutsideWriteWatch.Window? outside =
            IsRealGitSegment(worktree) ? _outsideWrites?.Begin(task.Id, attemptNumber) : null;

        var actionClock = Stopwatch.StartNew();
        ActionRun action = await _actionRunner.RunAsync(
            task, attemptNumber, workspace, env, snapshotPath, fragmentOutPath, previousFeedbackPath,
            logDir, timeoutMultiplier, stagingDir, maxTurnsMultiplier, route, cancellationToken, worktreeRootForHook,
            enforcedWriteScope,
            // #816: the write-time hook needs no git, so it applies even where the retrospective check cannot run.
            writeTimeScope: scopeWithStaging).ConfigureAwait(false);
        actionClock.Stop();
        ReportOutsideWrites(task, attemptNumber, outside, check: null);

        // The local is REASSIGNED, exactly as `provenance` is below: ActionRun is immutable and a `with`
        // whose result is discarded changes nothing. Folded onto the run itself rather than kept as a
        // local because every settle below reads its facts off this object.
        action = action with { ActionMs = actionClock.ElapsedMilliseconds };

        AttemptArtifacts.WriteActionLogs(
            logDir, action.AsProcessResult(), ActionKindLabel(task), ActionResultSummary(task, action));

        // #811 (#806's cheap half): the stall watchdog's verdict, persisted as its own events.jsonl row the moment
        // the action returns, before any settle path below can take the attempt somewhere else.
        if (action.FailureKind == PromptFailureKind.Stalled && action.Stall is { } stall)
        {
            _observer.AttemptStalled(
                task, attemptNumber, stall.Bound, stall.SilentFor, stall.SuspendsObserved,
                action.ContextManagement?.Token, action.ContextManagement?.Detail);
        }

        // --- #349: fold the OBSERVED model onto this attempt's provenance ----------------
        // The runner only reports what it actually ran on once it has run, so the observed model cannot
        // be part of the launch-time provenance built above; it is folded onto that SAME object the
        // moment the action returns, before any journal call below reads it. The local is REASSIGNED
        // because records are immutable — a `with` whose result is discarded changes nothing.
        //
        // Onto the PROVENANCE for the same mechanical reason the D32 judge fold below gives: it is the
        // one member that already rides PendingAttempt, so a value folded here reaches BOTH record
        // construction paths with no further edit — the serial AttemptJournaler AND
        // Scheduler.RecordSucceededSettle (`Provenance = pending.Provenance`), the DEFAULT worktree mode.
        //
        // `model` becomes BEST-KNOWN-ACTUAL — observed, else the resolved route, else the "(cli default)"
        // sentinel BuildProvenance already put there. It goes on answering the same question ("what did
        // this attempt run on") with a better answer wherever one exists, so every existing reader
        // improves with no change on its side.
        //
        // `requestedModel` records what the route ASKED for, and ONLY when the two disagree: its PRESENCE
        // is the mismatch signal, and there is no separate flag beside it. Written on every attempt it
        // would be a duplicate of `model` — which is exactly what the contract refuses a `resolvedModel`
        // key for (JournalModel.cs: two fields claiming the same fact is how they drift). A second field
        // earns its place by carrying the DISAGREEMENT.
        //
        // A runner that reported NOTHING changes nothing at all: silence is not a disagreement, and
        // assigning the observed value unconditionally would erase a real route model — or the sentinel,
        // which is the only thing per-attempt provenance has to say for the operator who configured no
        // model anywhere. A SCRIPT attempt ran no model and (in serial mode) has no provenance object to
        // fold onto, so it is skipped rather than given an object of nulls — the same discipline the
        // judge fold applies to a null provenance.
        // Plan 30 §3.3 (#548): the digest rides the SAME fold, extended rather than duplicated (a
        // second `with` against this local would discard the Model/RequestedModel fold above it —
        // records are immutable, so only the LAST assignment to `provenance` survives). The guard
        // widens to admit a runner that reported a digest with no observed model tag: gating this
        // block on ObservedModel alone would skip the fold entirely and lose that digest. When
        // ObservedModel is absent, `observedModel` below is null, so Model and RequestedModel fall
        // through to their launch-time values unchanged — silence about the model stays silence,
        // exactly as before this fold existed at all.
        // #782 §4: the gateway facts ride the SAME fold (one `with`, for the reason given above), and widen its guard
        // the same way the digest did — a gateway dispatch whose stream echoed no model must still record which
        // gateway, and which backend, served it.
        // #817: the compaction counts ride the same fold, for the same reason — facts the runner learned after launch.
        string? observedModel = action.ObservedModel;
        if (provenance is { } launched
            && (observedModel is { } || action.ModelDigest is { } || action.Gateway is { } || action.Compactions is { }))
        {
            provenance = launched with
            {
                Model = observedModel ?? launched.Model,
                RequestedModel = observedModel is { } && launched.Model != observedModel
                    ? launched.Model
                    : launched.RequestedModel,
                ModelDigest = action.ModelDigest ?? launched.ModelDigest,
                Gateway = action.Gateway ?? launched.Gateway,
                BackendModel = action.BackendModel ?? launched.BackendModel,
                Compactions = action.Compactions?.Compactions ?? launched.Compactions,
                CompactionFailures = action.Compactions is { Failures: > 0 } counts
                    ? counts.Failures
                    : launched.CompactionFailures
            };

            // Re-mirror it, for the reason the judge fold re-mirrors below: on the guardrail-FAILED path
            // attempt-provenance.json is the ONLY surface that records this at all, because
            // AttemptJournaler.FailedAttempt takes no provenance parameter. An attempt that learned what
            // actually served it must not lose that the moment it goes red.
            AttemptArtifacts.WriteProvenance(logDir, provenance);

            // #349: and the PROSE twin, which has exactly the same problem. attempt-route.log was written
            // at launch — necessarily, since an attempt that dies before the runner returns must still
            // leave a route log — so it names the model the route ASKED for, stated with the confidence of
            // a fact. Re-written here from the FOLDED object, it names the model that actually ran and
            // gains its `requested model: ` line; the second write supersedes the first, exactly as the
            // re-mirror above does. Rewriting it is the cheap half of keeping the two surfaces from
            // disagreeing about one attempt, and the writer is best-effort, so a rewrite that fails is a
            // stale disclosure — never a failed attempt.
            WriteRouteDisclosure(logDir, attemptNumber, route, provenance);
        }

        // #349: and the LIVE surface. The disclosure above is a file an operator opens after the fact; this
        // is what reaches the task table and the --no-ui stream WHILE the run is going, which is when a
        // substituted model is still worth knowing. Raised HERE because this is the first point at which
        // best-known-actual is settled — the fold above is the ONE place that decides which model this
        // attempt ran on, so both strings go across VERBATIM off the provenance it produced. Recomputing
        // the comparison here would make this a second owner of a rule that must have exactly one, and it
        // would drift from the run.json this event is supposed to be showing.
        //
        // OUTSIDE the fold, not inside it: a runner that reported nothing still ran on the resolved route
        // (or the "(cli default)" sentinel), and that is an ordinary attempt whose model the operator is
        // owed. Raising only on a disagreement would make the model line appear exactly when something is
        // odd and vanish the rest of the time — a surface seen only in trouble teaches nothing about the
        // healthy case it is being compared against. An attempt with no model at all (a script attempt, or
        // serial mode's null provenance) announces nothing: `model` is non-nullable on this signature
        // because a null there has no meaning.
        if (provenance?.Model is { } attemptModel)
        {
            _observer.AttemptModelResolved(task, attemptNumber, attemptModel, provenance.RequestedModel);
        }

        // --- #816: the write-scope check at the end of EVERY attempt -------------------------
        // The phase-1 check below runs only after an action that SUCCEEDED. Every other ending — a failed action, a
        // timeout, a turn cap, a cancel, a staging / fragment / harness-write rejection — used to return before it,
        // and its out-of-scope writes were carried forward unchecked: in serial mode straight into the next attempt
        // (the workspace is never reset, and the feedback says to CONTINUE from the partial work), in worktree mode
        // into the salvage stash the next attempt is pointed at. Run lazily, at most once, by the first such site
        // that needs it; ScopeSection() is the feedback text naming what it reverted.
        EndOfAttemptScope? endOfAttemptScope = null;
        bool endOfAttemptScopeRan = false;
        EndOfAttemptScope? EnforceEndOfAttemptScope()
        {
            if (!endOfAttemptScopeRan)
            {
                endOfAttemptScopeRan = true;
                endOfAttemptScope = EnforceScopeAtAttemptEnd(
                    scopeBase, enforcedWriteScope, logDir, pathsWrittenOutOfScope, scopeNotes);
                if (endOfAttemptScope is { } done)
                {
                    // Read by the journaler when it builds this attempt's record (run.json scopeRevertedPaths).
                    scopeNotes.RevertedPaths = done.Check.OffendingPaths.Select(o => o.Path).ToList();
                }
            }

            return endOfAttemptScope;
        }

        // #816 review Q1: serial mode runs in the operator's own checkout, so a change "during the attempt" may not be
        // the agent's. The text says so rather than blaming the agent flatly.
        bool sharedWorkspace = !IsRealGitSegment(worktree);
        string ScopeSection() => EnforceEndOfAttemptScope() is { } reverted
            ? RetryPolicy.ForOutOfScopeWritesReverted(
                reverted.Check, reverted.PatchPath, reverted.Reverted, task.Action.Kind, sharedWorkspace)
            : "";

        // #816 review Q2a: a terminal halt (tamper, needsHuman, a permission wall) in SERIAL mode leaves the workspace
        // as it stands for the human and for a resume, so it gets the end-of-attempt revert too — and the escalation
        // names what was reverted. Wrapping a halt is ONE line — `return WithSerialScopeReport(() => _journaler.X(...));`
        // — and the ORDER is the point (#816 second review, WEAK A): the revert runs FIRST, so the journaler's record
        // (run.json scopeRevertedPaths) and AttemptFinished already carry it; the section and the summary clause are
        // then added to the halt's feedback.md and result before anything downstream (the escalation) reads them.
        // For a site whose halt DECISION is made inside a helper that journals (WallHalt): run the serial revert first.
        // Memoised, so the retry path that follows when the helper does not halt re-uses the same result.
        void PreEnforceForSerialHalt()
        {
            if (sharedWorkspace)
            {
                EnforceEndOfAttemptScope();
            }
        }

        AttemptResult WithSerialScopeReport(Func<AttemptResult> halt) => WithScopeReport(halt, enforce: sharedWorkspace);

        // #817 re-review: the halts that settle an UNFINISHED action on their own (runner configuration, the #800/#817
        // repeated-context-pressure halts, the #815 repeated silent stall) ran the end-of-attempt check in BOTH modes
        // before #817 wrapped them, because an unfinished attempt never reaches the phase-1 check. They keep that: the
        // check, out-of-scope.patch, scopeRevertedPaths, the section (once) and the summary clause, in worktree mode too.
        AttemptResult WithEndOfAttemptScopeReport(Func<AttemptResult> halt) => WithScopeReport(halt, enforce: true);

        AttemptResult WithScopeReport(Func<AttemptResult> halt, bool enforce)
        {
            EndOfAttemptScope? reverted = enforce ? EnforceEndOfAttemptScope() : null;
            AttemptResult halted = halt();
            if (reverted is null)
            {
                return halted;
            }

            string section = ScopeSection();
            // Every halt writes the attempt's feedback.md, but not every one hands its path back (NeedsHuman does not).
            string feedbackFile = halted.FeedbackPath ?? Path.Combine(logDir, "feedback.md");
            if (File.Exists(feedbackFile))
            {
                try
                {
                    File.AppendAllText(feedbackFile, section);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort: the summary below still names the paths.
                }
            }

            return halted with
            {
                Result = halted.Result with
                {
                    Summary = AppendClause(halted.Result.Summary, RevertedClause(reverted, sharedWorkspace))
                }
            };
        }

        if (cancellationToken.IsCancellationRequested)
        {
            // #816: a cancelled attempt is journaled back to pending and a resume continues from the SERIAL workspace
            // as it stands, so its out-of-scope writes are reverted now. A worktree segment is never carried into a
            // resume (a resume mints a fresh segment), so it is left alone.
            if (!IsRealGitSegment(worktree))
            {
                EnforceEndOfAttemptScope();
            }

            // Plan 30 §3.4: the EARLIER of the two mid-attempt cancels. The action ran and was timed;
            // no guardrail has, so the pair is ActionMs-only — a half-populated record, not a gap.
            return _journaler.Cancelled(
                task, attemptNumber, startedAt, relativeLogDir, action.AsProcessResult(),
                action.CostUsd, action.Usage, provenance: provenance, turns: action.Turns,
                segments: AttemptJournaler.SegmentsFor(action));
        }

        // --- #764: task-definition tamper check (uncontained writers only) ---------------
        // FAILS the attempt, and settles it: a retry would run against the rewritten definition, which is
        // exactly what cannot be trusted. Ahead of every other outcome (needsHuman included) because every
        // later verdict would be graded by files the agent itself may have written.
        if (tamperCheck?.Changes() is { Count: > 0 } tampered)
        {
            string files = string.Join(", ", tampered);
            string tamperFeedback =
                $"# Task '{task.Id}' modified its own definition\n\n" +
                "This attempt ran on a runner with no containment hook and no tool allowlist (SSOT §9.9), and " +
                "while it ran, files in the task's own definition changed:\n\n" +
                string.Concat(tampered.Select(t => $"- {t}\n")) +
                "\nA task may not edit its manifest, its action prompt, its guardrails or its preflights: they are " +
                "what grades it. The attempt is failed and the task settled needs-human rather than retried, " +
                "because a retry would be graded by the rewritten files. Inspect the changes (git diff on the plan " +
                "folder), restore what should not have changed, and re-run.\n";
            return WithSerialScopeReport(() => _journaler.FailedAttempt(
                task, attemptNumber, startedAt, relativeLogDir, logDir, tamperFeedback, isFinal: true,
                AttemptOutcome.ActionFailed,
                new TaskResult
                {
                    TaskId = task.Id,
                    Outcome = TaskOutcome.NeedsHuman,
                    ActionExitCode = action.ExitCode,
                    Summary = $"the action modified the task's own definition ({files}); guardrails skipped, " +
                              "not retried — a retry would be graded by the rewritten files"
                },
                costUsd: action.CostUsd, usage: action.Usage, provenance: provenance, turns: action.Turns,
                segments: AttemptJournaler.SegmentsFor(action)));
        }

        // --- needsHuman short-circuit (SSOT §9): record + escalate IMMEDIATELY -----------
        // #554 / plan 31 §3: PRESERVE first. Until now this returned before any salvage call, so an
        // agent that wrote real work and then asked a human left nothing behind — and "the work is
        // discarded" understates it: the attempt loop returns terminally on NeedsHuman BEFORE the F2
        // reset, so the tree is not reset, it is ORPHANED (a resume mints a new runId and a fresh segment
        // at planHead; reuse/fork are intra-run; reclaim only deletes after the staleness threshold).
        // The ref and the patch are therefore the ONLY durable copies anyone — the resumed agent, the
        // triaging human, the firstmate — can be pointed at.
        if (action.NeedsHumanQuestion is { } question)
        {
            return WithSerialScopeReport(() => _journaler.NeedsHuman(
                task, attemptNumber, startedAt, relativeLogDir, logDir, action, question,
                action.NeedsHumanOptions, action.NeedsHumanKind, provenance: provenance,
                salvage: TryStashEscalatingAttempt(task, worktree, attemptNumber, enforcedWriteScope ?? []),
                segments: AttemptJournaler.SegmentsFor(action)));
        }

        // #816: an action that did not succeed never reaches the phase-1 check. Enforce the scope NOW, before any
        // settle below can stash, pause-and-rerun or retry this attempt's tree.
        if (!action.Succeeded)
        {
            EnforceEndOfAttemptScope();
        }

        // --- permission wall observation (issues #86 / #104 / #325 / #708) ---------------
        // Feed this attempt's refused targets, paths and commands alike, to the cross-attempt tracker
        // UNCONDITIONALLY, naming which are commands: a command is never the structural .claude/ wall (#708).
        // (The #321 observe-filter that dropped .claude/ paths whenever a needsHarnessWrite was present is GONE —
        // subsumed by the outcome-aware halt below.) Then compute the wall verdict ONCE. WHERE that
        // verdict is consulted is outcome-aware:
        //   • #86 REPEATED (a path or command refused across ≥2 attempts): consulted at the attempt's OUTCOME.
        //     #708 moved it there from an EAGER check that ran before the outcome was known, and so pre-empted a
        //     CONVERGED attempt: plan 40's task 21 finished its deliverable on attempt 2, but a self-check command
        //     it was not granted had been refused on attempts 1 and 2, so attempt 2 settled permission-denied and
        //     its guardrail never ran. Now:
        //       - the ACTION FAILED: halt (the action-failed site below), for paths and commands alike. That is
        //         the budget #86 protects, the one an agent burns while STUCK at the wall;
        //       - the action succeeded and the guardrails PASS: green, whatever was refused;
        //       - the action succeeded and a guardrail FAILED: a repeated WRITE PATH halts, since a retry would be
        //         refused the same write, and a repeated COMMAND is an ordinary guardrail-failed retry carrying
        //         it as secondary context (the guardrail-failed site below).
        //   • #104/#325 STRUCTURAL (a .claude/ path): consulted only on an attempt that did NOT converge
        //     — the action failed OR the guardrails failed (the two sites below). A CONVERGED attempt
        //     (guardrails pass) goes GREEN regardless of a .claude/ refusal the agent recovered from in
        //     the same attempt. That is the #325 fix: a task extending an EXISTING .claude/ file ran
        //     `cp ".claude/…" <staging>` (the .claude/ path a READ SOURCE), the Bash classifier phrased
        //     it as a WRITE and refused, the agent RECOVERED via the Read tool, the deliverable landed,
        //     and the guardrails passed — such an attempt must be green, not a structural halt. Deferring
        //     to the outcome also SUBSUMES the #321 probe-then-hatch escape-hatch yield: a converged
        //     hatch attempt is green by this same general rule, so no .claude/-specific filter is needed.
        //     #329 REFINES what a non-converged structural halt REPORTS (never WHEN it halts): the
        //     guardrail-failed site reports the true `guardrail-failed` outcome + failedGuardrails[] (with
        //     the .claude/ wall as secondary context), because a guardrail genuinely ran and failed; only
        //     the action-failed site (no guardrail reached — the pure #104 first-attempt wall) still
        //     reports `permission-denied`.
        permissionWalls.Observe(attemptNumber, action.BlockedWritePaths, action.RefusedCommands);
        PermissionWallDecision wall = permissionWalls.ShouldHalt();

        // #708 W6: of the repeated write PATHS, the ones INSIDE the scope this attempt is enforced against — the only
        // ones that can be this task's deliverable, and therefore the only ones that settle an attempt whose action
        // succeeded. A path outside that scope would be reverted by the write-scope check below however it was
        // written, so refusing it costs the task nothing a retry cannot route around: it is auxiliary, exactly like a
        // refused command, and it retries carrying the refusal as secondary context. In serial mode no scope is
        // enforced, so there is nothing to ask and every path stays a wall — #86 exactly as it was.
        //
        // The narrowed decision is what every halt below REPORTS, so the text names the wall that caused it rather
        // than every target the attempt was refused. Commands ride along unchanged.
        IReadOnlyList<string> repeatedInScopePaths = wall.RepeatedPaths
            .Where(p => RefusedPathIsInScope(p, enforcedWriteScope, effectiveWorkspace))
            .ToList();

        // WEAK-4: the four sites that settle an attempt BEFORE its guardrails run need a SECOND condition. In-scope
        // is necessary but not sufficient for "this attempt can never converge": no guardrail has looked for the
        // deliverable yet, so a refusal of a path THIS ATTEMPT nonetheless produced says nothing about the
        // rejection that actually failed it — the agent reached that result by another route. Halting there would
        // end a task a retry could have finished. The guardrail-failed site keeps the unnarrowed list: there a
        // guardrail DID look, and failed, so a refused in-scope write is genuinely blocking.
        //
        // The question is asked of the attempt's own DIFF against taskBase, never of the filesystem. A segment
        // worktree is checked out AT taskBase, so "the file exists" is true of everything the repo already
        // contains — an upstream-authored stub, or the very file the task exists to edit — which masked the wall
        // for the two shapes #708 was filed about. Computed LAZILY and memoized: the scan stages the index, so it
        // must not run on an attempt where no wall is in play.
        IReadOnlySet<string>? changedThisAttempt = null;
        IReadOnlyList<string> PreGuardrailWallPaths()
        {
            if (repeatedInScopePaths.Count == 0)
            {
                return [];
            }

            changedThisAttempt ??= IsRealGitSegment(worktree)
                ? WriteScopeCheck.ChangedPaths(worktree.WorktreePath, worktree.TaskBase)
                : new HashSet<string>(StringComparer.Ordinal);

            return repeatedInScopePaths
                .Where(p => WorkspaceRelativeRefusal(p, effectiveWorkspace) is not { } relative
                            || !changedThisAttempt.Contains(relative))
                .ToList();
        }

        // #321/#325: whether a structural .claude/ wall may settle a PRE-GUARDRAIL rejection. It may NOT when this
        // attempt is using a .claude/ escape route FOR THE WALLED PATH: the agent probed, was refused, and reached
        // for the hatch, which is exactly the route the wall exists to be got past. Halting there pre-empts the
        // hatch and re-breaks #321/#325, whose regression test pins that the settings-file carve-out DENIES the
        // write rather than the wall halting it.
        //
        // Scoped to the walled path, not to "a hatch is present" (WEAK-6): a task that hatches file A while being
        // structurally walled on an UNRELATED file B has not addressed B at all, so yielding there let it burn the
        // whole budget with the wall named nowhere. A nested control key counts as addressing it — the request was
        // never applied, so it is the rejected case.
        bool hatchAddressesTheWall =
            action.NestedControlKey is not null
            || (action.HarnessWriteBatch is { } hatch
                && hatch.Paths.Any(requested => wall.StructuralPaths.Any(
                    walled => SameWorkspacePath(requested, walled, effectiveWorkspace))));
        bool structuralMaySettle = !hatchAddressesTheWall;

        // --- transient pause (issue #115): a retryable infra condition (429/503/529, overloaded,
        // rate/session/usage limit). Do NOT journal a failed attempt and do NOT consume the retry
        // budget — return the in-memory TransientPause signal so the loop backs off and re-runs the
        // SAME attempt. A human cannot fix a rate limit, so this never marks needs-human (until the
        // whole-task pause budget is exhausted, which the loop handles).
        if (!action.Succeeded && action.FailureKind == PromptFailureKind.Transient)
        {
            string reason = action.ResetHint is { Length: > 0 } hint
                ? $"{action.FailureSummary} (resets {hint})"
                : action.FailureSummary;
            return new AttemptResult(
                new TaskResult
                {
                    TaskId = task.Id,
                    Outcome = TaskOutcome.TransientPause,
                    ActionExitCode = action.ExitCode,
                    Summary = $"paused (transient): {reason}"
                },
                FeedbackPath: null,
                TransientReason: reason,
                // #515: the parsed reset hint travels BESIDE the prose, not only inside it. The reason
                // string above already embeds it for the operator; the journal wants the field.
                TransientResetHint: action.ResetHint is { Length: > 0 } ? action.ResetHint : null);
        }

        // --- runner configuration (#767 / #773): the runner's OWN configuration cannot do this work — Cursor
        // refused to launch because the team disabled Run Everything, or every shell call the session attempted
        // was refused by its approval policy. Settle needs-human on THIS attempt: no retry under the same
        // configuration can succeed and no wait helps, so the remaining budget is left unspent rather than burned.
        // After the transient check (a rate limit still pauses) and before the wall checks, whose remedy — grant
        // the path — is not this one. The runner's summary names the refusal and the remedy.
        if (!action.Succeeded && action.FailureKind == PromptFailureKind.RunnerConfiguration)
        {
            var configFeedback = new StringBuilder();
            configFeedback.Append($"# Task '{task.Id}' halted: the prompt runner's configuration cannot do this work\n\n");
            configFeedback.Append($"Task: {task.Description}\n\n");
            configFeedback.Append($"{action.FailureSummary}\n\n");
            configFeedback.Append(
                "The task was settled needs-human on this attempt instead of being retried: every retry would run " +
                "under the same runner configuration. Change what the message above names (the runner block's " +
                "approvalMode, its sandbox, a hook, or the account's policy), then resume.\n");
            configFeedback.Append(RetryPolicy.ForRunnerRefusals(action.RefusedToolCalls));
            EnforceEndOfAttemptScope(); // before the stash, so it never carries an out-of-scope write (memoised)
            if (TryStashEscalatingAttempt(task, worktree, attemptNumber, enforcedWriteScope ?? []) is { } configSalvage)
            {
                RetryPolicy.AppendSalvageSection(configFeedback, configSalvage, SalvageFraming.Escalation);
            }

            // #816/#817: wrapped like every serial halt — the wrap appends the reverted section once and names the paths.
            return WithEndOfAttemptScopeReport(() => _journaler.FailedAttempt(
                task, attemptNumber, startedAt, relativeLogDir, logDir, configFeedback.ToString(), isFinal: true,
                AttemptOutcome.ActionFailed,
                new TaskResult
                {
                    TaskId = task.Id,
                    Outcome = TaskOutcome.NeedsHuman,
                    ActionExitCode = action.ExitCode,
                    Summary = $"{action.FailureSummary}; guardrails skipped, not retried — a runner-configuration " +
                              "fault no retry can clear"
                },
                costUsd: action.CostUsd, usage: action.Usage, provenance: provenance, turns: action.Turns,
                segments: AttemptJournaler.SegmentsFor(action)));
        }

        // #815 review W4: a SECOND consecutive stall in which the session produced nothing at all. The runner or its
        // backend is not answering, which no retry of the task can change, so settle needs-human now rather than burn
        // the budget. A stall that followed some progress keeps the ordinary retry path below.
        // #800: a SECOND consecutive attempt whose context ran out (autocompact thrashing). The task as written does not
        // fit the window on this backend, and a third try under the same window is unlikely to converge: settle
        // needs-human with the operator's levers instead of spending the rest of the budget.
        if (!action.Succeeded && action.FailureKind == PromptFailureKind.ContextExhausted && priorThrashes >= 1)
        {
            PromptRunnerConfig? thrashBlock = DispatchBlockFor(task, route);
            var thrashFeedback = new StringBuilder();
            thrashFeedback.Append($"# Task '{task.Id}' halted: its context ran out twice in a row\n\n");
            thrashFeedback.Append($"Task: {task.Description}\n\n");
            thrashFeedback.Append($"{action.FailureSummary}\n\n");
            thrashFeedback.Append(
                "Two attempts in a row filled the model's context faster than Claude Code could compact it. A third try " +
                "under the same window is unlikely to converge. " + RetryPolicy.ContextLevers(thrashBlock) + "\n");
            EnforceEndOfAttemptScope(); // before the stash, so it never carries an out-of-scope write (memoised)
            if (TryStashEscalatingAttempt(task, worktree, attemptNumber, enforcedWriteScope ?? []) is { } thrashSalvage)
            {
                RetryPolicy.AppendSalvageSection(thrashFeedback, thrashSalvage, SalvageFraming.Escalation);
            }

            // #817: wrapped like every serial halt, since a #817 thrash can now be the first of the two attempts.
            return WithEndOfAttemptScopeReport(() => _journaler.FailedAttempt(
                task, attemptNumber, startedAt, relativeLogDir, logDir, thrashFeedback.ToString(), isFinal: true,
                AttemptOutcome.ActionFailed,
                new TaskResult
                {
                    TaskId = task.Id,
                    Outcome = TaskOutcome.NeedsHuman,
                    ActionExitCode = action.ExitCode,
                    Summary = $"{ActionFailureCause(action)}; not retried — the second consecutive attempt that ran out of " +
                              $"context. {RetryPolicy.ContextLevers(thrashBlock)}"
                },
                costUsd: action.CostUsd, usage: action.Usage, provenance: provenance, turns: action.Turns,
                segments: AttemptJournaler.SegmentsFor(action)) with { ContextExhausted = true });
        }

        if (!action.Succeeded
            && action.FailureKind == PromptFailureKind.Stalled
            && action.Stall is { NoProgressAtAll: true }
            && priorSilentStalls >= 1)
        {
            var silentFeedback = new StringBuilder();
            silentFeedback.Append($"# Task '{task.Id}' halted: the runner produced nothing, twice\n\n");
            silentFeedback.Append($"Task: {task.Description}\n\n");
            silentFeedback.Append($"{action.FailureSummary}\n\n");
            silentFeedback.Append(
                "Two attempts in a row went silent without producing any output at all: no reply, no reasoning, no tool " +
                "call. That is the runner or its backend, not the task. Check that the gateway or model server is up and " +
                "answering (and, for a local model, that it is loaded and not swapping), then resume.\n");
            silentFeedback.Append(RetryPolicy.ForContextManagement(action.ContextManagement));

            // #816/#817: wrapped like every serial halt, so its out-of-scope reverts are named.
            return WithEndOfAttemptScopeReport(() => _journaler.FailedAttempt(
                task, attemptNumber, startedAt, relativeLogDir, logDir, silentFeedback.ToString(), isFinal: true,
                AttemptOutcome.ActionFailed,
                new TaskResult
                {
                    TaskId = task.Id,
                    Outcome = TaskOutcome.NeedsHuman,
                    ActionExitCode = action.ExitCode,
                    Summary = $"{ActionFailureCause(action)}; not retried — the second consecutive attempt in which the " +
                              "runner produced no output at all: check the gateway or backend, then resume"
                },
                costUsd: action.CostUsd, usage: action.Usage, provenance: provenance, turns: action.Turns,
                segments: AttemptJournaler.SegmentsFor(action)) with { SilentStall = true });
        }

        if (!action.Succeeded)
        {
            // #86 (#708): a path or command refused across ≥2 attempts, on an attempt that could not finish, is a
            // wall a retry would only re-hit. Settle needs-human NOW instead of burning the rest of the budget.
            // An attempt whose action succeeded goes on to its guardrails instead, and a repeated write path
            // settles it only if they fail (see the observation comment above). Still AFTER the transient-pause
            // check, so a rate-limited attempt PAUSES and re-runs the SAME attempt rather than halting. Checked BEFORE the
            // structural wall, with a REPEATED-ONLY decision, so the feedback/summary wording stays "repeated"
            // (not "structural") even when a .claude/ read-source wall coexists this attempt.
            if (wall.HasRepeated)
            {
                return WithSerialScopeReport(() => _journaler.PermissionWall(
                    task, attemptNumber, startedAt, relativeLogDir, logDir, action,
                    new PermissionWallDecision(true, [], wall.RepeatedPaths, wall.RepeatedCommands),
                    provenance: provenance, segments: AttemptJournaler.SegmentsFor(action)));
            }

            // #104/#325: an un-converged attempt (the action itself FAILED, so NO guardrail ran) plus a
            // structural .claude/ wall halts needs-human NOW — the .claude/ deliverable cannot have landed
            // and the agent may be stuck against a wall no retry clears (the #104 fast-halt is preserved
            // via this site). This is the PURE permission-wall case #329 deliberately LEAVES as
            // `permission-denied`: no guardrail failure is being hidden (none ran), and the reported
            // `.claude/` wall IS the honest primary cause — the classic #104 first-attempt wall. (#329
            // changes only the GUARDRAIL-failed site below, where a guardrail did run and fail.)
            // Nothing repeated here (a repeat settled just above), so passing the full wall yields
            // structural-only feedback/summary wording.
            if (wall.HasStructural)
            {
                return WithSerialScopeReport(() => _journaler.PermissionWall(
                    task, attemptNumber, startedAt, relativeLogDir, logDir, action, wall,
                    provenance: provenance, segments: AttemptJournaler.SegmentsFor(action)));
            }

            // #816 → #707: the SAME out-of-scope path written on an earlier attempt too — now visible even when every
            // attempt ended in a timeout or a turn cap — is a scope gap no retry can clear (every retry is handed the
            // same scope), so halt needs-human instead of spending the rest of the budget. The repeat rule only: the
            // first-occurrence upstream-author rule judges an attempt's COMPLETE work ("nothing inside its scope"),
            // which an attempt stopped mid-way does not have. Prompt actions only, as #707.
            if (task.Action.Kind == ActionKind.Prompt
                && EnforceEndOfAttemptScope() is { Repeated.Count: > 0 } repeatedScope)
            {
                var gap = new WriteScopeGap(repeatedScope.Repeated, new Dictionary<string, string>(StringComparer.Ordinal));
                SalvageRef? gapSalvage = repeatedScope.Check.InScopePaths.Count > 0
                    ? TryStashEscalatingAttempt(task, worktree, attemptNumber, enforcedWriteScope ?? [])
                    : null;
                return _journaler.WriteScopeGapHalt(
                    task, attemptNumber, startedAt, relativeLogDir, logDir, action,
                    RetryPolicy.ForWriteScopeGapHalt(
                        task, attemptNumber, repeatedScope.Check, gap, gapSalvage, repeatedScope.PatchPath,
                        sharedWorkspace: sharedWorkspace),
                    RetryPolicy.WriteScopeGapSummary(task, gap),
                    provenance: provenance, segments: AttemptJournaler.SegmentsFor(action));
            }

            // Compose signal-specific feedback so a retry CHANGES BEHAVIOR rather than re-hitting the
            // same wall: output-cap (#114) → "write incrementally / split"; timeout (#119) / max-turns
            // (#129) → "go straight at the deliverable, don't re-explore". A genuine error keeps the
            // prompt/script failure feedback. The journal outcome distinguishes timeout / output-cap /
            // action-failed so a human (and §9 triage) sees a budget/tool issue, not a generic failure.
            //
            // #167: in worktree mode a non-final FAILED attempt has its segment reset to taskBase +
            // cleaned before the next attempt (the F2 reset below — failure-kind-agnostic), so the
            // attempt's FILE writes are reverted. The timeout / max-turns feedback must then NOT claim
            // the partial work is "preserved on disk"; it discloses the reset and instructs re-authoring.
            // Same signal #162 uses, computed here because this feedback is composed in BOTH modes
            // (unlike the state-rejection path, which only runs in worktree mode).
            // #306 retry salvage: STASH this about-to-be-rolled-back attempt's full working tree to a git
            // ref + applyable patch BEFORE the F2 reset discards it, then tell the NEXT attempt's feedback
            // where to find it. #306 supersedes #195's scope guard (which restricted salvage to
            // max-turns/output-cap): salvage now fires for EVERY non-final worktree failure kind here —
            // timeout and generic action failures included — because the agent, not the harness, decides
            // how much to reuse. No-op (null) unless ALL of: worktree mode, config opt-in, non-final, and
            // the attempt actually changed something.
            // #817: an attempt that compacted heavily for its turns is CONTEXT THRASH, whatever budget it hit. A second
            // consecutive context-pressure attempt (#817 or #800) settles needs-human here, before the rollback stash;
            // otherwise its own feedback, summary and (in the loop above) no budget raise replace the budget-blaming ones.
            // A verdict on ESTIMATED turns (a lower bound) is advisory: its text, but no budget freeze and no count/halt.
            ContextThrash? thrash = ContextThrash.Diagnose(action);
            if (thrash is { TurnsEstimated: false } && priorThrashes >= 1)
            {
                return WithEndOfAttemptScopeReport(() => SettleRepeatedContextThrash(
                    task, worktree, attemptNumber, startedAt, relativeLogDir, logDir, action, thrash,
                    DispatchBlockFor(task, route), provenance, enforcedWriteScope));
            }

            (bool fileWritesRolledBack, SalvageRef? salvageRef) =
                StashIfRollingBack(task, worktree, attemptNumber, isFinal);

            // #817 review W2: a generic error keeps its own feedback (the runner's text, refused calls) and gains the
            // thrash section; a budget or stall stop gets the thrash text INSTEAD of the one that blames the budget.
            string feedback = thrash is not null
                ? (thrash.Kind == PromptFailureKind.Error
                      ? (action.FailureFeedback ?? RetryPolicy.ForActionFailure(
                            task, attemptNumber, action.AsProcessResult(), fileWritesRolledBack, salvageRef))
                        + RetryPolicy.ForContextThrashSection(thrash, DispatchBlockFor(task, route))
                      : RetryPolicy.ForContextThrash(
                            task, attemptNumber, thrash, DispatchBlockFor(task, route), fileWritesRolledBack, salvageRef)
                        + RetryPolicy.ForInFlightCalls(action.InFlightToolCalls))
                : action.FailureKind switch
            {
                // #778: the kind-specific texts do not carry the action's own feedback, so a call the session was
                // still running when it was stopped is named here (neutrally — it was cut off, not refused).
                PromptFailureKind.OutputCap => RetryPolicy.ForOutputCapExceeded(task, attemptNumber, salvageRef, fileWritesRolledBack)
                    + RetryPolicy.ForInFlightCalls(action.InFlightToolCalls),
                PromptFailureKind.MaxTurns => RetryPolicy.ForMaxTurnsExceeded(task, attemptNumber, fileWritesRolledBack, salvageRef)
                    + RetryPolicy.ForInFlightCalls(action.InFlightToolCalls),
                PromptFailureKind.Timeout => RetryPolicy.ForTimeout(task, attemptNumber, fileWritesRolledBack, salvageRef)
                    + RetryPolicy.ForInFlightCalls(action.InFlightToolCalls),
                // #815 review B2: a stall is routed like a timeout — the rollback-aware header, the salvage section.
                PromptFailureKind.Stalled => RetryPolicy.ForStalled(task, attemptNumber, action.Stall, fileWritesRolledBack, salvageRef)
                    + RetryPolicy.ForInFlightCalls(action.InFlightToolCalls),
                // #800: targeted advice — bounded reads, no whole-file cat, a "Wasted call" is a cache hit.
                PromptFailureKind.ContextExhausted => RetryPolicy.ForContextExhausted(task, attemptNumber, fileWritesRolledBack, salvageRef)
                    + RetryPolicy.ForInFlightCalls(action.InFlightToolCalls),
                _ => action.FailureFeedback ?? RetryPolicy.ForActionFailure(task, attemptNumber, action.AsProcessResult(), fileWritesRolledBack, salvageRef)
            };

            // #811: a context-management failure (a compaction that failed) is named whatever the failure kind:
            // it explains a stall, a timeout or an error alike, and the remedy (carry less) is the same.
            if (action.FailureKind != PromptFailureKind.ContextExhausted && thrash is null)
            {
                feedback += RetryPolicy.ForContextManagement(action.ContextManagement);
            }

            // #816: its own section, after the failure-specific text (which is left as it was): what the end-of-attempt
            // check reverted, so the partial work the agent continues from is known to exclude it.
            feedback += ScopeSection();

            AttemptOutcome attemptOutcome = action.FailureKind switch
            {
                PromptFailureKind.Timeout => AttemptOutcome.Timeout,
                PromptFailureKind.OutputCap => AttemptOutcome.OutputCap,
                PromptFailureKind.MaxTurns => AttemptOutcome.MaxTurns,
                // #800: never a timeout, even when the give-up coincided with the clock: more time does not help a
                // session whose context is exhausted, so the next attempt's timeout is not extended.
                PromptFailureKind.ContextExhausted => AttemptOutcome.ActionFailed,
                _ => action.TimedOut ? AttemptOutcome.Timeout : AttemptOutcome.ActionFailed
            };

            // #810: both clocks, when the host slept during the attempt. A timeout names its awake time first, because
            // that is what the timeout measured; every other stop carries the same numbers as a trailing clause.
            // #817 review N3: under thrash the failed-compaction count is in the thrash clause, so it is not named twice.
            string cause = WithSleep(
                ActionFailureCause(thrash is not null ? action with { ContextManagement = null } : action),
                AttemptClock(sleepMark), timedOut: action.FailureKind == PromptFailureKind.Timeout);
            string summary = thrash is not null
                ? $"{cause} — {thrash.SummaryClause(DispatchBlockFor(task, route))} Guardrails skipped."
                : action.FailureKind switch
            {
                PromptFailureKind.OutputCap => $"{cause} — reduce/split the task; guardrails skipped",
                PromptFailureKind.MaxTurns => $"{cause}; turn budget auto-raised for retry; guardrails skipped",
                PromptFailureKind.Timeout => $"{cause} — likely under-sized/under-budgeted; guardrails skipped",
                PromptFailureKind.ContextExhausted =>
                    $"{cause}; guardrails skipped. If it recurs: {RetryPolicy.ContextLevers(DispatchBlockFor(task, route))}",
                // #815 review W4: nothing at all came back, which indicts the runner or its backend, not the task.
                PromptFailureKind.Stalled when action.Stall is { NoProgressAtAll: true } =>
                    $"{cause} — the runner produced no output at all, so check the gateway or backend; guardrails skipped",
                _ => $"{cause}; guardrails skipped"
            };
            if (endOfAttemptScope is { } revertedScope)
            {
                summary = AppendClause(summary, RevertedClause(revertedScope, sharedWorkspace));
            }

            return _journaler.FailedAttempt(
                task, attemptNumber, startedAt, relativeLogDir, logDir, feedback, isFinal,
                attemptOutcome,
                new TaskResult
                {
                    TaskId = task.Id,
                    Outcome = TaskOutcome.ActionFailed,
                    ActionExitCode = action.ExitCode,
                    Summary = summary
                },
                costUsd: action.CostUsd, usage: action.Usage, provenance: provenance,
                turns: action.Turns,
                // Plan 30 §3.4: the action ran (badly, or into a timeout / turn cap) and its clock is
                // real — that is precisely the cost §2 is missing. The summaries above all say
                // "guardrails skipped", so the guardrail half is honestly absent.
                segments: AttemptJournaler.SegmentsFor(action))
                with
                {
                    SilentStall = action.FailureKind == PromptFailureKind.Stalled && action.Stall is { NoProgressAtAll: true },
                    ContextExhausted = action.FailureKind == PromptFailureKind.ContextExhausted,
                    ContextThrash = thrash is { TurnsEstimated: false }
                };
        }

        // --- staging move (SSOT §3.5, issue #130): after action success, BEFORE the write-scope
        // check and BEFORE guardrails. Move the action's staged .claude/-destined files into their
        // real .claude/ paths in the EFFECTIVE workspace, then delete the staging tree. Gated on
        // action success (a failed action never reaches here). An empty-source / IO failure is a
        // guardrail-class failed attempt with actionable feedback (RetryPolicy.ForStagingFailure).
        if (stagingDir is not null && task.StagingOutputs is { Count: > 0 } stagingEntries)
        {
            StagingMoveResult moveResult = StagingMover.Move(stagingDir, effectiveWorkspace, stagingEntries);
            if (!moveResult.Succeeded)
            {
                // #708: this attempt did not converge — the staged deliverable was never produced — and a wall
                // stands that no retry clears. Halt instead, reporting the staging failure as the cause and the
                // outcome (#538/#329), and preserving exactly what the retry below would have preserved.
                // #816: in serial mode the revert runs BEFORE a halt journals, so the halt's record carries it.
                PreEnforceForSerialHalt();
                if (WallHalt(
                        task, attemptNumber, startedAt, relativeLogDir, logDir, action,
                        AttemptOutcome.StagingFailed,
                        "The staging move failed",
                        $"- {moveResult.FailureReason}",
                        $"staging move failed: {moveResult.FailureReason}",
                        wall, PreGuardrailWallPaths, consultStructural: structuralMaySettle, budgetRemained: !isFinal,
                        () => StashForHalt(task, worktree, attemptNumber),
                        provenance, AttemptJournaler.SegmentsFor(action), harnessWrite: null) is { } stagingHalt)
                {
                    return WithSerialScopeReport(() => stagingHalt);
                }

                // #816: enforce the scope BEFORE the salvage stash, so the stash never carries an out-of-scope write.
                string stagingScopeSection = ScopeSection();
                (bool fileWritesRolledBack, SalvageRef? salvageRef) =
                    StashIfRollingBack(task, worktree, attemptNumber, isFinal);
                string feedback = RetryPolicy.ForStagingFailure(
                    task, attemptNumber, moveResult.FailureReason ?? "the staging move did not complete",
                    fileWritesRolledBack, salvageRef)
                    // #708: a repeat that did NOT halt here is still named, so the retry stops reaching for it.
                    + RetryPolicy.ForRepeatedRefusalContext(wall)
                    + stagingScopeSection;
                return _journaler.FailedAttempt(
                    task, attemptNumber, startedAt, relativeLogDir, logDir, feedback, isFinal,
                    // #538: the ATTEMPT outcome is the staging failure itself. TaskOutcome stays
                    // GuardrailFailed — the task-level settlement and the retry semantics are unchanged
                    // by this issue, which is about what the durable record SAYS, not about what happens.
                    AttemptOutcome.StagingFailed,
                    new TaskResult
                    {
                        TaskId = task.Id,
                        Outcome = TaskOutcome.GuardrailFailed,
                        ActionExitCode = action.ExitCode,
                        Summary = $"staging move failed: {moveResult.FailureReason}"
                    },
                    costUsd: action.CostUsd, usage: action.Usage, provenance: provenance,
                    turns: action.Turns,
                    // The staging move runs BETWEEN the two phases, so this is another action-only pair.
                    segments: AttemptJournaler.SegmentsFor(action));
            }
        }

        // --- nested control key (issue #586, SSOT §6.2/§9) --------------------------------
        // A control key written ONE LEVEL under a top-level key —
        // `{ "<task-folder>": { "needsHarnessWrite": { … } } }` — is not a control key at all. The
        // harness reads needsHuman / needsHarnessWrite at the fragment ROOT, so nested it merges as
        // ordinary state under a key the task legitimately owns: the single-writer check passes it, the
        // escape hatch never fires, nothing is written, and NOTHING anywhere says so. The task's own
        // guardrails then fail on the CONTENT of a file the agent was never given the chance to touch —
        // the visible symptom points at the agent's work while the actual cause is that its request was
        // silently ignored (measured: 7 attempts across two runs and one run-stopping needs-human halt;
        // the same task, model and content passed in 78s once the prompt was corrected by hand).
        //
        // Placed HERE — after the needsHuman short-circuit and the action-success gate, BEFORE the
        // harness write, the write-scope check and the guardrails — for three reasons:
        //   • it must fire before the GUARDRAILS, because a guardrail failure returns long before the
        //     fragment-validation path (§6.2) ever reads the fragment. Detecting this at the merge site
        //     alone would not have caught the measured defect at all.
        //   • an explicit top-level needsHuman still wins: an agent that escalated deliberately gets its
        //     escalation, not a shape lecture.
        //   • an action that FAILED outright has a more primary cause to report; its own feedback stands.
        // It reports the SAME invalid-fragment outcome the #164 foreign-key rejection does, so an agent
        // meets one consistent story about fragment shape rather than two. Like every fragment rejection
        // it is NOT salvaged (the documented scope boundary) and it discloses the file-write rollback.
        if (action.NestedControlKey is { } nestedControlKey)
        {
            bool nestedRolledBack = WorktreeWillReset(worktree, isFinal);
            string nestedSummary =
                $"{nestedControlKey.ControlKey} was nested under '{nestedControlKey.ContainingKey}' " +
                "instead of being a top-level key — nothing was written";

            // #708: same reasoning as the staging site above — the request was never applied, so this attempt did
            // not converge, and a wall stands that no retry clears. This is the ONE halt site that preserves
            // nothing: a rejected fragment keeps the documented fragment-rejection boundary. Staying SILENT about
            // that is what misleads, so the feedback says the work was not preserved rather than simply omitting
            // a salvage section, which reads as "there was nothing worth keeping".
            // #816: in serial mode the revert runs BEFORE a halt journals, so the halt's record carries it.
            PreEnforceForSerialHalt();
            if (WallHalt(
                    task, attemptNumber, startedAt, relativeLogDir, logDir, action,
                    AttemptOutcome.InvalidFragment,
                    "The state fragment was rejected",
                    $"- {nestedSummary}",
                    nestedSummary,
                    // structuralMaySettle is false here by construction: a nested control key IS a hatch attempt.
                    wall, PreGuardrailWallPaths, consultStructural: structuralMaySettle, budgetRemained: !isFinal,
                    salvage: () => null,
                    provenance, AttemptJournaler.SegmentsFor(action), harnessWrite: null,
                    workNotPreserved: true) is { } nestedHalt)
            {
                return WithSerialScopeReport(() => nestedHalt);
            }

            return _journaler.FailedAttempt(
                task, attemptNumber, startedAt, relativeLogDir, logDir,
                RetryPolicy.ForNestedControlKey(task, attemptNumber, nestedControlKey, nestedRolledBack)
                    + RetryPolicy.ForRepeatedRefusalContext(wall)
                    // #816: this attempt never reaches the phase-1 check either.
                    + ScopeSection(),
                isFinal,
                AttemptOutcome.InvalidFragment,
                new TaskResult
                {
                    TaskId = task.Id,
                    Outcome = TaskOutcome.InvalidFragment,
                    ActionExitCode = action.ExitCode,
                    Summary = nestedSummary
                },
                costUsd: action.CostUsd, usage: action.Usage, provenance: provenance,
                turns: action.Turns,
                // Same in-between position as the staging / harness-write failures above: the action was
                // measured, no guardrail was reached.
                segments: AttemptJournaler.SegmentsFor(action));
        }

        // --- needsHarnessWrite escape hatch (issue #191, SSOT §9): after action success, BEFORE the
        // write-scope check and guardrails — the .NET harness process itself performs a write the
        // action's own subprocess could never make (a .claude/ path the Claude Code runtime refuses
        // unconditionally, broader than the new-subdirectory-only gap #101 fixed, and unaffected by
        // dangerouslyDisableSandbox). #321: this handler is now actually REACHED for a prompt that hit a
        // .claude/ refusal — the permission-wall early halt above yields to the hatch (drops .claude/
        // walls from what it observes when a needsHarnessWrite is present), so the escape-hatch write is
        // no longer pre-empted by the halt. Prospective validation (workspace-escape ALWAYS; the #321
        // permission-file carve-out ALWAYS; writeScope membership when declared) runs BEFORE the write,
        // reusing the SAME predicates the retrospective write-scope check uses below — so the two
        // enforcement points can never drift. A rejected/denied/failed write is treated as an ACTION
        // FAILURE (skip guardrails, retry with actionable feedback) — this escape hatch unblocks write
        // MECHANICS only, never verification: an in-scope write still falls through to the write-scope
        // check (which will also see the just-written file — expected, not redundant) and the task's own
        // guardrails, exactly as any other successful action does. #437: an entry may carry EITHER
        // full `content` (create/replace) OR an anchored `edits` array (modify) — the harness resolves
        // every anchor in memory and writes once, so an unresolvable anchor leaves the target
        // byte-identical and fails the attempt with feedback instead of half-applying. #445: the request
        // may name SEVERAL files (an array of entries) and the whole batch is atomic — every entry of
        // every file resolves before the first byte is written, so a task whose deliverable spans two or
        // more .claude/ files converges in ONE attempt instead of never (a rollback between attempts
        // discards the previous attempt's write, so progress could not accumulate).
        //
        // #532 gap 1: whatever happens, the DISPOSITION is journaled onto this attempt. Before this the
        // dispositions were computed here as first-class values, spent on the retry feedback below, and
        // then dropped — so a task whose harness writes were silently ignored on three consecutive
        // attempts (#531) left NOTHING in run.json saying a write had ever been requested. Diagnosing it
        // meant reading a raw action-out-fragment.json out of the log dir and then reading harness SOURCE
        // to learn where the key is looked up: archaeology, and exactly what a self-healing agent (#529)
        // cannot do cheaply. `harnessWriteRecord` is threaded into EVERY journaler call from here to the
        // end of this method — the failure right below, and equally the write-scope / guardrail / settle
        // paths downstream, because a write that LANDED must not be erased by a later failure.
        HarnessWriteRecord? harnessWriteRecord = null;
        if (action.HarnessWriteBatch is { } harnessWriteBatch)
        {
            HarnessWriteOutcome writeOutcome = HarnessWrite.ValidateAndApply(
                harnessWriteBatch, effectiveWorkspace, task.WriteScope);

            // One producer for the wire shape, next to the flags it reads (HarnessWrite.Describe).
            harnessWriteRecord = HarnessWrite.Describe(harnessWriteBatch, writeOutcome);

            // The control key is consumed either way — it must never reach the fragment-merge check
            // as a foreign/reserved key (mirrors needsHuman being fully consumed pre-merge).
            HarnessWrite.StripFromFragment(fragmentOutPath);

            if (!writeOutcome.Succeeded)
            {
                // For a multi-entry batch this names EVERY requested path — the failure applies to all of
                // them (nothing was written), and the reason itself identifies the offending entry.
                string requestedPath = harnessWriteBatch.PathForDisplay;
                string rejectionSummary = writeOutcome switch
                {
                    { IsPolicyDenied: true } => $"needsHarnessWrite denied: {writeOutcome.FailureReason}",
                    { IsNotApplied: true } => $"needsHarnessWrite not applied: {writeOutcome.FailureReason}",
                    { WasRejected: true } => $"needsHarnessWrite rejected: {writeOutcome.FailureReason}",
                    _ => $"needsHarnessWrite failed: {writeOutcome.FailureReason}"
                };

                // #708: the third pre-guardrail rejection site. Nothing was written and no guardrail ran, so this
                // attempt did not converge — and a wall stands that no retry clears. The rejection stays the
                // reported cause; the wall is why there is no further attempt. Preserves what the retry would have.
                // #816: in serial mode the revert runs BEFORE a halt journals, so the halt's record carries it.
                PreEnforceForSerialHalt();
                if (WallHalt(
                        task, attemptNumber, startedAt, relativeLogDir, logDir, action,
                        AttemptOutcome.HarnessWriteRejected,
                        "The harness write was refused",
                        $"- `{requestedPath}` — {writeOutcome.FailureReason}",
                        rejectionSummary,
                        // The batch was REJECTED, which is the other half of the yield rule: the rejection is the
                        // reported cause, and the hatch was the route the agent was taking past the wall.
                        wall, PreGuardrailWallPaths, consultStructural: false, budgetRemained: !isFinal,
                        () => StashForHalt(task, worktree, attemptNumber),
                        provenance, AttemptJournaler.SegmentsFor(action), harnessWriteRecord) is { } hatchHalt)
                {
                    return WithSerialScopeReport(() => hatchHalt);
                }

                // #816: enforce the scope BEFORE the salvage stash, so the stash never carries an out-of-scope write.
                string hatchScopeSection = ScopeSection();
                (bool fileWritesRolledBack, SalvageRef? salvageRef) =
                    StashIfRollingBack(task, worktree, attemptNumber, isFinal);
                // #321: a permission-file DENIAL (a .claude/settings*.json) gets its own actionable
                // feedback ("a human must author it") distinct from the generic out-of-scope rejection.
                // #437: a NOT-APPLIED request (bad/ambiguous anchor, wrong mode for the target, an
                // unusable payload) is neither — it is fixable by re-emitting, so its feedback restates
                // the accepted schema. Ordered most-specific first; IsNotApplied/IsPolicyDenied both
                // imply WasRejected, so the generic scope arm must come last.
                string feedback = writeOutcome switch
                {
                    { IsPolicyDenied: true } => RetryPolicy.ForHarnessWriteDenied(task, attemptNumber, requestedPath, writeOutcome.FailureReason!, fileWritesRolledBack, salvageRef),
                    { IsNotApplied: true } => RetryPolicy.ForHarnessWriteNotApplied(task, attemptNumber, requestedPath, writeOutcome.FailureReason!, fileWritesRolledBack, salvageRef),
                    { WasRejected: true } => RetryPolicy.ForHarnessWriteOutOfScope(task, attemptNumber, requestedPath, writeOutcome.FailureReason!, fileWritesRolledBack, salvageRef),
                    _ => RetryPolicy.ForHarnessWriteFailed(task, attemptNumber, requestedPath, writeOutcome.FailureReason!, fileWritesRolledBack, salvageRef)
                };
                // #708: a repeat that did NOT halt here is still named, so the retry stops reaching for it.
                feedback += RetryPolicy.ForRepeatedRefusalContext(wall) + hatchScopeSection;
                return _journaler.FailedAttempt(
                    task, attemptNumber, startedAt, relativeLogDir, logDir, feedback, isFinal,
                    // #538: a refused harness write is not a guardrail failure — none ran. TaskOutcome
                    // and the retry semantics are unchanged; only the record stops misnaming the cause.
                    AttemptOutcome.HarnessWriteRejected,
                    new TaskResult
                    {
                        TaskId = task.Id,
                        Outcome = TaskOutcome.GuardrailFailed,
                        ActionExitCode = action.ExitCode,
                        Summary = rejectionSummary
                    },
                    costUsd: action.CostUsd, usage: action.Usage, provenance: provenance,
                    turns: action.Turns,
                    // Same in-between position as the staging failure above: action measured, no
                    // guardrail reached.
                    segments: AttemptJournaler.SegmentsFor(action),
                    // #532 gap 1: the reported defect's own path — the request, its disposition and the
                    // reason the agent was given, all durable now instead of feedback-only.
                    harnessWrite: harnessWriteRecord);
            }
        }

        // --- write-scope check (plan 08 §2/§3.4): after action (and staging move / needsHarnessWrite),
        // before guardrails. Runs whenever the worktree carries a real git repo path (non-empty
        // TaskBase); skipped for FakeWorktreeProvider segments. #389: it runs for a NULL scope too
        // (fail-closed) — writeScope is REQUIRED (GR2041), so a validated plan never reaches here with
        // null, but if one did, a null scope coalesces to [] (writes nothing) and any write is caught.
        // #706: gated on the SAME per-attempt resolution the composed prompt rendered (non-null exactly when
        // this is a real git segment). The stagingOutputs 'to' destinations are IMPLICITLY in-scope
        // (SSOT §3.4/§3.5): the check sees the post-move surface, so the real .claude/ paths the move produced
        // must be authorized without the task also listing them in writeScope.
        // #708 N9: the check's verdict is kept past its own block so the guardrail-failed halt below can tell an
        // attempt that did IN-SCOPE work — whose orphaned tree is worth preserving (#554) — from one that did none,
        // whose snapshot would be the line-ending churn #705 measured rather than work.
        WriteScopeCheckResult? attemptScopeCheck = null;
        // #816: the base is the segment's taskBase in worktree mode, or the serial-mode snapshot taken as this attempt
        // started (ScopeDiffBase) — so serial mode is now checked too, against exactly what THIS attempt changed.
        if (enforcedWriteScope is { } enforcedScope && scopeBase is { } phaseOneBase)
        {
            WriteScopeCheckResult scopeCheck = WriteScopeCheck.Check(phaseOneBase, enforcedScope, cancellationToken);
            attemptScopeCheck = scopeCheck;
            scopeNotes.AddNestedReposSkipped(scopeCheck.SkippedNestedRepos);

            if (!scopeCheck.Passed)
            {
                // #705: KEEP the out-of-scope bytes before the revert below destroys them.
                string? outOfScopePatchPath = AttemptArtifacts.WriteOutOfScopePatch(
                    logDir,
                    WriteScopeCheck.CaptureOffendingPatch(phaseOneBase, scopeCheck.OffendingPaths));

                // Scoped revert: restore only the out-of-scope paths to their pre-attempt state. The WS_2 git-error
                // sentinel still FAILS the attempt (fail-closed) but is not a path, so it is never handed to git.
                // #816 review NIT 9: a revert that fails no longer escapes as an uncaught fault that aborts the run;
                // the attempt fails as the violation it is, and the failure is reported loudly (WEAK 6).
                if (scopeCheck.OffendingPaths.FirstOrDefault(o => o.Status == '?') is { } gitError)
                {
                    scopeNotes.NotChecked = $"the write-scope check hit a git error: {gitError.Path}";
                }

                try
                {
                    WriteScopeCheck.ScopedRevert(
                        phaseOneBase, scopeCheck.OffendingPaths.Where(o => o.IsStageable).ToList(),
                        removedLinks: scopeNotes.RemovedLinks);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    scopeNotes.NotChecked = $"reverting the out-of-scope path(s) failed, so they are still on disk ({ex.Message})";
                }

                // --- #707: a write-scope gap the PLAN caused halts needs-human instead of retrying -------------
                // Plan 40's task 20 wrote the same out-of-scope file on attempts 1 and 2 and was retried to
                // exhaustion: four attempts, two overwatch diagnoses and a best-guess for a one-line task.json fix.
                // Every retry is handed the same scope, so a retry cannot clear a gap in it. Two deterministic
                // rules, both read off facts the harness already holds (WriteScopeGapOf):
                //   • the SAME path written out of scope on an earlier attempt too (the #86 repeat rule's analogue);
                //   • on any attempt, every offending path last committed by an upstream task, with no in-scope
                //     change at all — the plan-40 shape, caught before a second attempt is spent.
                // Prompt actions only: a script cannot self-correct, and its reproduction is #264's domain, whose
                // byte-identical-output guard is deliberate. Kept apart from the #86 permission-wall halt above.
                // Recorded for EVERY violation, so a later attempt can recognise a repeat.
                IReadOnlyList<string> repeatedOutOfScope =
                    RecordOutOfScopeWrites(scopeCheck.OffendingPaths, pathsWrittenOutOfScope);
                // #708: when a write inside the scope was ALSO refused on two or more attempts, #707's halt keeps its
                // own diagnosis — the plan's gap is what a human must fix — and names the refusal beside it, because
                // widening the scope alone would not clear it.
                // Evaluated here rather than lazily: the write-scope check above has already staged the index, so
                // the changed-path scan behind this is a repeat of work already done, and #707's halt needs the
                // answer to decide whether to name the refusal beside its own diagnosis.
                IReadOnlyList<string> gapWallPaths = PreGuardrailWallPaths();
                PermissionWallDecision? gapWall = gapWallPaths.Count > 0
                    ? new PermissionWallDecision(true, [], gapWallPaths, wall.RepeatedCommands)
                    : null;
                if (task.Action.Kind == ActionKind.Prompt
                    && WriteScopeGapOf(task, worktree, scopeCheck, repeatedOutOfScope) is { } scopeGap)
                {
                    // A halt resets nothing: the loop returns before the F2 reset, so the tree is orphaned exactly
                    // as on an agent's own needsHuman, and its in-scope work is preserved the same way (#554) —
                    // behind the SAME in-scope gate as the retry stash below (#705). With no in-scope change the
                    // revert took everything the agent wrote, and a snapshot could hold only index churn that the
                    // resumed attempt would then be told was work "left behind".
                    SalvageRef? gapSalvage = scopeCheck.InScopePaths.Count > 0
                        ? TryStashEscalatingAttempt(task, worktree, attemptNumber, enforcedScope)
                        : null;
                    return _journaler.WriteScopeGapHalt(
                        task, attemptNumber, startedAt, relativeLogDir, logDir, action,
                        RetryPolicy.ForWriteScopeGapHalt(
                            task, attemptNumber, scopeCheck, scopeGap, gapSalvage, outOfScopePatchPath, gapWall,
                            sharedWorkspace),
                        RetryPolicy.WriteScopeGapSummary(task, scopeGap, gapWall),
                        provenance: provenance, segments: AttemptJournaler.SegmentsFor(action),
                        harnessWrite: harnessWriteRecord);
                }

                string offendingList = string.Join(", ", scopeCheck.OffendingPaths.Select(o => o.Path));

                // #708: the last pre-guardrail rejection site, reached only when #707 found no plan-caused gap. The
                // attempt still did not converge, and a wall stands that no retry clears. The violation stays the
                // reported cause. Its in-scope work is preserved on the same #705 condition the retry path uses
                // below, and it carries #705's OWN disclosures — the out-of-scope paths were reverted and a copy
                // was kept, which the retry path this halt replaces already told the reader.
                if (WallHalt(
                        task, attemptNumber, startedAt, relativeLogDir, logDir, action,
                        AttemptOutcome.WriteScopeViolation,
                        "A write-scope violation",
                        string.Join("\n", scopeCheck.OffendingPaths.Select(o => $"- `{o.Path}`")),
                        $"write-scope violation: {offendingList}",
                        wall, PreGuardrailWallPaths, consultStructural: structuralMaySettle, budgetRemained: !isFinal,
                        () => scopeCheck.InScopePaths.Count > 0
                            ? TryStashEscalatingAttempt(task, worktree, attemptNumber, enforcedScope)
                            : null,
                        provenance, AttemptJournaler.SegmentsFor(action), harnessWriteRecord,
                        outOfScopePatchPath: outOfScopePatchPath) is { } scopeWallHalt)
                {
                    return scopeWallHalt;
                }

                // #306: STASH the (now out-of-scope-reverted) attempt so the retry can recover the good
                // IN-SCOPE work instead of re-authoring — and so the feedback stops falsely claiming the
                // in-scope changes "are preserved" when the F2 reset is about to discard them too.
                // #705: ONLY when the check saw an in-scope change. With none, the revert already took every
                // change the agent made, so there is nothing in scope to stash. A snapshot here would not be
                // empty anyway — its fresh index re-reads line endings and file modes the segment's own index
                // does not — and plan 40's retry was told that churn was its "SAVED" work.
                (bool fileWritesRolledBack, SalvageRef? salvageRef) = scopeCheck.InScopePaths.Count > 0
                    ? StashIfRollingBack(task, worktree, attemptNumber, isFinal)
                    : (WorktreeWillReset(worktree, isFinal), null);

                string feedback = RetryPolicy.ForWriteScopeViolation(
                    task, attemptNumber, scopeCheck, fileWritesRolledBack, salvageRef, outOfScopePatchPath, sharedWorkspace)
                    // #708: a repeat that did NOT halt here is still named, so the retry stops reaching for it.
                    + RetryPolicy.ForRepeatedRefusalContext(wall);
                AttemptResult scopeFailure = _journaler.FailedAttempt(
                    task, attemptNumber, startedAt, relativeLogDir, logDir, feedback, isFinal,
                    // #538: the write-scope check runs BEFORE the task's guardrails, so none had run when
                    // this failed. TaskOutcome and the retry semantics are unchanged.
                    AttemptOutcome.WriteScopeViolation,
                    new TaskResult
                    {
                        TaskId = task.Id,
                        Outcome = TaskOutcome.GuardrailFailed,
                        ActionExitCode = action.ExitCode,
                        Summary = $"write-scope violation: {offendingList}"
                    },
                    costUsd: action.CostUsd, usage: action.Usage, provenance: provenance,
                    turns: action.Turns,
                    // The write-scope check runs BEFORE the task's own guardrails, so this is the last
                    // of the four action-only pairs.
                    segments: AttemptJournaler.SegmentsFor(action),
                    // #532 gap 1: DOWNSTREAM of an applied harness write — a later failure must not
                    // erase that the write landed.
                    harnessWrite: harnessWriteRecord);

                // #264: attach the reproduction signals so a DETERMINISTIC script that re-writes the same
                // out-of-scope paths every attempt short-circuits to needs-human instead of burning the
                // whole budget (the observed `10-gitignore` write-scope case). A write-scope violation
                // means the action wrote out-of-scope files — never a no-op — so #174 never applies here;
                // #264 (script + byte-identical action output) is the sibling that fires. The failure
                // fingerprint is the stable set of offending paths + git statuses; the action-output
                // fingerprint is the script's own stdout/stderr. Only ever compared against another
                // write-scope violation's fingerprint (write-scope runs BEFORE guardrails and returns
                // here on violation), so a re-run that instead fails a guardrail simply won't match.
                return scopeFailure with
                {
                    ActionWasNoOp = false,
                    GuardrailFailureFingerprint = FingerprintWriteScopeViolation(scopeCheck.OffendingPaths),
                    ActionOutputFingerprint = FingerprintActionOutput(action)
                };
            }
        }

        // --- guardrails -----------------------------------------------------------------
        IReadOnlyDictionary<string, string> guardrailEnv = BuildGuardrailEnvironment(env, logDir, fragmentOutPath);
        // The SAME `route` local the action path was handed above (#201 / DoR §6.5 rule 2): a prompt
        // JUDGE is graded at the rung the actor actually ran at, and it reads that rung off the one
        // resolution this attempt made rather than resolving a second time.
        MarkInFlight(task.Id, attemptNumber, InFlightPhase.Guardrails);
        GuardrailRunResult guardrails = await _guardrailRunner.RunAsync(
            task, workspace, guardrailEnv, snapshotPath, logDir, route, cancellationToken, worktreeRootForHook,
            afterCheck: check => ReportOutsideWrites(task, attemptNumber, outside, check)).ConfigureAwait(false);
        // #798: the guardrails have returned; everything from here is journaling, merging or queueing for
        // integration. Only a real git segment has a window worth naming: worktree mode defers the success record
        // to the Scheduler's settle (which clears this). In serial mode the record follows immediately, so the
        // extra write would describe a state no reader could catch.
        if (IsRealGitSegment(worktree))
        {
            MarkInFlight(task.Id, attemptNumber, InFlightPhase.Settling);
        }

        // --- §12.4 / D32: fold the VERIFIER route onto this attempt's provenance ---------
        // A judge resolves DURING the guardrail pass, so it cannot be part of the launch-time provenance
        // built above; it is folded onto that SAME object the moment the pass returns, before any journal
        // call below reads it. The local is REASSIGNED because records are immutable — a `with` whose
        // result is discarded changes nothing.
        //
        // Onto the PROVENANCE specifically, and that is mechanical rather than cosmetic: AttemptProvenance
        // is the one member that already rides PendingAttempt, so a value folded here reaches BOTH record
        // construction paths with no further edit — the serial AttemptJournaler AND
        // Scheduler.RecordSucceededSettle (`Provenance = pending.Provenance`), the DEFAULT worktree mode.
        // A datum hung on the attempt record itself lands in serial mode and silently vanishes in the mode
        // almost every run actually uses.
        //
        // ABSENT, never null: a script attempt and a task whose guardrails are all deterministic resolve no
        // judge at all (§6.5 Invariant 7 — no model ran, so there is no verifier to name), so the whole fold
        // is skipped for them. A judge object built out of nulls is worse than no object — it reads as "a
        // judge resolved and every field was empty".
        if (guardrails.Judge is { } judge)
        {
            // A SCRIPT action in SERIAL mode builds NO launch-time provenance (no model to record, no
            // segment) and can still be graded by a prompt judge. Construct the judge-only object for it —
            // the same shape RevalidateAsync uses — rather than dropping a datum that genuinely resolved,
            // which is precisely how #475's `usage` became a member nothing ever populated.
            provenance = provenance is null
                ? JudgeOnlyProvenance(judge)
                : provenance with { Judge = judge };

            // Re-mirror it (SSOT §8: ONE provenance object recorded in TWO places). Not tidiness: on the
            // guardrail-FAILED path this artifact is the ONLY surface that records the judge at all,
            // because AttemptJournaler.FailedAttempt takes no provenance parameter. An attempt a model
            // graded RED must still say WHICH model graded it.
            AttemptArtifacts.WriteProvenance(logDir, provenance);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            // Plan 30 §3.4: the LATER mid-attempt cancel — downstream of the guardrail pass, so unlike
            // its sibling above it carries BOTH halves. Same method, a different answer, decided here.
            return _journaler.Cancelled(
                task, attemptNumber, startedAt, relativeLogDir, action.AsProcessResult(),
                action.CostUsd, action.Usage, provenance: provenance, turns: action.Turns,
                segments: AttemptJournaler.SegmentsFor(action, guardrails),
                harnessWrite: harnessWriteRecord);
        }

        if (guardrails.AnyFailed)
        {
            IReadOnlyList<GuardrailResult> failed = guardrails.Results.Where(g => !g.Passed).ToList();
            IReadOnlyList<FailedGuardrail> failedList = failed
                .Select(g => new FailedGuardrail { Name = g.Name, Reason = g.Reason ?? "guardrail failed" })
                .ToList();
            string failedNames = string.Join(", ", failed.Select(g => g.Name));
            string primaryBody = string.Join("\n", failedList.Select(g => $"- **{g.Name}** — {g.Reason}"));

            // #708: a COMMAND refused across ≥2 attempts does not settle an attempt whose action succeeded; the
            // guardrails just did. It rides along as SECONDARY context in the summary and the feedback, so a human
            // sees it and the next attempt stops reaching for a call that will be refused again. (A repeated WRITE
            // PATH halts below instead.) Both are empty when nothing repeated.
            string repeatedRefusalSummary = wall.HasRepeated
                ? $"; secondary context: {RetryPolicy.RepeatedRefusals(wall)}"
                : string.Empty;
            string repeatedRefusalFeedback = RetryPolicy.ForRepeatedRefusalContext(wall);

            // #325/#329: the guardrails failed AND a structural .claude/ wall is present. #326 halts this
            // needs-human on ONE attempt (bounded 1-attempt cost — the #104 fast-halt: a .claude/ wall no
            // retry clears means an unrecoverable .claude/ deliverable never lands, so the remaining budget
            // is never burned). PRESERVE that halt DECISION exactly — but #326 REPORTED the halt as
            // `permission-denied` with an EMPTY failedGuardrails[], hiding that a guardrail genuinely ran
            // and failed and misdirecting triage (#329: the human reasonably assumes the #325 fix didn't
            // ship). Report the TRUE primary cause instead: outcome `guardrail-failed` with
            // failedGuardrails[] populated, the .claude/ wall disclosed as SECONDARY context (it explains
            // the staging/recovery detour and, when the failure is a MISSING .claude/ deliverable, is the
            // likely reason). wall.StructuralPaths carries the structural wall; any repeated refusal is appended as
            // its own context (#708).
            if (wall.HasStructural)
            {
                string wallPaths = string.Join(", ", wall.StructuralPaths);
                string summary =
                    $"guardrail(s) failed: {failedNames} — needs human; a .claude/ write was blocked this " +
                    $"attempt ({wallPaths}), which may be why (see feedback){repeatedRefusalSummary}";
                string wallFeedback = RetryPolicy.ForStructuralWallHalt(
                    task, "A guardrail failed", primaryBody, wall.StructuralPaths) + repeatedRefusalFeedback;
                // #339 N1: mirror the canonical guardrail-failed sibling below — a guardrail that TIMED OUT
                // must record `timeout`, not `guardrail-failed`, even when a .claude/ wall coincided this
                // attempt. Hard-coding GuardrailFailed dropped the timeout/guardrail-failed distinction the
                // sibling keeps.
                // #339 N2 (intended, documented — do NOT re-file): reporting this recovered-wall-then-
                // guardrail-failed halt as guardrail-failed/timeout (rather than #326's permission-denied)
                // means the overwatcher's PERMISSION-WALL diagnose-consult (the sole PermissionDenied
                // consumer, ~line 263) no longer fires for this case. That is correct: this is a genuine
                // guardrail failure whose wall was RECOVERED (a detour), not a wall failure — the consult is
                // scoped to real wall halts. The wall is already disclosed as secondary context in the
                // summary and the feedback, so no diagnosis is lost.
                // Plan 30 §3.4: BOTH halves. The method itself receives only the ActionRun, but the
                // guardrails ran and failed right here — that is what this halt reports — so the
                // GuardrailRunResult in scope supplies the second half rather than leaving it null.
                return _journaler.StructuralWallHalt(
                    task, attemptNumber, startedAt, relativeLogDir, logDir, action,
                    guardrails.TimedOut ? AttemptOutcome.Timeout : AttemptOutcome.GuardrailFailed,
                    summary, wallFeedback, guardrails.Results, failedList, wall, provenance: provenance,
                    segments: AttemptJournaler.SegmentsFor(action, guardrails),
                    harnessWrite: harnessWriteRecord);
            }

            // #708: the guardrails failed AND a WRITE PATH INSIDE this task's enforced scope was refused on this
            // attempt and an earlier one. Halt needs-human on this attempt, exactly where the structural wall above
            // halts. Nothing grants the write between attempts, so a retry would be refused it again and fail the
            // same guardrail: the budget #86 protects. Neither a repeated COMMAND nor a repeated path OUTSIDE the
            // scope halts here — both are auxiliary routes (plan 40's refused self-check), and they retry below
            // carrying their secondary context. Reported like the #329 halt above, through the same record: the
            // guardrail failure that ran leads, as guardrail-failed or timeout with failedGuardrails[] populated,
            // and the wall follows in #86's path wording.
            if (repeatedInScopePaths.Count > 0)
            {
                // #708 N9: a halt resets nothing — the loop returns before the F2 reset, so the tree is ORPHANED
                // exactly as on an agent's own needsHuman, and its in-scope work is preserved the same way (#554).
                // Gated on the write-scope check having seen an in-scope change, because a snapshot of a tree with
                // none is the line-ending churn #705 measured, not work worth offering anyone.
                Func<SalvageRef?> wallSalvage = () => attemptScopeCheck is { InScopePaths.Count: > 0 }
                    ? TryStashEscalatingAttempt(task, worktree, attemptNumber, enforcedWriteScope ?? [])
                    : null;
                // The structural branch of WallHalt is unreachable here: a structural wall already returned above.
                return WallHalt(
                    task, attemptNumber, startedAt, relativeLogDir, logDir, action,
                    guardrails.TimedOut ? AttemptOutcome.Timeout : AttemptOutcome.GuardrailFailed,
                    "A guardrail failed", primaryBody,
                    $"guardrail(s) failed: {failedNames}",
                    // The structural case already returned above this site, so it is never consulted here. This
                    // site keeps the UNNARROWED list: a guardrail did look for the deliverable, and it failed.
                    wall, () => repeatedInScopePaths, consultStructural: false, budgetRemained: !isFinal, wallSalvage,
                    provenance, AttemptJournaler.SegmentsFor(action, guardrails), harnessWriteRecord,
                    guardrailResults: guardrails.Results, failedGuardrails: failedList)!;
            }

            // #773 (PR #775 W1): the action completed but its runner refused EVERY shell call it attempted, and now a
            // guardrail failed. The outcome-aware rule let the gates look first (its edits might have been right);
            // they did not pass, and the next attempt would run under the same approval policy, unable to build, test
            // or run git. Settle needs-human now with the runner's approval-mode remedy instead of spending retries.
            if (action.AllShellRefused)
            {
                var shellFeedback = new StringBuilder();
                shellFeedback.Append($"# Task '{task.Id}' halted: its runner could run no shell command\n\n");
                shellFeedback.Append($"Task: {task.Description}\n\n");
                shellFeedback.Append($"A guardrail failed ({failedNames}). The action's runner reported: {action.RunnerConfigurationRemedy}\n\n");
                shellFeedback.Append(
                    "The task was settled needs-human on this attempt instead of being retried: every retry would run " +
                    "under the same approval policy. Change what the message above names, then resume.\n");
                shellFeedback.Append(RetryPolicy.ForGuardrailFailures(task, attemptNumber, guardrails.Results));
                shellFeedback.Append(RetryPolicy.ForRunnerRefusals(action.RefusedToolCalls));
                if (TryStashEscalatingAttempt(task, worktree, attemptNumber, enforcedWriteScope ?? []) is { } shellSalvage)
                {
                    RetryPolicy.AppendSalvageSection(shellFeedback, shellSalvage, SalvageFraming.Escalation);
                }

                return _journaler.FailedAttempt(
                    task, attemptNumber, startedAt, relativeLogDir, logDir, shellFeedback.ToString(), isFinal: true,
                    guardrails.TimedOut ? AttemptOutcome.Timeout : AttemptOutcome.GuardrailFailed,
                    new TaskResult
                    {
                        TaskId = task.Id,
                        Outcome = TaskOutcome.NeedsHuman,
                        ActionExitCode = action.ExitCode,
                        Guardrails = guardrails.Results,
                        Summary = $"guardrail(s) failed: {failedNames}; not retried — the action's runner reported: " +
                                  $"{action.RunnerConfigurationRemedy}"
                    },
                    failedList,
                    costUsd: action.CostUsd, usage: action.Usage, provenance: provenance, turns: action.Turns,
                    segments: AttemptJournaler.SegmentsFor(action, guardrails),
                    harnessWrite: harnessWriteRecord);
            }

            // #306: STASH the guardrail-failed attempt (superseding #195's exclusion of the guardrail
            // path) so the retry gets the artifact back + per-guardrail verdicts, not just a summary. The
            // clean reset is still the default base; the agent chooses how much to reuse.
            //
            // #306 review WEAK-1: EXCEPT when a protected-artifact (tests-untouched-class) guardrail
            // failed — the attempt gamed a check by editing a protected upstream file, so its work must be
            // genuinely UNRECOVERABLE via salvage (not merely un-advertised): suppress the stash AT
            // CREATION so no ref/patch carrying the gamed edit is ever written. This is defense-in-depth;
            // the deterministic per-attempt re-check on the FINAL state is the real backstop that keeps a
            // re-introduced gamed edit from ever reaching green (GuardrailArchetypes remarks). Under
            // failFast a cheaper guardrail may fail first so the protected check never runs — then the
            // stash IS created, and the re-check remains the guarantee if the edit is later re-introduced.
            bool fileWritesRolledBack = WorktreeWillReset(worktree, isFinal);
            bool protectedArtifactGamed = failed.Any(r => GuardrailArchetypes.IsProtectedArtifactCheck(r.Name));
            SalvageRef? salvageRef = fileWritesRolledBack && !protectedArtifactGamed
                ? TryStashFailedAttempt(task, worktree, attemptNumber)
                : null;
            string feedback = RetryPolicy.ForGuardrailFailures(
                task, attemptNumber, guardrails.Results, fileWritesRolledBack, salvageRef) + repeatedRefusalFeedback
                // #773: the tool calls the runner refused this attempt, each with its reason, whether or not they
                // repeated — a refusal the retry never hears about is one it walks into again.
                + RetryPolicy.ForRunnerRefusals(action.RefusedToolCalls);
            AttemptResult failedResult = _journaler.FailedAttempt(
                task, attemptNumber, startedAt, relativeLogDir, logDir, feedback, isFinal,
                guardrails.TimedOut ? AttemptOutcome.Timeout : AttemptOutcome.GuardrailFailed,
                new TaskResult
                {
                    TaskId = task.Id,
                    Outcome = TaskOutcome.GuardrailFailed,
                    ActionExitCode = action.ExitCode,
                    Guardrails = guardrails.Results,
                    Summary = $"guardrail(s) failed: {failedNames}{repeatedRefusalSummary}"
                },
                failedList,
                // Plan 30 §2: the guardrail-failed path is the one the survivorship finding is ABOUT —
                // ten of plan 27's twenty-three attempts settled here carrying nothing attributable.
                costUsd: action.CostUsd, usage: action.Usage, provenance: provenance,
                turns: action.Turns,
                // §3.4, and the same sentence one column over: an attempt that burned twenty minutes
                // before going red is the cost a per-model comparison cannot see today. Both phases ran
                // here, so both are recorded.
                segments: AttemptJournaler.SegmentsFor(action, guardrails),
                harnessWrite: harnessWriteRecord);

            // #174 / #182: attach the no-op + failure-fingerprint signals so the attempt loop can detect
            // a provable deadlock — an action that changed NOTHING this attempt and a guardrail failure
            // byte-identical to the previous attempt's. Two such attempts in a row cannot converge, so
            // the loop escalates to needs-human immediately rather than burning the rest of the budget.
            // The action-output fingerprint (stdout+stderr) is the serial-mode evidence the action
            // behaved identically across the two attempts — required by the serial gate, ignored by the
            // worktree gate (which proves "no change" via the taskBase file diff instead).
            return failedResult with
            {
                ActionWasNoOp = ActionMadeNoChanges(action, fragmentOutPath, worktree),
                GuardrailFailureFingerprint = FingerprintFailures(failed),
                ActionOutputFingerprint = FingerprintActionOutput(action)
            };
        }

        // --- phase-2 scope-clean (SSOT §3.4, issue #280): the guardrails PASSED. A passing guardrail
        // may legitimately run `npm ci` / a build as a side effect, leaving out-of-scope artifacts in
        // the segment AFTER the phase-1 action check already ran. Re-compute and STRIP them (reusing the
        // same Check + ScopedRevert) so the segment commit carries exactly the in-scope diff. Unlike the
        // phase-1 action check this NEVER fails the attempt — a verifier's side effects are expected; we
        // clean, we don't punish. The reconstructable dep/build set is invisible to Check's staging
        // (SegmentStaging §5.3(D)), so it is never stripped here — those dirs stay on disk (warm-cache
        // #255) and the SegmentStaging exclusion at the Integrate site keeps them out of the commit.
        // Guarded exactly like the phase-1 check: only for a declared writeScope on a real git segment.
        if (task.WriteScope is { } postGuardrailScope && IsRealGitSegment(worktree))
        {
            IReadOnlyList<string> scopeGlobs = WithImplicitStagingScope(postGuardrailScope, task.StagingOutputs);
            try
            {
                IReadOnlyList<WriteScopeOffense> stripped = WriteScopeCheck.StripOutOfScope(
                    worktree.WorktreePath, worktree.TaskBase, scopeGlobs, scopeNotes.RemovedLinks);
                if (stripped.Count > 0)
                {
                    AttemptArtifacts.WriteScopeCleanNote(logDir, stripped);
                    _observer.OutOfScopeStripped(task, stripped);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                // #816 final review: a strip that could not finish — typically a path refused because its directory is
                // now a link out of the segment — must not abort the run as an infrastructure fault. The attempt keeps
                // its verdict; the failure is reported loudly (console, write-scope-check.log, the attempt summary) by
                // RunAttemptAsync, off this note.
                scopeNotes.NotChecked = $"the post-guardrail scope-clean could not strip every out-of-scope path ({ex.Message})";
            }
        }

        // --- merge fragment or defer to Scheduler (worktree mode) -----------------------
        // Worktree mode: the segment is a real directory. Validate the fragment but defer the
        // actual merge + git commit to the Scheduler's B1 settle under the integration lock.
        // Serial mode (empty or non-existent WorktreePath): merge immediately as before.
        if (!string.IsNullOrEmpty(worktree.WorktreePath) && Directory.Exists(worktree.WorktreePath))
        {
            return _journaler.ValidateFragmentForSettle(
                task, attemptNumber, startedAt, relativeLogDir, logDir, fragmentOutPath, action, guardrails,
                isFinal, provenance, harnessWriteRecord);
        }

        return _journaler.CompleteSucceededOrInvalidFragment(
            task, attemptNumber, startedAt, relativeLogDir, logDir, fragmentOutPath, action, guardrails,
            isFinal, provenance, harnessWriteRecord);
    }

    /// <summary>
    /// True when the segment WILL be reset to <c>taskBase</c> + cleaned before the next attempt — i.e.
    /// this is a real git segment (worktree mode) AND not the final attempt. This is the single
    /// failure-kind-agnostic signal that the attempt's FILE writes are about to be reverted: it gates
    /// the F2 retry reset (below) and, identically, the <c>fileWritesRolledBack</c> disclosure threaded
    /// into the timeout / max-turns retry feedback (issue #167) — so the feedback's claim and the
    /// actual reset can never disagree. Serial mode and the final attempt return false (no reset).
    /// </summary>
    internal static bool WorktreeWillReset(WorktreeHandle worktree, bool isFinal) =>
        !isFinal && IsRealGitSegment(worktree);

    /// <summary>
    /// (bool RolledBack, SalvageRef?) for a failed attempt about to be handed to a feedback composer
    /// (issue #306). <c>RolledBack</c> is <see cref="WorktreeWillReset"/> — the single failure-kind-agnostic
    /// signal that this non-final worktree attempt's file writes are about to be discarded by the F2 reset.
    /// When true, the attempt's work is STASHED to a salvage ref + patch (best-effort) so the retry can
    /// recover it; when false (serial mode / the final attempt), there is no reset and nothing to stash.
    /// Called at EVERY failure return site so the composed feedback's rollback/salvage disposition always
    /// matches what actually happens to the tree.
    /// </summary>
    private (bool RolledBack, SalvageRef? Salvage) StashIfRollingBack(
        TaskNode task, WorktreeHandle worktree, int attemptNumber, bool isFinal)
    {
        bool rollingBack = WorktreeWillReset(worktree, isFinal);
        return (rollingBack, rollingBack ? TryStashFailedAttempt(task, worktree, attemptNumber) : null);
    }

    /// <summary>
    /// Retry salvage (issues #195 / #306): STASH the about-to-be-rolled-back attempt's full working tree
    /// to <c>refs/guardrails/&lt;taskId&gt;/attempt-&lt;N&gt;</c> (via <see cref="GitWorktreeProvider.PreserveAttemptToRef"/>,
    /// a throwaway-index side-channel snapshot — never a real commit on the segment branch), then compute a
    /// <c>git diff --stat</c> summary and write a directly-applyable full patch into the attempt's log dir,
    /// so the NEXT attempt's feedback can offer the agent all/some/none of the work.
    /// <para>
    /// Issue #306 makes this <b>failure-kind-agnostic</b>: it fires for EVERY non-final worktree failure
    /// (guardrail-fail, action-fail, timeout, max-turns, output-cap, write-scope, …), superseding #195's
    /// scope guard that restricted preservation to <c>max-turns</c>/<c>output-cap</c>. The clean-slate reset
    /// to <c>taskBase</c> remains the DEFAULT starting point (this does NOT resurrect the work on disk); the
    /// stash is opt-in for the agent, and the per-guardrail verdicts tell it how much already passes. A
    /// guardrail-failed attempt's code may be partly wrong, but the agent — not the harness — decides how
    /// much to reuse, exactly the issue's intent.
    /// </para>
    /// Returns null (no salvage exposed) when <see cref="RunConfig.PreserveAttemptsForSalvage"/> is off, the
    /// attempt was a genuine no-op (empty diff vs <c>taskBase</c> — nothing to salvage), or any git/IO step
    /// fails — salvage is a best-effort convenience, never a reason to fail the attempt or change the F2
    /// reset that happens unconditionally regardless.
    /// </summary>
    private SalvageRef? TryStashFailedAttempt(TaskNode task, WorktreeHandle worktree, int attemptNumber) =>
        TryStash(task, worktree, attemptNumber, restrictToScope: null, dropRefWhenNothingToSalvage: false);

    /// <summary>
    /// Escalation salvage (issue #554, plan 31 §3.4): the twin of <see cref="TryStashFailedAttempt"/> for
    /// the <c>needsHuman</c> short-circuit, differing in exactly the three ways §3.4 names — and each
    /// difference is load-bearing, not incidental:
    /// <list type="number">
    ///   <item><b>The guard is <see cref="IsRealGitSegment"/>, not <see cref="WorktreeWillReset"/>.</b>
    ///     <c>StashIfRollingBack</c> asks "will this attempt be reset?", and on this path that question is
    ///     wrong: no reset follows, and on a FINAL attempt <c>WorktreeWillReset</c> is false — yet a final
    ///     escalating attempt is precisely the one whose work a human is about to build on, because there
    ///     is no next attempt to hand it to, only a person. So it preserves regardless of <c>isFinal</c>.</item>
    ///   <item><b>The staged set is filtered to the ENFORCED scope</b> — <c>writeScope</c> plus the
    ///     <c>stagingOutputs</c> destinations, <paramref name="enforcedScope"/>. The declared array alone dropped a
    ///     staging task's in-scope deliverable from the #707 halt's salvage, which runs AFTER the staging move has
    ///     put it in its <c>.claude/</c> destination. The retry path reaches its stash
    ///     only after the write-scope check and <c>ScopedRevert</c>, so its tree is already scope-clean;
    ///     this site is ~250 lines upstream of both. And the retry path's protected-artifact suppression
    ///     cannot stand in: it keys off the FAILED guardrail list, which is empty here because no
    ///     guardrail ran. The residual is identical to the retry path's post-<c>ScopedRevert</c> state —
    ///     a protected artifact INSIDE the task's own scope is still stashed, and the deterministic
    ///     per-attempt re-check on the next attempt's FINAL state remains the backstop.</item>
    ///   <item><b>An empty filtered diff leaves NO ref.</b> The retry helper writes the ref before it can
    ///     test the diff, and leaves the (harmless) empty ref behind for the settle/--fresh sweep. Here
    ///     there is no settle to sweep it — an escalating task by definition never succeeds — and an
    ///     empty ref would advertise recoverable work that does not exist, so it is deleted again. Note
    ///     the scope filter itself can CREATE this case: an attempt whose every write was out of scope
    ///     produces an empty filtered patch and is correctly offered nothing.</item>
    /// </list>
    /// </summary>
    private SalvageRef? TryStashEscalatingAttempt(
        TaskNode task, WorktreeHandle worktree, int attemptNumber, IReadOnlyList<string> enforcedScope) =>
        IsRealGitSegment(worktree)
            ? TryStash(task, worktree, attemptNumber, enforcedScope, dropRefWhenNothingToSalvage: true)
            : null;

    /// <summary>
    /// The one implementation behind <see cref="TryStashFailedAttempt"/> and
    /// <see cref="TryStashEscalatingAttempt"/>. <paramref name="restrictToScope"/> is null on the retry
    /// path, which keeps its snapshot byte-identical to pre-#554; <paramref name="dropRefWhenNothingToSalvage"/>
    /// is the ORDER difference the escalation path cannot avoid (see that method's remarks).
    /// </summary>
    private SalvageRef? TryStash(
        TaskNode task,
        WorktreeHandle worktree,
        int attemptNumber,
        IReadOnlyList<string>? restrictToScope,
        bool dropRefWhenNothingToSalvage)
    {
        if (!_plan.Config.PreserveAttemptsForSalvage)
        {
            return null;
        }

        string refName = $"refs/guardrails/{task.Id}/attempt-{attemptNumber}";
        try
        {
            GitWorktreeProvider.PreserveAttemptToRef(worktree.WorktreePath, refName, restrictToScope);
            string diffStat = GitWorktreeProvider.DiffStatAgainstBase(worktree.WorktreePath, worktree.TaskBase, refName);
            string patch = GitWorktreeProvider.DiffAgainstBase(worktree.WorktreePath, worktree.TaskBase, refName);

            // A genuine no-op attempt (nothing changed vs taskBase) has nothing to salvage — do not offer
            // a misleading "recover your work" section for an empty diff. On the retry path the (empty)
            // ref is harmless and pruned on settle/--fresh like any other; on the escalation path there is
            // no settle to prune it and an empty ref would advertise work that does not exist, so it goes.
            if (string.IsNullOrWhiteSpace(diffStat) && string.IsNullOrEmpty(patch))
            {
                if (dropRefWhenNothingToSalvage)
                {
                    GitWorktreeProvider.DeleteRef(worktree.WorktreePath, refName);
                }

                return null;
            }

            string? patchPath = AttemptArtifacts.WriteSalvagePatch(AttemptLogDir(task.Id, attemptNumber), patch);
            return new SalvageRef(refName, diffStat, attemptNumber, patchPath);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            // Best-effort: a preservation failure must NEVER fail the attempt or block the existing
            // rollback — the retry proceeds exactly as it would have before salvage existed (it just falls
            // back to the honest "rolled-back-and-lost" feedback). #306 review WEAK-2: the catch matches
            // GitWorktreeProvider's sibling fault-capture sites — a git-spawn failure (git off PATH, a bad
            // working dir, ENOMEM) surfaces as Win32Exception, not InvalidOperationException, so catching
            // only the latter would let it escape and crash the attempt, contradicting this docstring.
            return null;
        }
    }

    /// <summary>
    /// True when this attempt's action made NO change the harness can observe (issues #174 / #182): it
    /// exited 0 (a successful, no-op-style action — only the success path reaches this), wrote no
    /// state fragment, AND — in a real git segment (worktree mode) — touched no file versus
    /// <c>taskBase</c>. Such an action cannot possibly fix a guardrail failure by being re-run, so when
    /// its guardrail failure also repeats byte-for-byte the loop short-circuits to needs-human.
    /// <para>
    /// SERIAL MODE (#182): there is no <c>taskBase</c> to prove "no file writes", so the file-diff half
    /// is unavailable. A serial attempt is therefore a no-op CANDIDATE on exit-0 + no-fragment alone;
    /// the loop pairs this with the stronger serial gate — the action's stdout/stderr fingerprint must
    /// be IDENTICAL across the two attempts AND the guardrail failure byte-identical — so a task that
    /// silently writes a file (no fragment, no stdout) but whose guardrail nonetheless fails the IDENTICAL
    /// way across two such attempts is still escalated (the unchanged guardrail output proves the write,
    /// if any, was irrelevant to convergence). See the short-circuit block in <see cref="ExecuteAsync"/>.
    /// </para>
    /// <para>
    /// CONSERVATIVE by construction: returns <c>false</c> (never short-circuit) when the action wrote
    /// a fragment, or — in a real git segment — when the git diff reports file changes (the
    /// <see cref="WriteScopeCheck.HasFileChanges"/> fail-open keeps a task that DID work from being
    /// mistaken for a no-op). The serial path never loosens the byte-identical-guardrail-failure
    /// requirement that is the core "cannot converge" evidence.
    /// </para>
    /// </summary>
    private static bool ActionMadeNoChanges(ActionRun action, string fragmentOutPath, WorktreeHandle worktree)
    {
        // A failed action never reaches the guardrail stage; defensively require success anyway.
        if (!action.Succeeded)
        {
            return false;
        }

        // A written state fragment is an observable effect: the action DID something.
        if (File.Exists(fragmentOutPath))
        {
            return false;
        }

        // Serial mode / fake provider: no taskBase to diff against, so "no file writes" is unprovable.
        // The action is a no-op CANDIDATE here; the loop's serial gate (identical action stdout/stderr
        // AND identical guardrail failure across two such attempts) supplies the confidence the file
        // diff would in worktree mode (#182).
        if (!IsRealGitSegment(worktree))
        {
            return true;
        }

        return !WriteScopeCheck.HasFileChanges(worktree.WorktreePath, worktree.TaskBase);
    }

    /// <summary>
    /// A canonical, attempt-stable signature of an attempt's failed guardrails (issue #174): each
    /// failed guardrail's name, one-line reason, and full output, joined with record separators. Two
    /// attempts whose fingerprints are EQUAL produced byte-identical guardrail failures — combined
    /// with both attempts being no-ops, that proves a further attempt cannot differ. Empty/whitespace
    /// inputs never collide with a real failure (a real failure always carries at least a name).
    /// </summary>
    private static string FingerprintFailures(IReadOnlyList<GuardrailResult> failed) =>
        string.Join("", failed.Select(g => $"{g.Name}{g.Reason}{g.Output}"));

    /// <summary>
    /// A canonical signature of an attempt's ACTION output — its stdout joined to its stderr with a
    /// record separator (issue #182). In serial mode, where there is no <c>taskBase</c> to diff files
    /// against, two attempts whose action-output fingerprints are EQUAL produced byte-identical stdout
    /// and stderr — the proxy for "the action behaved identically this attempt". Combined with both
    /// attempts being serial no-op candidates (exit 0, no fragment) AND a byte-identical guardrail
    /// failure, this is the conservative serial signal that a further attempt cannot differ. A prompt
    /// action carries empty plain streams (its transcript is the stream-json file, not stdout), so its
    /// fingerprint is the empty string — for a prompt action the guardrail-failure identity remains the
    /// decisive evidence. The two streams are joined with a record separator so a stdout/stderr
    /// boundary cannot collide (stdout "ab"+stderr "c" must not equal stdout "a"+stderr "bc").
    /// </summary>
    private static string FingerprintActionOutput(ActionRun action) =>
        string.Concat(action.StandardOutput, "", action.StandardError);

    /// <summary>
    /// A canonical signature of a WRITE-SCOPE violation (issue #264): each offending path's git
    /// change-status letter + path, joined with record/unit separators and prefixed so it can never
    /// collide with a guardrail-failure fingerprint. Two attempts whose write-scope violations reproduce
    /// byte-identically — a DETERMINISTIC script re-writing the same out-of-scope paths every attempt —
    /// carry EQUAL fingerprints; combined with byte-identical action output, the loop escalates to
    /// needs-human instead of re-running the unchanged script the rest of the budget. Status + path are
    /// attempt-stable; the forensic preview is intentionally excluded (irrelevant to convergence).
    /// </summary>
    private static string FingerprintWriteScopeViolation(IReadOnlyList<WriteScopeOffense> offenses) =>
        "write-scope" + string.Join("", offenses.Select(o => $"{o.Status}{o.Path}"));

    /// <summary>
    /// Issue #816: what the end-of-attempt write-scope check did to an attempt that did not reach the phase-1 check
    /// (its action failed, timed out, hit a turn cap, was cancelled, or a pre-guardrail step rejected it).
    /// </summary>
    /// <param name="Check">The check, its offending list reduced to real paths (never the git-error sentinel).</param>
    /// <param name="PatchPath">The #705 kept copy of the offending bytes, or null when none could be written.</param>
    /// <param name="Reverted">False only when the scoped revert itself failed.</param>
    /// <param name="Repeated">Offending paths this task also wrote out of scope on an earlier attempt (#707).</param>
    private sealed record EndOfAttemptScope(
        WriteScopeCheckResult Check, string? PatchPath, bool Reverted, IReadOnlyList<string> Repeated);

    /// <summary>
    /// Issue #816: the write-scope check, #705 patch capture and scoped revert, run at the END of an attempt that
    /// never reached the phase-1 check — so out-of-scope writes are never carried into the next attempt, whether by
    /// the serial workspace (which is never reset), a worktree salvage stash, or a resume. The same
    /// <see cref="WriteScopeCheck"/> primitives as phase 1, against the same <see cref="ScopeDiffBase"/>. Unlike
    /// phase 1 it never FAILS anything by itself — the attempt has already failed for its own reason; this only
    /// cleans up after it and records the paths for #707's repeat rule. Best-effort: a git error yields null (no
    /// offense can be named from an undiffable tree) and a failed revert is reported, not thrown.
    /// </summary>
    private static EndOfAttemptScope? EnforceScopeAtAttemptEnd(
        ScopeDiffBase? scopeBase, IReadOnlyList<string>? scope, string logDir, HashSet<string> pathsWrittenOutOfScope,
        AttemptScopeAnnotation? notes = null)
    {
        if (scopeBase is null || scope is null)
        {
            return null;
        }

        // No cancellation token, deliberately: this is cleanup, and it runs on the cancel path too, where the
        // attempt's token is already cancelled. ScopeGit's timeout still bounds every call.
        WriteScopeCheckResult check = WriteScopeCheck.Check(scopeBase, scope);
        notes?.AddNestedReposSkipped(check.SkippedNestedRepos);
        if (check.OffendingPaths.FirstOrDefault(o => o.Status == '?') is { } gitError)
        {
            // #816 review WEAK 6: never silent — an undiffable tree means the scope was NOT enforced this attempt.
            if (notes is not null)
            {
                notes.NotChecked = $"the end-of-attempt write-scope check hit a git error: {gitError.Path}";
            }

            return null;
        }

        List<WriteScopeOffense> offenses = check.OffendingPaths.ToList();
        if (offenses.Count == 0)
        {
            return null;
        }

        check = check with { OffendingPaths = offenses, Passed = false };
        string? patchPath = AttemptArtifacts.WriteOutOfScopePatch(
            logDir, WriteScopeCheck.CaptureOffendingPatch(scopeBase, offenses));

        bool reverted = true;
        try
        {
            WriteScopeCheck.ScopedRevert(scopeBase, offenses, removedLinks: notes?.RemovedLinks);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            reverted = false;
            if (notes is not null)
            {
                notes.NotChecked = $"reverting the out-of-scope path(s) failed, so they are still on disk ({ex.Message})";
            }
        }

        return new EndOfAttemptScope(check, patchPath, reverted, RecordOutOfScopeWrites(offenses, pathsWrittenOutOfScope));
    }

    /// <summary>
    /// The summary clause for an end-of-attempt revert (#816 review Q1). In serial mode the attempt ran in the
    /// operator's own checkout, so the clause names the paths as changed DURING the attempt, not as the agent's.
    /// </summary>
    private static string RevertedClause(EndOfAttemptScope reverted, bool sharedWorkspace)
    {
        string paths = string.Join(", ", reverted.Check.OffendingPaths.Where(o => o.IsStageable || o.Status == '?').Select(o => o.Path));
        string verb = reverted.Reverted ? "reverted" : "NOT reverted (git failed)";
        // #827: a commit-less nested repo created outside the scope is reported but git cannot revert it.
        string embedded = string.Join(", ", reverted.Check.OffendingPaths
            .Where(o => o.Status == WriteScopeOffense.EmbeddedRepoStatus).Select(o => o.Path));
        string embeddedClause = embedded.Length == 0
            ? ""
            : $"; created outside writeScope and LEFT ON DISK (a nested git repo with no commit cannot be reverted by git): {embedded}";
        if (paths.Length == 0)
        {
            return embeddedClause.TrimStart(';', ' ');
        }

        return (sharedWorkspace
            ? $"changed during the attempt outside writeScope, {verb}: {paths}"
            : $"out-of-scope write(s) {verb}: {paths}") + embeddedClause;
    }

    /// <summary>
    /// The memory behind #707's repeat rule: add this violation's real offending paths to the task's running set
    /// and return the ones already in it — paths this task ALSO wrote out of scope on an earlier attempt. Keyed on
    /// the path alone, like the #86 repeat rule: a second write to the same out-of-scope file is the same gap, in
    /// whichever way it was changed. The WS_2 git-error sentinel (status <c>?</c>) is not a path and never counts.
    /// </summary>
    private static IReadOnlyList<string> RecordOutOfScopeWrites(
        IReadOnlyList<WriteScopeOffense> offenses, HashSet<string> pathsWrittenOutOfScope)
    {
        List<string> paths = offenses
            .Where(o => o.Status != '?')
            .Select(o => o.Path)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        List<string> repeated = paths.Where(pathsWrittenOutOfScope.Contains).ToList();
        pathsWrittenOutOfScope.UnionWith(paths);
        return repeated;
    }

    /// <summary>
    /// Whether a write-scope violation is a gap the PLAN caused (issue #707), decided deterministically — no model
    /// judges it. Null for an ordinary retry. Two rules, either sufficient:
    /// <list type="number">
    ///   <item><b>Repeat.</b> <paramref name="repeated"/> is non-empty: a path written out of scope on an earlier
    ///     attempt as well, after that attempt's feedback named it.</item>
    ///   <item><b>Upstream author, first occurrence.</b> EVERY offending path was last committed by a transitive
    ///     <c>dependsOn</c> ancestor of this task, AND the attempt changed nothing inside its own scope. The second
    ///     condition is load-bearing. An ancestor-authored path alone does not distinguish a stub the plan forgot
    ///     to give this task from a test file the plan deliberately withheld from it (the TDD split keeps an
    ///     implement task off its tests through exactly this check). An implement task that did real in-scope work
    ///     and also touched an upstream file is the second shape, which a retry corrects; one whose ENTIRE change
    ///     landed in upstream-authored files outside its scope has nothing a retry could keep. That case is
    ///     plan 40's, where attempts 1 and 2 put all of their work into the stub file.</item>
    /// </list>
    /// </summary>
    private WriteScopeGap? WriteScopeGapOf(
        TaskNode task, WorktreeHandle worktree, WriteScopeCheckResult scopeCheck, IReadOnlyList<string> repeated)
    {
        IReadOnlyDictionary<string, string> upstreamAuthors = scopeCheck.InScopePaths.Count == 0
            ? UpstreamAuthorsOfEveryOffense(task, worktree, scopeCheck.OffendingPaths)
            : new Dictionary<string, string>();

        return repeated.Count == 0 && upstreamAuthors.Count == 0
            ? null
            : new WriteScopeGap(repeated, upstreamAuthors);
    }

    /// <summary>
    /// Offending path → the ancestor task that last committed it, or EMPTY unless that holds for every offending
    /// path (#707's first-occurrence rule is all or nothing). A commit's author is its <c>Guardrails-Task:</c>
    /// trailer (<see cref="GitWorktreeProvider.LastCommitTaskTrailer"/>), trusted only when the task is a
    /// transitive dependency of this one AND the commit's <c>Guardrails-Task-Hash:</c> equals that task's
    /// definition hash as this run loaded it. The hash keeps a commit made under some other definition of that id
    /// from counting; it is defense in depth, because such a trailer reachable from the run's base is normally
    /// settled first by the plan-branch reconcile (SSOT §7.2), before any attempt runs. An added path (no history
    /// at the base) or the git-error sentinel ends the search, since neither can have been authored upstream, and so
    /// does a test path (<see cref="TestPathConvention"/>), for which a scope-gap reading is the wrong advice.
    /// </summary>
    private IReadOnlyDictionary<string, string> UpstreamAuthorsOfEveryOffense(
        TaskNode task, WorktreeHandle worktree, IReadOnlyList<WriteScopeOffense> offenses)
    {
        var authors = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlySet<string> ancestors = _graph.TransitiveDependenciesOf(task.Id);
        // #816: serial mode commits nothing per task, so no trailer can name an upstream author there; only the
        // repeat rule applies.
        if (ancestors.Count == 0 || !IsRealGitSegment(worktree))
        {
            return authors;
        }

        foreach (WriteScopeOffense offense in offenses)
        {
            // A test path never takes this rule: in a correctly split TDD plan the implementing task's own scope
            // holds the stub, so an upstream-authored file it hits out of scope is a protected TEST, and "widen the
            // scope" is the wrong advice for it. The repeat rule still halts it, and says it is a test.
            if (offense.Status is not ('M' or 'D') || TestPathConvention.LooksLikeTestPath(offense.Path))
            {
                return new Dictionary<string, string>();
            }

            (string? author, string? hash) =
                GitWorktreeProvider.LastCommitTaskTrailer(worktree.WorktreePath, worktree.TaskBase, offense.Path);
            if (!IsUpstreamAuthor(author, hash, ancestors, _tasksById))
            {
                return new Dictionary<string, string>();
            }

            authors[offense.Path] = author!;
        }

        return authors;
    }

    /// <summary>
    /// #707's attribution rule, on its own so it can be pinned without git: a commit's <c>Guardrails-Task:</c>
    /// trailer names an upstream author of this task only when that task is a transitive dependency AND the
    /// trailer's <c>Guardrails-Task-Hash:</c> equals the definition hash this run loaded for it. A trailer with
    /// no hash (an old or fake-provider commit) names no one.
    /// </summary>
    internal static bool IsUpstreamAuthor(
        string? author, string? hash, IReadOnlySet<string> ancestors, IReadOnlyDictionary<string, TaskNode> tasksById) =>
        author is not null
        && hash is not null
        && ancestors.Contains(author)
        && tasksById.TryGetValue(author, out TaskNode? ancestor)
        && string.Equals(ancestor.DefinitionHashAtLoad, hash, StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="worktree"/> is a real git segment (worktree mode) rather than a
    /// serial-mode or fake-provider placeholder: a non-empty path that exists on disk plus a real
    /// <c>TaskBase</c> sha (not the all-zeros placeholder a <see cref="FakeWorktreeProvider"/>
    /// supplies). Gates both the write-scope check and the F2 retry reset on a usable git tree.
    /// </summary>
    private static bool IsRealGitSegment(WorktreeHandle worktree) =>
        !string.IsNullOrEmpty(worktree.WorktreePath)
        && Directory.Exists(worktree.WorktreePath)
        && !string.IsNullOrEmpty(worktree.TaskBase)
        && !worktree.TaskBase.All(c => c == '0');

    /// <summary>
    /// #708: is a refused write PATH inside the scope this attempt is ENFORCED against — the declared
    /// <c>writeScope</c> plus the implicit staging destinations (<see cref="WithImplicitStagingScope"/>)?
    ///
    /// <para>Only such a path can be this task's deliverable, because the write-scope check below would reject any
    /// other one anyway. So only such a path is a WALL. A refused path OUTSIDE the enforced scope is auxiliary,
    /// exactly like a refused command: the attempt retries and the refusal rides along as secondary context.</para>
    ///
    /// <para>A null <paramref name="scope"/> is serial mode, where no write-scope check runs at all. There is no
    /// enforced scope to ask, so every path stays a wall — the #86 rule exactly as it was.</para>
    ///
    /// <para>The relativization is why this exists rather than a bare <see cref="WriteScope.IsInScope"/> call: the
    /// scanner mines its target out of the runtime's own denial message, which names the path however the refused
    /// tool call did — absolutely as often as not — while every <c>writeScope</c> glob is workspace-relative.</para>
    /// </summary>
    internal static bool RefusedPathIsInScope(string path, IReadOnlyList<string>? scope, string workspace)
    {
        // NIT-10: containment is asked FIRST, and of every path. "No enforced scope" (serial mode) means the
        // harness cannot say WHICH file is the deliverable — not that a path in someone else's tree became one.
        if (WorkspaceRelativeRefusal(path, workspace) is not { } relative)
        {
            return false;
        }

        return scope is null || WriteScope.IsInScope(relative, scope);
    }

    /// <summary>
    /// #708: do two spellings name the SAME workspace file? Both sides go through the same relativization the
    /// scope test uses, so a hatch destination (workspace-relative, as the agent wrote it) and a structural wall
    /// path (however the runtime's own denial named it) are compared on equal terms rather than as raw strings.
    /// </summary>
    private static bool SameWorkspacePath(string a, string b, string workspace) =>
        WorkspaceRelativeRefusal(a, workspace) is { } left
        && WorkspaceRelativeRefusal(b, workspace) is { } right
        && string.Equals(left, right, RealPath.Comparison);

    /// <summary>
    /// <paramref name="path"/> as a forward-slashed path relative to <paramref name="workspace"/>, or null when it
    /// names no file under it — blank, the workspace root itself, or anywhere outside it (which no scope can claim).
    /// Quote-trimmed the way <see cref="PermissionWallTracker"/> normalizes a path, so a quoted refusal and its bare
    /// form resolve alike.
    /// <para>
    /// <b>It must reconcile SPELLINGS, not just separators (#383 / #452).</b> <see cref="Path.GetFullPath(string)"/>
    /// is string arithmetic: it normalises separators and collapses <c>..</c> but does NOT resolve reparse points.
    /// The two sides here routinely spell one directory differently — the run's workspace is the short junction
    /// <c>C:\.a\…</c> while a canonicalizing tool reports the real <c>…\worktrees\…</c> path, and on macOS the same
    /// shape is <c>/var</c> versus <c>/private/var</c>. A lexical comparison answers "different directory" to both,
    /// and it fails in the direction that BURNS THE BUDGET: a real in-scope wall reads as auxiliary, nothing halts,
    /// and the run spends its retries against a wall no summary names — #708's own defect, restored. So a lexical
    /// miss is retried over the <see cref="RealPath.Resolve"/>d spelling of both sides, which never throws and
    /// degrades to the lexical answer. A match can therefore only ever be GAINED by resolving, never lost.
    /// </para>
    /// </summary>
    private static string? WorkspaceRelativeRefusal(string path, string workspace)
    {
        string target = path.Trim().Trim('"', '\'', '`');
        if (target.Length == 0)
        {
            return null;
        }

        string absolute;
        try
        {
            absolute = Path.IsPathRooted(target) ? target : Path.Combine(Path.GetFullPath(workspace), target);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException)
        {
            // A target the OS cannot resolve as a path is not a path this task may write.
            return null;
        }

        // Lexical first (no IO, the pre-#383 behaviour), then again over both resolved spellings.
        return RelativeUnder(absolute, workspace)
            ?? RelativeUnder(RealPath.Resolve(absolute), RealPath.Resolve(workspace));
    }

    /// <summary>
    /// <paramref name="path"/> relative to <paramref name="ancestor"/>, forward-slashed, or null when it is not
    /// strictly nested under it. Compared on a directory boundary, so a sibling such as <c>…/segment-evil</c> is
    /// never under <c>…/segment</c>, and under <see cref="RealPath.Comparison"/>, so Windows stays case-insensitive.
    /// </summary>
    private static string? RelativeUnder(string path, string ancestor)
    {
        try
        {
            string p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ancestor));
            string prefix = a + Path.DirectorySeparatorChar;
            return p.StartsWith(prefix, RealPath.Comparison)
                ? p[prefix.Length..].Replace('\\', '/')
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// #708: settle an attempt <c>needs-human</c> because a write INSIDE its enforced scope was refused both on this
    /// attempt and on an earlier one. Shared by the five sites that settle an attempt whose action SUCCEEDED but
    /// which never converged — a guardrail failure, and the four rejections that run before the guardrails — so the
    /// halt reads the same wherever it fires and the wording has exactly one owner.
    ///
    /// <para>Reported per the #329 precedence, through the same record the structural <c>.claude/</c> halt uses: the
    /// cause that genuinely fired is the reported outcome and leads both the summary and the feedback
    /// (<paramref name="causeSummary"/> / <paramref name="primaryHeading"/>), and the wall follows it. The wall is
    /// WHY there is no further attempt, not what went wrong.</para>
    /// </summary>
    private AttemptResult? WallHalt(
        TaskNode task,
        int attemptNumber,
        DateTimeOffset startedAt,
        string relativeLogDir,
        string logDir,
        ActionRun action,
        AttemptOutcome outcome,
        string primaryHeading,
        string primaryBody,
        string causeSummary,
        PermissionWallDecision wall,
        Func<IReadOnlyList<string>> haltingPaths,
        bool consultStructural,
        bool budgetRemained,
        Func<SalvageRef?> salvage,
        Journal.AttemptProvenance? provenance,
        Journal.AttemptSegments? segments,
        HarnessWriteRecord? harnessWrite,
        bool workNotPreserved = false,
        string? outOfScopePatchPath = null,
        IReadOnlyList<GuardrailResult>? guardrailResults = null,
        IReadOnlyList<FailedGuardrail>? failedGuardrails = null)
    {
        bool structuralStands = consultStructural && wall.HasStructural;

        // #708: the NARROWED wall is what the halt reports, so the text names what actually caused it. Everything
        // else the attempt was refused — an out-of-scope path, a command — still has to be NAMED: an operator who
        // grants the path the halt names, re-runs, and is then ambushed by the second refusal was told half the
        // story. Each branch below hands ForRepeatedRefusalContext the FULL decision plus what it has ALREADY
        // listed, so the section carries exactly the refusals the halt text does not — nothing lost, nothing said
        // twice — and disappears when that leaves nothing.

        // A structural .claude/ wall outranks the repeat: it is un-clearable by construction (#104), so it settles
        // on the FIRST attempt that hits it rather than waiting for a second. It never reaches RepeatedPaths — the
        // tracker files it under StructuralPaths — which is why it has to be consulted here in its own right. It
        // yields to an attempt that is using a .claude/ escape route (see `consultStructural` at the call sites).
        if (structuralStands)
        {
            string wallPaths = string.Join(", ", wall.StructuralPaths);
            return _journaler.StructuralWallHalt(
                task, attemptNumber, startedAt, relativeLogDir, logDir, action, outcome,
                $"{causeSummary} — needs human; a .claude/ write was blocked this attempt ({wallPaths}), " +
                "which no retry clears (see feedback)",
                RetryPolicy.ForStructuralWallHalt(task, primaryHeading, primaryBody, wall.StructuralPaths)
                    + RetryPolicy.ForRepeatedRefusalContext(wall, wall.StructuralPaths),
                guardrailResults ?? [], failedGuardrails ?? [],
                // #707 review: the halt routes as a hard blocker off the decision it just named — here the
                // structural `.claude/` wall, the same class the #86/#104 site carries.
                wall,
                provenance: provenance, segments: segments, harnessWrite: harnessWrite);
        }

        // NOTHING below is computed until a wall is known to stand. Both of these have OBSERVABLE side effects —
        // the changed-path scan stages the index, and the stash writes a patch into the log dir that salvage
        // discovery later probes for — so evaluating them eagerly could advertise preserved work on an attempt
        // that went on to retry, which the retry path (on a final attempt, deliberately) would not have preserved.
        IReadOnlyList<string> paths = haltingPaths();
        if (paths.Count == 0)
        {
            return null; // no wall stands on this attempt — the caller's ordinary retry proceeds
        }

        var haltWall = new PermissionWallDecision(true, [], paths, wall.RepeatedCommands);
        return _journaler.StructuralWallHalt(
            task, attemptNumber, startedAt, relativeLogDir, logDir, action, outcome,
            $"{causeSummary} — needs human; {RetryPolicy.RepeatedRefusals(haltWall)} (see feedback)",
            RetryPolicy.ForRepeatedPathWallHalt(
                task, primaryHeading, primaryBody, haltWall, budgetRemained, salvage(),
                workNotPreserved, outOfScopePatchPath)
                // The halt already lists haltWall's paths AND its commands, under their own headings.
                + RetryPolicy.ForRepeatedRefusalContext(
                    wall, paths.Concat(wall.RepeatedCommands).ToList()),
            guardrailResults ?? [], failedGuardrails ?? [],
            // #707 review: the hard-blocker signal carries the NARROWED decision, so what the escalation
            // records is the wall this halt actually named rather than every target the attempt was refused.
            haltWall,
            provenance: provenance, segments: segments, harnessWrite: harnessWrite);
    }

    /// <summary>
    /// #708: the snapshot a halt takes at a site whose RETRY would have stashed through
    /// <see cref="StashIfRollingBack"/>. Converting a retry into a halt must not remove preservation: the halt
    /// returns before the F2 reset, so without this the tree is orphaned with no ref and no patch and the work is
    /// simply gone. Unfiltered, exactly like the retry path's snapshot, so precisely what the retry would have kept
    /// is kept. The framing is the caller's (<see cref="SalvageFraming.Escalation"/>) because no reset follows.
    /// </summary>
    private SalvageRef? StashForHalt(TaskNode task, WorktreeHandle worktree, int attemptNumber) =>
        IsRealGitSegment(worktree) ? TryStashFailedAttempt(task, worktree, attemptNumber) : null;

    /// <summary>
    /// Build the #198 per-attempt provenance the harness knows at launch: the RESOLVED ROUTE (block
    /// name, kind, model, effort and the rung it served — DoR §9.3/§12.4), the segment worktree
    /// (branch + path), the base commit, and (#382) the tool grants split into what the plan DECLARED
    /// and what the harness INJECTED. Returns null in serial mode (no segment) UNLESS a model is
    /// resolvable — a serial prompt task still records its model so <c>run.json</c> discloses which
    /// model ran even without a worktree. In worktree mode the segment fields are always populated; the
    /// route fields and the grants are absent for a script task (no model, no route, no grants).
    ///
    /// <para><paramref name="route"/> is READ, never recomputed: it is the one resolution this attempt
    /// launched under, so what is RECORDED here and what the invocation RUNS on cannot disagree.</para>
    /// </summary>
    private Journal.AttemptProvenance? BuildProvenance(TaskNode task, WorktreeHandle worktree, TierResolution? route)
    {
        // The route's model, in its display form: the resolved string, else the sentinel that says
        // "nothing named a model, so the runner CLI picked". Null only for a script attempt.
        string? model = route is null ? null : PromptExecutionSupport.ResolvedModelForDisplay(route.Model);
        bool realSegment = IsRealGitSegment(worktree);

        if (model is null && !realSegment)
        {
            return null;
        }

        ToolGrantResolution? grants = ResolveToolGrants(task, route);

        // Warmth (plan 30 §3.4): absent for a script attempt (no route resolved, so "cold" would be a
        // false first-invocation penalty on work that invoked no model), else true on every attempt
        // after the first this run resolves against this exact (runner, model) pair. Keyed on `model`
        // (the RECORDED form, already computed above) rather than the raw `route.Model`, so two routes
        // that both name no model collapse onto the one sentinel key instead of counting as different
        // first invocations.
        bool? routeWarm = null;
        if (route is not null)
        {
            string routeKey = $"{route.RunnerName}|{model}";
            bool cold = _invokedRoutes.TryAdd(routeKey, 0);
            routeWarm = !cold;
        }

        return new Journal.AttemptProvenance
        {
            Model = model,
            RouteWarm = routeWarm,
            // The registry KEY the route selected, and that block's `kind` as its WIRE TOKEN (§12.4 —
            // the journal is read by tooling that never links against this assembly, so the token is the
            // contract, not the enum name). Kind is absent when the name resolved to no block, which is
            // the defensive residual validation already rejects.
            Runner = route?.RunnerName,
            Kind = route?.Runner is { } block ? PromptRunnerKinds.Token(block.Kind) : null,
            // The rung actually SERVED — equal to the one requested unless §6.2's climb moved it, and
            // absent whenever no rung resolved (a pin, the legacy path, a no-route). Recording the
            // REQUESTED rung here instead would make a climb invisible in the record.
            Tier = route?.Tier,
            TierSource = TierProvenance.SourceFor(task.Action, route),
            // The rung this attempt's route climbed FROM (issue #228) — present only when
            // EscalationLadder.Apply actually moved the rung, absent otherwise (a pin, the legacy path,
            // a route the ladder declined to climb, or an ordinary unescalated attempt).
            EscalatedFrom = route?.EscalatedFrom,
            // The route's effort is RECORDED, not passed to the CLI: the Claude runner exposes no
            // effort/thinking flag today and PromptRunnerSettings carries no field for one, so spelling
            // an argv flag here would invent a vendor knob that does not exist. When a runner CLASS
            // gains one it reads this same resolved value; until then the record is still honest about
            // what was asked for.
            Effort = route?.Effort,
            SegmentBranch = realSegment ? NullIfEmpty(worktree.SegmentBranchName) : null,
            WorktreePath = realSegment ? NullIfEmpty(worktree.WorktreePath) : null,
            BaseCommit = realSegment ? NullIfEmpty(worktree.TaskBase) : null,
            DeclaredToolGrants = grants is null ? null : DeclaredFrom(grants),
            InjectedToolGrants = grants?.Injected
        };
    }

    /// <summary>
    /// A provenance object carrying NOTHING BUT the verifier route (§12.4 / D32) — what
    /// <see cref="RevalidateAsync"/> records, and what a serial SCRIPT attempt graded by a prompt judge
    /// falls back to, because neither has a launch-time provenance to fold into.
    ///
    /// <para>The route-derived fields are legitimately absent rather than missing: a revalidate runs NO
    /// action, so there is no actor model, no segment and no tool grants to name — but it runs the same
    /// prompt guardrails and resolves a judge exactly as an attempt does, and the one path a human is
    /// actively working through must not be the one path with no record of who graded their fix.</para>
    ///
    /// <para>Null in, null out: a deterministic-only guardrail set resolved no judge, and an object of
    /// nulls would assert the opposite — that a judge resolved and every field about it was empty. The
    /// caller then records no provenance at all, which is what <c>WhenWritingNull</c> already means for
    /// every other attempt.</para>
    /// </summary>
    private static Journal.AttemptProvenance? JudgeOnlyProvenance(Journal.AttemptJudge? judge) =>
        judge is null ? null : new Journal.AttemptProvenance { Judge = judge };

    /// <summary>
    /// The tool grants an agent attempt of <paramref name="task"/> runs under, resolved through the
    /// SAME <see cref="ClaudePromptRunner.ResolveToolGrants"/> the runner calls when it spells
    /// <c>--allowedTools</c> — so the recorded split can never drift from the set actually granted.
    /// Null for a script task (no grants apply), a <c>cursor</c> task (no allowlist exists, #764), or a
    /// prompt task whose runner cannot be resolved
    /// (a malformed plan validation would already reject): recording a fabricated empty split there
    /// would assert "the plan declared nothing", which is not what the harness knows.
    /// </summary>
    private ToolGrantResolution? ResolveToolGrants(TaskNode task, TierResolution? route)
    {
        if (task.Action.Kind != ActionKind.Prompt || DispatchBlockFor(task, route) is not { } config)
        {
            return null;
        }

        // A cursor block has no tool allowlist at all (#764): it runs with --force and never receives
        // --allowedTools, so recording a grant split would assert a restriction that did not exist.
        if (config.Kind == PromptRunnerKind.Cursor)
        {
            return null;
        }

        // The ACTION profile, not the guardrail one: this provenance describes the action attempt.
        return ClaudePromptRunner.ResolveToolGrants(config.EffectiveSettings(isGuardrail: false).AllowedTools);
    }

    /// <summary>
    /// The <c>promptRunners</c> block a prompt attempt of <paramref name="task"/> DISPATCHES to — asked of
    /// <see cref="PromptRunnerRegistry.DispatchNameFor"/>, the one expression <c>ActionRunner</c> hands the
    /// registry, so provenance and the #764 tamper check describe the runner that actually ran rather than a
    /// second derivation of it. <c>task.Action.Runner</c> already carries the action prompt's front-matter
    /// <c>runner:</c> pin (folded at load), so no front-matter is passed. Null when nothing resolves.
    /// </summary>
    private PromptRunnerConfig? DispatchBlockFor(TaskNode task, TierResolution? route) =>
        PromptRunnerRegistry.DispatchNameFor(_plan.Config, route, task.Action.Runner, frontmatterRunner: null) is { } name
        && _plan.Config.PromptRunners.TryGetValue(name, out PromptRunnerConfig? block)
            ? block
            : null;

    /// <summary>
    /// The declared half of a <see cref="ToolGrantResolution"/>: the effective set minus what the
    /// harness injected. Derived by subtraction rather than re-read from config so the two halves are
    /// guaranteed to reconstitute the effective set exactly.
    /// </summary>
    private static IReadOnlyList<string> DeclaredFrom(ToolGrantResolution grants) =>
        grants.Effective.Where(t => !grants.Injected.Contains(t, StringComparer.Ordinal)).ToList();

    /// <summary>
    /// Write <c>attempt-tool-grants.log</c> — the human-readable head of the attempt's log dir naming,
    /// on separate labelled lines, the grants the PLAN DECLARED and the ones the HARNESS INJECTED
    /// (issue #382). The machine-readable copy already rides in <c>attempt-provenance.json</c>; this is
    /// the copy someone scanning a failed attempt's logs actually reads. No-op when the attempt has no
    /// grants to report (a script attempt, or an unresolvable runner). Best-effort: an IO hiccup must
    /// never fail an attempt over a disclosure artifact.
    /// </summary>
    private static void WriteToolGrantHeader(string logDir, Journal.AttemptProvenance? provenance)
    {
        if (provenance?.InjectedToolGrants is not { } injected || provenance.DeclaredToolGrants is not { } declared)
        {
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("# effective tool grants for this attempt (issue #382)");
        sb.AppendLine("# The harness PROVISIONS the permissions its own protocols prescribe, so the");
        sb.AppendLine("# effective set is wider than task.json/guardrails.json declare. Both halves are");
        sb.AppendLine("# named below; the effective --allowedTools is their concatenation.");
        sb.Append("declared by the plan: ").AppendLine(Describe(declared));
        sb.Append("INJECTED by the harness: ").AppendLine(
            injected.Count == 0
                ? "(none — the plan already declares everything the harness needs)"
                : Describe(injected));

        try
        {
            AtomicFile.WriteAllText(Path.Combine(logDir, "attempt-tool-grants.log"), sb.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Disclosure is best-effort; attempt-provenance.json still carries the same split.
        }
    }

    private static string Describe(IReadOnlyList<string> grants) =>
        grants.Count == 0 ? "(none)" : string.Join(", ", grants);

    /// <summary>
    /// Write <c>attempt-route.log</c> — the human-readable twin of <c>attempt-provenance.json</c>
    /// (issue #201, DoR §6.2/§9.3), a sibling of <c>attempt-tool-grants.log</c> in the attempt's own
    /// log dir. It names the resolved runner block, model and effort, the rung REQUESTED and the rung
    /// SERVED, and the <c>tierSource</c> — then carries the two lines §6.2 requires to be LOUD:
    /// <list type="bullet">
    ///   <item>a <b>climb</b>, naming BOTH rungs — a route change the operator cannot see is a cost and
    ///     latency change they will attribute to the prompt, so §6.2 says a climb is recorded
    ///     <i>and</i> logged rather than silently absorbed.</item>
    ///   <item>a <b>binding D28 costly ceiling on a re-attempt</b>, naming the blocks the harness was
    ///     not permitted to pick. Without it, a failure caused by the weaker model running out of
    ///     reasoning is indistinguishable from an ordinary failure and the operator tunes prompts
    ///     against a constraint they cannot see. From attempt 2 only: the first attempt has not failed
    ///     yet, so a ceiling warning there is noise on every single tiered run.</item>
    /// </list>
    ///
    /// <para><b>Both data are READ off <paramref name="route"/>, never re-derived.</b>
    /// <see cref="TierResolution.Climbed"/> and the
    /// <see cref="TierResolution.CostlyCeilingBound"/>/<see cref="TierResolution.CostlyCeilingBlocks"/>
    /// pair fall out of the resolver's candidacy sweep; re-testing the costly flag here would be a
    /// second copy of the one candidacy predicate D22a forbids duplicating. This changes what is
    /// LOGGED, never what is SELECTED — the costly floor is untouched, and a warning is not a new path
    /// to a costly model.</para>
    ///
    /// <para><b>Called TWICE per attempt (#349).</b> Once at LAUNCH, from the requested route — an attempt
    /// that dies before the runner returns must still leave a route log — and again the moment the observed
    /// model is folded onto the provenance, from that folded object, so the file on disk names the model
    /// that actually RAN and carries <c>requested model: </c> when the two disagree. The second write
    /// supersedes the first, exactly as the provenance re-mirror beside it does; both reads are of the SAME
    /// <paramref name="provenance"/> the fold produced, never a re-derivation.</para>
    ///
    /// <para>No-op when there is no resolution to report: a script attempt has no route at all, and an
    /// attempt with no provenance has no model to disclose. Best-effort, exactly like the tool-grant
    /// header — an IO hiccup must never fail an attempt over a disclosure artifact, and the
    /// machine-readable copy is already safe in <c>attempt-provenance.json</c>.</para>
    /// </summary>
    private static void WriteRouteDisclosure(
        string logDir,
        int attemptNumber,
        TierResolution? route,
        Journal.AttemptProvenance? provenance)
    {
        if (route is null || provenance is null)
        {
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("# route resolved for this attempt (issue #201, DoR §6)");
        sb.AppendLine("# The prose twin of attempt-provenance.json: the promptRunners block, the model");
        sb.AppendLine("# and the effort this attempt launched on, plus which rung was asked for versus");
        sb.AppendLine("# which one was served. §6.2 requires a route change and a bound cost ceiling to");
        sb.AppendLine("# be loud, not merely recorded in a JSON field nobody reads mid-run.");
        sb.Append("runner block: ").AppendLine(route.RunnerName ?? "(none — no block was selected)");
        sb.Append("model: ").AppendLine(provenance.Model ?? "(none)");

        // #349: the model the ROUTE ASKED FOR, beside the one that actually ran — the exact sibling of the
        // `requested tier: `/`served tier: ` pair below, in the same `key: value` idiom. Written ONLY when
        // provenance carries it, which is ONLY on a disagreement: its PRESENCE is the mismatch signal (see
        // AttemptProvenance.RequestedModel), so an always-written line would be a duplicate of `model: ` on
        // the overwhelmingly common agreeing attempt and would say nothing on either. Not a WARNING: the
        // provider serving something else is a disclosure about what ran, not a route the harness changed.
        if (provenance.RequestedModel is { } requestedModel)
        {
            sb.Append("requested model: ").AppendLine(requestedModel);
        }

        // #782 §3.2: on a gateway dispatch `model:` above is only the CLI's ECHO of the name it asked for — label it,
        // and name the backend, the one field that makes a claim about what actually served the request.
        if (provenance.Gateway is { } gateway)
        {
            sb.Append("gateway: ").AppendLine(gateway);
            sb.Append("backend model: ").AppendLine(provenance.BackendModel ?? Prompts.ClaudeGatewayConfig.UnverifiedBackend);
            sb.AppendLine("note: through a gateway, `model:` is the CLI's echo of the name it asked for, not evidence of what served it; `backend model:` is.");
        }

        sb.Append("effort: ").AppendLine(route.Effort ?? "(none — the runner's own default applies)");
        sb.Append("requested tier: ").AppendLine(RungOrNone(route.RequestedTier));
        sb.Append("served tier: ").AppendLine(RungOrNone(route.Tier));
        sb.Append("tierSource: ").AppendLine(
            provenance.TierSource is { } source
                ? Journal.JournalJson.TierSourceToken(source)
                : "(none — nothing resolved through routing and nothing was overridden)");

        // §6.2's climb, on ONE line carrying BOTH rungs: "served at X" alone reads as an ordinary task
        // at X unless the request it replaced is sitting right beside it.
        if (route.Climbed)
        {
            sb.Append("WARNING: tier climb — asked for '").Append(route.RequestedTier)
                .Append("', served at '").Append(route.Tier)
                .AppendLine("'. No promptRunners block is a candidate at the rung asked for, so the nearest stronger rung with one served this attempt (DoR §6.2). This is a cost and latency change the plan did not ask for; widen a block's `routing.tiers` if it was not intended.");
        }

        // D28: the ceiling becomes news exactly when the cheaper route has already lost once. The pair
        // is READ off the resolution — the sweep that computed it is the only place it can be computed.
        if (attemptNumber >= 2 && route is { CostlyCeilingBound: true, CostlyCeilingBlocks.Count: > 0 })
        {
            sb.Append("WARNING: a cost ceiling bound this re-attempt — ")
                .Append(string.Join(", ", route.CostlyCeilingBlocks.Select(name => $"promptRunners.{name}")))
                .Append(" declare tier '").Append(route.RequestedTier)
                .AppendLine("' or a stronger one but are marked `costly: true`, which the harness never auto-selects (D22/D28), so this re-attempt ran on the weaker route again. A failure here may be the ceiling rather than the prompt: pin one of those blocks on the task (`action.runner` + `action.model`) or clear the flag that excluded it.");
        }

        try
        {
            AtomicFile.WriteAllText(Path.Combine(logDir, "attempt-route.log"), sb.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Disclosure is best-effort; attempt-provenance.json still carries the machine-readable copy.
        }
    }

    /// <summary>
    /// A rung for the disclosure, or the reason there is none — never an empty quote. The absent form
    /// deliberately spells no rung TOKEN, so "a run with zero tier activity names no rung anywhere"
    /// stays literally true of this file.
    /// </summary>
    private static string RungOrNone(string? tier) => tier ?? "(none — no rung resolved)";

    /// <summary>
    /// The ONE §6 attempt-launch resolution for <paramref name="task"/> (issues #198/#200/#201): which
    /// <c>promptRunners</c> block, model, effort and rung this attempt runs on, decided by
    /// <see cref="TierResolver.Resolve"/>'s §6.1 precedence — a full <c>action.runner</c>/
    /// <c>action.model</c> pin, else tier resolution, else the legacy two-level fallback this call
    /// REPLACES (D30 makes that fallback the resolver's own third branch, so it is one code path now
    /// rather than two that agree by construction).
    ///
    /// <para><b>Called once per ATTEMPT, retries included</b> — deliberately not hoisted to a per-task
    /// computation "because v1 is a pure function". Neither input is frozen for the life of a run (a
    /// resumed run whose <c>guardrails.json</c> was edited between sessions moves one mid-run), and this
    /// is the seam the v2 dynamic inputs — probes §6.4, the ladder §7, steering §8 — slot into without
    /// moving it.</para>
    ///
    /// <para>Null for a SCRIPT action: no model, no route, nothing to resolve — which is exactly what
    /// the two-level fallback returned there.</para>
    ///
    /// <para>The CLI-level default model is null because the harness exposes no such setting today, so
    /// the legacy branch's last rung means "let the runner CLI pick its own default" — the fact the
    /// <c>"(cli default)"</c> display sentinel has always stood for.</para>
    ///
    /// <para><b>The escalation ladder (issue #228) slots in here, on top of the resolution above,
    /// without moving this seam.</b> <paramref name="guardrailFailedRetries"/> is how many of this
    /// task's PRIOR attempts failed their guardrails; <see cref="EscalationLadder.Apply"/> climbs that
    /// many rungs above the resolution's own tier and re-resolves against the registry, or returns the
    /// resolution unchanged for a pinned/legacy/no-route/script resolution, or once escalations is zero.
    /// A null resolution (a script action) has nothing to climb and is returned as-is.</para>
    /// </summary>
    private TierResolution? ResolveRoute(TaskNode task, int guardrailFailedRetries)
    {
        TierResolution? route = task.Action.Kind == ActionKind.Prompt
            ? TierResolver.Resolve(task.Action, _plan.Config, cliDefaultModel: null)
            : null;

        return route is null ? null : EscalationLadder.Apply(_plan.Config, route, guardrailFailedRetries);
    }

    /// <summary>
    /// The operator-facing diagnosis a §6.2 no-route settle carries (DoR §12.4) — the text that becomes
    /// the <see cref="AttemptOutcome.NoRoute"/> attempt's summary and its <c>feedback.md</c>. It NAMES
    /// the rung that could not be served and says what to CHANGE: "no route" on its own tells an
    /// operator nothing, and this is the one message a human gets before the run stops.
    ///
    /// <para><b>The two causes GR2048 already distinguishes, because their fixes differ.</b> Nothing
    /// DECLARES the rung ⇒ the operator needs a new or widened <c>routing.tiers</c>. The only blocks
    /// declaring it are <c>costly: true</c> ⇒ the operator needs a pin, or to clear the flag; the floor
    /// itself does not move, so the excluded block is named as the CAUSE and never offered as a route
    /// (D22).</para>
    ///
    /// <para><b>Which case it is, is READ off the resolution.</b> The D28 pair
    /// (<c>CostlyCeilingBound</c> and the blocks behind it) fell out of the candidacy sweep and rides
    /// here for exactly this. Re-testing <c>costly</c> would be a second copy of the candidacy
    /// predicate — which D22a forbids, and which would disagree with the resolver the day that
    /// predicate moves.</para>
    /// </summary>
    private static string NoRouteReason(TierResolution route)
    {
        // The rung ASKED for. A no-route always has one (it is the input to the candidacy sweep); the
        // fallback keeps a defensive residual readable rather than printing an empty quote.
        string rung = route.RequestedTier ?? "(unknown)";
        string remedy = $"register a provider serving tier >= '{rung}'";

        return route is { CostlyCeilingBound: true, CostlyCeilingBlocks.Count: > 0 }
            ? $"no route for tier '{rung}': the only block(s) declaring '{rung}' or a stronger tier " +
              $"({string.Join(", ", route.CostlyCeilingBlocks.Select(name => $"promptRunners.{name}"))}) " +
              $"are marked `costly: true`, which the harness never auto-selects — {remedy} that is not " +
              "costly, or pin one of those blocks on the task (`action.runner` + `action.model`), or " +
              "clear its `costly` flag. `guardrails validate` reports this statically as GR2048."
            : $"no route for tier '{rung}': no promptRunners block declares '{rung}' or any stronger " +
              $"tier in its `routing.tiers` — {remedy}, or add the tier to an existing block's " +
              "`routing.tiers`. `guardrails validate` reports this statically as GR2048.";
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>
    /// The HARD CUMULATIVE ceiling on the extra attempts ALL overwatcher grants combined may add to a single
    /// task's budget (doc 11 §5 "bounded by the retry budget ceiling"). The per-grant clamp
    /// (<see cref="Overwatch"/>) bounds ONE grant; this bounds the sum across every grant a task receives, so
    /// repeated grants (a future grant-capable seam — v2 <c>auto</c> or a mid-run TTY) can never grow the
    /// budget without limit even if every one is approved.
    /// </summary>
    private const int MaxCumulativeGrantedRetries = 4;

    /// <summary>
    /// Apply a #269 overwatcher GRANT (the ALLOWLIST action layer, doc 11 §3.2/§5): inject the sanctioned
    /// ephemeral guidance into the NEXT attempt (appended to the failed attempt's <c>feedback.md</c>, which
    /// the next attempt already reads via <c>GUARDRAILS_FEEDBACK</c>) and extend the retry budget by the
    /// sanctioned extra attempts — clamped to the per-task CUMULATIVE ceiling
    /// (<see cref="MaxCumulativeGrantedRetries"/>) so repeated grants can never grow the budget past it.
    /// Touches NO authored file, no <c>PlanDefinitionHash</c>, no review marker — the safest levers, and the
    /// only ones the overwatcher may apply in v1.
    /// </summary>
    private void ApplyOverwatchGrant(
        OverwatchDecision grant, ref string? feedbackPath, ref int budget, ref int grantedRetriesTotal, TaskNode task)
    {
        if (!string.IsNullOrEmpty(grant.GuidanceInjection))
        {
            feedbackPath = InjectOverwatchGuidance(feedbackPath, grant.GuidanceInjection!, task);
        }

        if (grant.ExtraRetries > 0)
        {
            int remaining = Math.Max(0, MaxCumulativeGrantedRetries - grantedRetriesTotal);
            int allowed = Math.Min(grant.ExtraRetries, remaining);
            budget += allowed;
            grantedRetriesTotal += allowed;
        }
    }

    /// <summary>
    /// Append a <c>## Overwatch guidance</c> section to the failed attempt's <c>feedback.md</c> (so the next
    /// attempt sees it inlined by <see cref="Prompts.PromptComposer"/>), or write a fresh guidance file into
    /// the task-level log dir when there is no feedback file. Best-effort — a write hiccup falls back to the
    /// existing feedback path (the grant then reduces to a budget bump, never a crash).
    /// </summary>
    private string InjectOverwatchGuidance(string? feedbackPath, string guidance, TaskNode task)
    {
        string section = $"\n\n## Overwatch guidance\n\n{guidance.Trim()}\n";

        if (feedbackPath is { } path && File.Exists(path))
        {
            try
            {
                File.AppendAllText(path, section, new UTF8Encoding(false));
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fall through to a fresh file.
            }
        }

        string taskLogDir = TaskLevelLogDir(task.Id);
        try
        {
            Directory.CreateDirectory(taskLogDir);
            string fresh = Path.Combine(taskLogDir, "overwatch-guidance.md");
            File.WriteAllText(fresh, $"# Overwatch guidance{section}", new UTF8Encoding(false));
            return fresh;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return feedbackPath ?? "";
        }
    }

    // --- log paths -----------------------------------------------------------------------

    /// <summary>
    /// Record the in-flight marker (#798) WITHOUT ever faulting the run: <see cref="RunJournal.MarkAttemptInFlight"/>
    /// is best-effort, and when its write fails the reason is appended to the task-level
    /// <c>inflight-marker.log</c> — beside the attempt folders the operator is already reading — rather than lost.
    /// </summary>
    private void MarkInFlight(string taskId, int attemptNumber, string phase)
    {
        if (_journal.MarkAttemptInFlight(taskId, attemptNumber, phase) is not { } failure)
        {
            return;
        }

        try
        {
            string dir = TaskLevelLogDir(taskId);
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "inflight-marker.log"),
                $"{DateTimeOffset.UtcNow:O} attempt-{attemptNumber} {phase}: run.json marker not persisted ({failure}); " +
                "the next journal write carries it. The run is unaffected." + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort note about a best-effort marker: nothing further to do.
        }
    }

    private string TaskLevelLogDir(string taskId) =>
        Path.Combine(_plan.PlanDirectory, "logs", _journal.Document.RunId, taskId);

    private string AttemptLogDir(string taskId, int attempt) =>
        Path.Combine(_plan.PlanDirectory, "logs", _journal.Document.RunId, taskId, $"attempt-{attempt}");

    private string RelativeLogDir(string taskId, int attempt) =>
        $"logs/{_journal.Document.RunId}/{taskId}/attempt-{attempt}";

    // --- env + cwd + timeout ---------------------------------------------------------------

    /// <summary>
    /// The §5.1 env-var contract for an ACTION process. <c>GUARDRAILS_FEEDBACK</c> is set
    /// from attempt 2 onward. <c>GUARDRAILS_WORKSPACE</c> is the effective workspace in BOTH modes:
    /// the isolated segment worktree when <paramref name="worktreePath"/> is a real directory (worktree
    /// mode, the segment <see cref="GitWorktreeProvider.Integrate"/> commits), else the plan workspace
    /// (serial mode) — so actions/guardrails reference the workspace uniformly across modes.
    /// </summary>
    private IReadOnlyDictionary<string, string> BuildEnvironment(
        TaskNode task,
        int attempt,
        string logDir,
        string snapshotPath,
        string fragmentOutPath,
        string? previousFeedbackPath,
        string worktreePath = "",
        string? stagingDir = null)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GUARDRAILS_PLAN_DIR"] = _plan.PlanDirectory,
            ["GUARDRAILS_TASK_ID"] = task.Id,
            ["GUARDRAILS_TASK_DIR"] = task.Directory,
            ["GUARDRAILS_ATTEMPT"] = attempt.ToString(),
            ["GUARDRAILS_STATE_IN"] = snapshotPath,
            ["GUARDRAILS_STATE_OUT"] = fragmentOutPath,
            ["GUARDRAILS_LOG_DIR"] = logDir
        };

        // GUARDRAILS_WORKSPACE = the effective workspace in BOTH modes: the segment worktree when real
        // (worktree mode), else the plan workspace (serial mode). Set in serial too so a guardrail/action
        // references the workspace uniformly — and so a stagingOutputs move (which lands under the
        // effective workspace) is found by a guardrail checking $GUARDRAILS_WORKSPACE/<to> regardless of
        // mode (#130: the serial gap that failed Linux/macOS CI while Windows's Join-Path masked it).
        env["GUARDRAILS_WORKSPACE"] = !string.IsNullOrEmpty(worktreePath) && Directory.Exists(worktreePath)
            ? worktreePath
            : _plan.Workspace;

        // Staging dir (§3.5): action env only, only when the task declares stagingOutputs. The
        // guardrail env is derived from this action env, so BuildGuardrailEnvironment removes it
        // (guardrails verify the real .claude/ path, not the deleted pre-move scaffolding).
        if (stagingDir is not null)
        {
            env["GUARDRAILS_STAGING_DIR"] = stagingDir;
        }

        if (previousFeedbackPath is not null)
        {
            env["GUARDRAILS_FEEDBACK"] = previousFeedbackPath;
        }

        foreach (KeyValuePair<string, string> extra in task.Action.Env)
        {
            env[extra.Key] = extra.Value;
        }

        return env;
    }

    /// <summary>
    /// The §5.1 env-var contract for a GUARDRAIL process: the action env minus
    /// <c>GUARDRAILS_STATE_OUT</c>, plus the action-output pointers.
    /// <para>
    /// The <c>Remove</c> calls below are only meaningful because
    /// <see cref="ProcessRunner.ApplyEnvironment"/> makes the returned dictionary the child's COMPLETE
    /// view of the <c>GUARDRAILS_*</c> namespace (issue #442). Before that, they merely withheld a key
    /// from the overlay, which a harness process carrying its own <c>GUARDRAILS_STATE_OUT</c> then
    /// handed to the guardrail child by plain inheritance anyway.
    /// </para>
    /// </summary>
    private static IReadOnlyDictionary<string, string> BuildGuardrailEnvironment(
        IReadOnlyDictionary<string, string> actionEnv,
        string logDir,
        string fragmentOutPath)
    {
        var env = new Dictionary<string, string>(actionEnv, StringComparer.Ordinal);
        env.Remove("GUARDRAILS_STATE_OUT");

        // §3.5: GUARDRAILS_STAGING_DIR is absent for guardrails — by the time guardrails run, the move
        // has happened and the real .claude/ artifact is the thing to verify; a guardrail reading the
        // staging dir would inspect pre-move scaffolding (already deleted), an anti-pattern.
        env.Remove("GUARDRAILS_STAGING_DIR");

        env["GUARDRAILS_ACTION_STDOUT"] = Path.Combine(logDir, "action-stdout.log");
        env["GUARDRAILS_ACTION_STDERR"] = Path.Combine(logDir, "action-stderr.log");
        env["GUARDRAILS_ACTION_RESULT"] = Path.Combine(logDir, "action-result.json");

        if (File.Exists(fragmentOutPath))
        {
            env["GUARDRAILS_STATE_FRAGMENT"] = fragmentOutPath;
        }

        return env;
    }

    private static string ActionKindLabel(TaskNode task) =>
        task.Action.Kind == ActionKind.Prompt ? "prompt" : "script";

    /// <summary>
    /// The process <b>cwd</b> for an action/guardrail (SSOT §5.1) — the EFFECTIVE workspace, so the
    /// cwd matches <c>GUARDRAILS_WORKSPACE</c> and <see cref="EffectiveWorkspace"/> in BOTH modes
    /// (issue #134). In worktree mode (a real git segment) this is the task's isolated SEGMENT
    /// worktree, so files the action writes <i>relative to its cwd</i> — not only via
    /// <c>$GUARDRAILS_WORKSPACE</c> — land in the segment that <see cref="GitWorktreeProvider.Integrate"/>
    /// commits; in serial shared-workspace mode it is the plan <see cref="PlanDefinition.Workspace"/>
    /// (byte-identical to before).
    /// <para>
    /// A <c>WorkingDirectory</c> override is — per SSOT §5.1 — relative to the plan dir. In SERIAL
    /// mode the plan dir is the main checkout's plan dir (byte-identical to before). In WORKTREE mode
    /// the plan folder physically lives <i>inside</i> the segment (it is committed in the repo), so the
    /// override resolves relative to the SEGMENT's copy of the plan dir (issue #135) — otherwise an
    /// override-using task's cwd would escape into the user's main checkout, the same write-escape
    /// class as #134. <c>GUARDRAILS_PLAN_DIR</c> and the prompt-runner <c>--add-dir</c> grant remain
    /// anchored to the MAIN checkout (harness-owned state I/O lives there, #134) — this redirect is
    /// purely the process <b>cwd</b>.
    /// </para>
    /// </summary>
    private string ResolveWorkingDirectory(TaskNode task, WorktreeHandle worktree)
    {
        if (string.IsNullOrWhiteSpace(task.Action.WorkingDirectory))
        {
            return EffectiveWorkspace(worktree);
        }

        string mainCheckoutAnchor = Path.GetFullPath(
            Path.Combine(_plan.PlanDirectory, task.Action.WorkingDirectory));

        // Serial mode (no real git segment): anchor at the main-checkout plan dir, byte-identical to
        // before. Only worktree mode redirects the override into the segment.
        if (!IsRealGitSegment(worktree))
        {
            return mainCheckoutAnchor;
        }

        // Worktree mode: re-anchor the override under the segment's copy of the plan dir. The plan dir
        // lives at <workspace>/<rel> in the main checkout; its segment twin is at <segment>/<rel>.
        // Canonicalize both endpoints (#135 edge 1) so GetRelativePath compares like-for-like — without
        // it a symlinked TEMP root (macOS /var → /private/var, and the symlinked CI temp dirs) can make
        // a genuinely-nested plan dir look like it escapes the workspace and emit a spurious "..".
        string canonicalWorkspace = Canonicalize(_plan.Workspace);
        string canonicalPlanDir = Canonicalize(_plan.PlanDirectory);
        string relPlanFromWorkspace = Path.GetRelativePath(canonicalWorkspace, canonicalPlanDir);

        // Edge 2: the plan dir is NOT under the workspace (rel escapes — starts with ".." or is rooted).
        // Worktree isolation of the override cannot be expressed (there is no segment twin of a plan dir
        // that lives outside the checked-out tree), so fall back to the main-checkout anchor rather than
        // fabricate a broken segment path. Normal plans nest the plan folder inside the repo (under the
        // workspace), so this is the abnormal case.
        if (EscapesBase(relPlanFromWorkspace))
        {
            return mainCheckoutAnchor;
        }

        // Re-anchor: <segment>/<rel-plan-dir>/<override>. Path.GetFullPath normalizes any ".."/subdirs
        // in the override (edge 3) — an override like "../sibling" that resolves OUTSIDE the segment is
        // a misconfiguration we resolve rather than crash on; containment is not hard-enforced here.
        string segmentPlanDir = Path.Combine(worktree.WorktreePath, relPlanFromWorkspace);
        return Path.GetFullPath(Path.Combine(segmentPlanDir, task.Action.WorkingDirectory));
    }

    /// <summary>
    /// Canonicalize a directory path for a like-for-like <see cref="Path.GetRelativePath"/> comparison
    /// (#135 edge 1) — full-path normalization plus SYMLINK resolution, so a symlinked TEMP/CI root
    /// (macOS <c>/var</c> → <c>/private/var</c>) cannot make a genuinely-nested plan dir look like it
    /// escapes the workspace and emit a spurious <c>".."</c>. Best-effort: a missing path or a resolve
    /// failure degrades to the <see cref="Path.GetFullPath"/> form, never throws.
    /// </summary>
    /// <remarks>
    /// Issue #452: this used to call <see cref="Directory.ResolveLinkTarget"/> on the path itself, which
    /// resolves the FINAL SEGMENT only and returns null when that segment is not a link — so for
    /// <c>/var/folders/…/workspace</c> it resolved nothing at all, because the link is <c>/var</c>, several
    /// segments up. <see cref="RealPath.Resolve"/> walks every segment, which is what the comment above has
    /// always claimed.
    /// </remarks>
    private static string Canonicalize(string path) => RealPath.Resolve(path);

    /// <summary>
    /// True when a relative path produced by <see cref="Path.GetRelativePath"/> does NOT stay within
    /// its base: it climbs out (a leading <c>..</c> segment) or came back rooted (the two paths share
    /// no common root, e.g. different drives on Windows). Such a path cannot be re-anchored under the
    /// segment (#135 edge 2).
    /// </summary>
    private static bool EscapesBase(string relativePath) =>
        Path.IsPathRooted(relativePath)
        || relativePath == ".."
        || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        || relativePath.StartsWith("../", StringComparison.Ordinal);

    /// <summary>
    /// The DEFAULT cwd resolution for <see cref="RevalidateAsync"/> (issue #102): the plan
    /// <see cref="PlanDefinition.Workspace"/> where a human's in-place fix lives, or the task's declared
    /// <c>workingDirectory</c> resolved against the plan folder.
    /// <para>
    /// This is no longer the only case (issue #456). The CLI once refused worktree mode outright; it now
    /// allows it for a task whose work is ALREADY integrated on the plan branch — where the fix was never
    /// in the operator's checkout — and supplies that tree as <c>workspaceOverride</c>, bypassing this
    /// resolver entirely. Note the second branch below resolves against
    /// <see cref="PlanDefinition.PlanDirectory"/>, which sits OUTSIDE any worktree: that is why the CLI
    /// keeps refusing a worktree-mode revalidate for a task declaring <c>workingDirectory</c>, rather than
    /// silently verifying in the wrong tree.
    /// </para>
    /// </summary>
    private string ResolveRevalidateWorkingDirectory(TaskNode task)
    {
        if (string.IsNullOrWhiteSpace(task.Action.WorkingDirectory))
        {
            return _plan.Workspace;
        }

        return Path.GetFullPath(Path.Combine(_plan.PlanDirectory, task.Action.WorkingDirectory));
    }

    /// <summary>
    /// The EFFECTIVE workspace for staging (SSOT §3.5): the task's isolated SEGMENT worktree in
    /// worktree mode (a real git segment), else the plan <see cref="PlanDefinition.Workspace"/> in
    /// serial shared-workspace mode. This is the tree the action's writes land in and that
    /// <c>Integrate</c> commits — so staging and the move are both rooted here, never in the user's
    /// checkout in worktree mode.
    /// </summary>
    private string EffectiveWorkspace(WorktreeHandle worktree) =>
        IsRealGitSegment(worktree) ? worktree.WorktreePath : _plan.Workspace;

    /// <summary>The per-task staging root <c>&lt;workspace&gt;/.guardrails-staging/&lt;task-id&gt;/</c> (§3.5).</summary>
    private static string StagingDirFor(string effectiveWorkspace, string taskId) =>
        Path.Combine(effectiveWorkspace, ".guardrails-staging", taskId);

    /// <summary>
    /// Best-effort delete of the per-task staging tree (§3.5 rollback). Used on the retry path for a
    /// failed action whose move never ran; a delete failure is swallowed (the next attempt's
    /// pre-create + the segment reset/clean sweep any residue).
    /// </summary>
    private static void ClearStagingTree(string effectiveWorkspace, string taskId)
    {
        string stagingDir = StagingDirFor(effectiveWorkspace, taskId);
        try
        {
            if (Directory.Exists(stagingDir))
            {
                Io.SafeDelete.DeleteDirectory(stagingDir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Swallowed: the next attempt re-creates the dir and the F2 reset cleans the segment.
        }
    }

    /// <summary>
    /// Combine the task's declared <c>writeScope</c> with the <c>stagingOutputs</c> <c>to</c>
    /// destinations, which are IMPLICITLY in-scope (SSOT §3.4/§3.5): a staging task must not have to
    /// also list its <c>.claude/</c> destinations in <c>writeScope</c>. Each <c>to</c> is added as a
    /// glob (a trailing-slash directory <c>to</c> becomes <c>&lt;to&gt;**</c> so the moved subtree is
    /// covered). The original <c>declaredScope</c> is returned unchanged when there are no staging
    /// outputs, so a non-staging task's check is byte-for-byte identical to before.
    /// </summary>
    private static IReadOnlyList<string> WithImplicitStagingScope(
        IReadOnlyList<string> declaredScope,
        IReadOnlyList<StagingOutput>? stagingOutputs)
    {
        if (stagingOutputs is not { Count: > 0 } outputs)
        {
            return declaredScope;
        }

        var combined = new List<string>(declaredScope);
        foreach (StagingOutput entry in outputs)
        {
            string to = entry.To.Replace('\\', '/');
            // A directory-shaped 'to' ("foo/") covers its whole moved subtree → "foo/**"; a file 'to'
            // is the literal path. Also implicitly cover the staging prefix itself (deleted before the
            // diff, so it nets to zero, but listing it is harmless and self-documenting).
            combined.Add(to.EndsWith('/') ? to + "**" : to);
        }

        combined.Add(".guardrails-staging/**");
        return combined;
    }

    private TimeSpan ResolveTimeout(TaskNode task, int? narrowest)
    {
        int seconds = narrowest
            ?? task.TimeoutSeconds
            ?? _plan.Config.DefaultTimeoutSeconds;
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// The timeout-extension factor for the current attempt given how many prior attempts timed out
    /// (issue #119): 1× on the first attempt, growing 1.5× per prior timeout, capped at 4× so a
    /// genuinely heavy task gets the wall-clock it demonstrably needs without unbounded growth. A
    /// non-timeout failure does not extend the clock (it would not help).
    /// </summary>
    internal static double TimeoutMultiplierFor(int priorTimeouts) =>
        Math.Min(Math.Pow(1.5, Math.Max(priorTimeouts, 0)), 4.0);

    /// <summary>
    /// #817 review W3: the SECOND consecutive attempt under context pressure — this one diagnosed as context thrash, the one
    /// before it thrash or #800's context exhaustion — settles needs-human with the operator's levers, the #800 shape. The
    /// same window will not converge on a third try, and a thrash attempt's frozen budget would otherwise repeat it until
    /// the retries run out (the #817 dogfood attempt alone ran nine hours).
    /// </summary>
    private AttemptResult SettleRepeatedContextThrash(
        TaskNode task, WorktreeHandle worktree, int attemptNumber, DateTimeOffset startedAt, string relativeLogDir,
        string logDir, ActionRun action, ContextThrash thrash, PromptRunnerConfig? block,
        Journal.AttemptProvenance? provenance, IReadOnlyList<string>? enforcedWriteScope)
    {
        string levers = RetryPolicy.ContextLevers(block);
        var feedback = new StringBuilder();
        feedback.Append($"# Task '{task.Id}' halted: its context ran out twice in a row\n\n");
        feedback.Append($"Task: {task.Description}\n\n");
        feedback.Append($"{action.FailureSummary}\n\n");
        feedback.Append(
            $"This attempt was CONTEXT THRASH ({thrash.Describe()}), and the attempt before it also ran out of context. " +
            "A third try under the same window is unlikely to converge. " + levers + "\n");

        // #817 review W2 (re-review NIT): an error keeps the runner's own feedback (result text, refused calls) here too.
        if (thrash.Kind == PromptFailureKind.Error && action.FailureFeedback is { } runnerFeedback)
        {
            feedback.Append('\n').Append(runnerFeedback);
        }

        if (TryStashEscalatingAttempt(task, worktree, attemptNumber, enforcedWriteScope ?? []) is { } salvage)
        {
            RetryPolicy.AppendSalvageSection(feedback, salvage, SalvageFraming.Escalation);
        }

        AttemptOutcome outcome = action.FailureKind switch
        {
            PromptFailureKind.Timeout => AttemptOutcome.Timeout,
            PromptFailureKind.MaxTurns => AttemptOutcome.MaxTurns,
            _ => action.TimedOut ? AttemptOutcome.Timeout : AttemptOutcome.ActionFailed
        };

        return _journaler.FailedAttempt(
            task, attemptNumber, startedAt, relativeLogDir, logDir, feedback.ToString(), isFinal: true, outcome,
            new TaskResult
            {
                TaskId = task.Id,
                Outcome = TaskOutcome.NeedsHuman,
                ActionExitCode = action.ExitCode,
                Summary = $"{ActionFailureCause(action with { ContextManagement = null })} — CONTEXT THRASH " +
                          $"({thrash.Describe()}); not retried — the second consecutive attempt that ran out of context. {levers}"
            },
            costUsd: action.CostUsd, usage: action.Usage, provenance: provenance, turns: action.Turns,
            segments: AttemptJournaler.SegmentsFor(action)) with { ContextThrash = true };
    }

    /// <summary>
    /// WHY a failed action stopped, in the words the attempt summary uses (#798) — the head of that summary, and
    /// the whole of <c>action-result.json</c>'s <c>summary</c> for a failed prompt action. A max-turns stop names
    /// the turn budget and an output-cap stop names the cap, rather than leaving the reader a synthesized exit code.
    /// </summary>
    internal static string ActionFailureCause(ActionRun action)
    {
        string cause = action.FailureKind switch
        {
            PromptFailureKind.OutputCap => "response truncated at the output-token cap",
            PromptFailureKind.MaxTurns => $"{action.FailureSummary} — ran out of turns mid-progress",
            _ => action.FailureSummary
        };

        // #811: a failed compaction is named on the attempt summary (and action-result.json), whatever the kind — except
        // a context-exhausted stop (#800), whose own summary already says what happened to the context.
        return action.ContextManagement is { } context && action.FailureKind != PromptFailureKind.ContextExhausted
            ? $"{cause} — {context.Describe()}"
            : cause;
    }

    /// <summary>
    /// <c>action-result.json</c>'s <c>summary</c> for this action (#798), or null to keep the process-shaped
    /// default (<c>ok</c> / <c>exited N</c> / <c>timed out</c>). A PROMPT action's exit code is synthesized — 1 for
    /// every failure — so <c>exited 1</c> said nothing about a max-turns stop the journal records as
    /// <c>max-turns</c>; a failed prompt action therefore carries <see cref="ActionFailureCause"/>, with a timeout
    /// named as one when the runner's own text does not. A script's exit code is real, so it keeps the default.
    /// </summary>
    internal static string? ActionResultSummary(TaskNode task, ActionRun action)
    {
        if (action.Succeeded || task.Action.Kind != ActionKind.Prompt)
        {
            return null;
        }

        string cause = ActionFailureCause(action);
        return action.FailureKind == PromptFailureKind.Timeout
            && !cause.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                ? $"timed out — {cause}"
                : cause;
    }

    /// <summary>
    /// The turn-budget-extension factor for the current attempt given how many prior attempts hit the
    /// max-turns cap (issue #129 / #94): 1× on the first attempt, growing 1.5× per prior max-turns
    /// exhaustion, capped at 4× — the same shape and cap as <see cref="TimeoutMultiplierFor"/>. A
    /// genuinely turn-expensive task (an unfamiliar-SDK discovery task) is given the turn headroom it
    /// demonstrably needs without unbounded growth. A non-max-turns failure does not raise the budget.
    /// </summary>
    internal static double MaxTurnsMultiplierFor(int priorMaxTurns) =>
        Math.Min(Math.Pow(1.5, Math.Max(priorMaxTurns, 0)), 4.0);
}
