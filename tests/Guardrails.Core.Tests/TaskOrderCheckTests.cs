using Guardrails.Core.Loading;

namespace Guardrails.Core.Tests;

/// <summary>#851 / GR2099 — a task's check runs a test of code that only a later task may change.</summary>
public sealed class TaskOrderCheckTests : IDisposable
{
    private const string RunsBoth = "python3 -m unittest tests.test_promotions tests.test_report -v";

    private readonly string _plan = Path.Combine(Path.GetTempPath(), "gr-851-" + Guid.NewGuid().ToString("N"));

    public TaskOrderCheckTests() => Write("guardrails.json", """{ "version": 1, "maxParallelism": 1 }""");

    public void Dispose() => Directory.Delete(_plan, recursive: true);

    /// <summary>The plan from the issue: task 02 can only stop, because task 04 owns <c>orders/report.py</c>.</summary>
    [Fact]
    public void TheReportedPlan_IsWarned_NamingTheTestTheFileAndTheTask()
    {
        ReportedPlan(RunsBoth);

        Diagnostic d = Assert.Single(Findings());

        Assert.Equal(DiagnosticSeverity.Warning, d.Severity);
        Assert.EndsWith(Path.Combine("02-implement-promotions", "guardrails", "01-tests-pass.sh"), d.Path, StringComparison.Ordinal);
        Assert.Contains("tests/test_report.py", d.Message, StringComparison.Ordinal);
        Assert.Contains("orders/report.py", d.Message, StringComparison.Ordinal);
        Assert.Contains("'04-render-discounts'", d.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("python3 -m unittest tests.test_promotions -v")]                                      // the repaired check
    [InlineData("pytest --ignore=tests/test_report.py")]                                              // left out on purpose
    [InlineData("python3 -m unittest discover -s tests")]                                             // names no test
    [InlineData("# also covers tests.test_report\npython3 -m unittest tests.test_promotions")]        // only a comment
    [InlineData("grep -q render tests/test_report.py")]                                               // runs nothing
    [InlineData("pytest tests/test_report_extra.py")]                                                 // another test's name
    public void AScriptThatDoesNotRunTheLaterTasksTest_IsSilent(string body)
    {
        ReportedPlan(body);

        Assert.Empty(Findings());
    }

    /// <summary>Test-first: the author's own check, and any check that expects red, come before the code by design.</summary>
    [Fact]
    public void TheTestAuthorsOwnCheck_AndAnExpectedFailure_AreSilent()
    {
        Task("01-author", "", ["tests/test_report.py"], ("01-census", "pytest tests/test_report.py"));
        Task("02-check", "01-author", ["notes.md"], ("01-tests-fail-on-stubs", "pytest tests/test_report.py"));
        Task("03-implement", "02-check", ["orders/report.py"], ("01-tests-pass", "pytest tests/test_report.py"));

        Assert.Empty(Findings());
    }

    /// <summary>An existing test the plan does not write is a regression guard, and it already passes.</summary>
    [Fact]
    public void AnExistingTest_IsSilent()
    {
        Task("01-a", "", ["orders/promotions.py"], ("01-tests-pass", "pytest tests/test_report.py"));
        Task("02-b", "01-a", ["orders/report.py"], ("01-tests-pass", "pytest tests/test_report.py"));

        Assert.Empty(Findings());
    }

    [Theory]
    [InlineData("orders/report.py")]
    [InlineData("orders/**")]
    public void ATaskThatMayChangeTheFileItself_IsSilent(string scope)
    {
        Task("01-author", "", ["tests/test_report.py"], ("01-exists", "test -f tests/test_report.py"));
        Task("02-a", "01-author", [scope], ("01-tests-pass", "pytest tests/test_report.py"));
        Task("03-b", "02-a", ["orders/report.py"], ("01-tests-pass", "pytest tests/test_report.py"));

        Assert.Empty(Findings());
    }

    /// <summary>A task beside this one has not finished either.</summary>
    [Fact]
    public void AParallelTask_IsWarned_InCSharpToo()
    {
        Task("01-author", "", ["tests/App.Tests/ReportTests.cs"], ("01-exists", "test -f tests/App.Tests/ReportTests.cs"));
        Task("02-a", "01-author", ["src/App/Promotions.cs"],
            ("01-tests-pass", "dotnet test tests/App.Tests --filter FullyQualifiedName~ReportTests"));
        Task("02-b", "01-author", ["src/App/Report.cs"],
            ("01-tests-pass", "dotnet test tests/App.Tests --filter FullyQualifiedName~ReportTests"));

        Assert.Contains("'02-b'", Assert.Single(Findings()).Message, StringComparison.Ordinal);
    }

    /// <summary>An earlier wave has finished; a later one has not.</summary>
    [Theory]
    [InlineData("wave-01-a", "wave-02-b", 0)]
    [InlineData("wave-02-b", "wave-01-a", 1)]
    public void WavesCountAsOrder(string implementsIn, string checksIn, int expected)
    {
        Task("01-author", "", ["tests/test_report.py"], "wave-01-a", ("01-exists", "test -f tests/test_report.py"));
        Task("02-implement", implementsIn == "wave-01-a" ? "01-author" : "", ["orders/report.py"], implementsIn, ("01-x", "test -f orders/report.py"));
        Task("03-check", checksIn == "wave-01-a" ? "01-author" : "", ["notes.md"], checksIn, ("01-tests-pass", "pytest tests/test_report.py"));

        Assert.Equal(expected, Findings().Count);
    }

    [Theory]
    [InlineData("tests/test_report.py", "report.py")]
    [InlineData("pkg/report_test.go", "report.go")]
    [InlineData("src/report.spec.ts", "report.ts")]
    [InlineData("tests/ReportTests.cs", "Report.cs")]
    [InlineData("orders/report.py", null)]
    [InlineData("tests/conftest.py", null)]
    public void TheSubjectComesFromTheTestsName(string test, string? subject) =>
        Assert.Equal(subject, TaskOrderCheck.SubjectName(test));

    private void ReportedPlan(string body)
    {
        Task("01-author-tests", "", ["tests/test_promotions.py", "tests/test_report.py", "orders/promotions.py"],
            ("01-tests-fail-on-stubs", RunsBoth));
        Task("02-implement-promotions", "01-author-tests", ["orders/promotions.py"], ("01-tests-pass", body));
        Task("03-delegate-pricing", "02-implement-promotions", ["orders/pricing.py"], ("01-x", "test -f orders/pricing.py"));
        Task("04-render-discounts", "03-delegate-pricing", ["orders/report.py"],
            ("01-tests-pass", "python3 -m unittest tests.test_report"));
    }

    private IReadOnlyList<Diagnostic> Findings()
    {
        PlanLoadResult loaded = new PlanLoader().Load(_plan);
        Assert.NotNull(loaded.Plan);
        return [.. new PlanValidator().Validate(loaded.Plan).Where(d => d.Code == DiagnosticCodes.CheckNeedsLaterTask)];
    }

    private void Task(string id, string dependsOn, string[] scope, params (string Name, string Body)[] checks) =>
        Task(id, dependsOn, scope, "", checks);

    private void Task(string id, string dependsOn, string[] scope, string wave, params (string Name, string Body)[] checks)
    {
        string folder = Path.Combine(wave, "tasks", id);
        string depends = dependsOn.Length == 0 ? "" : $"\"{dependsOn}\"";
        Write(Path.Combine(folder, "task.json"),
            $$"""{ "description": "t", "dependsOn": [{{depends}}], "writeScope": [{{string.Join(", ", scope.Select(s => $"\"{s}\""))}}] }""");
        Write(Path.Combine(folder, "action.sh"), "exit 0\n");
        foreach ((string name, string body) in checks)
        {
            Write(Path.Combine(folder, "guardrails", name + ".sh"), $"#!/usr/bin/env bash\n# catches: x\n{body}\nexit $?\n");
        }
    }

    private void Write(string relative, string content)
    {
        string path = Path.Combine(_plan, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
