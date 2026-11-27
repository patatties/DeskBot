namespace DeskBot.Core;

/// <summary>
/// Translates key names used by the model ("Return", "ctrl+s", "alt+Tab", "super", "Page_Down")
/// into Windows virtual-key codes.
/// </summary>
internal static class KeyMap
{
    public readonly record struct Key(ushort Vk, bool Extended);

    private static readonly Dictionary<string, Key> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = new(0x11, false), ["control"] = new(0x11, false), ["control_l"] = new(0x11, false),
        ["control_r"] = new(0xA3, true),
        ["shift"] = new(0x10, false), ["shift_l"] = new(0x10, false), ["shift_r"] = new(0xA1, false),
        ["alt"] = new(0x12, false), ["alt_l"] = new(0x12, false), ["alt_r"] = new(0xA5, true), ["option"] = new(0x12, false),
        ["super"] = new(0x5B, true), ["super_l"] = new(0x5B, true), ["super_r"] = new(0x5C, true),
        ["win"] = new(0x5B, true), ["windows"] = new(0x5B, true), ["meta"] = new(0x5B, true), ["cmd"] = new(0x5B, true),

        ["return"] = new(0x0D, false), ["enter"] = new(0x0D, false), ["kp_enter"] = new(0x0D, true),
        ["tab"] = new(0x09, false), ["iso_left_tab"] = new(0x09, false),
        ["escape"] = new(0x1B, false), ["esc"] = new(0x1B, false),
        ["backspace"] = new(0x08, false), ["back_space"] = new(0x08, false),
        ["delete"] = new(0x2E, true), ["del"] = new(0x2E, true),
        ["insert"] = new(0x2D, true), ["ins"] = new(0x2D, true),
        ["home"] = new(0x24, true), ["end"] = new(0x23, true),
        ["page_up"] = new(0x21, true), ["pageup"] = new(0x21, true), ["prior"] = new(0x21, true),
        ["page_down"] = new(0x22, true), ["pagedown"] = new(0x22, true), ["next"] = new(0x22, true),
        ["up"] = new(0x26, true), ["down"] = new(0x28, true), ["left"] = new(0x25, true), ["right"] = new(0x27, true),
        ["space"] = new(0x20, false),
        ["caps_lock"] = new(0x14, false), ["capslock"] = new(0x14, false),
        ["num_lock"] = new(0x90, true), ["scroll_lock"] = new(0x91, false),
        ["print"] = new(0x2C, true), ["printscreen"] = new(0x2C, true), ["print_screen"] = new(0x2C, true),
        ["pause"] = new(0x13, false), ["menu"] = new(0x5D, true), ["apps"] = new(0x5D, true),
        ["kp_add"] = new(0x6B, false), ["kp_subtract"] = new(0x6D, false),
        ["kp_multiply"] = new(0x6A, false), ["kp_divide"] = new(0x6F, true), ["kp_decimal"] = new(0x6E, false),
        ["plus"] = new(0xBB, false), ["minus"] = new(0xBD, false), ["comma"] = new(0xBC, false), ["period"] = new(0xBE, false),
        ["volume_up"] = new(0xAF, true), ["volume_down"] = new(0xAE, true), ["volume_mute"] = new(0xAD, true),
        ["xf86audioraisevolume"] = new(0xAF, true), ["xf86audiolowervolume"] = new(0xAE, true), ["xf86audiomute"] = new(0xAD, true),
        ["media_play_pause"] = new(0xB3, true), ["xf86audioplay"] = new(0xB3, true),
    };

    /// <summary>Splits "ctrl+shift+s" into keys. "ctrl++" means Ctrl and the plus key.</summary>
    public static List<Key> ParseCombo(string combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) throw new ArgumentException("Empty key name.");
        var parts = new List<string>();
        var text = combo.Trim();
        if (text.EndsWith("++")) { parts.AddRange(Split(text[..^2])); parts.Add("+"); }
        else if (text == "+") parts.Add("+");
        else parts.AddRange(Split(text));
        return parts.Select(Parse).ToList();

        static IEnumerable<string> Split(string s) =>
            s.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static Key Parse(string name)
    {
        if (Named.TryGetValue(name, out var k)) return k;

        // F1..F24
        if (name.Length >= 2 && (name[0] is 'F' or 'f') && int.TryParse(name[1..], out var f) && f is >= 1 and <= 24)
            return new Key((ushort)(0x70 + f - 1), false);

        // Numpad: KP_0..KP_9
        if (name.StartsWith("KP_", StringComparison.OrdinalIgnoreCase) && name.Length == 4 && char.IsDigit(name[3]))
            return new Key((ushort)(0x60 + (name[3] - '0')), false);

        if (name.Length == 1)
        {
            var c = name[0];
            if (c is >= 'a' and <= 'z') return new Key((ushort)char.ToUpperInvariant(c), false);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return new Key(c, false);
            // Punctuation: ask the active keyboard layout which key produces it.
            var scan = Native.VkKeyScanW(c);
            // VkKeyScanW: low byte = virtual key, -1 = no key on this layout.
            if (scan != -1) return new Key((ushort)(scan & 0xFF), false);
        }

        throw new ArgumentException($"Unknown key name '{name}'.");
    }

    /// <summary>Converts a hotkey text like "Ctrl+Alt+Escape" into RegisterHotKey arguments.</summary>
    public static (uint Modifiers, uint Vk) ParseHotkey(string text)
    {
        uint mods = 0;
        uint vk = 0;
        foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= Native.MOD_CONTROL; break;
                case "alt": mods |= Native.MOD_ALT; break;
                case "shift": mods |= Native.MOD_SHIFT; break;
                case "win" or "super": mods |= Native.MOD_WIN; break;
                default: vk = Parse(part).Vk; break;
            }
        }
        if (vk == 0) throw new ArgumentException($"Hotkey '{text}' has no key besides modifiers.");
        return (mods, vk);
    }
}
