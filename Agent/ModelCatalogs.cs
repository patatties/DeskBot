using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace DeskBot.Agent;

/// <summary>One entry in a "Load models" list: the id to save, and a line describing it.</summary>
public sealed record ModelChoice(string Id, string Label);

/// <summary>Lists the models a provider offers, for the "Load models" buttons on the Model tab.</summary>
internal static class ModelCatalogs
{
    private const string OpenRouterModelsUrl = "https://openrouter.ai/api/v1/models?input_modalities=image&supported_parameters=tools";

    private static HttpClient Http => ChatCompletionsSession.Http;

    /// <summary>OpenRouter models that accept images and tools (needed for desktop control), with prices per million tokens.</summary>
    public static async Task<List<ModelChoice>> OpenRouterAsync(CancellationToken ct)
    {
        using var response = await Http.GetAsync(OpenRouterModelsUrl, ct);
        response.EnsureSuccessStatusCode();
        var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        var list = new List<ModelChoice>();
        foreach (var m in root?["data"]?.AsArray() ?? [])
        {
            var id = m?["id"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id)) continue;
            list.Add(new(id, $"{id}  —  {Price(m?["pricing"]?["prompt"])} in / {Price(m?["pricing"]?["completion"])} out per M tokens"));
        }
        return list.OrderBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToList();

        static string Price(JsonNode? perToken)
        {
            var s = perToken?.GetValue<string>();
            if (s is null || !decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) || p < 0) return "?";
            return p == 0 ? "free" : "$" + (p * 1_000_000m).ToString("0.##", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Models installed in Ollama. Each one is checked for "vision" and "tools" (both are needed to
    /// control the desktop); suitable models come first.
    /// </summary>
    public static async Task<List<ModelChoice>> OllamaAsync(string baseUrl, CancellationToken ct)
    {
        var root = baseUrl.TrimEnd('/');
        JsonNode? tags;
        try
        {
            using var response = await Http.GetAsync(root + "/api/tags", ct);
            response.EnsureSuccessStatusCode();
            tags = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"Can't reach Ollama at {root} ({ex.Message}). Is Ollama running?");
        }

        var list = new List<(ModelChoice Choice, bool Suitable)>();
        foreach (var m in tags?["models"]?.AsArray() ?? [])
        {
            var name = m?["name"]?.GetValue<string>();
            if (string.IsNullOrEmpty(name)) continue;
            var size = m?["details"]?["parameter_size"]?.GetValue<string>();
            var caps = await CapabilitiesAsync(root, name, ct);
            var hasVision = caps?.Contains("vision") ?? false;
            var hasTools = caps?.Contains("tools") ?? false;
            var note = caps is null ? "capabilities unknown"
                : hasVision && hasTools ? "vision + tools ✓"
                : "missing " + string.Join(" and ", new[] { hasVision ? null : "vision", hasTools ? null : "tools" }.OfType<string>()) + " — won't work";
            list.Add((new(name, $"{name}{(size is null ? "" : $"  ({size})")}  —  {note}"), hasVision && hasTools));
        }
        return list.OrderByDescending(x => x.Suitable)
                   .ThenBy(x => x.Choice.Id, StringComparer.OrdinalIgnoreCase)
                   .Select(x => x.Choice).ToList();
    }

    /// <summary>Ollama 0.6+ reports what a model can do ("completion", "vision", "tools"…); null for older versions.</summary>
    private static async Task<HashSet<string>?> CapabilitiesAsync(string root, string model, CancellationToken ct)
    {
        try
        {
            var body = new JsonObject { ["model"] = model }.ToJsonString();
            using var response = await Http.PostAsync(root + "/api/show", new StringContent(body, Encoding.UTF8, "application/json"), ct);
            if (!response.IsSuccessStatusCode) return null;
            var caps = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["capabilities"] as JsonArray;
            return caps is null ? null : caps.Select(c => c?.GetValue<string>() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Models available in Open WebUI to the owner of the API key.</summary>
    public static async Task<List<ModelChoice>> OpenWebUiAsync(string baseUrl, string apiKey, CancellationToken ct)
    {
        var root = baseUrl.TrimEnd('/');
        using var request = new HttpRequestMessage(HttpMethod.Get, root + "/api/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        HttpResponseMessage response;
        try { response = await Http.SendAsync(request, ct); }
        catch (HttpRequestException ex) { throw new InvalidOperationException($"Can't reach Open WebUI at {root} ({ex.Message})."); }

        using (response)
        {
            if ((int)response.StatusCode == 401) throw new InvalidOperationException("Open WebUI refused the API key (401).");
            response.EnsureSuccessStatusCode();
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            var list = new List<ModelChoice>();
            foreach (var m in json?["data"]?.AsArray() ?? [])
            {
                var id = m?["id"]?.GetValue<string>();
                if (string.IsNullOrEmpty(id)) continue;
                var name = m?["name"]?.GetValue<string>();
                var owner = m?["owned_by"]?.GetValue<string>();
                var label = id + (name is not null && name != id ? $"  ({name})" : "") + (owner is null ? "" : $"  —  via {owner}");
                list.Add(new(id, label));
            }
            return list.OrderBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
