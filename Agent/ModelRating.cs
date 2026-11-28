namespace DeskBot.Agent;

/// <summary>
/// A rough 1–3 star rating of a model for the AI model page, where MORE STARS IS ALWAYS BETTER: Smart (more capable),
/// Fast (quicker) and Price (cheaper: ★★★ = cheapest or free). Estimated from the model family and size and, where known,
/// its real price. Not a benchmark.
/// </summary>
public sealed record ModelRating(int Smart, int Fast, int Price, int ComputerUse = 2)
{
    public static string Stars(int n) => new string('★', Math.Clamp(n, 1, 3)) + new string('☆', 3 - Math.Clamp(n, 1, 3));

    public string SmartStars => Stars(Smart);
    public string FastStars => Stars(Fast);
    public string PriceStars => Stars(Price);

    /// <summary>"Smart ★★★  Fast ★★☆  Price ★☆☆".</summary>
    public string ComputerUseStars => Stars(ComputerUse);

    /// <summary>"Computer use ★★★  Smart ★★★  Fast ★★☆  Price ★☆☆".</summary>
    public string Text => $"Computer use {ComputerUseStars}   Smart {SmartStars}   Fast {FastStars}   Price {PriceStars}";

    /// <summary>Rates a model id.</summary>
    /// <param name="inputPricePerMillion">Price per million input tokens in USD when the provider says so (OpenRouter, Anthropic); 0 = free.</param>
    /// <param name="free">Runs locally or on a free tier: three price stars.</param>
    /// <param name="parameterBillions">Model size when known (Ollama), e.g. 7 or 32.</param>
    /// <param name="description">The provider's description of the model, when known (used for the Computer use stars).</param>
    public static ModelRating Estimate(string id, decimal? inputPricePerMillion = null, bool free = false, double? parameterBillions = null,
        string? description = null)
    {
        var words = id.ToLowerInvariant().Split(['-', '_', '/', '.', ':', ' '], StringSplitOptions.RemoveEmptyEntries);
        bool Has(params string[] w) => words.Any(x => w.Contains(x));
        bool Starts(params string[] w) => words.Any(x => w.Any(x.StartsWith));

        // Smart: big flagship families score 3, everyday families 2, small/fast families 1.
        int smart =
            Has("lite", "mini", "nano", "tiny", "small", "haiku", "ministral", "3b", "4b", "8b", "12b") ? 1
            : Has("opus", "fable", "pro", "large", "maverick", "ultra", "argon") || Starts("gpt") && Has("5", "5o") ? 3
            : 2;

        // Fast: small and "flash" families are quick; flagships and reasoning models are slower.
        int fast =
            Has("lite", "mini", "nano", "tiny", "haiku", "flash", "scout", "instant", "turbo", "ministral") ? 3
            : Has("opus", "fable", "pro", "large", "ultra", "thinking", "reasoning") ? 1
            : 2;

        if (parameterBillions is { } b)
        {
            smart = b >= 30 ? 3 : b >= 10 ? 2 : 1;
            fast = b >= 30 ? 1 : b >= 10 ? 2 : 3;
        }

        // Price: cheaper = more stars. Free and local = 3; under $1 per million input tokens = 3, under $5 = 2, more = 1.
        int price = free ? 3
            : inputPricePerMillion is { } p ? (p < 1m ? 3 : p < 5m ? 2 : 1)
            : 4 - smart; // unknown price: bigger models usually cost more
        return new ModelRating(smart, fast, price, RateComputerUse(id, words, smart, description));
    }

    /// <summary>
    /// How well a model is made for operating a computer (reading screenshots, clicking precisely):
    /// 3 = trained for it (Claude, models whose description mentions computer use, GUI, desktop or browser use, Qwen-VL,
    /// UI-TARS), 2 = sees images and uses tools, 1 = small or "lite" models.
    /// </summary>
    private static int RateComputerUse(string id, string[] words, int smart, string? description)
    {
        var m = id.ToLowerInvariant();
        if (m.Contains("claude") || m.Contains("computer-use") || m.Contains("ui-tars") || words.Contains("cua") ||
            m.Contains("qwen2.5vl") || m.Contains("qwen2.5-vl") || m.Contains("qwen3-vl") || m.Contains("qwen3.5-vl") ||
            (words.Contains("deepseek") && words.Contains("1017")))
            return 3;
        if (description is not null && System.Text.RegularExpressions.Regex.IsMatch(description,
                @"computer[- ]use|desktop interaction|\bGUI\b|browser use|screen understanding|operat(e|ing) (a |the )?computer",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return 3;
        return smart == 1 ? 1 : 2;
    }
}
