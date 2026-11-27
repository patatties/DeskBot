using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBot.Core;

namespace DeskBot.Agent;

/// <summary>
/// A model's systematic aiming error, as a correction in relative coordinates (0..1 of the image):
/// true = A * model + B, per axis. Found by showing the model dots at known places.
/// </summary>
public sealed record AimFit(double Ax, double Bx, double Ay, double By, double ErrorPx, bool Applied, DateTime When, string Note)
{
    /// <summary>The corrected point for a point the model gave on an image of width x height.</summary>
    public (double X, double Y) Correct(double x, double y, int width, int height) =>
        ((Ax * (x / width) + Bx) * width, (Ay * (y / height) + By) * height);
}

/// <summary>
/// Measures, once per model, whether it points systematically beside the target (common when a provider resizes images,
/// or a model family thinks in another coordinate system) and corrects that. Stored in .bot\runtime\calibration.json.
/// Only for non-Claude API models; Claude is trained on screen coordinates.
/// </summary>
internal static class Calibration
{
    private static readonly (double X, double Y)[] Dots =
    [
        (0.08, 0.10), (0.92, 0.12), (0.50, 0.50), (0.12, 0.90), (0.88, 0.88), (0.30, 0.70), (0.70, 0.30),
    ];

    private static string FilePath(BotHome home) => Path.Combine(home.Root, "runtime", "calibration.json");

    public static string Key(string service, string model) => $"{service}|{model}".ToLowerInvariant();

    public static AimFit? Load(BotHome home, string key)
    {
        try
        {
            var all = JsonSerializer.Deserialize<Dictionary<string, AimFit>>(File.ReadAllText(FilePath(home)));
            return all is not null && all.TryGetValue(key, out var fit) ? fit : null;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(BotHome home, string key, AimFit fit)
    {
        Dictionary<string, AimFit> all;
        try { all = JsonSerializer.Deserialize<Dictionary<string, AimFit>>(File.ReadAllText(FilePath(home))) ?? new(); }
        catch { all = new(); }
        all[key] = fit;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath(home))!);
        File.WriteAllText(FilePath(home), JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    /// <summary>Forgets all measurements (Settings): every model is measured again at its next task.</summary>
    public static void ForgetAll(BotHome home)
    {
        try { File.Delete(FilePath(home)); } catch (IOException) { }
    }

    /// <summary>
    /// Shows the model a test image of the same size as the real screenshots, with numbered dots, and asks where they are.
    /// Returns null when the model gives no usable answer (then nothing is corrected).
    /// </summary>
    public static async Task<AimFit?> MeasureAsync(ChatEndpoint endpoint, string model, int width, int height, CancellationToken ct)
    {
        var png = TestImage(width, height);
        var prompt =
            $"This image is {width}x{height} pixels. It shows {Dots.Length} numbered red dots. Reply with ONLY a JSON object that maps " +
            "each number to the [x, y] pixel coordinates of the centre of its dot, origin top left, for example " +
            "{\"1\": [120, 80], \"2\": [900, 95]}. No other text.";
        string answer;
        try
        {
            answer = await ChatCompletionsSession.AskWithImageAsync(endpoint, model, prompt, png, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }

        return Evaluate(answer, width, height);
    }

    /// <summary>Turns the model's answer into a correction (null when it is not usable). Separate so it can be tested.</summary>
    internal static AimFit? Evaluate(string answer, int width, int height)
    {
        var points = Parse(answer);
        var pairs = new List<(double Mx, double My, double Tx, double Ty)>();
        for (var i = 0; i < Dots.Length; i++)
            if (points.TryGetValue(i + 1, out var p)) pairs.Add((p.X / width, p.Y / height, Dots[i].X, Dots[i].Y));
        if (pairs.Count < 5) return null;

        var (ax, bx) = LinearFit(pairs.Select(q => (q.Mx, q.Tx)).ToList());
        var (ay, by) = LinearFit(pairs.Select(q => (q.My, q.Ty)).ToList());
        var fit = new AimFit(ax, bx, ay, by, 0, false, DateTime.Now, "");

        // How well the correction explains the answers (pixels), and how big the correction is.
        var residual = Math.Sqrt(pairs.Average(q =>
        {
            var (cx, cy) = fit.Correct(q.Mx * width, q.My * height, width, height);
            return Math.Pow(cx - q.Tx * width, 2) + Math.Pow(cy - q.Ty * height, 2);
        }));
        var rawError = Math.Sqrt(pairs.Average(q => Math.Pow((q.Mx - q.Tx) * width, 2) + Math.Pow((q.My - q.Ty) * height, 2)));
        var sane = ax is > 0.5 and < 2 && ay is > 0.5 and < 2 && Math.Abs(bx) < 0.3 && Math.Abs(by) < 0.3;
        // Apply only when the model is consistent (small residual) and the correction clearly helps.
        var applied = sane && residual < Math.Max(10, 0.02 * width) && rawError - residual > 6;
        var note = $"aim error {rawError:0} px before, {residual:0} px after correction";
        return fit with { ErrorPx = residual, Applied = applied, Note = note };
    }

    private static (double A, double B) LinearFit(List<(double X, double Y)> data)
    {
        var mx = data.Average(d => d.X);
        var my = data.Average(d => d.Y);
        var sxx = data.Sum(d => (d.X - mx) * (d.X - mx));
        if (sxx < 1e-9) return (1, 0);
        var a = data.Sum(d => (d.X - mx) * (d.Y - my)) / sxx;
        return (a, my - a * mx);
    }

    private static Dictionary<int, (double X, double Y)> Parse(string answer)
    {
        var result = new Dictionary<int, (double, double)>();
        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) return result;
        try
        {
            if (JsonNode.Parse(answer[start..(end + 1)]) is not JsonObject obj) return result;
            foreach (var (k, v) in obj)
            {
                if (!int.TryParse(k.Trim(), out var n) || v is not JsonArray a || a.Count < 2) continue;
                if (double.TryParse(a[0]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                    double.TryParse(a[1]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                    result[n] = (x, y);
            }
        }
        catch (JsonException) { }
        return result;
    }

    /// <summary>A dark image like a screen, with red numbered dots at known places.</summary>
    private static byte[] TestImage(int width, int height)
    {
        using var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(38, 40, 52));
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var font = new Font("Segoe UI", 16f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var outline = new Pen(Color.White, 2);
            for (var i = 0; i < Dots.Length; i++)
            {
                float x = (float)(Dots[i].X * width), y = (float)(Dots[i].Y * height);
                g.FillEllipse(Brushes.Red, x - 9, y - 9, 18, 18);
                g.DrawEllipse(outline, x - 9, y - 9, 18, 18);
                g.DrawString((i + 1).ToString(CultureInfo.InvariantCulture), font, Brushes.White, x + 13, y - 12);
            }
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }
}
