using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeskBot.Core;

namespace DeskBot.Agent;

/// <summary>DeskBot's own tools: asking the user, and saving memory and skills into .bot.</summary>
internal sealed partial class BotTools
{
    public const string AskUser = "ask_user";
    public const string SaveMemory = "save_memory";
    public const string SaveSkill = "save_skill";
    public const string OpenBrowser = "open_browser";
    public const string SwitchScreen = "switch_screen";
    public const string ReadWindow = "read_window";
    public const string WindowScreenshot = "window_screenshot";
    public const string ClickElement = "click_element";
    // Chat tools: the bot manages its own notes and looks at past runs. No screen, mouse or keyboard.
    public const string ListNotes = "list_notes";
    public const string ReadNote = "read_note";
    public const string WriteNote = "write_note";
    public const string DeleteNote = "delete_note";
    public const string ListRuns = "list_runs";
    public const string ReadRun = "read_run";

    /// <summary>The tools a chat conversation may use (anything else is refused).</summary>
    public static readonly HashSet<string> ChatToolNames =
        [ListNotes, ReadNote, WriteNote, DeleteNote, ListRuns, ReadRun, SaveMemory, SaveSkill];

    private static readonly string[] NoteFolders = ["instructions", "memory", "skills"];

    /// <summary>Tools for the chat: reading and changing the bot's own notes, and looking at past runs.</summary>
    public static IReadOnlyList<CustomTool> ChatDefinitions(bool allowLearning)
    {
        var list = new List<CustomTool>
        {
            new(ListNotes,
                "List DeskBot's own notes: instructions/ (how the user wants it to work), memory/ (facts) and skills/ " +
                "(procedures), with their size and last change. Files starting with '_' are help files that are not given to the agent.",
                new Dictionary<string, JsonElement>(), []),
            new(ReadNote, "Read one note, e.g. 'memory/about-me.md' or 'skills/export-pdf.md'.",
                Props(("path", "string", "Path inside .bot: instructions/…, memory/… or skills/… (a .md file).")), ["path"]),
            new(ListRuns, "List the most recent task runs (newest first) with their task and how they ended.",
                new Dictionary<string, JsonElement>
                {
                    ["count"] = JsonSerializer.SerializeToElement(new { type = "integer", minimum = 1, maximum = 50, description = "How many runs (default 10)." }),
                }, []),
            new(ReadRun, "Read the action log of one run (as listed by list_runs), to see what happened and why it failed or succeeded.",
                Props(("run", "string", "The run id from list_runs, e.g. '2026-11-27/213015-export-report'.")), ["run"]),
        };
        if (allowLearning)
        {
            list.Add(new(WriteNote,
                "Create or replace a note in instructions/, memory/ or skills/. Only when the user asked for this change in " +
                "this conversation. Show what you will write if it is a big change. Never store passwords or keys.",
                Props(("path", "string", "Path inside .bot, e.g. 'memory/outlook.md' (letters, digits and dashes; ends in .md)."),
                      ("content", "string", "The complete new content in Markdown.")),
                ["path", "content"]));
            list.Add(new(DeleteNote,
                "Delete a note in instructions/, memory/ or skills/. Only when the user clearly asked to delete exactly this note.",
                Props(("path", "string", "Path inside .bot, e.g. 'skills/old-procedure.md'.")), ["path"]));
            list.AddRange(Definitions(allowLearning: true).Where(t => t.Name is SaveMemory or SaveSkill));
        }
        return list;
    }

    /// <summary>Runs one chat tool. Returns the text for the tool result.</summary>
    public string Manage(ToolCall call)
    {
        string Arg(string key) => call.Input.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        switch (call.Name)
        {
            case ListNotes:
            {
                var sb = new StringBuilder();
                foreach (var folder in NoteFolders)
                {
                    var dir = Path.Combine(_home.Root, folder);
                    var files = Directory.Exists(dir)
                        ? Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
                        : [];
                    sb.AppendLine($"{folder}/ ({files.Count} files)");
                    foreach (var f in files)
                    {
                        var info = new FileInfo(f);
                        var rel = Path.GetRelativePath(_home.Root, f).Replace('\\', '/');
                        sb.AppendLine($"  {rel}  {info.Length:N0} bytes, changed {info.LastWriteTime:yyyy-MM-dd HH:mm}" +
                                      (info.Name.StartsWith('_') ? "  (help file, not given to the agent)" : ""));
                    }
                }
                return sb.ToString();
            }
            case ReadNote:
            {
                var path = NotePath(Arg("path"), mustExist: true);
                var text = File.ReadAllText(path);
                return text.Length > 30_000 ? text[..30_000] + "\n… (cut off)" : text;
            }
            case WriteNote:
            {
                var content = Arg("content");
                if (string.IsNullOrWhiteSpace(content)) throw new ArgumentException("content is empty.");
                if (content.Length > 30_000) throw new ArgumentException("content is longer than 30,000 characters.");
                var path = NotePath(Arg("path"), mustExist: false);
                var existed = File.Exists(path);
                File.WriteAllText(path, content.Trim() + Environment.NewLine, new UTF8Encoding(false));
                return $"{(existed ? "Replaced" : "Created")} {Path.GetRelativePath(_home.Root, path).Replace('\\', '/')}";
            }
            case DeleteNote:
            {
                var path = NotePath(Arg("path"), mustExist: true);
                File.Delete(path);
                return $"Deleted {Path.GetRelativePath(_home.Root, path).Replace('\\', '/')}";
            }
            case ListRuns:
            {
                var count = call.Input.TryGetValue("count", out var c) && c.TryGetInt32(out var n) ? Math.Clamp(n, 1, 50) : 10;
                var runs = RunFolders().Take(count).ToList();
                if (runs.Count == 0) return "No runs found (old logs are removed after the number of days set in Settings).";
                var sb = new StringBuilder();
                foreach (var dir in runs)
                {
                    var log = Path.Combine(dir, "run.log");
                    var lines = File.Exists(log) ? File.ReadAllLines(log) : [];
                    var task = lines.FirstOrDefault(l => l.Contains("Task: "))?.Split("Task: ", 2)[1] ?? "?";
                    var end = lines.LastOrDefault() ?? "";
                    sb.AppendLine($"- {Path.GetRelativePath(_home.LogsDir, dir).Replace('\\', '/')}: {Shorten(task, 120)}");
                    sb.AppendLine($"    last line: {Shorten(end, 160)}");
                }
                return sb.ToString();
            }
            case ReadRun:
            {
                var run = Arg("run").Replace('\\', '/').Trim('/');
                var dir = Path.GetFullPath(Path.Combine(_home.LogsDir, run));
                var logsRoot = Path.GetFullPath(_home.LogsDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!dir.StartsWith(logsRoot, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(dir))
                    throw new ArgumentException("Unknown run. Use an id from list_runs.");
                var log = Path.Combine(dir, "run.log");
                if (!File.Exists(log)) throw new ArgumentException("This run has no log.");
                var text = File.ReadAllText(log);
                return text.Length > 20_000 ? "… (start cut off)\n" + text[^20_000..] : text;
            }
            default:
                throw new InvalidOperationException($"Unknown tool '{call.Name}'.");
        }
    }

    /// <summary>A .md file inside instructions/, memory/ or skills/; anything else is refused.</summary>
    private string NotePath(string relative, bool mustExist)
    {
        relative = relative.Replace('\\', '/').Trim().TrimStart('/');
        if (relative.StartsWith(".bot/", StringComparison.OrdinalIgnoreCase)) relative = relative[5..];
        var folder = relative.Split('/')[0].ToLowerInvariant();
        if (!NoteFolders.Contains(folder) || !relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only .md files in instructions/, memory/ or skills/ can be used.");
        var full = _home.ResolveInside(relative);
        if (!mustExist)
        {
            var name = Path.GetFileNameWithoutExtension(full);
            if (name.Length == 0 || name.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '-' or '_')))
                throw new ArgumentException("Use a file name with only letters, digits and dashes.");
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        }
        else if (!File.Exists(full)) throw new ArgumentException($"{relative} does not exist. Use list_notes.");
        return full;
    }

    private IEnumerable<string> RunFolders() =>
        Directory.Exists(_home.LogsDir)
            ? Directory.EnumerateDirectories(_home.LogsDir)
                .SelectMany(day => Directory.EnumerateDirectories(day))
                .Where(d => !d.EndsWith("-chat", StringComparison.OrdinalIgnoreCase)) // chat logs are not task runs
                .OrderByDescending(d => Path.GetRelativePath(_home.LogsDir, d), StringComparer.Ordinal)
            : [];

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";
    private const int MaxNoteChars = 8000;

    private readonly BotHome _home;

    public BotTools(BotHome home) => _home = home;

    /// <param name="screenCount">Number of screens the agent may use; switch_screen is offered when it is more than 1.</param>
    /// <param name="windowScreenshot">
    /// Offer window_screenshot. Not for the Anthropic API: Claude's computer tool assumes full-screen screenshots
    /// of the size declared at the start.
    /// </param>
    public static IReadOnlyList<CustomTool> Definitions(bool allowLearning, int screenCount = 1, bool windowScreenshot = false)
    {
        var list = new List<CustomTool>
        {
            new(AskUser,
                "Ask the user a question and wait for the answer. Use it before irreversible or outward-facing steps " +
                "(sending, deleting, buying, submitting, changing settings or accounts), when the task is unclear, " +
                "or when the user must do something themselves such as entering a password.",
                Props(("question", "string", "The question or request for the user. Be specific and short.")),
                ["question"]),
            new(ClickElement,
                "Click a NUMBERED element of the last screenshot exactly (numbers in orange/blue badges, listed with the " +
                "screenshot). Always prefer this over clicking coordinates when the thing you want has a number: it never " +
                "misses. Use coordinates only for things without a number (games, drawings, empty areas).",
                new Dictionary<string, JsonElement>
                {
                    ["id"] = JsonSerializer.SerializeToElement(new { type = "integer", description = "The element's number on the last screenshot." }),
                    ["action"] = JsonSerializer.SerializeToElement(new
                    {
                        type = "string",
                        @enum = new[] { "left_click", "right_click", "double_click", "hover" },
                        description = "What to do with it. Default left_click.",
                    }),
                },
                ["id"]),
            new(OpenBrowser,
                "Open a web page in a new browser window (in private/incognito mode when the user requires it). " +
                "Use this to start any web browsing instead of opening a browser by hand. Then read the page with read_window " +
                "and click what you need; use screenshots to check the result.",
                Props(("url", "string", "The full web address, starting with https:// (or http://).")),
                ["url"]),
            new(ReadWindow,
                "Read the text and controls of the window in front as text, without a screenshot. For a browser this is the " +
                "WHOLE web page at once, including the parts you would have to scroll to; for other apps the window's contents. " +
                "Much cheaper and more complete than scrolling with screenshots: use it to read pages, lists, tables, search " +
                "results, e-mails and forms. Links, buttons and fields that are visible right now end with @(x,y): their centre " +
                "in the current screenshot's pixels, so you can click them directly. Items without @ are scrolled out of view. " +
                "Long results come in parts; call again with start_line for the next part. Password fields are never read. " +
                "Returns little for apps that draw their own content (games, remote desktops, some PDF viewers); then use screenshots.",
                new Dictionary<string, JsonElement>
                {
                    ["find"] = JsonSerializer.SerializeToElement(new
                    {
                        type = "string",
                        description = "Optional: only return lines containing this text (case-insensitive), with their line numbers.",
                    }),
                    ["start_line"] = JsonSerializer.SerializeToElement(new
                    {
                        type = "integer", minimum = 1, description = "Optional: first line to return (for the next part of a long page). Default 1.",
                    }),
                },
                []),
        };
        if (windowScreenshot)
        {
            list.Add(new(WindowScreenshot,
                "Take a screenshot of only the window in front instead of the whole screen: fewer pixels, so cheaper and " +
                "sharper. Use it while you work inside one window. Coordinates then refer to THIS image until the next " +
                "screenshot; to click outside the window (taskbar, another window), take a normal screenshot first.",
                new Dictionary<string, JsonElement>(), []));
        }
        if (screenCount > 1)
        {
            list.Add(new(SwitchScreen,
                $"This computer has {screenCount} screens. Screenshots and clicks always apply to ONE screen at a time. " +
                "Call this to look at and work on another screen; it returns a screenshot of that screen, and from then on " +
                "all coordinates refer to it. Screen 1 is the main screen.",
                new Dictionary<string, JsonElement>
                {
                    ["screen"] = JsonSerializer.SerializeToElement(new
                    {
                        type = "integer", minimum = 1, maximum = screenCount, description = "Screen number (1 = main screen).",
                    }),
                },
                ["screen"]));
        }
        if (allowLearning)
        {
            list.Add(new(SaveMemory,
                "Save a short fact for future tasks to .bot/memory, e.g. how an application on this computer works, " +
                "where files are, or a preference the user stated. Never store passwords, keys or private data seen on screen.",
                Props(("topic", "string", "Short file name, e.g. 'outlook' or 'file-locations' (letters, digits, dashes)."),
                      ("content", "string", "The fact(s) in Markdown. Short and factual."),
                      ("mode", "string", "'append' (default) adds to the file, 'replace' overwrites it.")),
                ["topic", "content"]));
            list.Add(new(SaveSkill,
                "Save a reusable step-by-step procedure that worked, to .bot/skills, so the same task goes faster next time.",
                Props(("name", "string", "Short file name describing the task, e.g. 'export-pdf-from-word'."),
                      ("content", "string", "Markdown: when to use it, then numbered steps, plus pitfalls.")),
                ["name", "content"]));
        }
        return list;
    }

    /// <summary>Saves memory or a skill. Returns the text for the tool result.</summary>
    public string Save(ToolCall call)
    {
        var i = call.Input;
        var content = i.TryGetValue("content", out var c) ? c.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(content)) throw new ArgumentException("content is empty.");
        if (content.Length > MaxNoteChars) throw new ArgumentException($"content is longer than {MaxNoteChars} characters; keep it shorter.");

        if (call.Name == SaveSkill)
        {
            var name = SafeName(i["name"].GetString());
            var path = Path.Combine(_home.SkillsDir, name + ".md");
            File.WriteAllText(path, content.Trim() + Environment.NewLine, new UTF8Encoding(false));
            return $"Saved skill skills/{name}.md";
        }
        else
        {
            var topic = SafeName(i["topic"].GetString());
            var mode = i.TryGetValue("mode", out var m) ? m.GetString() : "append";
            var path = Path.Combine(_home.MemoryDir, topic + ".md");
            if (mode == "replace" || !File.Exists(path))
                File.WriteAllText(path, content.Trim() + Environment.NewLine, new UTF8Encoding(false));
            else
                File.AppendAllText(path, Environment.NewLine + content.Trim() + Environment.NewLine, new UTF8Encoding(false));
            return $"Saved to memory/{topic}.md";
        }
    }

    private static string SafeName(string? raw)
    {
        var name = NameCleaner().Replace((raw ?? "").Trim().ToLowerInvariant(), "-").Trim('-', '.');
        if (name.Length > 60) name = name[..60].Trim('-');
        if (name.Length == 0 || name.StartsWith('_')) throw new ArgumentException("Invalid file name.");
        return name;
    }

    [GeneratedRegex("[^a-z0-9-]+")]
    private static partial Regex NameCleaner();

    private static IReadOnlyDictionary<string, JsonElement> Props(params (string Name, string Type, string Description)[] props) =>
        props.ToDictionary(p => p.Name, p => JsonSerializer.SerializeToElement(new { type = p.Type, description = p.Description }));
}
