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
