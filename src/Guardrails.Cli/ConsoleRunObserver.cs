using Guardrails.Cli.Commands;
using Guardrails.Cli.Ui;
using Guardrails.Core.Execution;
using Guardrails.Core.Io;
using Guardrails.Core.Model;

namespace Guardrails.Cli;

/// <summary>
/// Plain line-by-line console progress — the fallback when the terminal is not
/// interactive (redirected output, CI) or <c>--no-ui</c> is passed. Thread-safe: M4
/// workers emit events concurrently, so every write is serialized through one gate.
/// Writes to the injected <see cref="TextWriter"/> (the CLI's <see cref="IConsoleIo.Out"/>),
/// never the process-global console, so output-capturing tests do not race.
/// </summary>
public sealed class ConsoleRunObserver : IRunObserver
{
    private readonly object _gate = new();
    private readonly TextWriter _output;

    // The JIT breakdown's liveness heartbeat (issue #469). Under --no-ui the tailed log IS the record, and a
    // tail with no line for 30 minutes is the bug. One timer, created on Starting and disposed on Finished,
    // so the observer stays self-contained: no call-site change and no IDisposable on this type.
    private Timer? _breakdownTimer;
    private WaveBreakdownContext? _breakdownContext;
    private DateTimeOffset _breakdownSince;
    private bool _ceilingNoticed;

    public ConsoleRunObserver(TextWriter output)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
    }

    public void TaskStarting(TaskNode task)
    {
        lock (_gate)
        {
            _output.WriteLine($"[task] {task.Id}: {task.Description}");
        }
    }

    public void TaskWaitingOnWorktree(TaskNode task, string operation)
    {
        lock (_gate)
        {
            // Issue #722. Under --no-ui the tailed log IS the record, and the gap this closes is the one a
            // CI log shows worst: between a task's [task] line and its first output there is now a line
            // saying the harness is doing git, so a run parked there is not silence. No paired "done" line —
            // the task's own [task] line follows on a healthy return. Immediately at dequeue; from the
            // serial pre-pass it lags, since every initially-ready worktree is built before any is
            // dispatched, so a wide first wave prints several [worktree] lines before the first [task].
            _output.WriteLine($"[worktree] {task.Id}: {operation}");
        }
    }

    public void AttemptStarting(TaskNode task, int attempt, int budget, int attemptNumber)
    {
        if (AttemptStartingLine(task.Id, attempt, budget, attemptNumber) is not { } line)
        {
            return; // a fresh task's first attempt is implied by TaskStarting; only retries and resumes are news
        }

        lock (_gate)
        {
            _output.WriteLine(line);
        }
    }

    /// <summary>
    /// The <c>--no-ui</c> line for an attempt starting (#798), or null for a fresh task's first attempt (implied by
    /// its <c>[task]</c> line). Names the attempt by its JOURNAL number — <c>attempt-N</c>, exactly its log
    /// directory's name — with this run's budget position beside it: <c>[retry] t: attempt-4 (this run 2/3)</c>.
    /// A resumed task's FIRST attempt is news too, because its number is not 1: <c>[resume] t: attempt-3 (this
    /// run 1/3)</c>. Before #798 the retry line printed only the per-run pair, and on a resumed task "attempt 2/3"
    /// wrote <c>attempt-4</c>. Public for the same reason <see cref="ClaimLine"/> is.
    /// </summary>
    public static string? AttemptStartingLine(string taskId, int attempt, int budget, int attemptNumber)
    {
        if (attempt <= 1 && attemptNumber <= 1)
        {
            return null;
        }

        string tag = attempt <= 1 ? "resume" : "retry";
        return $"[{tag}] {taskId}: attempt-{attemptNumber} (this run {attempt}/{budget})";
    }

    public void AttemptFinished(TaskNode task, Core.Journal.AttemptRecord record)
    {
        lock (_gate)
        {
            // The per-attempt WHY (the gap between [retry] above and the task's final [outcome] line,
            // which fires only after the WHOLE retry loop settles): under --no-ui the tailed log IS the
            // record, so the reason a single attempt ended must be IN it.
            // #798: `attempt-N` — the journal's number, spelled as its log directory is.
            _output.WriteLine($"[attempt] {task.Id} attempt-{record.Attempt}: {record.Outcome}");
        }
    }

    public void GuardrailFinished(TaskNode task, GuardrailResult result)
    {
        lock (_gate)
        {
            _output.WriteLine(result.Passed
                ? $"  [guardrail] {task.Id} / {result.Name}: PASS"
                : $"  [guardrail] {task.Id} / {result.Name}: FAIL — {result.Reason}");
        }
    }

    public void TaskFinished(TaskResult result)
    {
        lock (_gate)
        {
            // The leading line is grep-anchored and CI-parsed — it stays VERBATIM.
            _output.WriteLine($"[{Commands.RunCommand.StatusLabel(result.Outcome)}] {result.TaskId} — {result.Summary}");
            if (ClaimLine(result.NeedsHumanKind) is { } claim)
            {
                _output.WriteLine(claim);
            }

            _output.WriteLine();
        }
    }

    /// <summary>
    /// The agent's needs-human classification as one indented line in this file's own <c>  [tag]</c> idiom
    /// (issue #485), or null when unclassified — in which case NOT ONE CHARACTER is added and the output is
    /// byte-identical to every pre-#485 run.
    /// <para>Not redundant with the run summary: under <c>--no-ui</c> a tailed CI log IS the record, and a
    /// run that aborts later never reaches <c>PrintSummary</c> at all.</para>
    /// <para>Public for the same reason <see cref="RunCommand.Hyperlink"/> is — the Cli assembly ships no
    /// <c>InternalsVisibleTo</c>, so a pure mapping method is the test seam.</para>
    /// </summary>
    public static string? ClaimLine(string? needsHumanKind) => NeedsHumanKinds.Parse(needsHumanKind) switch
    {
        NeedsHumanKinds.DefectiveGuardrail =>
            $"  [claim] {NeedsHumanKinds.DefectiveGuardrail} — the agent disputes the check, not the work (unverified)",
        NeedsHumanKinds.BlockedWork =>
            $"  [claim] {NeedsHumanKinds.BlockedWork} — the agent could not complete the work (unverified)",
        _ => null
    };

    public void PromptPaused(TaskNode task, string reason, TimeSpan backoff, int pauseCount)
    {
        lock (_gate)
        {
            // A HEALTHY task waiting out a transient limit — make it unmistakable from a failure so
            // the operator waits rather than debugging it (issue #115).
            _output.WriteLine(
                $"[paused] {task.Id}: transient — {reason}; backing off {(int)backoff.TotalSeconds}s " +
                $"(pause {pauseCount}); does NOT count against retries");
        }
    }

    public void OutOfScopeStripped(TaskNode task, IReadOnlyList<WriteScopeOffense> stripped)
    {
        lock (_gate)
        {
            // A passing guardrail's side effects (an `npm ci`, a build cache) cleaned so the commit
            // carries exactly the in-scope diff — NOT a failure (issue #280). Name them so a stripped
            // path is never a silent surprise (the #253 diagnosability posture).
            string paths = string.Join(", ", stripped.Select(o => $"{o.Status} {o.Path}"));
            _output.WriteLine(
                $"  [scope-clean] {task.Id}: stripped {stripped.Count} out-of-scope path(s) left by a " +
                $"passing guardrail (not a failure): {paths}");
        }
    }

    public void OutsideWritesFound(
        TaskNode task, int attempt, IReadOnlyList<Guardrails.Core.Journal.OutsideWrite> writes, IReadOnlyList<string> notChecked)
    {
        lock (_gate)
        {
            foreach (string line in OutsideWriteLines(task, attempt, writes, notChecked))
            {
                _output.WriteLine(line);
            }
        }
    }

    /// <summary>
    /// #848, shared by the plain and the live console. The start of each line is fixed and unindented, so a script can grep
    /// for it (SSOT §9.4.2).
    /// </summary>
    internal static IEnumerable<string> OutsideWriteLines(
        TaskNode task, int attempt, IReadOnlyList<Guardrails.Core.Journal.OutsideWrite> writes, IReadOnlyList<string> notChecked)
    {
        const int shown = 10;
        foreach (Guardrails.Core.Journal.OutsideWrite w in writes.Take(shown))
        {
            string by = w.Check is null ? "action" : $"check {w.Check}";
            string also = w.AlsoRunning.Count == 0 ? "" : $" (also running: {string.Join(", ", w.AlsoRunning)})";
            yield return $"Outside write: {task.Id} attempt {attempt}, {by}: {w.Change} {w.Path} [{w.Where}]{also}";
        }

        int rest = writes.Count - shown + (writes.Count > 0 ? writes[^1].More ?? 0 : 0);
        if (rest > 0)
        {
            yield return $"Outside write: {task.Id} attempt {attempt}: and {rest} more (run.json outsideWrites)";
        }

        foreach (string reason in notChecked)
        {
            yield return $"Outside writes NOT CHECKED: {task.Id} attempt {attempt}: {reason}";
        }
    }

    public void WriteScopeNotChecked(TaskNode task, int attempt, string reason)
    {
        lock (_gate)
        {
            // #816 review WEAK 6: a scope check that could not run must be said where the operator is looking.
            _output.WriteLine("  " + WriteScopeNotCheckedNotice(task, attempt, reason));
        }
    }

    public void InterruptedAttemptChangesFound(TaskNode task, IReadOnlyList<WriteScopeOffense> paths, string? patchPath)
    {
        lock (_gate)
        {
            _output.WriteLine(InterruptedAttemptNotice(task, paths, patchPath));
        }
    }

    /// <summary>The #816 run-start interrupted-attempt notice, shared by the plain and the live console.</summary>
    internal static string InterruptedAttemptNotice(TaskNode task, IReadOnlyList<WriteScopeOffense> paths, string? patchPath)
    {
        string list = string.Join(", ", paths.Select(o => $"{o.Status} {o.Path}"));
        string copy = patchPath is null ? "" : $" A copy of the differences: {patchPath}.";
        return $"[write-scope] WARNING {task.Id}: an attempt interrupted in an earlier run never had its writeScope " +
               $"checked. These {paths.Count} path(s) outside its writeScope differ from when it started — they may be " +
               $"its out-of-scope edits, or changes made since. NOT reverted; review them: {list}.{copy}";
    }

    /// <summary>The #816 "not checked" notice, shared by the plain and the live console.</summary>
    internal static string WriteScopeNotCheckedNotice(TaskNode task, int attempt, string reason) =>
        $"[write-scope] {task.Id}: attempt {attempt} — write scope NOT checked: {reason}";

    public void CleanupFailed(string owner, Exception error)
    {
        if (CleanupRefusedNotice(owner, error) is not { } notice)
        {
            return; // other cleanup hiccups stay quiet here (plan 08 §D / #126); the event log still records them
        }

        lock (_gate)
        {
            _output.WriteLine("  " + notice);
        }
    }

    /// <summary>
    /// Issue #826: a worktree teardown REFUSED because a link inside it could not be removed is said where the
    /// operator is looking — the tree is still on disk and they must remove the link entry by hand. Null for
    /// every other cleanup failure.
    /// </summary>
    internal static string? CleanupRefusedNotice(string owner, Exception error) =>
        error is LinkRemovalException refusal
            ? $"[worktree] {owner}: worktree LEFT IN PLACE — {refusal.Message}"
            : null;

    public void DecisionRecorded(DecisionEntry entry)
    {
        lock (_gate)
        {
            // An autonomy-policy decision (SSOT §2.1/§7). In M1 the only boundary is "drift" — a
            // provably-safe definition drift auto-resolved at the pre-DAG gate. Not a failure — the
            // pre-rendered headline says what happened; subject names the units.
            string subject = string.IsNullOrEmpty(entry.Subject) ? "" : $": {entry.Subject}";
            _output.WriteLine($"[decision:{entry.Boundary}] {entry.Headline}{subject}");
            _output.WriteLine();
        }
    }

    public void WaveStarting(WaveNode wave, int index, int total)
    {
        lock (_gate)
        {
            _output.WriteLine($"===== Wave {index}/{total}: {wave.Dir} — {wave.Tasks.Count} task(s) =====");

            // Regenerate the wave-scoped diagram so it reflects the now-authored tasks before
            // execution begins (issue #359). Best-effort: failures are swallowed and never change
            // the run outcome or obscure the wave banner. Uses plain-URI fallback since output
            // may be redirected (CI, --no-ui). The same render fires at the JIT checkpoint in
            // RunCommand.PrintWaveHalt.
            if (GraphCommand.RenderWaveScoped(wave.Directory, TextWriter.Null))
            {
                string diagramHtml = Path.Combine(wave.Directory, "diagram.html");
                bool linkable = !Console.IsOutputRedirected;
                string link = RunCommand.Hyperlink(diagramHtml, linkable);
                _output.WriteLine($"  Wave diagram (focused): {link}");
            }
        }
    }

    public void WaveFinished(WaveNode wave, Core.Journal.WaveStatus status, bool skipped)
    {
        lock (_gate)
        {
            string verb = skipped
                ? "already complete — skipped (resume)"
                : status == Core.Journal.WaveStatus.Completed ? "completed" : $"halted ({status.ToString().ToLowerInvariant()})";
            _output.WriteLine($"===== Wave {wave.Dir}: {verb} =====");
            _output.WriteLine();
        }
    }

    // #511. The reported symptom was "looks like it finished the wave, but is stuck" — for a run that had
    // DIED. Replacing that death with a silent twelve-hour wait would trade one indistinguishable-from-hung
    // state for a longer one, so every wait prints, naming the LIMIT (not a generic "transient"), the reset
    // it is working from, when the next probe fires, and how long it has been waiting.
    public void WaveBreakdownPaused(
        WaveBreakdownContext context, string reason, TimeSpan wait, int probe,
        DateTimeOffset? resetInstant, TimeSpan waitedSoFar)
    {
        lock (_gate)
        {
            string reset = resetInstant is { } r ? $"; provider says it resets {r:HH:mm}" : "";
            string sofar = waitedSoFar > TimeSpan.Zero
                ? $"; waited {BreakdownProgress.FormatClock(waitedSoFar)} so far"
                : "";
            _output.WriteLine(
                $"[paused] {context.WaveDir}: PROVIDER LIMIT — {reason}{reset}. Probe {probe} in "
                + $"{BreakdownProgress.FormatClock(wait)}{sofar}. The run is HEALTHY and will resume by "
                + "itself; it does NOT count against retries.");
        }
    }

    public void WaveBreakdownStarting(WaveBreakdownContext context)
    {
        lock (_gate)
        {
            _breakdownContext = context;
            _breakdownSince = DateTimeOffset.UtcNow;
            _ceilingNoticed = false;

            // The wave banner WaveStarting cannot print here: it fires only AFTER the checkpoint, so on a
            // JIT plan this phase used to produce no line of any kind for up to half an hour (#469).
            _output.WriteLine(
                $"===== Wave {context.Index}/{context.Total}: {context.WaveDir} — JIT breakdown "
                + "(no tasks authored yet) =====");
            _output.WriteLine(
                $"[{BreakdownProgress.PlainTag}] {context.WaveDir}: authoring tasks; ceiling "
                + BreakdownProgress.FormatClock(context.Ceiling));
            _output.WriteLine($"[{BreakdownProgress.PlainTag}]   log dir: {context.BreakdownLogDir}");

            _breakdownTimer?.Dispose();
            var interval = TimeSpan.FromSeconds(BreakdownProgress.HeartbeatIntervalSeconds);
            _breakdownTimer = new Timer(_ => BreakdownHeartbeat(), null, interval, interval);
        }
    }

    public void WaveBreakdownFinished(
        WaveBreakdownContext context, TimeSpan elapsed, int authoredTaskCount, string? failureKind,
        WaveNode? authoredWave)
    {
        // Probe outside the gate — the settlement line reports what is on disk, not the last sample.
        BreakdownProgress.Snapshot snapshot = BreakdownProgress.Probe(
            context.TasksDirectory, context.StreamLogPath, context.IntentManifestPath, DateTimeOffset.UtcNow);

        Timer? stopped;
        lock (_gate)
        {
            stopped = _breakdownTimer;
            _breakdownTimer = null;
            _breakdownContext = null;
            _output.WriteLine(BreakdownProgress.PlainFinishLine(context.WaveDir, failureKind, elapsed, snapshot));
        }

        stopped?.Dispose(); // outside the gate — Dispose waits for an in-flight callback that wants the gate
    }

    /// <summary>
    /// One <see cref="BreakdownProgress.HeartbeatIntervalSeconds"/> heartbeat: the clock against the ceiling
    /// plus the same observed fragments the live table's phase row renders, so the two surfaces cannot report
    /// different counts. The 25-minute pre-announcement rides the first line past the threshold and fires
    /// ONCE — a countdown here would just be noise in a CI log.
    /// </summary>
    private void BreakdownHeartbeat()
    {
        WaveBreakdownContext? context;
        DateTimeOffset since;
        lock (_gate)
        {
            context = _breakdownContext;
            since = _breakdownSince;
        }

        if (context is null)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan elapsed = now - since;

        // Self-bound. A Ctrl+C propagates out of the invoker without ever reaching the Finished event, and
        // this observer is deliberately not IDisposable, so the heartbeat retires itself: no session can
        // outlive its own ceiling, and a stray [breakdown] line must not interleave with the exit summary.
        if (elapsed > context.Ceiling + TimeSpan.FromMinutes(1))
        {
            Timer? expired;
            lock (_gate)
            {
                expired = ReferenceEquals(_breakdownContext, context) ? _breakdownTimer : null;
                if (expired is not null)
                {
                    _breakdownTimer = null;
                    _breakdownContext = null;
                }
            }

            expired?.Dispose();
            return;
        }

        // Probing OUTSIDE the gate keeps filesystem latency off the event path, exactly as the live
        // observer's ticker does.
        BreakdownProgress.Snapshot snapshot = BreakdownProgress.Probe(
            context.TasksDirectory, context.StreamLogPath, context.IntentManifestPath, now);

        lock (_gate)
        {
            if (!ReferenceEquals(_breakdownContext, context))
            {
                return; // the phase settled while we were probing
            }

            string line = BreakdownProgress.PlainLine(context.WaveDir, elapsed, context.Ceiling, snapshot);
            if (!_ceilingNoticed
                && elapsed >= TimeSpan.FromMinutes(BreakdownProgress.CeilingNoticeMinutes)
                && elapsed < context.Ceiling)
            {
                _ceilingNoticed = true;
                line += $" (cut off at {BreakdownProgress.FormatClock(context.Ceiling)})";
            }

            _output.WriteLine(line);
        }
    }

    public void PlanHashMismatch(string previousPlanHash)
    {
        lock (_gate)
        {
            _output.WriteLine("================================================================");
            _output.WriteLine("WARNING: plan manifests changed since the last run.");
            _output.WriteLine($"  previous planHash: {previousPlanHash}");
            _output.WriteLine("  Resuming anyway — completed tasks are still treated as done.");
            _output.WriteLine("  Run 'guardrails run --fresh' to re-run from a clean slate.");
            _output.WriteLine("================================================================");
            _output.WriteLine();
        }
    }

    public void VerifierAdvisoryFound(string taskId, string finding)
    {
        lock (_gate)
        {
            // The DoR §6.5 run-start advisory (#229) — one line per affected task, before the DAG.
            // Tagged rather than banner-wrapped: §12.6 forbids a verifier condition from failing a
            // build, and a WARNING banner in the same stream that carries real failures costs the
            // operator a triage they do not owe. A run with no findings prints nothing here at all.
            _output.WriteLine($"[verifier-advisory] {taskId}: {finding}");
        }
    }

    public void OverwatchNoVerdict(string taskId, string reason)
    {
        lock (_gate)
        {
            // Issue #452 — the plain-output twin of the live line. Tagged like the other advisories
            // rather than banner-wrapped: the overwatcher gates nothing, so this is not a failure the
            // operator must triage. It exists so a supervisor that SPENT and produced nothing is
            // distinguishable from one that had nothing to report — previously it printed nothing at all.
            _output.WriteLine($"[overwatch] no verdict — {taskId}: {reason}");
        }
    }

    public void AttemptModelResolved(TaskNode task, int attempt, string model, string? requestedModel)
    {
        lock (_gate)
        {
            // Issue #349 — the plain-output twin of the live line, tagged like the other per-event
            // disclosures rather than banner-wrapped: a model that agrees with the route is not a failure
            // to triage, and under --no-ui the tailed log IS the record, so it must still be IN it. The
            // wording is LiveRunObserver's shared formatter, not a second copy: one owner means the two
            // surfaces cannot report the same attempt differently, and the attempt number is here because
            // a retry may well have escalated to another model.
            _output.WriteLine(
                $"[model] {task.Id} attempt-{attempt}: {LiveRunObserver.AttemptModelSummary(model, requestedModel)}");
        }
    }

    public void HostSlept(DateTimeOffset from, DateTimeOffset to, TimeSpan sleptFor, IReadOnlyList<string> inFlight)
    {
        lock (_gate)
        {
            // #810: under --no-ui the tailed log is the record, and a run whose host slept looks hung without this line.
            _output.WriteLine($"[host-slept] {HostSleepText.Line(from, to, sleptFor, inFlight)}");
        }
    }

    public void SuppliedResourcesCommitted(IReadOnlyList<string> paths, string commit, string by)
    {
        lock (_gate)
        {
            // Design 40 §2 step 3 / design 41 §6: a run whose base changed underneath it must say so — under
            // --no-ui the tailed log IS the record, and a silent base change is indistinguishable from a
            // harness bug when a later task behaves unexpectedly. `by` names the supplier so an operator's
            // own drain is never confusable with the overwatcher's auto-resolve.
            _output.WriteLine(
                $"[supplied] by {by}: {paths.Count} resource(s) committed {commit}: {string.Join(", ", paths)}");
        }
    }

    public void WaveDelivered(WaveNode wave, Core.Journal.WaveDeliveredRecord delivery)
    {
        lock (_gate)
        {
            // Design 39 §5: states exactly what the record says and infers nothing beyond it — Detail is
            // already the decision an override named (e.g. what --merge-on-success forced past), never
            // re-derived here.
            string covers = string.Join(", ", delivery.Covers);
            string detail = string.IsNullOrEmpty(delivery.Detail) ? "" : $" — {delivery.Detail}";
            _output.WriteLine($"[delivered] {wave.Dir}: {delivery.Commit} (covers {covers}){detail}");
        }
    }
}
