namespace DeskBot.Agent;

/// <summary>
/// Pause / resume for a running task. The agent checks the gate before every action and before
/// every model call, so a pause takes effect at the next safe moment (an action in progress finishes).
/// </summary>
public sealed class PauseGate
{
    private readonly object _lock = new();
    private TaskCompletionSource? _paused;

    /// <summary>Raised with true when paused and false when resumed (may be raised on any thread).</summary>
    public event Action<bool>? Changed;

    public bool IsPaused
    {
        get { lock (_lock) return _paused is not null; }
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (_paused is not null) return;
            _paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Changed?.Invoke(true);
    }

    public void Resume()
    {
        TaskCompletionSource? waiting;
        lock (_lock)
        {
            waiting = _paused;
            _paused = null;
        }
        if (waiting is null) return;
        waiting.TrySetResult();
        Changed?.Invoke(false);
    }

    /// <summary>Waits while paused. Returns true when it actually had to wait.</summary>
    public async Task<bool> WaitIfPausedAsync(CancellationToken ct)
    {
        Task? wait;
        lock (_lock) wait = _paused?.Task;
        if (wait is null) return false;
        await wait.WaitAsync(ct);
        return true;
    }
}
