using System.Text.Json;

namespace Guardrails.Core.Breakdown;

/// <summary>
/// What a breakdown session read from outside the repository (#846), taken from its own stream log. Sessions have copied
/// another project's plan they found nearby, so the operator is told. Only Read, Grep and Glob name their path; what a
/// shell command read is not seen.
/// </summary>
public static class OutsideReads
{
    /// <summary>The distinct paths, in the order first read; empty when there are none or the log cannot be read.</summary>
    public static IReadOnlyList<string> Find(string streamLogPath, string workspace)
    {
        string[] allowed =
        [
            RepositoryRoot(workspace),
            Path.Combine(AppContext.BaseDirectory, "skills"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude") // its skills and tool output
        ];

        var found = new List<string>();
        try
        {
            foreach (string line in File.ReadLines(streamLogPath))
            {
                foreach (string path in PathsRead(line))
                {
                    if (Path.IsPathFullyQualified(path) && !allowed.Any(root => IsUnder(path, root)) && !found.Contains(path))
                    {
                        found.Add(path);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A report on the session, never a reason for it to fail.
        }

        return found;
    }

    private static IEnumerable<string> PathsRead(string line)
    {
        if (!line.Contains("\"tool_use\"", StringComparison.Ordinal))
        {
            return [];
        }

        try
        {
            using JsonDocument row = JsonDocument.Parse(line);
            return
            [
                .. from block in Content(row.RootElement)
                   where Text(block, "type") == "tool_use" && Text(block, "name") is "Read" or "Grep" or "Glob"
                   where block.TryGetProperty("input", out _)
                   let input = block.GetProperty("input")
                   let path = Text(input, "file_path") ?? Text(input, "path")
                   where path is not null
                   select path
            ];
        }
        catch (JsonException)
        {
            return []; // a torn line
        }
    }

    private static IEnumerable<JsonElement> Content(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object
        && row.TryGetProperty("message", out JsonElement message) && message.ValueKind == JsonValueKind.Object
        && message.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray()
            : [];

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>The folder holding <c>.git</c> above <paramref name="workspace"/>, or the workspace itself outside a repository.</summary>
    private static string RepositoryRoot(string workspace)
    {
        for (DirectoryInfo? folder = new(Path.GetFullPath(workspace)); folder is not null; folder = folder.Parent)
        {
            if (Path.Exists(Path.Combine(folder.FullName, ".git")))
            {
                return folder.FullName;
            }
        }

        return Path.GetFullPath(workspace);
    }

    private static bool IsUnder(string path, string root)
    {
        string relative = Path.GetRelativePath(Canonical(root), Canonical(path));
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathFullyQualified(relative);
    }

    /// <summary>macOS spells <c>/tmp</c> and <c>/var</c> both with and without <c>/private</c>.</summary>
    private static string Canonical(string path)
    {
        string full = Path.GetFullPath(path);
        return OperatingSystem.IsMacOS() && full.StartsWith("/private/", StringComparison.Ordinal) ? full["/private".Length..] : full;
    }
}
