using DeskBot.Core;

namespace DeskBot.Agent;

/// <summary>
/// Runs one tool call with all safety checks: blocked programs, approval dialogs (per the
/// safety mode), the actual mouse/keyboard action, ask_user and saving memory/skills.
/// Shared by every provider, so the rules are the same for Anthropic, OpenRouter, Codex and Claude Code.
/// </summary>
internal sealed class ToolDispatcher
{
    private readonly BotConfig _config;
    private readonly IAgentHost _host;
    private readonly RunLog _log;
    private readonly BotTools _tools;
    /// <summary>Add the pixel size as text to screenshot results (for non-Claude models; changes when a fallback takes over).</summary>
    public bool DescribeScreenshots { get; set; }

    /// <summary>When set, only these tools may run (the chat); everything else is refused.</summary>
    public IReadOnlySet<string>? AllowedTools { get; init; }
    private readonly PauseGate _pause;
    private readonly Guidance _guidance;
    private DateTime _resumedAtUtc = DateTime.MinValue;

    public ComputerExecutor Executor { get; }
    /// <summary>
    /// No approval per action: read from the settings at every action, so switching "Run autonomously" off during a task
    /// brings the approvals back at once. "Allow all for this task" in an approval dialog only lasts for this run.
    /// </summary>
    public bool AllowAll => _allowAllThisRun || _config.SafetyMode == SafetyMode.Autonomous;
    private bool _allowAllThisRun;

    /// <summary>A new direction starts a new run: "Allow all for this task" from before no longer counts.</summary>
    public void ResetRunApprovals() => _allowAllThisRun = false;

    /// <param name="describeScreenshots">Add the pixel size as text to screenshot results (helps non-Claude models).</param>
    public ToolDispatcher(BotConfig config, IAgentHost host, RunLog log, ComputerExecutor executor, BotTools tools,
        bool describeScreenshots, PauseGate pause, Guidance guidance)
    {
        _guidance = guidance;
        _config = config;
        _host = host;
        _log = log;
        Executor = executor;
        _tools = tools;
        DescribeScreenshots = describeScreenshots;
        _pause = pause;

    }

    /// <summary>
    /// Waits while the user has paused the task. Afterwards the agent must look at the screen again
    /// before acting, because the user may have changed things during the pause.
    /// </summary>
    public async Task WaitIfPausedAsync(CancellationToken ct)
    {
        if (!_pause.IsPaused) return;
        _log.Write("Paused by the user.");
        if (await _pause.WaitIfPausedAsync(ct))
        {
            _resumedAtUtc = DateTime.UtcNow;
            _log.Write("Resumed by the user.");
        }
    }

    /// <summary>
    /// Executes the call. Failures come back as an outcome with IsError = true.
    /// Throws OperationCanceledException when the user stops the task.
    /// </summary>
    public async Task<ToolOutcome> ExecuteAsync(ToolCall call, CancellationToken ct)
    {
        var outcome = await ExecuteCoreAsync(call, ct);
        // Between actions the model is working out what to do next.
        _host.SetActivity(AgentMood.Thinking, outcome.IsError ? "that didn't work; looking for another way…" : "deciding the next step…");
        return outcome;
    }

    private async Task<ToolOutcome> ExecuteCoreAsync(ToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await WaitIfPausedAsync(ct);

        // A new direction from the user replaces this action, which was planned before it.
        // (This also reaches Codex / Claude Code, which only talk to DeskBot through tool calls.)
        if (_guidance.TryTake(out var direction))
        {
            _log.Write($"New direction from you: {direction}");
            _host.SetNarration($"New direction: {direction}");
            return new ToolOutcome(call.Id, call.IsComputer,
                "Not executed: the user paused the task and gave a new direction.\n" + Guidance.Format(direction), null, true);
        }

        if (AllowedTools is not null && !AllowedTools.Contains(call.Name))
            return new ToolOutcome(call.Id, call.IsComputer,
                $"Error: '{call.Name}' is not available here. In the chat you can't see or control the computer; " +
                "only your notes and past runs.", null, true);

        await CheckStepLimitAsync();
        try
        {
            if (call.IsComputer) return await ExecuteComputerAsync(WithAimCorrection(call), ct);

            if (call.Name == BotTools.ClickElement) return await ClickElementAsync(call, ct);

            if (BotTools.ChatToolNames.Contains(call.Name) && call.Name is not (BotTools.SaveMemory or BotTools.SaveSkill))
            {
                var result = _tools.Manage(call);
                _log.Write($"> {call.Name}: {(result.Length > 120 ? result[..120] + "…" : result).ReplaceLineEndings(" ")}");
                return new ToolOutcome(call.Id, false, result, null, false);
            }

            if (call.Name == BotTools.AskUser)
            {
                var question = call.Input.TryGetValue("question", out var q) ? q.GetString() ?? "" : "";
                _log.Write($"Question to user: {question}");
                _host.SetActivity(AgentMood.Asking, "I have a question for you…");
                var reply = await _host.AskUserAsync(question);
                if (reply.Kind != ReplyKind.DidItThemselves) IgnoreDialogInput();
                switch (reply.Kind)
                {
                    case ReplyKind.StopRun:
                        throw new OperationCanceledException();
                    case ReplyKind.DidItThemselves:
                        _log.Write("The user did this step themselves (the agent did not watch).");
                        return new ToolOutcome(call.Id, false,
                            "The user did this step themselves (for example entered a password). " +
                            "Take a screenshot to see the current state, then continue the task.", null, false);
                    case ReplyKind.Answered:
                        var answer = reply.Answer ?? "";
                        _log.Write($"User answer: {(Redactor.LooksLikeSecret(answer) ? Redactor.Mask : answer)}");
                        return new ToolOutcome(call.Id, false, $"User answered: {answer}", null, false);
                    default:
                        _log.Write("User answer: (no answer)");
                        return new ToolOutcome(call.Id, false,
                            "The user closed the dialog without answering. Treat this as 'no'.", null, false);
                }
            }

            if (call.Name == BotTools.OpenBrowser)
            {
                var url = call.Input.TryGetValue("url", out var u) ? u.GetString() ?? "" : "";
                var what = $"Open {url} in a {(_config.BrowserPrivateMode ? "private (incognito) " : "")}browser window";
                _host.SetActivity(AgentMood.Working, what);
                if (!AllowAll && _config.SafetyMode == SafetyMode.ConfirmEach)
                {
                    var answer = await _host.ApproveAsync(what, Executor.LastShot?.Png, null);
                    IgnoreDialogInput();
                    if (answer == Approval.StopRun) throw new OperationCanceledException();
                    if (answer == Approval.Deny)
                        return new ToolOutcome(call.Id, false, "The user declined opening this page.", null, true);
                    if (answer == Approval.AllowAllThisRun) _allowAllThisRun = true;
                }
                _log.Write($"> {what}");
                if (!_config.BrowserPrivateMode)
                {
                    var opened = BrowserLauncher.Open(url, privateMode: false);
                    await Task.Delay(2500, ct); // let the window appear and the page start loading
                    return AttachScreenshot(new ToolOutcome(call.Id, false, opened, null, false));
                }

                // Private mode: remember which browser windows existed, open privately, then register the new window.
                var before = PrivateBrowserGuard.BrowserWindows();
                var openedPrivate = BrowserLauncher.Open(url, privateMode: true);
                var verified = await _browserGuard.RegisterOpenedAsync(before, ct);
                await Task.Delay(1000, ct);
                _log.Write(verified ? "Private browser window verified." : "Warning: could not verify the private browser window.");
                return AttachScreenshot(new ToolOutcome(call.Id, false,
                    verified
                        ? openedPrivate + " DeskBot verified this private window; stay in it."
                        : openedPrivate + " DeskBot could not verify a private window, so browser input will be refused until one is verified. " +
                          "Try open_browser again, or ask the user.",
                    null, !verified));
            }

            if (call.Name == BotTools.SwitchScreen)
            {
                var number = call.Input.TryGetValue("screen", out var n) && n.TryGetInt32(out var v) ? v : 0;
                _host.SetActivity(AgentMood.Working, $"Looking at screen {number}…");
                var shot = Executor.SwitchScreen(number);
                _log.Write($"> Switched to screen {number} ({shot.ScreenBounds.Width}x{shot.ScreenBounds.Height})");
                _log.SaveScreenshot(shot.Png);
                return new ToolOutcome(call.Id, false,
                    $"Now on screen {number}. This screenshot is {shot.Width}x{shot.Height} pixels; " +
                    WithMarks("all coordinates now refer to this screen."), shot.Png, false);
            }

            if (call.Name == BotTools.ReadWindow)
                return new ToolOutcome(call.Id, false, await ReadWindowAsync(call, ct), null, false);

            if (call.Name == BotTools.WindowScreenshot)
            {
                _host.SetActivity(AgentMood.Working, "looking at the window");
                var window = Native.GetForegroundWindow();
                CheckMayRead(window);
                var shot = await Task.Run(() => Executor.TakeWindowScreenshot(window), ct);
                _log.Write($"> Window screenshot: {Native.WindowTitle(window)} ({shot.ScreenBounds.Width}x{shot.ScreenBounds.Height})");
                _log.SaveScreenshot(shot.Png);
                return new ToolOutcome(call.Id, false, WithMarks(shot.IsWindow
                    ? $"Screenshot of the window only, {shot.Width}x{shot.Height} pixels. Coordinates refer to this image until the next screenshot."
                    : $"No usable window in front, so this is the whole screen, {shot.Width}x{shot.Height} pixels."), shot.Png, false);
            }

            if (call.Name is BotTools.SaveMemory or BotTools.SaveSkill)
            {
                if (!_config.AllowLearning) throw new InvalidOperationException("Learning is turned off in Settings.");
                var result = _tools.Save(call);
                _log.Write($"Learned: {result}");
                _host.SetActivity(AgentMood.Happy, "Noted for next time!");
                return new ToolOutcome(call.Id, false, result, null, false);
            }

            throw new InvalidOperationException($"Unknown tool '{call.Name}'.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Write($"Action failed: {ex.Message}");
            return new ToolOutcome(call.Id, call.IsComputer, $"Error: {ex.Message}", null, true);
        }
    }

    /// <summary>
    /// click_element: clicks the exact centre of a numbered element of the last screenshot, after checking that it is
    /// still there. It then runs like a normal click (blocked programs, approvals, pointer, close-ups all apply).
    /// </summary>
    private async Task<ToolOutcome> ClickElementAsync(ToolCall call, CancellationToken ct)
    {
        var id = call.Input.TryGetValue("id", out var v) && v.TryGetInt32(out var n) ? n : 0;
        var action = call.Input.TryGetValue("action", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.String
            ? a.GetString() : "left_click";
        var name = action switch
        {
            "right_click" => "right_click",
            "double_click" => "double_click",
            "hover" => "mouse_move",
            _ => "left_click",
        };
        ToolOutcome Fail(string text) => new(call.Id, false, text, null, true);

        if (Executor.LastMarks.FirstOrDefault(m => m.Id == id) is not { } mark)
            return Fail($"There is no element [{id}] on the last screenshot. Take a new screenshot and use its numbers.");
        if (Executor.LastShot is not { } shot || shot.FromScreen(mark.Center.X, mark.Center.Y) is not { } p)
            return Fail($"Element [{id}] is not on the current screenshot. Take a new screenshot.");
        if (!await Task.Run(() => ElementMap.StillThere(mark), ct))
            return Fail($"Element [{id}] ({mark.Describe()}) is no longer where it was: the screen changed. Take a new screenshot.");

        var input = new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["coordinate"] = System.Text.Json.JsonSerializer.SerializeToElement(new[] { p.X, p.Y }),
            ["target"] = System.Text.Json.JsonSerializer.SerializeToElement($"[{id}] {mark.Describe()}"),
            ["_exact"] = System.Text.Json.JsonSerializer.SerializeToElement(true),
        };
        var outcome = await ExecuteComputerAsync(new ToolCall(call.Id, name, true, input), ct);
        // click_element is DeskBot's own tool, not part of Claude's computer toolset.
        return outcome with
        {
            IsComputer = false,
            Text = outcome.IsError ? outcome.Text : $"{(name == "mouse_move" ? "Hovering over" : "Clicked")} [{id}] {mark.Describe()}. {outcome.Text}",
        };
    }

    /// <summary>
    /// Before a coordinate click with a "target": if what is under the point is not the target, but a numbered element
    /// clearly is, the click is refused (nothing happens) and the model is told which number to use. Clicks without a
    /// better candidate go ahead, so this never blocks clicks it can't judge.
    /// </summary>
    private string? CheckClickTarget(ToolCall call)
    {
        if (!_config.VerifyClickTargets || call.Name is not ("left_click" or "right_click" or "double_click")) return null;
        if (call.Input.ContainsKey("_exact")) return null;
        var target = call.Input.TryGetValue("target", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString() ?? "" : "";
        if (target.Trim().Length == 0 || Executor.LastShot is not { } shot || ComputerExecutor.Target(call) is not { } c) return null;

        var candidates = Executor.LastMarks
            .Select(m => (Mark: m, Score: ElementMap.Match(target, m.Name)))
            .Where(x => x.Score >= 0.5).OrderByDescending(x => x.Score).Take(3).ToList();
        if (candidates.Count == 0) return null; // nothing better to offer: let the click happen

        var (sx, sy) = shot.ToScreen(c.X, c.Y);
        if (candidates.Any(x => x.Mark.ScreenRect.Contains(sx, sy))) return null; // on a matching element
        var hit = ElementMap.ClickableAt(sx, sy);
        if (hit is { } h && ElementMap.Match(target, h.Name) >= 0.5) return null; // what is there matches

        var there = hit is { } hh ? (hh.Name.Length > 0 ? $"{hh.Role} \"{hh.Name}\"" : $"a {hh.Role}") : "nothing clickable";
        var suggestions = string.Join(" or ", candidates.Select(x => $"[{x.Mark.Id}] {x.Mark.Describe()}"));
        _log.Write($"Click refused: at ({c.X:0},{c.Y:0}) is {there}, not \"{target}\"; suggested {suggestions}");
        return $"Not clicked: at ({c.X:0},{c.Y:0}) there is {there}, not \"{target}\". Your target looks like {suggestions}. " +
               "Use click_element with that number (it is exact), or correct your coordinates.";
    }

    private async Task<ToolOutcome> ExecuteComputerAsync(ToolCall call, CancellationToken ct)
    {
        var description = ComputerExecutor.Describe(call);
        var changesScreen = !ComputerMembers.ReadOnly.Contains(call.Name);

        // A coordinate click that would hit something other than what the model says it wants: refuse it.
        if (await Task.Run(() => CheckClickTarget(call), ct) is { } refusal)
            return new ToolOutcome(call.Id, true, refusal, null, true);

        // Typing something that looks like a password or key: hide it in the log and always ask first,
        // whatever the safety mode (the agent is instructed never to type passwords).
        var typesSecret = call.Name == "type" && call.Input.TryGetValue("text", out var typed) &&
                          typed.ValueKind == System.Text.Json.JsonValueKind.String && Redactor.LooksLikeSecret(typed.GetString());
        if (typesSecret)
            description = "Type text that looks like a password or key (hidden). DeskBot normally never types passwords.";

        // When every action needs approval the user is watching each step anyway (and moves the mouse to
        // click Allow), so only check for user activity when actions can run without a dialog.
        var approvesEveryAction = !AllowAll && _config.SafetyMode == SafetyMode.ConfirmEach;
        var lookedAt = Executor.LastShotUtc > _ignoreUserInputBeforeUtc ? Executor.LastShotUtc : _ignoreUserInputBeforeUtc;
        var pausedSinceLastLook = Executor.LastShotUtc < _resumedAtUtc;
        var userWasActive = _config.ShareWithUser && !approvesEveryAction && UserActivityMonitor.Instance.IsRunning &&
                            UserActivityMonitor.Instance.LastUserInputUtc > lookedAt;
        if (changesScreen && (pausedSinceLastLook || userWasActive))
        {
            // The screen may have changed since the agent's last look (the user worked, or paused the task).
            // Wait until the user stops, then give the model a fresh screenshot instead of acting blindly.
            if (userWasActive)
            {
                _log.Write("You were using the computer; the agent waits until you stop.");
                await WaitForUserIdleAsync(ct);
            }
            var fresh = Executor.TakeScreenshot();
            _log.SaveScreenshot(fresh.Png);
            var why = pausedSinceLastLook ? "the user paused the task in between" : "the user was using the computer";
            return new ToolOutcome(call.Id, true,
                $"Not executed: {why}, so the screen may have changed. This is a fresh screenshot " +
                WithMarks($"({fresh.Width}x{fresh.Height}); look at it and decide the next action again."), fresh.Png, true);
        }

        _host.SetActivity(AgentMood.Working, call.Name switch
        {
            "screenshot" => "looking at the screen",
            "zoom" => "taking a closer look",
            "wait" => "waiting a moment",
            "cursor_position" => "checking where the mouse is",
            _ => description,
        });

        // The AI pointer glides (200 ms) to where the agent is about to act, so the click looks logical to the user.
        var glide = Task.CompletedTask;
        if (changesScreen && Executor.LastShot is { } pointerShot && PointerTarget(call) is { } t)
        {
            var (px, py) = pointerShot.ToScreen(t.X, t.Y);
            glide = _host.GlideAgentPointerAsync(px, py);
        }
        else if (call.Name == "type")
        {
            // Typing: the pointer first goes to where the text will appear (the text caret or the focused field).
            // When the computer is not shared, the real mouse goes along (only moved, never clicked).
            if (await Task.Run(TypingSpot.Find, ct) is { } spot)
            {
                glide = Task.WhenAll(_host.GlideAgentPointerAsync(spot.X, spot.Y),
                                     _config.ShareWithUser ? Task.CompletedTask : Task.Run(() => Executor.PointAt(spot.X, spot.Y), ct));
                _log.Write($"Pointer to the {spot.How} at ({spot.X},{spot.Y}) on screen, where the text goes.");
            }
            else
            {
                _log.Write("No text cursor or input field found for this typing; the pointer stays where it is.");
            }
        }

        if (changesScreen)
        {
            CheckNotBlocked(call);

            var needsApproval = typesSecret || (!AllowAll && (_config.SafetyMode == SafetyMode.ConfirmEach ||
                (_config.SafetyMode == SafetyMode.ConfirmKeyboard && ComputerMembers.Keyboard.Contains(call.Name))));
            if (needsApproval)
            {
                await glide; // the pointer shows the target while the user decides
                _host.SetActivity(AgentMood.Asking, $"May I? {description}");
                var answer = await _host.ApproveAsync(description, Executor.LastShot?.Png, ComputerExecutor.Target(call));
                IgnoreDialogInput();
                switch (answer)
                {
                    case Approval.StopRun:
                        throw new OperationCanceledException();
                    case Approval.Deny:
                        _log.Write($"Declined by user: {description}");
                        return new ToolOutcome(call.Id, true,
                            "The user declined this action. Do not retry it; ask with ask_user or choose another approach.", null, true);
                    case Approval.AllowAllThisRun:
                        _allowAllThisRun = true;
                        _log.Write("User allowed all actions for the rest of this task.");
                        break;
                }
            }
        }

        // Only act once the AI pointer has arrived (200 ms). When the computer is not shared, the real pointer
        // glides along at the same time inside Execute, so both arrive together.
        if (_config.ShareWithUser || call.Name == "type") await glide;

        _log.Write($"> {description}");
        var userPointer = InputController.CursorPosition();
        // DeskBot's avatar must never catch the agent's own clicks (the agent can't see it).
        if (changesScreen) _host.SetAvatarClickThrough(true);
        (string? text, byte[]? png) result;
        try
        {
            result = await Task.Run(() => Executor.Execute(call, ct), ct);
        }
        finally
        {
            if (changesScreen) _host.SetAvatarClickThrough(false);
        }
        var (text, png) = result;
        if (changesScreen && _config.ActionDelayMs > 0) await Task.Delay(_config.ActionDelayMs, ct);

        // Give the pointer back to the user (not after hover or "mouse down", which need it to stay).
        if (_config.ShareWithUser && GivesPointerBack.Contains(call.Name))
        {
            var (bx, by) = UserActivityMonitor.Instance.LastUserCursor ?? userPointer;
            InputController.RestoreTo(bx, by);
        }

        // After hovering, or a click where no UI element is known (games, canvases): a sharp close-up of the pointer
        // with a coordinate grid, taken after the screen updated, so the model sees whether it is on the target.
        if (png is null && _config.PointerCloseups && Executor.NeedsPointerCloseup && changesScreen &&
            Executor.LastShot is { } closeShot && Executor.AgentPoint is { } pointer)
        {
            try
            {
                png = await Task.Run(() => ScreenCapture.PointerCloseup(closeShot, pointer), ct);
                text = (text ?? "OK") + " A close-up of your pointer is attached: the magenta crosshair's dot is exactly where " +
                       "your pointer is; the grid labels are full-screenshot coordinates. If the dot is not on the centre of your " +
                       "target, read the target's coordinates from the labels and move or click there.";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Write($"Close-up failed: {ex.Message}");
            }
        }

        if (png is not null)
        {
            _log.SaveScreenshot(png);
            if ((DescribeScreenshots || call.Name == "zoom") && text is null && Executor.LastShot is { } shot)
            {
                text = call.Name == "zoom"
                    ? $"Zoomed view with a grid. The grid labels are full-screenshot coordinates ({shot.Width}x{shot.Height}): " +
                      "read the coordinates of what you want directly from the labels and use them for your next action."
                    : $"Screenshot, {shot.Width}x{shot.Height} pixels. Coordinates are pixels in this image, origin top left.";
            }
            if (call.Name == "screenshot") text = WithMarks(text);
        }
        return new ToolOutcome(call.Id, true, text, png, false);
    }

    /// <summary>The measured aim correction of the current model (null = none needed or not measured).</summary>
    public AimFit? Aim { get; set; }

    /// <summary>Corrects the model's coordinates for its measured systematic aiming error (calibration).</summary>
    private ToolCall WithAimCorrection(ToolCall call)
    {
        if (Aim is not { Applied: true } aim || Executor.LastShot is not { } shot) return call;
        var input = new Dictionary<string, System.Text.Json.JsonElement>(call.Input);
        var changed = false;
        foreach (var key in new[] { "coordinate", "start_coordinate" })
        {
            if (!input.TryGetValue(key, out var c) || c.ValueKind != System.Text.Json.JsonValueKind.Array || c.GetArrayLength() != 2) continue;
            var (x, y) = aim.Correct(c[0].GetDouble(), c[1].GetDouble(), shot.Width, shot.Height);
            input[key] = System.Text.Json.JsonSerializer.SerializeToElement(new[] { (int)Math.Round(x), (int)Math.Round(y) });
            changed = true;
        }
        if (input.TryGetValue("region", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.Array && r.GetArrayLength() == 4)
        {
            var (x0, y0) = aim.Correct(r[0].GetDouble(), r[1].GetDouble(), shot.Width, shot.Height);
            var (x1, y1) = aim.Correct(r[2].GetDouble(), r[3].GetDouble(), shot.Width, shot.Height);
            input["region"] = System.Text.Json.JsonSerializer.SerializeToElement(new[] { (int)x0, (int)y0, (int)Math.Ceiling(x1), (int)Math.Ceiling(y1) });
            changed = true;
        }
        return changed ? call with { Input = input } : call;
    }

    /// <summary>Adds the list of numbered elements of the last screenshot to a result text (when there are any).</summary>
    private string? WithMarks(string? text)
    {
        var marks = Executor.MarksNote;
        if (marks.Length == 0) return text;
        return string.IsNullOrEmpty(text) ? marks : text + "\n" + marks;
    }

    private const int ReadPartChars = 24_000;

    /// <summary>
    /// read_window: the text of the window in front through UI Automation, in parts of about 24k characters.
    /// Visible controls get their centre in the current screenshot's pixels.
    /// </summary>
    private async Task<string> ReadWindowAsync(ToolCall call, CancellationToken ct)
    {
        var find = call.Input.TryGetValue("find", out var f) && f.ValueKind == System.Text.Json.JsonValueKind.String
            ? (f.GetString() ?? "").Trim() : "";
        var startLine = call.Input.TryGetValue("start_line", out var s) && s.TryGetInt32(out var sl) ? Math.Max(1, sl) : 1;

        var window = Native.GetForegroundWindow();
        CheckMayRead(window);
        var title = Native.WindowTitle(window);
        _host.SetActivity(AgentMood.Working, find.Length > 0 ? $"searching the window for \"{find}\"" : "reading the window");

        // UI Automation can hang on a frozen app: give up after 30 seconds.
        var read = Task.Run(() => WindowReader.Read(window), ct);
        if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(30), ct)) != read)
        {
            ct.ThrowIfCancellationRequested(); // stopped by the user, not a hanging window
            throw new InvalidOperationException("The window did not answer within 30 seconds. Use screenshots instead.");
        }
        var (lines, source) = await read;

        // Positions in the current screenshot, for visible controls. A screenshot is needed as reference.
        var shot = Executor.LastShot ?? Executor.TakeScreenshot();
        string Line(int i)
        {
            var l = lines[i];
            if (l.ScreenRect is not { } r || shot.FromScreen(r.Left + r.Width / 2, r.Top + r.Height / 2) is not { } p) return l.Text;
            return $"{l.Text} @({p.X},{p.Y})";
        }

        var sb = new System.Text.StringBuilder();
        sb.Append($"Window \"{title}\" ({Native.ProcessNameOfWindow(window)}), {source}: {lines.Count} lines. ");
        sb.AppendLine(shot.IsWindow
            ? "@(x,y) = centre in the current window screenshot."
            : "@(x,y) = centre in the current screenshot.");
        if (lines.Count == 0)
        {
            sb.Append("Nothing readable found. This app probably draws its own content; use screenshots instead.");
            _log.Write($"> Read window \"{title}\": nothing readable");
            return sb.ToString();
        }

        if (find.Length > 0)
        {
            var hits = Enumerable.Range(0, lines.Count)
                .Where(i => lines[i].Text.Contains(find, StringComparison.OrdinalIgnoreCase)).ToList();
            sb.AppendLine(hits.Count == 0 ? $"No line contains \"{find}\"." : $"{hits.Count} lines contain \"{find}\":");
            foreach (var i in hits)
            {
                var line = $"{i + 1}: {Line(i)}";
                if (sb.Length + line.Length > ReadPartChars) { sb.AppendLine("… (more matches; search more specifically)"); break; }
                sb.AppendLine(line);
            }
            _log.Write($"> Searched window \"{title}\" for \"{find}\": {hits.Count} matches");
            return sb.ToString();
        }

        var first = Math.Min(startLine, lines.Count) - 1;
        var last = first;
        for (; last < lines.Count; last++)
        {
            var line = Line(last);
            if (sb.Length + line.Length > ReadPartChars && last > first) break;
            sb.AppendLine(line);
        }
        if (last < lines.Count)
            sb.Append($"… lines {first + 1}-{last} of {lines.Count} shown. Call read_window with start_line={last + 1} for the next part, " +
                      "or use find to search.");
        _log.Write($"> Read window \"{title}\": lines {first + 1}-{last} of {lines.Count}");
        return sb.ToString();
    }

    /// <summary>Reading is refused for blocked programs and, in private mode, for browser windows that aren't private.</summary>
    private void CheckMayRead(IntPtr window)
    {
        if (window == IntPtr.Zero) throw new InvalidOperationException("No window is in front. Click the window you want to read first.");
        if (WindowIdentity.BlockedMatch(window, _config.BlockedProcesses) is { } blockedEntry)
            throw new InvalidOperationException($"The window in front belongs to '{blockedEntry}', which DeskBot may not use (blocked in Settings).");
        if (_config.BrowserPrivateMode && _browserGuard.Check(window) is { } reason)
            throw new InvalidOperationException(reason);
    }

    /// <summary>Where the pointer goes first: the drag start for drags, otherwise the action's coordinate.</summary>
    private static (double X, double Y)? PointerTarget(ToolCall call) =>
        call.Name == "left_click_drag" && call.Input.TryGetValue("start_coordinate", out var s) &&
        s.ValueKind == System.Text.Json.JsonValueKind.Array && s.GetArrayLength() == 2
            ? (s[0].GetDouble(), s[1].GetDouble())
            : ComputerExecutor.Target(call);

    private readonly PrivateBrowserGuard _browserGuard = new();
    private int _steps;

    /// <summary>Number of actions taken in this task so far.</summary>
    public int Steps => _steps;

    /// <summary>
    /// Every time MaxSteps actions have been taken, ask the user whether to continue with the
    /// same number again. Stopping ends the task.
    /// </summary>
    private async Task CheckStepLimitAsync()
    {
        if (_config.MaxSteps > 0 && _steps > 0 && _steps % _config.MaxSteps == 0) // 0 = never ask
        {
            _log.Write($"Step limit reached ({_steps} steps). Asking whether to continue…");
            _host.SetActivity(AgentMood.Asking, $"I've done {_steps} steps. May I continue?");
            var go = await _host.AskContinueAsync(_steps, _config.MaxSteps);
            IgnoreDialogInput();
            if (!go)
            {
                _log.Write($"The user chose to stop after {_steps} steps.");
                throw new OperationCanceledException();
            }
            _log.Write($"The user allowed another {_config.MaxSteps} steps.");
        }
        _steps++;
        _host.SetStep(_steps);
    }

    private DateTime _ignoreUserInputBeforeUtc = DateTime.MinValue;

    /// <summary>
    /// Mouse/keyboard use while answering a DeskBot dialog (and moving back afterwards) is not
    /// "using the computer": ignore it, with a short grace period.
    /// </summary>
    private void IgnoreDialogInput() =>
        _ignoreUserInputBeforeUtc = DateTime.UtcNow.AddSeconds(_config.UserIdleSeconds);

    /// <summary>
    /// The top-level windows that will receive this action's input:
    /// mouse actions → the window under the point(s), so clicking the taskbar etc. stays possible;
    /// keyboard actions → the window in front, except Windows-level shortcuts (Windows key, Alt+Tab).
    /// </summary>
    private List<IntPtr> TargetWindows(ToolCall call)
    {
        var windows = new List<IntPtr>();
        var shot = Executor.LastShot;
        foreach (var key in new[] { "coordinate", "start_coordinate" })
        {
            if (shot is not null && call.Input.TryGetValue(key, out var c) &&
                c.ValueKind == System.Text.Json.JsonValueKind.Array && c.GetArrayLength() == 2)
            {
                var (x, y) = shot.ToScreen(c[0].GetDouble(), c[1].GetDouble());
                windows.Add(Native.RootWindowAt(x, y));
            }
        }

        if (windows.Count == 0)
        {
            if (ComputerMembers.Keyboard.Contains(call.Name))
            {
                if (!IsWindowsShortcut(call)) windows.Add(Native.GetForegroundWindow());
            }
            else
            {
                // Mouse action at the current pointer position (scroll, clicks without coordinate, mouse up/down).
                var (cx, cy) = InputController.CursorPosition();
                windows.Add(Native.RootWindowAt(cx, cy));
            }
        }

        return windows.Where(w => w != IntPtr.Zero).Distinct().ToList();

        static bool IsWindowsShortcut(ToolCall call)
        {
            if (call.Name == "type") return false;
            var text = call.Input.TryGetValue("text", out var t) ? (t.GetString() ?? "").Trim().ToLowerInvariant() : "";
            return text.StartsWith("super") || text.StartsWith("win") || text is "alt+tab" or "alt+shift+tab" or "alt+escape" or "alt+esc";
        }
    }

    private static readonly HashSet<string> GivesPointerBack = new(StringComparer.Ordinal)
    {
        "left_click", "right_click", "middle_click", "double_click", "triple_click", "left_click_drag", "scroll", "left_mouse_up",
    };

    /// <summary>Waits until the user has not touched mouse or keyboard for the configured number of seconds.</summary>
    private async Task WaitForUserIdleAsync(CancellationToken ct)
    {
        var idle = TimeSpan.FromSeconds(_config.UserIdleSeconds);
        if (UserActivityMonitor.Instance.IdleFor >= idle) return;
        _host.SetPaused(true);
        _host.SetActivity(AgentMood.Paused, "You're using the computer, so I'll wait until you're done.");
        try
        {
            while (UserActivityMonitor.Instance.IdleFor < idle) await Task.Delay(250, ct);
        }
        finally
        {
            _host.SetPaused(false);
        }
    }

    /// <summary>Takes a screenshot to attach to a result, so the model sees the effect without an extra turn.</summary>
    public ToolOutcome AttachScreenshot(ToolOutcome outcome)
    {
        try
        {
            var shot = Executor.TakeScreenshot();
            _log.SaveScreenshot(shot.Png);
            var text = DescribeScreenshots
                ? $"{outcome.Text ?? "OK"}. Screenshot after the action, {shot.Width}x{shot.Height} pixels."
                : outcome.Text;
            text = WithMarks(text);
            return outcome with { Png = shot.Png, Text = text };
        }
        catch (Exception ex)
        {
            _log.Write($"Screenshot failed: {ex.Message}");
            return outcome;
        }
    }

    /// <summary>
    /// Checks every window that will receive this action's input:
    /// blocked programs (Settings), windows running as administrator (Windows would silently drop the
    /// input), and, when required, private browsing.
    /// </summary>
    private void CheckNotBlocked(ToolCall call)
    {
        foreach (var window in TargetWindows(call))
        {
            var process = Native.ProcessNameOfWindow(window);
            if (WindowIdentity.BlockedMatch(window, _config.BlockedProcesses) is { } blockedEntry)
                throw new InvalidOperationException(
                    $"That window belongs to '{blockedEntry}', which DeskBot may not control (blocked in Settings). " +
                    "Ask the user to do this step, or choose another way.");

            // Starting a blocked program by typing its name in the Run box, Start search or Explorer's address bar.
            if (call.Name == "type" && call.Input.TryGetValue("text", out var typedText) &&
                WindowIdentity.LaunchesBlocked(window, typedText.GetString() ?? "", _config.BlockedProcesses) is { } launched)
                throw new InvalidOperationException(
                    $"Typing this would start '{launched}', which is blocked in Settings. DeskBot may not start or use it. " +
                    "Ask the user to do this step, or choose another way.");

            if (Native.IsElevatedWindow(window))
                throw new InvalidOperationException(
                    $"That window ({Native.WindowTitle(window)}, {process}) runs as administrator. Windows does not let normal " +
                    "programs like DeskBot click or type in administrator windows, so the input would be lost. " +
                    "Use ask_user and let the user do this step themselves (\"I'll do it myself\"), then continue.");

            if (_config.BrowserPrivateMode && _browserGuard.Check(window) is { } reason)
                throw new InvalidOperationException(reason);
        }
    }
}
