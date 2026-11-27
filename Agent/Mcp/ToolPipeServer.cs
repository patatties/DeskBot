using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskBot.Agent.Mcp;

/// <summary>
/// The DeskBot-window side of the MCP bridge: a named pipe, reachable only by the current
/// Windows user, that answers "list" and "call" requests from <see cref="McpBridge"/>.
/// Tool calls are executed one at a time through the <see cref="ToolDispatcher"/>.
/// </summary>
internal sealed class ToolPipeServer : IAsyncDisposable
{
    private readonly IReadOnlyList<CustomTool> _tools;
    private readonly ToolDispatcher _dispatcher;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly CancellationTokenSource _cts;
    private readonly Action _stopRun;
    private Task? _acceptLoop;

    public string PipeName { get; } = "deskbot-" + Guid.NewGuid().ToString("N");

    /// <param name="stopRun">Called when the user chooses "Stop task" in an approval dialog.</param>
    public ToolPipeServer(IReadOnlyList<CustomTool> tools, ToolDispatcher dispatcher, CancellationToken runToken, Action stopRun)
    {
        _tools = tools;
        _dispatcher = dispatcher;
        _stopRun = stopRun;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(runToken);
    }

    public void Start() => _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await server.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException)
            {
                await server.DisposeAsync();
                return;
            }
            _ = Task.Run(() => HandleConnectionAsync(server, ct), ct);
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        var utf8 = new UTF8Encoding(false);
        await using (stream)
        using (var reader = new StreamReader(stream, utf8))
        await using (var writer = new StreamWriter(stream, utf8) { AutoFlush = true, NewLine = "\n" })
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line is null) return;
                    var request = JsonNode.Parse(line)!.AsObject();
                    var response = new JsonObject { ["id"] = request["id"]?.DeepClone() };
                    try
                    {
                        response["result"] = request["method"]?.GetValue<string>() switch
                        {
                            "list" => ListTools(),
                            "call" => await CallAsync(request, ct),
                            var other => throw new InvalidOperationException($"Unknown request '{other}'."),
                        };
                    }
                    catch (OperationCanceledException)
                    {
                        response["error"] = "The task was stopped by the user.";
                        _stopRun();
                    }
                    catch (Exception ex)
                    {
                        response["error"] = ex.Message;
                    }
                    await writer.WriteLineAsync(response.ToJsonString());
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (IOException) { /* bridge went away */ }
        }
    }

    private JsonObject ListTools()
    {
        var list = new JsonArray();
        foreach (var t in _tools)
        {
            var properties = new JsonObject();
            foreach (var (name, schema) in t.Properties) properties[name] = JsonNode.Parse(schema.GetRawText());
            list.Add(new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = properties,
                    ["required"] = new JsonArray(t.Required.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
                },
            });
        }
        return new JsonObject { ["tools"] = list };
    }

    private async Task<JsonObject> CallAsync(JsonObject request, CancellationToken ct)
    {
        var name = request["name"]?.GetValue<string>() ?? "";
        IReadOnlyDictionary<string, JsonElement> args;
        using (var doc = JsonDocument.Parse(request["arguments"]?.ToJsonString() ?? "{}"))
        {
            args = doc.RootElement.ValueKind == JsonValueKind.Object
                ? doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())
                : new Dictionary<string, JsonElement>();
        }
        var call = new ToolCall(Guid.NewGuid().ToString("N"), name, ComputerMembers.All.Contains(name), args);

        await _oneAtATime.WaitAsync(ct);
        ToolOutcome outcome;
        try
        {
            outcome = await _dispatcher.ExecuteAsync(call, ct);
            // Show the model the effect of each action right away; saves a separate screenshot call.
            if ((call.IsComputer || name == BotTools.ClickElement) && !outcome.IsError && outcome.Png is null && !ComputerMembers.ReadOnly.Contains(name))
                outcome = _dispatcher.AttachScreenshot(outcome);
        }
        finally
        {
            _oneAtATime.Release();
        }

        var content = new JsonArray();
        if (!string.IsNullOrEmpty(outcome.Text)) content.Add(new JsonObject { ["type"] = "text", ["text"] = outcome.Text });
        if (outcome.Png is not null)
        {
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(outcome.Png),
                ["mimeType"] = "image/png",
            });
        }
        if (content.Count == 0) content.Add(new JsonObject { ["type"] = "text", ["text"] = "OK" });
        return new JsonObject { ["content"] = content, ["isError"] = outcome.IsError };
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop; } catch { }
        }
        _cts.Dispose();
        _oneAtATime.Dispose();
    }
}
