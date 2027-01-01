using System.Text.RegularExpressions;
using Guardrails.Core.Execution;
using Guardrails.Core.Model;

namespace Guardrails.Core.Loading;

/// <summary>
/// GR2099 (#851): a task's check runs a new test whose subject only a LATER (or parallel) task may change, so the task
/// cannot go green in order. The subject is found by name (<c>test_report.py</c> → <c>report.py</c>).
/// <para>It fires only when all of this holds, because each part rules out a healthy plan:</para>
/// <list type="bullet">
/// <item>an EARLIER task writes the test file, so the test is new, not an existing one the check re-runs as a guard;</item>
/// <item>the checked task does not write it: a test author's own check expects its tests to fail;</item>
/// <item>neither the checked task nor any earlier one may write a file of the subject's name.</item>
/// </list>
/// Only literal <c>writeScope</c> entries name a test or a subject. Globs still count as permission to write.
/// </summary>
internal static partial class TaskOrderCheck
{
    internal sealed record Finding(GuardrailDefinition Check, string Test, string Subject, string Owner);

    public static IEnumerable<Finding> Find(PlanDefinition plan, Func<string, string?> readBody, Func<string, bool> runsCommand)
    {
        Dictionary<string, TaskNode> byId = plan.Tasks.GroupBy(t => t.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        foreach (TaskNode task in plan.Tasks)
        {
            HashSet<string> earlierIds = Earlier(plan, byId, task);
            TaskNode[] earlier = [.. plan.Tasks.Where(t => earlierIds.Contains(t.Id))];
            if (task.WriteScope is not { } own || earlier.Any(t => t.WriteScope is null))
            {
                continue; // an undeclared scope (GR2041) may write anything
            }

            string[] reachable = [.. own, .. earlier.SelectMany(t => t.WriteScope!)];
            TaskNode[] others = [.. plan.Tasks.Where(t => t.Id != task.Id && !earlierIds.Contains(t.Id))];
            (string Test, string Subject, string Owner)[] outOfOrder =
            [
                .. from test in earlier.SelectMany(t => t.WriteScope!).Where(IsLiteral).Select(Clean).Distinct(StringComparer.Ordinal)
                   where !WriteScope.IsInScope(test, own)
                   let name = SubjectName(test)
                   where name is not null
                   where !reachable.Any(entry => IsLiteral(entry) && IsNamed(entry, name))
                   from other in others
                   from subject in (other.WriteScope ?? []).Where(IsLiteral).Select(Clean)
                   where IsNamed(subject, name) && !WriteScope.IsInScope(subject, reachable)
                   select (test, subject, other.Id)
            ];
            if (outOfOrder.Length == 0)
            {
                continue;
            }

            foreach (GuardrailDefinition check in task.Guardrails)
            {
                // "tests-fail-on-stubs" and its kin WANT the test red, so an unwritten subject is the point.
                if (check.Kind != ActionKind.Script
                    || check.Name.Contains("fail", StringComparison.OrdinalIgnoreCase)
                    || readBody(check.Path) is not { } body || !runsCommand(body))
                {
                    continue;
                }

                foreach ((string test, string subject, string owner) in outOfOrder.DistinctBy(o => (o.Test, o.Subject)))
                {
                    if (Runs(body, test))
                    {
                        yield return new Finding(check, test, subject, owner);
                    }
                }
            }
        }
    }

    /// <summary>Everything that has finished before <paramref name="task"/> starts: its ancestors and all earlier waves.</summary>
    private static HashSet<string> Earlier(PlanDefinition plan, Dictionary<string, TaskNode> byId, TaskNode task)
    {
        var earlier = new HashSet<string>(StringComparer.Ordinal);
        foreach (WaveNode wave in plan.Waves)
        {
            if (wave.Tasks.Any(t => t.Id == task.Id))
            {
                break;
            }

            earlier.UnionWith(wave.Tasks.Select(t => t.Id));
        }

        var queue = new Queue<string>(task.DependsOn);
        while (queue.Count > 0)
        {
            string id = queue.Dequeue();
            if (id != task.Id && byId.TryGetValue(id, out TaskNode? ancestor) && earlier.Add(id))
            {
                foreach (string next in ancestor.DependsOn)
                {
                    queue.Enqueue(next);
                }
            }
        }

        return earlier;
    }

    private static bool IsLiteral(string entry) => !entry.Contains('*') && Path.GetExtension(entry).Length > 1;

    private static string Clean(string entry)
    {
        string path = entry.Trim().Replace('\\', '/');
        return path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
    }

    /// <summary>The file name a test's subject would have, or null when the file is not named like a test.</summary>
    internal static string? SubjectName(string testPath)
    {
        string file = testPath[(testPath.LastIndexOf('/') + 1)..];
        Match match = TestName().Match(file);
        return match.Success ? match.Groups["subject"].Value + match.Groups["ext"].Value : null;
    }

    private static bool IsNamed(string entry, string name) =>
        string.Equals(Clean(entry).Split('/')[^1], name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the script names the test file or its module as a whole word, other than to leave it out
    /// (<c>--ignore=…</c>, <c>FullyQualifiedName!~…</c>).
    /// </summary>
    internal static bool Runs(string body, string testPath)
    {
        string file = testPath[(testPath.LastIndexOf('/') + 1)..];
        string stem = file[..file.LastIndexOf('.')];
        return Regex.Matches(body, $@"(?<![\w-]){Regex.Escape(stem)}(?![\w-])", RegexOptions.CultureInvariant)
            .Any(m => !LeftOut().IsMatch(body[..m.Index]));
    }

    [GeneratedRegex(@"^(?:test_(?<subject>.+)|(?<subject>.+?)(?:_test|_spec|\.test|\.spec|Tests|Test))(?<ext>\.\w+)$", RegexOptions.CultureInvariant)]
    private static partial Regex TestName();

    [GeneratedRegex(@"(?:!~|!=|--(?:ignore|exclude|deselect)(?:=|\s+))[""']?[\w./\\*-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex LeftOut();
}
