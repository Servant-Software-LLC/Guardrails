using System.Text.Json.Serialization;

namespace Guardrails.Core.Journal;

/// <summary>
/// One file that changed outside a task's own worktree while its action or one of its checks ran (#848, SSOT §9.4.2).
/// An entry of <c>run.json</c>'s and <c>status --json</c>'s <c>outsideWrites[]</c>.
/// </summary>
public sealed record OutsideWrite
{
    public required string Task { get; init; }

    public required int Attempt { get; init; }

    /// <summary>The check that was running, or null for the action (the agent).</summary>
    public string? Check { get; init; }

    public required DateTimeOffset At { get; init; }

    /// <summary><c>checkout</c>, <c>git</c>, <c>plan</c>, <c>state</c> or <c>worktree</c>.</summary>
    public required string Where { get; init; }

    /// <summary>Relative to the checkout, its <c>.git</c> folder or the plan folder; absolute for another task's worktree.</summary>
    public required string Path { get; init; }

    /// <summary><c>added</c>, <c>modified</c> or <c>deleted</c>.</summary>
    public required string Change { get; init; }

    /// <summary>Other tasks whose action or checks overlapped this one. When not empty, one of them may be the writer.</summary>
    public IReadOnlyList<string> AlsoRunning { get; init; } = [];

    /// <summary>Set on the last entry when this many further paths were left out of the list.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? More { get; init; }
}
