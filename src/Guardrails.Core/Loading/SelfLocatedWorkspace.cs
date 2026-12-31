using System.Text.RegularExpressions;

namespace Guardrails.Core.Loading;

/// <summary>
/// Finds a check that reaches the REPOSITORY from its own script path instead of from
/// <c>GUARDRAILS_WORKSPACE</c> or the cwd (GR2091, issue #858). A check script always runs from the plan folder in the
/// operator's checkout, so in worktree mode such a check inspects the wrong tree and can never see the task's work.
/// <para>
/// Self-location alone is NOT the defect: a check may read a file inside its own plan folder that way, and the
/// plan-breakdown skill prescribes it for <c>decisions.md</c>. Only climbing ABOVE the plan folder is reported.
/// </para>
/// </summary>
internal static class SelfLocatedWorkspace
{
    private const RegexOptions Options = RegexOptions.Compiled | RegexOptions.CultureInvariant;

    /// <summary>The script's own path, as sh, Python and PowerShell spell it.</summary>
    private static readonly Regex SelfPath = new(
        @"\bdirname\b[^\r\n]*(?:\$0\b|\$\{0\}|\$\{?BASH_SOURCE\b)|\$\{(?:0|BASH_SOURCE(?:\[0\])?)%/\*\}|\b__file__\b"
        + @"|(?i:\$PSScriptRoot\b|\$PSCommandPath\b|\$MyInvocation\.MyCommand\b)",
        Options);

    /// <summary><c>../../..</c> in either separator, or <c>'..', '..'</c> as path-join arguments.</summary>
    private static readonly Regex Climb = new(
        @"(?<![\w.])\.\.(?:[\\/]+\.\.)*(?![\w.])|(?<q>['""])\.\.\k<q>(?:\s*,\s*(?<r>['""])\.\.\k<r>)+", Options);

    private static readonly Regex DotDot = new(@"\.\.", Options);
    private static readonly Regex PythonParentsIndex = new(@"\.parents\[\s*(?<n>\d{1,3})\s*\]", Options);
    private static readonly Regex PythonParentChain = new(@"(?:\.parent\b){2,}", Options);
    private static readonly Regex PythonParent = new(@"\.parent\b", Options);
    private static readonly Regex DirnameCall = new(@"\bdirname\b", Options);
    private static readonly Regex SplitPathCall = new(@"\bSplit-Path\b", Options | RegexOptions.IgnoreCase);
    private static readonly Regex GitTopLevel = new(@"\brev-parse\b[^\r\n]*--show-toplevel\b", Options);

    /// <summary>
    /// True when <paramref name="body"/> (comment lines already removed) climbs more than
    /// <paramref name="levelsToPlanFolder"/> directories up from the script's own directory, or asks git for the
    /// checkout that directory is in. A body that reads <c>GUARDRAILS_WORKSPACE</c> at all is never reported.
    /// </summary>
    internal static bool Escapes(string body, int levelsToPlanFolder)
    {
        if (body.Contains("GUARDRAILS_WORKSPACE", StringComparison.Ordinal) || !SelfPath.IsMatch(body))
        {
            return false;
        }

        // Body-wide: the self path is usually held in a variable and climbed from on a later line.
        if (Climb.Matches(body).Any(m => DotDot.Count(m.Value) > levelsToPlanFolder)
            || PythonParentsIndex.Matches(body).Any(m => int.Parse(m.Groups["n"].Value) > levelsToPlanFolder)
            || PythonParentChain.Matches(body).Any(m => PythonParent.Count(m.Value) - 1 > levelsToPlanFolder))
        {
            return true;
        }

        // The first dirname only reaches the script's own directory; $PSScriptRoot is already that directory.
        return body.Split('\n').Where(line => SelfPath.IsMatch(line)).Any(line =>
            GitTopLevel.IsMatch(line)
            || DirnameCall.Count(line) - 1 > levelsToPlanFolder
            || SplitPathCall.Count(line) > levelsToPlanFolder);
    }
}
