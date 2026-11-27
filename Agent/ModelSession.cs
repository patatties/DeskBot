using System.Text.Json;

namespace DeskBot.Agent;

/// <summary>One tool call requested by the model.</summary>
public sealed record ToolCall(string Id, string Name, bool IsComputer, IReadOnlyDictionary<string, JsonElement> Input);

/// <summary>The result DeskBot sends back for one tool call. Png is set for screenshots/zoom.</summary>
public sealed record ToolOutcome(string Id, bool IsComputer, string? Text, byte[]? Png, bool IsError);

/// <summary>What the model returned in one turn.</summary>
public sealed record ModelTurn(
    string Text,
    IReadOnlyList<ToolCall> Calls,
    string StopReason,
    string? RefusalInfo,
    string ServedBy,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens = 0,
    /// <summary>Exact cost reported by the provider (OpenRouter), if any.</summary>
    decimal? ReportedCostUsd = null,
    /// <summary>Short progress notes from the model's thinking ("what I'm doing and why"), if the provider gives them.</summary>
    string? Narration = null);

/// <summary>A custom (DeskBot-defined) tool offered to the model next to the computer tools.</summary>
public sealed record CustomTool(string Name, string Description, IReadOnlyDictionary<string, JsonElement> Properties, IReadOnlyList<string> Required);

/// <summary>A conversation with a model provider. The agent loop only talks to this interface.</summary>
public interface IModelSession
{
    void AddUserText(string text);
    Task<ModelTurn> SendAsync(CancellationToken ct);
    void AddToolResults(IReadOnlyList<ToolOutcome> outcomes);
}

/// <summary>Names of the 17 members of the computer toolset.</summary>
public static class ComputerMembers
{
    public static readonly HashSet<string> All = new(StringComparer.Ordinal)
    {
        "screenshot", "zoom", "left_click", "right_click", "middle_click", "double_click", "triple_click",
        "left_click_drag", "mouse_move", "left_mouse_down", "left_mouse_up", "cursor_position",
        "scroll", "type", "key", "hold_key", "wait",
    };

    /// <summary>Members that only look and never change anything on screen.</summary>
    public static readonly HashSet<string> ReadOnly = new(StringComparer.Ordinal)
    {
        "screenshot", "zoom", "cursor_position", "wait",
    };

    public static readonly HashSet<string> Keyboard = new(StringComparer.Ordinal)
    {
        "type", "key", "hold_key",
    };
}
