using Guardrails.Core.Journal;
using Guardrails.Core.Execution;
using Guardrails.Core.Model;

namespace Guardrails.Cli.Ui;

/// <summary>
/// A decorator <see cref="IRunObserver"/> that keeps the DURING-RUN static log site
/// (<c>logs/&lt;runId&gt;/index.html</c> + per-task pages) up to date as the run proceeds (issue #141
/// item 2). It WRAPS the real observer (live <see cref="LiveRunObserver"/> or
/// <see cref="ConsoleRunObserver"/>), forwards every event verbatim, and AFTER forwarding rewrites
/// the site through <see cref="LogSiteRenderer"/>:
/// <list type="bullet">
///   <item>On <see cref="TaskStarting"/> a task flips pending → running and the index is rewritten —
///     a running task links to the LIVE server (a click tails it) when a server is up, else plain text.</item>
///   <item>On <see cref="TaskFinished"/> a task flips to its settled status, its static page is written
///     (<see cref="LogSiteRenderer.WriteTaskPageIfHasAttempts"/>), and the index is rewritten — a
///     settled task with attempts on disk now links to its static page.</item>
/// </list>
///
/// <para>The index always carries the in-place live poll (<c>includeRefresh:true</c>) so a SERVED view
/// updates itself as it is rewritten, and stops on its own when the run settles or the poll fails
/// (issue #543 — it replaced a <c>meta refresh</c> that could never stop by itself); the DURABLE
/// final/<c>--export</c> index (no poll, all-static) is written separately by the run's end-of-run
/// path, NOT here.</para>
///
/// <para>The renderer writes atomically, so a browser never reads a torn file. This decorator's own
/// status map is the only shared mutable state, and M4 worker threads call in concurrently, so all
/// access to it — and the write that projects from it — is serialised under one lock. Renders are
/// best-effort: a render failure (e.g. a transient file lock) is swallowed so a UX nicety never
/// flips a task's outcome or aborts the run.</para>
/// </summary>
public sealed class OnTheFlyLogSiteObserver : IRunObserver
{
    private readonly IRunObserver _inner;
    private readonly string _logsRoot;
    private readonly string _runId;
    private readonly Func<string, string?>? _liveUrlForTask;

    // The run's live run view (its log server's root URL), or null when there is no server (issue #714). The
    // during-run pages' offline notices link it, since a page opened as a file cannot discover the port.
    private readonly string? _liveRunUrl;

    // The plan this site renders. MUTABLE since #404 and read/written only under _gate: a wave the run
    // LOADED as an empty JIT stub acquires its real tasks at the barrier, and until it does, a spliced task
    // is never a row on the plan index (_tasks), its wave page renders the run-start zero-task WaveNode
    // (_waves / _wavesByDir), and its own static page is never written at all — TaskFinished guards on
    // _tasksById before calling WriteTaskPageIfHasAttempts. That last one is why this cannot be a follow-up
    // to the live-table splice: the moment a spliced task gets a table row it also gets a `logs` link, and
    // without this it points at a page nobody wrote (design 37 §0.1).
    private IReadOnlyList<TaskNode> _tasks;
    private IReadOnlyList<WaveNode> _waves;
    private IReadOnlyDictionary<string, TaskNode> _tasksById;

    // Per-task status word, seeded "pending". Mutated and projected under one lock — events arrive
    // from concurrent M4 workers, and the index render reads the whole map, so the two must not race.
    private readonly object _gate = new();

    /// <summary>
    /// The terminal-gate phase as the EVENTS reported it — null until the gate starts (issue #625).
    ///
    /// <para>Built from the events rather than read back from <c>run.json</c>, deliberately. The harness
    /// owns that file; a renderer that re-read it would be a second reader that can disagree with the run it
    /// is describing, and the whole defect being fixed here is a surface saying something the run does not.
    /// <c>PlanHash</c> is left empty for the same reason — it is the journal's to state, not this
    /// surface's.</para>
    /// </summary>
    private PlanGuardrailsSection? _terminalGate;
    private readonly Dictionary<string, string> _statusByTask;

    // Per-task needs-human CLAIM (issue #485), populated only when a task settles with one. Kept beside
    // _statusByTask and under the SAME lock — one snapshot feeds one render, so a cell can never show a
    // status from one event and a claim from another. No new lock, no new mutable observer state beyond
    // this map, and nothing is written during the Spectre Live region (#145/#372).
    private readonly Dictionary<string, string?> _claimByTask = new(StringComparer.Ordinal);

    // The in-flight JIT breakdown (issue #469). No task event fires during it, so the site must render on a
    // CLOCK or the wave page sits frozen for up to 30 minutes. One timer for the phase's duration, disposed
    // the moment it settles; guarded by the same _gate as everything else, and nothing is written to the
    // console at all (this decorator never touches the Spectre live region).
    private Dictionary<string, WaveNode> _wavesByDir;
    private readonly HashSet<string> _phaseWaves = new(StringComparer.Ordinal);

    // The SETTLED breakdown panel per wave, remembered so RenderIndex can keep rendering it after #404's
    // splice hands the wave back (design 37 §5.6 detail 1). LogSiteRenderer.BreakdownPanel returns null for
    // a wave that HAS tasks when it is given no decisions[] — which is exactly the during-run case here — so
    // without this the spliced wave's page would silently lose its breakdown provenance the moment it gained
    // task rows. The post-run static write derives the same panel from durable decisions[] and is unaffected.
    private readonly Dictionary<string, LogSiteRenderer.PhasePanel> _settledPhasePanels =
        new(StringComparer.Ordinal);

    private Timer? _phaseTimer;
    private WaveBreakdownContext? _phaseContext;
    private DateTimeOffset _phaseSince;

    /// <summary>
    /// During-run re-render cadence for the breakdown's wave page. Deliberately slower than the 2s probe:
    /// <c>RenderIndex()</c> rewrites the plan index AND every wave index on each call, which over a
    /// 30-minute breakdown would be ~720 writes for information that has not changed. Only the AFFECTED
    /// wave's page is rewritten on this clock; the plan index is rewritten once at start and once at finish.
    /// </summary>
    public const int PhaseRenderIntervalSeconds = 5;

    /// <param name="inner">The real observer every event is forwarded to (live or console).</param>
    /// <param name="logsRoot">The run's <c>logs/&lt;runId&gt;/</c> tree the site is written into.</param>
    /// <param name="runId">The run id (titles the rendered index).</param>
    /// <param name="tasks">The plan's tasks, in plan order — the rows of the index.</param>
    /// <param name="liveUrlForTask">
    /// Resolver mapping a task id to its live-server URL, or null when no server is up. A RUNNING task
    /// links to this URL (a click tails it) when non-null; null = the running task is plain text.
    /// </param>
    /// <param name="waves">
    /// The plan's waves (SSOT §14), or null/empty for a FLAT plan. When non-empty, each wave's own
    /// <c>&lt;waveDir&gt;/index.html</c> (issue #380) is rewritten alongside the plan index on every event,
    /// and the plan index gains a wave drill-down nav. Empty ⇒ no wave index, plan index unchanged.
    /// </param>
    /// <param name="liveRunUrl">
    /// The run's live run view (its log server's root URL), or null when no server is up (issue #714). Every
    /// during-run page's offline notice links it; with null the notice names <c>guardrails logs</c> instead.
    /// </param>
    public OnTheFlyLogSiteObserver(
        IRunObserver inner,
        string logsRoot,
        string runId,
        IReadOnlyList<TaskNode> tasks,
        Func<string, string?>? liveUrlForTask,
        string? liveRunUrl,
        IReadOnlyList<WaveNode>? waves = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _logsRoot = logsRoot;
        _runId = runId;
        _tasks = tasks;
        _waves = waves ?? Array.Empty<WaveNode>();
        _wavesByDir = _waves.ToDictionary(w => w.Dir, StringComparer.Ordinal);
        _tasksById = tasks.ToDictionary(t => t.Id, StringComparer.Ordinal);
        _liveUrlForTask = liveUrlForTask;
        _liveRunUrl = liveRunUrl;
        _statusByTask = tasks.ToDictionary(
            t => t.Id, _ => LogSiteRenderer.StatusText(Core.Journal.TaskStatus.Pending), StringComparer.Ordinal);
    }

    /// <summary>
    /// Write the initial all-pending index at run start (every task pending, plain text), so the "all
    /// tasks" page exists and is browsable the moment the run begins. Best-effort. Delegates to the
    /// static <see cref="WriteInitialIndex(string, string, IReadOnlyList{TaskNode}, Func{string, string?}, string?, IReadOnlyList{WaveNode})"/>.
    /// </summary>
    public void WriteInitialIndex()
    {
        IReadOnlyList<TaskNode> tasks;
        IReadOnlyList<WaveNode> waves;
        lock (_gate)
        {
            // Under the gate for the same reason RenderIndex is: #404 replaces both wholesale mid-run. This
            // one only ever runs at run start, but reading spliceable state outside the gate anywhere in
            // this file would make the discipline a coincidence rather than a rule.
            tasks = _tasks;
            waves = _waves;
        }

        WriteInitialIndex(_logsRoot, _runId, tasks, _liveUrlForTask, _liveRunUrl, waves);
    }

    /// <summary>
    /// Write the initial all-pending index (every task <c>pending</c>, plain link, with the during-run
    /// meta-refresh) WITHOUT an observer instance, so the live path can write it — and print the
    /// link to it — BEFORE constructing <see cref="LiveRunObserver"/> (which starts the Spectre
    /// <c>AnsiConsole.Live</c> region in its ctor). Any console write into an active Live region
    /// corrupts the table, so the initial index + its static-index link must be emitted first (#145
    /// Bug 1). Best-effort: a render failure is swallowed (a UX nicety never aborts the run).
    /// </summary>
    /// <param name="logsRoot">The run's <c>logs/&lt;runId&gt;/</c> tree the index is written into.</param>
    /// <param name="runId">The run id (titles the rendered index).</param>
    /// <param name="tasks">The plan's tasks, in plan order — the rows of the index.</param>
    /// <param name="liveUrlForTask">Unused at the all-pending start (no task is running yet); accepted
    /// so the static signature matches the instance's link-resolution surface for callers.</param>
    /// <param name="waves">The plan's waves (issue #380), or null/empty for a FLAT plan — each wave's own
    /// all-pending <c>&lt;waveDir&gt;/index.html</c> is seeded too so a wave page is browsable from run start.</param>
    /// <param name="liveRunUrl">The run's live run view, or null when no server is up (issue #714).
    /// <c>RunCommand.OpenRunSurfacesAsync</c> writes this page before the observer chain exists, so the offline
    /// notice's link has to come in here.</param>
    public static void WriteInitialIndex(
        string logsRoot,
        string runId,
        IReadOnlyList<TaskNode> tasks,
        Func<string, string?>? liveUrlForTask,
        string? liveRunUrl,
        IReadOnlyList<WaveNode>? waves = null)
    {
        _ = liveUrlForTask; // no task is running at the all-pending start, so no live link is resolved yet
        string pending = LogSiteRenderer.StatusText(Core.Journal.TaskStatus.Pending);
        IReadOnlyList<WaveNode> waveList = waves ?? Array.Empty<WaveNode>();
        TryRender(() => LogSiteRenderer.WriteIndex(
            logsRoot,
            runId,
            tasks,
            statusResolver: _ => pending,
            linkResolver: _ => LogSiteRenderer.IndexLink.Plain,
            includeRefresh: true,
            waves: waveList,
            liveRunUrl: liveRunUrl));

        // Seed each wave's own all-pending index (issue #380) so a wave page exists from run start. A wave
        // with no tasks leads with the PENDING phase panel (issue #469) — before it, an unauthored wave's
        // page was an unexplained empty table from the first frame.
        foreach (WaveNode wave in waveList)
        {
            WaveNode w = wave;
            TryRender(() => LogSiteRenderer.WriteWaveIndex(
                logsRoot,
                runId,
                w,
                statusResolver: _ => pending,
                linkResolver: _ => LogSiteRenderer.IndexLink.Plain,
                includeRefresh: true,
                phase: LogSiteRenderer.BreakdownPanel(logsRoot, w, decisions: null),
                liveRunUrl: liveRunUrl));
        }
    }

    public void TaskStarting(TaskNode task)
    {
        _inner.TaskStarting(task);
        SetStatus(task.Id, LogSiteRenderer.StatusText(Core.Journal.TaskStatus.Running));
        RenderIndex();
    }

    public void AttemptStarting(TaskNode task, int attempt, int budget, int attemptNumber) =>
        _inner.AttemptStarting(task, attempt, budget, attemptNumber);

    public void GuardrailFinished(TaskNode task, GuardrailResult result) =>
        _inner.GuardrailFinished(task, result);

    public void TaskFinished(TaskResult result)
    {
        _inner.TaskFinished(result);
        string status = StatusWord(result.Outcome);
        string? claim = NeedsHumanKinds.Parse(result.NeedsHumanKind);
        SetStatus(result.TaskId, status, claim);

        // Write the finished task's static page so the index's link to it (and the terminal's
        // post-mortem link, #141 item 1) resolves to a rendered page, not a 404. Resolved under the gate:
        // for a JIT-spliced task this map only contains it because WaveBreakdownFinished replaced it, and
        // reading a stale one here is precisely the #372/#404 "link to a page nobody wrote" defect.
        TaskNode? task;
        lock (_gate)
        {
            _tasksById.TryGetValue(result.TaskId, out task);
        }

        if (task is not null)
        {
            TaskNode settled = task;
            TryRender(() => LogSiteRenderer.WriteTaskPageIfHasAttempts(_logsRoot, settled, status, claim));
        }

        RenderIndex();
    }

    public void PlanHashMismatch(string previousPlanHash) => _inner.PlanHashMismatch(previousPlanHash);

    public void DecisionRecorded(DecisionEntry entry) => _inner.DecisionRecorded(entry);

    public void ParallelismClampedNoProvider(int requested) => _inner.ParallelismClampedNoProvider(requested);

    // #229 §6.5: forwarded EXPLICITLY. The interface default is an empty body, so a decorator that
    // simply omits this swallows the run-start advisory with no trace at all — and this decorator is
    // in BOTH chains, so the omission would hide it in every mode.
    public void VerifierAdvisoryFound(string taskId, string finding) => _inner.VerifierAdvisoryFound(taskId, finding);

    // #349: forwarded EXPLICITLY, and unchanged — the pair was folded ONCE at the attempt, so re-deriving
    // or reformatting it here would make this a second owner of the rule. The interface default is an empty
    // body, so omitting it swallows the attempt-model disclosure in every mode (the VerifierAdvisoryFound
    // lesson again). `requestedModel` is written only when the two differ, so passing null through AS null
    // is what keeps its presence meaningful.
    public void AttemptModelResolved(TaskNode task, int attempt, string model, string? requestedModel) =>
        _inner.AttemptModelResolved(task, attempt, model, requestedModel);

    // #524: forwarded EXPLICITLY, verbatim, for exactly the reason above — the interface default is an
    // empty body, so omitting this compiles cleanly and drops the LAUNCH-time route disclosure in every
    // mode. Every argument passes through untouched: `runner` and `model` are both `string`, so a
    // transposition would compile and name the model id where the promptRunners block belongs, and
    // `requestedTier` is written only when a §6.2 climb moved the rung, so nulling it here would erase
    // the climb signal forever. This observer does not ACT on it: the route an attempt took is not a
    // log-site artifact, so it forwards and nothing else.
    public void AttemptRouteResolved(
        TaskNode task, int attempt, string runner, string model, string? tier, string? requestedTier) =>
        _inner.AttemptRouteResolved(task, attempt, runner, model, tier, requestedTier);

    // Forwarded EXPLICITLY, verbatim — the interface default is an empty body, so omitting this compiles
    // cleanly and drops the per-attempt outcome in every mode (the VerifierAdvisoryFound lesson again).
    // This observer does not ACT on it: an attempt's outcome is not a log-site artifact, so it forwards
    // and nothing else.
    public void AttemptFinished(TaskNode task, Core.Journal.AttemptRecord record) =>
        _inner.AttemptFinished(task, record);

    /// <inheritdoc/>
    public void RunFinished(int? exitCode, string? faultKind) => _inner.RunFinished(exitCode, faultKind);

    public void OverwatchNoVerdict(string taskId, string reason) => _inner.OverwatchNoVerdict(taskId, reason);

    public void CleanupFailed(string owner, Exception error) => _inner.CleanupFailed(owner, error);

    public void PromptPaused(TaskNode task, string reason, TimeSpan backoff, int pauseCount) =>
        _inner.PromptPaused(task, reason, backoff, pauseCount);

    public void OutOfScopeStripped(TaskNode task, IReadOnlyList<WriteScopeOffense> stripped) =>
        _inner.OutOfScopeStripped(task, stripped);

    public void OutsideWritesFound(
        TaskNode task, int attempt, IReadOnlyList<Guardrails.Core.Journal.OutsideWrite> writes, IReadOnlyList<string> notChecked) =>
        _inner.OutsideWritesFound(task, attempt, writes, notChecked);

    /// <inheritdoc/>
    public void WriteScopeNotChecked(TaskNode task, int attempt, string reason) =>
        _inner.WriteScopeNotChecked(task, attempt, reason);

    public void InterruptedAttemptChangesFound(TaskNode task, IReadOnlyList<WriteScopeOffense> paths, string? patchPath) =>
        _inner.InterruptedAttemptChangesFound(task, paths, patchPath);

    public void WaveStarting(WaveNode wave, int index, int total) =>
        _inner.WaveStarting(wave, index, total);

    public void WaveFinished(WaveNode wave, Core.Journal.WaveStatus status, bool skipped) =>
        _inner.WaveFinished(wave, status, skipped);

    // #513: declared EXPLICITLY, not inherited. A default-method member a decorator does not declare is
    // swallowed here and never reaches the renderer behind it.
    public void WaveGateFinished(
        WaveNode wave, bool isEntryGate, IReadOnlyList<Core.Journal.PlanPreflightCheck> checks) =>
        _inner.WaveGateFinished(wave, isEntryGate, checks);

    // Design 40 §2 step 3 / design 41 §6: forwarded EXPLICITLY, verbatim — the interface default is an
    // empty body, so omitting this compiles cleanly and drops the supplied-resources announcement in every
    // mode (the VerifierAdvisoryFound lesson again). This observer does not ACT on it: a base-changed
    // announcement is not a log-site artifact, so it forwards and nothing else.
    public void SuppliedResourcesCommitted(IReadOnlyList<string> paths, string commit, string by) =>
        _inner.SuppliedResourcesCommitted(paths, commit, by);

    // Issue #722: forwarded EXPLICITLY, verbatim — an unforwarded call here would swallow the event in
    // every mode, and this decorator sits in both chains. It does not ACT on it: the site's per-task status
    // comes from the journal's vocabulary, and a task waiting on git has no journal status to render — the
    // durable record of the wait is events.jsonl, which the log server already serves.
    public void TaskWaitingOnWorktree(TaskNode task, string operation) =>
        _inner.TaskWaitingOnWorktree(task, operation);

    // #811: forwarded EXPLICITLY, verbatim — an unforwarded call would swallow the stall verdict in every mode. The
    // site does not ACT on it: the durable record is the attempt-stalled row in events.jsonl, which the log server serves.
    // #810: forwarded EXPLICITLY, verbatim; the log site does not change shape when the host sleeps.
    public void HostSlept(DateTimeOffset from, DateTimeOffset to, TimeSpan sleptFor, IReadOnlyList<string> inFlight) =>
        _inner.HostSlept(from, to, sleptFor, inFlight);

    public void AttemptStalled(
        TaskNode task, int attempt, TimeSpan bound, TimeSpan silentFor, int suspendsObserved,
        string? contextManagement, string? contextManagementDetail) =>
        _inner.AttemptStalled(task, attempt, bound, silentFor, suspendsObserved, contextManagement, contextManagementDetail);

    // Design 39 §5: forwarded EXPLICITLY, verbatim — the interface default is an empty body, so omitting
    // this compiles cleanly and drops the delivery announcement in every mode (the VerifierAdvisoryFound
    // lesson again). This observer does not ACT on it: a wave's delivery is not a log-site artifact, so it
    // forwards and nothing else.
    public void WaveDelivered(WaveNode wave, WaveDeliveredRecord delivery) =>
        _inner.WaveDelivered(wave, delivery);

    // --- the JIT breakdown phase (issue #469) -----------------------------------------------

    // Forwarded EXPLICITLY, and then ACTED on. The interface default is an empty body, so omitting these
    // would swallow the phase in every mode — this decorator is in both chains (the VerifierAdvisoryFound
    // lesson). Acting on it is what turns the wave page from a permanent dead end into the post-mortem.
    /// <summary>
    /// #625: re-render the index when the TERMINAL GATE starts, and again when it settles.
    ///
    /// <para>This observer regenerates the site on events, and the gate is not a task, so it raised none.
    /// The final write therefore landed as the last task went green and nothing scheduled another — the page
    /// froze showing all-green for the whole gate window (measured: 12 minutes on a whole-solution
    /// <c>dotnet test</c>), which is indistinguishable from a finished run. Two events and two re-renders
    /// close it.</para>
    /// </summary>
    public void TerminalGateStarting(IReadOnlyList<string> checkNames, DateTimeOffset startedAt)
    {
        _inner.TerminalGateStarting(checkNames, startedAt);

        lock (_gate)
        {
            _terminalGate = new PlanGuardrailsSection
            {
                Status = PlanPhaseStatus.Running,
                PlanHash = string.Empty,   // not this surface's business; the journal carries the real one
                StartedAt = startedAt,
                Checks = [.. checkNames.Select(n => new PlanPreflightCheck { Name = n, Passed = false })]
            };
        }

        RenderIndex();
    }

    public void TerminalGateFinished(bool passed, IReadOnlyList<string> failedNames)
    {
        _inner.TerminalGateFinished(passed, failedNames);

        lock (_gate)
        {
            var failed = new HashSet<string>(failedNames, StringComparer.Ordinal);
            IReadOnlyList<PlanPreflightCheck> checks = _terminalGate is null
                ? [.. failedNames.Select(n => new PlanPreflightCheck { Name = n, Passed = false })]
                : [.. _terminalGate.Checks.Select(c => c with { Passed = !failed.Contains(c.Name) })];

            _terminalGate = new PlanGuardrailsSection
            {
                Status = passed ? PlanPhaseStatus.Passed : PlanPhaseStatus.PlanGuardrailFailed,
                PlanHash = string.Empty,
                StartedAt = _terminalGate?.StartedAt,
                Checks = checks,
                FailedChecks = [.. failedNames.Select(n => new FailedGuardrail { Name = n, Reason = "failed" })]
            };
        }

        RenderIndex();
    }

    public void WaveBreakdownPaused(
        WaveBreakdownContext context, string reason, TimeSpan wait, int probe,
        DateTimeOffset? resetInstant, TimeSpan waitedSoFar) =>
        _inner.WaveBreakdownPaused(context, reason, wait, probe, resetInstant, waitedSoFar);

    public void WaveBreakdownStarting(WaveBreakdownContext context)
    {
        _inner.WaveBreakdownStarting(context);

        lock (_gate)
        {
            _phaseContext = context;
            _phaseSince = DateTimeOffset.UtcNow;
            _phaseWaves.Add(context.WaveDir);
            _phaseTimer?.Dispose();
            var interval = TimeSpan.FromSeconds(PhaseRenderIntervalSeconds);
            _phaseTimer = new Timer(_ => RenderPhasePage(), null, interval, interval);
        }

        RenderIndex(); // once at start, so the plan index's wave nav is not stale for half an hour
        RenderPhasePage();
    }

    public void WaveBreakdownFinished(
        WaveBreakdownContext context, TimeSpan elapsed, int authoredTaskCount, string? failureKind,
        WaveNode? authoredWave)
    {
        Timer? stopped;
        lock (_gate)
        {
            stopped = _phaseTimer;
            _phaseTimer = null;
            _phaseContext = null;
        }

        stopped?.Dispose();

        // Forward AFTER stopping the clock, so no re-render races the settled page.
        _inner.WaveBreakdownFinished(context, elapsed, authoredTaskCount, failureKind, authoredWave);

        BreakdownProgress.Snapshot snapshot = BreakdownProgress.Probe(
            context.TasksDirectory, context.StreamLogPath, context.IntentManifestPath, DateTimeOffset.UtcNow);
        LogSiteRenderer.PhasePanel settled = LogSiteRenderer.SettledBreakdownPanel(
            _logsRoot, context.WaveDir, failureKind, elapsed,
            BreakdownProgress.TerminalDetail(failureKind, snapshot));

        lock (_gate)
        {
            _settledPhasePanels[context.WaveDir] = settled;

            // #404, the same non-null test the live table splices on: authoredWave is handed on ONLY where
            // the run will PROCEED with the wave. On the halting path the wave keeps zero tasks and must
            // STAY in _phaseWaves — the settled phase panel is all there is to show, and RenderIndex would
            // otherwise re-assert "not yet authored" over it.
            if (authoredWave is not null)
            {
                (IReadOnlyList<TaskNode> tasks, IReadOnlyList<WaveNode> waves) =
                    LiveRunObserver.SpliceWave(_tasks, _waves, authoredWave);
                _tasks = tasks;
                _waves = waves;
                _tasksById = tasks.ToDictionary(t => t.Id, StringComparer.Ordinal);
                _wavesByDir = waves.ToDictionary(w => w.Dir, StringComparer.Ordinal);

                foreach (TaskNode task in authoredWave.Tasks)
                {
                    // Never clobber a status a spliced task already has: the harness dispatches the wave
                    // immediately, and this observer's own TaskStarting can land before the site catches up.
                    if (!_statusByTask.ContainsKey(task.Id))
                    {
                        _statusByTask[task.Id] = LogSiteRenderer.StatusText(Core.Journal.TaskStatus.Pending);
                    }
                }

                // Hand the wave's page back to RenderIndex. Without this it stays in _phaseWaves forever —
                // RenderIndex skips it, and the only other writer (WritePhasePage) is driven by a timer that
                // was just disposed — so the page FREEZES at this frame for the rest of the run.
                _phaseWaves.Remove(context.WaveDir);
            }
        }

        WritePhasePage(context.WaveDir, settled);
        RenderIndex();
    }

    /// <summary>
    /// Rewrite ONLY the breaking-down wave's page, with the running phase panel. The during-run page already
    /// carries a 2s <c>meta refresh</c>, so an open browser animates for free.
    /// </summary>
    private void RenderPhasePage()
    {
        WaveBreakdownContext? context;
        DateTimeOffset since;
        lock (_gate)
        {
            context = _phaseContext;
            since = _phaseSince;
        }

        if (context is null)
        {
            return;
        }

        // Probe outside the lock — filesystem latency must not block the event path.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        BreakdownProgress.Snapshot snapshot = BreakdownProgress.Probe(
            context.TasksDirectory, context.StreamLogPath, context.IntentManifestPath, now);
        LogSiteRenderer.PhasePanel panel = LogSiteRenderer.RunningBreakdownPanel(
            _logsRoot, context.WaveDir, now - since, context.Ceiling, BreakdownProgress.DetailMarkup(snapshot));

        lock (_gate)
        {
            if (!ReferenceEquals(_phaseContext, context))
            {
                return; // settled while we were probing
            }
        }

        WritePhasePage(context.WaveDir, panel);
    }

    /// <summary>
    /// Write ONE wave's page carrying <paramref name="panel"/>, from the current status snapshot. The plan
    /// index and every other wave page are deliberately untouched: nothing about them changes while a
    /// breakdown runs, and rewriting them on this clock would cost ~720 writes over a full ceiling.
    /// </summary>
    private void WritePhasePage(string waveDir, LogSiteRenderer.PhasePanel panel)
    {
        lock (_gate)
        {
            // Resolved INSIDE the gate: #404's splice replaces _wavesByDir wholesale, so a lookup outside it
            // could read the pre-splice map and write the zero-task wave over the spliced one.
            if (!_wavesByDir.TryGetValue(waveDir, out WaveNode? wave))
            {
                return;
            }

            var statuses = new Dictionary<string, string>(_statusByTask, StringComparer.Ordinal);
            var claims = new Dictionary<string, string?>(_claimByTask, StringComparer.Ordinal);
            string StatusOf(string id) => statuses.TryGetValue(id, out string? s) ? s : "unknown";
            string? ClaimOf(string id) => claims.TryGetValue(id, out string? c) ? c : null;

            TryRender(() => LogSiteRenderer.WriteWaveIndex(
                _logsRoot,
                _runId,
                wave,
                statusResolver: StatusOf,
                linkResolver: id => ResolveLink(id, statuses),
                includeRefresh: true,
                halt: null,
                claimResolver: ClaimOf,
                phase: panel,
                liveRunUrl: _liveRunUrl));
        }
    }

    // --- site projection --------------------------------------------------------------------

    private void SetStatus(string taskId, string status, string? claim = null)
    {
        lock (_gate)
        {
            _statusByTask[taskId] = status;
            _claimByTask[taskId] = claim;
        }
    }

    /// <summary>
    /// Every task's current status word, keyed by task id: a copy of the map the during-run index is rendered
    /// from, taken under the same lock (issue #713). The run's live server reads its root page's Status column
    /// here (wired by <c>RunCommand.BuildObserverChain</c>), so that page and this index cannot disagree. There
    /// is one map, and both pages render from it.
    /// </summary>
    public IReadOnlyDictionary<string, string> StatusSnapshot()
    {
        lock (_gate)
        {
            return new Dictionary<string, string>(_statusByTask, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Rewrite the during-run index (with refresh) from the current status map. Holds the lock for the
    /// whole render so the status snapshot and the link choice are consistent (the renderer writes
    /// atomically). The link resolver: a RUNNING task → the live URL when a server is up (else plain),
    /// any task with attempts on disk → its static page, anything else → plain text.
    /// </summary>
    private void RenderIndex()
    {
        lock (_gate)
        {
            // Snapshot the statuses inside the lock so the resolver closures read a stable view.
            var statuses = new Dictionary<string, string>(_statusByTask, StringComparer.Ordinal);
            var claims = new Dictionary<string, string?>(_claimByTask, StringComparer.Ordinal);
            string StatusOf(string id) => statuses.TryGetValue(id, out string? s) ? s : "unknown";
            string? ClaimOf(string id) => claims.TryGetValue(id, out string? c) ? c : null;
            LogSiteRenderer.IndexLink LinkOf(string id) => ResolveLink(id, statuses);
            PlanGuardrailsSection? gate = _terminalGate;   // #625: null until the gate starts

            TryRender(() => LogSiteRenderer.WriteIndex(
                _logsRoot,
                _runId,
                _tasks,
                statusResolver: StatusOf,
                linkResolver: LinkOf,
                includeRefresh: true,
                waves: _waves,
                claimResolver: ClaimOf,
                terminalGate: gate,
                liveRunUrl: _liveRunUrl));

            // Rewrite each wave's own index too (issue #380), from the same status snapshot, so a
            // waved run's per-wave drill-down refreshes as the wave progresses. A wave whose breakdown
            // phase is STILL IN FLIGHT is OWNED by WritePhasePage — this render has no idea how the session
            // is going, so re-asserting "not yet authored" over it would be the wrong answer stated
            // confidently. A wave whose breakdown has SETTLED is handed back here (#404), carrying the
            // remembered settled panel: BreakdownPanel would return null for it now that it has tasks, and
            // a page that lost its provenance is exactly what the hand-back must not cost.
            foreach (WaveNode wave in _waves)
            {
                WaveNode w = wave;
                if (_phaseWaves.Contains(w.Dir))
                {
                    continue;
                }

                LogSiteRenderer.PhasePanel? phase =
                    _settledPhasePanels.TryGetValue(w.Dir, out LogSiteRenderer.PhasePanel? remembered)
                        ? remembered
                        : LogSiteRenderer.BreakdownPanel(_logsRoot, w, decisions: null);

                TryRender(() => LogSiteRenderer.WriteWaveIndex(
                    _logsRoot,
                    _runId,
                    w,
                    statusResolver: StatusOf,
                    linkResolver: LinkOf,
                    includeRefresh: true,
                    halt: null,
                    claimResolver: ClaimOf,
                    phase: phase,
                    liveRunUrl: _liveRunUrl));
            }
        }
    }

    private LogSiteRenderer.IndexLink ResolveLink(string taskId, IReadOnlyDictionary<string, string> statuses)
    {
        bool running = statuses.TryGetValue(taskId, out string? status) &&
                       status == LogSiteRenderer.StatusText(Core.Journal.TaskStatus.Running);

        // A running task links to the live server (a click tails it) when one is up; otherwise it is
        // plain text (no static page to point at yet).
        if (running && _liveUrlForTask?.Invoke(taskId) is { } liveUrl)
        {
            return LogSiteRenderer.IndexLink.LiveTo(liveUrl);
        }

        // A task with attempts on disk (running-without-server, or settled) links to its static page;
        // a pending/no-attempt task is plain text.
        return HasAttempts(taskId) ? LogSiteRenderer.IndexLink.Static : LogSiteRenderer.IndexLink.Plain;
    }

    private bool HasAttempts(string taskId)
    {
        string taskDir = Path.Combine(_logsRoot, taskId);
        if (!Directory.Exists(taskDir))
        {
            return false;
        }

        return Directory.EnumerateDirectories(taskDir)
            .Any(d => Path.GetFileName(d).StartsWith("attempt-", StringComparison.Ordinal));
    }

    /// <summary>Map a finished task's outcome to the index status word (mirrors the journal mapping).</summary>
    private static string StatusWord(TaskOutcome outcome) => outcome switch
    {
        TaskOutcome.Succeeded => LogSiteRenderer.StatusText(Core.Journal.TaskStatus.Succeeded),
        TaskOutcome.Skipped => "skipped",
        TaskOutcome.Blocked => LogSiteRenderer.StatusText(Core.Journal.TaskStatus.Blocked),
        TaskOutcome.Cancelled => "cancelled",
        // ActionFailed / GuardrailFailed / InvalidFragment / NeedsHuman are all needs-human terminal.
        _ => LogSiteRenderer.StatusText(Core.Journal.TaskStatus.NeedsHuman),
    };

    /// <summary>
    /// Run a render action, swallowing IO failures: the on-the-fly site is a UX nicety and must never
    /// flip a task's outcome or abort the run. A transient lock/torn-read is retried by the next event.
    /// </summary>
    private static void TryRender(Action render)
    {
        try
        {
            render();
        }
        catch (IOException)
        {
            // best-effort — the next event re-renders
        }
        catch (UnauthorizedAccessException)
        {
            // best-effort — never let a logs-tree permission hiccup abort the run
        }
    }
}
