using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace DeskBot.Core;

/// <summary>
/// Opens web pages in the user's default browser, optionally in a private / incognito window.
/// Only http(s) addresses are allowed.
/// </summary>
internal static class BrowserLauncher
{
    private sealed record Browser(string Name, string Exe, string PrivateFlag);

    /// <summary>Opens the URL and returns a short description of what was opened.</summary>
    public static string Open(string url, bool privateMode)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("Only web addresses starting with http:// or https:// can be opened.");

        // When DeskBot runs as administrator, a browser started by it would be too. Browsing the web with admin rights
        // is dangerous, so then the browser is started with normal rights.
        var elevated = Native.IsSelfElevated;

        if (!privateMode)
        {
            if (elevated)
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { uri.AbsoluteUri } });
            else
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return $"Opened {uri.Host} in the default browser.";
        }

        var browser = DefaultBrowser() ?? EdgeFallback()
                      ?? throw new InvalidOperationException("No browser found that supports a private window.");
        ProcessStartInfo psi;
        if (elevated)
        {
            // runas /trustlevel:0x20000 starts a program as a basic (non-administrator) user.
            psi = new ProcessStartInfo("runas.exe") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("/trustlevel:0x20000");
            psi.ArgumentList.Add($"\"{browser.Exe}\" {browser.PrivateFlag} {uri.AbsoluteUri}");
        }
        else
        {
            psi = new ProcessStartInfo(browser.Exe) { UseShellExecute = false };
            psi.ArgumentList.Add(browser.PrivateFlag);
            psi.ArgumentList.Add(uri.AbsoluteUri);
        }
        Process.Start(psi);
        return $"Opened {uri.Host} in a private {browser.Name} window.";
    }

    /// <summary>The user's default browser, if it is one we know how to open privately.</summary>
    private static Browser? DefaultBrowser()
    {
        try
        {
            using var choice = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            var progId = choice?.GetValue("ProgId") as string;
            if (string.IsNullOrEmpty(progId)) return null;

            using var cmdKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
            var exe = ExeFromCommand(cmdKey?.GetValue(null) as string);
            if (exe is null) return null;

            var file = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
            return file switch
            {
                "msedge" => new Browser("Edge InPrivate", exe, "--inprivate"),
                "chrome" => new Browser("Chrome incognito", exe, "--incognito"),
                "brave" => new Browser("Brave private", exe, "--incognito"),
                "vivaldi" => new Browser("Vivaldi private", exe, "--incognito"),
                "opera" or "launcher" when exe.Contains("Opera", StringComparison.OrdinalIgnoreCase)
                    => new Browser("Opera private", exe, "--private"),
                "firefox" => new Browser("Firefox private", exe, "-private-window"),
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Microsoft Edge is present on every Windows 10/11 PC.</summary>
    private static Browser? EdgeFallback()
    {
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                 })
        {
            var exe = Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe");
            if (File.Exists(exe)) return new Browser("Edge InPrivate", exe, "--inprivate");
        }
        return null;
    }

    private static string? ExeFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        command = command.Trim();
        string exe;
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            if (end < 0) return null;
            exe = command[1..end];
        }
        else
        {
            var space = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (space < 0) return null;
            exe = command[..(space + 4)];
        }
        return File.Exists(exe) ? exe : null;
    }
}
