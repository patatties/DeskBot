using System.Text;
using System.Windows;
using System.Windows.Automation;

namespace DeskBot.Core;

/// <summary>One line of a window's content, with the screen rectangle of the element when it is visible.</summary>
public sealed record ReadLine(string Text, System.Drawing.Rectangle? ScreenRect);

/// <summary>
/// Reads a window's text and controls through Windows UI Automation (the accessibility layer that screen
/// readers use). For a browser this gives the whole page at once, also the parts that are scrolled out of
/// view, so the agent needs far fewer screenshots. Works in the user's own browser and in most other apps;
/// needs no browser extension or debug port. Password fields are never read.
/// </summary>
internal static class WindowReader
{
    /// <summary>Upper limit on elements, so a huge page can't take forever.</summary>
    private const int MaxElements = 20_000;

    private static readonly HashSet<ControlType> Clickable =
    [
        ControlType.Hyperlink, ControlType.Button, ControlType.Edit, ControlType.ComboBox, ControlType.CheckBox,
        ControlType.RadioButton, ControlType.TabItem, ControlType.MenuItem, ControlType.ListItem, ControlType.TreeItem,
        ControlType.SplitButton, ControlType.Slider, ControlType.Spinner, ControlType.DataItem,
    ];

    /// <summary>
    /// Reads the window. For browsers (and other apps with a document area) only the document is read,
    /// not the toolbars and tabs. Returns the lines and a short description of what was read.
    /// </summary>
    public static (List<ReadLine> Lines, string Source) Read(IntPtr hwnd)
    {
        var root = AutomationElement.FromHandle(hwnd);
        var document = root.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
        var start = document ?? root;

        var request = new CacheRequest { TreeScope = TreeScope.Subtree, AutomationElementMode = AutomationElementMode.None };
        request.Add(AutomationElement.NameProperty);
        request.Add(AutomationElement.ControlTypeProperty);
        request.Add(AutomationElement.LocalizedControlTypeProperty);
        request.Add(AutomationElement.IsPasswordProperty);
        request.Add(AutomationElement.IsOffscreenProperty);
        request.Add(AutomationElement.BoundingRectangleProperty);
        request.Add(ValuePattern.ValueProperty);
        request.Add(TogglePattern.ToggleStateProperty);

        AutomationElement cached;
        using (request.Activate()) cached = start.GetUpdatedCache(request);

        var lines = new List<ReadLine>();
        var count = 0;
        Walk(cached, null, lines, ref count);
        return (lines, document is null ? "the whole window" : "the page / document area");
    }

    private static void Walk(AutomationElement e, string? parentText, List<ReadLine> lines, ref int count)
    {
        if (++count > MaxElements) return;

        var type = Get<ControlType>(e, AutomationElement.ControlTypeProperty);
        var name = Clean(Get<string>(e, AutomationElement.NameProperty));
        var kind = Get<string>(e, AutomationElement.LocalizedControlTypeProperty) ?? "";
        var text = Describe(e, type, name, kind);

        // Browsers often repeat a link's text in a child text element: print it once.
        if (text is not null && name.Length > 0 && name == parentText) text = null;
        if (text is not null && (lines.Count == 0 || lines[^1].Text != text))
            lines.Add(new ReadLine(text, type is not null && Clickable.Contains(type) ? VisibleRect(e) : null));

        AutomationElementCollection children;
        try { children = e.CachedChildren; }
        catch (InvalidOperationException) { return; }
        foreach (AutomationElement child in children)
            Walk(child, name.Length > 0 ? name : parentText, lines, ref count);
    }

    /// <summary>One readable line per element, or null for containers without their own text.</summary>
    private static string? Describe(AutomationElement e, ControlType? type, string name, string kind)
    {
        if (type == ControlType.Edit || type == ControlType.ComboBox)
        {
            if (Get<bool>(e, AutomationElement.IsPasswordProperty)) return $"[password field] {name}".TrimEnd();
            var value = Clean(Get<string>(e, ValuePattern.ValueProperty));
            if (Redactor.LooksLikeSecret(value)) value = Redactor.Mask;
            var label = type == ControlType.ComboBox ? "[dropdown]" : "[input]";
            return $"{label} {name}{(value.Length > 0 ? $" = \"{Shorten(value, 300)}\"" : " (empty)")}".Replace("  ", " ");
        }

        if (name.Length == 0) return null;
        if (type == ControlType.Hyperlink) return $"[link] {name}";
        if (type == ControlType.Button || type == ControlType.SplitButton) return $"[button] {name}";
        if (type == ControlType.CheckBox || type == ControlType.RadioButton)
        {
            var state = Get<ToggleState?>(e, TogglePattern.ToggleStateProperty) switch
            {
                ToggleState.On => " (checked)",
                ToggleState.Off => " (not checked)",
                _ => "",
            };
            return $"[{(type == ControlType.CheckBox ? "checkbox" : "radio")}] {name}{state}";
        }
        if (type == ControlType.TabItem) return $"[tab] {name}";
        if (type == ControlType.MenuItem) return $"[menu item] {name}";
        if (type == ControlType.Image) return $"[image] {name}";
        if (type == ControlType.ListItem || type == ControlType.TreeItem || type == ControlType.DataItem) return $"- {name}";
        if (kind.Equals("heading", StringComparison.OrdinalIgnoreCase)) return $"## {name}";
        if (type == ControlType.Text || type == ControlType.Header || type == ControlType.HeaderItem ||
            type == ControlType.TitleBar || type == ControlType.StatusBar) return name;
        // Containers (panes, groups, documents, tables…) only print their own name when they hold no children.
        return HasChildren(e) ? null : name;
    }

    private static System.Drawing.Rectangle? VisibleRect(AutomationElement e)
    {
        if (Get<bool>(e, AutomationElement.IsOffscreenProperty)) return null;
        var r = Get<Rect?>(e, AutomationElement.BoundingRectangleProperty);
        if (r is not { } rect || rect.IsEmpty || rect.Width < 1 || rect.Height < 1) return null;
        return new System.Drawing.Rectangle((int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height);
    }

    private static bool HasChildren(AutomationElement e)
    {
        try { return e.CachedChildren.Count > 0; }
        catch (InvalidOperationException) { return false; }
    }

    private static T? Get<T>(AutomationElement e, AutomationProperty property)
    {
        try
        {
            var v = e.GetCachedPropertyValue(property, ignoreDefaultValue: true);
            return v is T t ? t : default;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ElementNotAvailableException or ArgumentException)
        {
            return default;
        }
    }

    private static string Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = true; continue; }
            if (space && sb.Length > 0) sb.Append(' ');
            space = false;
            sb.Append(c);
        }
        return Shorten(sb.ToString(), 1000);
    }

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
