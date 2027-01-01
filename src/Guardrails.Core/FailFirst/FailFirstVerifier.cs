using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using Guardrails.Core.Execution;
using Guardrails.Core.Journal;
using Guardrails.Core.Loading;
using Guardrails.Core.Model;

namespace Guardrails.Core.FailFirst;

/// <summary>
/// Runs a plan's script checks against the commit a run would start from, and reports the ones that already pass
/// there (SSOT §12.5, issue #850). A check that accepts unchanged code says nothing about the work, so a task needs at
/// least one that rejects it, and so do the whole-repo gates.
///
/// <para>It runs the plan's scripts. Callers must be a command the operator asked for, never plain <c>validate</c> or
/// anything else that loads a plan to read it.</para>
/// </summary>
public static class FailFirstVerifier
{
    /// <summary>The guardrail shim's "aborted before a verdict" exit code (SSOT §4).</summary>
    private const int ShimAbortExitCode = 97;

    private const int NotExecutableExitCode = 126;
    private const int CommandNotFoundExitCode = 127;

    /// <summary>Checks that run in order in one tree: one task's, or the whole-repo gates.</summary>
    private sealed record Unit(string Label, string Path, TaskNode? Task, IReadOnlyList<GuardrailDefinition> Checks)
    {
        public IReadOnlyList<GuardrailDefinition> Scripts { get; } = [.. Checks.Where(c => c.Kind == ActionKind.Script)];
    }

    private sealed record Observation(GuardrailDefinition Check, FailFirstOutcome Outcome, string Detail);

    /// <param name="plan">A plan that loaded and validated without errors.</param>
    /// <param name="progress">One line per check as it finishes; called from several threads, one at a time.</param>
    /// <param name="cancellationToken">Cancels the pass; the worktrees are removed either way.</param>
    public static async Task<FailFirstReport> VerifyAsync(
        PlanDefinition plan, Action<string>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var diagnostics = new List<Diagnostic>();
        var notes = new List<string>();
        int checksRun = 0;

        FailFirstReport Report(bool noBase = false) =>
            new() { Diagnostics = diagnostics, Notes = notes, ChecksRun = checksRun, NoBase = noBase };

        WaveNode? wave = null;
        bool priorWaveCompleted = false;
        if (plan.IsWaved)
        {
            (wave, priorWaveCompleted) = NextWave(plan);
            if (wave is null)
            {
                notes.Add("every wave has completed, so there is nothing left to check.");
                return Report();
            }

            notes.Add($"only '{wave.Dir}' was checked: later waves start from code that does not exist yet.");
        }

        List<Unit> units = Units(plan, wave, notes);
        if (units.Count == 0)
        {
            notes.Add("there are no script checks to run.");
            return Report();
        }

        try
        {
            string planBranch = "refs/heads/guardrails/" + Path.GetFileName(Path.TrimEndingDirectorySeparator(plan.PlanDirectory));
            (string Repo, string Sha)? found = priorWaveCompleted
                ? FailFirstTree.FindBase(plan.Workspace, planBranch, cancellationToken)
                : null;
            string baseName = found is null ? "HEAD" : planBranch["refs/heads/".Length..];
            found ??= FailFirstTree.FindBase(plan.Workspace, "HEAD", cancellationToken);
            if (found is not { } start)
            {
                diagnostics.Add(Error(DiagnosticCodes.FailFirstInconclusive, plan.PlanDirectory,
                    $"Could not run the fail-first check: the workspace '{plan.Workspace}' is not in a git repository "
                    + "with a commit, so there is no base to check against."));
                return Report(noBase: true);
            }

            var gate = new object();
            void Say(string line)
            {
                lock (gate) { progress?.Invoke(line); }
            }

            int total = units.Sum(u => u.Scripts.Count);
            Say($"Fail-first: running {total} check(s) against {baseName} ({start.Sha[..8]}) in a throwaway worktree.");

            int lanes = Math.Clamp(plan.Config.MaxParallelism, 1, units.Count);
            using FailFirstTree tree = FailFirstTree.Create(plan, start.Repo, start.Sha, lanes, cancellationToken);
            var runner = new ScriptUnitRunner(new ProcessRunner(), InterpreterMap.CreateDefault(plan.Config));

            List<GuardrailDefinition> preflights = [.. plan.PlanPreflights, .. wave?.Preflights ?? []];
            if (!await PreflightsPassAsync(plan, preflights, tree, runner, diagnostics, Say, cancellationToken)
                    .ConfigureAwait(false))
            {
                return Report();
            }

            var observed = new Observation[units.Count][];
            var queue = new ConcurrentQueue<int>(Enumerable.Range(0, units.Count));
            await Task.WhenAll(Enumerable.Range(0, lanes).Select(lane => Task.Run(async () =>
            {
                while (queue.TryDequeue(out int index))
                {
                    observed[index] = await RunUnitAsync(plan, units[index], lane, tree, runner, Say, cancellationToken)
                        .ConfigureAwait(false);
                }
            }, cancellationToken))).ConfigureAwait(false);

            checksRun = total;
            for (int i = 0; i < units.Count; i++)
            {
                Judge(units[i], observed[i], diagnostics, notes);
            }

            if (preflights.All(p => p.Kind != ActionKind.Script)
                && units.All(u => u.Scripts.All(c => c.PassesOnBase is null)))
            {
                notes.Add("nothing here proves the base can run these checks: the plan has no preflight and no check "
                          + "declared \"passesOnBase\". If a tool is missing, every check fails and looks like a good one.");
            }

            return Report();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                   && ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(Error(DiagnosticCodes.FailFirstInconclusive, plan.PlanDirectory,
                $"Could not run the fail-first check: {ex.Message}"));
            return Report();
        }
        catch (InvalidOperationException) when (cancellationToken.IsCancellationRequested)
        {
            // ScopeGit reports a cancelled git call this way.
            throw new OperationCanceledException(cancellationToken);
        }
    }

    /// <summary>The first wave not recorded as completed, and whether any wave was.</summary>
    private static (WaveNode? Wave, bool PriorCompleted) NextWave(PlanDefinition plan)
    {
        IReadOnlyDictionary<string, WaveJournalEntry>? recorded = null;
        string journal = RunJournal.PathFor(plan.PlanDirectory);
        if (File.Exists(journal))
        {
            try
            {
                recorded = JournalReader.Read(journal).Waves;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // No usable record: nothing is known to have completed, so start from the first wave.
            }
        }

        bool Completed(WaveNode w) =>
            recorded is not null && recorded.TryGetValue(w.Dir, out WaveJournalEntry? e) && e.Status == WaveStatus.Completed;

        return (plan.Waves.FirstOrDefault(w => !Completed(w)), plan.Waves.Any(Completed));
    }

    private static List<Unit> Units(PlanDefinition plan, WaveNode? wave, List<string> notes)
    {
        var units = new List<Unit>();
        foreach (TaskNode task in wave?.Tasks ?? plan.Tasks)
        {
            units.Add(new Unit($"task '{task.Id}'", task.Directory, task, task.Guardrails));
        }

        List<GuardrailDefinition> gates = [.. wave?.Guardrails ?? [], .. plan.PlanGuardrails];
        if (gates.Count > 0)
        {
            units.Add(new Unit("the whole-repo gates", Path.GetDirectoryName(gates[0].Path)!, null, gates));
        }

        foreach (Unit unit in units.Where(u => u.Scripts.Count == 0))
        {
            notes.Add($"{unit.Label}: only prompt checks, which are not run here, so nothing is known about them.");
        }

        return [.. units.Where(u => u.Scripts.Count > 0)];
    }

    /// <summary>
    /// Preflights must PASS on the base, so they double as proof that it can run the plan at all. When one does not,
    /// every other result would be meaningless.
    /// </summary>
    private static async Task<bool> PreflightsPassAsync(
        PlanDefinition plan, List<GuardrailDefinition> preflights, FailFirstTree tree, ScriptUnitRunner runner,
        List<Diagnostic> diagnostics, Action<string> say, CancellationToken cancellationToken)
    {
        List<GuardrailDefinition> scripts = [.. preflights.Where(p => p.Kind == ActionKind.Script)];
        if (scripts.Count == 0)
        {
            return true;
        }

        tree.Reset(0, cancellationToken);
        bool passed = true;
        foreach (GuardrailDefinition preflight in scripts)
        {
            Observation seen = await RunCheckAsync(plan, null, preflight, 0, tree, runner, cancellationToken)
                .ConfigureAwait(false);
            say($"  preflight {preflight.Name}: {seen.Detail}");
            if (seen.Outcome != FailFirstOutcome.Passes)
            {
                passed = false;
                diagnostics.Add(Error(DiagnosticCodes.FailFirstInconclusive, preflight.Path,
                    $"Preflight '{preflight.Name}' does not pass on the base ({seen.Detail}), so no other check was run: "
                    + "the base cannot run this plan. Files git does not track (node_modules, a virtual environment) are "
                    + "not in the worktree; if the plan needs them, a setup step must create them."));
            }
        }

        return passed;
    }

    private static async Task<Observation[]> RunUnitAsync(
        PlanDefinition plan, Unit unit, int lane, FailFirstTree tree, ScriptUnitRunner runner,
        Action<string> say, CancellationToken cancellationToken)
    {
        tree.Reset(lane, cancellationToken);
        var results = new Observation[unit.Scripts.Count];
        for (int i = 0; i < results.Length; i++)
        {
            results[i] = await RunCheckAsync(plan, unit.Task, unit.Scripts[i], lane, tree, runner, cancellationToken)
                .ConfigureAwait(false);
            say($"  {unit.Task?.Id ?? "gate"}/{unit.Scripts[i].Name}: {results[i].Detail}");
        }

        return results;
    }

    private static async Task<Observation> RunCheckAsync(
        PlanDefinition plan, TaskNode? task, GuardrailDefinition check, int lane, FailFirstTree tree,
        ScriptUnitRunner runner, CancellationToken cancellationToken)
    {
        string workspace = tree.Workspace(lane);
        string directory = string.IsNullOrWhiteSpace(task?.Action.WorkingDirectory)
            ? workspace
            : Path.GetFullPath(Path.Combine(tree.PlanCopy(lane), task.Action.WorkingDirectory));
        int seconds = check.TimeoutSeconds ?? task?.TimeoutSeconds ?? plan.Config.DefaultTimeoutSeconds;

        ProcessResult result;
        try
        {
            result = await runner.RunAsync(
                tree.InPlanCopy(lane, check.Path), check.Args, directory, EnvironmentFor(task, lane, tree),
                TimeSpan.FromSeconds(seconds), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            return new Observation(check, FailFirstOutcome.Inconclusive, $"could not start ({ex.Message})");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Classify(check, result, seconds);
    }

    private static Observation Classify(GuardrailDefinition check, ProcessResult result, int seconds)
    {
        if (result.Succeeded)
        {
            return new Observation(check, FailFirstOutcome.Passes, "passes");
        }

        string? why = result switch
        {
            { TimedOut: true } => $"timed out after {seconds}s",
            { ExitCode: ProcessRunner.TimeoutExitCode } => "could not start",
            { ExitCode: ShimAbortExitCode } when check.Path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) =>
                "aborted before a verdict",
            { ExitCode: NotExecutableExitCode } => "exit 126, a command could not be run",
            { ExitCode: CommandNotFoundExitCode } => "exit 127, a command was not found",
            _ => null
        };
        // What it said is shown for a failure too: it is how a reader spots a check that fails for the wrong reason.
        string? said = why is null
            ? LastLine(result.StandardOutput) ?? LastLine(result.StandardError)
            : LastLine(result.StandardError) ?? LastLine(result.StandardOutput);
        string detail = why ?? $"fails (exit {result.ExitCode})";
        return new Observation(
            check, why is null ? FailFirstOutcome.Fails : FailFirstOutcome.Inconclusive, said is null ? detail : $"{detail}: {said}");
    }

    private static string? LastLine(string text)
    {
        string? line = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        return line is { Length: > 200 } ? line[..200] + "..." : line;
    }

    /// <summary>
    /// The §5.1 environment a run gives the check, pointed at this lane: a task's first attempt whose action did and said
    /// nothing, or the plan-level contract for a gate or preflight.
    /// </summary>
    private static Dictionary<string, string> EnvironmentFor(TaskNode? task, int lane, FailFirstTree tree)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GUARDRAILS_WORKSPACE"] = tree.Workspace(lane),
            ["GUARDRAILS_ACTION_STDOUT"] = string.Empty,
            ["GUARDRAILS_ACTION_STDERR"] = string.Empty,
            ["GUARDRAILS_ACTION_RESULT"] = string.Empty
        };
        if (task is null)
        {
            return env;
        }

        string scratch = tree.Scratch(lane);
        string Empty(string name, string content = "")
        {
            string path = Path.Combine(scratch, name);
            File.WriteAllText(path, content);
            return path;
        }

        string seed = Path.Combine(tree.PlanCopy(lane), "state", "seed.json");
        env["GUARDRAILS_PLAN_DIR"] = tree.PlanCopy(lane);
        env["GUARDRAILS_TASK_ID"] = task.Id;
        env["GUARDRAILS_TASK_DIR"] = tree.InPlanCopy(lane, task.Directory);
        env["GUARDRAILS_ATTEMPT"] = "1";
        env["GUARDRAILS_STATE_IN"] = File.Exists(seed) ? seed : Empty("state.json", "{}");
        env["GUARDRAILS_LOG_DIR"] = scratch;
        env["GUARDRAILS_ACTION_STDOUT"] = Empty("action-stdout.log");
        env["GUARDRAILS_ACTION_STDERR"] = Empty("action-stderr.log");
        env["GUARDRAILS_ACTION_RESULT"] = Path.Combine(scratch, "action-result.json");
        foreach (KeyValuePair<string, string> extra in task.Action.Env)
        {
            env[extra.Key] = extra.Value;
        }

        return env;
    }

    private static void Judge(Unit unit, Observation[] results, List<Diagnostic> diagnostics, List<string> notes)
    {
        foreach (Observation r in results.Where(r => r.Check.PassesOnBase is not null && r.Outcome == FailFirstOutcome.Fails))
        {
            diagnostics.Add(Error(DiagnosticCodes.DeclaredPassFailsOnBase, r.Check.Path,
                $"Check '{r.Check.Name}' is declared \"passesOnBase\" (\"{r.Check.PassesOnBase}\") but it {r.Detail} on the "
                + "base. Either the declaration is wrong, or the base is already broken."));
        }

        foreach (Observation r in results.Where(r => r.Check.PassesOnBase is null && r.Outcome == FailFirstOutcome.Passes))
        {
            diagnostics.Add(Warning(DiagnosticCodes.CheckPassesOnBase, r.Check.Path,
                $"Check '{r.Check.Name}' of {unit.Label} already passes on the base, so it proves nothing about the work. "
                + "Make it test what the work changes, or, if it is meant to pass from the start, say why in "
                + $"'{Path.GetFileNameWithoutExtension(r.Check.Path)}.json': {{ \"passesOnBase\": \"<why>\" }}."));
        }

        List<Observation> unknown = [.. results.Where(r => r.Outcome == FailFirstOutcome.Inconclusive)];
        if (results.Any(r => r.Check.PassesOnBase is null && r.Outcome == FailFirstOutcome.Fails))
        {
            // Another check settles it, so an unknown one cannot change the answer.
            notes.AddRange(unknown.Select(r => $"{unit.Label}: check '{r.Check.Name}' gave no verdict ({r.Detail})."));
        }
        else if (unknown.Count > 0)
        {
            diagnostics.AddRange(unknown.Select(r => Error(DiagnosticCodes.FailFirstInconclusive, r.Check.Path,
                $"Cannot tell whether {unit.Label} has a check that fails on the base: '{r.Check.Name}' gave no verdict "
                + $"({r.Detail}), and no other check fails there.")));
        }
        else if (results.All(r => r.Check.PassesOnBase is not null))
        {
            diagnostics.Add(Warning(DiagnosticCodes.EveryCheckDeclaredPassing, unit.Path,
                $"Every script check of {unit.Label} is declared \"passesOnBase\", so none of them shows the work was done. "
                + "That can be right for a pure refactor; otherwise add a check that fails until the work is done."));
        }
        else if (unit.Task is not null)
        {
            diagnostics.Add(Error(DiagnosticCodes.TaskHasNoFailingCheck, unit.Path,
                $"No check of {unit.Label} fails on the base, so the task would go green with no work done. Add a check "
                + "that fails until the work is done."));
        }
        else
        {
            diagnostics.Add(Error(DiagnosticCodes.NoGateFailsOnBase, unit.Path,
                "No whole-repo gate fails on the base, so the plan would finish green with no work done. Add a gate that "
                + "fails until the plan's work is in, such as a run of the tests it must make pass."));
        }
    }

    private static Diagnostic Error(string code, string path, string message) =>
        new() { Severity = DiagnosticSeverity.Error, Code = code, Path = path, Message = message };

    private static Diagnostic Warning(string code, string path, string message) =>
        new() { Severity = DiagnosticSeverity.Warning, Code = code, Path = path, Message = message };
}
