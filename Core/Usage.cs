using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskBot.Core;

/// <summary>One model call: tokens and cost. Stored as one JSON line in .bot/usage/usage-yyyy-MM.jsonl.</summary>
public sealed record UsageRecord(
    DateTime Time,
    string Provider,
    string Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    decimal? CostUsd,
    bool Estimated,
    string Task);

/// <summary>
/// Keeps track of what DeskBot spends with API keys, so tasks can stop at a per-task,
/// per-day or per-month limit. Subscriptions (Codex, Claude Code) are not counted.
/// </summary>
public sealed class UsageTracker
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _dir;
    private readonly object _lock = new();

    public UsageTracker(BotHome home)
    {
        _dir = Path.Combine(home.Root, "usage");
        Directory.CreateDirectory(_dir);
    }

    private string FileFor(DateTime t) => Path.Combine(_dir, $"usage-{t:yyyy-MM}.jsonl");

    public void Record(UsageRecord record)
    {
        lock (_lock)
        {
            File.AppendAllText(FileFor(record.Time), JsonSerializer.Serialize(record, Json) + "\n", new UTF8Encoding(false));
        }
    }

    public decimal SpentToday() => Sum(DateTime.Now, r => r.Time.Date == DateTime.Today);
    public decimal SpentThisMonth() => Sum(DateTime.Now, _ => true);

    private decimal Sum(DateTime month, Func<UsageRecord, bool> filter)
    {
        var path = FileFor(month);
        if (!File.Exists(path)) return 0;
        decimal total = 0;
        lock (_lock)
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var r = JsonSerializer.Deserialize<UsageRecord>(line, Json);
                    if (r?.CostUsd is { } c && filter(r)) total += c;
                }
                catch (JsonException) { /* skip a damaged line */ }
            }
        }
        return total;
    }

    /// <summary>Null when within all limits, otherwise a message saying which limit was reached.</summary>
    public string? LimitReached(BotConfig config, decimal taskCost)
    {
        if (config.TaskBudgetUsd > 0 && taskCost >= config.TaskBudgetUsd)
            return $"the limit per task ({Money(config.TaskBudgetUsd)}) was reached";
        if (config.DailyBudgetUsd > 0 && SpentToday() >= config.DailyBudgetUsd)
            return $"the daily limit ({Money(config.DailyBudgetUsd)}) was reached";
        if (config.MonthlyBudgetUsd > 0 && SpentThisMonth() >= config.MonthlyBudgetUsd)
            return $"the monthly limit ({Money(config.MonthlyBudgetUsd)}) was reached";
        return null;
    }

    public static string Money(decimal usd) =>
        "$" + usd.ToString(usd < 1 ? "0.000" : "0.00", CultureInfo.InvariantCulture);
}

/// <summary>Anthropic list prices (USD per million tokens) to estimate the cost of a call.</summary>
public static class AnthropicPricing
{
    private static readonly Dictionary<string, (decimal Input, decimal Output)> Prices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-fable-5-2"] = (8m, 40m),
        ["claude-fable-5-1"] = (10m, 50m),
        ["claude-fable-5"] = (10m, 50m),
        ["claude-opus-5-5"] = (4m, 20m),
        ["claude-opus-5"] = (5m, 25m),
        ["claude-opus-4-8"] = (5m, 25m),
        ["claude-opus-4-7"] = (5m, 25m),
        ["claude-opus-4-6"] = (5m, 25m),
        ["claude-sonnet-5-5"] = (2m, 10m),
        ["claude-sonnet-5"] = (2m, 10m),
        ["claude-sonnet-4-6"] = (3m, 15m),
        ["claude-haiku-5-5"] = (0.10m, 0.50m),
        ["claude-haiku-4-5"] = (1m, 5m),
    };

    /// <summary>
    /// Estimated cost: uncached input at the list price, cache reads at 10% and cache writes at 125%
    /// of the input price. A Claude model that is not in the table (a dated or newer id) is priced like the most
    /// expensive model of its family, or of all, so the spending limits keep working. Null for non-Claude models.
    /// </summary>
    public static decimal? Estimate(string model, long input, long output, long cacheRead, long cacheWrite)
    {
        if (PriceFor(model) is not { } p) return null;
        const decimal perMillion = 1_000_000m;
        return (input * p.Input + cacheRead * p.Input * 0.1m + cacheWrite * p.Input * 1.25m + output * p.Output) / perMillion;
    }

    /// <summary>List price per million input tokens (USD), for the price stars on the AI model page.</summary>
    public static decimal? InputPrice(string model) => PriceFor(model)?.Input;

    private static (decimal Input, decimal Output)? PriceFor(string model)
    {
        if (Prices.TryGetValue(model, out var exact)) return exact;
        var m = model.ToLowerInvariant();
        if (!m.Contains("claude")) return null;
        // Longest table id that the model id starts with (e.g. "claude-opus-5-5-20261101" → "claude-opus-5-5").
        var prefix = Prices.Keys.Where(k => m.StartsWith(k, StringComparison.OrdinalIgnoreCase)).OrderByDescending(k => k.Length).FirstOrDefault();
        if (prefix is not null) return Prices[prefix];
        // Otherwise the most expensive of its family, or of all: better too high than no limit at all.
        var family = new[] { "fable", "opus", "sonnet", "haiku" }.FirstOrDefault(f => m.Contains(f));
        var candidates = family is null ? Prices : Prices.Where(kv => kv.Key.Contains(family));
        return candidates.Select(kv => kv.Value).DefaultIfEmpty(Prices.Values.MaxBy(v => v.Output)).MaxBy(v => v.Output);
    }
}
