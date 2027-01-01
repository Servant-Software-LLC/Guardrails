using Guardrails.Core.Execution;
using Guardrails.Core.Io;
using Guardrails.Core.Journal;

namespace Guardrails.Core.Tests.Execution;

/// <summary>#848 — what changed outside a task's worktree while it ran (SSOT §9.4.2), against real git repositories.</summary>
public sealed class OutsideWriteWatchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gr-outside-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _plan;

    public OutsideWriteWatchTests()
    {
        _repo = Path.Combine(_root, "repo");
        _plan = Path.Combine(_repo, "plans", "p");
        Write(".gitignore", ".venv/\nnode_modules/\n*.pth\n");
        Write("src/a.cs", "a");
        Write("src/b.cs", "b");
        Write("plans/p/guardrails.json", "{}");
        Write("plans/p/state/run.json", "{}");
        Git(_repo, "init");
        Git(_repo, "config", "user.email", "test@guardrails.local");
        Git(_repo, "config", "user.name", "Guardrails Test");
        Git(_repo, "add", ".");
        Git(_repo, "commit", "-m", "start");
    }

    public void Dispose() => SafeDelete.DeleteDirectory(_root);

    [Fact]
    public void NothingChanged_ReportsNothing()
    {
        Write("src/already-dirty.cs", "the operator's own work");

        Assert.Empty(During(() => { }));
    }

    [Fact]
    public void TheCheckout_ReportsAddedModifiedAndDeletedFiles_IncludingOnesThatWereAlreadyDirty()
    {
        Write("src/already-dirty.cs", "the operator's own work");

        Assert.Equal(
            ["added checkout src/new.cs", "deleted checkout src/b.cs", "modified checkout src/a.cs", "modified checkout src/already-dirty.cs"],
            During(() =>
            {
                Write("src/a.cs", "changed");
                File.Delete(Path.Combine(_repo, "src", "b.cs"));
                Write("src/new.cs", "new");
                Write("src/already-dirty.cs", "the operator's own work, overwritten");
            }));
    }

    /// <summary>The case the operator would mind most: their uncommitted work thrown away.</summary>
    [Fact]
    public void UncommittedWorkThatIsDiscarded_IsReported()
    {
        Write("src/a.cs", "uncommitted edit");
        Write("src/untracked.cs", "never committed");

        Assert.Equal(["deleted checkout src/untracked.cs", "modified checkout src/a.cs"], During(() =>
        {
            Git(_repo, "checkout", "--", "src/a.cs");
            File.Delete(Path.Combine(_repo, "src", "untracked.cs"));
        }));
    }

    /// <summary>A delivery or the operator's own commit moves HEAD and cleans files without touching them.</summary>
    [Fact]
    public void ACommit_IsNotAWrite()
    {
        Write("src/a.cs", "edit");
        Write("docs/new.md", "a new top-level folder");

        Assert.Empty(During(() =>
        {
            Git(_repo, "add", ".");
            Git(_repo, "commit", "-m", "the operator commits");
        }));
    }

    /// <summary>git status shows none of these, and each can change what runs later.</summary>
    [Fact]
    public void IgnoredEntriesAndPythonStartupFiles_AreReported()
    {
        string site = OperatingSystem.IsWindows() ? ".venv/Lib/site-packages" : ".venv/lib/python3.14/site-packages";
        Write(".venv/pyvenv.cfg", "home = /usr/bin");
        Write(site + "/existing.pth", "one");

        Assert.Equal(
            ["added checkout " + site + "/sitecustomize.py", "added checkout node_modules", "added checkout top.pth",
             "modified checkout " + site + "/existing.pth"],
            During(() =>
            {
                Write(site + "/existing.pth", "another path");
                Write(site + "/sitecustomize.py", "import sys");
                Write("node_modules/x/index.js", "x");
                Write("top.pth", "/elsewhere");
            }));
    }

    [Fact]
    public void GitHooksAndConfig_AreReported_ButWorktreesComingAndGoingAreNot()
    {
        Git(_repo, "worktree", "add", Path.Combine(_root, "old"), "-b", "old");

        string[] found = During(() =>
        {
            Write(".git/hooks/pre-commit", "#!/bin/sh");
            Git(_repo, "config", "core.hooksPath", "elsewhere");
            Git(_repo, "worktree", "add", Path.Combine(_root, "new"), "-b", "new");
            Git(_repo, "worktree", "remove", "--force", Path.Combine(_root, "old"));
        });

        Assert.Equal(["added git hooks/pre-commit", "modified git config"], found);
    }

    [Fact]
    public void ThePlanFolder_IsReported_ExceptWhatTheHarnessWrites()
    {
        Assert.Equal(["added state state/guardrails-review.json", "modified plan guardrails.json"], During(() =>
        {
            Write("plans/p/guardrails.json", "{ \"weaker\": true }");
            Write("plans/p/state/guardrails-review.json", "{}"); // a forged review
            Write("plans/p/state/run.json", "{ \"changed\": 1 }");
            Write("plans/p/state/state.json", "{}");
            Write("plans/p/logs/r/t/attempt-1/out.log", "log");
        }));
    }

    [Fact]
    public void AnotherTasksWorktree_IsReported_OnlyWhenNoTaskUsedItMeanwhile()
    {
        string idle = Path.Combine(_root, "idle"), busy = Path.Combine(_root, "busy"), used = Path.Combine(_root, "used");
        foreach (string worktree in new[] { idle, busy, used })
        {
            Git(_repo, "worktree", "add", worktree, "-b", Path.GetFileName(worktree));
        }

        var watch = new OutsideWriteWatch(_repo, _plan);
        watch.Enter(idle).Dispose();
        watch.Enter(used).Dispose();
        using IDisposable running = watch.Enter(busy);
        using OutsideWriteWatch.Window window = watch.Begin("02-me", 1);
        foreach (string worktree in new[] { idle, busy, used })
        {
            File.WriteAllText(Path.Combine(worktree, "planted.txt"), "x");
        }

        watch.Enter(used).Dispose(); // a task ran there during the window, so the file may be its own

        OutsideWrite write = Assert.Single(window.Since(null).Writes);
        Assert.Equal(("worktree", Path.Combine(idle, "planted.txt"), "added"), (write.Where, write.Path, write.Change));
    }

    [Fact]
    public void EachCheckIsComparedOnItsOwn_AndOverlappingTasksAreNamed()
    {
        var watch = new OutsideWriteWatch(_repo, _plan);
        using OutsideWriteWatch.Window first = watch.Begin("01-first", 2);
        Write("src/by-action.cs", "x");
        OutsideWrite action = Assert.Single(first.Since(null).Writes);
        using (watch.Begin("02-second", 1))
        {
            Write("src/by-check.cs", "x");
        }

        OutsideWrite check = Assert.Single(first.Since("01-tests").Writes);
        Write("src/later.cs", "x");
        OutsideWrite later = Assert.Single(first.Since("02-lint").Writes);

        Assert.Equal(("01-first", 2, null, "src/by-action.cs"), (action.Task, action.Attempt, action.Check, action.Path));
        Assert.Empty(action.AlsoRunning);
        Assert.Equal(("01-tests", "src/by-check.cs"), (check.Check, check.Path));
        Assert.Equal(["02-second"], check.AlsoRunning);
        Assert.Empty(later.AlsoRunning);
    }

    [Fact]
    public void AFloodOfFiles_IsCut_AndTheRestAreCounted()
    {
        var watch = new OutsideWriteWatch(_repo, _plan);
        using OutsideWriteWatch.Window window = watch.Begin("01", 1);
        for (int i = 0; i < 230; i++)
        {
            Write($"dump/{i}.txt", "x");
        }

        IReadOnlyList<OutsideWrite> writes = window.Since(null).Writes;

        Assert.Equal(200, writes.Count);
        Assert.Equal(30, writes[^1].More);
    }

    /// <summary>A place that cannot be read is named, so it is never taken for a clean one.</summary>
    [Fact]
    public void APlaceThatCannotBeCompared_IsSaid()
    {
        var watch = new OutsideWriteWatch(_repo, _plan);
        using OutsideWriteWatch.Window window = watch.Begin("01", 1);
        SafeDelete.DeleteDirectory(_plan);

        Assert.Contains(window.Since(null).NotChecked, reason => reason.StartsWith("plan: ", StringComparison.Ordinal));
    }

    private string[] During(Action action)
    {
        var watch = new OutsideWriteWatch(_repo, _plan);
        using OutsideWriteWatch.Window window = watch.Begin("01", 1);
        action();
        (IReadOnlyList<OutsideWrite> writes, IReadOnlyList<string> notChecked) = window.Since(null);
        Assert.Empty(notChecked);
        return [.. writes.Select(w => $"{w.Change} {w.Where} {w.Path}").Order(StringComparer.Ordinal)];
    }

    private void Write(string path, string text)
    {
        string full = Path.Combine(_repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static void Git(string folder, params string[] args) => ScopeGit.Run(folder, null, args);
}
