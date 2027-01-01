using Guardrails.Core.Execution;
using Guardrails.Core.Io;
using Guardrails.Core.Model;

namespace Guardrails.Core.FailFirst;

/// <summary>
/// Throwaway worktrees at the base commit, each with the plan folder copied in as it is on disk (SSOT §12.5). One per
/// parallel lane, because checks that build in one folder collide. They live outside the plan's own worktree root, so
/// a concurrent run's reclaim never deletes one in use.
/// </summary>
internal sealed class FailFirstTree : IDisposable
{
    private readonly string _repo;
    private readonly string _root;
    private readonly string _planDirectory;
    private readonly string? _planInRepo;
    private readonly string _workspaceInRepo;
    private readonly List<string> _lanes = [];

    private FailFirstTree(string repo, string root, PlanDefinition plan, string? planInRepo, string workspaceInRepo)
    {
        _repo = repo;
        _root = root;
        _planDirectory = plan.PlanDirectory;
        _planInRepo = planInRepo;
        _workspaceInRepo = workspaceInRepo;
    }

    /// <summary>The repository's top level, or null when the workspace is in no repository or the ref names no commit.</summary>
    public static (string Repo, string Sha)? FindBase(string workspace, string baseRef, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(workspace))
        {
            return null;
        }

        (int exit, string top) = ScopeGit.RunForExitCode(
            workspace, null, ["rev-parse", "--show-toplevel"], cancellationToken);
        if (exit != 0)
        {
            return null;
        }

        (exit, string sha) = ScopeGit.RunForExitCode(
            workspace, null, ["rev-parse", "--verify", "--quiet", baseRef + "^{commit}"], cancellationToken);
        return exit == 0 ? (Path.GetFullPath(top.Trim()), sha.Trim()) : null;
    }

    public static FailFirstTree Create(
        PlanDefinition plan, string repo, string sha, int lanes, CancellationToken cancellationToken)
    {
        string root = Path.Combine(
            Path.GetDirectoryName(SchedulerFactory.WorktreeRootFor(plan))!, "ff-" + Guid.NewGuid().ToString("N")[..8]);
        var tree = new FailFirstTree(
            repo, root, plan, InRepo(repo, plan.PlanDirectory, cancellationToken),
            // A worktree-mode run hands a check the whole worktree, whatever subfolder "workspace" names; a serial run
            // hands it that folder. Get this wrong and every check fails for the wrong reason.
            SchedulerFactory.WouldUseWorktreeMode(plan)
                ? string.Empty
                : InRepo(repo, plan.Workspace, cancellationToken) ?? string.Empty);
        try
        {
            Directory.CreateDirectory(root);
            for (int i = 0; i < lanes; i++)
            {
                string lane = Path.Combine(root, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                tree._lanes.Add(lane);
                ScopeGit.Run(repo, null, ["worktree", "add", "--detach", lane, sha], cancellationToken);
            }

            return tree;
        }
        catch
        {
            tree.Dispose();
            throw;
        }
    }

    /// <summary>The lane's stand-in for the plan's workspace.</summary>
    public string Workspace(int lane) => Path.Combine(_lanes[lane], _workspaceInRepo);

    /// <summary>The lane's copy of the plan folder.</summary>
    public string PlanCopy(int lane) =>
        _planInRepo is null ? Path.Combine(_root, $"plan-{lane}") : Path.Combine(_lanes[lane], _planInRepo);

    /// <summary>The lane's copy of a path inside the plan folder.</summary>
    public string InPlanCopy(int lane, string path) =>
        Path.Combine(PlanCopy(lane), Path.GetRelativePath(_planDirectory, path));

    /// <summary>A private directory for the stand-in state and log files the environment points at.</summary>
    public string Scratch(int lane) => Directory.CreateDirectory(Path.Combine(_root, $"scratch-{lane}")).FullName;

    /// <summary>
    /// Put a lane back to the base before a unit of checks, so one unit's leftovers cannot decide another's result.
    /// Ignored files (a restored package folder, build output) stay, which is what keeps repeated builds affordable.
    /// </summary>
    public void Reset(int lane, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        GitWorktreeProvider.ResetSegment(_lanes[lane], "HEAD");

        string copy = PlanCopy(lane);
        SafeDelete.DeleteDirectory(copy);
        CopyPlan(_planDirectory, copy, isRoot: true);
        Directory.CreateDirectory(Workspace(lane));
    }

    public void Dispose()
    {
        foreach (string lane in _lanes)
        {
            GitWorktreeProvider.RemoveWorktreeLinkSafe(_repo, lane, prune: false, throwOnGitFailure: false);
        }

        SafeDelete.DeleteDirectory(_root);
        ScopeGit.RunForExitCode(_repo, null, ["worktree", "prune"]);
    }

    /// <summary>
    /// A directory's path within the repository, or null when it is outside. git answers, so a symlinked spelling
    /// (macOS <c>/var</c>) cannot make a nested folder look like an outside one.
    /// </summary>
    private static string? InRepo(string repo, string directory, CancellationToken cancellationToken)
    {
        (int exit, string top) = ScopeGit.RunForExitCode(
            directory, null, ["rev-parse", "--show-toplevel"], cancellationToken);
        if (exit != 0 || !string.Equals(Path.GetFullPath(top.Trim()), repo, StringComparison.Ordinal))
        {
            return null;
        }

        string prefix = ScopeGit.Run(directory, null, ["rev-parse", "--show-prefix"], cancellationToken);
        return prefix.Trim('\r', '\n').TrimEnd('/');
    }

    /// <summary>Copy the plan, leaving out what a run writes: <c>logs/</c>, <c>state/run.json</c>, <c>state/state.json</c>.</summary>
    private static void CopyPlan(string source, string destination, bool isRoot)
    {
        Directory.CreateDirectory(destination);
        bool isState = !isRoot && Path.GetFileName(source) == "state" && File.Exists(
            Path.Combine(Path.GetDirectoryName(source)!, "guardrails.json"));

        foreach (string file in Directory.EnumerateFiles(source))
        {
            string name = Path.GetFileName(file);
            if (!(isState && name is ("run.json" or "state.json")))
            {
                File.Copy(file, Path.Combine(destination, name), overwrite: true);
            }
        }

        foreach (string directory in Directory.EnumerateDirectories(source))
        {
            string name = Path.GetFileName(directory);
            bool isLink = (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0;
            if (!isLink && !(isRoot && name == "logs"))
            {
                CopyPlan(directory, Path.Combine(destination, name), isRoot: false);
            }
        }
    }
}
