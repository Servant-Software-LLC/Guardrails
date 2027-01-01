using Guardrails.Core.Execution;
using Guardrails.Core.Model;
using Guardrails.Core.Prompts;
using Guardrails.Core.Journal;

namespace Guardrails.Cli;

/// <summary>
/// Before the first task, and again on every resume: prove that each <c>claude</c> block the plan declares runs the
/// containment hook (#848, SSOT §9.4.1). The run halts when one does not.
/// </summary>
public static class ContainmentHookPhase
{
    /// <summary>The fixed start of the one line printed per block. Scripts grep for it, so it is a contract (SSOT §9.4.1).</summary>
    public const string LinePrefix = "Containment hook: ";

    private const string HeadlinePrefix = "containment hook check FAILED — halting before scheduling any task: ";

    /// <summary>
    /// Off in the test assemblies, whose fake <c>claude</c> scripts speak no API and count their calls; the check's own
    /// tests turn it on for their flow.
    /// </summary>
    public static bool EnabledByDefault { get; set; } = true;

    private static readonly AsyncLocal<bool?> Override = new();

    /// <summary>Test seam: overrides <see cref="EnabledByDefault"/> for this async flow only.</summary>
    public static bool? EnabledHere
    {
        get => Override.Value;
        set => Override.Value = value;
    }

    /// <param name="projectRoot">The tree the run's sessions are built from: its committed project settings apply to them.</param>
    public static async Task<bool> EvaluateAsync(
        PlanDefinition plan, RunJournal journal, bool worktreeMode, string projectRoot, TextWriter output,
        CancellationToken cancellationToken)
    {
        PromptRunnerConfig[] blocks = Blocks(plan, worktreeMode);
        if (!(Override.Value ?? EnabledByDefault) || blocks.Length == 0)
        {
            return true;
        }

        string claude = Path.Combine(projectRoot, ".claude");
        // An untracked settings.local.json never reaches a worktree, so it counts only when sessions run in the checkout.
        string[] projectSettings = worktreeMode
            ? [Path.Combine(claude, "settings.json")]
            : [Path.Combine(claude, "settings.json"), Path.Combine(claude, "settings.local.json")];

        ContainmentProbeResult[] results = await Task.WhenAll(
            blocks.Select(block => ContainmentProbe.RunAsync(block, projectSettings, cancellationToken))).ConfigureAwait(false);

        var failures = new List<PlanPreflightCheck>();
        foreach ((PromptRunnerConfig block, ContainmentProbeResult result) in blocks.Zip(results))
        {
            string word = result.Outcome switch
            {
                ContainmentProbeOutcome.Active => "ACTIVE",
                ContainmentProbeOutcome.NotActive => "NOT ACTIVE",
                ContainmentProbeOutcome.NoWriteTool => "NOT NEEDED",
                _ => "UNCONFIRMED"
            };
            output.WriteLine($"{LinePrefix}{word} (runner '{block.Name}'): {result.Detail}");

            // A gateway block's whole environment is ours, so silence there is a fault. A direct block's login or wrapper
            // can refuse a stand-in for reasons that say nothing about the hook, so that only warns.
            if (result.Outcome == ContainmentProbeOutcome.NotActive
                || (result.Outcome == ContainmentProbeOutcome.Unconfirmed && block.IsClaudeGateway))
            {
                failures.Add(new PlanPreflightCheck
                {
                    Name = $"containment hook of runner '{block.Name}'",
                    Passed = false,
                    Reason = result.Detail + " " + Remedy(result.Outcome)
                });
            }
            else if (result.Outcome == ContainmentProbeOutcome.Unconfirmed)
            {
                output.WriteLine("  WARNING: the run goes on, but nothing has shown that writes outside the worktree are blocked.");
            }
        }

        if (failures.Count == 0)
        {
            return true;
        }

        ClaudeGatewayPreflight.RecordHalt(plan, journal, failures, HeadlinePrefix);
        return false;
    }

    private static string Remedy(ContainmentProbeOutcome outcome) => outcome == ContainmentProbeOutcome.NotActive
        ? "Agents in this run could write anywhere. Look for \"disableAllHooks\" in your Claude settings, a managed policy "
          + "that allows only managed hooks, or a --settings file in the block's extraArgs. If there is none, this Claude "
          + "Code version may be dropping the harness's settings file: report it with `claude --version`."
        : "Check that the block's `command` starts Claude Code.";

    /// <summary>
    /// Every claude block, when the run attaches a hook at all: always in worktree mode, and for a declared writeScope in
    /// serial mode. A waved plan's later tasks are not written yet, so it always counts as having prompts.
    /// </summary>
    private static PromptRunnerConfig[] Blocks(PlanDefinition plan, bool worktreeMode)
    {
        bool dispatches = plan.IsWaved || plan.Tasks.Any(t =>
            t.Action.Kind == ActionKind.Prompt || (worktreeMode && t.Guardrails.Any(g => g.Kind == ActionKind.Prompt)));
        bool attachesHook = worktreeMode || plan.IsWaved || plan.Tasks.Any(t => t.WriteScope is not null);
        return dispatches && attachesHook
            ? [.. plan.Config.PromptRunners.Values
                .Where(b => b.Kind == PromptRunnerKind.Claude).OrderBy(b => b.Name, StringComparer.Ordinal)]
            : [];
    }
}
