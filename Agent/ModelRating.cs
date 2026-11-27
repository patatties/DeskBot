namespace DeskBot.Agent;

/// <summary>
/// A rough 1–3 star rating of a model for the Model tab: Smart (how capable), Fast (how quick) and Price (how expensive;
/// 3 = most expensive). Estimated from the model family and size and, where known, its real price. Not a benchmark.
/// </summary>
public sealed record ModelRating(int Smart, int Fast, int Price)
{
    public static string Stars(int n) => new string('★', Math.Clamp(n, 1, 3)) + new string('☆', 3 - Math.Clamp(n, 1, 3));

    /// <summary>"Smart ★★★  Fast ★★☆  Price ★☆☆" for the dropdown.</summary>
    public string Text => $"Smart {Stars(Smart)}   Fast {Stars(Fast)}   Price {Stars(Price)}";

    /// <summary>
    /// Rates a model id.
    /// </summary>
    /// <param name="inputPricePerMillion">Price per million input tokens in USD when the provider says so (OpenRouter, Anthropic); 0 = free.</param>
    /// <param name="free">Runs locally or on a free tier: price is always one star.</param>
    /// <param name="parameterBillions">Model size when known (Ollama), e.g. 7 or 32.</param>
    public static ModelRating Estimate(string id, decimal? inputPricePerMillion = null, bool free = false, double? parameterBillions = null)
    {
        var words = id.ToLowerInvariant().Split(['-', '_', '/', '.', ':', ' '], StringSplitOptions.RemoveEmptyEntries);
        bool Has(params string[] w) => words.Any(x => w.Contains(x));
        bool Starts(params string[] w) => words.Any(x => w.Any(x.StartsWith));

        // Smart: big flagship families score 3, everyday families 2, small/fast families 1.
        int smart =
            Has("lite", "mini", "nano", "tiny", "small", "haiku", "ministral", "3b", "4b", "8b", "12b") ? 1
            : Has("opus", "fable", "pro", "large", "maverick", "ultra", "argon") || Starts("gpt") && Has("5", "5o") ? 3
            : 2;

        // Fast: the inverse, with reasoning/thinking models slower still.
        int fast =
            Has("lite", "mini", "nano", "tiny", "haiku", "flash", "scout", "instant", "turbo", "ministral") ? 3
            : Has("opus", "fable", "pro", "large", "ultra", "thinking", "reasoning") ? 1
            : 2;

        if (parameterBillions is { } b)
        {
            smart = b >= 30 ? 3 : b >= 10 ? 2 : 1;
            fast = b >= 30 ? 1 : b >= 10 ? 2 : 3;
        }

        int price = free ? 1
            : inputPricePerMillion is { } p ? (p <= 0 ? 1 : p < 1m ? 1 : p < 5m ? 2 : 3)
            : smart; // unknown price: bigger models cost more
        return new ModelRating(smart, fast, price);
    }
}
