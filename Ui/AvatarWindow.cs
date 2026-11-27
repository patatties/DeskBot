using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using DeskBot.Agent;
using DeskBot.Core;

namespace DeskBot.Ui;

/// <summary>
/// A small robot in the bottom-right corner with a speech bubble that says what the agent is doing.
/// Click-through, never takes focus, and left out of the agent's screenshots.
/// </summary>
internal sealed class AvatarWindow : Window
{
    private static readonly Color Purple = Color.FromRgb(0x8E, 0x44, 0xFF);
    private static readonly Color Blue = Color.FromRgb(0x2F, 0x8C, 0xFF);
    private static readonly Color Night = Color.FromRgb(0x1C, 0x16, 0x4A);
    private static readonly Color Cyan = Color.FromRgb(0x5C, 0xF2, 0xFF);

    private readonly TextBlock _title = new() { FontSize = 11, FontWeight = FontWeights.Bold };
    /// <summary>Main line: what the agent is working on and why. Stays until the next note.</summary>
    private readonly TextBlock _narration = new()
    {
        FontSize = 13.5, TextWrapping = TextWrapping.Wrap, MaxWidth = 280,
        Foreground = new SolidColorBrush(Night), Margin = new Thickness(0, 2, 0, 0),
    };
    /// <summary>Small line: the action of this moment.</summary>
    private readonly TextBlock _action = new()
    {
        FontSize = 11.5, TextWrapping = TextWrapping.Wrap, MaxWidth = 280, Margin = new Thickness(0, 4, 0, 0),
        Foreground = new SolidColorBrush(Color.FromRgb(0x77, 0x72, 0x90)), FontStyle = FontStyles.Italic,
    };
    private string _moodTitle = "";
    private int _step;
    private readonly SolidColorBrush _glow = new(Cyan);
    private readonly SolidColorBrush _eyeBrush = new(Cyan);
    private readonly DropShadowEffect _antennaGlow = new() { Color = Cyan, BlurRadius = 16, ShadowDepth = 0, Opacity = 0.9 };
    private readonly ScaleTransform _leftEye = new(1, 1, 7, 9);
    private readonly ScaleTransform _rightEye = new(1, 1, 7, 9);
    private readonly TranslateTransform _look = new();
    private readonly Path _mouth = new() { StrokeThickness = 3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    private readonly DispatcherTimer _blinkTimer = new() { Interval = TimeSpan.FromSeconds(3.6) };
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private AgentMood _mood = AgentMood.Thinking;

    public AvatarWindow()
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

        _pauseButton = SmallButton(_pauseLabel, "Pause or resume the task (DeskBot stays out of the way)");
        _openButton = SmallButton(new TextBlock
        {
            Text = "Open", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xC9, 0xC3, 0xF0)),
        }, "Open the DeskBot window");
        SetPaused(false);

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(BuildBubble());
        row.Children.Add(BuildRobot());
        var layout = new StackPanel { Margin = new Thickness(8) };
        layout.Children.Add(row);
        var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        bottom.Children.Add(_pauseButton);
        bottom.Children.Add(_openButton);
        bottom.Children.Add(BuildCostPill());
        layout.Children.Add(bottom);
        layout.Children.Add(BuildGuidanceBox());
        _pauseButton.MouseLeftButtonUp += (_, e) => { e.Handled = true; PauseToggled?.Invoke(); };
        _openButton.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenRequested?.Invoke(); };
        Content = layout;

        _mouth.Stroke = _eyeBrush;
        _blinkTimer.Tick += (_, _) => Blink();
        _hideTimer.Tick += (_, _) => { _hideTimer.Stop(); Hide(); };

        // Clicking the robot pauses or resumes the task; "Open" brings the DeskBot window.
        // It never takes keyboard focus (no-activate window).
        Cursor = System.Windows.Input.Cursors.Hand;
        ToolTip = "Click to pause or resume DeskBot";
        MouseLeftButtonUp += (_, _) => Clicked?.Invoke();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeOverlay(_hwnd, clickThrough: false);
        };
        SizeChanged += (_, _) => PlaceBottomRight();
        Loaded += (_, _) => PlaceBottomRight();
    }

    private IntPtr _hwnd;

    /// <summary>The user clicked the robot or its bubble.</summary>
    public event Action? Clicked;
    /// <summary>The user clicked the pause / resume button.</summary>
    public event Action? PauseToggled;
    /// <summary>The user clicked "Open".</summary>
    public event Action? OpenRequested;
    /// <summary>The user sent a direction from the box under the avatar (may be empty: just continue).</summary>
    public event Action<string>? GuidanceSubmitted;

    // ------------------------------------------------------------------ direction box (while paused)

    private readonly TextBox _guidanceInput = new()
    {
        Width = 340, FontSize = 13, Padding = new Thickness(4, 3, 4, 3), VerticalContentAlignment = VerticalAlignment.Center,
        Cursor = System.Windows.Input.Cursors.IBeam,
    };
    private readonly Border _guidanceBox = new()
    {
        Background = Brushes.White,
        BorderBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x1A)),
        BorderThickness = new Thickness(1.5),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(10, 6, 10, 8),
        Margin = new Thickness(0, 6, 0, 0),
        HorizontalAlignment = HorizontalAlignment.Right,
        Visibility = Visibility.Collapsed,
        Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.3 },
    };

    /// <summary>One line under the avatar where the user tells the paused agent what to do; Enter sends and continues.</summary>
    private FrameworkElement BuildGuidanceBox()
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = "Tell DeskBot what to do — Enter sends and continues, Esc closes",
            FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(0x77, 0x72, 0x90)), Margin = new Thickness(0, 0, 0, 4),
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_guidanceInput);
        var send = new Button { Content = "Send ▶", Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 3, 10, 3), FontWeight = FontWeights.SemiBold };
        send.Click += (_, _) => SubmitGuidance();
        row.Children.Add(send);
        panel.Children.Add(row);
        _guidanceBox.Child = panel;

        _guidanceInput.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; SubmitGuidance(); }
            else if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; ShowGuidanceBox(false); }
        };
        // Clicks in the box must not reach the window (a click on the robot pauses or resumes).
        _guidanceBox.MouseLeftButtonUp += (_, e) => e.Handled = true;
        return _guidanceBox;
    }

    /// <summary>
    /// Shows the direction box while the task is paused. Only then can the avatar take keyboard focus; otherwise it stays
    /// a window the agent's typing can never reach.
    /// </summary>
    public void ShowGuidanceBox(bool show)
    {
        if (show)
        {
            _guidanceBox.Visibility = Visibility.Visible;
            if (_hwnd != IntPtr.Zero) Native.SetNoActivate(_hwnd, false);
            Activate();
            _guidanceInput.Focus();
            System.Windows.Input.Keyboard.Focus(_guidanceInput);
        }
        else
        {
            _guidanceBox.Visibility = Visibility.Collapsed;
            _guidanceInput.Text = "";
            if (_hwnd != IntPtr.Zero) Native.SetNoActivate(_hwnd, true);
        }
    }

    private void SubmitGuidance()
    {
        var text = _guidanceInput.Text.Trim();
        ShowGuidanceBox(false);
        GuidanceSubmitted?.Invoke(text);
    }

    private readonly TextBlock _pauseLabel = new() { FontSize = 12, FontWeight = FontWeights.SemiBold };
    private readonly Border _pauseButton;
    private readonly Border _openButton;

    private static Border SmallButton(UIElement content, string tip) => new()
    {
        Child = content,
        Background = new SolidColorBrush(Color.FromArgb(235, Night.R, Night.G, Night.B)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(150, Cyan.R, Cyan.G, Cyan.B)),
        BorderThickness = new Thickness(1.5),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(10, 4, 10, 5),
        Margin = new Thickness(0, 2, 6, 0),
        ToolTip = tip,
        Visibility = Visibility.Collapsed,
        Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Opacity = 0.3 },
    };

    /// <summary>Shows "Pause" or "Resume" on the button (and the orange look while paused).</summary>
    public void SetPaused(bool paused)
    {
        _pauseLabel.Text = paused ? "▶  Resume" : "❚❚  Pause";
        var accent = paused ? Color.FromRgb(0xFF, 0x9F, 0x1A) : Cyan;
        _pauseLabel.Foreground = new SolidColorBrush(accent);
        _pauseButton.BorderBrush = new SolidColorBrush(Color.FromArgb(170, accent.R, accent.G, accent.B));
    }

    private void ShowButtons(bool show)
    {
        var v = show ? Visibility.Visible : Visibility.Collapsed;
        _pauseButton.Visibility = v;
        _openButton.Visibility = v;
    }

    /// <summary>Lets clicks pass through while the agent itself clicks (it can't see the avatar).</summary>
    public void SetClickThrough(bool clickThrough)
    {
        if (_hwnd != IntPtr.Zero) Native.SetClickThrough(_hwnd, clickThrough);
    }

    // ------------------------------------------------------------------ public API

    /// <summary>Shows the avatar for a new task; the task itself is the first main line.</summary>
    public void Begin(string task)
    {
        _hideTimer.Stop();
        _step = 0;
        SetNarration($"New task: {task}");
        Set(AgentMood.Thinking, "getting started…");
        SetPaused(false);
        ShowButtons(true);
        if (!IsVisible) Show();
        _blinkTimer.Start();
        PlaceBottomRight();
    }

    /// <summary>Expression and the small "current action" line.</summary>
    public void Set(AgentMood mood, string text)
    {
        _action.Text = Clean(text, 140);
        // Waiting for the user or asking something is important: make that line stand out.
        var important = mood is AgentMood.Paused or AgentMood.Asking;
        _action.FontStyle = important ? FontStyles.Normal : FontStyles.Italic;
        _action.FontWeight = important ? FontWeights.SemiBold : FontWeights.Normal;
        ApplyMood(mood);
        _action.Foreground = new SolidColorBrush(important ? Darker(_glow.Color) : Color.FromRgb(0x77, 0x72, 0x90));
    }

    /// <summary>The main line: what the agent is working on and why. Stays until the next note.</summary>
    public void SetNarration(string text)
    {
        var clean = Clean(text, 220);
        if (clean.Length == 0 || clean == _narration.Text) return;
        _narration.Text = clean;
        _narration.BeginAnimation(OpacityProperty, new DoubleAnimation(0.15, 1, TimeSpan.FromMilliseconds(300)));
    }

    public void SetStep(int step)
    {
        _step = step;
        UpdateTitle();
    }

    /// <summary>Says goodbye and disappears after a few seconds.</summary>
    public void Finish(string text, bool success)
    {
        SetNarration(text);
        Set(success ? AgentMood.Happy : AgentMood.Paused, "");
        ShowButtons(false);
        ShowGuidanceBox(false); // the task ended: no more directions
        _blinkTimer.Stop();
        _hideTimer.Stop();
        _hideTimer.Interval = TimeSpan.FromSeconds(success ? 6 : 4);
        _hideTimer.Start();
    }

    /// <summary>
    /// The cost line under the robot: this task and this month. <paramref name="warn"/> turns it orange
    /// (close to or over a spending limit).
    /// </summary>
    public void SetCosts(string task, string month, bool warn)
    {
        _costTask.Text = task;
        _costMonth.Text = month;
        var accent = warn ? Color.FromRgb(0xFF, 0x9F, 0x1A) : Cyan;
        _costPill.BorderBrush = new SolidColorBrush(Color.FromArgb(150, accent.R, accent.G, accent.B));
        _costTask.Foreground = new SolidColorBrush(accent);
        _costMonth.Foreground = new SolidColorBrush(warn ? accent : Color.FromRgb(0xC9, 0xC3, 0xF0));
        _costPill.Visibility = Visibility.Visible;
    }

    private static string Clean(string? text, int max)
    {
        var clean = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length > max ? clean[..max].TrimEnd() + "…" : clean;
    }

    private void UpdateTitle() =>
        _title.Text = _step > 0 ? $"{_moodTitle}  ·  STEP {_step}" : _moodTitle;

    // ------------------------------------------------------------------ drawing

    private FrameworkElement BuildBubble()
    {
        var content = new StackPanel();
        content.Children.Add(_title);
        content.Children.Add(_narration);
        content.Children.Add(_action);

        var bubble = new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 8, 12, 10),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, Purple.R, Purple.G, Purple.B)),
            BorderThickness = new Thickness(1.5),
            Child = content,
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.25 },
        };

        // Little tail pointing at the robot.
        var tail = new Path
        {
            Data = Geometry.Parse("M 0 0 L 12 7 L 0 14 Z"),
            Fill = Brushes.White,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(-1, 0, 0, 34),
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(bubble);
        panel.Children.Add(tail);
        return panel;
    }

    private readonly TextBlock _costTask = new() { FontSize = 12, FontWeight = FontWeights.Bold };
    private readonly TextBlock _costMonth = new() { FontSize = 11.5 };
    private readonly Border _costPill = new()
    {
        Background = new SolidColorBrush(Color.FromArgb(235, Night.R, Night.G, Night.B)),
        BorderThickness = new Thickness(1.5),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(10, 4, 10, 5),
        HorizontalAlignment = HorizontalAlignment.Right,
        Margin = new Thickness(0, 2, 0, 0),
        Visibility = Visibility.Collapsed,
        Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Opacity = 0.3 },
    };

    /// <summary>Small dark label under the robot: "This task $0.042  ·  Month $3.17 / $50".</summary>
    private FrameworkElement BuildCostPill()
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(_costTask);
        line.Children.Add(new TextBlock { Text = "  ·  ", FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(0x77, 0x72, 0x90)) });
        line.Children.Add(_costMonth);
        _costPill.Child = line;
        return _costPill;
    }

    private FrameworkElement BuildRobot()
    {
        var c = new Canvas { Width = 110, Height = 112 };

        // Antenna with a glowing tip.
        c.Children.Add(At(new Rectangle { Width = 4, Height = 16, Fill = new SolidColorBrush(Color.FromRgb(0xE6, 0xE1, 0xFF)), RadiusX = 2, RadiusY = 2 }, 53, 6));
        var tip = new Ellipse { Width = 14, Height = 14, Fill = _glow, Effect = _antennaGlow };
        tip.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, TimeSpan.FromSeconds(0.9)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        c.Children.Add(At(tip, 48, 0));

        // Ears.
        var ear = new SolidColorBrush(Color.FromRgb(0x6B, 0x33, 0xE0));
        c.Children.Add(At(new Rectangle { Width = 9, Height = 24, RadiusX = 4, RadiusY = 4, Fill = ear }, 1, 46));
        c.Children.Add(At(new Rectangle { Width = 9, Height = 24, RadiusX = 4, RadiusY = 4, Fill = ear }, 100, 46));

        // Head.
        c.Children.Add(At(new Border
        {
            Width = 96, Height = 80,
            CornerRadius = new CornerRadius(24),
            Background = new LinearGradientBrush(Purple, Blue, 45),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            BorderThickness = new Thickness(2),
            Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.35 },
        }, 7, 20));

        // Face screen.
        c.Children.Add(At(new Border { Width = 76, Height = 54, CornerRadius = new CornerRadius(17), Background = new SolidColorBrush(Night) }, 17, 32));

        // Eyes (they blink, look around and change with the mood).
        var face = new Canvas { RenderTransform = _look };
        var eyeGlow = new DropShadowEffect { Color = Cyan, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.8 };
        face.Children.Add(At(new Rectangle { Width = 14, Height = 18, RadiusX = 6, RadiusY = 6, Fill = _eyeBrush, RenderTransform = _leftEye, Effect = eyeGlow }, 35, 44));
        face.Children.Add(At(new Rectangle { Width = 14, Height = 18, RadiusX = 6, RadiusY = 6, Fill = _eyeBrush, RenderTransform = _rightEye, Effect = eyeGlow }, 61, 44));
        face.Children.Add(_mouth);
        c.Children.Add(face);

        // Cheeks.
        var blush = new SolidColorBrush(Color.FromArgb(110, 0xFF, 0x7A, 0xB6));
        c.Children.Add(At(new Ellipse { Width = 10, Height = 6, Fill = blush }, 24, 68));
        c.Children.Add(At(new Ellipse { Width = 10, Height = 6, Fill = blush }, 76, 68));

        // Gentle floating.
        var bob = new TranslateTransform();
        c.RenderTransform = bob;
        bob.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -5, TimeSpan.FromSeconds(1.6))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        });
        return c;
    }

    private static UIElement At(UIElement e, double x, double y)
    {
        Canvas.SetLeft(e, x);
        Canvas.SetTop(e, y);
        return e;
    }

    // ------------------------------------------------------------------ moods

    private void ApplyMood(AgentMood mood)
    {
        _mood = mood;
        var (accent, title) = mood switch
        {
            AgentMood.Thinking => (Color.FromRgb(0xB4, 0x8C, 0xFF), "Thinking"),
            AgentMood.Working => (Cyan, "Working"),
            AgentMood.Talking => (Cyan, "DeskBot"),
            AgentMood.Paused => (Color.FromRgb(0xFF, 0x9F, 0x1A), "Waiting for you"),
            AgentMood.Asking => (Color.FromRgb(0xFF, 0xD5, 0x4A), "Question"),
            _ => (Color.FromRgb(0x5C, 0xFF, 0x9D), "Done"),
        };
        _glow.Color = accent;
        _antennaGlow.Color = accent;
        _eyeBrush.Color = mood == AgentMood.Paused ? accent : Cyan;
        _moodTitle = title.ToUpperInvariant();
        UpdateTitle();
        _title.Foreground = new SolidColorBrush(mood is AgentMood.Working or AgentMood.Talking ? Purple : Darker(accent));

        // Eye shape: sleepy when waiting, squinting-happy when done, wide when asking.
        var eyeY = mood switch { AgentMood.Paused => 0.35, AgentMood.Happy => 0.45, AgentMood.Asking => 1.15, _ => 1.0 };
        var eyeX = mood == AgentMood.Asking ? 1.1 : 1.0;
        foreach (var eye in new[] { _leftEye, _rightEye })
        {
            eye.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            eye.ScaleY = eyeY;
            eye.ScaleX = eyeX;
        }

        // Looking up while thinking, otherwise straight ahead.
        _look.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(mood == AgentMood.Thinking ? 3 : 0, TimeSpan.FromMilliseconds(250)));
        _look.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(mood == AgentMood.Thinking ? -3 : 0, TimeSpan.FromMilliseconds(250)));

        _mouth.Data = Geometry.Parse(mood switch
        {
            AgentMood.Thinking => "M 49 74 L 61 73",          // pondering
            AgentMood.Paused => "M 49 74 L 61 74",            // patient
            AgentMood.Asking => "M 52 73 A 3 3 0 1 0 58 73 A 3 3 0 1 0 52 73", // "o"
            AgentMood.Happy => "M 44 70 Q 55 82 66 70",       // big smile
            _ => "M 46 71 Q 55 78 64 71",                     // smile
        });
    }

    private void Blink()
    {
        if (_mood is AgentMood.Paused or AgentMood.Happy) return;
        var normal = _mood == AgentMood.Asking ? 1.15 : 1.0;
        var blink = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(180) };
        blink.KeyFrames.Add(new LinearDoubleKeyFrame(normal, KeyTime.FromPercent(0)));
        blink.KeyFrames.Add(new LinearDoubleKeyFrame(0.1, KeyTime.FromPercent(0.5)));
        blink.KeyFrames.Add(new LinearDoubleKeyFrame(normal, KeyTime.FromPercent(1)));
        _leftEye.BeginAnimation(ScaleTransform.ScaleYProperty, blink);
        _rightEye.BeginAnimation(ScaleTransform.ScaleYProperty, blink);
    }

    private static Color Darker(Color c) => Color.FromRgb((byte)(c.R * 0.7), (byte)(c.G * 0.7), (byte)(c.B * 0.7));

    private void PlaceBottomRight()
    {
        if (!IsLoaded) return;
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - 8;
        Top = area.Bottom - ActualHeight - 8;
    }
}
