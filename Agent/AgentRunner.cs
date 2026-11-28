using DeskBot.Agent.Mcp;
using DeskBot.Core;

namespace DeskBot.Agent;

public enum Approval { Allow, AllowAllThisRun, Deny, StopRun }

public enum ReplyKind
{
    /// <summary>The user typed an answer.</summary>
    Answered,
    /// <summary>The user did the step themselves (e.g. entered a password) while the agent waited.</summary>
    DidItThemselves,
    /// <summary>The dialog was closed without an answer.</summary>
    NoAnswer,
    /// <summary>The user stopped the task.</summary>
    StopRun,
}

public sealed record UserReply(ReplyKind Kind, string? Answer = null);

/// <summary>What the avatar shows: its expression follows what the agent is doing.</summary>
public enum AgentMood { Thinking, Working, Talking, Paused, Asking, Happy }

/// <summary>What the agent needs from the user interface.</summary>
public interface IAgentHost
{
    /// <summary>Ask the user to approve one action. <paramref name="targetInShot"/> is in screenshot pixels, if the action has one.</summary>
    Task<Approval> ApproveAsync(string description, byte[]? screenshotPng, (double X, double Y)? targetInShot);
    /// <summary>Show a question from the agent. The user can answer, or do the step themselves.</summary>
    Task<UserReply> AskUserAsync(string question);
    /// <summary>The agent waits because the user is using the computer.</summary>
    void SetPaused(bool paused);
    /// <summary>Glides the agent's own pointer to a screen position (real pixels) in 200 ms; completes on arrival.</summary>
    Task GlideAgentPointerAsync(int x, int y);
    /// <summary>While the agent itself clicks, the avatar lets clicks through (the agent can't see it).</summary>
    void SetAvatarClickThrough(bool clickThrough);
    /// <summary>The step limit was reached: true = continue with another <paramref name="more"/> steps.</summary>
    Task<bool> AskContinueAsync(int stepsDone, int more);
    /// <summary>Updates the avatar's expression and the small "current action" line of its speech bubble.</summary>
    void SetActivity(AgentMood mood, string text);
    /// <summary>The main line of the speech bubble: what the agent is working on and why. Stays until the next note.</summary>
    void SetNarration(string text);
    /// <summary>Number of steps taken so far in this task.</summary>
    void SetStep(int step);
}

/// <summary>
/// Runs one task with the provider chosen on the AI model page:
/// <list type="bullet">
/// <item>Anthropic API / OpenRouter API: DeskBot runs the loop itself (model → actions → results → model).</item>
/// <item>Codex / Claude Code: the official program runs the loop with the user's subscription, and calls
/// DeskBot's tools through the MCP bridge.</item>
/// </list>
/// In every case each action goes through the same <see cref="ToolDispatcher"/> safety checks.
/// </summary>
public sealed class AgentRunner
{
    private readonly BotHome _home;
    private readonly BotConfig _config;
    private readonly SecretStore _secrets;
    private readonly IAgentHost _host;

    private readonly UsageTracker _usage;
    private readonly PauseGate _pause;
    private readonly Guidance _guidance;

    // State of the last task, so the user can continue it with a new direction.
    private string? _task;
    private string? _lastResult;
    private RunLog? _log;
    private ToolDispatcher? _dispatcher;
    private IModelSession? _session; // API providers keep the whole conversation

    /// <summary>False when the last task failed, was stopped, declined, or hit a limit.</summary>
    public bool LastRunSucceeded { get; private set; }

    /// <summary>True when there is a task that can be continued with a new direction.</summary>
    public bool CanContinue => _task is not null;

    /// <summary>Screens the agent may use in this task (1 when "main screen only" is chosen).</summary>
    private int ScreenCount => _config.UseAllScreens ? ScreenCapture.Screens().Count : 1;

    public event Action<string>? Log;
    /// <summary>
    /// Cost of the running task so far (USD; estimated for Anthropic, exact for OpenRouter, 0 for Ollama).
    /// The flag is false when the cost of some steps is unknown (e.g. Open WebUI does not report it).
    /// </summary>
    public event Action<decimal, bool>? CostChanged;

    public AgentRunner(BotHome home, BotConfig config, SecretStore secrets, IAgentHost host, UsageTracker usage,
        PauseGate pause, Guidance guidance)
    {
        _home = home;
        _config = config;
        _secrets = secrets;
        _host = host;
        _usage = usage;
        _pause = pause;
        _guidance = guidance;
    }

    /// <summary>Runs one task. Returns the model's final summary. Throws OperationCanceledException when stopped.</summary>
    public Task<string> RunAsync(string task, CancellationToken ct)
    {
        var log = new RunLog(_home, task, _config.EffectiveSaveScreenshots);
        log.Line += line => Log?.Invoke(line);
        log.Line += Remember;
        lock (_recent) _recent.Clear();
        log.Write($"Task: {task}");
        log.Write($"Provider: {Providers.Label(_config.Provider)}, model: {Providers.ModelOf(_config)}, safety: {_config.SafetyMode}");
        _task = task;
        _log = log;
        _session = null;
        return GuardedAsync(log, () => RunCoreAsync(task, log, ct));
    }

    /// <summary>
    /// Continues the last task with a new direction from the user. API providers continue the same
    /// conversation (the model remembers what it did); Codex / Claude Code start again with the original
    /// task, the previous result and the new direction.
    /// </summary>
    public Task<string> ContinueAsync(string direction, CancellationToken ct)
    {
        if (_task is null || _log is null) return RunAsync(direction, ct);
        _guidance.Clear();

        if (_session is not null && _dispatcher is not null)
        {
            var log = _log;
            log.Write($"Continue with a new direction from you: {direction}");
            _dispatcher.ResetRunApprovals();
            _session.AddUserText("The previous attempt has ended" +
                                 (_lastResult is null ? "." : $" with this result: \"{_lastResult}\".") + "\n" + Guidance.Format(direction));
            return GuardedAsync(log, () => ApiLoopAsync(_session, _task, null, _dispatcher, log, ct));
        }

        var combined = $"{_task}\n\nAn earlier attempt at this task ended" +
                       (_lastResult is null ? "." : $" with this result: \"{_lastResult}\".") +
                       $"\n\nNew direction from the user: {direction}";
        return RunAsync(combined, ct);
    }

    /// <summary>Logs how a run ended and remembers its result for "continue".</summary>
    private async Task<string> GuardedAsync(RunLog log, Func<Task<string>> run)
    {
        LastRunSucceeded = false;
        try
        {
            var result = await run();
            _lastResult = result;
            return result;
        }
        catch (OperationCanceledException)
        {
            log.Write("Stopped by the user.");
            _lastResult = "stopped by the user";
            throw;
        }
        catch (Exception ex)
        {
            log.Write($"Error: {ex.Message}");
            _lastResult = $"error: {ex.Message}";
            throw;
        }
    }

    private async Task<string> RunCoreAsync(string task, RunLog log, CancellationToken ct)
    {
        var system = PromptBuilder.Build(_home, _config, out var warnings);
        foreach (var w in warnings) log.Write($"Warning: {w}");

        var executor = new ComputerExecutor(_config);
        var dispatcher = new ToolDispatcher(_config, _host, log, executor, new BotTools(_home),
                                            describeScreenshots: _config.Provider != Providers.Anthropic, _pause, _guidance);
        _dispatcher = dispatcher;
        var first = executor.TakeScreenshot();
        var taskMessage = PromptBuilder.TaskMessage(task, first, ScreenCount);

        try
        {
            if (Providers.IsSubscription(_config.Provider))
                return await CliRunAsync(system, taskMessage, dispatcher, log, ct);
            var session = CreateSession(_config.Provider, null, system);
            _session = session;
            await MeasureAimAsync(session, first, dispatcher, log, ct);
            return await ApiLoopAsync(session, task, taskMessage, dispatcher, log, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested &&
                                   FallbackFor(_config.Provider, Providers.ModelOf(_config)) is { } fallback)
        {
            // The main model failed (outage, rate limit, credit, missing key…): hand the task to the fallback.
            // Conversations can't move between providers, so the fallback starts fresh with a summary of the progress.
            var (provider, model) = fallback;
            log.Write($"{Providers.Label(_config.Provider)} failed: {ex.Message}");
            log.Write($"Switching to the fallback model: {Providers.Label(provider)}, {model}.");
            _host.SetNarration($"The main model failed, so the fallback model ({model}) takes over.");
            var session = CreateSession(provider, model, system);
            _session = session;
            dispatcher.DescribeScreenshots = provider != Providers.Anthropic;
            var shot = executor.TakeScreenshot();
            await MeasureAimAsync(session, shot, dispatcher, log, ct);
            var handoff = $"{task}\n\nNote: you are taking over this task from another AI model, which stopped with an error " +
                          $"({ex.Message}).{ProgressNote()}\nTake a fresh look at the screen, check what is already done, " +
                          "and continue from there. Do not redo finished steps.";
            return await ApiLoopAsync(session, task, PromptBuilder.TaskMessage(handoff, shot, ScreenCount), dispatcher, log, ct);
        }
    }

    /// <summary>The fallback provider and model, or null when none is set or it is the same as the main model.</summary>
    private (string Provider, string Model)? FallbackFor(string provider, string model)
    {
        var fp = _config.FallbackProvider;
        if (string.IsNullOrWhiteSpace(fp) || Providers.IsSubscription(fp)) return null;
        var fm = string.IsNullOrWhiteSpace(_config.FallbackModel) ? SavedModel(fp) : _config.FallbackModel.Trim();
        if (string.IsNullOrWhiteSpace(fm)) return null;
        if (fp == provider && fm.Equals(model, StringComparison.OrdinalIgnoreCase)) return null;
        return (fp, fm);
    }

    private string SavedModel(string provider) => SessionFactory.SavedModel(_config, provider);

    /// <summary>A task conversation (with the computer actions) with an API provider.</summary>
    /// <param name="model">The model to use; null = the one saved for that provider.</param>
    /// <summary>
    /// Once per model (not Claude): measure whether it points systematically beside targets, and let the dispatcher
    /// correct its coordinates. The result is remembered, so later tasks with the same model don't measure again.
    /// </summary>
    private async Task MeasureAimAsync(IModelSession session, Shot shot, ToolDispatcher dispatcher, RunLog log, CancellationToken ct)
    {
        dispatcher.Aim = null;
        if (!_config.CalibrateModels || session is not ChatCompletionsSession chat) return;
        var key = Calibration.Key(chat.Endpoint.Name, chat.Model);
        var fit = Calibration.Load(_home, key);
        if (fit is null)
        {
            log.Write($"Measuring how precisely {chat.Model} points (once per model)…");
            _host.SetActivity(AgentMood.Thinking, "measuring how precisely this model points (once)…");
            fit = await Calibration.MeasureAsync(chat.Endpoint, chat.Model, shot.Width, shot.Height, ct);
            if (fit is null)
            {
                log.Write("The model gave no usable answer to the aiming test; its coordinates are used as they are.");
                return; // not saved: tried again next task
            }
            Calibration.Save(_home, key, fit);
        }
        dispatcher.Aim = fit;
        log.Write(fit.Applied
            ? $"Aim correction for {chat.Model} is on ({fit.Note})."
            : $"{chat.Model} points accurately enough; no aim correction needed ({fit.Note}).");
    }

    private IModelSession CreateSession(string provider, string? model, string system)
    {
        var session = SessionFactory.Create(_config, _secrets, provider, model, system,
            // Claude's computer tool assumes full-screen screenshots, so window_screenshot is only for other providers.
            BotTools.Definitions(_config.AllowLearning, ScreenCount, windowScreenshot: provider != Providers.Anthropic),
            computer: true);
        if (session is ChatCompletionsSession chat)
        {
            // "Thorough" lets reasoning models think harder before acting; "quick" keeps them short.
            chat.ReasoningEffort = _config.Thoroughness switch { "thorough" => "high", "quick" => "low", _ => null };
            // Free tiers often say "too many requests": show the user that DeskBot is waiting, not stuck.
            chat.OnWait = message =>
            {
                _log?.Write(message);
                _host.SetActivity(AgentMood.Paused, message);
            };
        }
        return session;
    }

    // The most recent actions and progress notes of this task, for handing it over (fallback model, after an update).
    private readonly Queue<string> _recent = new();

    private void Remember(string line)
    {
        var text = line.Length > 10 ? line[10..] : line; // strip "HH:mm:ss  "
        if (!text.StartsWith("> ", StringComparison.Ordinal) && !text.StartsWith("Model", StringComparison.Ordinal)) return;
        lock (_recent)
        {
            _recent.Enqueue(text.Length > 300 ? text[..300] + "…" : text);
            while (_recent.Count > 25) _recent.Dequeue();
        }
    }

    private string ProgressNote()
    {
        lock (_recent)
        {
            return _recent.Count == 0 ? "" : "\nWhat was done so far (most recent last):\n- " + string.Join("\n- ", _recent);
        }
    }

    /// <summary>
    /// The text to start this task again after DeskBot restarted (e.g. for an update): the task plus what was
    /// already done. Null when there is no task.
    /// </summary>
    public string? ResumeText() => _task is null ? null
        : $"{_task}\n\nThis task was interrupted because DeskBot was updated and restarted.{ProgressNote()}\n" +
          "Take a fresh look at the screen, check what is already done, and continue where you left off. Do not redo finished steps.";

    /// <summary>DeskBot's own agent loop for API providers.</summary>
    /// <param name="taskMessage">The first message; null when continuing an existing conversation.</param>
    private async Task<string> ApiLoopAsync(IModelSession session, string task, string? taskMessage, ToolDispatcher dispatcher, RunLog log, CancellationToken ct)
    {
        if (taskMessage is not null) session.AddUserText(taskMessage);
        long totalIn = 0, totalOut = 0;
        decimal taskCost = 0;
        var costKnown = true;

        // No fixed turn limit here: the step limit (with "continue?") is enforced per action in the ToolDispatcher.
        for (var step = 1; ; step++)
        {
            ct.ThrowIfCancellationRequested();

            // Spending limits are checked before every model call.
            if (_usage.LimitReached(_config, taskCost) is { } reached)
            {
                var msg = $"Stopped: {reached} (Settings page). Spent on this task: {UsageTracker.Money(taskCost)}.";
                log.Write(msg);
                return msg;
            }

            _host.SetActivity(AgentMood.Thinking, step == 1 ? "reading the task and the screen…" : "deciding the next step…");
            await dispatcher.WaitIfPausedAsync(ct); // no model calls (or costs) while paused
            if (_guidance.TryTake(out var direction))
            {
                log.Write($"New direction from you: {direction}");
                _host.SetNarration($"New direction: {direction}");
                session.AddUserText(Guidance.Format(direction));
            }
            var turn = await session.SendAsync(ct);
            // Prefer the model's own progress note; otherwise its text (other providers write the narration as text).
            var note = !string.IsNullOrWhiteSpace(turn.Narration) ? turn.Narration : turn.Text;
            if (!string.IsNullOrWhiteSpace(note)) _host.SetNarration(note);
            if (!string.IsNullOrWhiteSpace(turn.Narration)) log.Write($"Model (progress): {turn.Narration}");
            totalIn += turn.InputTokens;
            totalOut += turn.OutputTokens;

            var estimated = turn.ReportedCostUsd is null;
            var cost = turn.ReportedCostUsd ?? AnthropicPricing.Estimate(turn.ServedBy, turn.InputTokens, turn.OutputTokens,
                                                                         turn.CacheReadTokens, turn.CacheWriteTokens);
            if (cost is null) costKnown = false;
            taskCost += cost ?? 0;
            _usage.Record(new UsageRecord(DateTime.Now, _config.Provider, turn.ServedBy, turn.InputTokens, turn.OutputTokens,
                turn.CacheReadTokens, turn.CacheWriteTokens, cost, estimated, task.Length > 80 ? task[..80] : task));
            CostChanged?.Invoke(taskCost, costKnown);

            var costText = cost is null ? "cost unknown" : $"{(estimated ? "~" : "")}{UsageTracker.Money(cost.Value)}";
            log.Write($"[step {step}] {turn.ServedBy}: {turn.InputTokens:N0} in ({turn.CacheReadTokens:N0} cached) / " +
                      $"{turn.OutputTokens:N0} out tokens, {costText} (task {UsageTracker.Money(taskCost)})");
            if (!string.IsNullOrWhiteSpace(turn.Text)) log.Write($"Model: {turn.Text}");

            if (turn.StopReason == "refusal")
            {
                var msg = $"The model declined this task ({turn.RefusalInfo ?? "no details"}).";
                log.Write(msg);
                return msg;
            }

            if (turn.Calls.Count == 0)
            {
                if (turn.StopReason == "pause_turn") continue;
                if (turn.StopReason == "max_tokens") log.Write("Warning: the response was cut off (max_tokens).");
                log.Write($"Finished after {dispatcher.Steps} steps ({step} model turns). Total tokens: {totalIn:N0} in / {totalOut:N0} out. " +
                          $"Cost: {UsageTracker.Money(taskCost)}{(costKnown ? "" : " (some steps unknown)")}.");
                LastRunSucceeded = true;
                return string.IsNullOrWhiteSpace(turn.Text) ? "Finished." : turn.Text;
            }

            session.AddToolResults(await ExecuteBatchAsync(turn.Calls, dispatcher, ct));
        }
    }

    /// <summary>Runs the calls of one model turn in order; after a failure the rest is answered without running.</summary>
    private static async Task<List<ToolOutcome>> ExecuteBatchAsync(IReadOnlyList<ToolCall> calls, ToolDispatcher dispatcher, CancellationToken ct)
    {
        var outcomes = new List<ToolOutcome>();
        var failed = false;
        foreach (var call in calls)
        {
            if (failed)
            {
                outcomes.Add(new ToolOutcome(call.Id, call.IsComputer, "Not executed: an earlier action in this turn failed.", null, true));
                continue;
            }
            var outcome = await dispatcher.ExecuteAsync(call, ct);
            failed = outcome.IsError;
            outcomes.Add(outcome);
        }

        // If the batch did not end with an image, attach a fresh screenshot to the last
        // computer result so the model sees the outcome without spending a turn on it.
        var last = outcomes.Count - 1;
        if (last >= 0 && outcomes[last].IsComputer && outcomes[last].Png is null)
            outcomes[last] = dispatcher.AttachScreenshot(outcomes[last]);
        return outcomes;
    }

    /// <summary>Codex / Claude Code: the official program runs the loop and calls DeskBot's tools over MCP.</summary>
    private async Task<string> CliRunAsync(string system, string taskMessage, ToolDispatcher dispatcher, RunLog log, CancellationToken ct)
    {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var pipe = new ToolPipeServer(GenericTools.All(_config.AllowLearning, ScreenCount), dispatcher, runCts.Token, runCts.Cancel);
        pipe.Start();

        void Say(string text) => _host.SetNarration(text);
        _host.SetActivity(AgentMood.Thinking, "reading the task and the screen…");
        try
        {
            var result = _config.Provider == Providers.Codex
                ? await CodexRunner.RunAsync(_home, _config, system, taskMessage, pipe, log, Say, runCts.Token)
                : await ClaudeCodeRunner.RunAsync(_home, _config, system, taskMessage, pipe, log, Say, runCts.Token);
            LastRunSucceeded = true;
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // "Stop task" chosen in an approval dialog.
            throw new OperationCanceledException(ct);
        }
    }
}
