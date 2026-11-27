using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DeskBot.Core;

/// <summary>
/// Works out which program a window really belongs to, for the blocked-programs list. A window matches a blocked
/// entry by its process name, the program's description or product name (e.g. "Outlook" for olk.exe), and for
/// Windows apps hosted by ApplicationFrameHost (Settings, Calculator…) by the app inside it.
/// </summary>
internal static partial class WindowIdentity
{
    /// <summary>Windows parts that can start programs from typed text: the Run box, Start search, Explorer's address bar.</summary>
    private static readonly HashSet<string> Launchers = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "SearchHost", "SearchApp", "SearchUI", "StartMenuExperienceHost", "ShellExperienceHost",
    };

    private static readonly ConcurrentDictionary<uint, (string[] Names, long Started, DateTime At)> NamesByPid = new();

    /// <summary>Programs whose windows host command-line shells (tabs or consoles).</summary>
    private static readonly HashSet<string> TerminalHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "WindowsTerminalPreview", "OpenConsole", "conhost",
    };

    /// <summary>Command-line shells. Blocking one also blocks every terminal window, because any shell can run in it.</summary>
    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "pwsh", "cmd", "wsl", "bash", "ubuntu", "WindowsTerminal", "WindowsTerminalPreview", "OpenConsole", "conhost",
    };

    /// <summary>The blocked entry this window matches, or null.</summary>
    public static string? BlockedMatch(IntPtr window, IEnumerable<string> blocked)
    {
        if (window == IntPtr.Zero) return null;
        var names = NamesOf(window);
        var entries = blocked.Select(b => (Entry: b, Name: Normalize(b))).Where(b => b.Name.Length > 0).ToList();
        foreach (var (entry, name) in entries)
        {
            if (names.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase))) return entry;
        }

        // A terminal window (Windows Terminal, console) runs shells in tabs that don't own the window. When any shell is
        // blocked, the terminal is too: otherwise "powershell" on the list does nothing for PowerShell in Windows Terminal.
        if (names.Count > 0 && TerminalHosts.Contains(names[0]) &&
            entries.FirstOrDefault(b => Shells.Contains(b.Name)) is { Entry: not null } shell)
            return $"{shell.Entry} (in {names[0]})";
        return null;
    }

    /// <summary>
    /// When text is typed into a launcher (Run box, Start search, Explorer address bar) and names a blocked program,
    /// the blocked entry; otherwise null. Prevents starting e.g. "cmd" or "powershell -c …" that way.
    /// </summary>
    public static string? LaunchesBlocked(IntPtr window, string text, IEnumerable<string> blocked)
    {
        if (window == IntPtr.Zero || string.IsNullOrWhiteSpace(text)) return null;
        var process = Native.ProcessNameOfWindow(window);
        if (process is null || !Launchers.Contains(process)) return null;
        foreach (var entry in blocked)
        {
            var e = Normalize(entry);
            if (e.Length > 0 && Regex.IsMatch(text, $@"(?<![\w-]){Regex.Escape(e)}(\.exe)?(?![\w-])", RegexOptions.IgnoreCase)) return entry;
        }
        return null;
    }

    private static string Normalize(string entry)
    {
        var e = entry.Trim();
        return e.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? e[..^4] : e;
    }

    /// <summary>Process names, descriptions and product names for the window (and the app inside a frame host).</summary>
    private static List<string> NamesOf(IntPtr window)
    {
        var names = new List<string>();
        Native.GetWindowThreadProcessId(window, out var pid);
        names.AddRange(NamesOfPid(pid));

        // Windows apps (Settings, Calculator, Photos…) are hosted by ApplicationFrameHost: also look at the app's own window.
        if (names.Count > 0 && names[0].Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            EnumChildWindows(window, (child, _) =>
            {
                Native.GetWindowThreadProcessId(child, out var childPid);
                if (childPid != pid) names.AddRange(NamesOfPid(childPid));
                return true;
            }, IntPtr.Zero);
        }
        return names;
    }

    /// <summary>
    /// Names of a process. Cached only briefly and tied to the process's start time: Windows reuses process IDs, so a
    /// long-lived cache could give a new (blocked) program the names of an old (allowed) one. Failures are not cached.
    /// </summary>
    private static string[] NamesOfPid(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            long started;
            try { started = p.StartTime.ToUniversalTime().Ticks; }
            catch { started = 0; } // protected process: no start time; use a short cache anyway

            if (NamesByPid.TryGetValue(pid, out var cached) && cached.Started == started &&
                DateTime.UtcNow - cached.At < TimeSpan.FromSeconds(10))
                return cached.Names;

            var list = new List<string> { p.ProcessName };
            try
            {
                if (p.MainModule?.FileName is { } path)
                {
                    var info = FileVersionInfo.GetVersionInfo(path);
                    if (!string.IsNullOrWhiteSpace(info.FileDescription)) list.Add(info.FileDescription.Trim());
                    if (!string.IsNullOrWhiteSpace(info.ProductName)) list.Add(info.ProductName.Trim());
                }
            }
            catch { /* elevated or protected process: the process name is enough */ }
            var names = list.ToArray();
            NamesByPid[pid] = (names, started, DateTime.UtcNow);
            return names;
        }
        catch
        {
            return []; // process gone or no access: not cached
        }
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

#pragma warning disable SYSLIB1054 // callback needs delegate marshalling
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);
#pragma warning restore SYSLIB1054
}
