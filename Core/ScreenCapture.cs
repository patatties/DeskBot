using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using WinForms = System.Windows.Forms;

namespace DeskBot.Core;

/// <summary>
/// A screenshot as sent to the model. The model's coordinates are in screenshot pixels;
/// <see cref="ToScreen"/> converts them back to real screen pixels.
/// </summary>
public sealed record Shot(byte[] Png, int Width, int Height, double Scale, Rectangle ScreenBounds)
{
    public (int X, int Y) ToScreen(double x, double y)
    {
        var sx = ScreenBounds.Left + (int)Math.Round(x / Scale);
        var sy = ScreenBounds.Top + (int)Math.Round(y / Scale);
        sx = Math.Clamp(sx, ScreenBounds.Left, ScreenBounds.Right - 1);
        sy = Math.Clamp(sy, ScreenBounds.Top, ScreenBounds.Bottom - 1);
        return (sx, sy);
    }

    /// <summary>A real screen point in this screenshot's pixels, or null when it is outside the screenshot.</summary>
    public (int X, int Y)? FromScreen(int sx, int sy)
    {
        if (!ScreenBounds.Contains(sx, sy)) return null;
        return ((int)Math.Round((sx - ScreenBounds.Left) * Scale), (int)Math.Round((sy - ScreenBounds.Top) * Scale));
    }

    /// <summary>True when this is a screenshot of one window instead of a whole screen.</summary>
    public bool IsWindow { get; init; }
}

internal static class ScreenCapture
{
    // Image limits for models that use the computer toolset.
    private const int ApiMaxLongEdge = 2576;
    private const int ApiMaxVisualTokens = 4784;

    /// <summary>
    /// The screens, numbered for the agent: 1 = the main screen, then the others from left to right.
    /// Bounds are real pixels in Windows' combined desktop coordinates.
    /// </summary>
    public static IReadOnlyList<Rectangle> Screens()
    {
        var all = WinForms.Screen.AllScreens;
        if (all.Length == 0) throw new InvalidOperationException("No screen found.");
        return all.OrderByDescending(s => s.Primary).ThenBy(s => s.Bounds.Left).ThenBy(s => s.Bounds.Top)
                  .Select(s => s.Bounds).ToList();
    }

    /// <summary>"Screen 2: 1920x1080, right of the main screen" style descriptions.</summary>
    public static string DescribeScreens()
    {
        var screens = Screens();
        var main = screens[0];
        var lines = new List<string>();
        for (var i = 0; i < screens.Count; i++)
        {
            var b = screens[i];
            string where;
            if (i == 0) where = "main screen";
            else
            {
                var parts = new List<string>();
                if (b.Left >= main.Right) parts.Add("right of");
                else if (b.Right <= main.Left) parts.Add("left of");
                if (b.Top >= main.Bottom) parts.Add("below");
                else if (b.Bottom <= main.Top) parts.Add("above");
                where = (parts.Count == 0 ? "overlapping" : string.Join(" and ", parts)) + " the main screen";
            }
            lines.Add($"screen {i + 1}: {b.Width}x{b.Height}, {where}");
        }
        return string.Join("; ", lines);
    }

    /// <summary>Captures one screen (index into <see cref="Screens"/>), scaled so the long side is at most maxLongEdge.</summary>
    /// <param name="agentPoint">Where the agent's last mouse action went (real screen pixels); drawn as a magenta crosshair.</param>
    /// <param name="drawUserCursor">Draw the real mouse pointer. Off while sharing the computer: then it is the user's pointer, not the agent's.</param>
    public static Shot Capture(int screenIndex, int maxLongEdge, Point? agentPoint = null, bool drawUserCursor = true)
    {
        var screens = Screens();
        return CaptureRect(screens[Math.Clamp(screenIndex, 0, screens.Count - 1)], maxLongEdge, agentPoint, drawUserCursor);
    }

    /// <summary>Captures any screen rectangle (a screen, or one window), scaled like <see cref="Capture"/>.</summary>
    public static Shot CaptureRect(Rectangle bounds, int maxLongEdge, Point? agentPoint = null, bool drawUserCursor = true)
    {
        using var full = Grab(bounds);

        // Wide screens (e.g. 3440x1440 ultrawide) would become too low to read at the normal long-edge limit:
        // keep at least 720 pixels of height (still within the API's size and token limits).
        var minHeightScale = Math.Min(1.0, 720.0 / bounds.Height);
        var longEdge = Math.Max(maxLongEdge, (int)Math.Round(Math.Max(bounds.Width, bounds.Height) * minHeightScale));
        var scale = FitScale(bounds.Width, bounds.Height, longEdge);

        if (drawUserCursor) DrawCursor(full, bounds);
        if (agentPoint is { } ap) DrawAgentMarker(full, bounds, ap, 1 / Math.Min(1.0, scale));
        if (scale >= 0.999) return new Shot(ToPng(full), bounds.Width, bounds.Height, 1.0, bounds);

        var (w, h) = ((int)Math.Round(bounds.Width * scale), (int)Math.Round(bounds.Height * scale));
        using var small = Resize(full, w, h);
        // Use the real ratio after rounding so coordinates map back exactly.
        return new Shot(ToPng(small), w, h, (double)w / bounds.Width, bounds);
    }

    /// <summary>
    /// A close-up of a region given in coordinates of <paramref name="reference"/>.
    /// Coordinates the model uses afterwards stay in the full-screenshot space.
    /// </summary>
    public static byte[] Zoom(Shot reference, double x0, double y0, double x1, double y1, int maxLongEdge, Point? agentPoint = null)
    {
        var (ax, ay) = reference.ToScreen(Math.Min(x0, x1), Math.Min(y0, y1));
        var (bx, by) = reference.ToScreen(Math.Max(x0, x1), Math.Max(y0, y1));
        var rect = Rectangle.FromLTRB(ax, ay, Math.Max(bx, ax + 8), Math.Max(by, ay + 8));
        using var region = Grab(rect);
        var scale = FitScale(rect.Width, rect.Height, maxLongEdge, allowUpscale: true);
        if (agentPoint is { } ap) DrawAgentMarker(region, rect, ap, 1 / scale);
        if (Math.Abs(scale - 1) < 0.001) return ToPng(region);
        using var resized = Resize(region, (int)Math.Round(rect.Width * scale), (int)Math.Round(rect.Height * scale));
        return ToPng(resized);
    }

    private static double FitScale(int width, int height, int maxLongEdge, bool allowUpscale = false)
    {
        var limit = Math.Min(maxLongEdge, ApiMaxLongEdge);
        var scale = (double)limit / Math.Max(width, height);
        if (!allowUpscale) scale = Math.Min(1.0, scale);
        else scale = Math.Min(scale, 4.0);
        // Respect the visual-token budget: ceil(w/28) * ceil(h/28) <= 4784.
        while (Math.Ceiling(width * scale / 28) * Math.Ceiling(height * scale / 28) > ApiMaxVisualTokens)
            scale *= 0.95;
        return scale;
    }

    private static Bitmap Grab(Rectangle rect)
    {
        var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format24bppRgb);
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(rect.Left, rect.Top, 0, 0, rect.Size, CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            bmp.Dispose();
            throw new InvalidOperationException("Could not capture the screen. The display may be locked or a secure prompt (UAC) is open.");
        }
    }

    /// <summary>Draws the mouse pointer into the screenshot so the model can see where it is.</summary>
    private static void DrawCursor(Bitmap bmp, Rectangle bounds)
    {
        try
        {
            var (x, y) = InputController.CursorPosition();
            if (!bounds.Contains(x, y)) return;
            using var g = Graphics.FromImage(bmp);
            WinForms.Cursors.Arrow.Draw(g, new Rectangle(x - bounds.Left, y - bounds.Top, 32, 32));
        }
        catch
        {
            // The pointer is a nice-to-have; never fail a screenshot over it.
        }
    }

    /// <summary>
    /// Marks the agent's own pointer: a magenta ring with four ticks and a dot exactly on the point, with a dark
    /// outline so it shows on any background. The centre stays mostly open so the target stays readable.
    /// <paramref name="size"/> = source pixels per output pixel, so the marker has the same size in every screenshot.
    /// </summary>
    private static void DrawAgentMarker(Bitmap bmp, Rectangle bounds, Point screenPoint, double size)
    {
        if (!bounds.Contains(screenPoint)) return;
        try
        {
            float cx = screenPoint.X - bounds.Left, cy = screenPoint.Y - bounds.Top;
            float s = (float)size, ring = 11 * s, tickOut = 17 * s, dot = 1.8f * s;
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var magenta = Color.FromArgb(255, 0, 220);
            foreach (var (color, width) in new[] { (Color.FromArgb(200, 20, 0, 30), 4.5f * s), (magenta, 2.2f * s) })
            {
                using var pen = new Pen(color, width);
                g.DrawEllipse(pen, cx - ring, cy - ring, ring * 2, ring * 2);
                g.DrawLine(pen, cx - tickOut, cy, cx - ring, cy);
                g.DrawLine(pen, cx + ring, cy, cx + tickOut, cy);
                g.DrawLine(pen, cx, cy - tickOut, cx, cy - ring);
                g.DrawLine(pen, cx, cy + ring, cx, cy + tickOut);
            }
            using var brush = new SolidBrush(magenta);
            g.FillEllipse(brush, cx - dot, cy - dot, dot * 2, dot * 2);
        }
        catch
        {
            // A missing marker must never fail a screenshot.
        }
    }

    private static Bitmap Resize(Bitmap src, int w, int h)
    {
        var dst = new Bitmap(Math.Max(1, w), Math.Max(1, h), PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.DrawImage(src, 0, 0, dst.Width, dst.Height);
        return dst;
    }

    private static byte[] ToPng(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }
}
