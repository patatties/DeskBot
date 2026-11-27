using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using DeskBot.Core;

namespace DeskBot.Ui;

/// <summary>
/// A small red banner at the top of the screen while the agent is in control.
/// Clicks go through it, and it is left out of the agent's screenshots.
/// </summary>
internal sealed class RunningOverlay : Window
{
    private readonly TextBlock _text;

    public RunningOverlay()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Focusable = false;

        _text = new TextBlock { Foreground = Brushes.White, FontSize = 13, FontWeight = FontWeights.SemiBold };
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(225, 200, 30, 30)),
            CornerRadius = new CornerRadius(0, 0, 8, 8),
            Padding = new Thickness(14, 5, 14, 6),
            Child = _text,
        };

        SourceInitialized += (_, _) => Native.MakeOverlay(new WindowInteropHelper(this).Handle, clickThrough: true);
        Loaded += (_, _) => PlaceTopCenter();
    }

    private string _hotkey = "";

    public void ShowRunning(string hotkey)
    {
        _hotkey = hotkey;
        SetPaused(false);
        Show();
        PlaceTopCenter();
    }

    /// <summary>Shows that the agent waits (while the user uses the computer, or because the user paused it).</summary>
    public void SetPaused(bool paused, string? message = null)
    {
        _text.Text = paused
            ? message ?? "DeskBot is paused while you use the computer — it continues when you stop"
            : $"DeskBot is controlling this computer — press {_hotkey} to stop";
        ((Border)Content).Background = new SolidColorBrush(paused
            ? Color.FromArgb(225, 200, 130, 20)
            : Color.FromArgb(225, 200, 30, 30));
        if (IsVisible) PlaceTopCenter();
    }

    private void PlaceTopCenter()
    {
        UpdateLayout();
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - ActualWidth) / 2;
        Top = area.Top;
    }
}
