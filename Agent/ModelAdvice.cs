namespace DeskBot.Agent;

/// <summary>
/// Which models are recommended for DeskBot (seeing the screen, using tools, clicking precisely), per provider.
/// Shown on the AI model page; recommended models are marked ★ in "Choose model…". Kept to model families where the
/// exact names change often, so the advice stays valid when new versions appear.
/// </summary>
public static class ModelAdvice
{
    /// <summary>The advice text for a provider (and, for "Free tiers &amp; other APIs", the chosen service).</summary>
    public static string Text(string provider, string compatPreset) => provider switch
    {
        Providers.Anthropic =>
            "★ claude-sonnet-5-5 — best value for most tasks.\n" +
            "★ claude-opus-5-5 — the most precise; for difficult or long tasks.\n" +
            "• claude-fable-5-2 — the most capable and the most expensive.\n" +
            "• claude-haiku-5-5 — cheapest; only for simple tasks.\n" +
            "Claude models are trained for computer use, so they click most precisely.",
        Providers.OpenRouter =>
            "★ anthropic/claude-sonnet-5.5 or anthropic/claude-opus-5.5 — trained for computer use, click most precisely.\n" +
            "• A current Google Gemini Pro or Flash, or a GPT model, also works well.\n" +
            "• Avoid 'lite', 'mini', 'nano', small and most free models for games and precise work: they aim poorly.\n" +
            "Recommended models are marked ★ in 'Choose model…'. ':batch' variants are left out: they don't work for live tasks.",
        Providers.Ollama =>
            "★ The largest Qwen-VL model your computer can run (e.g. qwen3-vl or qwen2.5vl; 7B works, 32B aims much better).\n" +
            "• It must be able to see images AND use tools; 'Choose model…' shows which can.\n" +
            "Local models need a good graphics card and click less precisely than the best cloud models.",
        Providers.OpenWebUi =>
            "★ A Claude model, if your Open WebUI is connected to one.\n" +
            "• Otherwise a vision model that can use tools, e.g. a large Qwen-VL model through Ollama.",
        Providers.Compat => CompatPresets.Get(compatPreset).Id switch
        {
            "gemini" => "★ A current Gemini Flash model — free tier, can see images and use tools.\n" +
                        "• Pro models aim better but have little or no free quota.\n" +
                        "• Avoid 'lite' versions for precise work.",
            "groq" => "★ A Llama 4 model (Scout or Maverick) — can see images and use tools.\n" +
                      "• Most other Groq models are text only and won't work.",
            "mistral" => "★ Mistral Medium or Mistral Large — can see images.\n" +
                         "• Avoid the small 'ministral' models for precise clicking.",
            "github" => "★ openai/gpt-4.1 or a newer GPT model — can see images and use tools.\n" +
                        "• Each model has its own small daily limit.",
            _ => "★ Any model that can see images AND use tools; the bigger the model, the more precisely it clicks.",
        },
        Providers.Codex =>
            "★ Leave the model empty: Codex then uses the best model for your ChatGPT plan.",
        Providers.ClaudeCode =>
            "★ 'sonnet' for most tasks, 'opus' for the most precise clicking.\n" +
            "• Leave empty to use Claude Code's default.",
        _ => "",
    };

    /// <summary>
    /// True for a recommended model id (marked ★ in "Choose model…"). Matched on families, so newer versions of a
    /// recommended family count too.
    /// </summary>
    public static bool IsRecommended(string provider, string compatPreset, string id)
    {
        var m = id.ToLowerInvariant();
        // Whole words only: "gemini" contains "mini" but is not a mini model.
        var words = m.Split(['-', '_', '/', '.', ':', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => w is "lite" or "mini" or "nano" or "batch")) return false;
        return provider switch
        {
            Providers.OpenRouter => m.StartsWith("anthropic/claude-sonnet-5") || m.StartsWith("anthropic/claude-opus-5") ||
                                    m.StartsWith("anthropic/claude-fable-5"),
            Providers.Ollama => m.StartsWith("qwen3-vl") || m.StartsWith("qwen2.5vl") || m.StartsWith("qwen2.5-vl"),
            Providers.OpenWebUi => m.Contains("claude") || m.Contains("qwen3-vl") || m.Contains("qwen2.5vl"),
            Providers.Compat => CompatPresets.Get(compatPreset).Id switch
            {
                "gemini" => m.Contains("gemini") && m.Contains("flash"),
                "groq" => m.Contains("llama-4"),
                "mistral" => m.Contains("mistral-medium") || m.Contains("mistral-large"),
                "github" => m.StartsWith("openai/gpt-4.1") || m.StartsWith("openai/gpt-5"),
                _ => false,
            },
            _ => false,
        };
    }
}
