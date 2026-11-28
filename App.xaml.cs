using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using DeskBot.Core;

namespace DeskBot;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Every DeskBot window gets a title bar in the window color (Windows 11), so it blends with the page.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is Window { WindowStyle: not WindowStyle.None } w)
                Core.Native.TintTitleBar(new System.Windows.Interop.WindowInteropHelper(w).Handle, 0xF5, 0xF5, 0xFA);
        }));
        DispatcherUnhandledException += (_, args) =>
        {
            ReportCrash(args.Exception);
            args.Handled = true;
        };

        var home = BotHome.Locate();
        try
        {
            home.EnsureExists();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            MessageBox.Show(
                $"DeskBot keeps its data in a \".bot\" folder next to DeskBot.exe, but it can't write to:\n\n{home.ExeDir}\n\n" +
                "Move DeskBot.exe to a folder you can write to, for example Documents\\DeskBot, and start it again.",
                "DeskBot", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        // One DeskBot per .bot folder.
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(home.Root.ToLowerInvariant())))[..16];
        _singleInstance = new Mutex(initiallyOwned: true, $"Local\\DeskBot-{id}", out var isFirst);
        var justUpdated = e.Args.Contains(Updater.UpdatedArgument, StringComparer.OrdinalIgnoreCase);
        var restarted = justUpdated || e.Args.Contains(RestartArgument, StringComparer.OrdinalIgnoreCase);
        if (!isFirst)
        {
            // Started by the previous DeskBot (update, or a restart with other rights), which is still closing: wait for it.
            // Otherwise a short wait also covers a DeskBot that is just exiting.
            try { isFirst = _singleInstance.WaitOne(TimeSpan.FromSeconds(restarted ? 15 : 2)); }
            catch (AbandonedMutexException) { isFirst = true; }
        }
        if (!isFirst)
        {
            MessageBox.Show("DeskBot is already running from this folder. Look for its icon in the system tray.",
                "DeskBot", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        var config = BotConfig.Load(home, out var configWarning);
        home.CleanupOldLogs(config.EffectiveRetentionDays);

        // First start (or a changed warning): every point must be confirmed before DeskBot can be used.
        if (config.AcceptedDisclaimer < Ui.DisclaimerWindow.Version)
        {
            var disclaimer = new Ui.DisclaimerWindow(config.StopHotkey);
            disclaimer.ShowDialog();
            if (!disclaimer.Accepted)
            {
                Shutdown(0);
                return;
            }
            config.AcceptedDisclaimer = Ui.DisclaimerWindow.Version;
            config.Save(home);
        }

        var startHidden = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase) || config.StartMinimized;

        // "Run DeskBot as administrator" chosen: restart elevated (Windows asks for permission). If the user says no,
        // DeskBot simply starts as a normal user; the Home page shows that.
        if (config.RunAsAdmin && !Native.IsSelfElevated)
        {
            if (TryRestart(elevated: true, e.Args.Where(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase))))
                return;
        }

        // Password-protected keys stay locked during the update check (the public repository needs no token),
        // so after an update the password is asked only once, by the new version.
        var secrets = new SecretStore(home);

        Updater.CleanUpOldFiles();
        // Right after an update, don't check again (so a bad release can never cause a restart loop).
        if (config.AutoUpdate && !justUpdated && await TryUpdateAsync(home, config, secrets, e.Args)) return;

        // Restarted by the update button: the previous version handed over the unlocked key (one-time, 2 minutes).
        var tokenIndex = Array.FindIndex(e.Args, a => a.Equals(Updater.UnlockTokenArgument, StringComparison.OrdinalIgnoreCase));
        if (tokenIndex >= 0 && tokenIndex + 1 < e.Args.Length && secrets.IsLocked)
            secrets.TryUnlockFromHandoff(home, e.Args[tokenIndex + 1]);
        SecretStore.DiscardUpdateHandoff(home); // never leave one lying around

        if (secrets.IsLocked)
        {
            var unlock = new Ui.UnlockWindow(secrets);
            unlock.ShowDialog();
            if (!unlock.Unlocked)
            {
                Shutdown(0);
                return;
            }
        }

        var window = new MainWindow(home, config, secrets, configWarning);
        MainWindow = window;
        if (!startHidden) window.Show();
    }

    /// <summary>
    /// Checks GitHub for a newer DeskBot (at most a few seconds) and installs it before the app opens.
    /// Returns true when the new version was started and this one shuts down. Any problem is written to
    /// .bot\logs\updates.log and DeskBot simply starts the current version.
    /// </summary>
    private async Task<bool> TryUpdateAsync(BotHome home, BotConfig config, SecretStore secrets, string[] args)
    {
        var token = secrets.Get(SecretStore.GitHubToken); // null while locked: fine for the public repository
        UpdateInfo? update;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            update = await Task.Run(() => Updater.CheckAsync(config.UpdateRepo, token, cts.Token));
        }
        catch (Exception ex)
        {
            LogUpdate(home, $"Check skipped: {ex.Message}");
            return false;
        }
        if (update is null) return false;

        var window = new Ui.UpdateWindow(update.Tag);
        window.Show();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var progress = new Progress<string>(window.SetStatus);
            var restartArgs = args.Where(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase)).ToArray();
            await Task.Run(() => Updater.InstallAsync(update, token, progress, restartArgs, cts.Token));
            LogUpdate(home, $"Updated {Updater.CurrentVersion} -> {update.Tag}.");
            _singleInstance?.ReleaseMutex();
            Shutdown(0);
            return true;
        }
        catch (Exception ex)
        {
            LogUpdate(home, $"Update to {update.Tag} failed: {ex.Message}");
            window.Close();
            MessageBox.Show($"DeskBot {update.Tag} could not be installed:\n\n{ex.Message}\n\nThe current version starts now.",
                "DeskBot update", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>The new DeskBot was started by this one; it waits until this one has closed.</summary>
    public const string RestartArgument = "--restart";

    /// <summary>
    /// Starts DeskBot again, as administrator (UAC prompt) or as a normal user, and shuts this one down.
    /// False when the new one could not be started (e.g. the UAC prompt was declined); this one then keeps running.
    /// </summary>
    /// <param name="shutdown">How to close this DeskBot once the new one started (the main window cleans up itself); default: exit the app.</param>
    public bool TryRestart(bool elevated, IEnumerable<string> extraArgs, Action? shutdown = null)
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return false;
        var args = new List<string> { RestartArgument };
        args.AddRange(extraArgs);
        try
        {
            System.Diagnostics.ProcessStartInfo psi;
            if (elevated)
            {
                psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" };
                foreach (var a in args) psi.ArgumentList.Add(a);
            }
            else
            {
                // From an elevated DeskBot, Explorer starts the new one with normal rights (Explorer runs as the user).
                // Explorer passes no arguments; the new DeskBot waits for this one anyway (2-second mutex wait).
                psi = Native.IsSelfElevated
                    ? new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { exe } }
                    : new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
                if (!Native.IsSelfElevated) foreach (var a in args) psi.ArgumentList.Add(a);
            }
            _singleInstance?.ReleaseMutex();
            System.Diagnostics.Process.Start(psi);
            if (shutdown is not null) shutdown(); else Shutdown(0);
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Declined (UAC "No") or not allowed: keep running as we are.
            try { _singleInstance?.WaitOne(0); } catch (AbandonedMutexException) { }
            return false;
        }
    }

    private static void LogUpdate(BotHome home, string message)
    {
        try { File.AppendAllText(Path.Combine(home.LogsDir, "updates.log"), $"{DateTime.Now:u}  {message}{Environment.NewLine}"); }
        catch { /* not important */ }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static void ReportCrash(Exception ex)
    {
        try
        {
            var home = BotHome.Locate();
            File.AppendAllText(Path.Combine(home.LogsDir, "errors.log"), $"{DateTime.Now:u}  {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { /* nothing else we can do */ }
        MessageBox.Show($"Something went wrong:\n\n{ex.Message}\n\nDetails are in .bot\\logs\\errors.log.",
            "DeskBot", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
