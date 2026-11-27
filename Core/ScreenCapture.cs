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
    public static Shot Capture(int screenIndex, int maxLongEdge, Point? agentPoint = null, bool drawUserCursor = true,
        IReadOnlyList<ElementMark>? marks = null)
    {
        var screens = Screens();
        return CaptureRect(screens[Math.Clamp(screenIndex, 0, screens.Count - 1)], maxLongEdge, agentPoint, drawUserCursor, marks);
    }

    /// <summary>Captures any screen rectangle (a screen, or one window), scaled like <see cref="Capture"/>.</summary>
    /// <param name="marks">Clickable elements to number on the image (click by number instead of coordinates).</param>
    public static Shot CaptureRect(Rectangle bounds, int maxLongEdge, Point? agentPoint = null, bool drawUserCursor = true,
        IReadOnlyList<ElementMark>? marks = null)
    {
        using var full = Grab(bounds);

        // Wide screens (e.g. 3440x1440 ultrawide) would become too low to read at the normal long-edge limit:
        // keep at least 720 pixels of height (still within the API's size and token limits).
        var minHeightScale = Math.Min(1.0, 720.0 / bounds.Height);
        var longEdge = Math.Max(maxLongEdge, (int)Math.Round(Math.Max(bounds.Width, bounds.Height) * minHeightScale));
        var scale = FitScale(bounds.Width, bounds.Height, longEdge);

        if (drawUserCursor) DrawCursor(full, bounds);
        var (w, h) = scale >= 0.999
            ? (bounds.Width, bounds.Height)
            : ((int)Math.Round(bounds.Width * scale), (int)Math.Round(bounds.Height * scale));
        using var output = scale >= 0.999 ? new Bitmap(full) : Resize(full, w, h);
        // Use the real ratio after rounding so coordinates map back exactly.
        var k = (double)w / bounds.Width;

        // Numbers and the pointer marker are drawn on the final image, so they stay sharp and readable.
        if (marks is { Count: > 0 }) DrawMarks(output, bounds, marks, k);
        if (agentPoint is { } ap) DrawAgentMarker(output, OutputSpace(bounds, ap, k), 1);
        return new Shot(ToPng(output), w, h, k, bounds);
    }

    /// <summary>
    /// Numbers each clickable element: a thin outline plus a small numbered badge at its top-left corner. The badge
    /// colour alternates so neighbouring numbers stay apart.
    /// </summary>
    private static void DrawMarks(Bitmap bmp, Rectangle bounds, IReadOnlyList<ElementMark> marks, double k)
    {
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.None;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Segoe UI", 10f, FontStyle.Bold, GraphicsUnit.Pixel);
            Color[] colors = [Color.FromArgb(230, 255, 140, 0), Color.FromArgb(230, 0, 150, 210)];
            foreach (var m in marks)
            {
                var r = new RectangleF((float)((m.ScreenRect.Left - bounds.Left) * k), (float)((m.ScreenRect.Top - bounds.Top) * k),
                                       (float)(m.ScreenRect.Width * k), (float)(m.ScreenRect.Height * k));
                var color = colors[m.Id % 2];
                using (var pen = new Pen(Color.FromArgb(160, color), 1)) g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
                var label = m.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var size = g.MeasureString(label, font);
                var bx = Math.Clamp(r.X, 0, bmp.Width - size.Width);
                var by = Math.Clamp(r.Y, 0, bmp.Height - size.Height);
                using (var back = new SolidBrush(color)) g.FillRectangle(back, bx, by, size.Width, size.Height - 1);
                g.DrawString(label, font, Brushes.White, bx, by - 1);
            }
        }
        catch
        {
            // Missing numbers must never fail a screenshot.
        }
    }

    /// <summary>
    /// A close-up of a region given in coordinates of <paramref name="reference"/>, with a labelled grid whose labels
    /// are FULL-screenshot coordinates: the model reads the exact coordinates off the image instead of converting.
    /// </summary>
    public static byte[] Zoom(Shot reference, double x0, double y0, double x1, double y1, int maxLongEdge, Point? agentPoint = null)
    {
        var (ax, ay) = reference.ToScreen(Math.Min(x0, x1), Math.Min(y0, y1));
        var (bx, by) = reference.ToScreen(Math.Max(x0, x1), Math.Max(y0, y1));
        var rect = Rectangle.FromLTRB(ax, ay, Math.Max(bx, ax + 8), Math.Max(by, ay + 8));
        return GridImage(reference, rect, Math.Min(maxLongEdge, 1400), agentPoint);
    }

    /// <summary>
    /// A sharp close-up around the agent's pointer (about <paramref name="radiusShotPx"/> screenshot pixels each way),
    /// with the crosshair and a labelled grid in full-screenshot coordinates. Sent after pointer moves and clicks where
    /// no UI element could help, so the model sees exactly where it is relative to the target (games, canvases).
    /// </summary>
    public static byte[] PointerCloseup(Shot reference, Point agentPoint, int radiusShotPx = 70)
    {
        var r = (int)Math.Round(radiusShotPx / Math.Max(0.05, reference.Scale));
        var rect = Rectangle.Intersect(
            Rectangle.FromLTRB(agentPoint.X - r, agentPoint.Y - r, agentPoint.X + r, agentPoint.Y + r), reference.ScreenBounds);
        if (rect.Width < 8 || rect.Height < 8) rect = reference.ScreenBounds;
        return GridImage(reference, rect, 560, agentPoint);
    }

    /// <summary>Grabs a real-pixel rectangle, scales it to fit, draws the pointer marker and the coordinate grid.</summary>
    private static byte[] GridImage(Shot reference, Rectangle rect, int maxLongEdge, Point? agentPoint)
    {
        using var region = Grab(rect);
        var scale = FitScale(rect.Width, rect.Height, maxLongEdge, allowUpscale: true);
        var (w, h) = ((int)Math.Round(rect.Width * scale), (int)Math.Round(rect.Height * scale));
        using var output = Math.Abs(scale - 1) < 0.001 ? new Bitmap(region) : Resize(region, w, h);
        DrawGrid(output, reference, rect, (double)output.Width / rect.Width);
        if (agentPoint is { } ap) DrawAgentMarker(output, OutputSpace(rect, ap, (double)output.Width / rect.Width), 1);
        return ToPng(output);
    }

    /// <summary>Maps a real screen point into an output image of <paramref name="rect"/> scaled by <paramref name="k"/>.</summary>
    private static (Rectangle Bounds, Point Point) OutputSpace(Rectangle rect, Point real, double k) =>
        (new Rectangle(0, 0, (int)Math.Ceiling(rect.Width * k), (int)Math.Ceiling(rect.Height * k)),
         new Point((int)Math.Round((real.X - rect.Left) * k), (int)Math.Round((real.Y - rect.Top) * k)));

    private static void DrawAgentMarker(Bitmap bmp, (Rectangle Bounds, Point Point) at, double size) =>
        DrawAgentMarker(bmp, at.Bounds, at.Point, size);

    /// <summary>
    /// Thin grid lines with labels (full-screenshot coordinates) along the top and left edges. The step is a round
    /// number chosen so that there are about 6 to 12 labels across.
    /// </summary>
    private static void DrawGrid(Bitmap bmp, Shot reference, Rectangle rect, double k)
    {
        try
        {
            // Full-screenshot coordinates covered by this image.
            double sx0 = (rect.Left - reference.ScreenBounds.Left) * reference.Scale, sx1 = (rect.Right - reference.ScreenBounds.Left) * reference.Scale;
            double sy0 = (rect.Top - reference.ScreenBounds.Top) * reference.Scale, sy1 = (rect.Bottom - reference.ScreenBounds.Top) * reference.Scale;
            var span = Math.Max(sx1 - sx0, sy1 - sy0);
            var step = new[] { 2, 5, 10, 20, 25, 50, 100, 200, 250, 500 }.FirstOrDefault(s => span / s <= 12, 1000);

            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.None;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var line = new Pen(Color.FromArgb(110, 0, 200, 255), 1);
            using var font = new Font("Segoe UI", 9f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.White);
            using var back = new SolidBrush(Color.FromArgb(190, 0, 60, 90));

            float ToOutX(double s) => (float)(((reference.ScreenBounds.Left + s / reference.Scale) - rect.Left) * k);
            float ToOutY(double s) => (float)(((reference.ScreenBounds.Top + s / reference.Scale) - rect.Top) * k);

            for (var v = Math.Ceiling(sx0 / step) * step; v <= sx1; v += step)
            {
                var x = ToOutX(v);
                g.DrawLine(line, x, 0, x, bmp.Height);
                var label = ((int)v).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var size = g.MeasureString(label, font);
                g.FillRectangle(back, x + 1, 0, size.Width, size.Height);
                g.DrawString(label, font, textBrush, x + 1, 0);
            }
            for (var v = Math.Ceiling(sy0 / step) * step; v <= sy1; v += step)
            {
                var y = ToOutY(v);
                g.DrawLine(line, 0, y, bmp.Width, y);
                if (y < 14) continue; // the top row holds the x labels
                var label = ((int)v).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var size = g.MeasureString(label, font);
                g.FillRectangle(back, 0, y + 1, size.Width, size.Height);
                g.DrawString(label, font, textBrush, 0, y + 1);
            }
        }
        catch
        {
            // A missing grid must never fail a zoom.
        }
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
