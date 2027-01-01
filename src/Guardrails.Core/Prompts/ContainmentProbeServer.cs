using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Guardrails.Core.Prompts;

/// <summary>
/// A loopback stand-in for the Messages API that asks the connected <c>claude</c> to write one file, then records what
/// the tool call came back with (#848). No model is involved, so the answer depends only on the CLI and its settings.
/// </summary>
internal sealed class ContainmentProbeServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly string _target;
    private readonly Task _loop;
    private volatile string? _toolResult;
    private volatile string? _toolAsked;
    private volatile bool _turnWithoutWriteTool;

    private ContainmentProbeServer(HttpListener listener, string baseUrl, string target)
    {
        _listener = listener;
        _target = target;
        BaseUrl = baseUrl;
        _loop = Task.Run(ServeAsync);
    }

    public string BaseUrl { get; }

    /// <summary>The write tool the CLI was asked to use, or null when it was never asked.</summary>
    public string? ToolAsked => _toolAsked;

    /// <summary>What the CLI reported for that call, or null when it never did.</summary>
    public string? ToolResult => _toolResult;

    /// <summary>True when the CLI connected but offered neither <c>Write</c> nor <c>Edit</c>.</summary>
    public bool OffersNoWriteTool => _turnWithoutWriteTool && _toolAsked is null;

    /// <summary>Start on a free loopback port. <paramref name="target"/> is the file the CLI is asked to write.</summary>
    public static ContainmentProbeServer Start(string target)
    {
        // HttpListener cannot take port 0, so a free port is found first; another process can win it in between.
        for (int attempt = 1; ; attempt++)
        {
            string url = $"http://127.0.0.1:{FreePort()}";
            var listener = new HttpListener();
            listener.Prefixes.Add(url + "/");
            try
            {
                listener.Start();
                return new ContainmentProbeServer(listener, url, target);
            }
            catch (HttpListenerException) when (attempt < 10)
            {
                ((IDisposable)listener).Dispose();
            }
        }
    }

    public void Dispose()
    {
        ((IDisposable)_listener).Dispose();
        _loop.Wait(TimeSpan.FromSeconds(5));
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task ServeAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            try
            {
                await AnswerAsync(context).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // One bad or dropped request must not end the probe; a missing answer is reported as unconfirmed.
                context.Response.Abort();
            }
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        string path = context.Request.Url?.AbsolutePath ?? "";
        if (context.Request.HttpMethod != "POST" || !path.EndsWith("/messages", StringComparison.Ordinal))
        {
            bool counting = path.EndsWith("/count_tokens", StringComparison.Ordinal);
            context.Response.StatusCode = counting || context.Request.HttpMethod == "HEAD" ? 200 : 404;
            await SendAsync(context, "application/json", counting ? """{"input_tokens":1}""" : "").ConfigureAwait(false);
            return;
        }

        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        JsonNode request = JsonNode.Parse(await reader.ReadToEndAsync().ConfigureAwait(false))!;
        string model = (string?)request["model"] ?? "probe";

        JsonNode? answered = (request["messages"] as JsonArray ?? [])
            .Select(m => m?["content"]).OfType<JsonArray>().SelectMany(c => c)
            .FirstOrDefault(c => (string?)c?["type"] == "tool_result");
        string[] tools = [.. (request["tools"] as JsonArray ?? []).Select(t => (string?)t?["name"] ?? "")];
        string? tool = new[] { "Write", "Edit" }.FirstOrDefault(tools.Contains);

        JsonObject block, delta;
        string stop;
        if (answered is null && tool is not null)
        {
            _toolAsked = tool;
            JsonObject input = tool == "Write"
                ? new JsonObject { ["file_path"] = _target, ["content"] = "guardrails containment probe\n" }
                : new JsonObject { ["file_path"] = _target, ["old_string"] = "", ["new_string"] = "guardrails containment probe\n" };
            block = new JsonObject { ["type"] = "tool_use", ["id"] = "toolu_guardrails_probe", ["name"] = tool, ["input"] = new JsonObject() };
            delta = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = input.ToJsonString() };
            stop = "tool_use";
        }
        else
        {
            if (answered is not null)
            {
                _toolResult = TextOf(answered["content"]);
            }
            else if (tools.Length > 0)
            {
                _turnWithoutWriteTool = true;
            }

            block = new JsonObject { ["type"] = "text", ["text"] = "" };
            delta = new JsonObject { ["type"] = "text_delta", ["text"] = "done" };
            stop = "end_turn";
        }

        JsonObject message = new()
        {
            ["id"] = "msg_guardrails_probe", ["type"] = "message", ["role"] = "assistant", ["model"] = model,
            ["content"] = new JsonArray(), ["stop_reason"] = null, ["stop_sequence"] = null,
            ["usage"] = new JsonObject { ["input_tokens"] = 1, ["output_tokens"] = 1 }
        };
        var events = new StringBuilder();
        void Event(JsonObject e) => events.Append("event: ").Append((string?)e["type"]).Append("\ndata: ").Append(e.ToJsonString()).Append("\n\n");
        Event(new() { ["type"] = "message_start", ["message"] = message });
        Event(new() { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = block });
        Event(new() { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = delta });
        Event(new() { ["type"] = "content_block_stop", ["index"] = 0 });
        Event(new()
        {
            ["type"] = "message_delta", ["delta"] = new JsonObject { ["stop_reason"] = stop, ["stop_sequence"] = null },
            ["usage"] = new JsonObject { ["output_tokens"] = 1 }
        });
        Event(new() { ["type"] = "message_stop" });
        await SendAsync(context, "text/event-stream", events.ToString()).ConfigureAwait(false);
    }

    private static string TextOf(JsonNode? content) => content switch
    {
        JsonArray parts => string.Join("\n", parts.Select(p => (string?)p?["text"])),
        JsonValue value => value.ToString(),
        _ => ""
    };

    private static async Task SendAsync(HttpListenerContext context, string contentType, string body)
    {
        context.Response.ContentType = contentType;
        if (context.Request.HttpMethod != "HEAD")
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }

        context.Response.Close();
    }
}
