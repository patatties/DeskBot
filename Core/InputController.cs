using System.Runtime.InteropServices;
using static DeskBot.Core.Native;

namespace DeskBot.Core;

public enum MouseButton { Left, Right, Middle }

/// <summary>Sends mouse and keyboard input to the desktop with SendInput (works without admin rights).</summary>
internal static class InputController
{
    private static readonly int InputSize = Marshal.SizeOf<INPUT>();

    public static void MoveTo(int x, int y)
    {
        UserActivityMonitor.Instance.NoteAgentMove(x, y);
        if (!SetCursorPos(x, y)) throw new InvalidOperationException("Could not move the mouse.");
        Thread.Sleep(30);
    }

    /// <summary>Moves the real pointer smoothly to a point in the given time (ease-out), so the user can follow it.</summary>
    public static void GlideTo(int x, int y, TimeSpan duration)
    {
        var (fx, fy) = CursorPosition();
        var start = DateTime.UtcNow;
        while (true)
        {
            var t = Math.Min(1.0, (DateTime.UtcNow - start).TotalMilliseconds / duration.TotalMilliseconds);
            var ease = 1 - Math.Pow(1 - t, 3);
            var (px, py) = ((int)Math.Round(fx + (x - fx) * ease), (int)Math.Round(fy + (y - fy) * ease));
            UserActivityMonitor.Instance.NoteAgentMove(px, py);
            SetCursorPos(px, py);
            if (t >= 1) break;
            Thread.Sleep(8);
        }
        Thread.Sleep(30);
    }

    /// <summary>Puts the pointer back for the user, without the pause used for agent moves.</summary>
    public static void RestoreTo(int x, int y)
    {
        UserActivityMonitor.Instance.NoteAgentMove(x, y);
        SetCursorPos(x, y);
    }

    public static (int X, int Y) CursorPosition()
    {
        GetCursorPos(out var p);
        return (p.X, p.Y);
    }

    public static void Click(MouseButton button, int count, IReadOnlyList<KeyMap.Key> modifiers)
    {
        var (down, up) = ButtonFlags(button);
        PressKeys(modifiers, down: true);
        try
        {
            var gap = (int)Math.Min(GetDoubleClickTime() / 3, 120);
            for (var i = 0; i < count; i++)
            {
                Send(Mouse(down), Mouse(up));
                if (i < count - 1) Thread.Sleep(gap);
            }
        }
        finally
        {
            PressKeys(modifiers, down: false);
        }
    }

    public static void MouseDown(MouseButton button) => Send(Mouse(ButtonFlags(button).Down));

    public static void MouseUp(MouseButton button) => Send(Mouse(ButtonFlags(button).Up));

    public static void Drag(int x0, int y0, int x1, int y1, IReadOnlyList<KeyMap.Key> modifiers)
    {
        MoveTo(x0, y0);
        PressKeys(modifiers, down: true);
        try
        {
            Send(Mouse(MOUSEEVENTF_LEFTDOWN));
            Thread.Sleep(80);
            // Move in steps so apps see a real drag.
            const int steps = 20;
            for (var i = 1; i <= steps; i++)
            {
                var (x, y) = (x0 + (x1 - x0) * i / steps, y0 + (y1 - y0) * i / steps);
                UserActivityMonitor.Instance.NoteAgentMove(x, y);
                SetCursorPos(x, y);
                Thread.Sleep(12);
            }
            Thread.Sleep(80);
            Send(Mouse(MOUSEEVENTF_LEFTUP));
        }
        finally
        {
            PressKeys(modifiers, down: false);
        }
    }

    /// <summary>Scrolls by wheel clicks. Direction: up, down, left, right.</summary>
    public static void Scroll(string direction, int amount, IReadOnlyList<KeyMap.Key> modifiers)
    {
        amount = Math.Clamp(amount, 1, 50);
        var (flag, sign) = direction.ToLowerInvariant() switch
        {
            "up" => (MOUSEEVENTF_WHEEL, 1),
            "down" => (MOUSEEVENTF_WHEEL, -1),
            "left" => (MOUSEEVENTF_HWHEEL, -1),
            "right" => (MOUSEEVENTF_HWHEEL, 1),
            _ => throw new ArgumentException($"Unknown scroll direction '{direction}'."),
        };
        PressKeys(modifiers, down: true);
        try
        {
            for (var i = 0; i < amount; i++)
            {
                Send(Mouse(flag, sign * WHEEL_DELTA));
                Thread.Sleep(25);
            }
        }
        finally
        {
            PressKeys(modifiers, down: false);
        }
    }

    /// <summary>Types text as Unicode characters, independent of the keyboard layout.</summary>
    public static void TypeText(string text, CancellationToken ct)
    {
        foreach (var ch in text.Replace("\r\n", "\n"))
        {
            ct.ThrowIfCancellationRequested();
            if (ch == '\n') { TapKey(KeyMap.Parse("Return")); }
            else if (ch == '\t') { TapKey(KeyMap.Parse("Tab")); }
            else
            {
                Send(Unicode(ch, up: false), Unicode(ch, up: true));
            }
            Thread.Sleep(8);
        }
    }

    /// <summary>Presses a key or combination like "ctrl+s", optionally several times.</summary>
    public static void PressCombo(string combo, int repeat, CancellationToken ct)
    {
        var keys = KeyMap.ParseCombo(combo);
        repeat = Math.Clamp(repeat, 1, 100);
        for (var i = 0; i < repeat; i++)
        {
            ct.ThrowIfCancellationRequested();
            PressKeys(keys, down: true);
            PressKeys(keys, down: false);
            Thread.Sleep(40);
        }
    }

    public static void HoldCombo(string combo, double seconds, CancellationToken ct)
    {
        var keys = KeyMap.ParseCombo(combo);
        PressKeys(keys, down: true);
        try
        {
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 300)));
        }
        finally
        {
            PressKeys(keys, down: false);
        }
        ct.ThrowIfCancellationRequested();
    }

    public static List<KeyMap.Key> ParseModifiers(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] : KeyMap.ParseCombo(text);

    private static void TapKey(KeyMap.Key key)
    {
        Send(Keyboard(key, up: false), Keyboard(key, up: true));
    }

    /// <summary>Presses keys in order (down) or releases them in reverse order (up).</summary>
    private static void PressKeys(IReadOnlyList<KeyMap.Key> keys, bool down)
    {
        if (keys.Count == 0) return;
        var ordered = down ? keys : keys.Reverse().ToList();
        Send(ordered.Select(k => Keyboard(k, up: !down)).ToArray());
        Thread.Sleep(20);
    }

    private static (uint Down, uint Up) ButtonFlags(MouseButton b) => b switch
    {
        MouseButton.Left => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        MouseButton.Right => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
        _ => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
    };

    private static INPUT Mouse(uint flags, int data = 0) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags, mouseData = data } },
    };

    private static INPUT Keyboard(KeyMap.Key key, bool up)
    {
        var flags = up ? KEYEVENTF_KEYUP : 0;
        if (key.Extended) flags |= KEYEVENTF_EXTENDEDKEY;
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT { wVk = key.Vk, wScan = (ushort)MapVirtualKeyW(key.Vk, 0), dwFlags = flags },
            },
        };
    }

    private static INPUT Unicode(char ch, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0) },
        },
    };

    private static void Send(params INPUT[] inputs)
    {
        var sent = SendInput((uint)inputs.Length, inputs, InputSize);
        if (sent != inputs.Length)
        {
            // Windows blocks input into windows that run as administrator (UIPI),
            // and into the lock screen / UAC prompts.
            throw new InvalidOperationException(
                "Windows blocked the input. The target window probably runs as administrator, or the screen is locked.");
        }
    }
}
