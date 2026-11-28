using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Automation;

namespace DeskBot.Core;

/// <summary>One thing the user did, as recorded by observe mode.</summary>
/// <param name="Kind">window | url | click | typing | keys | idle | back | excluded | note</param>
public sealed record ObserveEvent(
    [property: JsonPropertyName("t")] DateTime Time,
    [property: JsonPropertyName("k")] string Kind,
    [property: JsonPropertyName("app")] string App,
    [property: JsonPropertyName("win")] string Window,
    [property: JsonPropertyName("text")] string Text)
{
    /// <summary>"09:14:03  click  Outlook — Inbox: button "Reply"".</summary>
    public string Line
    {
        get
        {
            var where = App.Length == 0 ? "" : Window.Length == 0 ? App : $"{App} — {Window}";
            var sep = where.Length > 0 && Text.Length > 0 ? ": " : "";
            return $"{Time:HH:mm:ss}  {Kind,-8} {where}{sep}{Text}";
        }
    }
}

/// <summary>
/// Observe mode: watches what the user does, without screenshots, and writes it as short text events to
/// .bot/observe/raw/yyyy-MM-dd.jsonl. It records which window is in front (and the web address, without its
/// query string), what the user clicks (the name of the button, link or field, via UI Automation), where the
/// user types and how much (never what), and keyboard shortcuts. Never recorded: typed text, password fields,
/// private browser windows, excluded programs and titles, DeskBot's own windows, and anything while a DeskBot
/// task runs. The hooks only queue the input; a worker thread does the UI Automation lookups, so the user's
/// input is never slowed down.
/// </summary>
internal sealed class ActivityRecorder : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const uint LLMHF_INJECTED = 0x01;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint WM_QUIT = 0x0012;
    private const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
    private const int WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204;

    private static readonly TimeSpan TypingPause = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan IdleAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TitleStable = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromMilliseconds(1500);

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT { public Native.POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public Native.POINT pt; }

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
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
#pragma warning restore SYSLIB1054

    /// <summary>Raw input from the hooks: a click at a point, a typed character, or a key / shortcut.</summary>
    private readonly record struct Input(char Type, int X, int Y, string Key);

    private readonly BotHome _home;
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly HookProc _mouseProc;
    private readonly HookProc _keyboardProc;
    private readonly object _fileLock = new();
    private BlockingCollection<Input>? _queue;
    private Thread? _hookThread, _worker;
    private uint _hookThreadId;
    private volatile bool _stopping;
    private volatile bool _suspended;
    private HashSet<string> _excludedProcesses = new(StringComparer.OrdinalIgnoreCase);
    private string[] _excludedTitleWords = [];

    // Worker state (worker thread only).
    private readonly Dictionary<uint, string> _appNames = [];
    private IntPtr _fgHwnd;
    private string _fgApp = "", _fgTitle = "", _loggedTitle = "";
    private IntPtr _loggedHwnd;
    private bool _fgExcluded, _loggedExcluded;
    private string? _pendingTitle;
    private IntPtr _pendingHwnd;
    private DateTime _pendingSince;
    private string _lastUrl = "";
    private DateTime _lastInput = DateTime.Now;
    private bool _idleLogged;
    private int _typedChars;
    private string? _typingField;
    private bool _typingPassword;
    private DateTime _lastTyped;

    public ActivityRecorder(BotHome home)
    {
        _home = home;
        _mouseProc = MouseHook;
        _keyboardProc = KeyboardHook;
    }

    public string RawDir => Path.Combine(_home.ObserveDir, "raw");

    public bool IsRunning => _worker is not null;

    /// <summary>Events recorded today (since DeskBot started).</summary>
    public int CountToday { get; private set; }
    private DateTime _countDay = DateTime.Today;

    /// <summary>Raised (on the worker thread) for every recorded event.</summary>
    public event Action<ObserveEvent>? Recorded;

    /// <summary>While a DeskBot task runs, nothing is recorded: what happens on screen then is the agent's work.</summary>
    public bool SuspendedForTask
    {
        get => _suspended;
        set
        {
            if (_suspended == value) return;
            _suspended = value;
            if (IsRunning)
                Write(new ObserveEvent(DateTime.Now, "note", "", "",
                    value ? "DeskBot task started; not recording until it ends" : "DeskBot task ended; recording again"));
        }
    }

    /// <summary>Programs (process names) and title words that are never recorded.</summary>
    public void SetExclusions(IEnumerable<string> processes, IEnumerable<string> titleWords)
    {
        _excludedProcesses = new HashSet<string>(processes.Select(p => p.Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase))
            .Where(p => p.Length > 0), StringComparer.OrdinalIgnoreCase);
        _excludedTitleWords = titleWords.Select(w => w.Trim()).Where(w => w.Length > 0).ToArray();
    }

    public void Start()
    {
        if (IsRunning) return;
        Directory.CreateDirectory(RawDir);
        _stopping = false;
        _queue = new BlockingCollection<Input>(new ConcurrentQueue<Input>(), 5000);
        _fgHwnd = _loggedHwnd = IntPtr.Zero;
        _loggedTitle = _lastUrl = "";
        _pendingTitle = null;
        _lastInput = DateTime.Now;
        _idleLogged = false;
        _typedChars = 0;

        var ready = new ManualResetEventSlim();
        _hookThread = new Thread(() =>
        {
            _hookThreadId = GetCurrentThreadId();
            var module = GetModuleHandleW(null);
            var mouse = SetWindowsHookExW(WH_MOUSE_LL, _mouseProc, module, 0);
            var keyboard = SetWindowsHookExW(WH_KEYBOARD_LL, _keyboardProc, module, 0);
            ready.Set();
            while (GetMessageW(out _, IntPtr.Zero, 0, 0) > 0) { }
            if (mouse != IntPtr.Zero) UnhookWindowsHookEx(mouse);
            if (keyboard != IntPtr.Zero) UnhookWindowsHookEx(keyboard);
        })
        { IsBackground = true, Name = "DeskBot observe hooks" };
        _hookThread.Start();
        ready.Wait(2000);

        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "DeskBot observe worker" };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
        Write(new ObserveEvent(DateTime.Now, "note", "", "", "observing started"));
    }

    public void Stop()
    {
        if (!IsRunning) return;
        _stopping = true;
        if (_hookThread is not null)
        {
            PostThreadMessageW(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _hookThread.Join(1000);
            _hookThread = null;
        }
        _queue?.CompleteAdding();
        _worker?.Join(3000);
        _worker = null;
        _queue = null;
        Write(new ObserveEvent(DateTime.Now, "note", "", "", "observing stopped"));
    }

    public void Dispose() => Stop();

    /// <summary>Deletes raw event files older than the given number of days.</summary>
    public void DeleteOldRaw(int keepDays)
    {
        if (!Directory.Exists(RawDir)) return;
        var cutoff = DateTime.Today.AddDays(-Math.Max(1, keepDays) + 1);
        foreach (var file in Directory.GetFiles(RawDir, "*.jsonl"))
        {
            if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd", null,
                    System.Globalization.DateTimeStyles.None, out var day) && day < cutoff)
            {
                try { File.Delete(file); } catch { /* in use: next time */ }
            }
        }
    }

    /// <summary>Reads the recorded events of one day (oldest first).</summary>
    public static List<ObserveEvent> ReadDay(string rawDir, DateTime day)
    {
        var file = Path.Combine(rawDir, $"{day:yyyy-MM-dd}.jsonl");
        var list = new List<ObserveEvent>();
        if (!File.Exists(file)) return list;
        string[] lines;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            lines = reader.ReadToEnd().Split('\n');
        }
        catch (IOException) { return list; }
        foreach (var line in lines)
        {
            if (line.Trim().Length == 0) continue;
            try { if (JsonSerializer.Deserialize<ObserveEvent>(line, Json) is { } e) list.Add(e); }
            catch (JsonException) { /* a half-written last line */ }
        }
        return list;
    }

    // ------------------------------------------------------------------ hooks (must return fast)

    private IntPtr MouseHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_suspended && (wParam.ToInt32() is WM_LBUTTONDOWN or WM_RBUTTONDOWN))
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if ((info.flags & LLMHF_INJECTED) == 0)
                _queue?.TryAdd(new Input(wParam.ToInt32() == WM_RBUTTONDOWN ? 'r' : 'c', info.pt.X, info.pt.Y, ""));
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_suspended && (wParam.ToInt32() is WM_KEYDOWN or WM_SYSKEYDOWN))
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var vk = info.vkCode;
            if ((info.flags & LLKHF_INJECTED) == 0 && !IsModifier(vk))
            {
                // The modifier state is read from Windows at every key press, never tracked from key-up events: a
                // missed key-up (e.g. after Win+L) would otherwise turn ordinary typing into "shortcuts", which would
                // reveal the typed letters.
                var ctrl = Held(0x11);
                var alt = Held(0x12);
                var shift = Held(0x10);
                var win = Held(0x5B) || Held(0x5C);
                var altGr = Held(0xA5) && ctrl; // right Alt with Ctrl = AltGr on many keyboards (types @, €…), not a shortcut
                var shortcut = (ctrl || alt || win) && !altGr;
                if (shortcut) _queue?.TryAdd(new Input('k', 0, 0, Combo(vk, ctrl, alt, shift, win)));
                else if (IsTypingKey(vk)) _queue?.TryAdd(new Input('t', 0, 0, ""));
                else if (KeyName(vk) is { } name) _queue?.TryAdd(new Input('k', 0, 0, (shift ? "Shift+" : "") + name));
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static bool Held(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool IsModifier(uint vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5) or 0x14;

    /// <summary>Keys that produce text: letters, digits, space, numpad, punctuation. Backspace and arrows count as editing.</summary>
    private static bool IsTypingKey(uint vk) =>
        vk is 0x20 or 0x08 or 0x2E or (>= 0x25 and <= 0x28) or (>= 0x30 and <= 0x39) or (>= 0x41 and <= 0x5A) or
              (>= 0x60 and <= 0x6F) or (>= 0xBA and <= 0xC0) or (>= 0xDB and <= 0xDF) or 0xE2;

    /// <summary>Keys worth recording on their own (without Ctrl/Alt/Win); null = not recorded.</summary>
    private static string? KeyName(uint vk) => vk switch
    {
        0x0D => "Enter",
        0x1B => "Escape",
        0x09 => null, // Tab between fields: only noise
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        0x21 => "PageUp",
        0x22 => "PageDown",
        _ => null,
    };

    private static string Combo(uint vk, bool ctrl, bool alt, bool shift, bool win)
    {
        var sb = new StringBuilder();
        if (ctrl) sb.Append("Ctrl+");
        if (alt) sb.Append("Alt+");
        if (shift) sb.Append("Shift+");
        if (win) sb.Append("Win+");
        sb.Append(vk switch
        {
            >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)vk).ToString(),
            0x0D => "Enter", 0x1B => "Escape", 0x09 => "Tab", 0x20 => "Space", 0x08 => "Backspace", 0x2E => "Delete",
            0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down", 0x24 => "Home", 0x23 => "End",
            0x21 => "PageUp", 0x22 => "PageDown",
            >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
            _ => $"key{vk:X2}",
        });
        return sb.ToString();
    }

    // ------------------------------------------------------------------ worker

    private void WorkerLoop()
    {
        var queue = _queue!;
        var lastPoll = DateTime.MinValue;
        while (!_stopping || queue.Count > 0)
        {
            Input input = default;
            bool got;
            try { got = queue.TryTake(out input, 500); }
            catch (InvalidOperationException) { got = false; } // completed

            try
            {
                var now = DateTime.Now;
                if (now - lastPoll >= TimeSpan.FromSeconds(1) || got)
                {
                    PollForeground(now);
                    lastPoll = now;
                }
                if (got && !_suspended) Handle(input, now);
                if (_typedChars > 0 && now - _lastTyped >= TypingPause) FlushTyping();
                if (!_idleLogged && now - _lastInput >= IdleAfter && !_suspended)
                {
                    FlushTyping();
                    Write(new ObserveEvent(_lastInput, "idle", "", "", "no mouse or keyboard use since this time"));
                    _idleLogged = true;
                }
            }
            catch (Exception ex)
            {
                // A window that closed mid-lookup or an app that does not answer: skip this event, keep watching.
                System.Diagnostics.Debug.WriteLine($"Observe: {ex.Message}");
            }

            if (_stopping && !got && queue.IsCompleted) break;
        }
        FlushTyping();
    }

    private void Handle(Input input, DateTime now)
    {
        if (_idleLogged)
        {
            _idleLogged = false;
            Write(new ObserveEvent(now, "back", "", "", $"back after {(int)(now - _lastInput).TotalMinutes} minutes"));
        }
        _lastInput = now;

        switch (input.Type)
        {
            case 'c' or 'r':
            {
                FlushTyping();
                var root = Native.RootWindowAt(input.X, input.Y);
                if (root == IntPtr.Zero || IsOwn(root) || IsExcluded(root)) return;
                var app = AppName(root);
                var what = Lookup(() => DescribeAt(input.X, input.Y)) ?? "an unnamed spot";
                Write(new ObserveEvent(now, "click", app, Clip(Redactor.MaskSecrets(Native.WindowTitle(root)), 120),
                    (input.Type == 'r' ? "right-click on " : "") + what));
                break;
            }
            case 't':
            {
                if (_fgHwnd == IntPtr.Zero || _fgExcluded || IsOwn(_fgHwnd)) return;
                if (_typedChars == 0)
                {
                    var focus = Lookup(DescribeFocus);
                    _typingPassword = focus?.Password ?? false;
                    _typingField = focus?.Name;
                }
                _typedChars++;
                _lastTyped = now;
                break;
            }
            case 'k':
            {
                FlushTyping();
                if (_fgHwnd == IntPtr.Zero || _fgExcluded || IsOwn(_fgHwnd)) return;
                Write(new ObserveEvent(now, "keys", _fgApp, Clip(Redactor.MaskSecrets(_fgTitle), 120), input.Key));
                break;
            }
        }
    }

    private void FlushTyping()
    {
        if (_typedChars == 0) return;
        var text = _typingPassword
            ? "typed in a password field"
            : $"typed ~{_typedChars} characters" + (string.IsNullOrEmpty(_typingField) ? "" : $" in \"{_typingField}\"");
        Write(new ObserveEvent(_lastTyped, "typing", _fgApp, Clip(Redactor.MaskSecrets(_fgTitle), 120), text));
        _typedChars = 0;
        _typingField = null;
        _typingPassword = false;
    }

    /// <summary>Notices a new window in front, or a new title (another tab, document or e-mail), once it has been stable for 2 s.</summary>
    private void PollForeground(DateTime now)
    {
        var hwnd = Native.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return;
        if (IsOwn(hwnd))
        {
            // DeskBot itself is in front: typing there is not recorded, and the next window counts as new again.
            if (_fgHwnd != hwnd) FlushTyping();
            _fgHwnd = hwnd;
            _fgTitle = "";
            return;
        }
        var title = Native.WindowTitle(hwnd);

        if (hwnd != _fgHwnd || title != _fgTitle)
        {
            if (hwnd != _fgHwnd) FlushTyping();
            _fgHwnd = hwnd;
            _fgTitle = title;
            _fgApp = AppName(hwnd);
            _fgExcluded = IsExcluded(hwnd);
        }
        if (_suspended) return;
        if (hwnd == _loggedHwnd && title == _loggedTitle) return;

        if (_pendingHwnd != hwnd || _pendingTitle != title)
        {
            _pendingHwnd = hwnd;
            _pendingTitle = title;
            _pendingSince = now;
            return;
        }
        if (now - _pendingSince < TitleStable) return;

        FlushTyping();
        _loggedHwnd = hwnd;
        _loggedTitle = title;
        if (_fgExcluded)
        {
            if (!_loggedExcluded) Write(new ObserveEvent(_pendingSince, "excluded", "", "", "private or excluded window (not recorded)"));
            _loggedExcluded = true;
            return;
        }
        _loggedExcluded = false;
        Write(new ObserveEvent(_pendingSince, "window", _fgApp, Clip(Redactor.MaskSecrets(title), 160), ""));

        if (PrivateBrowserGuard.IsBrowser(Native.ProcessNameOfWindow(hwnd)) && Lookup(() => BrowserAddress(hwnd)) is { } url && url != _lastUrl)
        {
            _lastUrl = url;
            Write(new ObserveEvent(_pendingSince, "url", _fgApp, "", url));
        }
    }

    private bool IsOwn(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == _ownPid;
    }

    private bool IsExcluded(IntPtr hwnd)
    {
        var process = Native.ProcessNameOfWindow(hwnd) ?? "";
        var title = Native.WindowTitle(hwnd);
        if (_excludedProcesses.Contains(process)) return true;
        if (_excludedTitleWords.Any(w => title.Contains(w, StringComparison.OrdinalIgnoreCase))) return true;
        return PrivateBrowserGuard.IsBrowser(process) && PrivateBrowserGuard.LooksPrivate(hwnd);
    }

    /// <summary>The program's own name ("Microsoft Outlook"), else its process name; remembered per process.</summary>
    private string AppName(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (_appNames.TryGetValue(pid, out var known)) return known;
        string name;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            string? description = null;
            try { description = p.MainModule?.FileVersionInfo.FileDescription; } catch { /* administrator program */ }
            name = string.IsNullOrWhiteSpace(description) ? p.ProcessName : description.Trim();
        }
        catch
        {
            name = Native.ProcessNameOfWindow(hwnd) ?? "?";
        }
        if (_appNames.Count > 500) _appNames.Clear();
        return _appNames[pid] = name;
    }

    /// <summary>Runs a UI Automation lookup with a time limit: an app that hangs must not stop the recording.</summary>
    private static T? Lookup<T>(Func<T?> lookup) where T : class
    {
        var task = Task.Run(() => { try { return lookup(); } catch { return null; } });
        return task.Wait(LookupTimeout) ? task.Result : null;
    }

    private sealed record Focus(string? Name, bool Password);

    private static Focus? DescribeFocus()
    {
        var e = AutomationElement.FocusedElement;
        if (e is null) return null;
        var c = e.Current;
        if (c.IsPassword) return new Focus(null, true);
        var name = Clean(c.Name);
        if (name.Length == 0) name = Clean(c.LocalizedControlType);
        return new Focus(Clip(Redactor.MaskSecrets(name), 80), false);
    }

    /// <summary>"button "Reply"", "link "Invoices"", "list item "Q3 report.xlsx"", or the nearest named parent.</summary>
    private static string? DescribeAt(int x, int y)
    {
        var e = AutomationElement.FromPoint(new System.Windows.Point(x, y));
        var walker = TreeWalker.ControlViewWalker;
        for (var depth = 0; e is not null && depth < 4; depth++, e = walker.GetParent(e))
        {
            var c = e.Current;
            if (c.IsPassword) return "a password field";
            var name = Clean(c.Name);
            var kind = Clean(c.LocalizedControlType);
            if (name.Length > 0)
                return (depth == 0 ? "" : "something in ") + (kind.Length > 0 ? $"{kind} " : "") + $"\"{Clip(Redactor.MaskSecrets(name), 100)}\"";
        }
        return null;
    }

    /// <summary>The address in a browser's address bar, without query string or fragment (they can hold personal data).</summary>
    private static string? BrowserAddress(IntPtr hwnd)
    {
        var root = AutomationElement.FromHandle(hwnd);
        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement El, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;
        while (queue.Count > 0 && visited++ < 400)
        {
            var (el, depth) = queue.Dequeue();
            var c = el.Current;
            if (c.ControlType == ControlType.Document) continue; // the page itself
            if (c.ControlType == ControlType.Edit && el.TryGetCurrentPattern(ValuePattern.Pattern, out var p))
            {
                var value = ((ValuePattern)p).Current.Value?.Trim() ?? "";
                if (value.Length > 3 && !value.Contains(' ') && value.Contains('.')) return CleanUrl(value);
            }
            if (depth >= 8) continue;
            for (var child = walker.GetFirstChild(el); child is not null; child = walker.GetNextSibling(child))
                queue.Enqueue((child, depth + 1));
        }
        return null;
    }

    private static string CleanUrl(string url)
    {
        var cut = url.IndexOfAny(['?', '#']);
        if (cut >= 0) url = url[..cut];
        foreach (var scheme in new[] { "https://", "http://" })
            if (url.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) url = url[scheme.Length..];
        return Clip(url.TrimEnd('/'), 160);
    }

    private static string Clean(string? s) =>
        string.Join(' ', (s ?? "").Replace("​", "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private void Write(ObserveEvent e)
    {
        try
        {
            lock (_fileLock)
            {
                Directory.CreateDirectory(RawDir);
                File.AppendAllText(Path.Combine(RawDir, $"{e.Time:yyyy-MM-dd}.jsonl"),
                    JsonSerializer.Serialize(e, Json) + "\n", new UTF8Encoding(false));
                if (_countDay != DateTime.Today) { _countDay = DateTime.Today; CountToday = 0; }
                CountToday++;
            }
        }
        catch (IOException) { return; }
        Recorded?.Invoke(e);
    }
}
