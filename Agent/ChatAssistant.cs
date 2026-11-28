using System.Text;
using DeskBot.Agent.Mcp;
using DeskBot.Core;

namespace DeskBot.Agent;

/// <summary>
/// The Chat page: a conversation with the bot about itself (its notes, skills, instructions and past runs).
/// It has no computer actions at all: the tools are limited to <see cref="BotTools.ChatToolNames"/>, enforced by
/// the dispatcher. API providers keep the conversation; Codex / Claude Code get the transcript with each message.
/// </summary>
public sealed class ChatAssistant
{
    private const int MaxToolRounds = 25;

    private readonly BotHome _home;
    private BotConfig _config;
    private readonly SecretStore _secrets;
    private readonly UsageTracker _usage;
    private readonly List<(bool FromUser, string Text)> _history = [];
    private IModelSession? _session;
    private string? _sessionProvider;
    private RunLog? _log;
    private ToolDispatcher? _dispatcher;

    public ChatAssistant(BotHome home, BotConfig config, SecretStore secrets, UsageTracker usage)
    {
        _home = home;
        _config = config;
        _secrets = secrets;
        _usage = usage;
    }

    /// <summary>Lines for the Activity-style log of the chat (tool use).</summary>
    public event Action<string>? Log;

    /// <summary>Uses new settings (config.json was edited by hand). The conversation starts again with the new provider.</summary>
    public void UseConfig(BotConfig config)
    {
        _config = config;
        _session = null;
        _sessionProvider = null;
        _dispatcher = null;
        _log = null;
    }

    /// <summary>Forgets the conversation.</summary>
    public void Reset()
    {
        _history.Clear();
        _session = null;
        _sessionProvider = null;
        _log = null;
        _dispatcher = null;
    }

    /// <summary>Sends one message and returns the bot's answer. Throws on provider errors.</summary>
    public async Task<string> SendAsync(string message, CancellationToken ct)
    {
        if (_log is null)
        {
            _log = new RunLog(_home, "chat", saveScreenshots: false);
            _log.Line += line => Log?.Invoke(line);
            _log.Write($"Chat with {Providers.Label(_config.Provider)}, model: {Providers.ModelOf(_config)}");
            _dispatcher = new ToolDispatcher(_config, new NullHost(), _log, new ComputerExecutor(_config), new BotTools(_home),
                describeScreenshots: false, new PauseGate(), new Guidance())
            {
                AllowedTools = BotTools.ChatToolNames,
            };
        }

        var system = PromptBuilder.BuildChat(_home, _config, out var warnings);
        foreach (var w in warnings) _log.Write($"Warning: {w}");
        var tools = BotTools.ChatDefinitions(_config.AllowLearning);

        string answer;
        if (Providers.IsSubscription(_config.Provider))
        {
            answer = await CliAsync(system, tools, message, ct);
        }
        else
        {
            // A new provider (changed on the AI model page) starts a new conversation with the history as context.
            if (_session is null || _sessionProvider != _config.Provider)
            {
                _session = SessionFactory.Create(_config, _secrets, _config.Provider, null, system, tools, computer: false);
                _sessionProvider = _config.Provider;
                if (_history.Count > 0) _session.AddUserText("Earlier in this chat:\n" + Transcript() + "\n(continue the conversation)");
            }
            answer = await ApiAsync(_session, message, ct);
        }

        _history.Add((true, message));
        _history.Add((false, answer));
        return answer;
    }

    private async Task<string> ApiAsync(IModelSession session, string message, CancellationToken ct)
    {
        session.AddUserText(message);
        for (var round = 0; round < MaxToolRounds; round++)
        {
            if (Providers.IsPayPerUse(_config.Provider) && _usage.LimitReached(_config, 0) is { } limit)
                return $"I can't answer right now: {limit} (Settings page).";

            var turn = await session.SendAsync(ct);
            var estimated = turn.ReportedCostUsd is null;
            var cost = turn.ReportedCostUsd ?? AnthropicPricing.Estimate(turn.ServedBy, turn.InputTokens, turn.OutputTokens,
                                                                         turn.CacheReadTokens, turn.CacheWriteTokens);
            _usage.Record(new UsageRecord(DateTime.Now, _config.Provider, turn.ServedBy, turn.InputTokens, turn.OutputTokens,
                turn.CacheReadTokens, turn.CacheWriteTokens, cost, estimated, "chat"));

            if (turn.Calls.Count == 0)
            {
                if (turn.StopReason == "pause_turn") continue;
                return string.IsNullOrWhiteSpace(turn.Text) ? "(no answer)" : turn.Text.Trim();
            }

            var outcomes = new List<ToolOutcome>();
            foreach (var call in turn.Calls) outcomes.Add(await _dispatcher!.ExecuteAsync(call, ct));
            session.AddToolResults(outcomes);
        }
        return "I stopped after many tool calls without an answer. Please ask again more specifically.";
    }

    /// <summary>Codex / Claude Code: one run per message, with the conversation so far in the prompt.</summary>
    private async Task<string> CliAsync(string system, IReadOnlyList<CustomTool> tools, string message, CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var pipe = new ToolPipeServer(tools, _dispatcher!, runCts.Token, runCts.Cancel);
        pipe.Start();
        var prompt = (_history.Count == 0 ? "" : "The conversation so far:\n" + Transcript() + "\n\n") +
                     $"The user's new message:\n{message}\n\nAnswer this message (you may use your tools first).";
        return _config.Provider == Providers.Codex
            ? await CodexRunner.RunAsync(_home, _config, system, prompt, pipe, _log!, _ => { }, runCts.Token, workName: "codex-chat")
            : await ClaudeCodeRunner.RunAsync(_home, _config, system, prompt, pipe, _log!, _ => { }, runCts.Token, workName: "claude-code-chat");
    }

    private string Transcript()
    {
        var sb = new StringBuilder();
        foreach (var (fromUser, text) in _history.TakeLast(30))
            sb.Append(fromUser ? "User: " : "DeskBot: ").AppendLine(text.Length > 4000 ? text[..4000] + "…" : text);
        return sb.ToString();
    }

    /// <summary>The chat never shows dialogs, moves the pointer or touches the avatar.</summary>
    internal sealed class NullHost : IAgentHost
    {
        public Task<Approval> ApproveAsync(string description, byte[]? screenshotPng, (double X, double Y)? targetInShot) =>
            Task.FromResult(Approval.Deny);
        public Task<UserReply> AskUserAsync(string question) => Task.FromResult(new UserReply(ReplyKind.NoAnswer));
        public void SetPaused(bool paused) { }
        public Task GlideAgentPointerAsync(int x, int y) => Task.CompletedTask;
        public void SetAvatarClickThrough(bool clickThrough) { }
        public Task<bool> AskContinueAsync(int stepsDone, int more) => Task.FromResult(true);
        public void SetActivity(AgentMood mood, string text) { }
        public void SetNarration(string text) { }
        public void SetStep(int step) { }
    }
}
