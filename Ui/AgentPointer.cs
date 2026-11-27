using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using DeskBot.Core;

namespace DeskBot.Ui;

/// <summary>
/// The agent's own mouse pointer: an arrow with a rotating rainbow neon outline. It glides smoothly
/// to where the agent is about to act. Click-through and left out of the agent's screenshots.
/// </summary>
internal sealed class AgentPointer : Window
{
    /// <summary>The arrow tip, in window units (DIPs). The tip is placed exactly on the target point.</summary>
    private const double TipX = 12, TipY = 10;
    public static readonly TimeSpan GlideTime = TimeSpan.FromMilliseconds(200);

    private IntPtr _hwnd;
    private (int X, int Y)? _at;
    private int _glideVersion;

    public AgentPointer()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 56;
        Height = 64;
        Focusable = false;

        // Classic arrow shape with its tip at (TipX, TipY).
        var arrow = Geometry.Parse("M 12,10 L 12,44 L 20,36.5 L 25.5,48.5 L 31,46 L 25.5,34.5 L 36,34 Z");

        // Rainbow gradient that keeps turning around the outline.
        var rainbow = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            RelativeTransform = new RotateTransform(0, 0.5, 0.5),
        };
        foreach (var (color, offset) in new (string, double)[]
                 {
                     ("#FF3B3B", 0.00), ("#FF9F1A", 0.16), ("#FFE53B", 0.32), ("#3BFF7A", 0.48),
                     ("#3BE8FF", 0.64), ("#5C6BFF", 0.80), ("#E03BFF", 0.92), ("#FF3B3B", 1.00),
                 })
        {
            rainbow.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(color), offset));
        }
        ((RotateTransform)rainbow.RelativeTransform).BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = RepeatBehavior.Forever });

        var canvas = new Canvas();
        // Soft neon glow behind the arrow.
        canvas.Children.Add(new Path
        {
            Data = arrow, Stroke = rainbow, StrokeThickness = 7, StrokeLineJoin = PenLineJoin.Round,
            Effect = new BlurEffect { Radius = 7 }, Opacity = 0.85,
        });
        // The arrow itself: dark body, crisp rainbow edge.
        canvas.Children.Add(new Path
        {
            Data = arrow, Fill = new SolidColorBrush(Color.FromArgb(235, 0x1C, 0x16, 0x4A)),
            Stroke = rainbow, StrokeThickness = 2.4, StrokeLineJoin = PenLineJoin.Round,
        });
        // Small "AI" badge.
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x8E, 0x44, 0xFF)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(3, 0, 3, 1),
            Child = new TextBlock { Text = "AI", FontSize = 9, FontWeight = FontWeights.Bold, Foreground = Brushes.White },
        };
        Canvas.SetLeft(badge, 30);
        Canvas.SetTop(badge, 44);
        canvas.Children.Add(badge);
        Content = canvas;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeOverlay(_hwnd, clickThrough: true);
        };
    }

    /// <summary>
    /// Glides the arrow to a screen point (real pixels) in 200 ms. The task completes when it has arrived,
    /// so the click can follow right after, where the user sees the arrow.
    /// </summary>
    public async Task GlideToAsync(int x, int y)
    {
        if (!IsVisible) Show();
        var version = ++_glideVersion;
        var from = _at ?? InputController.CursorPosition();
        var start = DateTime.UtcNow;
        while (true)
        {
            var t = Math.Min(1.0, (DateTime.UtcNow - start).TotalMilliseconds / GlideTime.TotalMilliseconds);
            var ease = 1 - Math.Pow(1 - t, 3); // ease-out: fast start, gentle landing
            PlaceTip((int)Math.Round(from.X + (x - from.X) * ease), (int)Math.Round(from.Y + (y - from.Y) * ease));
            if (t >= 1 || version != _glideVersion) break;
            await Task.Delay(10);
        }
        _at = (x, y);
    }

    public void HidePointer()
    {
        _glideVersion++;
        _at = null;
        Hide();
    }

    private void PlaceTip(int x, int y)
    {
        if (_hwnd == IntPtr.Zero) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST,
            x - (int)Math.Round(TipX * dpi.DpiScaleX), y - (int)Math.Round(TipY * dpi.DpiScaleY), 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }
}
