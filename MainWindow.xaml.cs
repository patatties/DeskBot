using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using DeskBot.Agent;
using DeskBot.Core;
using DeskBot.Ui;

namespace DeskBot;

public partial class MainWindow : Window, IAgentHost, Api.IDeskBotControl
{
    private const int StopHotkeyId = 0xB07;
    private const int MaxLogLines = 2000;

    private readonly BotHome _home;
    private BotConfig _config;
    private readonly SecretStore _secrets;
    private readonly UsageTracker _usage;
    private readonly TrayIcon _tray;
    private readonly RunningOverlay _overlay;
    private readonly AgentPointer _pointer = new();
    private readonly AvatarWindow _avatar = new();
    private IntPtr _hwnd;
    private bool _hotkeyRegistered;

    private CancellationTokenSource? _runCts;
    private bool _exiting;
    private bool _trayHintShown;

    // Memory & docs editor state
    private string? _openFile;
    private bool _dirty;
    private bool _loadingEditor;
    private bool _ignoreFileSelection;

    public MainWindow(BotHome home, BotConfig config, SecretStore secrets, string? configWarning)
    {
        InitializeComponent();
        _home = home;
        _config = config;
        _secrets = secrets;
        _usage = new UsageTracker(home);

        _overlay = new RunningOverlay();
        _tray = new TrayIcon(
            open: ShowFromTray,
            togglePause: TogglePause,
            stop: StopRun,
            exit: ExitApp);
        _avatar.Clicked += Avatar_Clicked;
        _avatar.PauseToggled += Avatar_Clicked;
        _avatar.OpenRequested += Avatar_Open;
        _avatar.GuidanceSubmitted += Avatar_Guidance;
        _pause.Changed += paused => Dispatcher.BeginInvoke(() => OnPauseChanged(paused));

        // Create the window handle now, so the stop hotkey also works when starting hidden in the tray.
        _hwnd = new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        RegisterStopHotkey();

        LoadModelTab();
        LoadSettingsTab();
        RefreshFiles();
        RefreshRuns();
        InitObserve();
        UpdateModeText();
        UpdateSpendText();
        VersionText.Text = $"DeskBot v{Updater.CurrentVersion}";
        Title = $"DeskBot v{Updater.CurrentVersion}";

        StatusText.Text = home.CreatedNew
            ? $"Created a new data folder: {home.Root}"
            : $"Data folder: {home.Root}";
        if (configWarning is not null) MessageBox.Show(configWarning, "DeskBot", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (_secrets.LoadWarning is not null) StatusText.Text = _secrets.LoadWarning;
        else if (SetupProblem() is not null)
        {
            StatusText.Text = "Welcome! Choose your AI provider on the Model tab to get started.";
            Loaded += (_, _) => Tabs.SelectedItem = ModelTab;
        }

        // Show the previous task again; selected, so typing a new one replaces it.
        if (home.LoadLastTask() is { Length: > 0 } lastTask)
        {
            TaskBox.Text = lastTask;
            Loaded += (_, _) => { TaskBox.Focus(); TaskBox.SelectAll(); };
        }

        DirectionBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
            e.Handled = true;
            if (_pause.IsPaused && _runCts is not null) Resume_Click(this, new RoutedEventArgs());
            else if (ContinueButton.Visibility == Visibility.Visible) Continue_Click(this, new RoutedEventArgs());
        };

        TaskBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) { Start_Click(this, new RoutedEventArgs()); e.Handled = true; }
        };
        Closing += MainWindow_Closing;

        _chat = new ChatAssistant(home, config, _secrets, _usage);
        _chat.Log += line => Dispatcher.BeginInvoke(() =>
        {
            // Show which notes or runs the bot looked at, in small grey text.
            var text = line.Length > 10 ? line[10..] : line;
            if (text.StartsWith("> ", StringComparison.Ordinal)) AddChatNote(text[2..]);
        });
        ChatInput.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
            e.Handled = true;
            ChatSend_Click(this, new RoutedEventArgs());
        };
        AddChatBubble(false, "Hi! Ask me what I know, what I've learned, or why a task went wrong. " +
                             "I can also clean up or correct my notes for you.");

        // A task that was interrupted by an update: offer "Resume now"; without a click it resumes after a countdown.
        if (home.TakeResume() is { } resume)
        {
            _pendingResume = resume;
            _resumeTimer.Tick += (_, _) => ResumeCountdownTick();
            Dispatcher.BeginInvoke(OfferResume, System.Windows.Threading.DispatcherPriority.ApplicationIdle); // hidden: the tray icon tells
        }

        // Look for updates now and then, and show them on the Update button.
        _updateTimer.Tick += async (_, _) => await LookForUpdateAsync(quiet: true);
        _updateTimer.Start();
        Dispatcher.BeginInvoke(async () => await LookForUpdateAsync(quiet: true), System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        _apiChat = new ChatAssistant(home, config, _secrets, _usage);
        // Once, right after start: also when DeskBot starts hidden in the tray (autostart), when Loaded never fires.
        Dispatcher.BeginInvoke(async () => await RestartApiAsync(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    // ------------------------------------------------------------------ Local API and MCP server

    private Api.ApiServer? _api;
    private readonly ChatAssistant _apiChat;
    private readonly Queue<string> _activity = new();
    private readonly SemaphoreSlim _apiChatLock = new(1, 1);
    private int _currentStep;

    /// <summary>Starts, restarts or stops the local server according to the settings.</summary>
    private async Task RestartApiAsync()
    {
        if (_api is not null)
        {
            await _api.DisposeAsync();
            _api = null;
        }
        if (!_config.RestApiEnabled && !_config.McpEnabled)
        {
            ApiStatusText.Text = "Both are off.";
            ShowApiToken();
            return;
        }
        try
        {
            var token = _secrets.Get(SecretStore.ApiToken) ?? NewApiToken();
            var server = new Api.ApiServer(this, _config.ApiPort, token)
            {
                RestEnabled = _config.RestApiEnabled,
                McpEnabled = _config.McpEnabled,
            };
            server.Log += line => Dispatcher.BeginInvoke(() => AddLog($"{DateTime.Now:HH:mm:ss}  {line}"));
            server.Start();
            _api = server;
            var parts = new List<string>();
            if (_config.RestApiEnabled) parts.Add($"REST API on {server.BaseUrl}/api");
            if (_config.McpEnabled) parts.Add($"MCP server on {server.BaseUrl}/mcp");
            ApiStatusText.Text = $"On: {string.Join(" and ", parts)}. Only this computer can connect.";
        }
        catch (Exception ex)
        {
            ApiStatusText.Text = $"Could not start: {ex.Message}";
        }
        ShowApiToken();
    }

    private string NewApiToken()
    {
        var token = "dbk_" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        _secrets.Set(SecretStore.ApiToken, token);
        return token;
    }

    private void ShowApiToken()
    {
        var token = _secrets.Get(SecretStore.ApiToken);
        ApiTokenBox.Text = token ?? "(created when you turn the server on)";
        var port = _config.ApiPort;
        var exe = Environment.ProcessPath ?? "DeskBot.exe";
        ApiHowToText.Text = token is null ? "" :
            $"MCP over HTTP: URL http://127.0.0.1:{port}/mcp with header  Authorization: Bearer {token}\n" +
            $"Claude Code:  claude mcp add --transport http deskbot http://127.0.0.1:{port}/mcp --header \"Authorization: Bearer {token}\"\n" +
            $"Stdio clients (e.g. Claude Desktop): command \"{exe}\" with args  --mcp-stdio --port {port} --token {token}\n" +
            $"REST:  curl -H \"Authorization: Bearer {token}\" http://127.0.0.1:{port}/api/status";
    }

    private async void ApiNewToken_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Make a new token? Programs that use the old one can no longer connect until you give them the new one.",
                "DeskBot", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        NewApiToken();
        await RestartApiAsync();
    }

    private void ApiCopy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(ApiHowToText.Text.Length > 0 ? ApiHowToText.Text : ApiTokenBox.Text); SettingsResult.Text = "Copied."; }
        catch { SettingsResult.Text = "Could not use the clipboard; select the text and copy it yourself."; }
    }

    // IDeskBotControl: every call runs on the UI thread, like a click in the window.

    Api.DeskBotStatus Api.IDeskBotControl.GetStatus() => Dispatcher.Invoke(() => new Api.DeskBotStatus(
        Updater.CurrentVersion.ToString(),
        _runCts is not null,
        _runCts is not null && _pause.IsPaused,
        _currentTask,
        _currentStep,
        _runCts is null && ResultBox.Text.Length > 0 ? ResultBox.Text : null,
        _runCts is null && _runner is not null ? _runner.LastRunSucceeded : null,
        Providers.Label(_config.Provider),
        Providers.ModelOf(_config),
        _usage.SpentToday(),
        _usage.SpentThisMonth()));

    Task<string?> Api.IDeskBotControl.StartTaskAsync(string task) => Dispatcher.InvokeAsync(() =>
    {
        if (WhyCantStart() is { } why) return why;
        _currentStep = 0;
        _ = StartTaskAsync(task);
        return (string?)null;
    }).Task;

    Task<string?> Api.IDeskBotControl.ContinueAsync(string direction) => Dispatcher.InvokeAsync(() =>
    {
        if (_runner is null || !_runner.CanContinue) return "There is no earlier task to continue. Start a task first.";
        if (WhyCantStart() is { } why) return why;
        AddLog($"{DateTime.Now:HH:mm:ss}  ——— Continue with a direction from the API: {direction}");
        var runner = _runner;
        _ = RunAgentAsync(direction, ct => runner.ContinueAsync(direction, ct));
        return (string?)null;
    }).Task;

    Task<string?> Api.IDeskBotControl.PauseAsync() => Dispatcher.InvokeAsync(() =>
    {
        if (_runCts is null) return "No task is running.";
        if (_pause.IsPaused) return (string?)null;
        _quietPause = true; // don't pull the window to the front for a remote pause
        _pause.Pause();
        return null;
    }).Task;

    Task<string?> Api.IDeskBotControl.ResumeAsync() => Dispatcher.InvokeAsync(() =>
    {
        if (_runCts is null) return "No task is running.";
        if (!_pause.IsPaused) return (string?)null; // nothing to resume: leave the quiet-pause flag alone
        _quietPause = true;
        _pause.Resume();
        return (string?)null;
    }).Task;

    Task<string?> Api.IDeskBotControl.StopAsync() => Dispatcher.InvokeAsync(() =>
    {
        if (_runCts is null) return "No task is running.";
        StopRun();
        return (string?)null;
    }).Task;

    IReadOnlyList<string> Api.IDeskBotControl.Activity(int lines)
    {
        lock (_activity) return _activity.TakeLast(lines).ToList();
    }

    async Task<string> Api.IDeskBotControl.ChatAsync(string message, bool reset, CancellationToken ct)
    {
        if (await Dispatcher.InvokeAsync(SetupProblem) is { } problem) return problem;
        // One API conversation: requests that arrive at the same time take turns.
        await _apiChatLock.WaitAsync(ct);
        try
        {
            if (reset) _apiChat.Reset();
            return await _apiChat.SendAsync(message, ct);
        }
        finally
        {
            _apiChatLock.Release();
        }
    }

    async Task<Api.DeskBotStatus> Api.IDeskBotControl.WaitUntilIdleAsync(TimeSpan max, CancellationToken ct)
    {
        var until = DateTime.UtcNow + max;
        while (DateTime.UtcNow < until && await Dispatcher.InvokeAsync(() => _runCts is not null)) await Task.Delay(500, ct);
        return ((Api.IDeskBotControl)this).GetStatus();
    }

    // ------------------------------------------------------------------ Chat tab

    private readonly ChatAssistant _chat;
    private CancellationTokenSource? _chatCts;

    private async void ChatSend_Click(object sender, RoutedEventArgs e)
    {
        var message = ChatInput.Text.Trim();
        if (message.Length == 0 || _chatCts is not null) return;
        if (SetupProblem() is { } problem) { ChatStatus.Text = problem; return; }

        ChatInput.Text = "";
        AddChatBubble(true, message);
        ChatSendButton.IsEnabled = false;
        ChatStatus.Text = "DeskBot is thinking…";
        _chatCts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            var answer = await Task.Run(() => _chat.SendAsync(message, _chatCts.Token));
            AddChatBubble(false, answer);
            ChatStatus.Text = "";
            RefreshFiles(keepSelection: true); // the bot may have changed its notes
        }
        catch (Exception ex)
        {
            ChatStatus.Text = $"Error: {ex.Message}";
        }
        finally
        {
            _chatCts.Dispose();
            _chatCts = null;
            ChatSendButton.IsEnabled = true;
            UpdateSpendText();
            ChatInput.Focus();
        }
    }

    private void ChatReset_Click(object sender, RoutedEventArgs e)
    {
        if (_chatCts is not null) return;
        _chat.Reset();
        ChatMessages.Children.Clear();
        ChatStatus.Text = "New chat started.";
        AddChatBubble(false, "New chat. What would you like to talk about?");
    }

    /// <summary>A chat message: the user's on the right (purple), DeskBot's on the left. Text can be selected and copied.</summary>
    private void AddChatBubble(bool fromUser, string text)
    {
        var box = new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent, FontSize = 13.5,
        };
        ChatMessages.Children.Add(new Border
        {
            Child = box,
            Background = new System.Windows.Media.SolidColorBrush(fromUser
                ? System.Windows.Media.Color.FromRgb(0xEE, 0xE7, 0xFF) : System.Windows.Media.Colors.White),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xDD, 0xD6, 0xF0)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = fromUser ? new Thickness(80, 4, 0, 4) : new Thickness(0, 4, 80, 4),
            HorizontalAlignment = fromUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        });
        ChatScroll.ScrollToEnd();
    }

    /// <summary>A small grey line for a tool the bot used (e.g. "read_note: …").</summary>
    private void AddChatNote(string text)
    {
        ChatMessages.Children.Add(new TextBlock
        {
            Text = "· " + (text.Length > 140 ? text[..140] + "…" : text),
            Foreground = System.Windows.Media.Brushes.Gray, FontSize = 11.5, Margin = new Thickness(6, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        ChatScroll.ScrollToEnd();
    }

    // ------------------------------------------------------------------ Updates

    private readonly System.Windows.Threading.DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromHours(4) };
    private UpdateInfo? _availableUpdate;
    private bool _updating;

    /// <summary>Checks GitHub; shows "Update to vX" on the button when there is one. Returns it, or null.</summary>
    private async Task<UpdateInfo?> LookForUpdateAsync(bool quiet)
    {
        if (_updating) return null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var token = _secrets.Get(SecretStore.GitHubToken);
            var update = await Task.Run(() => Updater.CheckAsync(_config.UpdateRepo, token, cts.Token));
            if (update is not null && update.Tag != _availableUpdate?.Tag)
            {
                _tray.Notify("DeskBot update available", $"Version {update.Tag} is ready. Click 'Update' at the bottom of the DeskBot window.");
            }
            _availableUpdate = update;
            UpdateButton.Content = update is null ? "Check for updates" : $"⬆  Update to {update.Tag}";
            UpdateButton.FontWeight = update is null ? FontWeights.Normal : FontWeights.SemiBold;
            UpdateButton.Background = update is null ? System.Windows.SystemColors.ControlBrush
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE8, 0xF8, 0xEE));
            return update;
        }
        catch (Exception ex)
        {
            if (!quiet) StatusText.Text = $"Could not check for updates: {ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// The Update button: installs the new version in place and restarts. A running task is stopped after its
    /// current action and continues by itself after the restart.
    /// </summary>
    private async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        UpdateButton.IsEnabled = false;
        try
        {
            StatusText.Text = "Checking for updates…";
            var update = await LookForUpdateAsync(quiet: false);
            if (update is null)
            {
                if (!StatusText.Text.StartsWith("Could not", StringComparison.Ordinal))
                    StatusText.Text = $"DeskBot {Updater.CurrentVersion} is the newest version.";
                return;
            }

            var running = _runCts is not null;
            var question = running
                ? $"Install DeskBot {update.Tag} now?\n\nThe running task stops after its current action. DeskBot then updates, " +
                  "restarts and continues the task where it was."
                : $"Install DeskBot {update.Tag} now (you have {Updater.CurrentVersion})?\n\nDeskBot restarts by itself.";
            if (MessageBox.Show(question + " Your settings, keys and memory stay as they are.", "DeskBot update",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

            _updating = true;
            string? resume = null;
            if (running)
            {
                resume = _runner?.ResumeText();
                StatusText.Text = "Stopping the task for the update…";
                StopRun();
                for (var waited = 0; _runCts is not null && waited < 600; waited++) await Task.Delay(100);
                if (_runCts is not null) throw new InvalidOperationException("The task did not stop in time; try again.");
            }
            if (resume is not null) _home.SaveResume(resume);

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                var progress = new Progress<string>(s => StatusText.Text = s);
                var token = _secrets.Get(SecretStore.GitHubToken);
                // Password-protected keys: hand the unlocked key to the new version, so the password isn't asked again.
                var handoff = _secrets.CreateUpdateHandoff(_home);
                string[] restartArgs = handoff is null ? [] : [Updater.UnlockTokenArgument, handoff];
                await Task.Run(() => Updater.InstallAsync(update, token, progress, restartArgs, cts.Token));
            }
            catch
            {
                // Not updated: continue the task here instead of after a restart.
                SecretStore.DiscardUpdateHandoff(_home);
                _home.DiscardResume();
                if (resume is not null) ResumeAfterUpdate(resume, failed: true);
                throw;
            }
            Shutdown(); // the new version is starting and waits for this one to exit
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Update failed: {ex.Message}";
            MessageBox.Show($"The update could not be installed:\n\n{ex.Message}", "DeskBot update", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _updating = false;
            UpdateButton.IsEnabled = true;
        }
    }

    // ------------------------------------------------------------------ Resume after an update

    private const int ResumeCountdownSeconds = 15;
    private string? _pendingResume;
    private int _resumeSecondsLeft;
    private readonly System.Windows.Threading.DispatcherTimer _resumeTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    /// <summary>Shows the green "task was interrupted" bar with Resume now / Don't resume, and starts the countdown.</summary>
    private void OfferResume()
    {
        if (_pendingResume is null || _resumeTimer.IsEnabled) return;
        var firstLine = _pendingResume.Split('\n', 2)[0].Trim();
        ResumeTaskText.Text = $"\"{Shorten(firstLine, 200)}\" — DeskBot {Updater.CurrentVersion} can continue it where it was.";
        ResumePanel.Visibility = Visibility.Visible;
        Tabs.SelectedIndex = 0;
        _resumeSecondsLeft = ResumeCountdownSeconds;
        ResumeCountdown.Text = $"Resumes by itself in {_resumeSecondsLeft} s";
        _resumeTimer.Start();
        StatusText.Text = $"Updated to DeskBot {Updater.CurrentVersion}. The interrupted task can be resumed.";
        if (!IsVisible) _tray.Notify("DeskBot updated", "The interrupted task resumes by itself in a moment. Open DeskBot to stop that.");
    }

    private void ResumeCountdownTick()
    {
        if (--_resumeSecondsLeft > 0) { ResumeCountdown.Text = $"Resumes by itself in {_resumeSecondsLeft} s"; return; }
        ResumeTask_Click(this, new RoutedEventArgs());
    }

    private void ResumeTask_Click(object sender, RoutedEventArgs e)
    {
        _resumeTimer.Stop();
        ResumePanel.Visibility = Visibility.Collapsed;
        if (_pendingResume is not { } resume) return;
        _pendingResume = null;
        ResumeAfterUpdate(resume);
    }

    private void DismissResume_Click(object sender, RoutedEventArgs e)
    {
        _resumeTimer.Stop();
        ResumePanel.Visibility = Visibility.Collapsed;
        _pendingResume = null;
        StatusText.Text = "The interrupted task was not resumed.";
        AddLog($"{DateTime.Now:HH:mm:ss}  The task interrupted by the update was not resumed (your choice).");
    }

    /// <summary>Starts the task again that was interrupted by an update.</summary>
    private async void ResumeAfterUpdate(string resumeText, bool failed = false)
    {
        if (_runCts is not null) return;
        AddLog($"{DateTime.Now:HH:mm:ss}  ——— {(failed ? "The update failed" : $"Updated to DeskBot {Updater.CurrentVersion}")}; continuing the interrupted task.");
        StatusText.Text = failed ? "Update failed; continuing the task." : $"Updated to {Updater.CurrentVersion}. Continuing the interrupted task…";
        if (!CanStart()) return;
        var runner = new AgentRunner(_home, _config, _secrets, this, _usage, _pause, _guidance);
        runner.Log += line => Dispatcher.BeginInvoke(() => AddLog(line));
        runner.CostChanged += (cost, known) => Dispatcher.BeginInvoke(() => ShowCosts(cost, known));
        _runner = runner;
        await RunAgentAsync("Continuing the task after the update", ct => runner.RunAsync(resumeText, ct));
    }

    // ------------------------------------------------------------------ Run

    private readonly Guidance _guidance = new();
    /// <summary>The runner of the last task, kept so the task can be continued with a new direction.</summary>
    private AgentRunner? _runner;

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        var task = TaskBox.Text.Trim();
        if (task.Length == 0) { TaskBox.Focus(); return; }
        if (!CanStart()) return;
        await StartTaskAsync(task);
    }

    /// <summary>Starts a new task (from the Start button or the API). The caller has checked that it can start.</summary>
    private Task StartTaskAsync(string task)
    {
        _home.SaveLastTask(task);
        TaskBox.Text = task;
        LogList.Items.Clear();
        var runner = new AgentRunner(_home, _config, _secrets, this, _usage, _pause, _guidance);
        runner.Log += line => Dispatcher.BeginInvoke(() => AddLog(line));
        runner.CostChanged += (cost, known) => Dispatcher.BeginInvoke(() => ShowCosts(cost, known));
        _runner = runner;
        _currentTask = task;
        return RunAgentAsync(task, ct => runner.RunAsync(task, ct));
    }

    /// <summary>The task that runs now or ran last (for the API status).</summary>
    private string? _currentTask;

    /// <summary>Continues the last task with the direction typed in the box on the right.</summary>
    private async void Continue_Click(object sender, RoutedEventArgs e)
    {
        var direction = DirectionBox.Text.Trim();
        if (direction.Length == 0) { DirectionBox.Focus(); return; }
        if (_runner is null || !_runner.CanContinue) return;
        if (!CanStart()) return;

        DirectionBox.Text = "";
        AddLog($"{DateTime.Now:HH:mm:ss}  ——— Continue with your direction: {direction}");
        var runner = _runner;
        await RunAgentAsync(direction, ct => runner.ContinueAsync(direction, ct));
    }

    private bool CanStart()
    {
        if (_runCts is not null) return false;
        if (SetupProblem() is { } problem)
        {
            MessageBox.Show(problem, "DeskBot");
            Tabs.SelectedItem = ModelTab;
            return false;
        }
        if (Providers.IsPayPerUse(_config.Provider) && _usage.LimitReached(_config, 0) is { } limit)
        {
            MessageBox.Show($"Can't start: {limit}. You can change the limits on the Settings tab.", "DeskBot");
            return false;
        }
        return true;
    }

    /// <summary>Why a task can't start now (for the API, which can't show message boxes), or null.</summary>
    private string? WhyCantStart()
    {
        if (_runCts is not null) return "A task is already running. Wait for it, or stop it first.";
        if (_updating) return "DeskBot is updating.";
        if (SetupProblem() is { } problem) return problem;
        if (Providers.IsPayPerUse(_config.Provider) && _usage.LimitReached(_config, 0) is { } limit)
            return $"Can't start: {limit}.";
        return null;
    }

    /// <summary>Runs (or continues) a task: overlay, avatar, minimize, result and clean-up.</summary>
    private async Task RunAgentAsync(string avatarText, Func<CancellationToken, Task<string>> work)
    {
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;
        _guidance.Clear();
        SetRunning(true);
        ShowDirectionPanel(DirectionMode.Hidden);
        ResultBox.Text = "Working on it…";

        _overlay.ShowRunning(_config.StopHotkey);
        Native.HideFromCapture(_hwnd);
        if (_config.ShareWithUser) UserActivityMonitor.Instance.Start();
        if (_config.ShowAvatar) _avatar.Begin(avatarText);
        ShowCosts(0, known: true);
        var success = false;
        var farewell = "Stopped.";
        if (_config.MinimizeWhileRunning)
        {
            WindowState = WindowState.Minimized;
            await Task.Delay(500); // let the minimize animation finish before the first screenshot
        }

        try
        {
            var summary = await Task.Run(() => work(ct), ct);
            ResultBox.Text = summary;
            success = _runner?.LastRunSucceeded ?? true;
            _tray.Notify(success ? "DeskBot finished" : "DeskBot stopped", Shorten(summary, 200));
            farewell = (success ? "All done! " : "I got stuck: ") + Shorten(summary, 140);
        }
        catch (OperationCanceledException)
        {
            ResultBox.Text = "Stopped.";
            farewell = "Okay, I stopped.";
        }
        catch (Exception ex)
        {
            ResultBox.Text = $"Error: {ex.Message}";
            _tray.Notify("DeskBot stopped with an error", Shorten(ex.Message, 200));
            farewell = "Oops, something went wrong. See the Run tab.";
        }
        finally
        {
            if (_avatar.IsVisible) _avatar.Finish(farewell, success);
            ShowDirectionPanel(_runner?.CanContinue == true
                ? (success ? DirectionMode.AfterSuccess : DirectionMode.AfterFailure)
                : DirectionMode.Hidden);
            _pause.Resume(); // a finished task is never left paused
            _overlay.Hide();
            _pointer.HidePointer();
            UserActivityMonitor.Instance.Dispose(); // only watch input while a task runs
            Native.ShowInCapture(_hwnd);
            _runCts.Dispose();
            _runCts = null;
            SetRunning(false);
            _home.CleanupOldLogs(_config.EffectiveRetentionDays);
            UpdateSpendText();
            RefreshRuns();
            RefreshFiles(keepSelection: true);
            ShowFromTray();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopRun();

    // ------------------------------------------------------------------ Pause / resume

    private readonly PauseGate _pause = new();

    private void Pause_Click(object sender, RoutedEventArgs e) => _pause.Pause();

    /// <summary>Resumes; a direction typed in the box goes along to the agent.</summary>
    private void Resume_Click(object sender, RoutedEventArgs e)
    {
        var direction = DirectionBox.Text.Trim();
        if (direction.Length > 0)
        {
            _guidance.Set(direction);
            AddLog($"{DateTime.Now:HH:mm:ss}  Your new direction: {direction}");
            DirectionBox.Text = "";
        }
        _pause.Resume();
    }

    private enum DirectionMode { Hidden, Paused, AfterSuccess, AfterFailure }

    /// <summary>The box on the right for giving the agent a new direction.</summary>
    private void ShowDirectionPanel(DirectionMode mode)
    {
        DirectionPanel.Visibility = mode == DirectionMode.Hidden ? Visibility.Collapsed : Visibility.Visible;
        if (mode == DirectionMode.Hidden) return;

        var failed = mode == DirectionMode.AfterFailure;
        DirectionPanel.BorderBrush = new System.Windows.Media.SolidColorBrush(failed
            ? System.Windows.Media.Color.FromRgb(0xE8, 0x9A, 0x3C) : System.Windows.Media.Color.FromRgb(0xC9, 0xB8, 0xFF));
        DirectionPanel.Background = new System.Windows.Media.SolidColorBrush(failed
            ? System.Windows.Media.Color.FromRgb(0xFF, 0xF4, 0xE6) : System.Windows.Media.Color.FromRgb(0xF7, 0xF3, 0xFF));

        switch (mode)
        {
            case DirectionMode.Paused:
                DirectionLabel.Text = "Paused. Give DeskBot a new direction (optional), then click Resume:";
                DirectionHint.Text = "Leave empty to just continue. Ctrl+Enter = Resume.";
                ContinueButton.Visibility = Visibility.Collapsed;
                break;
            case DirectionMode.AfterFailure:
                DirectionLabel.Text = "DeskBot didn't finish. Point it in the right direction and let it continue:";
                DirectionHint.Text = "It continues where it got stuck. Ctrl+Enter = Continue.";
                ContinueButton.Visibility = Visibility.Visible;
                break;
            default:
                DirectionLabel.Text = "Not what you wanted? Give a new direction and continue:";
                DirectionHint.Text = "It continues from where it ended. Ctrl+Enter = Continue.";
                ContinueButton.Visibility = Visibility.Visible;
                break;
        }
    }

    private void TogglePause()
    {
        if (_runCts is null) return;
        if (_pause.IsPaused) _pause.Resume();
        else _pause.Pause();
    }

    /// <summary>
    /// Clicking the avatar (or its pause button) pauses or resumes the task without opening the DeskBot window.
    /// When no task runs, clicking it opens the window.
    /// </summary>
    private void Avatar_Clicked()
    {
        if (_runCts is null) { ShowFromTray(); return; }
        _quietPause = true;
        TogglePause();
    }

    /// <summary>
    /// A direction typed in the box under the avatar: it goes to the agent (like the box in the window) and the task
    /// continues at once. Empty = just continue.
    /// </summary>
    private void Avatar_Guidance(string text)
    {
        if (_runCts is null) return;
        if (text.Length > 0)
        {
            _guidance.Set(text);
            AddLog($"{DateTime.Now:HH:mm:ss}  Your new direction (from the avatar): {text}");
        }
        _quietPause = true; // stay out of the way: no window, no minimizing
        _pause.Resume();
        if (_config.ShowAvatar && text.Length > 0) _avatar.SetNarration($"Got it: {text}");
    }

    /// <summary>"Open" on the avatar: show the window; while paused, with the box for a new direction.</summary>
    private void Avatar_Open()
    {
        ShowFromTray();
        if (_runCts is not null && _pause.IsPaused)
        {
            Tabs.SelectedIndex = 0;
            ShowDirectionPanel(DirectionMode.Paused);
            DirectionBox.Focus();
        }
    }

    /// <summary>True when the pause came from the avatar: then the window stays where it is.</summary>
    private bool _quietPause;

    private void OnPauseChanged(bool paused)
    {
        var running = _runCts is not null;
        var quiet = _quietPause;
        _quietPause = false;
        PauseButton.Visibility = paused && running ? Visibility.Collapsed : Visibility.Visible;
        ResumeButton.Visibility = paused && running ? Visibility.Visible : Visibility.Collapsed;
        _tray.SetPaused(paused && running);
        if (!running) return;
        _avatar.SetPaused(paused);

        if (paused)
        {
            _overlay.SetPaused(true, "DeskBot is paused — click Resume on the avatar or in the DeskBot window to continue");
            if (_config.ShowAvatar)
                _avatar.Set(AgentMood.Paused, quiet
                    ? "Paused. Type below what I should do, or click Resume."
                    : "Paused. Click Resume to continue, or Open to give a new direction.");
            StatusText.Text = "Paused. The agent finishes its current action and then waits. Click Resume to continue.";
            AddLog($"{DateTime.Now:HH:mm:ss}  Paused by you{(quiet ? " (from the avatar)" : "")}.");
            Tabs.SelectedIndex = 0;
            ShowDirectionPanel(DirectionMode.Paused);
            if (!quiet)
            {
                ShowFromTray();
                DirectionBox.Focus();
            }
            else if (_config.ShowAvatar && _avatar.IsVisible)
            {
                // Paused from the avatar: a one-line box right under it, so the window doesn't have to open.
                _avatar.ShowGuidanceBox(true);
            }
        }
        else
        {
            if (_config.ShowAvatar) _avatar.ShowGuidanceBox(false);
            ShowDirectionPanel(DirectionMode.Hidden);
            _overlay.SetPaused(false);
            if (_config.ShowAvatar) _avatar.Set(AgentMood.Thinking, "resuming: first a fresh look at the screen…");
            StatusText.Text = $"Running… press {_config.StopHotkey} to stop.";
            AddLog($"{DateTime.Now:HH:mm:ss}  Resumed.");
            if (_config.MinimizeWhileRunning && !quiet) WindowState = WindowState.Minimized;
        }
    }

    private void StopRun()
    {
        if (_runCts is null) return;
        AddLog($"{DateTime.Now:HH:mm:ss}  Stopping…");
        _runCts.Cancel();
    }

    private void SetRunning(bool running)
    {
        StartButton.IsEnabled = !running;
        StopButton.IsEnabled = running;
        PauseButton.IsEnabled = running;
        if (!running)
        {
            PauseButton.Visibility = Visibility.Visible;
            ResumeButton.Visibility = Visibility.Collapsed;
        }
        TaskBox.IsReadOnly = running;
        _tray.SetRunning(running);
        SetObserveSuspended(running);
        StatusText.Text = running ? $"Running… press {_config.StopHotkey} to stop." : $"Ready. Data folder: {_home.Root}";
    }

    private void AddLog(string line)
    {
        lock (_activity)
        {
            _activity.Enqueue(line);
            while (_activity.Count > 500) _activity.Dequeue();
        }
        LogList.Items.Add(line);
        while (LogList.Items.Count > MaxLogLines) LogList.Items.RemoveAt(0);
        LogList.ScrollIntoView(line);
    }

    // IAgentHost ---------------------------------------------------------

    public Task<Approval> ApproveAsync(string description, byte[]? screenshotPng, (double X, double Y)? targetInShot) =>
        Dispatcher.InvokeAsync(() =>
        {
            var previous = Native.GetForegroundWindow();
            var dialog = new ApprovalWindow(description, screenshotPng, targetInShot, _config.StopHotkey);
            dialog.ShowDialog();
            RestoreForeground(previous);
            return dialog.Result;
        }).Task;

    public Task<UserReply> AskUserAsync(string question) =>
        Dispatcher.InvokeAsync(() =>
        {
            var previous = Native.GetForegroundWindow();
            var dialog = new AskWindow("DeskBot asks", question, allowEmpty: false, fromAgent: true);
            var ok = dialog.ShowDialog() == true;

            UserReply reply;
            if (dialog.SelfService)
            {
                // Give focus back to the window the user needs, then wait until they click Done.
                RestoreForeground(previous);
                var pause = new SelfServiceWindow(question) { ShowActivated = false };
                pause.ShowDialog();
                reply = new UserReply(pause.Stopped ? ReplyKind.StopRun : ReplyKind.DidItThemselves);
            }
            else
            {
                reply = ok ? new UserReply(ReplyKind.Answered, dialog.Answer) : new UserReply(ReplyKind.NoAnswer);
            }
            RestoreForeground(previous);
            return reply;
        }).Task;

    public void SetPaused(bool paused) => Dispatcher.BeginInvoke(() =>
    {
        _overlay.SetPaused(paused);
        _tray.SetRunning(true);
        StatusText.Text = paused
            ? "Paused while you use the computer…"
            : $"Running… press {_config.StopHotkey} to stop.";
    });

    public Task GlideAgentPointerAsync(int x, int y) =>
        Dispatcher.InvokeAsync(() => _pointer.GlideToAsync(x, y)).Task.Unwrap();

    // Synchronous on purpose: the avatar must be click-through before the agent's click happens.
    public void SetAvatarClickThrough(bool clickThrough) => Dispatcher.Invoke(() => _avatar.SetClickThrough(clickThrough));

    public void SetActivity(AgentMood mood, string text) => Dispatcher.BeginInvoke(() =>
    {
        // While paused by the user the avatar keeps saying so.
        if (_config.ShowAvatar && _runCts is not null && !_pause.IsPaused) _avatar.Set(mood, text);
    });

    public void SetNarration(string text) => Dispatcher.BeginInvoke(() =>
    {
        if (_config.ShowAvatar && _runCts is not null) _avatar.SetNarration(text);
    });

    public void SetStep(int step) => Dispatcher.BeginInvoke(() =>
    {
        _currentStep = step;
        if (_config.ShowAvatar && _runCts is not null) _avatar.SetStep(step);
    });

    public Task<bool> AskContinueAsync(int stepsDone, int more) =>
        Dispatcher.InvokeAsync(() =>
        {
            var previous = Native.GetForegroundWindow();
            _tray.Notify("DeskBot asks", $"{stepsDone} steps done. Continue?");
            var dialog = new ContinueWindow(stepsDone, more);
            dialog.ShowDialog();
            RestoreForeground(previous);
            return dialog.Continue;
        }).Task;

    /// <summary>Gives focus back to the window the agent was working in, so typing goes to the right place.</summary>
    private static void RestoreForeground(IntPtr previous)
    {
        if (previous != IntPtr.Zero) Native.SetForegroundWindow(previous);
        Thread.Sleep(150);
    }

    // ------------------------------------------------------------------ Model tab

    // Unsaved model/path text per subscription provider while switching between them.
    private readonly Dictionary<string, (string Model, string Path)> _cliEdits = new();
    private string? _shownCliProvider;
    // Same for the address and model of Ollama / Open WebUI.
    private readonly Dictionary<string, (string Url, string Model)> _serverEdits = new();
    private string? _shownServerProvider;
    private bool _loadingModelTab;

    private static bool IsServer(string provider) => provider is Providers.Ollama or Providers.OpenWebUi or Providers.Compat;

    /// <summary>The preset chosen in the "Service" box (Free tiers &amp; other APIs).</summary>
    private string SelectedCompatPreset => (CompatPresetBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "gemini";

    /// <summary>Name of the secret holding the key for what the server panel shows now.</summary>
    private string ServerKeyName(string provider) =>
        provider == Providers.Compat ? CompatPresets.KeyName(SelectedCompatPreset) : SecretStore.OpenWebUiKey;

    private void ShowServerKeyStatus(string provider) =>
        ServerKeyStatus.Text = _secrets.Has(ServerKeyName(provider)) ? "A key is saved." : "No key saved yet.";

    /// <summary>Another free-tier service chosen: its own address, key and models.</summary>
    private void CompatPresetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || _loadingModelTab || SelectedProvider != Providers.Compat) return;
        var preset = CompatPresets.Get(SelectedCompatPreset);
        ServerUrlBox.Text = preset.BaseUrl;
        _serverModels = null; // another service: load its own models
        ServerModelBox.Text = "";
        ServerKeyBox.Password = "";
        ShowCompatHints();
        ShowServerKeyStatus(Providers.Compat);
        TestResult.Text = "";
    }

    /// <summary>The green "Recommended for DeskBot" box for the chosen provider (and free-tier service).</summary>
    private void ShowRecommendation(string provider)
    {
        var text = ModelAdvice.Text(provider, SelectedCompatPreset);
        RecommendedText.Text = text;
        RecommendedBox.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowCompatHints()
    {
        var preset = CompatPresets.Get(SelectedCompatPreset);
        ShowRecommendation(Providers.Compat);
        CompatPresetHint.Text = preset.Hint + (preset.KeyUrl.Length > 0 ? $"\nGet a key: {preset.KeyUrl}" : "");
        ServerUrlHint.Text = preset.Id == "other"
            ? "The service's address, ending before /chat/completions (e.g. http://localhost:1234/v1)."
            : "Filled in for this service; only change it if the service tells you to.";
    }

    private string SelectedProvider =>
        (ProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? Providers.Anthropic;

    private void LoadModelTab()
    {
        _loadingModelTab = true;
        _cliEdits.Clear();
        _cliEdits[Providers.Codex] = (_config.CodexModel, _config.CodexPath);
        _cliEdits[Providers.ClaudeCode] = (_config.ClaudeCodeModel, _config.ClaudeCodePath);
        _shownCliProvider = null;
        _serverEdits.Clear();
        _serverEdits[Providers.Ollama] = (_config.OllamaUrl, _config.OllamaModel);
        _serverEdits[Providers.OpenWebUi] = (_config.OpenWebUiUrl, _config.OpenWebUiModel);
        _serverEdits[Providers.Compat] = (CompatPresets.UrlFor(_config.CompatPreset, _config.CompatUrl), _config.CompatModel);
        foreach (ComboBoxItem item in CompatPresetBox.Items)
            if ((string)item.Tag == CompatPresets.Get(_config.CompatPreset).Id) CompatPresetBox.SelectedItem = item;
        if (CompatPresetBox.SelectedItem is null) CompatPresetBox.SelectedIndex = 0;
        _shownServerProvider = null;
        ServerKeyBox.Password = "";

        foreach (ComboBoxItem item in ProviderBox.Items)
            if ((string)item.Tag == _config.Provider) ProviderBox.SelectedItem = item;
        if (ProviderBox.SelectedItem is null) ProviderBox.SelectedIndex = 0;

        ModelBox.Text = _config.Model;
        SelectComboText(EffortBox, _config.Effort);
        KeyBox.Password = "";
        KeyStatus.Text = _secrets.Has(SecretStore.AnthropicKey)
            ? "A key is saved."
            : Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") is not null
                ? "No key saved; using the ANTHROPIC_API_KEY environment variable."
                : "No key saved yet.";

        foreach (ComboBoxItem item in FallbackProviderBox.Items)
            if ((string)item.Tag == _config.FallbackProvider) FallbackProviderBox.SelectedItem = item;
        if (FallbackProviderBox.SelectedItem is null) FallbackProviderBox.SelectedIndex = 0;
        FallbackModelBox.Text = _config.FallbackModel;

        OpenRouterModelBox.Text = _config.OpenRouterModel;
        OpenRouterKeyBox.Password = "";
        OpenRouterKeyStatus.Text = _secrets.Has(SecretStore.OpenRouterKey) ? "A key is saved." : "No key saved yet.";

        _loadingModelTab = false;
        ShowProviderPanel();
    }

    private void ProviderBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        ShowProviderPanel();
        if (!_loadingModelTab) TestResult.Text = "";
    }

    private void ShowProviderPanel()
    {
        if (_shownCliProvider is not null) _cliEdits[_shownCliProvider] = (CliModelBox.Text, CliPathBox.Text);
        RememberServerEdits();

        var p = SelectedProvider;
        AnthropicPanel.Visibility = p == Providers.Anthropic ? Visibility.Visible : Visibility.Collapsed;
        OpenRouterPanel.Visibility = p == Providers.OpenRouter ? Visibility.Visible : Visibility.Collapsed;
        var isCli = Providers.IsSubscription(p);
        CliPanel.Visibility = isCli ? Visibility.Visible : Visibility.Collapsed;
        ServerPanel.Visibility = IsServer(p) ? Visibility.Visible : Visibility.Collapsed;
        RemoveKeyButton.Visibility = isCli || p == Providers.Ollama ? Visibility.Collapsed : Visibility.Visible;
        TestButton.Content = isCli ? "Check" : "Test connection";

        ShowRecommendation(p);
        ProviderHint.Text = p switch
        {
            Providers.Anthropic => "Pay per use with an API key from console.anthropic.com. Uses Claude's built-in computer-use tools. Fully standalone.",
            Providers.OpenRouter => "Pay per use with an OpenRouter key. Choose from many models (Claude, GPT, Gemini, Qwen…). Fully standalone.",
            Providers.Ollama => "Runs models on your own computer (or one in your network) with Ollama. Free and private: screenshots stay with you. " +
                                "Needs a model that can see images and use tools; local models click less accurately than large cloud models.",
            Providers.OpenWebUi => "Uses the models of your own Open WebUI server (local Ollama models or the APIs connected to it), with an Open WebUI API key. " +
                                   "Costs are only counted when the server reports them.",
            Providers.Compat => "Free tiers of Google Gemini, Groq, Mistral and GitHub Models, or any other OpenAI-compatible service. " +
                                "Free tiers have per-minute and per-day limits: DeskBot waits when asked to slow down, and a fallback model " +
                                "(below) can take over when the daily limit is reached. Several free tiers may use what you send, " +
                                "including screenshots, for training. For free AND private, use Ollama.",
            Providers.Codex => "Uses your ChatGPT subscription through OpenAI's official Codex program, which you sign in to yourself. Needs Codex installed on this PC. Counts toward your ChatGPT usage limits.",
            _ => "Uses your Claude subscription through Anthropic's official Claude Code program, which you sign in to yourself. Needs Claude Code installed on this PC. Counts toward your Claude usage limits.",
        };

        if (isCli)
        {
            _shownCliProvider = p;
            var (model, path) = _cliEdits.TryGetValue(p, out var v) ? v : ("", "");
            CliModelBox.Text = model;
            CliPathBox.Text = path;
            CliGroup.Header = p == Providers.Codex ? "Codex (ChatGPT)" : "Claude Code (Claude)";
            CliHint.Text = p == Providers.Codex
                ? "Install: needs Node.js; 'Install…' runs the official npm package @openai/codex. Sign in: choose 'Sign in with ChatGPT' in the window that opens."
                : "Install: 'Install…' runs Anthropic's official installer. Sign in: log in with your Claude account in the window that opens.";
            CliModelHint.Text = p == Providers.Codex
                ? "Leave empty to use Codex's default model, or enter a model name Codex supports."
                : "Leave empty for the default, or e.g. 'opus' or 'sonnet'.";
            CliStatus.Text = "Click 'Check' to see if it is installed and signed in.";
        }
        else
        {
            _shownCliProvider = null;
        }

        if (IsServer(p))
        {
            _shownServerProvider = p;
            var (url, model) = _serverEdits.TryGetValue(p, out var s) ? s : ("", "");
            var isOllama = p == Providers.Ollama;
            var isCompat = p == Providers.Compat;
            ServerGroup.Header = isOllama ? "Ollama server" : isCompat ? "Service" : "Open WebUI server";
            CompatPresetPanel.Visibility = isCompat ? Visibility.Visible : Visibility.Collapsed;
            ServerUrlBox.Text = url;
            ServerUrlHint.Text = isOllama
                ? $"Usually {BotConfig.DefaultOllamaUrl}. Use another computer's address to run the model there (screenshots are sent to it)."
                : $"The address you open Open WebUI on, e.g. {BotConfig.DefaultOpenWebUiUrl}. Screenshots are sent to this server.";
            if (isCompat) ShowCompatHints();
            ServerKeyGroup.Header = isCompat ? "API key" : "Open WebUI API key";
            ServerKeyGroup.Visibility = isOllama ? Visibility.Collapsed : Visibility.Visible;
            if (!isOllama) ShowServerKeyStatus(p);
            _serverModels = null; // another server or service: load its own models
            ServerModelBox.Text = model;
            ServerModelInfo.Text = isOllama
                ? "Click 'Choose model…' to see the installed models, which can see images and use tools, and their stars."
                : "Click 'Choose model…' to see the models available to your key, with stars to sort and filter on.";
            ServerModelHint.Text = isOllama
                ? "Install a model first, e.g. 'ollama pull qwen2.5vl:7b'. In Ollama's settings, set the context length to at least 32k; " +
                  "with the default size the instructions and screenshots get cut off and the model loses track."
                : isCompat
                    ? "DeskBot needs a model that accepts images and can use tools. Not every free model can; if a task fails at once, try another."
                    : "Choose a model that can see images and use tools. For an Ollama model behind Open WebUI, also raise its context length (at least 32k).";
        }
        else
        {
            _shownServerProvider = null;
        }
    }

    private void RememberServerEdits()
    {
        if (_shownServerProvider is not null) _serverEdits[_shownServerProvider] = (ServerUrlBox.Text, ServerModelBox.Text);
    }

    private void SaveModel_Click(object sender, RoutedEventArgs e)
    {
        var p = SelectedProvider;
        if (_shownCliProvider is not null) _cliEdits[_shownCliProvider] = (CliModelBox.Text, CliPathBox.Text);
        RememberServerEdits();

        if (p == Providers.Anthropic && ModelBox.Text.Trim().Length == 0) { MessageBox.Show("Choose a model.", "DeskBot"); return; }
        if (IsServer(p) && _serverEdits[p].Model.Trim().Length == 0)
        {
            MessageBox.Show("Choose a model (click 'Choose model…').", "DeskBot");
            return;
        }
        if (p == Providers.OpenRouter && OpenRouterModelBox.Text.Trim().Length == 0)
        {
            MessageBox.Show("Choose an OpenRouter model (click 'Choose model…').", "DeskBot");
            return;
        }

        _config.Provider = p;
        if (ModelBox.Text.Trim().Length > 0) _config.Model = ModelBox.Text.Trim();
        _config.Effort = (EffortBox.SelectedItem as ComboBoxItem)?.Content as string ?? "medium";
        _config.OpenRouterModel = OpenRouterModelBox.Text.Trim();
        (_config.CodexModel, _config.CodexPath) = Trimmed(_cliEdits[Providers.Codex]);
        (_config.ClaudeCodeModel, _config.ClaudeCodePath) = Trimmed(_cliEdits[Providers.ClaudeCode]);
        (_config.OllamaUrl, _config.OllamaModel) = Trimmed(_serverEdits[Providers.Ollama]);
        (_config.OpenWebUiUrl, _config.OpenWebUiModel) = Trimmed(_serverEdits[Providers.OpenWebUi]);
        var compatPreset = SelectedCompatPreset;
        var (compatUrl, compatModel) = Trimmed(_serverEdits[Providers.Compat]);
        _config.CompatPreset = compatPreset;
        // Keep following the preset's address unless the user typed another one.
        _config.CompatUrl = compatUrl.TrimEnd('/') == CompatPresets.Get(compatPreset).BaseUrl ? "" : compatUrl;
        _config.CompatModel = compatModel;
        _config.FallbackProvider = (FallbackProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        _config.FallbackModel = FallbackModelBox.Text.Trim();
        _config.Save(_home);

        if (KeyBox.Password.Trim().Length > 0) _secrets.Set(SecretStore.AnthropicKey, KeyBox.Password);
        if (OpenRouterKeyBox.Password.Trim().Length > 0) _secrets.Set(SecretStore.OpenRouterKey, OpenRouterKeyBox.Password);
        // The key box belongs to whatever the server panel shows now (Open WebUI, or the chosen free-tier service).
        if (ServerKeyBox.Password.Trim().Length > 0 && _shownServerProvider is Providers.OpenWebUi or Providers.Compat)
            _secrets.Set(ServerKeyName(_shownServerProvider), ServerKeyBox.Password);

        LoadModelTab();
        TestResult.Text = "Saved.";
        StatusText.Text = $"{Providers.Label(_config.Provider)} — {Providers.ModelOf(_config)}";

        static (string, string) Trimmed((string A, string B) v) => (v.A.Trim(), v.B.Trim().Trim('"'));
    }

    private async void TestModel_Click(object sender, RoutedEventArgs e)
    {
        var p = SelectedProvider;
        if (p is Providers.Codex or Providers.ClaudeCode) { CliCheck_Click(sender, e); return; }
        if (IsServer(p)) { await TestServerAsync(p); return; }

        string? key;
        string model;
        if (p == Providers.OpenRouter)
        {
            key = OpenRouterKeyBox.Password.Trim().Length > 0 ? OpenRouterKeyBox.Password.Trim() : _secrets.Get(SecretStore.OpenRouterKey);
            model = OpenRouterModelBox.Text.Trim();
            if (model.Length == 0) { TestResult.Text = "Choose a model first."; return; }
        }
        else
        {
            key = KeyBox.Password.Trim().Length > 0 ? KeyBox.Password.Trim() : _secrets.GetAnthropicKey();
            model = ModelBox.Text.Trim();
        }
        if (key is null) { TestResult.Text = "Enter an API key first."; return; }

        TestButton.IsEnabled = false;
        TestResult.Text = "Testing…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            TestResult.Text = p == Providers.OpenRouter
                ? await Task.Run(() => ChatCompletionsSession.TestConnectionAsync(ChatEndpoint.OpenRouter(key), model, cts.Token))
                : await Task.Run(() => ClaudeSession.TestConnectionAsync(key, model, cts.Token));
        }
        catch (Exception ex)
        {
            TestResult.Text = $"Failed: {ex.Message}";
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    private void RemoveKey_Click(object sender, RoutedEventArgs e)
    {
        var name = SelectedProvider switch
        {
            Providers.OpenRouter => SecretStore.OpenRouterKey,
            Providers.OpenWebUi => SecretStore.OpenWebUiKey,
            Providers.Compat => CompatPresets.KeyName(SelectedCompatPreset),
            _ => SecretStore.AnthropicKey,
        };
        if (MessageBox.Show("Remove the saved API key for this provider?", "DeskBot", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _secrets.Set(name, null);
        LoadModelTab();
    }

    // OpenRouter model list ------------------------------------------------

    /// <summary>The OpenRouter model list, loaded once per DeskBot session (it rarely changes).</summary>
    private List<ModelChoice>? _openRouterModels;

    /// <summary>
    /// Opens the model picker: a table with Smart / Fast / Price stars that can be sorted and filtered.
    /// Returns the chosen model, or null when cancelled.
    /// </summary>
    private (string Id, string Details)? PickModel(string provider, string title, IEnumerable<ModelChoice> models, string current)
    {
        var preset = SelectedCompatPreset;
        var picker = new ModelPickerWindow(title, models, id => ModelAdvice.IsRecommended(provider, preset, id), current) { Owner = this };
        return picker.ShowDialog() == true && picker.ChosenId is { } id ? (id, picker.ChosenDetails ?? "") : null;
    }

    private async void LoadModels_Click(object sender, RoutedEventArgs e)
    {
        LoadModelsButton.IsEnabled = false;
        try
        {
            if (_openRouterModels is null)
            {
                OpenRouterModelInfo.Text = "Loading models…";
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                _openRouterModels = await Task.Run(() => ModelCatalogs.OpenRouterAsync(cts.Token));
            }
            OpenRouterModelInfo.Text = $"{_openRouterModels.Count} models can see images and use tools.";
            if (PickModel(Providers.OpenRouter, "OpenRouter", _openRouterModels, OpenRouterModelBox.Text.Trim()) is { } chosen)
            {
                OpenRouterModelBox.Text = chosen.Id;
                OpenRouterModelInfo.Text = chosen.Details + " — click Save to use it.";
            }
        }
        catch (Exception ex)
        {
            OpenRouterModelInfo.Text = $"Could not load the list: {ex.Message}";
        }
        finally
        {
            LoadModelsButton.IsEnabled = true;
        }
    }

    /// <summary>The Claude models of the Anthropic API, in the same picker.</summary>
    private void ChooseClaudeModel_Click(object sender, RoutedEventArgs e)
    {
        var models = new[] { "claude-sonnet-5-5", "claude-opus-5-5", "claude-fable-5-2", "claude-haiku-5-5" }
            .Select(id =>
            {
                var price = AnthropicPricing.InputPrice(id);
                return new ModelChoice(id, $"{id}  —  ${price:0.##} per million input tokens") { Rating = ModelRating.Estimate(id, price) };
            });
        if (PickModel(Providers.Anthropic, "Anthropic (Claude)", models, ModelBox.Text.Trim()) is { } chosen)
            ModelBox.Text = chosen.Id;
    }

    // Ollama / Open WebUI ----------------------------------------------------

    /// <summary>The models of the server or free-tier service shown now (loaded when "Choose model…" is first clicked).</summary>
    private List<ModelChoice>? _serverModels;

    /// <summary>The address, key and model currently typed for Ollama / Open WebUI (falling back to the saved key).</summary>
    private (ChatEndpoint? Endpoint, string Model, string? Problem) ServerInput(string p)
    {
        var fallbackUrl = p switch
        {
            Providers.Ollama => BotConfig.DefaultOllamaUrl,
            Providers.Compat => CompatPresets.Get(SelectedCompatPreset).BaseUrl,
            _ => BotConfig.DefaultOpenWebUiUrl,
        };
        var url = BotConfig.CleanUrl(ServerUrlBox.Text, fallbackUrl);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return (null, "", "Enter a valid address, e.g. http://localhost:11434.");
        var model = ServerModelBox.Text.Trim();
        if (p == Providers.Ollama) return (ChatEndpoint.Ollama(url), model, null);

        var key = ServerKeyBox.Password.Trim().Length > 0 ? ServerKeyBox.Password.Trim() : _secrets.Get(ServerKeyName(p));
        if (p == Providers.Compat)
        {
            var preset = CompatPresets.Get(SelectedCompatPreset);
            return key is null && preset.Id != "other"
                ? (null, model, $"Enter your {preset.Name.Split(" — ")[0]} API key first.")
                : (ChatEndpoint.Compat(preset.Name.Split(" — ")[0], url, key), model, null);
        }
        return key is null
            ? (null, model, "Enter an Open WebUI API key first.")
            : (ChatEndpoint.OpenWebUi(url, key), model, null);
    }

    private async Task TestServerAsync(string p)
    {
        var (endpoint, model, problem) = ServerInput(p);
        if (problem is not null) { TestResult.Text = problem; return; }
        if (model.Length == 0) { TestResult.Text = "Choose a model first."; return; }

        TestButton.IsEnabled = false;
        TestResult.Text = p == Providers.Ollama ? "Testing… (the first answer can take a while: Ollama loads the model)" : "Testing…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            TestResult.Text = await Task.Run(() => ChatCompletionsSession.TestConnectionAsync(endpoint!, model, cts.Token));
        }
        catch (Exception ex)
        {
            TestResult.Text = $"Failed: {ex.Message}";
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    private async void LoadServerModels_Click(object sender, RoutedEventArgs e)
    {
        var p = SelectedProvider;
        var (endpoint, _, problem) = ServerInput(p);
        if (problem is not null) { ServerModelInfo.Text = problem; return; }

        LoadServerModelsButton.IsEnabled = false;
        try
        {
            if (_serverModels is null)
            {
                ServerModelInfo.Text = "Loading models…";
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var url = BotConfig.CleanUrl(ServerUrlBox.Text, p == Providers.Compat ? CompatPresets.Get(SelectedCompatPreset).BaseUrl : "");
                var compatPreset = SelectedCompatPreset;
                var loaded = p == Providers.Compat
                    ? await Task.Run(() => ModelCatalogs.CompatAsync(compatPreset, url, endpoint!.ApiKey, cts.Token))
                    : p == Providers.Ollama
                    ? await Task.Run(() => ModelCatalogs.OllamaAsync(url, cts.Token))
                    : await Task.Run(() => ModelCatalogs.OpenWebUiAsync(url, endpoint!.ApiKey!, cts.Token));
                if (SelectedProvider != p) return; // the user switched provider meanwhile
                _serverModels = loaded;
            }
            if (_serverModels.Count == 0)
            {
                ServerModelInfo.Text = p == Providers.Ollama
                    ? "No models installed. Install one first, e.g. 'ollama pull qwen2.5vl:7b'."
                    : "No models available to this key.";
                return;
            }
            ServerModelInfo.Text = $"{_serverModels.Count} models found.";
            var title = p switch
            {
                Providers.Ollama => "Ollama",
                Providers.Compat => CompatPresets.Get(SelectedCompatPreset).Name,
                _ => "Open WebUI",
            };
            if (PickModel(p, title, _serverModels, ServerModelBox.Text.Trim()) is { } chosen)
            {
                ServerModelBox.Text = chosen.Id;
                ServerModelInfo.Text = chosen.Details + " — click Save to use it.";
            }
        }
        catch (Exception ex)
        {
            ServerModelInfo.Text = $"Could not load the list: {ex.Message}";
        }
        finally
        {
            LoadServerModelsButton.IsEnabled = true;
        }
    }

    // Codex / Claude Code ----------------------------------------------------

    private string CliProgram => SelectedProvider == Providers.Codex ? CliTools.Codex : CliTools.ClaudeCode;

    private async void CliCheck_Click(object sender, RoutedEventArgs e)
    {
        CliCheckButton.IsEnabled = false;
        TestButton.IsEnabled = false;
        CliStatus.Text = "Checking…";
        try
        {
            var program = CliProgram;
            var path = CliPathBox.Text.Trim().Trim('"');
            CliStatus.Text = await Task.Run(() => CliTools.CheckAsync(program, path, CancellationToken.None));
        }
        catch (Exception ex)
        {
            CliStatus.Text = $"Check failed: {ex.Message}";
        }
        finally
        {
            CliCheckButton.IsEnabled = true;
            TestButton.IsEnabled = true;
        }
    }

    private void CliSignIn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CliTools.OpenSignIn(CliProgram, CliPathBox.Text.Trim().Trim('"'));
            CliStatus.Text = "Sign in in the window that opened, then click 'Check'.";
        }
        catch (Exception ex)
        {
            CliStatus.Text = ex.Message;
        }
    }

    private void CliInstall_Click(object sender, RoutedEventArgs e)
    {
        var name = SelectedProvider == Providers.Codex ? "Codex (OpenAI)" : "Claude Code (Anthropic)";
        if (MessageBox.Show($"This opens a window that installs {name} with its official installer, for your Windows account only.\n\nContinue?",
                "DeskBot", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            CliTools.OpenInstaller(CliProgram);
            CliStatus.Text = "When the installation window is done, click 'Sign in', then 'Check'.";
        }
        catch (Exception ex)
        {
            CliStatus.Text = $"Could not start the installer: {ex.Message}";
        }
    }

    /// <summary>What is missing before a task can start, or null when ready.</summary>
    private string? SetupProblem() => _config.Provider switch
    {
        Providers.Anthropic when _secrets.GetAnthropicKey() is null => "Enter your Anthropic API key on the Model tab first.",
        Providers.OpenRouter when _secrets.Get(SecretStore.OpenRouterKey) is null => "Enter your OpenRouter API key on the Model tab first.",
        Providers.OpenRouter when string.IsNullOrWhiteSpace(_config.OpenRouterModel) => "Choose an OpenRouter model on the Model tab first.",
        Providers.Ollama when string.IsNullOrWhiteSpace(_config.OllamaModel) => "Choose an Ollama model on the Model tab first.",
        Providers.OpenWebUi when _secrets.Get(SecretStore.OpenWebUiKey) is null => "Enter your Open WebUI API key on the Model tab first.",
        Providers.OpenWebUi when string.IsNullOrWhiteSpace(_config.OpenWebUiModel) => "Choose an Open WebUI model on the Model tab first.",
        Providers.Compat when CompatPresets.Get(_config.CompatPreset).Id != "other" &&
                              _secrets.Get(CompatPresets.KeyName(_config.CompatPreset)) is null =>
            $"Enter your {CompatPresets.Get(_config.CompatPreset).Name.Split(" — ")[0]} API key on the Model tab first.",
        Providers.Compat when string.IsNullOrWhiteSpace(_config.CompatModel) => "Choose a model on the Model tab first.",
        Providers.Codex when CliTools.Locate(CliTools.Codex, _config.CodexPath) is null => "Codex is not installed. Install it on the Model tab first.",
        Providers.ClaudeCode when CliTools.Locate(CliTools.ClaudeCode, _config.ClaudeCodePath) is null => "Claude Code is not installed. Install it on the Model tab first.",
        _ => null,
    };

    // ------------------------------------------------------------------ Memory & docs tab

    private void RefreshFiles(bool keepSelection = false)
    {
        var selected = keepSelection ? _openFile : null;
        _ignoreFileSelection = true;
        FilesList.Items.Clear();
        foreach (var f in _home.ListEditableFiles()) FilesList.Items.Add(f);
        if (selected is not null && FilesList.Items.Contains(selected)) FilesList.SelectedItem = selected;
        _ignoreFileSelection = false;
    }

    private void RefreshFiles_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        RefreshFiles(keepSelection: true);
        if (_openFile is not null) OpenFile(_openFile);
    }

    private void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ignoreFileSelection || FilesList.SelectedItem is not string rel) return;
        if (rel == _openFile) return;
        if (!ConfirmDiscard())
        {
            _ignoreFileSelection = true;
            FilesList.SelectedItem = _openFile;
            _ignoreFileSelection = false;
            return;
        }
        OpenFile(rel);
    }

    private void OpenFile(string rel)
    {
        var path = _home.ResolveInside(rel);
        if (!File.Exists(path)) { RefreshFiles(); return; }
        _loadingEditor = true;
        EditorBox.Text = File.ReadAllText(path);
        _loadingEditor = false;
        EditorBox.IsEnabled = true;
        _openFile = rel;
        SetDirty(false);
    }

    private void EditorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loadingEditor && _openFile is not null) SetDirty(true);
    }

    private void SetDirty(bool dirty)
    {
        _dirty = dirty;
        SaveFileButton.IsEnabled = dirty;
        EditorTitle.Text = _openFile is null ? "" : _openFile + (dirty ? "  (not saved)" : "");
    }

    private void SaveFile_Click(object sender, RoutedEventArgs e)
    {
        if (_openFile is null) return;
        File.WriteAllText(_home.ResolveInside(_openFile), EditorBox.Text, new UTF8Encoding(false));
        SetDirty(false);
        if (string.Equals(_openFile, "config.json", StringComparison.OrdinalIgnoreCase))
        {
            _config = BotConfig.Load(_home, out var warning);
            if (warning is not null) MessageBox.Show(warning, "DeskBot", MessageBoxButton.OK, MessageBoxImage.Warning);
            LoadModelTab();
            LoadSettingsTab();
            RegisterStopHotkey();
            LoadObserveSettings();
            RegisterObserveHotkey();
            UpdateObserveUi();
            UpdateModeText();
            // Everything that kept the old settings object gets the new one.
            _chat.UseConfig(_config);
            _apiChat.UseConfig(_config);
            _ = RestartApiAsync();
        }
    }

    private void NewFile_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        var dialog = new AskWindow("New file",
            "File name inside .bot, for example:\n  memory/outlook.md\n  skills/weekly-report.md\n  instructions/style.md",
            allowEmpty: false) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var rel = dialog.Answer!.Trim().Replace('/', Path.DirectorySeparatorChar);
        if (!rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && !rel.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            rel += ".md";
        try
        {
            var path = _home.ResolveInside(rel);
            if (File.Exists(path)) { MessageBox.Show("That file already exists.", "DeskBot"); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"# {Path.GetFileNameWithoutExtension(path)}\n\n", new UTF8Encoding(false));
            rel = Path.GetRelativePath(_home.Root, path);
            RefreshFiles();
            FilesList.SelectedItem = rel;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not create the file: {ex.Message}", "DeskBot");
        }
    }

    private void DeleteFile_Click(object sender, RoutedEventArgs e)
    {
        if (_openFile is null) return;
        if (string.Equals(_openFile, "config.json", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("config.json can't be deleted here.", "DeskBot");
            return;
        }
        if (MessageBox.Show($"Delete {_openFile}?", "DeskBot", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        File.Delete(_home.ResolveInside(_openFile));
        _openFile = null;
        _loadingEditor = true;
        EditorBox.Text = "";
        _loadingEditor = false;
        EditorBox.IsEnabled = false;
        SetDirty(false);
        RefreshFiles();
    }

    private void OpenBotFolder_Click(object sender, RoutedEventArgs e) => OpenInExplorer(_home.Root);

    /// <summary>Returns false when the user wants to keep editing unsaved changes.</summary>
    private bool ConfirmDiscard()
    {
        if (!_dirty || _openFile is null) return true;
        var answer = MessageBox.Show($"Save changes to {_openFile}?", "DeskBot", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return false;
        if (answer == MessageBoxResult.Yes) SaveFile_Click(this, new RoutedEventArgs());
        else SetDirty(false);
        return true;
    }

    // ------------------------------------------------------------------ Settings tab

    private void LoadSettingsTab()
    {
        ModeConfirmEach.IsChecked = _config.SafetyMode == SafetyMode.ConfirmEach;
        ModeConfirmKeyboard.IsChecked = _config.SafetyMode == SafetyMode.ConfirmKeyboard;
        ModeAutonomous.IsChecked = _config.SafetyMode == SafetyMode.Autonomous;
        BlockedBox.Text = string.Join(Environment.NewLine, _config.BlockedProcesses);
        HotkeyBox.Text = _config.StopHotkey;
        MaxStepsBox.Text = _config.MaxSteps.ToString();
        DelayBox.Text = _config.ActionDelayMs.ToString();
        ShotSizeBox.Text = _config.ScreenshotMaxLongEdge.ToString();
        RetentionBox.Text = _config.LogRetentionDays.ToString();
        LearningCheck.IsChecked = _config.AllowLearning;
        MinimizeCheck.IsChecked = _config.MinimizeWhileRunning;
        ScreenshotsCheck.IsChecked = _config.SaveScreenshots;
        CloseToTrayCheck.IsChecked = _config.CloseToTray;
        StartMinimizedCheck.IsChecked = _config.StartMinimized;
        AutostartCheck.IsChecked = Autostart.IsEnabled(_home);
        PrivacyCheck.IsChecked = _config.PrivacyMode;
        ShareCheck.IsChecked = _config.ShareWithUser;
        AvatarCheck.IsChecked = _config.ShowAvatar;
        AllScreensCheck.IsChecked = _config.UseAllScreens;
        SnapClicksCheck.IsChecked = _config.SnapClicks;
        ElementMarksCheck.IsChecked = _config.ElementMarks;
        VerifyTargetsCheck.IsChecked = _config.VerifyClickTargets;
        CalibrateCheck.IsChecked = _config.CalibrateModels;
        CloseupsCheck.IsChecked = _config.PointerCloseups;
        RestApiCheck.IsChecked = _config.RestApiEnabled;
        McpCheck.IsChecked = _config.McpEnabled;
        ApiPortBox.Text = _config.ApiPort.ToString();
        AllScreensCheck.ToolTip = $"Screens found: {ScreenCapture.DescribeScreens()}";
        PrivateBrowserCheck.IsChecked = _config.BrowserPrivateMode;
        CookieCheck.IsChecked = _config.HandleCookieBanners;
        foreach (ComboBoxItem item in CookieChoiceBox.Items)
            if ((string)item.Tag == _config.CookieChoice) CookieChoiceBox.SelectedItem = item;
        IdleBox.Text = _config.UserIdleSeconds.ToString();
        TaskBudgetBox.Text = _config.TaskBudgetUsd.ToString(System.Globalization.CultureInfo.CurrentCulture);
        DailyBudgetBox.Text = _config.DailyBudgetUsd.ToString(System.Globalization.CultureInfo.CurrentCulture);
        MonthlyBudgetBox.Text = _config.MonthlyBudgetUsd.ToString(System.Globalization.CultureInfo.CurrentCulture);
        AutoUpdateCheck.IsChecked = _config.AutoUpdate;
        UpdateRepoBox.Text = _config.UpdateRepo;
        GitHubTokenBox.Password = "";
        GitHubTokenStatus.Text = _secrets.Has(SecretStore.GitHubToken) ? "A token is saved." : "No token saved.";
        UpdateStatus.Text = $"This is DeskBot {Updater.CurrentVersion}.";
        ShowKeyProtection();
    }

    private void ShowKeyProtection()
    {
        var withPassword = _secrets.IsPasswordProtected;
        KeyProtectionText.Text = withPassword
            ? "Now: 🔒 protected with your own password (asked at every start)."
            : "Now: encrypted for your Windows account (nothing to type).";
        SwitchProtectionButton.Content = withPassword ? "Switch to Windows account…" : "Switch to my own password…";
        ChangePasswordButton.Visibility = withPassword ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Converts secrets.dat between the two protections, both ways. The keys themselves stay the same.</summary>
    private async void SwitchProtection_Click(object sender, RoutedEventArgs e)
    {
        if (!_secrets.IsPasswordProtected)
        {
            await SetNewPasswordAsync("Your API keys are now protected with your own password. DeskBot asks for it at the next start.");
            return;
        }

        if (new CurrentPasswordWindow(_secrets,
                "To switch back to your Windows account, confirm the current password first.") { Owner = this }.ShowDialog() != true) return;
        try
        {
            _secrets.SetPassword(null);
            SettingsResult.Text = "Switched: your API keys are encrypted for your Windows account again. No password is asked at start.";
        }
        catch (Exception ex)
        {
            SettingsResult.Text = $"Could not switch: {ex.Message}";
        }
        ShowKeyProtection();
    }

    private async void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        if (new CurrentPasswordWindow(_secrets, "To set a new password, confirm the current one first.") { Owner = this }.ShowDialog() != true) return;
        await SetNewPasswordAsync("Your password was changed. Use the new one at the next start.");
    }

    private async Task SetNewPasswordAsync(string doneText)
    {
        var dialog = new SetPasswordWindow { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Password is not { } password) return;
        SwitchProtectionButton.IsEnabled = ChangePasswordButton.IsEnabled = false;
        SettingsResult.Text = "Encrypting the keys with your password…";
        try
        {
            await Task.Run(() => _secrets.SetPassword(password)); // deriving the key takes a moment
            SettingsResult.Text = doneText;
        }
        catch (Exception ex)
        {
            SettingsResult.Text = $"Could not set the password: {ex.Message}";
        }
        finally
        {
            SwitchProtectionButton.IsEnabled = ChangePasswordButton.IsEnabled = true;
            ShowKeyProtection();
        }
    }

    /// <summary>"Check now": looks for a newer release and offers to install it (DeskBot restarts).</summary>
    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        var repo = UpdateRepoBox.Text.Trim().Trim('/');
        if (repo.Length == 0) repo = BotConfig.DefaultUpdateRepo;
        var token = GitHubTokenBox.Password.Trim().Length > 0 ? GitHubTokenBox.Password.Trim() : _secrets.Get(SecretStore.GitHubToken);

        CheckUpdateButton.IsEnabled = false;
        UpdateStatus.Text = "Checking…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var update = await Task.Run(() => Updater.CheckAsync(repo, token, cts.Token));
            if (update is null) { UpdateStatus.Text = $"DeskBot {Updater.CurrentVersion} is the newest version."; return; }

            UpdateStatus.Text = $"{update.Tag} is available.";
            // Install through the same routine as the Update button: it keeps the password (handoff), stops and later
            // resumes a running task, and guards against two updates at once.
            UpdateNow_Click(sender, e);
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = $"Update failed: {ex.Message}";
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Shows what the running task cost so far and the month total, on the Run tab and under the avatar.
    /// Turns orange from 80% of the task or month limit.
    /// </summary>
    private void ShowCosts(decimal taskCost, bool known)
    {
        var p = _config.Provider;
        var month = _usage.SpentThisMonth();
        var task = Providers.IsSubscription(p) ? "Subscription"
            : p == Providers.Ollama ? "Free (local)"
            : !known && taskCost == 0 ? "Cost not reported"
            : $"This task {(known ? "" : "≥ ")}{UsageTracker.Money(taskCost)}";
        var monthText = $"Month {UsageTracker.Money(month)}" +
                        (_config.MonthlyBudgetUsd > 0 ? $" / {UsageTracker.Money(_config.MonthlyBudgetUsd)}" : "");
        var warn = (_config.TaskBudgetUsd > 0 && taskCost >= _config.TaskBudgetUsd * 0.8m) ||
                   (_config.MonthlyBudgetUsd > 0 && month >= _config.MonthlyBudgetUsd * 0.8m);

        CostText.Text = Providers.IsSubscription(p)
            ? $"This task uses your subscription (no cost per step).  ·  API costs this month: {UsageTracker.Money(month)}"
            : $"{task}" + (_config.TaskBudgetUsd > 0 && Providers.IsPayPerUse(p) ? $" of max {UsageTracker.Money(_config.TaskBudgetUsd)}" : "") +
              $"  ·  this month: {UsageTracker.Money(month)}";
        if (_config.ShowAvatar) _avatar.SetCosts(task, monthText, warn);
    }

    private void UpdateSpendText()
    {
        var today = _usage.SpentToday();
        var month = _usage.SpentThisMonth();
        SpendText.Text = $"Spent today: {UsageTracker.Money(today)}  ·  this month: {UsageTracker.Money(month)}";
        if (_runCts is null)
            CostText.Text = $"API costs today: {UsageTracker.Money(today)}  ·  this month: {UsageTracker.Money(month)}";
    }

    /// <summary>Accepts "2,50" and "2.50" (Dutch and English notation).</summary>
    private static bool TryParseMoney(string text, out decimal value)
    {
        text = text.Trim().TrimStart('$', '€').Trim();
        if (text.Length == 0) { value = 0; return true; }
        return decimal.TryParse(text.Replace(',', '.'), System.Globalization.NumberStyles.Number,
                                System.Globalization.CultureInfo.InvariantCulture, out value) && value >= 0;
    }

    private void ForgetCalibration_Click(object sender, RoutedEventArgs e)
    {
        Calibration.ForgetAll(_home);
        SettingsResult.Text = "Aim measurements forgotten: each model is measured again at its next task.";
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(MaxStepsBox.Text, out var maxSteps) ||
            !int.TryParse(DelayBox.Text, out var delay) ||
            !int.TryParse(ShotSizeBox.Text, out var shotSize) ||
            !int.TryParse(RetentionBox.Text, out var retention) ||
            !int.TryParse(IdleBox.Text, out var idleSeconds))
        {
            SettingsResult.Text = "Please enter whole numbers in the Agent fields.";
            return;
        }
        if (!int.TryParse(ApiPortBox.Text, out var apiPort) || apiPort is < 1024 or > 65535)
        {
            SettingsResult.Text = "Please enter a port between 1024 and 65535 for the API.";
            return;
        }
        if (!TryParseMoney(TaskBudgetBox.Text, out var taskBudget) ||
            !TryParseMoney(DailyBudgetBox.Text, out var dailyBudget) ||
            !TryParseMoney(MonthlyBudgetBox.Text, out var monthlyBudget))
        {
            SettingsResult.Text = "Please enter amounts like 2 or 2.50 in the spending limits (0 = no limit).";
            return;
        }
        try
        {
            KeyMap.ParseHotkey(HotkeyBox.Text);
        }
        catch (ArgumentException ex)
        {
            SettingsResult.Text = ex.Message;
            return;
        }

        _config.SafetyMode = ModeAutonomous.IsChecked == true ? SafetyMode.Autonomous
            : ModeConfirmKeyboard.IsChecked == true ? SafetyMode.ConfirmKeyboard
            : SafetyMode.ConfirmEach;
        _config.BlockedProcesses = BlockedBox.Text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!_config.BlockedProcesses.Contains("DeskBot", StringComparer.OrdinalIgnoreCase))
            _config.BlockedProcesses.Insert(0, "DeskBot");
        _config.StopHotkey = HotkeyBox.Text.Trim();
        _config.MaxSteps = maxSteps;
        _config.ActionDelayMs = delay;
        _config.ScreenshotMaxLongEdge = shotSize;
        _config.LogRetentionDays = retention;
        _config.AllowLearning = LearningCheck.IsChecked == true;
        _config.MinimizeWhileRunning = MinimizeCheck.IsChecked == true;
        _config.SaveScreenshots = ScreenshotsCheck.IsChecked == true;
        _config.CloseToTray = CloseToTrayCheck.IsChecked == true;
        _config.StartMinimized = StartMinimizedCheck.IsChecked == true;
        _config.ShareWithUser = ShareCheck.IsChecked == true;
        _config.ShowAvatar = AvatarCheck.IsChecked == true;
        _config.UseAllScreens = AllScreensCheck.IsChecked == true;
        _config.SnapClicks = SnapClicksCheck.IsChecked == true;
        _config.ElementMarks = ElementMarksCheck.IsChecked == true;
        _config.VerifyClickTargets = VerifyTargetsCheck.IsChecked == true;
        _config.CalibrateModels = CalibrateCheck.IsChecked == true;
        _config.PointerCloseups = CloseupsCheck.IsChecked == true;
        _config.BrowserPrivateMode = PrivateBrowserCheck.IsChecked == true;
        _config.HandleCookieBanners = CookieCheck.IsChecked == true;
        _config.CookieChoice = (CookieChoiceBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "reject";
        _config.UserIdleSeconds = idleSeconds;
        _config.TaskBudgetUsd = taskBudget;
        _config.DailyBudgetUsd = dailyBudget;
        _config.MonthlyBudgetUsd = monthlyBudget;
        _config.AutoUpdate = AutoUpdateCheck.IsChecked == true;
        _config.UpdateRepo = UpdateRepoBox.Text;
        if (GitHubTokenBox.Password.Trim().Length > 0) _secrets.Set(SecretStore.GitHubToken, GitHubTokenBox.Password);
        var apiChanged = _config.RestApiEnabled != (RestApiCheck.IsChecked == true) || _config.McpEnabled != (McpCheck.IsChecked == true) || _config.ApiPort != apiPort;
        _config.RestApiEnabled = RestApiCheck.IsChecked == true;
        _config.McpEnabled = McpCheck.IsChecked == true;
        _config.ApiPort = apiPort;
        var privacyTurnedOn = PrivacyCheck.IsChecked == true && !_config.PrivacyMode;
        _config.PrivacyMode = PrivacyCheck.IsChecked == true;
        _config.Save(_home);
        if (apiChanged) _ = RestartApiAsync();

        if (privacyTurnedOn)
        {
            if (MessageBox.Show("Privacy mode is on. Also delete all screenshots that were saved before?", "DeskBot",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                var deleted = _home.DeleteScreenshots();
                MessageBox.Show($"{deleted} screenshot(s) deleted.", "DeskBot");
            }
            _home.CleanupOldLogs(_config.EffectiveRetentionDays);
            RefreshRuns();
        }

        try { Autostart.Set(_home, AutostartCheck.IsChecked == true); }
        catch (Exception ex) { SettingsResult.Text = $"Saved, but autostart could not be changed: {ex.Message}"; return; }

        RegisterStopHotkey();
        LoadSettingsTab(); // show normalized values
        UpdateModeText();
        SettingsResult.Text = _hotkeyRegistered
            ? "Saved."
            : $"Saved, but the hotkey {_config.StopHotkey} is used by another program. Choose another one.";
    }

    private void UpdateModeText()
    {
        ModeText.Text = _config.SafetyMode switch
        {
            SafetyMode.ConfirmEach => "Safety: ask before every action",
            SafetyMode.ConfirmKeyboard => "Safety: ask before typing",
            _ => "Safety: autonomous",
        };
        ShowRunOptions();
    }

    // ------------------------------------------------------------------ Run tab: autonomous and administrator mode

    private bool _loadingRunOptions;

    /// <summary>Shows the "Run autonomously" tick and the administrator choice as they are now.</summary>
    private void ShowRunOptions()
    {
        _loadingRunOptions = true;
        AutonomousCheck.IsChecked = _config.SafetyMode == SafetyMode.Autonomous;
        AdminModeBox.SelectedIndex = _config.RunAsAdmin ? 1 : 0;
        foreach (ComboBoxItem item in ThoroughnessBox.Items)
            if ((string)item.Tag == _config.Thoroughness) ThoroughnessBox.SelectedItem = item;
        _loadingRunOptions = false;

        var elevated = Native.IsSelfElevated;
        AdminStatusText.Text = elevated
            ? "DeskBot runs as administrator: it can also use programs that run as administrator. UAC prompts always need your own click."
            : _config.RunAsAdmin
                ? "Windows did not give administrator rights at this start, so DeskBot runs as a normal user. It asks again at the next start."
                : "DeskBot runs as a normal user. It avoids administrator windows; when a step needs admin rights, it asks you to do that step.";
        AdminStatusText.Foreground = new System.Windows.Media.SolidColorBrush(elevated
            ? System.Windows.Media.Color.FromRgb(0xB0, 0x5A, 0x00) : System.Windows.Media.Color.FromRgb(0x55, 0x55, 0x55));
    }

    private void AutonomousCheck_Click(object sender, RoutedEventArgs e)
    {
        if (AutonomousCheck.IsChecked == true)
        {
            if (MessageBox.Show(
                    "Let DeskBot work on its own?\n\nIt will no longer ask before each action. It still asks before irreversible or " +
                    $"outward-facing steps (sending, deleting, buying, submitting). Keep an eye on it: {_config.StopHotkey} stops it at any time.",
                    "Run autonomously", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                ShowRunOptions();
                return;
            }
            if (_config.SafetyMode != SafetyMode.Autonomous) _config.SafetyModeBeforeAutonomous = _config.SafetyMode;
            _config.SafetyMode = SafetyMode.Autonomous;
        }
        else
        {
            _config.SafetyMode = _config.SafetyModeBeforeAutonomous == SafetyMode.Autonomous
                ? SafetyMode.ConfirmEach : _config.SafetyModeBeforeAutonomous;
        }
        _config.Save(_home);
        LoadSettingsTab();     // the safety-mode choice on the Settings tab follows
        UpdateModeText();
        if (_runCts is not null)
            AddLog($"{DateTime.Now:HH:mm:ss}  Safety mode changed to {_config.SafetyMode}; it applies from the next action.");
    }

    /// <summary>How much the agent looks around before acting; applies from the next task (or the next continue).</summary>
    private void ThoroughnessBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingRunOptions || !IsInitialized || ThoroughnessBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        if (value == _config.Thoroughness) return;
        _config.Thoroughness = value;
        _config.Save(_home);
        if (_runCts is not null) AddLog($"{DateTime.Now:HH:mm:ss}  Thoroughness set to {value}; it applies from the next task.");
    }

    private void AdminModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingRunOptions || !IsInitialized) return;
        var wantAdmin = AdminModeBox.SelectedIndex == 1;
        if (wantAdmin == _config.RunAsAdmin) return;
        if (_runCts is not null)
        {
            MessageBox.Show("Change this when no task is running: DeskBot has to restart for it.", "DeskBot");
            ShowRunOptions();
            return;
        }

        var app = (App)Application.Current;
        if (wantAdmin)
        {
            if (Native.IsSelfElevated)
            {
                _config.RunAsAdmin = true;
                _config.Save(_home);
                ShowRunOptions();
                return;
            }
            if (MessageBox.Show(
                    "Restart DeskBot as administrator?\n\nWindows asks for permission now and at every next start. DeskBot can then also " +
                    "use programs that run as administrator, so its mistakes can do more damage. UAC prompts still need your own click.",
                    "Run as administrator", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                ShowRunOptions();
                return;
            }
            _config.RunAsAdmin = true;
            _config.Save(_home);
            if (!app.TryRestart(elevated: true, [], Shutdown))
            {
                _config.RunAsAdmin = false; // Windows said no: stay as we were
                _config.Save(_home);
                ShowRunOptions();
                StatusText.Text = "Windows did not give administrator rights. DeskBot keeps running as a normal user.";
            }
            return;
        }

        _config.RunAsAdmin = false;
        _config.Save(_home);
        ShowRunOptions();
        if (Native.IsSelfElevated &&
            MessageBox.Show("Restart DeskBot now as a normal user? Until it restarts, it keeps its administrator rights.",
                "DeskBot", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            app.TryRestart(elevated: false, [], Shutdown);
        }
        else if (Native.IsSelfElevated)
        {
            AdminStatusText.Text = "Still running as administrator until DeskBot restarts; after that it runs as a normal user.";
        }
    }

    // ------------------------------------------------------------------ Logs tab

    private void RefreshRuns()
    {
        RunsList.Items.Clear();
        if (!Directory.Exists(_home.LogsDir)) return;
        var runs = Directory.EnumerateDirectories(_home.LogsDir)
            .SelectMany(day => Directory.EnumerateDirectories(day))
            .Select(dir => Path.GetRelativePath(_home.LogsDir, dir))
            .OrderByDescending(r => r, StringComparer.Ordinal);
        foreach (var r in runs) RunsList.Items.Add(r);
    }

    private void RefreshRuns_Click(object sender, RoutedEventArgs e) => RefreshRuns();

    private void RunsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RunsList.SelectedItem is not string rel) { RunLogBox.Text = ""; return; }
        var file = Path.Combine(_home.LogsDir, rel, "run.log");
        RunLogBox.Text = File.Exists(file) ? File.ReadAllText(file) : "(no log)";
    }

    private void OpenRunFolder_Click(object sender, RoutedEventArgs e) =>
        OpenInExplorer(RunsList.SelectedItem is string rel ? Path.Combine(_home.LogsDir, rel) : _home.LogsDir);

    // ------------------------------------------------------------------ Hotkey, tray, closing

    private void RegisterStopHotkey()
    {
        if (_hotkeyRegistered) Native.UnregisterHotKey(_hwnd, StopHotkeyId);
        _hotkeyRegistered = false;
        try
        {
            var (mods, vk) = KeyMap.ParseHotkey(_config.StopHotkey);
            _hotkeyRegistered = Native.RegisterHotKey(_hwnd, StopHotkeyId, mods | Native.MOD_NOREPEAT, vk);
        }
        catch (ArgumentException) { }
        HotkeyText.Text = _hotkeyRegistered
            ? $"Emergency stop: {_config.StopHotkey}"
            : $"Stop hotkey {_config.StopHotkey} unavailable — use the Stop button or tray menu";
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY && wParam.ToInt32() == StopHotkeyId)
        {
            StopRun();
            handled = true;
        }
        else if (msg == Native.WM_HOTKEY && wParam.ToInt32() == ObserveHotkeyId)
        {
            ToggleObserving();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_exiting) return;
        if (_config.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _tray.Notify("DeskBot is still running", "Use the tray icon to open it again or to exit.");
                _trayHintShown = true;
            }
            return;
        }
        if (!ConfirmExit()) { e.Cancel = true; return; }
        Shutdown();
    }

    private void ExitApp()
    {
        if (!ConfirmExit()) return;
        _exiting = true;
        Shutdown();
        Close();
    }

    private bool ConfirmExit()
    {
        if (_dirty && !ConfirmDiscard()) return false;
        if (_runCts is null) return true;
        if (MessageBox.Show("A task is running. Stop it and exit?", "DeskBot", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            return false;
        _runCts.Cancel();
        return true;
    }

    private void Shutdown()
    {
        _exiting = true;
        if (_api is not null) { _ = _api.DisposeAsync(); _api = null; } // free the port for the next DeskBot (e.g. after an update)
        if (_hotkeyRegistered) Native.UnregisterHotKey(_hwnd, StopHotkeyId);
        _overlay.Close();
        _pointer.Close();
        _avatar.Close();
        UserActivityMonitor.Instance.Dispose();
        ShutdownObserve();
        _tray.Dispose();
        Application.Current.Shutdown();
    }

    // ------------------------------------------------------------------ helpers

    private static void SelectComboText(ComboBox box, string text)
    {
        foreach (var item in box.Items)
            if (item is ComboBoxItem { Content: string s } && s == text) { box.SelectedItem = item; return; }
        box.SelectedIndex = 1;
    }

    private static void OpenInExplorer(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch { /* ignore */ }
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
