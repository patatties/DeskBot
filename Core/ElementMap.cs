using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace DeskBot.Core;

/// <summary>A clickable element numbered on a screenshot: the agent clicks it by number instead of by coordinates.</summary>
public sealed record ElementMark(int Id, Rectangle ScreenRect, string Role, string Name, IntPtr Window)
{
    public Point Center => new(ScreenRect.Left + ScreenRect.Width / 2, ScreenRect.Top + ScreenRect.Height / 2);

    /// <summary>"button \"Save\"" style description.</summary>
    public string Describe() => Name.Length > 0 ? $"{Role} \"{Name}\"" : Role;
}

/// <summary>The numbered elements of a screenshot, and how many clickable elements are scrolled out of view.</summary>
public sealed record ElementScan(List<ElementMark> Marks, int OutOfView)
{
    public static ElementScan Empty { get; } = new([], 0);
}

/// <summary>
/// Finds the clickable elements that are really visible on a screen area, through Windows UI Automation: buttons, links,
/// fields, tabs, menu items, list items… They get numbers on the screenshot ("Set-of-Marks"), so the agent can click
/// exactly instead of estimating coordinates. Only elements that are on top (not hidden behind another window) and not
/// in blocked programs are numbered. Games and canvases have no such elements; there the agent still uses coordinates.
/// </summary>
internal static class ElementMap
{
    private const int MaxMarks = 150;
    private const int MaxWindows = 6;
    private const int MaxWalk = 8000;
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(1800);

    private static readonly HashSet<ControlType> Clickable =
    [
        ControlType.Button, ControlType.Hyperlink, ControlType.CheckBox, ControlType.RadioButton, ControlType.ComboBox,
        ControlType.Edit, ControlType.MenuItem, ControlType.TabItem, ControlType.ListItem, ControlType.TreeItem,
        ControlType.SplitButton, ControlType.DataItem, ControlType.Slider, ControlType.Spinner,
    ];

    /// <summary>Numbered elements on <paramref name="area"/> (real screen pixels). Empty when nothing is found in time.</summary>
    public static ElementScan Find(Rectangle area, IEnumerable<string> blocked)
    {
        try
        {
            var blockedList = blocked.ToList();
            var work = Task.Run(() => FindCore(area, blockedList));
            return work.Wait(Budget + TimeSpan.FromMilliseconds(700)) ? work.Result : ElementScan.Empty;
        }
        catch
        {
            return ElementScan.Empty;
        }
    }

    private static ElementScan FindCore(Rectangle area, List<string> blocked)
    {
        var clock = Stopwatch.StartNew();
        var outOfView = 0; // clickable elements that exist but are scrolled out of view
        var found = new List<(Rectangle Rect, string Role, string Name, IntPtr Window)>();
        var seenRects = new HashSet<Rectangle>();

        foreach (var window in TopWindows(area))
        {
            if (clock.Elapsed > Budget || found.Count >= MaxMarks) break;
            if (WindowIdentity.BlockedMatch(window, blocked) is not null) continue; // never offer blocked programs

            AutomationElement root;
            try { root = AutomationElement.FromHandle(window); }
            catch { continue; }

            var request = new CacheRequest { TreeScope = TreeScope.Subtree, AutomationElementMode = AutomationElementMode.None };
            request.Add(AutomationElement.NameProperty);
            request.Add(AutomationElement.ControlTypeProperty);
            request.Add(AutomationElement.LocalizedControlTypeProperty);
            request.Add(AutomationElement.BoundingRectangleProperty);
            request.Add(AutomationElement.IsOffscreenProperty);
            request.Add(AutomationElement.IsEnabledProperty);
            AutomationElement cached;
            try
            {
                using (request.Activate()) cached = root.GetUpdatedCache(request);
            }
            catch { continue; }

            var inWindow = new List<(Rectangle Rect, string Role, string Name, IntPtr Window)>();
            var walked = 0;
            Walk(cached);
            // Reading order inside a window: rows of about 12 px, then left to right.
            found.AddRange(inWindow.OrderBy(e => e.Rect.Top / 12).ThenBy(e => e.Rect.Left));

            void Walk(AutomationElement e)
            {
                if (++walked > MaxWalk || found.Count + inWindow.Count >= MaxMarks || clock.Elapsed > Budget) return;
                var type = Get<ControlType>(e, AutomationElement.ControlTypeProperty);
                if (type is not null && Clickable.Contains(type) && !Get<bool>(e, AutomationElement.IsOffscreenProperty) &&
                    Get<bool?>(e, AutomationElement.IsEnabledProperty) != false &&
                    Get<System.Windows.Rect?>(e, AutomationElement.BoundingRectangleProperty) is { IsEmpty: false } r)
                {
                    var rect = Rectangle.Intersect(new Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height), area);
                    if (rect.Width >= 6 && rect.Height >= 6 && (long)rect.Width * rect.Height < (long)area.Width * area.Height / 2 &&
                        seenRects.Add(rect) && IsOnTop(rect, window))
                    {
                        var name = Clean(Get<string>(e, AutomationElement.NameProperty));
                        inWindow.Add((rect, RoleOf(type), name, window));
                    }
                }
                else if (type is not null && Clickable.Contains(type) && Get<bool>(e, AutomationElement.IsOffscreenProperty))
                {
                    outOfView++;
                }
                AutomationElementCollection children;
                try { children = e.CachedChildren; }
                catch { return; }
                foreach (AutomationElement child in children) Walk(child);
            }
        }

        return new ElementScan(found.Select((e, i) => new ElementMark(i + 1, e.Rect, e.Role, e.Name, e.Window)).ToList(), outOfView);
    }

    /// <summary>The clickable element under a real screen point (the innermost one), or null. At most ~0.6 s.</summary>
    public static (string Role, string Name, Rectangle Rect)? ClickableAt(int x, int y) =>
        ClickablesAt(x, y) is { Count: > 0 } list ? list[0] : null;

    /// <summary>The clickable elements under a point, innermost first (an element and up to 5 of its parents).</summary>
    private static List<(string Role, string Name, Rectangle Rect)> ClickablesAt(int x, int y)
    {
        try
        {
            var work = Task.Run(() =>
            {
                var list = new List<(string, string, Rectangle)>();
                var e = AutomationElement.FromPoint(new System.Windows.Point(x, y));
                var walker = TreeWalker.ControlViewWalker;
                for (var depth = 0; e is not null && depth < 6; depth++)
                {
                    var type = e.Current.ControlType;
                    if (Clickable.Contains(type))
                    {
                        var r = e.Current.BoundingRectangle;
                        list.Add((RoleOf(type), Clean(e.Current.Name), new Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height)));
                    }
                    e = walker.GetParent(e);
                }
                return list;
            });
            return work.Wait(TimeSpan.FromMilliseconds(600)) ? work.Result : [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>The numbered element is still where it was on the screenshot (the page didn't scroll or change).</summary>
    public static bool StillThere(ElementMark mark)
    {
        var c = mark.Center;
        return ClickablesAt(c.X, c.Y).Any(e => e.Role == mark.Role && e.Name == mark.Name);
    }

    private static readonly HashSet<string> NoiseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "button", "link", "field", "icon", "tab", "menu", "item", "box", "on", "in", "to", "of", "click",
        "de", "het", "een", "knop", "veld", "op", "klik", "van", "naar",
    };

    private static List<string> Words(string s) =>
        System.Text.RegularExpressions.Regex.Split(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+")
            .Where(w => w.Length >= 2 && !NoiseWords.Contains(w)).Distinct().ToList();

    /// <summary>
    /// How well an element name matches what the model says it wants to click: 1 = clearly the same, 0 = unrelated.
    /// The share of the target's meaningful words found in the name (or the whole name inside the target).
    /// </summary>
    public static double Match(string target, string name)
    {
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(name)) return 0;
        if (target.Contains(name, StringComparison.OrdinalIgnoreCase) && name.Length >= 3) return 1;
        var t = Words(target);
        if (t.Count == 0) return 0;
        var n = Words(name);
        return (double)t.Count(w => n.Any(x => x == w || (w.Length >= 4 && x.StartsWith(w)) || (x.Length >= 4 && w.StartsWith(x)))) / t.Count;
    }

    /// <summary>A fixed English word per element type (Windows' own names are in the user's language).</summary>
    private static string RoleOf(ControlType type) =>
        type == ControlType.Hyperlink ? "link"
        : type == ControlType.Edit ? "field"
        : type == ControlType.ComboBox ? "dropdown"
        : type == ControlType.CheckBox ? "checkbox"
        : type == ControlType.RadioButton ? "radio button"
        : type == ControlType.TabItem ? "tab"
        : type == ControlType.MenuItem ? "menu item"
        : type == ControlType.ListItem ? "list item"
        : type == ControlType.TreeItem ? "tree item"
        : type == ControlType.DataItem ? "item"
        : type == ControlType.Slider ? "slider"
        : type == ControlType.Spinner ? "spinner"
        : "button";

    /// <summary>The element's centre is really visible: the window there is the element's own (not covered by another).</summary>
    private static bool IsOnTop(Rectangle rect, IntPtr window)
    {
        var cx = rect.Left + rect.Width / 2;
        var cy = rect.Top + rect.Height / 2;
        var at = Native.RootWindowAt(cx, cy);
        return at == window || Native.OwnerOf(at) == window;
    }

    /// <summary>Visible top-level windows on the area, front to back (menus and dialogs first). Not DeskBot's own.</summary>
    private static List<IntPtr> TopWindows(Rectangle area)
    {
        var list = new List<IntPtr>();
        var self = (uint)Environment.ProcessId;
        Native.EnumWindows((h, _) =>
        {
            if (list.Count >= MaxWindows) return false;
            if (!Native.IsWindowVisible(h) || IsCloaked(h)) return true;
            Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == self) return true;
            if (!Native.GetWindowRect(h, out var r)) return true;
            var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            if (rect.Width < 8 || rect.Height < 8 || !rect.IntersectsWith(area)) return true;
            list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>Windows that are "visible" but hidden by Windows itself (suspended apps, other virtual desktops).</summary>
    private static bool IsCloaked(IntPtr hwnd) =>
        DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    /// <summary>The list for the model: "[1] button "Save" · [2] link "Home" …".</summary>
    /// <param name="outOfView">Clickable elements that exist but are scrolled out of view: worth a note, so the agent
    /// doesn't act on the first visible thing when the page has much more.</param>
    public static string Describe(IReadOnlyList<ElementMark> marks, int outOfView = 0)
    {
        var sb = new StringBuilder();
        if (marks.Count > 0)
        {
            sb.Append("Numbered clickable elements on this screenshot (click one exactly with click_element):\n");
            foreach (var m in marks) sb.Append('[').Append(m.Id).Append("] ").Append(m.Describe()).Append("  ");
        }
        if (outOfView >= 5)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append($"Note: about {outOfView} more clickable items (links, buttons, items) are OUT OF VIEW on this page or list. " +
                      "What you see is not everything: use read_window to see all of it, or scroll, before you choose.");
        }
        return sb.ToString().TrimEnd();
    }

    private static T? Get<T>(AutomationElement e, AutomationProperty property)
    {
        try
        {
            var v = e.GetCachedPropertyValue(property, ignoreDefaultValue: true);
            return v is T t ? t : default;
        }
        catch
        {
            return default;
        }
    }

    private static string Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var clean = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length > 40 ? clean[..40] + "…" : clean;
    }
}
