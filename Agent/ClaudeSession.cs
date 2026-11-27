using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace DeskBot.Agent;

/// <summary>
/// Conversation with Claude through the official Anthropic SDK, using the computer toolset
/// (computer_toolset_20260801) plus DeskBot's own tools.
/// Server-side refusal fallbacks are enabled ("default" routing), so a declined request is
/// re-served by a suitable fallback model within the same call.
/// </summary>
internal sealed class ClaudeSession : IModelSession
{
    private const string ComputerToolset = "computer";
    private const int MaxTokens = 16000;

    private readonly AnthropicClient _client;
    private readonly string _model;
    private readonly string _effort;
    private readonly string _systemPrompt;
    private readonly List<BetaToolUnion> _tools;
    private readonly List<BetaMessageParam> _messages = [];

    /// <param name="computer">Offer Claude's computer toolset; false for the chat (no screen, mouse or keyboard).</param>
    public ClaudeSession(string apiKey, string model, string effort, string systemPrompt, IEnumerable<CustomTool> customTools,
        bool computer = true)
    {
        _client = new AnthropicClient { ApiKey = apiKey };
        _model = model;
        _effort = effort;
        _systemPrompt = systemPrompt;

        _tools = computer ? [new BetaToolUnion(new BetaComputerToolset20260801())] : [];
        foreach (var t in customTools)
        {
            _tools.Add(new BetaTool
            {
                Name = t.Name,
                Description = t.Description,
                InputSchema = new()
                {
                    Properties = t.Properties.ToDictionary(kv => kv.Key, kv => kv.Value),
                    Required = t.Required.ToList(),
                },
            });
        }
    }

    // Tool calls from the last response that have not been answered yet (e.g. the task was stopped mid-batch).
    private List<ToolCall> _unanswered = [];

    public void AddUserText(string text)
    {
        // Every tool call must get a result before the conversation can continue.
        if (_unanswered.Count > 0)
            AddToolResults(_unanswered.Select(c => new ToolOutcome(c.Id, c.IsComputer, "Interrupted: the task was stopped around here, so this action may or may not have run. Check the screen.", null, true)).ToList());

        _messages.Add(new BetaUserMessageParam
        {
            Content = new List<BetaContentBlockParam> { new BetaTextBlockParam { Text = text } },
        });
    }

    public async Task<ModelTurn> SendAsync(CancellationToken ct)
    {
        var useFallbacks = SupportsFallbacks(_model);
        BetaFallbacksParam? fallbacks = null;
        if (useFallbacks) fallbacks = new Default();

        // Progress updates: the model's short notes between tool calls ("what I'm doing and why") come back
        // as readable thinking summaries, shown in the avatar's speech bubble. Reasoning itself stays hidden.
        var useUpdates = SupportsProgressUpdates(_model);
        var betas = new List<Anthropic.Core.ApiEnum<string, Anthropic.Models.Beta.AnthropicBeta>>();
        if (useFallbacks) betas.Add("server-side-fallback-2026-07-01");
        if (useUpdates) betas.Add("thinking-display-updates-2026-08-18");
        BetaThinkingConfigParam? thinking = null;
        if (useUpdates) thinking = new BetaThinkingConfigAdaptive { Display = Display.Updates };

        var parameters = new MessageCreateParams
        {
            Model = _model,
            MaxTokens = MaxTokens,
            System = new List<BetaTextBlockParam>
            {
                new() { Text = _systemPrompt, CacheControl = new BetaCacheControlEphemeral() },
            },
            Messages = _messages,
            Tools = _tools,
            OutputConfig = new BetaOutputConfig { Effort = ParseEffort(_effort) },
            // Cache the growing conversation (screenshots) between turns.
            CacheControl = new BetaCacheControlEphemeral(),
            Betas = betas.Count > 0 ? betas : null,
            Fallbacks = fallbacks,
            Thinking = thinking,
        };

        BetaMessage response = await _client.Beta.Messages.Create(parameters, ct);

        var echo = new List<BetaContentBlockParam>();
        var calls = new List<ToolCall>();
        var text = new System.Text.StringBuilder();
        var notes = new List<string>();

        foreach (BetaContentBlock block in response.Content)
        {
            if (block.TryPickText(out BetaTextBlock? t))
            {
                echo.Add(new BetaTextBlockParam { Text = t.Text });
                if (text.Length > 0) text.AppendLine();
                text.Append(t.Text);
            }
            else if (block.TryPickThinking(out BetaThinkingBlock? th))
            {
                // Thinking blocks go back unchanged; the signature must be preserved.
                echo.Add(new BetaThinkingBlockParam { Thinking = th.Thinking, Signature = th.Signature });
                if (!string.IsNullOrWhiteSpace(th.Thinking)) notes.Add(th.Thinking.Trim());
            }
            else if (block.TryPickRedactedThinking(out BetaRedactedThinkingBlock? rt))
            {
                echo.Add(new BetaRedactedThinkingBlockParam { Data = rt.Data });
            }
            else if (block.TryPickToolUse(out BetaToolUseBlock? tu))
            {
                var isComputer = tu.ToolsetName == ComputerToolset;
                echo.Add(new BetaToolUseBlockParam
                {
                    ID = tu.ID,
                    Name = tu.Name,
                    Input = tu.Input,
                    ToolsetName = tu.ToolsetName,
                });
                calls.Add(new ToolCall(tu.ID, tu.Name, isComputer, tu.Input));
            }
            else if (block.TryPickFallback(out BetaFallbackBlock? fb))
            {
                // Marks where a fallback model took over; must stay in place when echoed.
                echo.Add(new BetaFallbackBlockParam { From = new() { Model = fb.From.Model }, To = new() { Model = fb.To.Model } });
            }
        }

        if (echo.Count > 0) _messages.Add(new BetaAssistantMessageParam { Content = echo });
        _unanswered = calls;

        var stop = response.StopReason?.ToString() ?? "";
        string? refusal = null;
        if (stop == "refusal" && response.StopDetails is { } details)
            refusal = $"{details.Category}: {details.Explanation}";

        return new ModelTurn(
            text.ToString(),
            calls,
            stop,
            refusal,
            response.Model.ToString(),
            response.Usage.InputTokens,
            response.Usage.OutputTokens,
            response.Usage.CacheReadInputTokens ?? 0,
            response.Usage.CacheCreationInputTokens ?? 0,
            Narration: notes.Count > 0 ? notes[^1] : null);
    }

    public void AddToolResults(IReadOnlyList<ToolOutcome> outcomes)
    {
        _unanswered = [];
        if (outcomes.Count == 0) return;
        var results = new List<BetaContentBlockParam>();
        foreach (var o in outcomes)
        {
            var content = new List<Block>();
            if (!string.IsNullOrEmpty(o.Text)) content.Add(new BetaTextBlockParam { Text = o.Text });
            if (o.Png is not null)
            {
                content.Add(new BetaImageBlockParam
                {
                    Source = new BetaBase64ImageSource
                    {
                        Data = Convert.ToBase64String(o.Png),
                        MediaType = MediaType.ImagePng,
                    },
                });
            }
            if (content.Count == 0) content.Add(new BetaTextBlockParam { Text = "OK" });

            results.Add(new BetaToolResultBlockParam
            {
                ToolUseID = o.Id,
                Content = content,
                IsError = o.IsError ? true : null,
                ToolsetName = o.IsComputer ? ComputerToolset : null,
            });
        }
        _messages.Add(new BetaUserMessageParam { Content = results });
    }

    /// <summary>Models that can return progress updates (thinking display "updates").</summary>
    private static bool SupportsProgressUpdates(string model) => model is
        "claude-opus-5-5" or "claude-sonnet-5-5" or "claude-fable-5-2" or "claude-fable-5-1" or "claude-fable-5";

    /// <summary>Models that accept server-side refusal fallbacks (fallbacks: "default").</summary>
    private static bool SupportsFallbacks(string model) => model is
        "claude-opus-5-5" or "claude-opus-5" or "claude-sonnet-5-5" or "claude-fable-5-2" or "claude-fable-5-1";

    private static Effort ParseEffort(string value) => value.ToLowerInvariant() switch
    {
        "low" => Effort.Low,
        "high" => Effort.High,
        "xhigh" => Effort.Xhigh,
        "max" => Effort.Max,
        _ => Effort.Medium,
    };

    /// <summary>A tiny request to check that the key and model work.</summary>
    public static async Task<string> TestConnectionAsync(string apiKey, string model, CancellationToken ct)
    {
        var client = new AnthropicClient { ApiKey = apiKey };
        var response = await client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = model,
            MaxTokens = 256,
            OutputConfig = new BetaOutputConfig { Effort = Effort.Low },
            Messages = [new BetaUserMessageParam { Content = "Reply with the single word: OK" }],
        }, ct);
        return $"Connected. Model {response.Model} answered ({response.Usage.InputTokens} in / {response.Usage.OutputTokens} out tokens).";
    }
}
