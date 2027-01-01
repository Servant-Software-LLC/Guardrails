using System.Security.Cryptography;
using Guardrails.Core.Io;
using Guardrails.Core.Journal;

namespace Guardrails.Core.Execution;

/// <summary>
/// Reports files that change outside a task's own worktree while its action or checks run (#848, SSOT §9.4.2). The
/// containment hook sees file-editing tools and some shell commands; this compares the places themselves before and after,
/// so it sees what any program wrote there. It reports only: nothing is undone and no attempt fails.
/// <para>A change shows THAT a file moved during the window, not who moved it. Overlapping tasks are therefore named on
/// every finding, and a person editing the checkout during a run is reported too.</para>
/// </summary>
internal sealed class OutsideWriteWatch
{
    private const int MaxPerComparison = 200;
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(60);

    private readonly string _checkout;
    private readonly string _gitDir;
    private readonly string _planDir;
    private readonly object _gate = new();

    /// <summary>Every worktree a task of this run has used. <c>Uses</c> moves each time a task enters or leaves it.</summary>
    private readonly Dictionary<string, (int Busy, int Uses)> _worktrees = new(StringComparer.Ordinal);
    private readonly HashSet<Window> _open = [];

    /// <exception cref="InvalidOperationException">git could not describe the checkout.</exception>
    public OutsideWriteWatch(string workspace, string planDirectory)
    {
        _checkout = RealPath.Resolve(Git(workspace, "rev-parse", "--show-toplevel").Trim());
        _gitDir = RealPath.Resolve(Path.Combine(workspace, Git(workspace, "rev-parse", "--git-common-dir").Trim()));
        _planDir = RealPath.Resolve(planDirectory);
    }

    /// <summary>Mark a worktree as in use by a task, its checks and its retries until disposed.</summary>
    public IDisposable Enter(string worktree)
    {
        Touch(worktree, +1);
        return new Leave(() => Touch(worktree, -1));
    }

    private void Touch(string worktree, int by)
    {
        lock (_gate)
        {
            (int busy, int uses) = _worktrees.GetValueOrDefault(worktree);
            _worktrees[worktree] = (busy + by, uses + 1);
        }
    }

    /// <summary>Start watching on behalf of one attempt. Dispose when its checks are done.</summary>
    public Window Begin(string taskId, int attempt)
    {
        var window = new Window(this, taskId, attempt);
        lock (_gate)
        {
            foreach (Window other in _open.Where(o => o.TaskId != taskId))
            {
                other.Overlapping.Add(taskId);
                window.Overlapping.Add(other.TaskId);
            }

            _open.Add(window);
        }

        window.Baseline = Take();
        return window;
    }

    internal sealed class Window(OutsideWriteWatch owner, string taskId, int attempt) : IDisposable
    {
        public string TaskId => taskId;

        internal HashSet<string> Overlapping { get; } = new(StringComparer.Ordinal);

        internal Snapshot Baseline { get; set; } = null!;

        /// <summary>
        /// What changed since the last call (or the start), and why any place could not be compared.
        /// <paramref name="check"/> names the check that just ran; null is the action.
        /// </summary>
        public (IReadOnlyList<OutsideWrite> Writes, IReadOnlyList<string> NotChecked) Since(string? check)
        {
            Snapshot before = Baseline;
            Snapshot after = Baseline = owner.Take();
            IReadOnlyList<string> also;
            lock (owner._gate)
            {
                also = [.. Overlapping.Order(StringComparer.Ordinal)];
                // Only tasks still running can overlap what comes next.
                Overlapping.IntersectWith(owner._open.Select(o => o.TaskId));
            }

            List<OutsideWrite> writes =
            [
                .. Compare(before, after).Select(c => new OutsideWrite
                {
                    Task = taskId, Attempt = attempt, Check = check, At = DateTimeOffset.UtcNow,
                    Where = c.Where, Path = c.Path, Change = c.Change, AlsoRunning = also
                })
            ];
            if (writes.Count > MaxPerComparison)
            {
                int more = writes.Count - MaxPerComparison;
                writes.RemoveRange(MaxPerComparison, more);
                writes[^1] = writes[^1] with { More = more };
            }

            return (writes, [.. before.Failures.Concat(after.Failures).Distinct()]);
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._open.Remove(this);
            }
        }
    }

    // --- comparing -------------------------------------------------------------------------------------------------

    private static IEnumerable<(string Where, string Path, string Change)> Compare(Snapshot before, Snapshot after)
    {
        foreach (string where in new[] { InCheckout, "git", "plan" })
        {
            if (!before.Places.TryGetValue(where, out Place? old) || !after.Places.TryGetValue(where, out Place? now))
            {
                continue; // named in Failures
            }

            foreach ((string path, string change) in Changes(old, now))
            {
                // Git itself adds and removes these as worktrees come and go; only an edit is news.
                if (where == "git" && change != "modified" && path.StartsWith("worktrees/", StringComparison.Ordinal))
                {
                    continue;
                }

                yield return (where == "plan" && path.StartsWith("state/", StringComparison.Ordinal) ? "state" : where, path, change);
            }
        }

        // The top level, for what git ignores. Anything git does list is already reported above, file by file, and a commit
        // that moved HEAD may have brought or removed tracked folders.
        if (before.Places.TryGetValue(InCheckout, out Place? dirtyBefore) && after.Places.TryGetValue(InCheckout, out Place? dirtyAfter)
            && dirtyBefore.Head == dirtyAfter.Head
            && before.Places.TryGetValue(TopLevel, out Place? topBefore) && after.Places.TryGetValue(TopLevel, out Place? topAfter))
        {
            string[] listed = [.. dirtyBefore.Files.Keys, .. dirtyAfter.Files.Keys];
            foreach ((string path, string change) in Changes(topBefore, topAfter))
            {
                if (!listed.Any(f => f == path || f.StartsWith(path + "/", StringComparison.Ordinal)))
                {
                    yield return (InCheckout, path, change);
                }
            }
        }

        foreach ((string worktree, Place now) in after.Worktrees)
        {
            // Compared only when no task used it in between, and the harness did not commit in it. A file that went away
            // is skipped: the harness cleans up finished worktrees.
            if (before.Worktrees.TryGetValue(worktree, out Place? old) && old.Uses == now.Uses && old.Head == now.Head)
            {
                foreach ((string path, string change) in Changes(old, now).Where(c => c.Change != "deleted" && now.Files.ContainsKey(c.Path)))
                {
                    yield return ("worktree", Path.Combine(worktree, path), change);
                }
            }
        }
    }

    private static IEnumerable<(string Path, string Change)> Changes(Place before, Place now)
    {
        foreach ((string path, FileMark mark) in now.Files)
        {
            bool known = before.Files.TryGetValue(path, out FileMark old);
            if (!known || old.Stamp != mark.Stamp)
            {
                yield return (path, mark.Stamp == Gone ? "deleted" : !known && mark.IsNew ? "added" : "modified");
            }
        }

        foreach ((string path, FileMark old) in before.Files.Where(f => !now.Files.ContainsKey(f.Key)))
        {
            if (!now.ListsOnlyDirty)
            {
                yield return (path, "deleted");
            }
            else if (before.Head == now.Head && old.Stamp != Gone)
            {
                // git no longer calls it changed: an untracked file was deleted, or an edit was thrown away.
                yield return (path, old.IsNew ? "deleted" : "modified");
            }
            else if (before.Head == now.Head)
            {
                yield return (path, "added"); // a deleted tracked file came back
            }
        }
    }

    // --- snapshots -------------------------------------------------------------------------------------------------

    private const string Gone = "gone";
    private const string InCheckout = "checkout";
    private const string TopLevel = "checkout (ignored files)";

    /// <param name="Stamp">Changes when the file does.</param>
    /// <param name="IsNew">First seen means the file was created, rather than a tracked file edited.</param>
    internal readonly record struct FileMark(string Stamp, bool IsNew);

    /// <param name="ListsOnlyDirty">The files are those git calls changed, so one that is missing is not necessarily gone.</param>
    internal sealed record Place(Dictionary<string, FileMark> Files, string? Head = null, bool ListsOnlyDirty = false, int Uses = 0);

    internal sealed class Snapshot
    {
        public Dictionary<string, Place> Places { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, Place> Worktrees { get; } = new(StringComparer.Ordinal);

        public List<string> Failures { get; } = [];
    }

    private Snapshot Take()
    {
        var snapshot = new Snapshot();
        Try(InCheckout, Checkout);
        Try(TopLevel, CheckoutTopLevel);
        Try("git", GitFolder);
        Try("plan", PlanFolder);

        (string Path, int Uses)[] idle;
        lock (_gate)
        {
            idle = [.. _worktrees.Where(w => w.Value.Busy == 0).Select(w => (w.Key, w.Value.Uses))];
        }

        Parallel.ForEach(idle, new ParallelOptions { MaxDegreeOfParallelism = 4 }, worktree =>
        {
            try
            {
                if (File.Exists(Path.Combine(worktree.Path, ".git")))
                {
                    Place place = Dirty(worktree.Path, _ => true) with { Uses = worktree.Uses };
                    lock (snapshot)
                    {
                        snapshot.Worktrees[worktree.Path] = place;
                    }
                }
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                // The harness removes finished worktrees while others run, so a failure here is normal.
            }
        });
        return snapshot;

        void Try(string where, Func<Place> read)
        {
            try
            {
                snapshot.Places[where] = read();
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                snapshot.Failures.Add($"{where}: {ex.Message.ReplaceLineEndings(" ")}");
            }
        }
    }

    private static bool IsReadFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidOperationException;

    /// <summary>What git calls changed or untracked in <paramref name="root"/>, and the commit it is compared with.</summary>
    private static Place Dirty(string root, Func<string, bool> include)
    {
        string head = ScopeGit.RunForExitCode(root, null, ["rev-parse", "--verify", "--quiet", "HEAD"]).StandardOutput.Trim();
        var files = new Dictionary<string, FileMark>(StringComparer.Ordinal);
        foreach (string row in Git(root, "status", "--porcelain", "-z", "--no-renames", "--untracked-files=all")
                     .Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            string path = row[3..];
            string full = Path.Combine(root, path);
            // A nested folder with a .git FILE is another worktree of some repository, which git lists as one entry.
            if (include(path) && !IsJunk(path) && !(path.EndsWith('/') && File.Exists(Path.Combine(full, ".git"))))
            {
                files[path] = new FileMark(Stamp(full), IsNew: row.StartsWith("??", StringComparison.Ordinal) || row[0] == 'A');
            }
        }

        return new Place(files, head, ListsOnlyDirty: true);
    }

    /// <summary>The operator's checkout, without the plan folder, which is compared on its own.</summary>
    private Place Checkout()
    {
        string plan = Relative(_checkout, _planDir);
        return Dirty(_checkout, path => path != plan && !path.StartsWith(plan + "/", StringComparison.Ordinal));
    }

    /// <summary>
    /// git does not report IGNORED files, so two kinds are read by hand: what stands at the top level of the checkout (a new
    /// <c>.venv</c> or <c>node_modules</c>), and the files Python runs at startup, which an agent once used to make a check
    /// pass by changing where packages were found.
    /// </summary>
    private Place CheckoutTopLevel()
    {
        string plan = Relative(_checkout, _planDir);
        var files = new Dictionary<string, FileMark>(StringComparer.Ordinal);
        foreach (string entry in Directory.EnumerateFileSystemEntries(_checkout))
        {
            string name = Path.GetFileName(entry);
            if (name == ".git" || IsJunk(name) || plan == name || plan.StartsWith(name + "/", StringComparison.Ordinal))
            {
                continue;
            }

            if (File.Exists(Path.Combine(entry, "pyvenv.cfg")))
            {
                foreach (string file in SitePackages(entry).SelectMany(Directory.EnumerateFiles).Where(IsPythonStartup))
                {
                    files[Relative(_checkout, file)] = new FileMark(Stamp(file), IsNew: true);
                }
            }

            // Only its arrival or departure counts, unless Python would run it.
            files[name] = new FileMark(IsPythonStartup(entry) ? Stamp(entry) : "present", IsNew: true);
        }

        return new Place(files);
    }

    private static IEnumerable<string> SitePackages(string venv)
    {
        string windows = Path.Combine(venv, "Lib", "site-packages");
        if (OperatingSystem.IsWindows())
        {
            return Directory.Exists(windows) ? [windows] : [];
        }

        string lib = Path.Combine(venv, "lib");
        return Directory.Exists(lib)
            ? Directory.EnumerateDirectories(lib, "python*").Select(d => Path.Combine(d, "site-packages")).Where(Directory.Exists)
            : [];
    }

    private static bool IsPythonStartup(string path) =>
        path.EndsWith(".pth", StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(path) is "sitecustomize.py" or "usercustomize.py";

    /// <summary>The parts of <c>.git</c> that make git run code or read other settings. Every task's worktree shares them.</summary>
    private Place GitFolder()
    {
        var files = new Dictionary<string, FileMark>(StringComparer.Ordinal);
        foreach (string file in new[] { "config", "config.worktree" }.Select(f => Path.Combine(_gitDir, f)).Where(File.Exists)
                     .Concat(FilesUnder(Path.Combine(_gitDir, "hooks")))
                     .Concat(FilesUnder(Path.Combine(_gitDir, "info"))))
        {
            Add(file);
        }

        string worktrees = Path.Combine(_gitDir, "worktrees");
        foreach (string folder in Directory.Exists(worktrees) ? Directory.GetDirectories(worktrees) : [])
        {
            foreach (string file in new[] { "gitdir", "commondir", "config.worktree" }.Select(f => Path.Combine(folder, f)).Where(File.Exists))
            {
                try
                {
                    Add(file);
                }
                catch (IOException)
                {
                    // Its worktree was removed just now.
                }
            }
        }

        return new Place(files);

        // By content: git rewrites its config without changing it.
        void Add(string file) => files[Relative(_gitDir, file)] =
            new FileMark(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))), IsNew: true);
    }

    /// <summary>The live plan folder, without the logs and the files the harness writes during a run.</summary>
    private Place PlanFolder()
    {
        var files = new Dictionary<string, FileMark>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFileSystemEntries(_planDir)
                     .Where(e => Path.GetFileName(e) is not ("logs" or ".git"))
                     .SelectMany(e => Directory.Exists(e) ? FilesUnder(e) : [e]))
        {
            string path = Relative(_planDir, file);
            if (!IsHarnessFile(path) && !IsJunk(path))
            {
                files[path] = new FileMark(Stamp(file), IsNew: true);
            }
        }

        return new Place(files);
    }

    private static bool IsHarnessFile(string path) =>
        path is "state/run.json" or "state/state.json" or "state/merge-conflicts.log" or "state/rewind-intent.json"
        || path.StartsWith("state/captured/", StringComparison.Ordinal)
        || path.EndsWith("/state/breakdown-intent.json", StringComparison.Ordinal)
        || (path.EndsWith(".tmp", StringComparison.Ordinal) && Path.GetFileName(path).StartsWith('.')); // AtomicFile

    private static bool IsJunk(string path) => LivePlanEditWatch.IsEditorArtifact(path);

    /// <summary>Every file below <paramref name="folder"/>. Links are listed but not followed.</summary>
    private static IEnumerable<string> FilesUnder(string folder) => !Directory.Exists(folder)
        ? []
        : new System.IO.Enumeration.FileSystemEnumerable<string>(
            folder,
            (ref System.IO.Enumeration.FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true })
        {
            ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) => !entry.IsDirectory || IsLink(ref entry),
            ShouldRecursePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) => !IsLink(ref entry)
        };

    private static bool IsLink(ref System.IO.Enumeration.FileSystemEntry entry) =>
        (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    private static string Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? $"{file.LastWriteTimeUtc.Ticks}:{file.Length}:{file.LinkTarget}"
            : Directory.Exists(path) ? "folder"
            : file.LinkTarget is { } target ? $"link:{target}"
            : Gone;
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string Git(string folder, params string[] args) =>
        ScopeGit.Run(folder, indexFile: null, ["--no-optional-locks", .. args], timeout: GitTimeout);

    private sealed class Leave(Action leave) : IDisposable
    {
        private Action? _leave = leave;

        public void Dispose() => Interlocked.Exchange(ref _leave, null)?.Invoke();
    }
}
