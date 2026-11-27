using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace DeskBot.Api;

/// <summary>
/// "DeskBot.exe --mcp-stdio --port 8765 --token XYZ": an MCP server over stdin/stdout for clients that only speak
/// stdio (e.g. Claude Desktop). Every JSON-RPC line is forwarded to the running DeskBot's local MCP endpoint.
/// DeskBot itself must be running with the API turned on.
/// </summary>
public static class McpStdioProxy
{
    public const string Argument = "--mcp-stdio";

    public static int Run(string[] args)
    {
        string? Value(string name)
        {
            var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        var port = int.TryParse(Value("--port"), out var p) ? p : 8765;
        var token = Value("--token") ?? Environment.GetEnvironmentVariable("DESKBOT_TOKEN");
        if (string.IsNullOrEmpty(token))
        {
            Console.Error.WriteLine("DeskBot MCP: give the token with --token (Settings → API and MCP server) or DESKBOT_TOKEN.");
            return 2;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var url = $"http://127.0.0.1:{port}/mcp";
        var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        string? line;
        while ((line = stdin.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonNode? id = null;
            try { id = JsonNode.Parse(line)?["id"]?.DeepClone(); } catch { /* forwarded as is; the server answers */ }
            try
            {
                using var content = new StringContent(line, Encoding.UTF8, "application/json");
                using var response = http.PostAsync(url, content).GetAwaiter().GetResult();
                var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (id is null) continue; // notification: no answer expected
                if (!response.IsSuccessStatusCode && !body.TrimStart().StartsWith('{'))
                    body = ErrorLine(id, $"DeskBot answered {(int)response.StatusCode}.");
                else if (!response.IsSuccessStatusCode && JsonNode.Parse(body)?["error"] is JsonValue)
                    body = ErrorLine(id, JsonNode.Parse(body)!["error"]!.GetValue<string>());
                stdout.WriteLine(body.ReplaceLineEndings(" "));
            }
            catch (HttpRequestException)
            {
                if (id is not null)
                    stdout.WriteLine(ErrorLine(id, $"DeskBot is not reachable on port {port}. Start DeskBot and turn on the API in Settings."));
            }
        }
        return 0;
    }

    private static string ErrorLine(JsonNode id, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id.DeepClone(),
        ["error"] = new JsonObject { ["code"] = -32000, ["message"] = message },
    }.ToJsonString();
}
