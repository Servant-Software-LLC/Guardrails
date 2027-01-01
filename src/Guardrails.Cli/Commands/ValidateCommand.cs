using System.CommandLine;
using Guardrails.Core.FailFirst;

namespace Guardrails.Cli.Commands;

/// <summary>
/// <c>guardrails validate [folder]</c> — load + validate a plan folder, print
/// diagnostics, and exit 0 (clean) or 1 (errors). Defaults to the current directory.
///
/// <para>Plain <c>validate</c> is static and never runs a plan's scripts. <c>--fail-first</c> (SSOT §12.5, #850) is the
/// one opt-in exception: it runs the checks against the base commit.</para>
/// </summary>
public static class ValidateCommand
{
    public static Command Create(IConsoleIo io)
    {
        var folderArgument = FolderArgument.Create();

        var command = new Command("validate", "Validate a plan folder without running it.");
        command.Add(folderArgument);

        var failFirstOption = new Option<bool>("--fail-first")
        {
            Description = "Also RUN the plan's check scripts against the current commit, in a throwaway worktree, and fail "
                + "when a task or the whole-repo gates have none that fails there. Only use it on a plan you trust."
        };
        command.Add(failFirstOption);

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            string folder = FolderArgument.ResolveAndAnnounce(parseResult.GetValue(folderArgument), io.Out);
            return parseResult.GetValue(failFirstOption)
                ? await RunFailFirstAsync(folder, io, cancellationToken)
                : Run(folder, io);
        });

        return command;
    }

    internal static int Run(string folder, IConsoleIo io) => Report(folder, PlanProbe.LoadAndValidate(folder), null, io);

    private static async Task<int> RunFailFirstAsync(string folder, IConsoleIo io, CancellationToken cancellationToken)
    {
        PlanProbe.Result result = PlanProbe.LoadAndValidate(folder);
        if (result.HasErrors || result.Plan is null)
        {
            int exit = Report(folder, result, null, io);
            io.Out.WriteLine("--fail-first did NOT run: fix the errors above first.");
            return exit;
        }

        FailFirstReport failFirst;
        try
        {
            failFirst = await FailFirstVerifier.VerifyAsync(result.Plan, io.Out.WriteLine, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            io.Out.WriteLine("CANCELLED: the fail-first check did not finish. Its worktrees were removed.");
            return ExitCodes.HarnessError;
        }

        return Report(
            folder, result with { Diagnostics = [.. result.Diagnostics, .. failFirst.Diagnostics] }, failFirst, io);
    }

    private static int Report(string folder, PlanProbe.Result result, FailFirstReport? failFirst, IConsoleIo io)
    {
        // Issue #564: which CHECK SET produced the verdict below. Computed before anything is printed
        // so the GR2072 warning (binary predates the tree's checks) travels with the plan diagnostics
        // rather than trailing them. The plan folder is searched first, the working directory second,
        // so `validate ../other/plan` run from inside a Guardrails checkout is still covered.
        Core.Loading.CheckSetReport checkSet = Core.Loading.CheckSetProbe.Describe(
            GuardrailsVersion.Current,
            SafeFullPath(folder),
            Directory.GetCurrentDirectory());

        // The review-marker nudge (GR2025, WARNING — SSOT §13, issue #79) is surfaced at the command
        // layer, not inside the pure semantic validator: a missing/stale /guardrails-review marker is
        // an honest nudge, never a gate. Append it to the printed diagnostics; a warning never fails
        // validate's exit code (HasErrors counts errors only).
        var diagnostics = new List<Core.Loading.Diagnostic>(result.Diagnostics);
        if (result.Plan is not null)
        {
            // The #477 floor (doc 19 §3.2): on a WAVED plan, say how many waves the plan intends versus how
            // many it declares. Printed unconditionally — GR2062 is correctly silent through the healthy
            // one-ahead state, and this line is what keeps that state visible instead of looking like
            // agreement. Null (and so unprinted) on a flat plan.
            if (Core.Model.WaveIntentSummary.Describe(result.Plan) is { } waveLine)
            {
                io.Out.WriteLine(waveLine);
            }

            // One nudge per attestation target: a flat plan yields at most one (unchanged); a WAVED plan
            // yields one per authored, unattested wave and no plan-level line (issues #472/#488).
            diagnostics.AddRange(Core.Loading.PlanValidator.ReviewMarkerDiagnostics(
                result.Plan, Core.Review.ReviewNudgeSurface.Validate));
        }

        if (checkSet.StaleBinaryWarning is { } staleBinary)
        {
            diagnostics.Add(staleBinary);
        }

        PlanProbe.PrintDiagnostics(diagnostics, io.Out);

        // Issue #460: loading errors suppress the semantic half entirely, and the check-set banner below
        // names the WHOLE set. Without this line the reader is told which checks exist and shown a report
        // half of them never contributed to - the "recorded but not true" shape, one layer up from the
        // guardrails it exists to police. Say it BEFORE the banner so the banner is read in its light.
        if (!result.SemanticValidationRan)
        {
            io.Out.WriteLine(
                "NOTE: semantic validation did NOT run - the loading errors above suppressed it, because a "
                + "half-loaded model produces cascading diagnostics an author cannot act on. Fix them and "
                + "re-run: there may be more problems this pass could not see.");
        }

        // #558: where an operator meets a code for the first time is right here, and until now there was
        // nowhere to go with it — the only catalogue was the XML doc comments in a source file, which a
        // consumer of the packaged tool does not have. Printed only when something actually fired, so a
        // clean run stays clean, and printed BEFORE the banner and verdict because the verdict must remain
        // the last line (callers tail it).
        if (diagnostics.Count > 0)
        {
            io.Out.WriteLine();
            io.Out.WriteLine(
                "What does a code mean? Run 'guardrails diagnostics <code>' (e.g. "
                + $"'guardrails diagnostics {diagnostics[0].Code}') — read-only, no plan folder needed.");
        }

        // The check set is printed on EVERY run, immediately above the verdict it scopes — a clean
        // result is only as good as the checks that produced it, and before #564 nothing said what
        // those were. It sits BEFORE the verdict so the verdict stays the last line, which is what
        // callers tail. GR2072 never changes the exit code (warnings never do).
        io.Out.WriteLine(checkSet.SummaryLine);

        foreach (string note in failFirst?.Notes ?? [])
        {
            io.Out.WriteLine($"NOTE: fail-first: {note}");
        }

        if (failFirst is { IsInconclusive: true })
        {
            io.Out.WriteLine("\nINCONCLUSIVE: the fail-first check could not tell. This does not mean the plan is bad; see GR2096 above.");
            return ExitCodes.HarnessError;
        }

        if (result.HasErrors)
        {
            int errorCount = diagnostics.Count(d => d.Severity == Core.Loading.DiagnosticSeverity.Error);
            io.Out.WriteLine($"\nFAILED: {errorCount} error(s).");
            return ExitCodes.HarnessError;
        }

        if (failFirst is { ChecksRun: > 0 })
        {
            io.Out.WriteLine($"Fail-first: {failFirst.ChecksRun} check(s) run on the base, 0 errors.");
        }

        io.Out.WriteLine("OK: plan is valid.");
        return ExitCodes.Success;
    }

    /// <summary>
    /// The absolute form of <paramref name="folder"/>, or null when the path cannot be resolved.
    /// The check-set probe is provenance reporting, never a gate: a malformed folder argument must
    /// reach the loader's own GR1001, not throw out of a reporting call.
    /// </summary>
    private static string? SafeFullPath(string folder)
    {
        try
        {
            return Path.GetFullPath(folder);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return null;
        }
    }
}
