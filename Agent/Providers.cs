using DeskBot.Core;

namespace DeskBot.Agent;

/// <summary>The AI providers DeskBot can use. The value is stored as "provider" in config.json.</summary>
public static class Providers
{
    public const string Anthropic = "anthropic";
    public const string OpenRouter = "openrouter";
    public const string Ollama = "ollama";
    public const string OpenWebUi = "openwebui";
    /// <summary>Free tiers (Gemini, Groq, Mistral, GitHub Models) and any other OpenAI-compatible service.</summary>
    public const string Compat = "compat";
    public const string Codex = "codex";
    public const string ClaudeCode = "claude-code";

    public static string Label(string provider) => provider switch
    {
        Anthropic => "Anthropic API key",
        OpenRouter => "OpenRouter API key",
        Ollama => "Ollama (local)",
        OpenWebUi => "Open WebUI",
        Compat => "Free tiers & other APIs",
        Codex => "ChatGPT subscription (Codex)",
        ClaudeCode => "Claude subscription (Claude Code)",
        _ => provider,
    };

    public static string ModelOf(BotConfig c) => c.Provider switch
    {
        Anthropic => c.Model,
        OpenRouter => Chosen(c.OpenRouterModel),
        Ollama => Chosen(c.OllamaModel),
        OpenWebUi => Chosen(c.OpenWebUiModel),
        Compat => $"{CompatPresets.Get(c.CompatPreset).Id}: {Chosen(c.CompatModel)}",
        Codex => string.IsNullOrWhiteSpace(c.CodexModel) ? "Codex default" : c.CodexModel,
        ClaudeCode => string.IsNullOrWhiteSpace(c.ClaudeCodeModel) ? "Claude Code default" : c.ClaudeCodeModel,
        _ => "?",
    };

    /// <summary>Runs through the official Codex / Claude Code program with the user's subscription.</summary>
    public static bool IsSubscription(string provider) => provider is Codex or ClaudeCode;

    /// <summary>
    /// May cost money per call, so the spending limits apply. Open WebUI may forward to a paid API; a free-tier key
    /// can have billing turned on.
    /// </summary>
    public static bool IsPayPerUse(string provider) => provider is Anthropic or OpenRouter or OpenWebUi or Compat;

    private static string Chosen(string model) => string.IsNullOrWhiteSpace(model) ? "(not chosen)" : model;
}
