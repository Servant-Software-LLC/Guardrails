using Guardrails.Core.Loading;

namespace Guardrails.Core.FailFirst;

/// <summary>What a check did on the base commit (SSOT §12.5).</summary>
public enum FailFirstOutcome
{
    /// <summary>It reached a verdict and rejected the base.</summary>
    Fails,

    /// <summary>It accepted the base, so it says nothing about the work.</summary>
    Passes,

    /// <summary>It never reached a verdict (timeout, abort, command not found). Never counted as <see cref="Fails"/>.</summary>
    Inconclusive
}

/// <summary>The outcome of a fail-first pass (SSOT §12.5, issue #850).</summary>
public sealed record FailFirstReport
{
    /// <summary>The findings, in plan order.</summary>
    public required IReadOnlyList<Diagnostic> Diagnostics { get; init; }

    /// <summary>Facts the reader needs that are not findings: what was not checked, and why.</summary>
    public required IReadOnlyList<string> Notes { get; init; }

    /// <summary>How many script checks ran on the base, preflights not counted.</summary>
    public required int ChecksRun { get; init; }

    /// <summary>The workspace is not in a git repository with a commit, so there is no base to check against.</summary>
    public bool NoBase { get; init; }

    /// <summary>At least one finding says the PLAN is wrong, as opposed to "could not tell".</summary>
    public bool PlanIsWrong => Diagnostics.Any(d =>
        d.Severity == DiagnosticSeverity.Error && d.Code != DiagnosticCodes.FailFirstInconclusive);

    /// <summary>The pass could not tell, and nothing else is known to be wrong.</summary>
    public bool IsInconclusive =>
        !PlanIsWrong && Diagnostics.Any(d => d.Code == DiagnosticCodes.FailFirstInconclusive);
}
