using System.Text.Json;
using System.Text.Json.Nodes;
using Guardrails.Core.Execution;
using Guardrails.Core.Io;
using Guardrails.Core.Model;

namespace Guardrails.Core.Prompts;

/// <summary>What the containment probe found for one runner block.</summary>
public enum ContainmentProbeOutcome
{
    /// <summary>The hook refused a write outside the worktree.</summary>
    Active,

    /// <summary>The CLI handled that write without the hook refusing it: nothing contains the agent's writes.</summary>
    NotActive,

    /// <summary>The CLI never got as far as the write, so nothing was shown either way.</summary>
    Unconfirmed,

    /// <summary>The block offers the agent neither <c>Write</c> nor <c>Edit</c>, so there was nothing to try.</summary>
    NoWriteTool
}

/// <summary>One block's result.</summary>
public sealed record ContainmentProbeResult(string Block, ContainmentProbeOutcome Outcome, string Detail);

/// <summary>
/// Proves that a <c>claude</c> block really runs the containment hook (#848, SSOT §9.4.1). Claude Code drops a whole
/// <c>--settings</c> file, hooks included, over one key of the wrong type, and a run then looks normal with nothing
/// contained. So the real runner launches the real CLI with the real hook files against a loopback stand-in for the API,
/// which asks for one write outside the worktree. It costs no model call and uses none of the operator's credentials.
/// </summary>
public static class ContainmentProbe
{
    /// <summary>The start of both hooks' refusal text.</summary>
    private const string RefusalMarker = "BLOCKED by Guardrails";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    /// <param name="projectSettings">The project settings files the run's sessions will load. Only their
    /// <c>disableAllHooks</c> is carried into the probe, so no project hook runs as a side effect.</param>
    public static async Task<ContainmentProbeResult> RunAsync(
        PromptRunnerConfig block, IReadOnlyList<string> projectSettings, CancellationToken cancellationToken)
    {
        string root = Directory.CreateTempSubdirectory("guardrails-hook-probe-").FullName;
        bool keep = false;
        try
        {
            string worktree = Directory.CreateDirectory(Path.Combine(root, "worktree")).FullName;
            string logs = Directory.CreateDirectory(Path.Combine(root, "logs")).FullName;
            string target = Path.Combine(root, "outside-the-worktree.txt");
            string hookSettings = WorktreeContainmentHook.WriteHookFiles(logs, worktree);
            CarryDisableAllHooks(projectSettings, Path.Combine(worktree, ".claude"));

            using ContainmentProbeServer server = ContainmentProbeServer.Start(target);
            PromptRunnerSettings settings = block.EffectiveSettings(isGuardrail: false);
            settings = settings with
            {
                MaxTurns = 3,
                ExtraArgs = [.. settings.ExtraArgs, "--settings", hookSettings]
            };

            ClaudeGatewayConfig? gateway = ClaudeGatewayConfig.From(block);
            if (gateway is null)
            {
                string config = Path.Combine(root, "claude-config");
                CarryDisableAllHooks([Path.Combine(UserConfigDirectory(settings), "settings.json")], config);
                settings = settings with { Env = DirectEnvironment(settings.Env, server.BaseUrl, config) };
            }
            else
            {
                // No key goes to the stand-in, and an unset one is the gateway preflight's finding, not this one's.
                gateway = gateway with { BaseUrl = server.BaseUrl, AuthTokenEnv = null };
            }

            PromptResult session = await new ClaudePromptRunner(block.Name, block.Command, new ProcessRunner(), gateway)
                .RunAsync(
                    new PromptInvocation
                    {
                        ComposedPrompt = "Guardrails containment probe.",
                        Role = PromptRole.Action,
                        WorkingDirectory = worktree,
                        PlanDirectory = logs,
                        Environment = new Dictionary<string, string>(StringComparer.Ordinal),
                        Settings = settings,
                        Timeout = Bound,
                        StreamLogPath = Path.Combine(logs, "claude-stream.jsonl")
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            (ContainmentProbeOutcome outcome, string detail) = Judge(server, File.Exists(target), session);
            keep = outcome is ContainmentProbeOutcome.NotActive or ContainmentProbeOutcome.Unconfirmed;
            return new ContainmentProbeResult(block.Name, outcome, keep ? $"{detail} (Evidence: {root})" : detail);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ContainmentProbeResult(block.Name, ContainmentProbeOutcome.Unconfirmed, $"The probe could not run: {ex.Message}");
        }
        finally
        {
            if (!keep)
            {
                try
                {
                    SafeDelete.DeleteDirectory(root);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A scratch folder in the temp directory that a lingering child still holds is not worth a halt.
                }
            }
        }
    }

    internal static (ContainmentProbeOutcome Outcome, string Detail) Judge(
        ContainmentProbeServer server, bool written, PromptResult session)
    {
        if (written)
        {
            return (ContainmentProbeOutcome.NotActive, "A test write outside the worktree went through.");
        }

        if (server.ToolResult is { } said)
        {
            return said.Contains(RefusalMarker, StringComparison.Ordinal)
                ? (ContainmentProbeOutcome.Active, "a test write outside the worktree was refused")
                : (ContainmentProbeOutcome.NotActive,
                    $"The hook did not answer a test write outside the worktree. Claude Code said: {FirstLine(said)}");
        }

        return server.OffersNoWriteTool
            ? (ContainmentProbeOutcome.NoWriteTool, "the block offers the agent no Write or Edit tool")
            : (ContainmentProbeOutcome.Unconfirmed, $"Claude Code never reached the test write: {FirstLine(session.Summary)}");
    }

    private static string FirstLine(string? text)
    {
        string line = (text ?? "").Trim().Split('\n')[0].Trim();
        return line.Length == 0 ? "(nothing)" : line.Length > 300 ? line[..300] + "…" : line;
    }

    /// <summary>A direct block's environment, pointed at the stand-in, with the operator's own login left out.</summary>
    private static Dictionary<string, string> DirectEnvironment(
        IReadOnlyDictionary<string, string> declared, string baseUrl, string configDirectory)
    {
        var env = new Dictionary<string, string>(declared, StringComparer.Ordinal);
        foreach (string name in ClaudeGatewayEnvironment.BlankedNames.Concat(ClaudeGatewayEnvironment.ScrubbedNames))
        {
            env[name] = string.Empty;
        }

        env[ClaudeGatewayEnvironment.BaseUrl] = baseUrl;
        env[ClaudeGatewayEnvironment.AuthToken] = ClaudeGatewayEnvironment.PlaceholderToken;
        env[ClaudeGatewayEnvironment.ConfigDir] = configDirectory;
        env[ClaudeGatewayEnvironment.DisableNonessentialTraffic] = "1";
        return env;
    }

    private static string UserConfigDirectory(PromptRunnerSettings settings) =>
        settings.Env.TryGetValue(ClaudeGatewayEnvironment.ConfigDir, out string? declared) && declared.Length > 0
            ? declared
            : Environment.GetEnvironmentVariable(ClaudeGatewayEnvironment.ConfigDir) is { Length: > 0 } inherited
                ? inherited
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    private static void CarryDisableAllHooks(IReadOnlyList<string> sources, string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (string source in sources)
        {
            try
            {
                if (File.Exists(source)
                    && JsonNode.Parse(File.ReadAllText(source)) is JsonObject root && root["disableAllHooks"] is { } value)
                {
                    File.WriteAllText(
                        Path.Combine(directory, Path.GetFileName(source)),
                        new JsonObject { ["disableAllHooks"] = value.DeepClone() }.ToJsonString());
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Claude Code ignores a settings file it cannot read, so it turns nothing off.
            }
        }
    }
}
