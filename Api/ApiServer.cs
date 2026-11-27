using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskBot.Api;

/// <summary>
/// DeskBot's local API (REST under /api) and MCP server (Streamable HTTP, JSON responses, at /mcp).
/// Security:
/// <list type="bullet">
/// <item>Listens on 127.0.0.1 / localhost only: not reachable from the network. Works without admin rights.</item>
/// <item>Every request needs "Authorization: Bearer &lt;token&gt;" (compared in constant time).</item>
/// <item>Requests with an Origin header (web pages in a browser) are refused, so a website can't drive DeskBot.</item>
/// <item>Tasks started here follow the same safety mode, blocked programs and approval dialogs as tasks started by hand.</item>
/// </list>
/// </summary>
public sealed class ApiServer : IAsyncDisposable
{
    public const string McpProtocolVersion = "2025-06-18";
    private const int MaxBodyBytes = 256 * 1024;
    private const int MaxWaitSeconds = 900;

    private readonly IDeskBotControl _control;
    private readonly byte[] _token;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public int Port { get; }

    /// <summary>Serve the REST API under /api (switched separately from MCP in Settings).</summary>
    public bool RestEnabled { get; init; } = true;
    /// <summary>Serve the MCP server at /mcp.</summary>
    public bool McpEnabled { get; init; } = true;
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    /// <summary>Lines for the DeskBot log (who called what). Never contains the token.</summary>
    public event Action<string>? Log;

    public ApiServer(IDeskBotControl control, int port, string token)
    {
        _control = control;
        Port = port;
        _token = Encoding.UTF8.GetBytes(token);
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Prefixes.Add($"http://localhost:{port}/");
    }

    /// <summary>Starts listening. Throws with a readable message when the port is taken.</summary>
    public void Start()
    {
        try
        {
            _listener.Start();
        }
        catch (HttpListenerException ex)
        {
            throw new InvalidOperationException($"Port {Port} can't be used ({ex.Message}). Choose another port in Settings.");
        }
        _loop = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch when (_cts.IsCancellationRequested || !_listener.IsListening) { return; }
            catch (HttpListenerException) { continue; }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        try
        {
            // A browser page (any Origin) may never talk to DeskBot: blocks drive-by attacks from websites.
            if (!string.IsNullOrEmpty(request.Headers["Origin"]))
            {
                await WriteJsonAsync(response, 403, Error("Requests from web pages are not allowed."));
                return;
            }
            if (!Authorized(request))
            {
                response.AddHeader("WWW-Authenticate", "Bearer");
                await WriteJsonAsync(response, 401, Error("Missing or wrong token. Send 'Authorization: Bearer <token>' (Settings → API and MCP server)."));
                return;
            }

            var path = request.Url?.AbsolutePath.TrimEnd('/').ToLowerInvariant() ?? "";
            if (path == "/mcp")
            {
                if (!McpEnabled) await WriteJsonAsync(response, 404, Error("The MCP server is turned off in DeskBot's Settings."));
                else await HandleMcpAsync(context);
                return;
            }
            if (!RestEnabled)
            {
                await WriteJsonAsync(response, 404, Error("The REST API is turned off in DeskBot's Settings."));
                return;
            }

            var (status, body) = await HandleRestAsync(request, path);
            await WriteJsonAsync(response, status, body);
        }
        catch (Exception ex)
        {
            try { await WriteJsonAsync(response, 500, Error(ex.Message)); } catch { /* client gone */ }
        }
    }

    private bool Authorized(HttpListenerRequest request)
    {
        var header = request.Headers["Authorization"] ?? "";
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var given = Encoding.UTF8.GetBytes(header[7..].Trim());
        return CryptographicOperations.FixedTimeEquals(given, _token);
    }

    // ------------------------------------------------------------------ REST

    private async Task<(int Status, JsonNode Body)> HandleRestAsync(HttpListenerRequest request, string path)
    {
        var method = request.HttpMethod.ToUpperInvariant();
        var body = method == "POST" ? await ReadBodyAsync(request) : null;
        string? Str(string key) => body?[key]?.GetValue<string>();
        int Wait() => Math.Clamp(body?["wait_seconds"]?.GetValue<int>() ?? 0, 0, MaxWaitSeconds);

        switch (method, path)
        {
            case ("GET", "/api" or "/api/status"):
                return (200, StatusJson(_control.GetStatus()));

            case ("GET", "/api/activity"):
            {
                var lines = int.TryParse(request.QueryString["lines"], out var n) ? Math.Clamp(n, 1, 500) : 50;
                return (200, new JsonObject { ["lines"] = new JsonArray(_control.Activity(lines).Select(l => (JsonNode?)l).ToArray()) });
            }

            case ("POST", "/api/tasks"):
            {
                var task = Str("task")?.Trim();
                if (string.IsNullOrEmpty(task)) return (400, Error("Send {\"task\": \"...\"}."));
                Log?.Invoke($"API: start task \"{Shorten(task, 120)}\"");
                if (await _control.StartTaskAsync(task) is { } why) return (409, Error(why));
                return (202, await AfterStartAsync(Wait()));
            }

            case ("POST", "/api/continue"):
            {
                var direction = Str("direction")?.Trim();
                if (string.IsNullOrEmpty(direction)) return (400, Error("Send {\"direction\": \"...\"}."));
                Log?.Invoke($"API: continue with \"{Shorten(direction, 120)}\"");
                if (await _control.ContinueAsync(direction) is { } why) return (409, Error(why));
                return (202, await AfterStartAsync(Wait()));
            }

            case ("POST", "/api/pause"):
                return Done(await _control.PauseAsync(), "pause");
            case ("POST", "/api/resume"):
                return Done(await _control.ResumeAsync(), "resume");
            case ("POST", "/api/stop"):
                return Done(await _control.StopAsync(), "stop");

            case ("POST", "/api/chat"):
            {
                var message = Str("message")?.Trim();
                if (string.IsNullOrEmpty(message)) return (400, Error("Send {\"message\": \"...\"}."));
                var reset = body?["reset"]?.GetValue<bool>() ?? false;
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                return (200, new JsonObject { ["answer"] = await _control.ChatAsync(message, reset, timeout.Token) });
            }

            default:
                return (404, Error("Unknown endpoint. See GET /api/status, GET /api/activity, POST /api/tasks, /api/continue, " +
                                   "/api/pause, /api/resume, /api/stop, /api/chat, and the MCP server at /mcp."));
        }

        (int, JsonNode) Done(string? why, string what)
        {
            Log?.Invoke($"API: {what}");
            return why is null ? (200, StatusJson(_control.GetStatus())) : (409, Error(why));
        }
    }

    private async Task<JsonNode> AfterStartAsync(int waitSeconds)
    {
        if (waitSeconds <= 0) return StatusJson(_control.GetStatus());
        await Task.Delay(500); // let the task start
        return StatusJson(await _control.WaitUntilIdleAsync(TimeSpan.FromSeconds(waitSeconds), _cts.Token));
    }

    // ------------------------------------------------------------------ MCP

    private static readonly JsonArray McpTools = BuildTools();

    private async Task HandleMcpAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        if (request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            response.AddHeader("Allow", "POST");
            await WriteJsonAsync(response, 405, Error("This MCP server only answers POST requests (no event stream)."));
            return;
        }
        if (!request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(response, 405, Error("Use POST."));
            return;
        }

        var message = await ReadBodyAsync(request);
        if (message is JsonArray)
        {
            await WriteJsonAsync(response, 400, RpcError(null, -32600, "Batches are not supported."));
            return;
        }
        if (message is not JsonObject rpc || rpc["method"]?.GetValue<string>() is not { } method)
        {
            await WriteJsonAsync(response, 400, RpcError(null, -32600, "Not a JSON-RPC request."));
            return;
        }

        var id = rpc["id"]?.DeepClone();
        if (id is null)
        {
            // A notification (e.g. notifications/initialized): accepted, no answer.
            response.StatusCode = 202;
            response.Close();
            return;
        }

        JsonNode result;
        try
        {
            result = method switch
            {
                "initialize" => new JsonObject
                {
                    ["protocolVersion"] = rpc["params"]?["protocolVersion"]?.GetValue<string>() ?? McpProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "deskbot", ["version"] = Core.Updater.CurrentVersion.ToString() },
                    ["instructions"] =
                        "DeskBot operates this Windows computer with screen, mouse and keyboard. Start a task with deskbot_run_task " +
                        "(optionally wait for it), follow it with deskbot_status / deskbot_activity, and pause, resume, stop or " +
                        "redirect it. Approvals and questions appear on the user's screen. deskbot_chat talks with DeskBot about " +
                        "its notes and past runs without touching the computer.",
                },
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = McpTools.DeepClone() },
                "tools/call" => await CallToolAsync(rpc["params"] as JsonObject),
                _ => throw new RpcException(-32601, $"Unknown method '{method}'."),
            };
        }
        catch (RpcException ex)
        {
            await WriteJsonAsync(response, 200, RpcError(id, ex.Code, ex.Message));
            return;
        }
        await WriteJsonAsync(response, 200, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });
    }

    private async Task<JsonNode> CallToolAsync(JsonObject? parameters)
    {
        var name = parameters?["name"]?.GetValue<string>() ?? throw new RpcException(-32602, "Missing tool name.");
        var args = parameters?["arguments"] as JsonObject ?? new JsonObject();
        string? Str(string key) => args[key]?.GetValue<string>();
        int Wait() => Math.Clamp(args["wait_seconds"]?.GetValue<int>() ?? 0, 0, MaxWaitSeconds);
        Log?.Invoke($"MCP: {name}");

        try
        {
            switch (name)
            {
                case "deskbot_status":
                    return ToolText(StatusText(_control.GetStatus()));
                case "deskbot_activity":
                {
                    var lines = Math.Clamp(args["lines"]?.GetValue<int>() ?? 40, 1, 500);
                    var list = _control.Activity(lines);
                    return ToolText(list.Count == 0 ? "No activity yet." : string.Join("\n", list));
                }
                case "deskbot_run_task":
                {
                    var task = Str("task")?.Trim();
                    if (string.IsNullOrEmpty(task)) return ToolText("Give the task in 'task'.", isError: true);
                    if (await _control.StartTaskAsync(task) is { } why) return ToolText(why, isError: true);
                    return ToolText("Task started.\n" + StatusText(await AfterStartStatusAsync(Wait())));
                }
                case "deskbot_continue":
                {
                    var direction = Str("direction")?.Trim();
                    if (string.IsNullOrEmpty(direction)) return ToolText("Give the new direction in 'direction'.", isError: true);
                    if (await _control.ContinueAsync(direction) is { } why) return ToolText(why, isError: true);
                    return ToolText("Continuing.\n" + StatusText(await AfterStartStatusAsync(Wait())));
                }
                case "deskbot_wait":
                    return ToolText(StatusText(await _control.WaitUntilIdleAsync(TimeSpan.FromSeconds(Math.Max(1, Wait())), _cts.Token)));
                case "deskbot_pause":
                    return Simple(await _control.PauseAsync(), "Paused after the current action.");
                case "deskbot_resume":
                    return Simple(await _control.ResumeAsync(), "Resumed.");
                case "deskbot_stop":
                    return Simple(await _control.StopAsync(), "Stopping after the current action.");
                case "deskbot_chat":
                {
                    var message = Str("message")?.Trim();
                    if (string.IsNullOrEmpty(message)) return ToolText("Give the message in 'message'.", isError: true);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                    return ToolText(await _control.ChatAsync(message, args["reset"]?.GetValue<bool>() ?? false, timeout.Token));
                }
                default:
                    throw new RpcException(-32602, $"Unknown tool '{name}'.");
            }
        }
        catch (RpcException) { throw; }
        catch (Exception ex) { return ToolText($"Error: {ex.Message}", isError: true); }

        JsonNode Simple(string? why, string ok) => why is null ? ToolText(ok) : ToolText(why, isError: true);
    }

    private async Task<DeskBotStatus> AfterStartStatusAsync(int waitSeconds)
    {
        if (waitSeconds <= 0) return _control.GetStatus();
        await Task.Delay(500);
        return await _control.WaitUntilIdleAsync(TimeSpan.FromSeconds(waitSeconds), _cts.Token);
    }

    private static JsonArray BuildTools()
    {
        JsonObject Tool(string name, string description, JsonObject properties, string[] required, bool readOnly, bool destructive = false) => new()
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(required.Select(r => (JsonNode?)r).ToArray()),
            },
            ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly, ["destructiveHint"] = destructive },
        };
        JsonObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };
        var wait = Prop("integer", $"Optional: wait up to this many seconds (max {MaxWaitSeconds}) for the task to finish before answering.");

        return
        [
            Tool("deskbot_status", "Is DeskBot working? Shows the current or last task, step, paused state, last result and costs.",
                new JsonObject(), [], readOnly: true),
            Tool("deskbot_activity", "The most recent lines of DeskBot's activity log (what it did and why).",
                new JsonObject { ["lines"] = Prop("integer", "How many lines (default 40, max 500).") }, [], readOnly: true),
            Tool("deskbot_run_task",
                "Give DeskBot a task to do on this Windows computer with screen, mouse and keyboard, e.g. 'Export the report in Excel " +
                "as PDF to Documents'. Only one task runs at a time. Its safety rules apply: approvals and questions appear on the " +
                "user's screen. Use wait_seconds to wait for the result, or follow it with deskbot_status.",
                new JsonObject { ["task"] = Prop("string", "The task, in plain language."), ["wait_seconds"] = wait.DeepClone() },
                ["task"], readOnly: false, destructive: true),
            Tool("deskbot_continue", "Continue the last task with a new direction (after it finished, failed or was stopped).",
                new JsonObject { ["direction"] = Prop("string", "What DeskBot should do differently or next."), ["wait_seconds"] = wait.DeepClone() },
                ["direction"], readOnly: false, destructive: true),
            Tool("deskbot_wait", "Wait until the running task is finished (or the time is up) and return the status.",
                new JsonObject { ["wait_seconds"] = Prop("integer", $"Maximum seconds to wait (max {MaxWaitSeconds}).") }, ["wait_seconds"], readOnly: true),
            Tool("deskbot_pause", "Pause the running task after its current action.", new JsonObject(), [], readOnly: false),
            Tool("deskbot_resume", "Resume a paused task.", new JsonObject(), [], readOnly: false),
            Tool("deskbot_stop", "Stop the running task after its current action.", new JsonObject(), [], readOnly: false),
            Tool("deskbot_chat",
                "Talk with DeskBot about itself without it touching the computer: what it knows (memory), its skills and " +
                "instructions, and why a past task went well or wrong. It can update its own notes when asked.",
                new JsonObject { ["message"] = Prop("string", "Your message."), ["reset"] = Prop("boolean", "Start a new conversation first.") },
                ["message"], readOnly: false),
        ];
    }

    private static JsonNode ToolText(string text, bool isError = false) => new JsonObject
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };

    private sealed class RpcException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }

    private static JsonNode RpcError(JsonNode? id, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    // ------------------------------------------------------------------ helpers

    private static JsonNode StatusJson(DeskBotStatus s) => JsonSerializer.SerializeToNode(s, Json)!;

    private static string StatusText(DeskBotStatus s)
    {
        var sb = new StringBuilder();
        sb.AppendLine(s.Running ? (s.Paused ? "State: paused" : $"State: working (step {s.Step})") : "State: idle");
        if (s.Task is not null) sb.AppendLine($"Task: {s.Task}");
        if (!s.Running && s.LastResult is not null)
            sb.AppendLine($"Last result ({(s.LastSucceeded == true ? "finished" : "not finished")}): {s.LastResult}");
        sb.AppendLine($"Provider: {s.Provider}, model: {s.Model}. Spent today ${s.SpentTodayUsd:0.000}, this month ${s.SpentThisMonthUsd:0.00}.");
        sb.Append($"DeskBot {s.Version}");
        return sb.ToString();
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private static JsonNode Error(string message) => new JsonObject { ["error"] = message };

    private static async Task<JsonNode?> ReadBodyAsync(HttpListenerRequest request)
    {
        if (request.ContentLength64 > MaxBodyBytes) throw new InvalidOperationException("Request too large.");
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync();
        if (text.Length > MaxBodyBytes) throw new InvalidOperationException("Request too large.");
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { throw new InvalidOperationException("The body is not valid JSON."); }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, int status, JsonNode body)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        if (_loop is not null) { try { await _loop; } catch { } }
        _cts.Dispose();
    }
}
