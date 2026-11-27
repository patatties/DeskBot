using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using DeskBot.Core;

namespace DeskBot.Agent;

/// <summary>Writes one run to .bot/logs/yyyy-MM-dd/HHmmss-task/ (run.log + screenshots).</summary>
internal sealed partial class RunLog
{
    private readonly object _lock = new();
    private readonly bool _saveScreenshots;
    private int _shotNumber;

    public string Folder { get; }
    public event Action<string>? Line;

    public RunLog(BotHome home, string task, bool saveScreenshots)
    {
        _saveScreenshots = saveScreenshots;
        var slug = Slug().Replace(task.ToLowerInvariant(), "-").Trim('-');
        if (slug.Length > 40) slug = slug[..40].Trim('-');
        Folder = Path.Combine(home.LogsDir, DateTime.Now.ToString("yyyy-MM-dd"), $"{DateTime.Now:HHmmss}-{slug}");
        Directory.CreateDirectory(Folder);
    }

    /// <summary>Writes a line to run.log and the Activity list. API keys and labeled passwords are masked.</summary>
    public void Write(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {Redactor.MaskSecrets(message)}";
        lock (_lock)
        {
            File.AppendAllText(Path.Combine(Folder, "run.log"), line + Environment.NewLine, new UTF8Encoding(false));
        }
        Line?.Invoke(line);
    }

    public void SaveScreenshot(byte[] png)
    {
        if (!_saveScreenshots) return;
        var n = Interlocked.Increment(ref _shotNumber);
        File.WriteAllBytes(Path.Combine(Folder, $"shot-{n:000}.png"), png);
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex Slug();
}
