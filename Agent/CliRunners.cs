using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBot.Agent.Mcp;
using DeskBot.Core;

namespace DeskBot.Agent;

/// <summary>
/// Runs a task through the official Claude Code program, signed in with the user's own
/// Claude subscription. Claude Code gets only DeskBot's tools (via the MCP bridge); its
/// built-in tools (shell, files, web) are switched off.
/// </summary>
internal static class ClaudeCodeRunner
{
    public static async Task<string> RunAsync(BotHome home, BotConfig config, string systemPrompt, string taskMessage,
        ToolPipeServer pipe, RunLog log, Action<string> say, CancellationToken ct, string workName = "claude-code")
    {
        var claude = CliTools.Locate(CliTools.ClaudeCode, config.ClaudeCodePath)
                     ?? throw new InvalidOperationException("Claude Code is not installed. Install it on the AI model page.");

        var work = RuntimeDir(home, workName);
        var mcpConfig = Path.Combine(work, "mcp.json");
        var promptFile = Path.Combine(work, "system-prompt.md");
        File.WriteAllText(mcpConfig, new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["deskbot"] = new JsonObject
                {
                    ["type"] = "stdio",
                    ["command"] = Environment.ProcessPath,
                    ["args"] = new JsonArray(McpBridge.Argument, pipe.PipeName),
                },
            },
        }.ToJsonString(), new UTF8Encoding(false));
        File.WriteAllText(promptFile, systemPrompt, new UTF8Encoding(false));

        var args = new List<string>
        {
            "-p",
            "--mcp-config", mcpConfig,
            "--strict-mcp-config",
            "--tools", "",                          // no built-in tools: no shell, files or web
            "--allowedTools", "mcp__deskbot__*",    // DeskBot's own tools need no extra prompt; DeskBot asks itself
            "--permission-mode", "dontAsk",
            "--append-system-prompt-file", promptFile,
            "--output-format", "stream-json",
            "--verbose",
            // No --max-turns: DeskBot's own step limit (with "continue?") applies to every tool call.
        };
        if (!string.IsNullOrWhiteSpace(config.ClaudeCodeModel)) { args.Add("--model"); args.Add(config.ClaudeCodeModel.Trim()); }

        var psi = CliTools.StartInfo(claude, args, work);
        psi.Environment.Remove("ANTHROPIC_API_KEY");   // an API key would override the subscription login
        psi.Environment.Remove("ANTHROPIC_AUTH_TOKEN");
        psi.Environment["MCP_TOOL_TIMEOUT"] = "900000"; // approval dialogs can take a while

        log.Write($"Starting Claude Code ({Path.GetFileName(claude)}) with your Claude subscription…");
        string? final = null;
        var failed = false;
        var (exit, errTail) = await CliTools.RunAsync(psi, taskMessage, line =>
        {
            JsonNode? evt;
            try { evt = JsonNode.Parse(line); } catch { log.Write(line); return; }
            switch (evt?["type"]?.GetValue<string>())
            {
                case "system" when evt["subtype"]?.GetValue<string>() == "init":
                    var server = evt["mcp_servers"]?.AsArray().FirstOrDefault(s => s?["name"]?.GetValue<string>() == "deskbot");
                    var status = server?["status"]?.GetValue<string>() ?? "unknown";
                    log.Write(status == "connected" ? "Claude Code connected to DeskBot's tools." : $"Warning: DeskBot tools status: {status}");
                    break;
                case "assistant":
                    foreach (var block in evt["message"]?["content"]?.AsArray() ?? [])
                    {
                        if (block?["type"]?.GetValue<string>() == "text" && block["text"]?.GetValue<string>() is { Length: > 0 } text)
                            { log.Write($"Claude: {text}"); say(text); }
                        else if (block?["type"]?.GetValue<string>() == "thinking" &&
                                 block["thinking"]?.GetValue<string>() is { Length: > 0 } thought)
                            say(thought); // progress notes, when Claude Code shows them

                    }
                    break;
                case "result":
                    final = evt["result"]?.GetValue<string>();
                    failed = evt["is_error"]?.GetValue<bool>() == true;
                    var turns = evt["num_turns"]?.ToString() ?? "?";
                    log.Write($"Claude Code finished ({evt["subtype"]}, {turns} turns).");
                    break;
            }
        }, ct);

        if (failed || (exit != 0 && final is null))
        {
            var detail = final ?? errTail;
            throw new InvalidOperationException(
                $"Claude Code stopped with an error: {Shorten(detail)}" +
                (detail.Contains("login", StringComparison.OrdinalIgnoreCase) || detail.Contains("auth", StringComparison.OrdinalIgnoreCase)
                    ? " — sign in on the AI model page." : ""));
        }
        return string.IsNullOrWhiteSpace(final) ? "Finished." : final;
    }

    internal static string RuntimeDir(BotHome home, string name)
    {
        var dir = Path.Combine(home.Root, "runtime", name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static string Shorten(string s) => s.Length <= 500 ? s.Trim() : s[..500].Trim() + "…";
}

/// <summary>
/// Runs a task through the official Codex program, signed in with the user's own ChatGPT
/// subscription. Codex reaches DeskBot's tools via the MCP bridge; its sandbox is read-only.
/// </summary>
internal static class CodexRunner
{
    /// <summary>A TOML basic string: double quotes with backslashes and quotes escaped.</summary>
    private static string Toml(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static async Task<string> RunAsync(BotHome home, BotConfig config, string systemPrompt, string taskMessage,
        ToolPipeServer pipe, RunLog log, Action<string> say, CancellationToken ct, string workName = "codex")
    {
        var codex = CliTools.Locate(CliTools.Codex, config.CodexPath)
                    ?? throw new InvalidOperationException("Codex is not installed. Install it on the AI model page.");

        int loginCode;
        try
        {
            (loginCode, _) = await CliTools.QuickAsync(codex, ["login", "status"], ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // QuickAsync's own 30-second limit, not the user's Stop.
            throw new InvalidOperationException("Codex did not answer within 30 seconds when checking the sign-in. Try 'Check' on the AI model page.");
        }
        if (loginCode != 0)
            throw new InvalidOperationException("Codex is not signed in. Click 'Sign in' on the AI model page and sign in with your ChatGPT account.");

        var work = ClaudeCodeRunner.RuntimeDir(home, workName);
        var lastMessageFile = Path.Combine(work, "last-message.txt");
        if (File.Exists(lastMessageFile)) File.Delete(lastMessageFile);

        // -c values are TOML. Single-quoted TOML strings need no escaping of backslashes in Windows paths.
        var args = new List<string>
        {
            "exec",
            "--json",
            "--skip-git-repo-check",
            "--sandbox", "read-only",
            "-o", lastMessageFile,
            "-c", "approval_policy='never'",
            // TOML basic strings (double quotes, escaped): a path may contain ' (e.g. C:\Users\O'Brien\...).
            "-c", $"mcp_servers.deskbot.command={Toml(Environment.ProcessPath ?? "DeskBot.exe")}",
            "-c", $"mcp_servers.deskbot.args=[{Toml(McpBridge.Argument)},{Toml(pipe.PipeName)}]",
            "-c", "mcp_servers.deskbot.startup_timeout_sec=30",
            "-c", "mcp_servers.deskbot.tool_timeout_sec=900",
        };
        if (!string.IsNullOrWhiteSpace(config.CodexModel)) { args.Add("-m"); args.Add(config.CodexModel.Trim()); }
        args.Add("-"); // prompt from stdin

        var prompt = new StringBuilder()
            .AppendLine("<deskbot_instructions>")
            .AppendLine("Work only through the deskbot MCP tools (screenshot, clicks, typing, ask_user, save_memory, save_skill).")
            .AppendLine("Do not run shell commands or edit files directly.")
            .AppendLine()
            .AppendLine(systemPrompt)
            .AppendLine("</deskbot_instructions>")
            .AppendLine()
            .AppendLine("# Task")
            .AppendLine(taskMessage)
            .ToString();

        var psi = CliTools.StartInfo(codex, args, work);
        psi.Environment.Remove("OPENAI_API_KEY"); // use the ChatGPT sign-in, not an API key

        log.Write($"Starting Codex ({Path.GetFileName(codex)}) with your ChatGPT subscription…");
        string? lastAgentMessage = null;
        string? error = null;
        var turnFailed = false;
        var (exit, errTail) = await CliTools.RunAsync(psi, prompt, line =>
        {
            JsonNode? evt;
            try { evt = JsonNode.Parse(line); } catch { log.Write(line); return; }
            switch (evt?["type"]?.GetValue<string>())
            {
                case "item.completed":
                    var item = evt["item"];
                    var itemType = item?["type"]?.GetValue<string>();
                    if (itemType == "agent_message" && item?["text"]?.GetValue<string>() is { Length: > 0 } text)
                    {
                        lastAgentMessage = text;
                        log.Write($"Codex: {text}");
                        say(text);
                    }
                    else if (itemType is "command_execution")
                    {
                        log.Write($"Note: Codex ran a command in its read-only sandbox: {item?["command"]}");
                    }
                    break;
                case "turn.completed":
                    var usage = evt["usage"];
                    if (usage is not null) log.Write($"Codex turn done: {usage["input_tokens"]} in / {usage["output_tokens"]} out tokens.");
                    break;
                case "turn.failed":
                    turnFailed = true;
                    error = evt["error"]?["message"]?.GetValue<string>() ?? evt.ToJsonString();
                    break;
                case "error":
                    // Can be a temporary problem (e.g. reconnecting); only fatal if the run does not finish.
                    error = evt["message"]?.GetValue<string>() ?? evt.ToJsonString();
                    log.Write($"Codex reported: {error}");
                    break;
            }
        }, ct);

        var final = File.Exists(lastMessageFile) ? File.ReadAllText(lastMessageFile).Trim() : lastAgentMessage;
        if (turnFailed || exit != 0 || string.IsNullOrWhiteSpace(final))
        {
            var detail = error ?? errTail;
            if (turnFailed || exit != 0 || detail.Length > 0)
                throw new InvalidOperationException($"Codex stopped with an error: {ClaudeCodeRunner.Shorten(detail)}");
        }
        return string.IsNullOrWhiteSpace(final) ? "Finished." : final;
    }
}
