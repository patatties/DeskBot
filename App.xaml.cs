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
        if (!isFirst && justUpdated)
        {
            // Started by the previous version, which is still closing: wait until it has exited.
            try { isFirst = _singleInstance.WaitOne(TimeSpan.FromSeconds(15)); }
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
