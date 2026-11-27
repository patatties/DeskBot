using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskBot.Ui;

/// <summary>Small window shown at start while a new DeskBot version is downloaded and installed.</summary>
internal sealed class UpdateWindow : Window
{
    private readonly TextBlock _status = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };

    public UpdateWindow(string version)
    {
        Title = "DeskBot update";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        try { Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/deskbot.ico")); } catch { }

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = $"Installing DeskBot {version}…", FontSize = 15, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x5B, 0x2B, 0xD6)),
        });
        panel.Children.Add(_status);
        panel.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 6, Margin = new Thickness(0, 12, 0, 0) });
        panel.Children.Add(new TextBlock
        {
            Text = "DeskBot starts again by itself. Your settings, keys and memory stay as they are.",
            Foreground = Brushes.Gray, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0),
        });
        Content = panel;
    }

    public void SetStatus(string text) => _status.Text = text;
}
