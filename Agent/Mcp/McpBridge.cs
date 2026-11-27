using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace DeskBot.Agent.Mcp;

/// <summary>
/// Runs inside "DeskBot.exe --mcp-bridge &lt;pipe&gt;", started by Codex or Claude Code.
/// Speaks MCP (JSON-RPC 2.0, one message per line) on stdin/stdout and relays tool listing
/// and tool calls over a private named pipe to the DeskBot window that started the run.
/// </summary>
public static class McpBridge
{
    public const string Argument = "--mcp-bridge";
    private const string DefaultProtocolVersion = "2025-06-18";

    public static int Run(string pipeName)
    {
        var utf8 = new UTF8Encoding(false);
        using var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        try
        {
            pipe.Connect(15_000);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"DeskBot bridge: cannot reach the DeskBot window ({ex.Message}).");
            return 2;
        }
        using var pipeReader = new StreamReader(pipe, utf8);
        using var pipeWriter = new StreamWriter(pipe, utf8) { AutoFlush = true, NewLine = "\n" };
        var nextId = 0;

        JsonNode Forward(JsonObject request)
        {
            request["id"] = ++nextId;
            pipeWriter.WriteLine(request.ToJsonString());
            var line = pipeReader.ReadLine() ?? throw new IOException("The DeskBot window closed the connection.");
            var response = JsonNode.Parse(line)!;
            if (response["error"] is JsonNode err) throw new InvalidOperationException(err.GetValue<string>());
            return response["result"]!.DeepClone();
        }

        string? input;
        while ((input = stdin.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(input)) continue;
            JsonNode? message;
            try { message = JsonNode.Parse(input); } catch { continue; }

            var method = message?["method"]?.GetValue<string>();
            var id = message?["id"];
            if (method is null || id is null) continue; // responses and notifications need no answer

            JsonNode result;
            try
            {
                switch (method)
                {
                    case "initialize":
                        result = new JsonObject
                        {
                            ["protocolVersion"] = message!["params"]?["protocolVersion"]?.DeepClone() ?? DefaultProtocolVersion,
                            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                            ["serverInfo"] = new JsonObject { ["name"] = "deskbot", ["version"] = Core.Updater.CurrentVersion.ToString() },
                            ["instructions"] = "Tools to see this Windows computer's screen and control mouse and keyboard.",
                        };
                        break;
                    case "ping":
                        result = new JsonObject();
                        break;
                    case "tools/list":
                        result = Forward(new JsonObject { ["method"] = "list" });
                        break;
                    case "tools/call":
                        result = Forward(new JsonObject
                        {
                            ["method"] = "call",
                            ["name"] = message!["params"]?["name"]?.DeepClone(),
                            ["arguments"] = message["params"]?["arguments"]?.DeepClone() ?? new JsonObject(),
                        });
                        break;
                    default:
                        WriteError(stdout, id, -32601, $"Method not found: {method}");
                        continue;
                }
            }
            catch (Exception ex)
            {
                WriteError(stdout, id, -32603, ex.Message);
                continue;
            }

            stdout.WriteLine(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString());
        }
        return 0;
    }

    private static void WriteError(StreamWriter stdout, JsonNode id, int code, string message) =>
        stdout.WriteLine(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        }.ToJsonString());
}
