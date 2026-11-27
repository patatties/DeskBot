using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeskBot.Core;

/// <summary>
/// API keys in .bot/secrets.dat, encrypted with Windows DPAPI for the current user.
/// Only the same Windows account on the same computer can read them; no admin needed.
/// </summary>
public sealed class SecretStore
{
    public const string AnthropicKey = "anthropic_api_key";
    public const string OpenRouterKey = "openrouter_api_key";
    public const string OpenWebUiKey = "openwebui_api_key";
    /// <summary>Read-only GitHub token, only needed for updates while the repository is private.</summary>
    public const string GitHubToken = "github_token";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DeskBot.secrets.v1");

    private readonly string _path;
    private Dictionary<string, string> _values = new();

    /// <summary>Set when secrets.dat exists but belongs to another user or PC.</summary>
    public string? LoadWarning { get; private set; }

    public SecretStore(BotHome home)
    {
        _path = home.SecretsPath;
        Load();
    }

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser);
            _values = JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? new();
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            LoadWarning = "The saved API key was encrypted on another Windows account or computer and can't be read here. Enter it again on the Model tab.";
            _values = new();
        }
    }

    public string? Get(string name) =>
        _values.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    public bool Has(string name) => Get(name) is not null;

    public void Set(string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) _values.Remove(name);
        else _values[name] = value.Trim();
        var cipher = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(_values), Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_path, cipher);
        LoadWarning = null;
    }

    /// <summary>The Anthropic key from secrets.dat, or else from the ANTHROPIC_API_KEY environment variable.</summary>
    public string? GetAnthropicKey() =>
        Get(AnthropicKey) ?? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
}
