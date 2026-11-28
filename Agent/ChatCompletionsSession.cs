using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskBot.Agent;

/// <summary>
/// Where an OpenAI-compatible Chat Completions API lives (OpenRouter, Ollama, Open WebUI).
/// </summary>
/// <param name="Name">Shown in error messages, e.g. "Ollama".</param>
/// <param name="ChatUrl">Full URL of the chat completions endpoint.</param>
/// <param name="ApiKey">Bearer key; null when the server needs none (Ollama).</param>
/// <param name="Free">Runs on the user's own hardware: every call costs $0.</param>
/// <param name="Timeout">Local models can be slow, so they get more time per answer.</param>
public sealed record ChatEndpoint(string Name, string ChatUrl, string? ApiKey, bool Free, TimeSpan Timeout)
{
    public const string OpenRouterChatUrl = "https://openrouter.ai/api/v1/chat/completions";

    public static ChatEndpoint OpenRouter(string apiKey) =>
        new("OpenRouter", OpenRouterChatUrl, apiKey, Free: false, TimeSpan.FromMinutes(5));

    /// <param name="baseUrl">e.g. http://localhost:11434</param>
    public static ChatEndpoint Ollama(string baseUrl) =>
        new("Ollama", baseUrl.TrimEnd('/') + "/v1/chat/completions", null, Free: true, TimeSpan.FromMinutes(15));

    /// <param name="baseUrl">e.g. http://localhost:3000</param>
    public static ChatEndpoint OpenWebUi(string baseUrl, string apiKey) =>
        new("Open WebUI", baseUrl.TrimEnd('/') + "/api/chat/completions", apiKey, Free: false, TimeSpan.FromMinutes(15));

    /// <param name="baseUrl">The service URL ending before /chat/completions, e.g. https://api.groq.com/openai/v1</param>
    public static ChatEndpoint Compat(string name, string baseUrl, string? apiKey) =>
        new(name, baseUrl.TrimEnd('/') + "/chat/completions", string.IsNullOrWhiteSpace(apiKey) ? null : apiKey, Free: false, TimeSpan.FromMinutes(10));
}

/// <summary>
/// Conversation with any model behind an OpenAI-compatible Chat Completions API (OpenRouter, Ollama,
/// Open WebUI). Computer actions are offered as function tools; screenshots go back as images in a user
/// message after the tool results (tool messages can only hold text).
/// Only the most recent screenshots are kept in the history to limit cost and context size.
/// </summary>
internal sealed class ChatCompletionsSession : IModelSession
{
    private const int MaxTokens = 16000;
    private const int KeepScreenshots = 3;

    /// <summary>Per-request timeouts come from the endpoint, so the client itself never times out first.</summary>
    internal static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly ChatEndpoint _endpoint;

    /// <summary>The service and model of this conversation (e.g. to measure the model's aim).</summary>
    public ChatEndpoint Endpoint => _endpoint;
    public string Model => _model;

    /// <summary>"low", "medium" or "high": how hard a reasoning model thinks (OpenRouter only); null = the model's default.</summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>Told when DeskBot waits for a rate limit, so the user sees why nothing happens.</summary>
    public Action<string>? OnWait { get; set; }
    private readonly string _model;
    private readonly JsonArray _tools = [];
    private readonly List<JsonObject> _messages = [];

    public ChatCompletionsSession(ChatEndpoint endpoint, string model, string systemPrompt, IEnumerable<CustomTool> tools)
    {
        _endpoint = endpoint;
        _model = model;
        _messages.Add(new JsonObject { ["role"] = "system", ["content"] = systemPrompt });
        foreach (var t in tools)
        {
            var properties = new JsonObject();
            foreach (var (name, schema) in t.Properties) properties[name] = JsonNode.Parse(schema.GetRawText());
            _tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = properties,
                        ["required"] = new JsonArray(t.Required.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
                    },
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
        _messages.Add(new JsonObject { ["role"] = "user", ["content"] = text });
    }

    public async Task<ModelTurn> SendAsync(CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = _model,
            ["messages"] = new JsonArray(_messages.Select(m => (JsonNode?)m.DeepClone()).ToArray()),
            ["tools"] = _tools.DeepClone(),
            ["tool_choice"] = "auto",
            ["max_tokens"] = MaxTokens,
            ["stream"] = false,
        };
        // OpenRouter: how hard reasoning models think (ignored by models that can't). Other services may reject the field.
        if (ReasoningEffort is { } effort && _endpoint.ChatUrl == ChatEndpoint.OpenRouterChatUrl)
            body["reasoning"] = new JsonObject { ["effort"] = effort };

        var root = await PostAsync(_endpoint, body, ct, OnWait);
        var choice = root["choices"]?[0] ?? throw new InvalidOperationException($"{_endpoint.Name} returned no answer.");
        if (choice["error"] is JsonNode choiceError)
            throw new InvalidOperationException($"{_endpoint.Name} / model error: {choiceError["message"] ?? choiceError}");

        var message = choice["message"]?.AsObject() ?? throw new InvalidOperationException($"{_endpoint.Name} returned an empty message.");
        // Keep the assistant message unchanged (including reasoning details some providers need back).
        var echo = (JsonObject)message.DeepClone();
        echo["role"] = "assistant";
        _messages.Add(echo);

        var calls = new List<ToolCall>();
        if (message["tool_calls"] is JsonArray toolCalls)
        {
            foreach (var tc in toolCalls)
            {
                var id = tc?["id"]?.GetValue<string>();
                if (string.IsNullOrEmpty(id))
                {
                    // Some local servers leave the id out; the answer must still refer to one.
                    id = "call_" + Guid.NewGuid().ToString("N")[..12];
                    if (tc is JsonObject o) o["id"] = id;
                }
                var name = tc?["function"]?["name"]?.GetValue<string>() ?? "";
                var args = ParseArguments(tc?["function"]?["arguments"]);
                calls.Add(new ToolCall(id, name, ComputerMembers.All.Contains(name), args));
            }
            echo["tool_calls"] = toolCalls.DeepClone();
        }

        _unanswered = calls;
        var finish = choice["finish_reason"]?.GetValue<string>() ?? "";
        var stop = calls.Count > 0 ? "tool_use"
            : finish switch { "length" => "max_tokens", "content_filter" => "refusal", _ => "end_turn" };

        var usage = root["usage"];
        return new ModelTurn(
            ContentText(message["content"]),
            calls,
            stop,
            stop == "refusal" ? "content filter" : null,
            root["model"]?.GetValue<string>() ?? _model,
            ReadLong(usage?["prompt_tokens"]),
            ReadLong(usage?["completion_tokens"]),
            ReadLong(usage?["prompt_tokens_details"]?["cached_tokens"]),
            ReadLong(usage?["prompt_tokens_details"]?["cache_write_tokens"]),
            _endpoint.Free ? 0m : ReadCost(usage?["cost"]));
    }

    public void AddToolResults(IReadOnlyList<ToolOutcome> outcomes)
    {
        _unanswered = [];
        var images = new JsonArray();
        foreach (var o in outcomes)
        {
            var text = o.Text ?? (o.Png is null ? "OK" : "");
            if (o.Png is not null)
            {
                text = (text.Length > 0 ? text + " " : "") + "The image is attached in the next message.";
                images.Add(new JsonObject { ["type"] = "text", ["text"] = $"Image for tool call {o.Id}:" });
                images.Add(new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64," + Convert.ToBase64String(o.Png) },
                });
            }
            _messages.Add(new JsonObject
            {
                ["role"] = "tool",
                ["tool_call_id"] = o.Id,
                ["content"] = o.IsError && !text.StartsWith("Error", StringComparison.Ordinal) ? "Error: " + text : text,
            });
        }
        if (images.Count > 0) _messages.Add(new JsonObject { ["role"] = "user", ["content"] = images });
        PruneOldScreenshots();
    }

    /// <summary>Replaces all but the newest screenshots with a short note, so long tasks stay affordable.</summary>
    private void PruneOldScreenshots()
    {
        var seen = 0;
        for (var i = _messages.Count - 1; i >= 0; i--)
        {
            if (_messages[i]["content"] is not JsonArray parts) continue;
            for (var j = parts.Count - 1; j >= 0; j--)
            {
                if (parts[j]?["type"]?.GetValue<string>() != "image_url") continue;
                if (++seen > KeepScreenshots)
                    parts[j] = new JsonObject { ["type"] = "text", ["text"] = "[older screenshot removed]" };
            }
        }
    }

    private static IReadOnlyDictionary<string, JsonElement> ParseArguments(JsonNode? arguments)
    {
        try
        {
            var json = arguments is JsonValue v && v.TryGetValue<string>(out var s) ? s : arguments?.ToJsonString() ?? "{}";
            if (string.IsNullOrWhiteSpace(json)) json = "{}";
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        }
        catch (JsonException)
        {
            return new Dictionary<string, JsonElement>();
        }
    }

    private static long ReadLong(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<long>(out var l)) return l;
        return v.TryGetValue<double>(out var d) ? (long)d : 0;
    }

    /// <summary>OpenRouter reports the cost of each call in credits (= US dollars).</summary>
    private static decimal? ReadCost(JsonNode? cost)
    {
        if (cost is not JsonValue v) return null;
        if (v.TryGetValue<decimal>(out var d)) return d;
        if (v.TryGetValue<double>(out var f)) return (decimal)f;
        if (v.TryGetValue<string>(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) return p;
        return null;
    }

    private static string ContentText(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray parts => string.Join("\n", parts.Select(p => p?["text"]?.GetValue<string>()).Where(t => !string.IsNullOrEmpty(t))),
        _ => "",
    };

    /// <summary>The server asked to slow down (429) or is briefly overloaded (503).</summary>
    private sealed class RateLimitedException(TimeSpan? retryAfter, string message) : Exception(message)
    {
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }

    private const int MaxRateLimitRetries = 4;
    private static readonly TimeSpan MaxRateLimitWait = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Posts a request. When the service says "too many requests" (common on free tiers) DeskBot waits as long as it
    /// asks (or 10, 20, 40 s) and tries again, up to 4 times. A long wait (a daily limit) is not waited for: the error
    /// goes up, so the fallback model can take over.
    /// </summary>
    internal static async Task<JsonNode> PostAsync(ChatEndpoint endpoint, JsonObject body, CancellationToken ct, Action<string>? onWait = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await PostOnceAsync(endpoint, body, ct);
            }
            catch (RateLimitedException ex) when (attempt <= MaxRateLimitRetries)
            {
                var wait = ex.RetryAfter ?? TimeSpan.FromSeconds(10 * Math.Pow(2, attempt - 1));
                if (wait > MaxRateLimitWait)
                    throw new InvalidOperationException($"{ex.Message} The limit resets in {Math.Ceiling(wait.TotalMinutes)} minutes.");
                if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
                onWait?.Invoke($"{endpoint.Name} asks to slow down (rate limit); waiting {Math.Ceiling(wait.TotalSeconds)} s and trying again ({attempt}/{MaxRateLimitRetries})…");
                await Task.Delay(wait, ct);
            }
            catch (RateLimitedException ex)
            {
                throw new InvalidOperationException(ex.Message + " Still limited after several tries; free tiers have per-minute and per-day limits.");
            }
        }
    }

    private static async Task<JsonNode> PostOnceAsync(ChatEndpoint endpoint, JsonObject body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.ChatUrl)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (endpoint.ApiKey is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);
        if (endpoint.ChatUrl == ChatEndpoint.OpenRouterChatUrl) request.Headers.Add("X-Title", "DeskBot");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(endpoint.Timeout);

        HttpResponseMessage response;
        string text;
        try
        {
            response = await Http.SendAsync(request, timeout.Token);
            text = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"Can't reach {endpoint.Name} at {endpoint.ChatUrl}: {ex.Message}" +
                                                (endpoint.Free ? " Is Ollama running?" : ""));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"{endpoint.Name} did not answer within {endpoint.Timeout.TotalMinutes:0} minutes.");
        }

        using (response)
        {
            JsonNode? root = null;
            try { root = JsonNode.Parse(text); } catch (JsonException) { }

            var error = root?["error"];
            var errorMessage = error is JsonValue ev && ev.TryGetValue<string>(out var es) ? es
                : error?["message"]?.GetValue<string>() ?? root?["detail"]?.ToString();
            if ((int)response.StatusCode is 429 or 503)
            {
                var retry = response.Headers.RetryAfter is { } ra
                    ? ra.Delta ?? (ra.Date is { } d ? d - DateTimeOffset.UtcNow : null)
                    : null;
                throw new RateLimitedException(retry,
                    $"{endpoint.Name} error {(int)response.StatusCode}: {errorMessage ?? Shorten(text, 200)}.");
            }
            if (!response.IsSuccessStatusCode || errorMessage is not null)
            {
                var hint = (int)response.StatusCode switch
                {
                    401 => $" Check the {endpoint.Name} API key on the AI model page.",
                    402 => $" Your {endpoint.Name} credit is too low.",
                    403 => " The key may not have access to this model, or its spending limit was reached.",
                    404 => " Check the address and the model name on the AI model page.",
                    429 => " Rate limit reached; try again in a moment.",
                    _ => "",
                };
                throw new InvalidOperationException(
                    $"{endpoint.Name} error {(int)response.StatusCode}: {errorMessage ?? Shorten(text, 300)}.{hint}");
            }
            return root ?? throw new InvalidOperationException($"{endpoint.Name} returned an unreadable answer.");
        }
    }

    /// <summary>One question with one image and no tools (used to measure a model's aim). Returns the answer text.</summary>
    public static async Task<string> AskWithImageAsync(ChatEndpoint endpoint, string model, string text, byte[] png, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = 2000,
            ["stream"] = false,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = text },
                    new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64," + Convert.ToBase64String(png) },
                    }),
            }),
        };
        var root = await PostAsync(endpoint, body, ct);
        return ContentText(root["choices"]?[0]?["message"]?["content"]);
    }

    public static async Task<string> TestConnectionAsync(ChatEndpoint endpoint, string model, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = 300,
            ["stream"] = false,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Reply with the single word: OK" }),
        };
        var root = await PostAsync(endpoint, body, ct);
        var served = root["model"]?.GetValue<string>() ?? model;
        return $"Connected. {served} answered.";
    }

    internal static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
