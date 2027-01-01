using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Guardrails.Core.Execution;
using Guardrails.Core.Journal;
using Guardrails.Core.Model;
using JournalTaskStatus = Guardrails.Core.Journal.TaskStatus;

namespace Guardrails.Cli.Commands;

/// <summary>
/// The document <c>guardrails status --json</c> prints (#852, SSOT §12.6). It is a contract for outer harnesses: a field
/// is added freely, but a rename, a removal or a change of meaning raises <see cref="SchemaVersion"/>.
/// </summary>
internal static class StatusJson
{
    internal const int SchemaVersion = 1;

    /// <summary>A plan that has never been run.</summary>
    public static JsonObject NotRun(PlanDefinition plan) => Document(
        plan, run: null, planHash: null, state: "not-run", succeeded: false, summary: "this plan has not been run",
        [.. plan.Tasks.Select(task => Task(plan, task.Id, entry: null, outcome: "pending", claim: null))]);

    public static JsonObject Of(
        PlanDefinition plan, JournalDocument journal, RunLivenessState liveness, IReadOnlyList<string> eventLines,
        Func<JournalTaskStatus, string> outcomeOf)
    {
        IReadOnlyList<string> ids = [.. plan.Tasks.Select(task => task.Id)];
        bool ended = liveness == RunLivenessState.Ended;
        Dictionary<string, string> claims = Claims(eventLines);

        JsonObject document = Document(
            plan, journal.RunId, journal.PlanHash, StateToken(liveness),
            // Every gate has to have let the run through too: a halt fails no task.
            succeeded: ended && journal.Halt is null && ids.All(id =>
                journal.Tasks.TryGetValue(id, out TaskJournalEntry? entry) && entry.Status == JournalTaskStatus.Succeeded),
            summary: ended ? StatusCommand.EndedSummary(ids, journal) : null,
            [.. ids.Select(id =>
            {
                TaskJournalEntry? entry = journal.Tasks.GetValueOrDefault(id);
                return Task(plan, id, entry, entry is null ? "pending" : outcomeOf(entry.Status), claims.GetValueOrDefault(id));
            })]);

        document["finishedAt"] = journal.Owner?.FinishedAt is { } at ? JsonValue.Create(at) : null;
        document["costUsd"] = JournalCost.Total(journal);
        document["halt"] = journal.Halt is not { } halt ? null : new JsonObject
        {
            ["kind"] = JournalJson.RunHaltToken(halt.Kind),
            ["headline"] = halt.Headline,
            ["wave"] = halt.WaveDir,
            ["failedChecks"] = Checks(halt.FailedChecks)
        };
        document["outsideWrites"] = JsonSerializer.SerializeToNode(journal.OutsideWrites, JournalJson.Options);
        document["outsideWritesNotChecked"] = JsonSerializer.SerializeToNode(journal.OutsideWritesNotChecked ?? [], JournalJson.Options);
        document["delivery"] = journal.Delivery is not { } delivery ? null : new JsonObject
        {
            ["delivered"] = delivery.Delivered,
            ["outcome"] = JournalJson.DeliveryOutcomeToken(delivery.Outcome),
            ["branch"] = delivery.DeliveredToBranch ?? delivery.PlanBranch
        };
        return document;
    }

    /// <summary>A plan that could not be loaded. The exit code is 1, as without <c>--json</c>.</summary>
    public static JsonObject Error(IEnumerable<string> errors) => new()
    {
        ["schemaVersion"] = SchemaVersion,
        ["error"] = "could not load the plan",
        ["details"] = new JsonArray([.. errors.Select(e => (JsonNode)JsonValue.Create(e)!)])
    };

    public static void Write(JsonObject document, TextWriter output) => output.WriteLine(document.ToJsonString(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping // read by programs and people, never embedded in HTML
    }));

    private static JsonObject Document(
        PlanDefinition plan, string? run, string? planHash, string state, bool succeeded, string? summary, JsonNode[] tasks) => new()
    {
        ["schemaVersion"] = SchemaVersion,
        ["plan"] = Path.GetFileName(Path.TrimEndingDirectorySeparator(plan.PlanDirectory)),
        ["planDirectory"] = plan.PlanDirectory,
        ["planHash"] = planHash,
        ["run"] = run,
        ["state"] = state,
        ["finishedAt"] = null,
        ["succeeded"] = succeeded,
        ["summary"] = summary,
        ["costUsd"] = null,
        ["halt"] = null,
        ["delivery"] = null,
        ["outsideWrites"] = null,
        ["outsideWritesNotChecked"] = new JsonArray(),
        ["tasks"] = new JsonArray(tasks)
    };

    private static JsonObject Task(PlanDefinition plan, string id, TaskJournalEntry? entry, string outcome, string? claim)
    {
        AttemptRecord? last = entry?.Attempts is [.., var newest] ? newest : null;
        bool escalated = last?.Outcome == AttemptOutcome.NeedsHuman;
        return new JsonObject
        {
            ["id"] = id,
            ["outcome"] = outcome,
            ["kind"] = escalated ? NeedsHumanKinds.Parse(last!.NeedsHumanKind) : null,
            ["claim"] = escalated ? claim : null,
            ["lastAttemptOutcome"] = last is null ? null : JournalJson.OutcomeToken(last.Outcome),
            ["failedGuardrails"] = Checks(last?.FailedGuardrails ?? []),
            ["attempts"] = entry?.Attempts.Count ?? 0,
            ["model"] = last?.Provenance?.Model,
            ["runner"] = last?.Provenance?.Runner,
            ["logDir"] = last is null ? null : Path.GetFullPath(Path.Combine(plan.PlanDirectory, last.LogDir))
        };
    }

    private static JsonArray Checks(IEnumerable<FailedGuardrail> checks) =>
        new([.. checks.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["reason"] = c.Reason })]);

    private static string StateToken(RunLivenessState liveness) => liveness switch
    {
        RunLivenessState.Running => "running",
        RunLivenessState.Ended => "ended",
        RunLivenessState.ExitedWithoutFinishing => "exited-without-finishing",
        _ => "unknown"
    };

    /// <summary>
    /// What each task's agent asked when it stopped, from the newest <c>task-settled</c> row that carries a question. The
    /// journal keeps only the claim's kind. A torn last line is normal while a run is writing, so it is skipped.
    /// </summary>
    private static Dictionary<string, string> Claims(IReadOnlyList<string> eventLines)
    {
        var claims = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in eventLines.Where(l => l.Contains("\"question\"", StringComparison.Ordinal)))
        {
            try
            {
                using JsonDocument row = JsonDocument.Parse(line);
                if (Text(row.RootElement, "kind") == "task-settled"
                    && Text(row.RootElement, "taskId") is { } id && Text(row.RootElement, "question") is { } question)
                {
                    claims[id] = question;
                }
            }
            catch (JsonException)
            {
            }
        }

        return claims;
    }

    private static string? Text(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
