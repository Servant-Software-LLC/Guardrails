using Guardrails.Core.Loading;

namespace Guardrails.Core.Tests;

/// <summary>#858 / GR2091 — a check that finds the repository from its own path checks the wrong tree in worktree mode.</summary>
public sealed class SelfLocatedCheckTests : IDisposable
{
    private readonly string _plan = Path.Combine(Path.GetTempPath(), "gr-858-" + Guid.NewGuid().ToString("N"), "plan");

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_plan)!, recursive: true);

    [Theory]
    [InlineData("a.sh", "d=\"$(dirname \"$0\")\" || exit 1\ncd \"$d/../../../../..\" || exit 1\ntest -f x.py")] // the reported instance
    [InlineData("a.sh", "cd \"$(dirname \"${BASH_SOURCE[0]}\")/../../../..\"")]
    [InlineData("a.sh", "root=$(git -C \"$(dirname \"$0\")\" rev-parse --show-toplevel)")]
    [InlineData("a.py", "root = Path(__file__).resolve().parents[4]")]
    [InlineData("a.py", "root = Path(__file__).parent.parent.parent.parent.parent")]
    [InlineData("a.py", "here = os.path.dirname(__file__)\nroot = os.path.join(here, '..', '..', '..', '..')")]
    [InlineData("a.ps1", "Set-Location (Join-Path $PSScriptRoot '..\\..\\..\\..')")]
    public void ClimbingAboveThePlanFolder_IsWarned(string file, string body)
    {
        Diagnostic d = Assert.Single(Validate(file, body));
        Assert.Equal(DiagnosticSeverity.Warning, d.Severity);
        Assert.Contains(file, d.Message, StringComparison.Ordinal);
        Assert.Contains("GUARDRAILS_WORKSPACE", d.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a.sh", "cd \"$GUARDRAILS_WORKSPACE\" && test -f x.py")]
    [InlineData("a.sh", "test -f x.py")]
    [InlineData("a.sh", "cd \"${GUARDRAILS_WORKSPACE:-$(dirname \"$0\")/../../../..}\"")]
    [InlineData("a.sh", ". \"$(dirname \"$0\")/lib.sh\"")]
    [InlineData("a.sh", "test -f \"$(dirname \"$0\")/../../../decisions.md\"")] // exactly the plan folder
    [InlineData("a.sh", "# cd \"$(dirname \"$0\")/../../../../..\"\ntest -f x.py")]
    [InlineData("a.sh", "grep -q ../../../../lib x.py")] // climbs, but not from its own path
    [InlineData("a.py", "plan = Path(__file__).resolve().parents[3]")]
    [InlineData("a.ps1", "$planRoot = Split-Path -Parent $PSScriptRoot")]
    public void WorkspaceCwdOrPlanFolderPaths_AreSilent(string file, string body) => Assert.Empty(Validate(file, body));

    [Fact]
    public void APlanRootGate_IsMeasuredFromItsOwnFolder()
    {
        Assert.Single(Validate("a.sh", "cd \"$(dirname \"$0\")/../..\"", planGate: true));
        Assert.Empty(Validate("a.sh", "cat \"$(dirname \"$0\")/../decisions.md\"", planGate: true));
    }

    private List<Diagnostic> Validate(string file, string body, bool planGate = false)
    {
        string task = Path.Combine(_plan, "tasks", "01-a");
        string checks = Path.Combine(planGate ? _plan : task, "guardrails");
        if (Directory.Exists(_plan))
        {
            Directory.Delete(_plan, recursive: true);
        }

        Directory.CreateDirectory(Path.Combine(task, "guardrails"));
        Directory.CreateDirectory(checks);
        File.WriteAllText(Path.Combine(_plan, "guardrails.json"), "{ \"version\": 1 }");
        File.WriteAllText(Path.Combine(task, "task.json"), "{ \"description\": \"t\", \"dependsOn\": [] }");
        File.WriteAllText(Path.Combine(task, "action.sh"), "exit 0\n");
        File.WriteAllText(Path.Combine(task, "guardrails", "00-other.sh"), "exit 0\n");
        File.WriteAllText(Path.Combine(checks, file), body + "\n");

        PlanLoadResult load = new PlanLoader().Load(_plan);
        Assert.NotNull(load.Plan);
        return [.. new PlanValidator().Validate(load.Plan!).Where(d => d.Code == DiagnosticCodes.CheckLocatesRepoFromItsOwnPath)];
    }
}
