namespace DeskBot.Api;

/// <summary>What the local API and MCP server may see and do. Implemented by the main window.</summary>
public interface IDeskBotControl
{
    DeskBotStatus GetStatus();
    /// <summary>Starts a task. Returns null when started, otherwise why it could not start.</summary>
    Task<string?> StartTaskAsync(string task);
    /// <summary>Continues the last task with a new direction. Null when started, otherwise why not.</summary>
    Task<string?> ContinueAsync(string direction);
    /// <summary>Null when done, otherwise why not (e.g. no task running).</summary>
    Task<string?> PauseAsync();
    Task<string?> ResumeAsync();
    Task<string?> StopAsync();
    /// <summary>The most recent lines of the Activity list.</summary>
    IReadOnlyList<string> Activity(int lines);
    /// <summary>A message to DeskBot's chat (no computer actions). Its own conversation, separate from the Chat page.</summary>
    Task<string> ChatAsync(string message, bool reset, CancellationToken ct);
    /// <summary>Waits until no task runs (or the time is up) and returns the status then.</summary>
    Task<DeskBotStatus> WaitUntilIdleAsync(TimeSpan max, CancellationToken ct);
}

public sealed record DeskBotStatus(
    string Version,
    bool Running,
    bool Paused,
    string? Task,
    int Step,
    string? LastResult,
    bool? LastSucceeded,
    string Provider,
    string Model,
    decimal SpentTodayUsd,
    decimal SpentThisMonthUsd);
