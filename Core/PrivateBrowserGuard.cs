using System.Text.RegularExpressions;

namespace DeskBot.Core;

/// <summary>
/// Enforces "always browse privately". The agent may only send input to a browser window that is
/// verified to be private:
/// <list type="number">
/// <item>Windows that DeskBot opened itself with the private flag (registered right after opening),
/// and dialogs owned by them.</item>
/// <item>Otherwise the window title must end with the browser's own private-mode marker, e.g.
/// "… - Google Chrome (Incognito)". The browser always appends its own name, so a web page cannot
/// fake this with its page title.</item>
/// </list>
/// Anything that can't be verified is refused (fail-safe).
/// </summary>
internal sealed partial class PrivateBrowserGuard
{
    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge", "chrome", "chromium", "brave", "vivaldi", "opera", "opera_gx", "firefox", "librewolf",
        "waterfox", "iexplore", "arc", "yandex", "browser",
    };

    // Title endings that browsers themselves add AFTER their own name in private windows, e.g.
    //   Chrome:  "Page - Google Chrome (Incognito)"     (Brave / Vivaldi / Chromium / Opera similar)
    //   Firefox: "Page — Mozilla Firefox Private Browsing"
    // Only markers that come after the browser name are accepted: a web page controls the start of the
    // title, never what the browser appends, so these can't be faked. Edge puts "[InPrivate]" BEFORE
    // "Microsoft Edge", which a page title could imitate, so Edge windows are only trusted when DeskBot
    // opened them itself.
    [GeneratedRegex(@"((Google Chrome|Chromium|Brave|Vivaldi|Opera)\s*\((Incognito|Inkognito|Incógnito|Private|Privé|Privat|Navigation privée)\)|"
                  + @"Mozilla Firefox\s*(Private Browsing|Privénavigatie|Privater Modus|navigation privée|Navegación privada))$",
        RegexOptions.IgnoreCase)]
    private static partial Regex PrivateTitle();

    private readonly HashSet<IntPtr> _verified = [];

    public static bool IsBrowser(string? processName) => processName is not null && BrowserProcesses.Contains(processName);

    /// <summary>All visible top-level windows that belong to a browser.</summary>
    public static HashSet<IntPtr> BrowserWindows()
    {
        var result = new HashSet<IntPtr>();
        Native.EnumWindows((hwnd, _) =>
        {
            if (Native.IsWindowVisible(hwnd) && IsBrowser(Native.ProcessNameOfWindow(hwnd))) result.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    /// <summary>
    /// After DeskBot opened a private window: registers the new browser window(s) that appeared.
    /// If the browser reused an existing private window instead, accepts the foreground window when
    /// its title proves it is private. Returns true when a private window was verified.
    /// </summary>
    public async Task<bool> RegisterOpenedAsync(HashSet<IntPtr> before, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++) // up to ~10 seconds
        {
            await Task.Delay(250, ct);
            // A new window must also show itself that it is private, so a normal browser window that
            // happens to open at the same moment is never trusted by accident.
            var fresh = BrowserWindows().Where(h => !before.Contains(h) && NewWindowLooksPrivate(h)).ToList();
            if (fresh.Count > 0)
            {
                foreach (var h in fresh) _verified.Add(h);
                return true;
            }
        }
        var fg = Native.GetForegroundWindow();
        if (IsBrowser(Native.ProcessNameOfWindow(fg)) && TitleProvesPrivate(fg))
        {
            _verified.Add(fg);
            return true;
        }
        return false;
    }

    /// <summary>Null when input to this top-level window is allowed; otherwise the reason it is refused.</summary>
    public string? Check(IntPtr window)
    {
        if (window == IntPtr.Zero) return null;
        var process = Native.ProcessNameOfWindow(window);
        if (!IsBrowser(process)) return null;

        _verified.RemoveWhere(h => !Native.IsWindow(h));

        // The window itself, or a dialog owned by a verified window.
        for (var (h, depth) = (window, 0); h != IntPtr.Zero && depth < 5; h = Native.OwnerOf(h), depth++)
        {
            if (_verified.Contains(h)) return null;
        }
        if (TitleProvesPrivate(window))
        {
            _verified.Add(window);
            return null;
        }
        return $"This {process} window is not a verified private/incognito window, and the user requires private browsing. " +
               "Do not use it. Open the page with the open_browser tool, which opens a private window, and continue there.";
    }

    /// <summary>
    /// For a window that appeared right after DeskBot launched the browser privately. Here the Edge
    /// "InPrivate" marker is accepted too: the page in it is the one DeskBot just opened privately.
    /// </summary>
    private static bool NewWindowLooksPrivate(IntPtr hwnd)
    {
        if (TitleProvesPrivate(hwnd)) return true;
        return string.Equals(Native.ProcessNameOfWindow(hwnd), "msedge", StringComparison.OrdinalIgnoreCase) &&
               Native.WindowTitle(hwnd).Contains("InPrivate", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks the window title and the window's accessibility name (UI Automation). Chrome leaves
    /// "(Incognito)" out of the title but includes it in the accessibility name, e.g.
    /// "Example Domain - Google Chrome (Incognito)". Both are set by the browser, and the marker
    /// must come after the browser's own name, so a web page can't fake it.
    /// </summary>
    /// <summary>
    /// For observe mode, which must rather skip too much than too little: any private-mode marker counts, also
    /// Edge's "InPrivate" that a page title could imitate (the worst case is a normal window left unrecorded).
    /// </summary>
    public static bool LooksPrivate(IntPtr hwnd)
    {
        var title = Clean(Native.WindowTitle(hwnd));
        return title.Contains("InPrivate", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("Incognito", StringComparison.OrdinalIgnoreCase) ||
               title.Contains("Private Browsing", StringComparison.OrdinalIgnoreCase) ||
               TitleProvesPrivate(hwnd);
    }

    private static bool TitleProvesPrivate(IntPtr hwnd) =>
        PrivateTitle().IsMatch(Clean(Native.WindowTitle(hwnd))) || BrowserUiProvesPrivate(hwnd);

    /// <summary>
    /// Searches the browser's own interface (not the web page) via UI Automation for a panel whose
    /// name carries the private marker. Chrome names its browser panel e.g.
    /// "Example Domain - Google Chrome (Incognito)" while the window title lacks the marker.
    /// Web page content (Document elements) is skipped, so a page cannot fake it.
    /// </summary>
    private static bool BrowserUiProvesPrivate(IntPtr hwnd)
    {
        try
        {
            var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
            var queue = new Queue<(System.Windows.Automation.AutomationElement El, int Depth)>();
            queue.Enqueue((System.Windows.Automation.AutomationElement.FromHandle(hwnd), 0));
            var visited = 0;
            while (queue.Count > 0 && visited++ < 250)
            {
                var (el, depth) = queue.Dequeue();
                var current = el.Current;
                if (current.ControlType == System.Windows.Automation.ControlType.Document) continue; // web page content
                if (PrivateTitle().IsMatch(Clean(current.Name))) return true;
                if (depth >= 4) continue;
                for (var child = walker.GetFirstChild(el); child is not null; child = walker.GetNextSibling(child))
                    queue.Enqueue((child, depth + 1));
            }
        }
        catch
        {
            // Window closed or not accessible: not verified.
        }
        return false;
    }

    // Edge writes "Microsoft​ Edge" with a zero-width space; remove invisible characters first.
    private static string Clean(string? s) => (s ?? "").Replace("​", "").Replace("‎", "").Trim();
}
