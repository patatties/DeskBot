using DeskBot.Core;

namespace DeskBot.Agent;

/// <summary>Creates a conversation with an API provider, using its key / address and model from the AI model page.</summary>
internal static class SessionFactory
{
    /// <summary>The model saved on the AI model page for a provider.</summary>
    public static string SavedModel(BotConfig config, string provider) => provider switch
    {
        Providers.Anthropic => config.Model,
        Providers.OpenRouter => config.OpenRouterModel,
        Providers.Ollama => config.OllamaModel,
        Providers.OpenWebUi => config.OpenWebUiModel,
        Providers.Compat => config.CompatModel,
        _ => "",
    };

    private static ChatCompletionsSession CompatSession(BotConfig config, SecretStore secrets, string model, string system,
        IReadOnlyList<CustomTool> tools)
    {
        var preset = CompatPresets.Get(config.CompatPreset);
        var url = CompatPresets.UrlFor(preset.Id, config.CompatUrl);
        if (url.Length == 0) throw new InvalidOperationException("Enter the service's address on the AI model page.");
        var key = secrets.Get(CompatPresets.KeyName(preset.Id));
        if (key is null && preset.Id != "other")
            throw new InvalidOperationException($"No API key for {preset.Name}. Enter it on the AI model page.");
        return new ChatCompletionsSession(ChatEndpoint.Compat(preset.Name.Split(" — ")[0], url, key), model, system, tools);
    }

    /// <param name="model">The model to use; null or empty = the one saved for that provider.</param>
    /// <param name="tools">DeskBot's tools for this conversation.</param>
    /// <param name="computer">
    /// Offer the computer actions (screen, mouse, keyboard). False for the chat, where the bot only talks and manages its notes.
    /// </param>
    public static IModelSession Create(BotConfig config, SecretStore secrets, string provider, string? model, string system,
        IReadOnlyList<CustomTool> tools, bool computer)
    {
        model = string.IsNullOrWhiteSpace(model) ? SavedModel(config, provider).Trim() : model.Trim();
        if (model.Length == 0) throw new InvalidOperationException($"Choose a {Providers.Label(provider)} model on the AI model page.");
        IReadOnlyList<CustomTool> chatTools = computer ? [.. GenericTools.Computer, .. tools] : tools;
        return provider switch
        {
            Providers.Anthropic => new ClaudeSession(
                secrets.GetAnthropicKey() ?? throw new InvalidOperationException("No Anthropic API key. Enter it on the AI model page."),
                model, config.Effort, system, tools, computer),
            Providers.OpenRouter => new ChatCompletionsSession(ChatEndpoint.OpenRouter(
                secrets.Get(SecretStore.OpenRouterKey) ?? throw new InvalidOperationException("No OpenRouter API key. Enter it on the AI model page.")),
                model, system, chatTools),
            Providers.Ollama => new ChatCompletionsSession(ChatEndpoint.Ollama(config.OllamaUrl), model, system, chatTools),
            Providers.OpenWebUi => new ChatCompletionsSession(ChatEndpoint.OpenWebUi(config.OpenWebUiUrl,
                secrets.Get(SecretStore.OpenWebUiKey) ?? throw new InvalidOperationException("No Open WebUI API key. Enter it on the AI model page.")),
                model, system, chatTools),
            Providers.Compat => CompatSession(config, secrets, model, system, chatTools),
            _ => throw new InvalidOperationException($"Unknown provider '{provider}'. Choose one on the AI model page."),
        };
    }
}
