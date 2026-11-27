namespace DeskBot.Agent;

/// <summary>A known OpenAI-compatible service for the "Free tiers &amp; other APIs" provider.</summary>
public sealed record CompatPreset(string Id, string Name, string BaseUrl, string KeyUrl, string Hint);

/// <summary>
/// Services with a free tier that speak the OpenAI Chat Completions API. Free tiers change often, so DeskBot never
/// hard-codes a model: "Choose model…" asks the service itself. DeskBot needs a model that accepts images and tools.
/// </summary>
public static class CompatPresets
{
    public static readonly IReadOnlyList<CompatPreset> All =
    [
        new("gemini", "Google Gemini — free tier (AI Studio key)",
            "https://generativelanguage.googleapis.com/v1beta/openai", "https://aistudio.google.com/apikey",
            "Free tier with per-minute and per-day limits that Google changes now and then (see AI Studio). Flash models can see " +
            "images and use tools. Privacy: on the free tier Google may use what you send, including screenshots, to improve its " +
            "products. Don't use it on screens with private data."),
        new("groq", "Groq — free tier",
            "https://api.groq.com/openai/v1", "https://console.groq.com/keys",
            "Free tier with rate limits per minute and per day. Very fast, but only some models can see images and use tools: " +
            "pick one that can (check the model's page on groq.com)."),
        new("mistral", "Mistral — free / experiment plan",
            "https://api.mistral.ai/v1", "https://console.mistral.ai/api-keys",
            "Mistral's free plans have changed several times; the free 'Experiment' plan may require that your data is used for " +
            "training. Pick a model that can see images. Check your limits in the Mistral console."),
        new("github", "GitHub Models — free with a GitHub account",
            "https://models.github.ai/inference", "https://github.com/settings/personal-access-tokens",
            "Free for prototyping with low daily limits per model. Use a fine-grained token with the 'Models: read' permission. " +
            "Pick a model that accepts images."),
        new("other", "Other OpenAI-compatible service",
            "", "",
            "Any service with an OpenAI-compatible /chat/completions endpoint (for example LM Studio or vLLM on your own computer). " +
            "Enter its base URL, ending before /chat/completions, e.g. http://localhost:1234/v1. Leave the key empty if it needs none."),
    ];

    public static CompatPreset Get(string? id) =>
        All.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    /// <summary>The base URL in use: the one typed by the user, or else the preset's.</summary>
    public static string UrlFor(string presetId, string? typedUrl)
    {
        var url = (typedUrl ?? "").Trim().TrimEnd('/');
        return url.Length > 0 ? url : Get(presetId).BaseUrl;
    }

    /// <summary>Name of the secret that holds the API key for a preset.</summary>
    public static string KeyName(string presetId) => "compat_api_key_" + Get(presetId).Id;
}
