using System.IO;
using System.Text;

namespace DeskBot.Core;

/// <summary>
/// The ".bot" folder next to DeskBot.exe. It holds everything the agent uses:
/// config, encrypted keys, instructions, memory, skills and logs.
/// When it does not exist, it is created with default files.
/// </summary>
public sealed class BotHome
{
    public const string FolderName = ".bot";

    public string ExeDir { get; }
    public string Root { get; }
    public bool CreatedNew { get; private set; }

    public string ConfigPath => Path.Combine(Root, "config.json");
    public string SecretsPath => Path.Combine(Root, "secrets.dat");
    public string InstructionsDir => Path.Combine(Root, "instructions");
    public string MemoryDir => Path.Combine(Root, "memory");
    public string SkillsDir => Path.Combine(Root, "skills");
    public string LogsDir => Path.Combine(Root, "logs");
    /// <summary>
    /// Observe mode: what DeskBot saw the user do (raw events, journal, workflows, profile). Deliberately not one of
    /// the <see cref="KnowledgeFolders"/>: nothing here reaches the agent's prompt until the user moves it there.
    /// </summary>
    public string ObserveDir => Path.Combine(Root, "observe");

    /// <summary>Folders whose Markdown files are loaded into the agent's prompt.</summary>
    public IReadOnlyList<(string Title, string Dir)> KnowledgeFolders =>
    [
        ("Instructions", InstructionsDir),
        ("Memory", MemoryDir),
        ("Skills", SkillsDir),
    ];

    private BotHome(string exeDir)
    {
        ExeDir = exeDir;
        Root = Path.Combine(exeDir, FolderName);
    }

    public static BotHome Locate()
    {
        var exePath = Environment.ProcessPath;
        var dir = exePath is null ? AppContext.BaseDirectory : Path.GetDirectoryName(exePath)!;
        return new BotHome(dir);
    }

    /// <summary>Creates the folder and any missing default files. Never overwrites existing files.</summary>
    public void EnsureExists()
    {
        CreatedNew = !Directory.Exists(Root);
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(InstructionsDir);
        Directory.CreateDirectory(MemoryDir);
        Directory.CreateDirectory(SkillsDir);
        Directory.CreateDirectory(LogsDir);

        if (CreatedNew)
        {
            // Hide the folder like other dot-folders; it stays reachable from the app.
            try { File.SetAttributes(Root, File.GetAttributes(Root) | FileAttributes.Hidden); } catch { }
        }

        WriteIfMissing(Path.Combine(Root, "_README.md"), DefaultFiles.Readme);
        WriteIfMissing(Path.Combine(InstructionsDir, "system.md"), DefaultFiles.SystemInstructions);
        WriteIfMissing(Path.Combine(MemoryDir, "about-me.md"), DefaultFiles.AboutMe);
        WriteIfMissing(Path.Combine(SkillsDir, "_how-skills-work.md"), DefaultFiles.SkillsHelp);
    }

    private static void WriteIfMissing(string path, string content)
    {
        if (!File.Exists(path)) File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    /// <summary>All editable text files in .bot (relative paths), for the Memory &amp; docs tab.</summary>
    public IEnumerable<string> ListEditableFiles()
    {
        var files = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(Root, path);
            if (rel.StartsWith("logs" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            if (rel.StartsWith("runtime" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".md" or ".txt" or ".json") files.Add(rel);
        }
        return files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Resolves a relative path inside .bot and refuses anything that escapes it.</summary>
    public string ResolveInside(string relativePath)
    {
        var full = Path.GetFullPath(Path.Combine(Root, relativePath));
        var rootWithSep = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Path is outside the .bot folder.");
        return full;
    }

    private string LastTaskPath => Path.Combine(Root, "runtime", "last-task.txt");

    /// <summary>The task text that was started last time, shown again after a restart.</summary>
    public string? LoadLastTask()
    {
        try { return File.Exists(LastTaskPath) ? File.ReadAllText(LastTaskPath) : null; }
        catch (IOException) { return null; }
    }

    public void SaveLastTask(string task)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LastTaskPath)!);
            File.WriteAllText(LastTaskPath, task, new UTF8Encoding(false));
        }
        catch (IOException) { /* not important enough to bother the user */ }
    }

    private string ResumePath => Path.Combine(Root, "runtime", "resume-task.txt");

    /// <summary>Remembers a task to continue after DeskBot restarts (for an update).</summary>
    public void SaveResume(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ResumePath)!);
        File.WriteAllText(ResumePath, text, new UTF8Encoding(false));
    }

    /// <summary>The task to continue after a restart, if one was saved in the last 30 minutes. Removes it.</summary>
    public string? TakeResume()
    {
        try
        {
            if (!File.Exists(ResumePath)) return null;
            var fresh = DateTime.Now - File.GetLastWriteTime(ResumePath) < TimeSpan.FromMinutes(30);
            var text = File.ReadAllText(ResumePath);
            File.Delete(ResumePath);
            return fresh && text.Trim().Length > 0 ? text : null;
        }
        catch (IOException) { return null; }
    }

    public void DiscardResume()
    {
        try { File.Delete(ResumePath); } catch (IOException) { }
    }

    /// <summary>Deletes all saved screenshots in the logs. Returns how many were deleted.</summary>
    public int DeleteScreenshots()
    {
        var count = 0;
        foreach (var png in Directory.EnumerateFiles(LogsDir, "*.png", SearchOption.AllDirectories).ToList())
        {
            try { File.Delete(png); count++; } catch { /* in use: skip */ }
        }
        return count;
    }

    public void CleanupOldLogs(int retentionDays)
    {
        if (retentionDays <= 0) return;
        var cutoff = DateTime.Now.Date.AddDays(-retentionDays);
        foreach (var dir in Directory.EnumerateDirectories(LogsDir))
        {
            if (DateTime.TryParse(Path.GetFileName(dir), out var day) && day < cutoff)
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* in use or locked: try next start */ }
            }
        }
    }
}
