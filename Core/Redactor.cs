using System.Text.RegularExpressions;

namespace DeskBot.Core;

/// <summary>
/// Recognizes and hides secrets (API keys, tokens, passwords) in text that goes to the logs.
/// It is a heuristic: it catches common key formats, "password: …" style text and
/// password-like single words, so they don't end up in run.log.
/// </summary>
internal static partial class Redactor
{
    public const string Mask = "••••";

    // Well-known key and token formats.
    [GeneratedRegex(@"(sk-ant-[A-Za-z0-9_\-]{10,}|sk-or-v1-[A-Za-z0-9]{20,}|sk-(?:proj-)?[A-Za-z0-9_\-]{20,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|xox[abpr]-[A-Za-z0-9\-]{10,}|AIza[0-9A-Za-z_\-]{30,}|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,})")]
    private static partial Regex KnownKeys();

    // "password: xyz", "wachtwoord = xyz", "api key is xyz", "pincode: 1234"
    [GeneratedRegex(@"(?i)\b(password|passwd|pwd|wachtwoord|passcode|pincode|pin code|secret|token|api[ _-]?key)(\s*(?:is|=|:)\s*)(\S+)")]
    private static partial Regex LabeledSecret();

    /// <summary>Replaces known keys and labeled secrets with ••••.</summary>
    public static string MaskSecrets(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var masked = KnownKeys().Replace(text, Mask);
        return LabeledSecret().Replace(masked, m => m.Groups[1].Value + m.Groups[2].Value + Mask);
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[A-Za-z]{2,}$")]
    private static partial Regex Email();

    /// <summary>
    /// True when the text looks like a password or key: a known key format, a labeled secret,
    /// or a single word of 8+ characters with a real symbol (not _ - .) plus at least two of
    /// lowercase/uppercase/digits. File names like "Invoice-2024-03" are not flagged.
    /// </summary>
    public static bool LooksLikeSecret(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (KnownKeys().IsMatch(t) || LabeledSecret().IsMatch(t)) return true;
        if (t.Length < 8 || t.Length > 128 || t.Any(char.IsWhiteSpace)) return false;
        if (Email().IsMatch(t) || t.Contains('/') || t.Contains('\\')) return false; // e-mail, URL or path

        var hasSymbol = t.Any(c => !char.IsLetterOrDigit(c) && c is not ('_' or '-' or '.'));
        var others = (t.Any(char.IsLower) ? 1 : 0) + (t.Any(char.IsUpper) ? 1 : 0) + (t.Any(char.IsDigit) ? 1 : 0);
        return hasSymbol && others >= 2;
    }
}
