using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskBot.Ui;

/// <summary>
/// Shown at the first start (and again when this text changes): DeskBot is experimental, comes without any warranty,
/// and the user must confirm every point with a tick before DeskBot can be used.
/// </summary>
internal sealed class DisclaimerWindow : Window
{
    /// <summary>Raise when the points change, so everyone has to confirm the new text.</summary>
    public const int Version = 1;

    private readonly List<CheckBox> _checks = [];
    private readonly Button _accept;

    /// <summary>True when every point was ticked and the user clicked "I understand and accept".</summary>
    public bool Accepted { get; private set; }

    public DisclaimerWindow(string stopHotkey)
    {
        Title = "DeskBot — experimental software";
        Width = 820;
        Height = 760;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        FontSize = 14;
        Icon = AppIcon.Image;
        Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF7, 0xF5));

        var root = new DockPanel { Margin = new Thickness(24, 18, 24, 18) };

        // Header: impossible to miss.
        var header = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(18, 14, 18, 14),
            Margin = new Thickness(0, 0, 0, 14),
        };
        var headerText = new StackPanel();
        headerText.Children.Add(new TextBlock
        {
            Text = "⚠  WARNING: EXPERIMENTAL SOFTWARE",
            FontSize = 30, FontWeight = FontWeights.Bold, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap,
        });
        headerText.Children.Add(new TextBlock
        {
            Text = "No guarantee of any kind. Not guaranteed to be safe, reliable or sensible to use. Use entirely at your own risk.",
            FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        });
        header.Child = headerText;
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var intro = new TextBlock
        {
            Text = "DeskBot lets an AI take over your mouse and keyboard. Read each point and tick it to confirm that you understand it. " +
                   "You can only continue when every point is ticked.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
        };
        DockPanel.SetDock(intro, Dock.Top);
        root.Children.Add(intro);

        // Buttons at the bottom.
        var buttons = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var exit = new Button { Content = "Exit DeskBot", Padding = new Thickness(16, 6, 16, 6), MinWidth = 120 };
        exit.Click += (_, _) => Close();
        _accept = new Button
        {
            Content = "I understand and accept all of this", IsEnabled = false, FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 10, 0),
        };
        _accept.Click += (_, _) => { Accepted = true; Close(); };
        var progress = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.DimGray };
        DockPanel.SetDock(exit, Dock.Right);
        DockPanel.SetDock(_accept, Dock.Right);
        buttons.Children.Add(exit);
        buttons.Children.Add(_accept);
        buttons.Children.Add(progress);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);

        var points = new StackPanel();
        foreach (var (title, text) in Points(stopHotkey))
        {
            var check = new CheckBox { Margin = new Thickness(0, 0, 0, 12), VerticalContentAlignment = VerticalAlignment.Top };
            var body = new StackPanel { Margin = new Thickness(6, -2, 0, 0) };
            body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap });
            body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)) });
            check.Content = body;
            check.Checked += (_, _) => Update();
            check.Unchecked += (_, _) => Update();
            _checks.Add(check);
            points.Children.Add(check);
        }
        root.Children.Add(new ScrollViewer { Content = points, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        Content = root;
        Update();

        void Update()
        {
            var done = _checks.Count(c => c.IsChecked == true);
            _accept.IsEnabled = done == _checks.Count;
            progress.Text = $"{done} of {_checks.Count} points confirmed";
        }
    }

    private static IEnumerable<(string Title, string Text)> Points(string stopHotkey) =>
    [
        ("This is experimental software.",
         "DeskBot is an early, experimental tool. It is not finished, not audited and not tested for safety. It can and will make mistakes."),
        ("It controls my real mouse and keyboard.",
         "The AI can click, type, delete, send, buy, install or change things I did not intend, in any program it can reach, " +
         "including things that cannot be undone."),
        ("My screen is sent to an AI provider.",
         "Screenshots of my screen, with everything visible on it, are sent to the AI provider I choose (unless I run a local model). " +
         "I close or hide anything private before a task. Some free tiers may use what I send for training."),
        ("I watch it while it works.",
         $"I supervise DeskBot while it runs and stop it when something goes wrong ({stopHotkey}, the tray icon, or the avatar). " +
         "I don't leave it unattended on anything that matters."),
        ("I don't use it where mistakes could cause harm.",
         "I don't use DeskBot on computers or accounts with sensitive, business-critical or other people's data, for money or legal " +
         "matters, or anywhere a wrong click could cause damage."),
        ("Costs are my responsibility.",
         "AI providers can charge for every step. I am responsible for all costs; spending limits in DeskBot are a help, not a guarantee."),
        ("There is no warranty and no liability.",
         "DeskBot is provided \"AS IS\", without warranties or conditions of any kind, under the Apache License 2.0. The author is not " +
         "liable for any damage, data loss, costs or other consequences of using it."),
        ("I use it entirely at my own risk.",
         "I decide myself whether DeskBot is safe and sensible to use for what I want, and I accept all risks of using it."),
    ];
}
