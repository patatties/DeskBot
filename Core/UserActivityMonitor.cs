using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DeskBot.Core;

/// <summary>
/// Notices when the *user* uses the mouse or keyboard, as opposed to DeskBot's own input.
/// Uses low-level hooks (no admin rights needed): Windows marks input sent by programs as
/// "injected", so real user input can be told apart. Input into DeskBot's own windows
/// (approval dialogs etc.) is ignored. The hooks run on their own thread so they never block.
/// </summary>
internal sealed class UserActivityMonitor : IDisposable
{
    public static UserActivityMonitor Instance { get; } = new();

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const uint LLMHF_INJECTED = 0x01;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint WM_QUIT = 0x0012;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public Native.POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public Native.POINT pt;
    }

#pragma warning disable SYSLIB1054 // hooks need delegate marshalling; classic DllImport is fine here
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
#pragma warning restore SYSLIB1054

    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly HookProc _mouseProc;
    private readonly HookProc _keyboardProc;
    private Thread? _thread;
    private uint _threadId;
    private long _lastUserInputTicks;            // UTC ticks
    private long _lastUserCursor = long.MinValue; // packed x/y
    private long _agentMoveTicks;
    private long _agentMovePos = long.MinValue;

    private UserActivityMonitor()
    {
        _mouseProc = MouseHook;
        _keyboardProc = KeyboardHook;
    }

    public bool IsRunning => _thread is not null;

    /// <summary>When the user last used mouse or keyboard (outside DeskBot's windows).</summary>
    public DateTime LastUserInputUtc => new(Interlocked.Read(ref _lastUserInputTicks), DateTimeKind.Utc);

    /// <summary>Where the user last left the mouse pointer, if known.</summary>
    public (int X, int Y)? LastUserCursor
    {
        get
        {
            var v = Interlocked.Read(ref _lastUserCursor);
            return v == long.MinValue ? null : Unpack(v);
        }
    }

    public TimeSpan IdleFor => DateTime.UtcNow - LastUserInputUtc;

    public void Start()
    {
        if (_thread is not null) return;
        // Forget the previous task: the user worked in between, so an old pointer position must never be restored.
        Interlocked.Exchange(ref _lastUserCursor, long.MinValue);
        Interlocked.Exchange(ref _lastUserInputTicks, 0);
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            var module = GetModuleHandleW(null);
            var mouse = SetWindowsHookExW(WH_MOUSE_LL, _mouseProc, module, 0);
            var keyboard = SetWindowsHookExW(WH_KEYBOARD_LL, _keyboardProc, module, 0);
            ready.Set();
            while (GetMessageW(out _, IntPtr.Zero, 0, 0) > 0) { }
            if (mouse != IntPtr.Zero) UnhookWindowsHookEx(mouse);
            if (keyboard != IntPtr.Zero) UnhookWindowsHookEx(keyboard);
        })
        { IsBackground = true, Name = "DeskBot input monitor" };
        _thread.Start();
        ready.Wait(2000);
    }

    /// <summary>DeskBot moved the pointer itself (SetCursorPos); don't mistake the resulting event for the user.</summary>
    public void NoteAgentMove(int x, int y)
    {
        Interlocked.Exchange(ref _agentMovePos, Pack(x, y));
        Interlocked.Exchange(ref _agentMoveTicks, DateTime.UtcNow.Ticks);
    }

    private IntPtr MouseHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if ((info.flags & LLMHF_INJECTED) == 0 && !IsEchoOfAgentMove(info.pt) && !IsOwnWindowAt(info.pt))
            {
                Interlocked.Exchange(ref _lastUserInputTicks, DateTime.UtcNow.Ticks);
                Interlocked.Exchange(ref _lastUserCursor, Pack(info.pt.X, info.pt.Y));
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if ((info.flags & LLKHF_INJECTED) == 0 && !IsOwnForeground())
                Interlocked.Exchange(ref _lastUserInputTicks, DateTime.UtcNow.Ticks);
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private bool IsEchoOfAgentMove(Native.POINT pt) =>
        Interlocked.Read(ref _agentMovePos) == Pack(pt.X, pt.Y) &&
        DateTime.UtcNow.Ticks - Interlocked.Read(ref _agentMoveTicks) < TimeSpan.TicksPerMillisecond * 250;

    private bool IsOwnWindowAt(Native.POINT pt)
    {
        var hwnd = Native.WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == _ownPid;
    }

    private bool IsOwnForeground()
    {
        var hwnd = Native.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == _ownPid;
    }

    private static long Pack(int x, int y) => ((long)x << 32) | (uint)y;
    private static (int, int) Unpack(long v) => ((int)(v >> 32), (int)(v & 0xFFFFFFFF));

    public void Dispose()
    {
        if (_thread is null) return;
        PostThreadMessageW(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1000);
        _thread = null;
    }
}
