using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using DeskBot.Agent;
using DeskBot.Core;

namespace DeskBot.Ui;

/// <summary>The DeskBot icon for all of DeskBot's own dialogs.</summary>
internal static class AppIcon
{
    /// <summary>Ctrl+Enter confirms every DeskBot pop-up (OK, Allow, Continue, Done).</summary>
    public static bool IsCtrlEnter(KeyEventArgs e) =>
        (e.Key == Key.Enter || e.Key == Key.Return) && Keyboard.Modifiers == ModifierKeys.Control;

    private static ImageSource? _image;

    public static ImageSource? Image
    {
        get
        {
            if (_image is not null) return _image;
            try { _image = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/deskbot.ico")); }
            catch { /* no icon is not worth failing over */ }
            return _image;
        }
    }
}

/// <summary>Asks the user to approve one action, showing the screenshot with the target marked.</summary>
internal sealed class ApprovalWindow : Window
{
    public Approval Result { get; private set; } = Approval.Deny;

    public ApprovalWindow(string description, byte[]? png, (double X, double Y)? target, string hotkey)
    {
        Title = "DeskBot wants to act";
        Width = 640;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = true;
        FontSize = 13;
        Icon = AppIcon.Image;

        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });

        if (png is not null) root.Children.Add(BuildPreview(png, target));

        root.Children.Add(new TextBlock
        {
            Text = $"Enter or Ctrl+Enter = allow, Esc = deny. {hotkey} stops the task at any time.",
            Foreground = Brushes.Gray,
            Margin = new Thickness(0, 8, 0, 8),
        });

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(MakeButton("Allow", Approval.Allow, isDefault: true));
        buttons.Children.Add(MakeButton("Allow all for this task", Approval.AllowAllThisRun));
        buttons.Children.Add(MakeButton("Deny", Approval.Deny));
        buttons.Children.Add(MakeButton("Stop task", Approval.StopRun));
        root.Children.Add(buttons);

        // Esc or closing the window = deny; Ctrl+Enter = allow (also when a different button has the focus).
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Result = Approval.Deny; Close(); e.Handled = true; }
            else if (AppIcon.IsCtrlEnter(e)) { Result = Approval.Allow; Close(); e.Handled = true; }
        };

        Content = root;
        SourceInitialized += (_, _) => Native.HideFromCapture(new WindowInteropHelper(this).Handle);
        Loaded += (_, _) => Activate();
    }

    private Button MakeButton(string text, Approval value, bool isDefault = false)
    {
        var b = new Button { Content = text, IsDefault = isDefault, Margin = new Thickness(6, 0, 0, 0) };
        b.Click += (_, _) => { Result = value; Close(); };
        return b;
    }

    private static FrameworkElement BuildPreview(byte[] png, (double X, double Y)? target)
    {
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = new MemoryStream(png);
        img.EndInit();
        img.Freeze();

        // Canvas in screenshot pixels, scaled to fit by the Viewbox; the marker uses the same coordinates.
        var canvas = new Canvas { Width = img.PixelWidth, Height = img.PixelHeight };
        canvas.Children.Add(new Image { Source = img, Width = img.PixelWidth, Height = img.PixelHeight });
        if (target is { } t)
        {
            var size = Math.Max(24, img.PixelWidth / 40.0);
            var ring = new Ellipse
            {
                Width = size, Height = size,
                Stroke = Brushes.Red, StrokeThickness = Math.Max(3, size / 8),
            };
            Canvas.SetLeft(ring, t.X - size / 2);
            Canvas.SetTop(ring, t.Y - size / 2);
            canvas.Children.Add(ring);
        }
        return new Border
        {
            BorderBrush = Brushes.LightGray,
            BorderThickness = new Thickness(1),
            MaxHeight = 380,
            Child = new Viewbox { Child = canvas, Stretch = Stretch.Uniform },
        };
    }
}

/// <summary>A question with a text answer (used for ask_user and for file names).</summary>
internal sealed class AskWindow : Window
{
    private readonly TextBox _answer;
    private readonly bool _fromAgent;

    /// <summary>What an empty answer to the agent means: confirming that it may go ahead.</summary>
    public const string EmptyMeansOk = "OK, go ahead.";

    /// <summary>The answer. For the agent, an empty box means "OK, go ahead".</summary>
    public string? Answer => _fromAgent && string.IsNullOrWhiteSpace(_answer.Text) ? EmptyMeansOk : _answer.Text;

    /// <summary>True when the user chose to do the step themselves instead of answering.</summary>
    public bool SelfService { get; private set; }

    /// <param name="fromAgent">A question from the agent: adds the password warning and the "do it myself" option.</param>
    public AskWindow(string title, string question, bool allowEmpty, bool fromAgent = false)
    {
        Title = title;
        Width = 540;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        FontSize = 13;
        Icon = AppIcon.Image;
        _fromAgent = fromAgent;

        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        if (fromAgent)
        {
            root.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xF4, 0xE0)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xA3, 0x3D)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 10),
                Child = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = "Never type passwords, PIN codes or card numbers here: your answer is sent to the AI. " +
                           "Need to log in or enter something private? Click \"I'll do it myself\": DeskBot pauses and does not watch " +
                           "while you do it in the real window.",
                },
            });
        }
        _answer = new TextBox { MinHeight = 60, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.Children.Add(_answer);
        root.Children.Add(new TextBlock
        {
            Text = fromAgent ? "Ctrl+Enter = OK. Leave the box empty to just confirm (\"OK, go ahead\")." : "Ctrl+Enter = OK",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
            Margin = new Thickness(0, 4, 0, 8),
        });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (fromAgent)
        {
            var self = new Button { Content = "I'll do it myself", Margin = new Thickness(6, 0, 0, 0) };
            self.Click += (_, _) => { SelfService = true; DialogResult = false; };
            buttons.Children.Add(self);
        }
        var ok = new Button { Content = "OK", Margin = new Thickness(6, 0, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(6, 0, 0, 0) };
        ok.Click += (_, _) =>
        {
            // Empty is fine for the agent (= "OK, go ahead"); other prompts (e.g. a file name) need text.
            if (!allowEmpty && !fromAgent && string.IsNullOrWhiteSpace(_answer.Text)) { _answer.Focus(); return; }
            if (fromAgent && Redactor.LooksLikeSecret(_answer.Text) &&
                MessageBox.Show(this,
                    "This looks like a password or key. It would be sent to the AI provider.\n\n" +
                    "Better: click \"I'll do it myself\" and type it in the real window.\n\nSend it anyway?",
                    "DeskBot", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                return;
            }
            DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);

        // Ctrl+Enter = OK, wherever the focus is in this window.
        PreviewKeyDown += (_, e) =>
        {
            if (AppIcon.IsCtrlEnter(e))
            {
                ok.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                e.Handled = true;
            }
        };

        Content = root;
        SourceInitialized += (_, _) => Native.HideFromCapture(new WindowInteropHelper(this).Handle);
        Loaded += (_, _) => { Activate(); _answer.Focus(); };
    }
}

/// <summary>Asks whether the agent may continue after reaching the step limit.</summary>
internal sealed class ContinueWindow : Window
{
    public bool Continue { get; private set; }

    public ContinueWindow(int stepsDone, int more)
    {
        Title = "DeskBot: continue?";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = true;
        FontSize = 13;
        Icon = AppIcon.Image;

        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(new TextBlock
        {
            Text = $"The agent has taken {stepsDone} steps on this task.",
            FontWeight = FontWeights.SemiBold,
            FontSize = 15,
            TextWrapping = TextWrapping.Wrap,
        });
        root.Children.Add(new TextBlock
        {
            Text = $"Continue with another {more} steps? Check the Activity list on the Home page if you want to see what it did so far.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 12),
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var go = new Button { Content = $"Continue ({more} more)", IsDefault = true, FontWeight = FontWeights.SemiBold, Margin = new Thickness(6, 0, 0, 0) };
        go.Click += (_, _) => { Continue = true; Close(); };
        var stop = new Button { Content = "Stop task", IsCancel = true, Margin = new Thickness(6, 0, 0, 0) };
        stop.Click += (_, _) => Close();
        buttons.Children.Add(go);
        buttons.Children.Add(stop);
        root.Children.Add(buttons);
        root.Children.Add(new TextBlock { Text = "Enter or Ctrl+Enter = continue, Esc = stop", Foreground = Brushes.Gray, Margin = new Thickness(0, 8, 0, 0) });
        Content = root;
        PreviewKeyDown += (_, e) =>
        {
            if (AppIcon.IsCtrlEnter(e)) { Continue = true; Close(); e.Handled = true; }
        };

        SourceInitialized += (_, _) => Native.HideFromCapture(new WindowInteropHelper(this).Handle);
        Loaded += (_, _) => Activate();
    }
}

/// <summary>
/// Shown while the user does a step themselves (e.g. typing a password). The agent is waiting
/// for this window and takes no screenshots until the user clicks Done.
/// </summary>
internal sealed class SelfServiceWindow : Window
{
    public bool Stopped { get; private set; }

    public SelfServiceWindow(string question)
    {
        Title = "DeskBot is paused";
        Width = 380;
        SizeToContent = SizeToContent.Height;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = true;
        FontSize = 13;
        Icon = AppIcon.Image;

        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(new TextBlock
        {
            Text = "DeskBot is paused and not watching the screen.",
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        root.Children.Add(new TextBlock
        {
            Text = $"Do this step yourself in the real window:\n\"{question}\"\n\nClick Done when you are finished.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 10),
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var done = new Button { Content = "Done", FontWeight = FontWeights.SemiBold, Margin = new Thickness(6, 0, 0, 0) };
        done.Click += (_, _) => Close();
        var stop = new Button { Content = "Stop task", Margin = new Thickness(6, 0, 0, 0) };
        stop.Click += (_, _) => { Stopped = true; Close(); };
        buttons.Children.Add(done);
        buttons.Children.Add(stop);
        root.Children.Add(buttons);
        root.Children.Add(new TextBlock { Text = "Ctrl+Enter = done", Foreground = Brushes.Gray, Margin = new Thickness(0, 8, 0, 0) });
        Content = root;
        PreviewKeyDown += (_, e) =>
        {
            if (AppIcon.IsCtrlEnter(e)) { Close(); e.Handled = true; }
        };

        // Bottom-right corner, out of the way of login fields; hidden from screenshots.
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - ActualWidth - 16;
            Top = area.Bottom - ActualHeight - 16;
        };
        SourceInitialized += (_, _) => Native.HideFromCapture(new WindowInteropHelper(this).Handle);
    }
}
