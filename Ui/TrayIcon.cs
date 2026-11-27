using System.Drawing;
using WinForms = System.Windows.Forms;

namespace DeskBot.Ui;

/// <summary>The icon in the Windows system tray, with Open / Stop / Exit.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ToolStripMenuItem _stopItem;
    private readonly Icon _idleIcon;
    private readonly Icon _busyIcon;

    /// <summary>Loads an icon from the app's resources at the size the tray uses (sharp on any DPI).</summary>
    private static Icon LoadIcon(string name, Icon fallback)
    {
        try
        {
            var info = System.Windows.Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/{name}"));
            if (info is null) return fallback;
            using var stream = info.Stream;
            return new Icon(stream, WinForms.SystemInformation.SmallIconSize);
        }
        catch
        {
            return fallback;
        }
    }

    private readonly WinForms.ToolStripMenuItem _pauseItem;

    public TrayIcon(Action open, Action togglePause, Action stop, Action exit)
    {
        _idleIcon = LoadIcon("deskbot.ico", SystemIcons.Application);
        _busyIcon = LoadIcon("deskbot-busy.ico", SystemIcons.Warning);

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open DeskBot", null, (_, _) => open());
        _pauseItem = new WinForms.ToolStripMenuItem("Pause", null, (_, _) => togglePause()) { Enabled = false };
        menu.Items.Add(_pauseItem);
        _stopItem = new WinForms.ToolStripMenuItem("Stop current task", null, (_, _) => stop()) { Enabled = false };
        menu.Items.Add(_stopItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());

        _icon = new WinForms.NotifyIcon
        {
            Icon = _idleIcon,
            Text = "DeskBot",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => open();
    }

    public void SetRunning(bool running)
    {
        _stopItem.Enabled = running;
        _pauseItem.Enabled = running;
        if (!running) _pauseItem.Text = "Pause";
        _icon.Text = running ? "DeskBot — running" : "DeskBot";
        _icon.Icon = running ? _busyIcon : _idleIcon;
    }

    public void SetPaused(bool paused)
    {
        _pauseItem.Text = paused ? "Resume" : "Pause";
        _icon.Text = paused ? "DeskBot — paused" : _stopItem.Enabled ? "DeskBot — running" : "DeskBot";
    }

    public void Notify(string title, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) text = " ";
        _icon.ShowBalloonTip(5000, title, text, WinForms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
