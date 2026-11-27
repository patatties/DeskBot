using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace DeskBot.Core;

/// <summary>Start with Windows via the per-user Run key (HKCU), which needs no admin rights.</summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // One entry per DeskBot folder, so several bots can coexist.
    private static string ValueName(BotHome home) =>
        "DeskBot-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(home.Root.ToLowerInvariant())))[..8];

    private static string Command => $"\"{Environment.ProcessPath}\" --tray";

    public static bool IsEnabled(BotHome home)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName(home)) is string value &&
               string.Equals(value, Command, StringComparison.OrdinalIgnoreCase);
    }

    public static void Set(BotHome home, bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (enabled) key.SetValue(ValueName(home), Command);
        else key.DeleteValue(ValueName(home), throwOnMissingValue: false);
    }
}
