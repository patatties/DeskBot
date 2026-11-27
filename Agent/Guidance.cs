namespace DeskBot.Agent;

/// <summary>
/// A new direction from the user ("redirect"), given while the task is paused. The agent picks it up at the
/// next safe moment: before its next model call, or instead of its next action (which was planned before).
/// </summary>
public sealed class Guidance
{
    private readonly object _lock = new();
    private string? _pending;

    public void Set(string text)
    {
        lock (_lock) _pending = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    public bool TryTake(out string text)
    {
        lock (_lock)
        {
            text = _pending ?? "";
            _pending = null;
            return text.Length > 0;
        }
    }

    public void Clear()
    {
        lock (_lock) _pending = null;
    }

    /// <summary>How the direction is presented to the model.</summary>
    public static string Format(string direction) =>
        "NEW DIRECTION FROM THE USER. It overrides your earlier plan; follow it from now on:\n" +
        $"\"{direction}\"\n" +
        "First take a screenshot, because the user may have changed things on screen. " +
        "Briefly say how you will continue, then go on with the task in this direction.";
}
