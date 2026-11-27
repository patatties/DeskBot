using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace DeskBot.Core;

/// <summary>
/// Where typed text will appear: the text caret of the window in front, or else the input field that has the
/// keyboard focus. The agent's pointer glides there before it types, so the user sees where the text goes.
/// </summary>
internal static partial class TypingSpot
{
    /// <summary>The point in real screen pixels, or null when it can't be found within about a second.</summary>
    public static (int X, int Y)? Find()
    {
        try
        {
            var work = Task.Run(FindCore);
            return work.Wait(TimeSpan.FromMilliseconds(900)) ? work.Result : null;
        }
        catch
        {
            return null;
        }
    }

    private static (int X, int Y)? FindCore()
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
            if (ClientToScreen(info.hwndCaret, ref p)) return (p.X, p.Y);
        }

        // 2. The focused element (browsers, modern apps): the start of the field, on its first line.
        var focused = AutomationElement.FocusedElement;
        if (focused is null) return null;
        var r = focused.Current.BoundingRectangle;
        if (r.IsEmpty || r.Width < 4 || r.Height < 4) return null;
        var type = focused.Current.ControlType;
        if (type != ControlType.Edit && type != ControlType.Document && type != ControlType.ComboBox)
            return null; // not a text field (a button, a list…): no clear spot for the text
        var x = r.Left + Math.Min(16, r.Width / 2);
        var y = r.Top + Math.Min(r.Height / 2, 14);
        return ((int)Math.Round(x), (int)Math.Round(y));
    }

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
