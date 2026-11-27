using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace DeskBot.Core;

/// <summary>
/// Where typed text will appear: the text caret of the window in front, or else the input field that has the
/// keyboard focus. The agent's pointer glides there before it types, so the user sees where the text goes.
/// </summary>
internal static partial class TypingSpot
{
    /// <summary>
    /// The point in real screen pixels and how it was found, or null when it can't be found within 1.5 seconds
    /// (the first UI Automation call to a browser can be slow).
    /// </summary>
    public static (int X, int Y, string How)? Find()
    {
        try
        {
            var work = Task.Run(FindCore);
            return work.Wait(TimeSpan.FromMilliseconds(1500)) ? work.Result : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The caret inside the focused element, via its UI Automation text (browsers, terminals, Word…).</summary>
    private static (int X, int Y)? CaretFromTextPattern(AutomationElement focused)
    {
        if (!focused.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)) return null;
        var selection = ((TextPattern)pattern).GetSelection();
        if (selection.Length == 0) return null;
        var range = selection[0].Clone();
        var rects = range.GetBoundingRectangles();
        if (rects.Length == 0)
        {
            // An empty selection (just a caret) has no rectangle: take the character at the caret.
            range.ExpandToEnclosingUnit(System.Windows.Automation.Text.TextUnit.Character);
            rects = range.GetBoundingRectangles();
        }
        if (rects.Length == 0) return null;
        var r = rects[^1];
        if (r.IsEmpty || r.Height < 2) return null;
        return ((int)Math.Round(r.Left), (int)Math.Round(r.Top + r.Height / 2));
    }

    private static (int X, int Y, string How)? FindCore()
    {
        // 1. The classic text caret (Notepad, Office, most Win32 and WinForms/WPF text boxes).
        var foreground = Native.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return null;
        var thread = Native.GetWindowThreadProcessId(foreground, out _);
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (GetGUIThreadInfo(thread, ref info) && info.hwndCaret != IntPtr.Zero &&
            info.rcCaret.Bottom > info.rcCaret.Top)
        {
            var p = new Native.POINT { X = info.rcCaret.Left, Y = (info.rcCaret.Top + info.rcCaret.Bottom) / 2 };
            if (ClientToScreen(info.hwndCaret, ref p)) return (p.X, p.Y, "text cursor");
        }

        var focused = AutomationElement.FocusedElement;
        if (focused is null) return null;

        // 2. The caret inside the focused text (browsers, Windows Terminal, Word, modern apps).
        try
        {
            if (CaretFromTextPattern(focused) is { } caret && InsideScreens(caret.X, caret.Y)) return (caret.X, caret.Y, "text cursor");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ElementNotAvailableException or ArgumentException) { }

        // 3. The focused input field: the start of the field, on its first line.
        var r = focused.Current.BoundingRectangle;
        if (r.IsEmpty || r.Width < 4 || r.Height < 4) return null;
        var type = focused.Current.ControlType;
        var isTextField = type == ControlType.Edit || type == ControlType.Document || type == ControlType.ComboBox ||
                          focused.TryGetCurrentPattern(ValuePattern.Pattern, out _) ||
                          focused.TryGetCurrentPattern(TextPattern.Pattern, out _);
        if (!isTextField) return null; // a button, a list…: no clear spot for the text
        var x = r.Left + Math.Min(16, r.Width / 2);
        var y = r.Top + Math.Min(r.Height / 2, 14);
        return ((int)Math.Round(x), (int)Math.Round(y), "input field");
    }

    private static bool InsideScreens(int x, int y) => ScreenCapture.Screens().Any(s => s.Contains(x, y));

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public Native.RECT rcCaret;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClientToScreen(IntPtr hWnd, ref Native.POINT point);
}
