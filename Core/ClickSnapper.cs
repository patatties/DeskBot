using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;

namespace DeskBot.Core;

/// <summary>
/// Corrects near-misses: when a click lands just beside a button, link, checkbox, field or list item, the click is
/// moved to the centre of that element. Screenshots are scaled down (on a 3440-pixel screen one screenshot pixel is
/// about two real pixels), so a small estimation error of the model easily misses small targets.
/// Uses Windows UI Automation. Only snaps when it is clear: the point itself is not on a clickable element, exactly one
/// clickable element is within a few screenshot pixels, and it is in the same window.
/// </summary>
internal static class ClickSnapper
{
    /// <summary>How far (in screenshot pixels) a click may be moved.</summary>
    private const double MaxDistanceShotPx = 10;

    private static readonly HashSet<ControlType> Clickable =
    [
        ControlType.Button, ControlType.Hyperlink, ControlType.CheckBox, ControlType.RadioButton, ControlType.ComboBox,
        ControlType.Edit, ControlType.MenuItem, ControlType.TabItem, ControlType.ListItem, ControlType.TreeItem,
        ControlType.SplitButton, ControlType.DataItem,
    ];

    /// <summary>
    /// The point to click (real screen pixels) and, when it was moved, a note for the model in screenshot pixels.
    /// Never throws and never takes longer than about a second; on any problem the original point is used.
    /// </summary>
    public static (int X, int Y, string? Note) Snap(int x, int y, Shot shot)
    {
        try
        {
            var work = Task.Run(() => FindTarget(x, y, shot.Scale));
            if (!work.Wait(TimeSpan.FromMilliseconds(1200)) || work.Result is not { } target) return (x, y, null);

            var (tx, ty, name) = target;
            var from = shot.FromScreen(x, y);
            var to = shot.FromScreen(tx, ty);
            if (from is null || to is null) return (x, y, null);
            var moved = Math.Round(Math.Sqrt(Math.Pow(to.Value.X - from.Value.X, 2) + Math.Pow(to.Value.Y - from.Value.Y, 2)));
            return (tx, ty,
                $"DeskBot moved this click {moved:0} px from ({from.Value.X},{from.Value.Y}) to ({to.Value.X},{to.Value.Y}), the centre of {name}, " +
                "because your point was just beside it. Aim at the centre of targets.");
        }
        catch
        {
            return (x, y, null);
        }
    }

    /// <summary>
    /// True when UI Automation sees a clickable element at this point. False in games and other apps that draw their
    /// own content: there the model gets a close-up of its pointer instead. Never takes longer than about half a second.
    /// </summary>
    public static bool HasClickableAt(int x, int y)
    {
        try
        {
            var work = Task.Run(() => ClickableAt(x, y, out _) is not null);
            return work.Wait(TimeSpan.FromMilliseconds(500)) && work.Result;
        }
        catch
        {
            return false;
        }
    }

    private static (int X, int Y, string Name)? FindTarget(int x, int y, double scale)
    {
        var hit = ClickableAt(x, y, out var hitWindow);
        if (hit is not null) return null; // already on a clickable element: click exactly where the model said
        if (hitWindow == IntPtr.Zero) return null;

        var maxReal = MaxDistanceShotPx / Math.Max(0.1, scale);
        var candidates = new Dictionary<Rect, string>();
        foreach (var r in new[] { 0.35, 0.7, 1.0 })
        {
            for (var a = 0; a < 360; a += 30)
            {
                var px = (int)Math.Round(x + Math.Cos(a * Math.PI / 180) * maxReal * r);
                var py = (int)Math.Round(y + Math.Sin(a * Math.PI / 180) * maxReal * r);
                if (ClickableAt(px, py, out var window) is not { } e || window != hitWindow) continue;
                var rect = e.Current.BoundingRectangle;
                if (rect.IsEmpty || rect.Width * rect.Height > 400 * 400) continue; // big panes or rows: no guessing
                candidates.TryAdd(rect, Describe(e));
            }
        }
        if (candidates.Count == 0) return null;

        // The element nearest to the point (distance to its edge). Two nearly equal candidates = ambiguous: don't snap.
        var ranked = candidates.Select(c => (Rect: c.Key, Name: c.Value, Distance: DistanceTo(c.Key, x, y)))
                               .Where(c => c.Distance <= maxReal).OrderBy(c => c.Distance).ToList();
        if (ranked.Count == 0) return null;
        if (ranked.Count > 1 && ranked[1].Distance - ranked[0].Distance < 3 / Math.Max(0.1, scale)) return null;

        var best = ranked[0].Rect;
        return ((int)Math.Round(best.X + best.Width / 2), (int)Math.Round(best.Y + best.Height / 2), ranked[0].Name);
    }

    /// <summary>The clickable element at a point (the element itself or one of its three nearest parents), if any.</summary>
    private static AutomationElement? ClickableAt(int x, int y, out IntPtr window)
    {
        window = Native.RootWindowAt(x, y);
        if (window == IntPtr.Zero) return null;
        Native.GetWindowThreadProcessId(window, out var pid);
        if (pid == Environment.ProcessId) return null; // never snap onto DeskBot's own windows

        var e = AutomationElement.FromPoint(new System.Windows.Point(x, y));
        var walker = TreeWalker.ControlViewWalker;
        for (var depth = 0; e is not null && depth < 4; depth++)
        {
            if (Clickable.Contains(e.Current.ControlType) && !e.Current.IsOffscreen) return e;
            e = walker.GetParent(e);
        }
        return null;
    }

    private static double DistanceTo(Rect r, int x, int y)
    {
        var dx = Math.Max(Math.Max(r.Left - x, 0), x - r.Right);
        var dy = Math.Max(Math.Max(r.Top - y, 0), y - r.Bottom);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static string Describe(AutomationElement e)
    {
        var type = e.Current.LocalizedControlType;
        var name = e.Current.Name?.Trim() ?? "";
        if (name.Length > 60) name = name[..60] + "…";
        return name.Length > 0 ? $"the {type} \"{name}\"" : $"a {type}";
    }
}
