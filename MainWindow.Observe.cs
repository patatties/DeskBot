using System.IO;
using System.Windows;
using System.Windows.Controls;
using DeskBot.Agent;
using DeskBot.Core;

namespace DeskBot;

/// <summary>The Observe page: observe mode on/off, its settings, the files it writes and a live view of what it records.</summary>
public partial class MainWindow
{
    private const int ObserveHotkeyId = 0xB08;
    private const int MaxLiveLines = 300;

    private ActivityRecorder? _recorder;
    private ObserveSummarizer? _summarizer;
    private CancellationTokenSource? _observeLoopCts;
    private bool _observeHotkeyRegistered;

    private static readonly (string Id, string Label)[] ObserveProviderChoices =
    [
        ("", "Same as the main model (AI model page)"),
        (Providers.Anthropic, Providers.Label(Providers.Anthropic)),
        (Providers.OpenRouter, Providers.Label(Providers.OpenRouter)),
        (Providers.Ollama, Providers.Label(Providers.Ollama) + " — stays on this computer"),
        (Providers.OpenWebUi, Providers.Label(Providers.OpenWebUi)),
        (Providers.Compat, Providers.Label(Providers.Compat)),
        (Providers.ClaudeCode, Providers.Label(Providers.ClaudeCode)),
        (Providers.Codex, Providers.Label(Providers.Codex)),
    ];

    private void InitObserve()
    {
        _recorder = new ActivityRecorder(_home);
        _recorder.Recorded += e => Dispatcher.BeginInvoke(() => AddLiveLine(e.Line));
        _summarizer = new ObserveSummarizer(_home, _secrets, _usage);
        _summarizer.Status += s => Dispatcher.BeginInvoke(() => ObserveSummaryStatus.Text = s);
        _recorder.DeleteOldRaw(_config.EffectiveObserveRawDays);

        foreach (var (id, label) in ObserveProviderChoices) ObserveProviderBox.Items.Add(new ComboBoxItem { Content = label, Tag = id });
        LoadObserveSettings();
        RegisterObserveHotkey();
        RefreshObserveFiles();
        UpdateObserveUi();

        // Show today's recorded events in the live view, so it is clear what was picked up before DeskBot restarted.
        foreach (var e in ActivityRecorder.ReadDay(_recorder.RawDir, DateTime.Today).TakeLast(100)) AddLiveLine(e.Line);

        if (_config.ObserveAutoStart) StartObserving(quiet: true);
    }

    private void LoadObserveSettings()
    {
        ObserveAutoStartCheck.IsChecked = _config.ObserveAutoStart;
        ObserveHotkeyBox.Text = _config.ObserveHotkey;
        ObserveMinutesBox.Text = _config.ObserveSummaryMinutes.ToString();
        ObserveRawDaysBox.Text = _config.ObserveRawDays.ToString();
        ObserveModelBox.Text = _config.ObserveModel;
        ObserveExcludedBox.Text = string.Join(Environment.NewLine, _config.ObserveExcludedProcesses);
        ObserveTitleWordsBox.Text = string.Join(Environment.NewLine, _config.ObserveExcludedTitleWords);
        ObserveProviderBox.SelectedItem = ObserveProviderBox.Items.Cast<ComboBoxItem>()
            .FirstOrDefault(i => (string)i.Tag == _config.ObserveProvider) ?? ObserveProviderBox.Items[0];
        _recorder?.SetExclusions(_config.ObserveExcludedProcesses, _config.ObserveExcludedTitleWords);
    }

    private void ObserveSave_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(ObserveMinutesBox.Text.Trim(), out var minutes) || !int.TryParse(ObserveRawDaysBox.Text.Trim(), out var days))
        {
            ObserveSaveResult.Text = "Minutes and days must be whole numbers.";
            return;
        }
        var hotkey = ObserveHotkeyBox.Text.Trim();
        if (hotkey.Length > 0)
        {
            try { KeyMap.ParseHotkey(hotkey); }
            catch (ArgumentException) { ObserveSaveResult.Text = $"'{hotkey}' is not a hotkey DeskBot understands (e.g. Ctrl+Alt+O)."; return; }
        }

        _config.ObserveAutoStart = ObserveAutoStartCheck.IsChecked == true;
        _config.ObserveHotkey = hotkey;
        _config.ObserveSummaryMinutes = minutes;
        _config.ObserveRawDays = days;
        _config.ObserveProvider = (ObserveProviderBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        _config.ObserveModel = ObserveModelBox.Text.Trim();
        _config.ObserveExcludedProcesses = Lines(ObserveExcludedBox.Text);
        _config.ObserveExcludedTitleWords = Lines(ObserveTitleWordsBox.Text);
        _config.Save(_home);
        LoadObserveSettings(); // shows the clamped values
        RegisterObserveHotkey();
        _recorder?.DeleteOldRaw(_config.EffectiveObserveRawDays);
        if (_recorder?.IsRunning == true) RestartObserveLoop();
        ObserveSaveResult.Text = $"Saved at {DateTime.Now:HH:mm}.";
        ObserveSummaryStatus.Text = "";
        UpdateObserveUi();

        static List<string> Lines(string text) =>
            text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
    }

    private void ObserveToggle_Click(object sender, RoutedEventArgs e) => ToggleObserving();

    private void ToggleObserving()
    {
        if (_recorder?.IsRunning == true) StopObserving();
        else StartObserving(quiet: false);
    }

    private void StartObserving(bool quiet)
    {
        if (_recorder is null || _recorder.IsRunning) return;
        _recorder.SetExclusions(_config.ObserveExcludedProcesses, _config.ObserveExcludedTitleWords);
        _recorder.SuspendedForTask = _runCts is not null;
        _recorder.Start();
        RestartObserveLoop();
        UpdateObserveUi();
        if (!quiet && !IsVisible)
            _tray.Notify("DeskBot is observing", $"It records how you work, never what you type. {HotkeyHint()}");
    }

    private void StopObserving()
    {
        if (_recorder is null || !_recorder.IsRunning) return;
        _recorder.Stop();
        _observeLoopCts?.Cancel();
        _observeLoopCts = null;
        UpdateObserveUi();
        if (!IsVisible) _tray.Notify("DeskBot stopped observing", "Nothing is recorded any more.");
        _ = Task.Run(() => SummarizeObservedAsync(force: true)); // write the journal for the last part
    }

    /// <summary>While observing: writes the journal every few minutes (and catches up on earlier days).</summary>
    private void RestartObserveLoop()
    {
        _observeLoopCts?.Cancel();
        var cts = _observeLoopCts = new CancellationTokenSource();
        var interval = TimeSpan.FromMinutes(_config.ObserveSummaryMinutes);
        _ = Task.Run(async () =>
        {
            try
            {
                await SummarizeObservedAsync(force: false); // catch up on what is left from before
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(interval, cts.Token);
                    await SummarizeObservedAsync(force: false);
                    _recorder?.DeleteOldRaw(_config.EffectiveObserveRawDays);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task SummarizeObservedAsync(bool force)
    {
        if (_summarizer is null) return;
        try
        {
            var written = await _summarizer.SummarizeAsync(_config, _config.EffectiveObserveRawDays, force, CancellationToken.None);
            if (written > 0) await Dispatcher.InvokeAsync(RefreshObserveFiles);
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() => ObserveSummaryStatus.Text = $"Could not summarize: {ex.Message}");
        }
    }

    private async void ObserveSummarize_Click(object sender, RoutedEventArgs e)
    {
        ObserveSummaryStatus.Text = "Summarizing…";
        await Task.Run(() => SummarizeObservedAsync(force: true));
    }

    private async void ObserveReview_Click(object sender, RoutedEventArgs e)
    {
        if (_summarizer is null) return;
        ObserveSummaryStatus.Text = "Updating profile and workflows…";
        try
        {
            await Task.Run(async () =>
            {
                await _summarizer.SummarizeAsync(_config, _config.EffectiveObserveRawDays, force: true, CancellationToken.None);
                await _summarizer.ReviewAsync(_config, DateTime.Today, CancellationToken.None);
            });
        }
        catch (Exception ex)
        {
            ObserveSummaryStatus.Text = $"Could not update: {ex.Message}";
        }
        RefreshObserveFiles();
    }

    private void ObserveOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_home.ObserveDir);
        OpenInExplorer(_home.ObserveDir);
    }

    private void ObserveRefresh_Click(object sender, RoutedEventArgs e) => RefreshObserveFiles();

    private void ObserveIndicator_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => Tabs.SelectedItem = ObserveTab;

    /// <summary>profile.md first, then the workflows, then the journals (newest first).</summary>
    private void RefreshObserveFiles()
    {
        if (_summarizer is null) return;
        var selected = ObserveFilesList.SelectedItem as string;
        ObserveFilesList.Items.Clear();
        if (File.Exists(_summarizer.ProfilePath)) ObserveFilesList.Items.Add("profile.md");
        if (Directory.Exists(_summarizer.WorkflowsDir))
            foreach (var f in Directory.GetFiles(_summarizer.WorkflowsDir, "*.md").OrderBy(f => f))
                ObserveFilesList.Items.Add("workflows/" + Path.GetFileName(f));
        if (Directory.Exists(_summarizer.JournalDir))
            foreach (var f in Directory.GetFiles(_summarizer.JournalDir, "*.md").OrderByDescending(f => f))
                ObserveFilesList.Items.Add("journal/" + Path.GetFileName(f));
        if (selected is not null && ObserveFilesList.Items.Contains(selected)) ObserveFilesList.SelectedItem = selected;
        else if (ObserveFilesList.Items.Count == 0) ObserveViewer.Text = "Nothing written yet. Start observing; the first journal entry follows after the first summary.";
    }

    private void ObserveFilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ObserveFilesList.SelectedItem is not string rel) return;
        var path = Path.Combine(_home.ObserveDir, rel.Replace('/', Path.DirectorySeparatorChar));
        try { ObserveViewer.Text = File.Exists(path) ? File.ReadAllText(path) : "(deleted)"; }
        catch (IOException ex) { ObserveViewer.Text = $"Could not read it: {ex.Message}"; }
    }

    private void AddLiveLine(string line)
    {
        ObserveLiveList.Items.Add(line);
        while (ObserveLiveList.Items.Count > MaxLiveLines) ObserveLiveList.Items.RemoveAt(0);
        ObserveLiveList.ScrollIntoView(line);
        if (_recorder?.IsRunning == true) UpdateObserveUi();
    }

    private void UpdateObserveUi()
    {
        var on = _recorder?.IsRunning == true;
        ObserveToggleButton.Content = on ? "Stop observing" : "Start observing";
        ObserveIndicator.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        var (provider, model) = ObserveSummarizer.ModelFor(_config);
        var summaries = $"Summaries by {Providers.Label(provider)}{(model is null ? "" : $" ({model})")}, every {_config.ObserveSummaryMinutes} minutes.";
        ObserveStatusText.Text = !on
            ? $"Not observing. {HotkeyHint()}"
            : _recorder!.SuspendedForTask
                ? "Observing, paused while the DeskBot task runs."
                : $"Observing: {_recorder.CountToday} events recorded today. {HotkeyHint()}";
        ObserveStatusText.Foreground = ThemeBrush(on ? "Danger" : "TextPrimary");
        ObserveToggleButton.Style = (Style)FindResource(on ? "DangerButton" : "AccentButton");
        if (string.IsNullOrEmpty(ObserveSummaryStatus.Text)) ObserveSummaryStatus.Text = summaries;
        ObserveToggleButton.ToolTip = summaries;
    }

    private string HotkeyHint() =>
        _observeHotkeyRegistered ? $"{_config.ObserveHotkey} switches it on and off." :
        _config.ObserveHotkey.Length == 0 ? "" : $"(Hotkey {_config.ObserveHotkey} is unavailable.)";

    /// <summary>Called when a DeskBot task starts or ends: the agent's own work is not the user's.</summary>
    private void SetObserveSuspended(bool running)
    {
        if (_recorder is null) return;
        _recorder.SuspendedForTask = running;
        UpdateObserveUi();
    }

    private void RegisterObserveHotkey()
    {
        if (_observeHotkeyRegistered) Native.UnregisterHotKey(_hwnd, ObserveHotkeyId);
        _observeHotkeyRegistered = false;
        if (_config.ObserveHotkey.Length == 0) return;
        try
        {
            var (mods, vk) = KeyMap.ParseHotkey(_config.ObserveHotkey);
            _observeHotkeyRegistered = Native.RegisterHotKey(_hwnd, ObserveHotkeyId, mods | Native.MOD_NOREPEAT, vk);
        }
        catch (ArgumentException) { }
    }

    private void ShutdownObserve()
    {
        if (_observeHotkeyRegistered) Native.UnregisterHotKey(_hwnd, ObserveHotkeyId);
        _observeLoopCts?.Cancel();
        _recorder?.Dispose(); // the last events are summarized at the next start
    }
}
