using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using DeskBot.Core;

namespace DeskBot;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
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
        if (!isFirst)
        {
            MessageBox.Show("DeskBot is already running from this folder. Look for its icon in the system tray.",
                "DeskBot", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        var config = BotConfig.Load(home, out var configWarning);
        home.CleanupOldLogs(config.EffectiveRetentionDays);

        var startHidden = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase) || config.StartMinimized;
        var window = new MainWindow(home, config, configWarning);
        MainWindow = window;
        if (!startHidden) window.Show();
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
