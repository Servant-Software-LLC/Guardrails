using Guardrails.Core.Model;

namespace Guardrails.Core.Execution;

/// <summary>
/// Receives progress events as a run proceeds. Keeps the <see cref="Scheduler"/> and
/// <see cref="TaskExecutor"/> free of any console/UI dependency; the CLI supplies a
/// plain-text or live (Spectre) implementation. Implementations MUST be thread-safe —
/// M4 workers emit events concurrently. A no-op default is available via <see cref="Null"/>.
/// </summary>
public interface IRunObserver
{
    /// <summary>A task is about to run its action.</summary>
    void TaskStarting(TaskNode task);

    /// <summary>
    /// An attempt is starting: <paramref name="attempt"/> of <paramref name="budget"/>
    /// for this run (1-based; budget = 1 + retries), which the journal numbers
    /// <paramref name="attemptNumber"/>.
    ///
    /// <para><b>Two numbers, on purpose (#798).</b> <paramref name="attempt"/>/<paramref name="budget"/> is the
    /// executor's per-RUN position — it restarts at 1 on every resume, because a resume grants a fresh budget.
    /// <paramref name="attemptNumber"/> is the JOURNAL's number (<c>RunJournal.NextAttemptNumber</c>: one past the
    /// highest recorded attempt, surviving resumes and <c>guardrails reset</c>), and it is the <c>N</c> of this
    /// attempt's <c>attempt-N</c> log directory, of its <c>run.json</c> <c>inFlightAttempt</c> marker, and of the
    /// <see cref="Journal.AttemptRecord.Attempt"/> <see cref="AttemptFinished"/> will carry. A surface that names
    /// the attempt to an operator names <paramref name="attemptNumber"/>; the per-run pair is only a budget
    /// position. They differ on any resumed task — "retry 1/3" once wrote <c>attempt-3</c>, and nothing on the
    /// console said so.</para>
    /// </summary>
    void AttemptStarting(TaskNode task, int attempt, int budget, int attemptNumber) { }

    /// <summary>
    /// This attempt's model is now KNOWN (#349). <paramref name="model"/> is the BEST-KNOWN-ACTUAL model —
    /// the one the runner reported itself running on, else the resolved route's model, else the
    /// <c>"(cli default)"</c> sentinel. <paramref name="requestedModel"/> is non-null ONLY when the route
    /// asked for something ELSE, so its PRESENCE is the mismatch signal and there is no separate flag
    /// beside it.
    ///
    /// <para><b>The same two fields <see cref="Journal.AttemptProvenance"/> already carries</b>
    /// (<see cref="Journal.AttemptProvenance.Model"/> / <see cref="Journal.AttemptProvenance.RequestedModel"/>,
    /// SSOT §7). The harness folds the observed model over the requested one ONCE, at the attempt, and hands
    /// both down; no observer re-derives "did the provider serve something else". A surface that recomputed
    /// it would be a second owner of the rule and would drift from the <c>run.json</c> it is supposed to be
    /// showing — the <see cref="VerifierAdvisoryFound"/> D22a discipline. Both are primitives beside
    /// <see cref="TaskNode"/> for that event's other reason too: this interface is public,
    /// <c>Guardrails.Cli</c> has no <c>InternalsVisibleTo</c> into <c>Guardrails.Core</c>, and a provenance
    /// TYPE on this signature would be inconsistent accessibility (CS0051) the moment the type is not public.</para>
    ///
    /// <para>Default no-op so non-CLI observers need not handle it — but a transparent DECORATOR must
    /// still forward it EXPLICITLY: an unforwarded call resolves to this empty body and the disclosure is
    /// swallowed silently, in every mode.</para>
    /// </summary>
    void AttemptModelResolved(TaskNode task, int attempt, string model, string? requestedModel) { }

    /// <summary>
    /// A prompt attempt's ROUTE is resolved and the attempt is about to LAUNCH (#524). Raised BEFORE the
    /// action runs — unlike <see cref="AttemptModelResolved"/>, which cannot fire until the runner has
    /// reported what it ran on, so a surface fed only from that one is a placeholder for the whole
    /// attempt (MEASURED at 14m02s and longer). <paramref name="tier"/> is the rung SERVED (after any
    /// §6.2 climb), <paramref name="requestedTier"/> is non-null ONLY when the climb moved it — its
    /// PRESENCE is the climb signal, exactly as <c>AttemptProvenance.RequestedModel</c>'s presence is the
    /// substitution signal — <paramref name="runner"/> is the <c>promptRunners</c> block key, and
    /// <paramref name="model"/> is the route's model.
    ///
    /// <para>Primitives beside <see cref="TaskNode"/> for the same reason
    /// <see cref="AttemptModelResolved"/> spells out above: this interface is public,
    /// <c>Guardrails.Cli</c> has no <c>InternalsVisibleTo</c> into <c>Guardrails.Core</c>, and a
    /// provenance TYPE on this signature would be inconsistent accessibility (CS0051) the moment the
    /// type is not public. A script attempt resolves no route and raises nothing.</para>
    ///
    /// <para>Default no-op so non-CLI observers need not handle it — but a transparent DECORATOR must
    /// still forward it EXPLICITLY: an unforwarded call resolves to this empty body and the disclosure is
    /// swallowed silently, in every mode. Both transparent decorators sit in BOTH the live and the
    /// <c>--no-ui</c> chain, so one missing forward takes the route away from every operator everywhere,
    /// and nothing in the build can see it.</para>
    /// </summary>
    void AttemptRouteResolved(
        TaskNode task, int attempt, string runner, string model,
        string? tier, string? requestedTier) { }

    /// <summary>
    /// Attempt <paramref name="record"/>.Attempt of <paramref name="task"/> just FINISHED — the retry
    /// loop is about to either burn another attempt or settle the task. Until this event existed, the
    /// only per-attempt signal an observer had was <see cref="AttemptStarting"/>; the next thing it heard
    /// was <see cref="TaskFinished"/>, after the WHOLE retry loop, so nothing could say WHY a single
    /// attempt failed — the shipped <c>[retry] &lt;task&gt;: attempt 2/3</c> line carries no reason.
    /// <paramref name="record"/> is the SAME <see cref="Journal.AttemptRecord"/> already recorded for
    /// this attempt in the journal (SSOT §7) — no new vocabulary, no observer re-deriving why an attempt
    /// ended the way it did, and every field the journal knows about the attempt (cost, turns, model,
    /// provenance) arrives with it rather than requiring a future signature change per field.
    ///
    /// <para>Default no-op so non-CLI observers need not handle it — but a transparent DECORATOR must
    /// still forward it EXPLICITLY: an unforwarded call resolves to this empty body and the disclosure is
    /// swallowed silently, in every mode (the <see cref="WaveGateFinished"/> / <see cref="VerifierAdvisoryFound"/>
    /// lesson).</para>
    /// </summary>
    void AttemptFinished(TaskNode task, Journal.AttemptRecord record) { }

    /// <summary>
    /// Attempt <paramref name="attempt"/> (the journal's number) of <paramref name="task"/> was killed by the stall
    /// watchdog (#811, the cheap half of #806): it produced no progress for <paramref name="silentFor"/> against a
    /// bound of <paramref name="bound"/>, after discounting <paramref name="suspendsObserved"/> host suspends (#517).
    /// <paramref name="contextManagement"/> is the wire token of a context-management failure seen in the same
    /// session (<c>compaction-failed</c>), with the runner's own <paramref name="contextManagementDetail"/>, or null.
    /// Raised before the attempt settles, so the verdict is on record even if the settle is interrupted; the matching
    /// <see cref="AttemptFinished"/> still follows.
    ///
    /// <para>Primitives beside <see cref="TaskNode"/> for the CS0051 reason <see cref="AttemptModelResolved"/> gives.
    /// Default no-op, but a transparent DECORATOR must forward it EXPLICITLY (the <c>ObserverForwardingSweepTests</c>
    /// contract), or the verdict is swallowed before it reaches <c>events.jsonl</c>.</para>
    /// </summary>
    void AttemptStalled(
        TaskNode task, int attempt, TimeSpan bound, TimeSpan silentFor, int suspendsObserved,
        string? contextManagement, string? contextManagementDetail) { }

    /// <summary>
    /// The HOST was asleep for <paramref name="sleptFor"/> somewhere between <paramref name="from"/> and
    /// <paramref name="to"/> (#810): the wall clock ran ahead of the awake clock by at least a minute. Run-scoped.
    /// <paramref name="inFlight"/> names the attempts that were running, as <c>&lt;task&gt;/attempt-&lt;N&gt;</c>; the
    /// sleep was added to each one's <c>sleptSeconds</c> in <c>run.json</c>. A sleep does not count against an attempt's
    /// timeout (SSOT §7), which is why a surface must show it: without it, an attempt that slept looks hung.
    ///
    /// <para>Raised on whichever thread detected the sleep: the heartbeat's, or a worker's at an attempt boundary (the
    /// executor checks when an attempt starts and settles), so an implementation must be thread-safe, as the console
    /// renderers already are. Default no-op, but a transparent DECORATOR must forward it EXPLICITLY (the
    /// <c>ObserverForwardingSweepTests</c> contract).</para>
    /// </summary>
    void HostSlept(DateTimeOffset from, DateTimeOffset to, TimeSpan sleptFor, IReadOnlyList<string> inFlight) { }

    /// <summary>
    /// The run is about to terminate, on every exit path — green, a gate failure, an unhandled fault
    /// during unwind, everything. <paramref name="exitCode"/> is the <c>Guardrails.Cli.ExitCodes</c>
    /// vocabulary: 0 green, 1 harness error, 2 needs-human/gate failure, 3 cancelled, 4 escalations
    /// pending, 5 proceeded unreviewed. It is <b>null</b> when the run is unwinding on an unhandled fault
    /// and no exit code was ever determined — null is honest; a fabricated code would claim a verdict the
    /// run never reached.
    ///
    /// <para><paramref name="faultKind"/> is the unhandled exception's TYPE NAME, null on every
    /// non-fault path, and NEVER the exception message. #585 layer 3 will POST these rows to an
    /// operator-supplied URL, and the message is the one value on the row that can carry an absolute
    /// path, a token, or a fragment of source. Same posture as
    /// <see cref="WaveBreakdownFinished"/>'s <c>failureKind</c>.</para>
    ///
    /// <para>Carries no <c>runId</c>: the composition root already holds it.</para>
    ///
    /// <para>Default no-op so non-CLI observers need not handle it — but a transparent DECORATOR must
    /// still forward it EXPLICITLY: an unforwarded call resolves to this empty body and the disclosure is
    /// swallowed silently, in every mode (the <see cref="WaveGateFinished"/> / <see cref="VerifierAdvisoryFound"/>
    /// lesson).</para>
    /// </summary>
    void RunFinished(int? exitCode, string? faultKind) { }

    /// <summary>A task finished (succeeded, failed, or was blocked).</summary>
    void TaskFinished(TaskResult result);

    /// <summary>A guardrail finished running.</summary>
    void GuardrailFinished(TaskNode task, GuardrailResult result);

    /// <summary>
    /// The resumed journal's plan hash differs from the current plan's — the manifests
    /// changed since the journal was written. The run continues (SSOT §7); this is a loud
    /// warning, not an error.
    /// </summary>
    void PlanHashMismatch(string previousPlanHash) { }

    /// <summary>
    /// A plan requested <paramref name="requested"/>-way parallelism but no worktree provider
    /// was available, so the scheduler clamped to serial (shared-workspace) execution to avoid
    /// an unsafe shared-workspace race (plan 08 §1 / F7). The run continues serially; this is a
    /// loud demotion notice, not an error. Default no-op so non-CLI observers need not handle it.
    /// </summary>
    void ParallelismClampedNoProvider(int requested) { }

    /// <summary>
    /// A best-effort cleanup operation (a segment-worktree <c>Discard</c> or <c>PruneOrphans</c>)
    /// failed during the M2 end-of-run sweep or a failed-task Discard. <paramref name="owner"/> is
    /// the owning task id (or a sentinel like <c>(prune-orphans)</c>). The run's verdict is
    /// unaffected — a cleanup failure must never flip a green run off-green (plan 08 §D / #126).
    /// Default no-op so non-CLI observers need not handle it.
    /// </summary>
    void CleanupFailed(string owner, Exception error) { }

    /// <summary>
    /// A task's prompt action hit a TRANSIENT, retryable infrastructure condition (an HTTP 429/503/529,
    /// "overloaded", or a usage/session/rate limit) and the harness is PAUSING before re-running the
    /// same attempt — WITHOUT consuming the retry budget (SSOT §9, issue #115). <paramref name="reason"/>
    /// is the operator-facing cause (carrying a reset hint like "resets 11:20am" when one was present),
    /// <paramref name="backoff"/> is how long this pause waits, and <paramref name="pauseCount"/> is the
    /// 1-based pause number for this task. A distinct signal so an operator sees a HEALTHY task waiting
    /// out a rate limit, not a failing one. Default no-op so non-CLI observers need not handle it.
    /// </summary>
    void PromptPaused(TaskNode task, string reason, TimeSpan backoff, int pauseCount) { }

    /// <summary>
    /// Phase-2 scope-clean (SSOT §3.4, issue #280): after a <c>writeScope</c> task's guardrails PASSED,
    /// the harness re-computed the out-of-scope changed paths a passing guardrail left as side effects
    /// (an <c>npm ci</c>, a build cache, a generated <c>dist/</c>) and STRIPPED them from the segment
    /// before the commit, so the commit carries exactly the in-scope diff. This is NOT a failure — the
    /// paths are echoed for diagnosability (the #253 "don't silently vanish files" posture), never
    /// punished. Default no-op so non-CLI observers need not handle it.
    /// </summary>
    void OutOfScopeStripped(TaskNode task, IReadOnlyList<WriteScopeOffense> stripped) { }

    /// <summary>
    /// Issue #816 review (WEAK 6): this attempt's <c>writeScope</c> was NOT fully checked or enforced — the serial
    /// snapshot could not be taken, the end-of-attempt check hit a git error, or a revert failed — for
    /// <paramref name="reason"/>. Also stated in the attempt's summary and <c>write-scope-check.log</c>; raised here
    /// so it reaches the console as it happens rather than only a file. Default no-op.
    /// </summary>
    void WriteScopeNotChecked(TaskNode task, int attempt, string reason) { }

    /// <summary>
    /// #848: files changed outside <paramref name="task"/>'s worktree while its action or a check ran, and why any watched
    /// place could not be compared. A report only. Called only when one of the lists is not empty. Default no-op.
    /// </summary>
    void OutsideWritesFound(
        TaskNode task, int attempt, IReadOnlyList<Journal.OutsideWrite> writes, IReadOnlyList<string> notChecked) { }

    /// <summary>
    /// Issue #816: at RUN START, the workspace differs from the snapshot an earlier attempt of
    /// <paramref name="task"/> journaled and never finished with (the harness was killed, crashed, or the host slept)
    /// on <paramref name="paths"/>, all outside the task's writeScope. They are REPORTED, not reverted — they may be
    /// that attempt's out-of-scope edits, or a human's fix since. <paramref name="patchPath"/> is the kept copy of
    /// the differences, or null when none could be written. Default no-op.
    /// </summary>
    void InterruptedAttemptChangesFound(TaskNode task, IReadOnlyList<WriteScopeOffense> paths, string? patchPath) { }

    /// <summary>
    /// An autonomy-policy decision was recorded to the unified <c>decisions[]</c> log (SSOT §2.1/§7): the
    /// <paramref name="entry"/> carries the <c>boundary</c> (M1 emits only <c>drift</c> — a safe
    /// definition-drift auto-resolved at the pre-DAG gate, §7.2), the policy in force, how it resolved, and
    /// a human headline/subject. Surfaced under the live task table and the static log site so an operator
    /// sees exactly what a decision did — the same payload the durable <c>decisions[]</c> journal section
    /// records. NOT a failure (an auto-resolved drift then proceeds and returns the normal exit code).
    /// Default no-op so non-CLI observers need not handle it.
    /// </summary>
    void DecisionRecorded(DecisionEntry entry) { }

    /// <summary>
    /// The DoR §6.5 <b>verifier advisory</b> (#229), raised at RUN START — once per AFFECTED task,
    /// before the DAG executes — so an operator learns that a judge is weaker than (or equal-and-weak
    /// to) the work it grades BEFORE paying for the run, instead of reading it out of <c>run.json</c>
    /// afterwards. <paramref name="taskId"/> is the task the advisory is about;
    /// <paramref name="finding"/> is the already-composed human line from <c>VerifierAdvisory</c>, the
    /// ONE owner of the rule — no observer re-derives "is this judge weak" (D22a).
    ///
    /// <para><b>Advisory means advisory.</b> §12.6 forbids any verifier condition from failing a
    /// build, so this event only reports and nothing branches on it; a run with no findings raises it
    /// zero times and prints nothing at all. Both parameters are primitives on purpose — this
    /// interface is public, <c>Guardrails.Cli</c> has no <c>InternalsVisibleTo</c> into
    /// <c>Guardrails.Core</c>, and a finding TYPE on this signature would be inconsistent
    /// accessibility (CS0051) the moment the type is not public.</para>
    ///
    /// <para>Default no-op so non-CLI observers need not handle it — but a transparent DECORATOR must
    /// still forward it EXPLICITLY: an unforwarded call resolves to this empty body and the advisory
    /// is swallowed silently, in exactly the mode most operators run.</para>
    /// </summary>
    void VerifierAdvisoryFound(string taskId, string finding) { }

    /// <summary>
    /// The #269 overwatcher was CONSULTED, SPENT, and came back with nothing (issue #452): the diagnose
    /// runner errored, exhausted its turns, was aborted on a run of permission denials, or returned a body
    /// that does not parse as a verdict. <paramref name="taskId"/> is the task it was supervising;
    /// <paramref name="reason"/> is the already-composed one-line cause (the runner's own summary).
    ///
    /// <para><b>Why this exists at all.</b> Before #452 this outcome was indistinguishable from "the
    /// supervisor had nothing to report" — it recorded no <c>decisions[]</c> entry and printed no line, so
    /// a billed no-op looked exactly like a healthy quiet run. The only trace was <c>is_error: true</c>
    /// inside a per-attempt JSONL nobody opens unless they already suspect a problem. Silence must not be
    /// how a paid supervisor reports its own failure.</para>
    ///
    /// <para>Rendered in the ADVISORY idiom (a yellow tag + task id, above the Spectre live region under
    /// the observer's gate — #145/#372), NOT as a failure: the overwatcher is advisory and a no-verdict
    /// changes no task verdict and no exit code. Raised INSTEAD of
    /// <see cref="DecisionRecorded"/> for the same event so one failure prints one line, while the durable
    /// <c>decisions[]</c> entry (<c>decision: "no-verdict"</c>) is still journaled. Default no-op — but a
    /// transparent DECORATOR must forward it explicitly or the surface is swallowed again.</para>
    /// </summary>
    void OverwatchNoVerdict(string taskId, string reason) { }

    /// <summary>
    /// A WAVED plan's wave <paramref name="wave"/> (the <paramref name="index"/>-th of
    /// <paramref name="total"/>, 1-based) is about to run its DAG drain (SSOT §14.4). The harness runs
    /// waves in strict order behind a hard barrier; this lets the UI retitle/segment the task table per
    /// wave. Default no-op so non-CLI observers and FLAT plans (never emitted) need not handle it.
    /// </summary>
    void WaveStarting(Model.WaveNode wave, int index, int total) { }

    /// <summary>
    /// A WAVED plan's wave <paramref name="wave"/> finished (SSOT §14.4/§14.6): <paramref name="status"/>
    /// is <c>completed</c> (drained green + exit gate passed), or a halt state (<c>needs-human</c>/
    /// <c>blocked</c>) when the barrier stopped the run. <paramref name="skipped"/> is true when the wave
    /// was already complete on resume and was skipped without running (SSOT §14.6). Default no-op.
    /// </summary>
    void WaveFinished(Model.WaveNode wave, Journal.WaveStatus status, bool skipped) { }

    /// <summary>
    /// A wave's barrier delivery settled to <c>delivered</c> (design 39 §4/§5 "Wiring and halts"): its work
    /// reached the user's branch. The Scheduler writes <c>waves.&lt;dir&gt;.delivered</c> around every
    /// barrier delivery and raises this ONLY for a <paramref name="delivery"/> whose
    /// <see cref="Journal.WaveDeliveredRecord.Status"/> is <c>delivered</c>, and only AFTER that record is
    /// persisted — an observer must never see a result the journal does not already hold. A <c>refused</c>
    /// or <c>suppressed</c> delivery raises nothing here: a <c>conflict</c>/<c>branch-moved</c>/
    /// <c>dirty-working-tree</c> refusal halts instead (<c>WaveHaltKind.DeliveryRefused</c>), a
    /// <c>trial-gate-failed</c> one halts as an exit-gate failure, and a <c>hook-rejected</c> one holds.
    ///
    /// <para>Default no-op so non-CLI observers need not handle it — but a transparent DECORATOR must still
    /// forward it EXPLICITLY (the <c>ObserverForwardingSweepTests</c> contract): an unforwarded call
    /// resolves to this empty body and the delivery is swallowed silently, in every mode (the
    /// <see cref="VerifierAdvisoryFound"/> / <see cref="WaveGateFinished"/> lesson).</para>
    /// </summary>
    void WaveDelivered(Model.WaveNode wave, Journal.WaveDeliveredRecord delivery) { }

    /// <summary>
    /// A wave's ENTRY gate (<paramref name="isEntryGate"/> true — its <c>preflights/</c>) or EXIT gate
    /// (false — its <c>guardrails/</c>) finished, carrying every check's result in the wave's own order
    /// (issue #513). Default no-op.
    ///
    /// <para><b>Why this exists.</b> Per-TASK guardrail results reach observers through
    /// <see cref="GuardrailFinished"/>; wave-level gate results reached them through nothing at all. The
    /// diagram consequently rendered a gate that ran and passed identically to one that never ran — and an
    /// operator reading a finished run asked, correctly, whether the wave-2 exit gate had executed. It
    /// had: a whole-solution build plus both suites unfiltered, 10m44s. The work happened and the record
    /// could not say so.</para>
    ///
    /// <para><b>A transparent DECORATOR must forward this EXPLICITLY.</b> It is a default-method member,
    /// so a decorator that does not declare it inherits the empty body and swallows the event in every
    /// mode — the identical trap <c>AttemptModelResolved</c> carries, and the reason both are asserted on
    /// the decorators themselves rather than only on the renderer.</para>
    /// </summary>
    void WaveGateFinished(
        Model.WaveNode wave,
        bool isEntryGate,
        IReadOnlyList<Journal.PlanPreflightCheck> checks) { }

    /// <summary>
    /// The between-wave JIT breakdown (SSOT §14.4, doc 11 §9) is STARTING for an unauthored wave. Raised
    /// from INSIDE the Spectre live region, so an implementation must not write plain lines (#145/#372) —
    /// the shipped renderer drives a synthetic table row and at most one gated <c>MarkupLine</c>.
    ///
    /// <para>Until this event existed the phase raised NOTHING AT ALL: <see cref="WaveStarting"/> fires only
    /// AFTER the checkpoint, so a wave could be authored for 30 minutes with no observer call of any kind,
    /// while the live table — which emits rows per <c>wave.Tasks</c>, and a JIT stub has none — rendered the
    /// run as FINISHED (issue #469). Default no-op so non-CLI observers and FLAT plans (never emitted) need
    /// not handle it, but a transparent DECORATOR must forward it EXPLICITLY or the phase goes silent again
    /// in every mode (the <see cref="VerifierAdvisoryFound"/> lesson).</para>
    /// </summary>
    void WaveBreakdownStarting(WaveBreakdownContext context) { }

    /// <summary>
    /// The JIT breakdown finished. <paramref name="elapsed"/> is the session's wall clock;
    /// <paramref name="authoredTaskCount"/> is the count the deterministic <c>guardrails validate</c> gate
    /// found on disk (authoritative — never the session's own claim);
    /// <paramref name="failureKind"/> is null on a clean session, else the
    /// <c>PromptResult.FailureKind</c> token (<c>timeout</c> / <c>max-turns</c> / <c>output-cap</c> /
    /// <c>transient</c> / <c>error</c>) that design 20 §4.1 stopped discarding.
    /// <paramref name="authoredWave"/> is the freshly-authored <see cref="Model.WaveNode"/> when the run will
    /// PROCEED with it (review-gate Option P) — the seam #404 needs to add its task rows — and null on every
    /// halting path. Default no-op; a decorator must still forward it explicitly.
    /// </summary>
    void WaveBreakdownFinished(
        WaveBreakdownContext context,
        TimeSpan elapsed,
        int authoredTaskCount,
        string? failureKind,
        Model.WaveNode? authoredWave) { }

    /// <summary>
    /// The JIT breakdown is WAITING OUT a provider quota/session limit rather than ending the run (#511).
    ///
    /// <para><b>This event is half the feature.</b> The bug it closes was reported as <i>"looks like it
    /// finished the wave, but is stuck and won't start the next wave"</i> — the operator read a dead run as a
    /// hang, and diagnosing it meant reading <c>claude-stream.jsonl</c> by hand. Replacing that death with a
    /// SILENT twelve-hour wait would be strictly worse than the crash. So an observer must be able to render,
    /// continuously, the difference between "healthy, waiting until 03:00" and "dead" — which is the whole
    /// distinction the harness's UX doctrine is built on.</para>
    ///
    /// <param name="context">The breakdown phase that is waiting.</param>
    /// <param name="reason">The provider's own words, named as a LIMIT — never a generic "transient".</param>
    /// <param name="wait">How long until <paramref name="probe"/> fires: <c>min(reset, now + interval)</c>.</param>
    /// <param name="probe">1-based ordinal of the probe this wait precedes.</param>
    /// <param name="resetInstant">The reset the harness is working from, or null when it has no usable hint.</param>
    /// <param name="waitedSoFar">Cumulative time already spent waiting at this barrier.</param>
    ///
    /// <para>Default no-op; a transparent DECORATOR must forward it EXPLICITLY or the wait goes silent in
    /// every mode — the <see cref="VerifierAdvisoryFound"/> lesson, and the one that matters most here.</para>
    /// </summary>
    void WaveBreakdownPaused(
        WaveBreakdownContext context,
        string reason,
        TimeSpan wait,
        int probe,
        DateTimeOffset? resetInstant,
        TimeSpan waitedSoFar) { }

    /// <summary>
    /// The TERMINAL GATE has started on the merged HEAD (issue #625).
    ///
    /// <para>It exists because the log site regenerates on observer events, and the terminal gate raised
    /// none — it is not a task. So the last write landed as the final task went green and nothing scheduled
    /// another: <c>index.html</c>'s mtime pinned to that instant and the page showing four green tasks and
    /// nothing else, for the whole 12 minutes a whole-solution <c>dotnet test</c> took. <b>A page that looks
    /// exactly like a finished run, while the gate that can still fail it is mid-flight.</b></para>
    ///
    /// <para>Default no-op; a transparent DECORATOR must forward it explicitly or the phase goes silent in
    /// every mode again.</para>
    /// </summary>
    /// <param name="checkNames">
    /// The checks the gate will run, in order. NAMES rather than a count, because the surfaces that render
    /// this must not read the journal to find out what is running — the harness owns that file, and a second
    /// reader is how a page comes to disagree with the run it is describing.
    /// </param>
    /// <param name="startedAt">When it began — the same instant journaled as <c>planGuardrails.startedAt</c>.</param>
    void TerminalGateStarting(IReadOnlyList<string> checkNames, DateTimeOffset startedAt) { }

    /// <summary>
    /// The terminal gate finished (issue #625). <paramref name="failedNames"/> is empty on a pass, and
    /// names every failing check otherwise — "which one failed" is the whole question at this boundary,
    /// where there is no retry, no attempt directory and no feedback file.
    /// </summary>
    void TerminalGateFinished(bool passed, IReadOnlyList<string> failedNames) { }

    /// <summary>
    /// The harness committed one or more supplied files onto the run's own base (design 40 §2 step 3; design 41
    /// §5). <paramref name="paths"/> are the workspace-relative destinations the files now occupy;
    /// <paramref name="commit"/> is the SHA of the commit that carries them, whose trailers are
    /// <c>Supplied-By: &lt;by&gt;</c> and <c>Guardrails-Run: &lt;runId&gt;</c> (design 40 §4); and
    /// <paramref name="by"/> is the supplier that commit and its <c>supplied[]</c> record name
    /// (<c>operator</c>, <c>overwatcher</c>, or <c>task:&lt;folder&gt;</c>). Raised once per such commit, after
    /// its <c>supplied[]</c> record is written: by <c>Scheduler.DrainSuppliedAtTaskBoundary</c> at a task
    /// boundary, and by the Scheduler's missing-resource auto-resolve (design 41). The run-start drain in
    /// <c>RunCommand</c> does not raise it today.
    ///
    /// <para><b>Why this matters more than it looks.</b> A run whose base changed underneath it must SAY
    /// so — a silent base change is indistinguishable from a harness bug when a later task behaves
    /// unexpectedly. <paramref name="commit"/> is what ties an operator's read of the log back to the §4
    /// provenance record (<c>run.json</c>'s <c>supplied[]</c> entry and the commit trailer), so a triage
    /// never has to guess whether a file in the tree was authored by a task or handed in by an operator.</para>
    ///
    /// <para>Default no-op so non-CLI observers need not handle it — but a transparent DECORATOR must still
    /// forward it EXPLICITLY: an unforwarded call resolves to this empty body and the disclosure is
    /// swallowed silently, in every mode (the <see cref="VerifierAdvisoryFound"/> / <see cref="WaveGateFinished"/>
    /// lesson). <see cref="NullObserver"/> is the one legitimate exception — its whole contract is to
    /// swallow every event, so it correctly leaves this undeclared too.</para>
    /// </summary>
    void SuppliedResourcesCommitted(IReadOnlyList<string> paths, string commit, string by) { }

    /// <summary>
    /// A task is WAITING on the git that builds its worktree (issue #722): the harness has dequeued it, the
    /// work named by <paramref name="operation"/> is running now, and its action has not started.
    ///
    /// <para><b>An OBSERVATION, never a verdict.</b> Nothing in Core may classify a wait as too long. The
    /// harness raises this when the wait BEGINS and raises nothing when it ends — the task's own
    /// <see cref="TaskStarting"/> is the end of it, and every surface overwrites the row from there — so no
    /// implementation needs a clock, a threshold, or a paired event, and none may grow one.
    /// <b>That ending is prompt at dequeue but LAGS in the serial pre-pass</b>, which builds every
    /// initially-ready task's worktree in one loop and only dispatches them in the next: the first root's
    /// <see cref="TaskStarting"/> does not arrive until the LAST of those builds returns, so several rows can
    /// read as waiting while only one is still doing git. Tolerable precisely because nothing derives a
    /// duration from these rows — exact about when a wait began, approximate about when it ended.
    /// <c>RunLiveness.Assess</c> takes no clock and no task state, deliberately (#704); this event gives a
    /// waiting task no parameter to travel through into that verdict, and must not be given one.</para>
    ///
    /// <para><b>Why it exists.</b> Plan 40's run sat for 28 hours with a live process, no child processes and
    /// no halt record, because one <c>git worktree add</c> never returned. Every surface showed a healthy
    /// run with nothing in flight; the parked task was indistinguishable from one that had not been reached.
    /// The second benefit is free and was the exact gap in that incident: <c>guardrails status</c> reads
    /// <c>events.jsonl</c>'s mtime for its last-activity observation, so a parked run stops reading as idle.</para>
    ///
    /// <para><paramref name="operation"/> is the already-composed, human-readable name of the git work (e.g.
    /// "creating a worktree off the plan branch") — a primitive beside <see cref="TaskNode"/> for the same
    /// reason <see cref="AttemptModelResolved"/> spells out: this interface is public,
    /// <c>Guardrails.Cli</c> has no <c>InternalsVisibleTo</c> into <c>Guardrails.Core</c>, and a type here
    /// would be inconsistent accessibility (CS0051) the moment it is not public.</para>
    ///
    /// <para>Default no-op so non-CLI observers need not handle it — but a transparent DECORATOR must still
    /// forward it EXPLICITLY (the <c>ObserverForwardingSweepTests</c> contract): an unforwarded call
    /// resolves to this empty body and the wait is swallowed silently, in every mode (the
    /// <see cref="VerifierAdvisoryFound"/> / <see cref="WaveGateFinished"/> lesson) — which is precisely the
    /// silence this event was added to end.</para>
    /// </summary>
    void TaskWaitingOnWorktree(TaskNode task, string operation) { }

    /// <summary>An observer that does nothing.</summary>
    static IRunObserver Null { get; } = new NullObserver();

    private sealed class NullObserver : IRunObserver
    {
        public void TaskStarting(TaskNode task) { }
        public void TaskFinished(TaskResult result) { }
        public void GuardrailFinished(TaskNode task, GuardrailResult result) { }
        public void PlanHashMismatch(string previousPlanHash) { }
    }
}
