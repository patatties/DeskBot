using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeskBot.Core;

/// <summary>
/// API keys in .bot/secrets.dat. Two protections:
/// <list type="bullet">
/// <item>Windows (default): encrypted with DPAPI for the current user. Only the same Windows account on the same
/// computer can read them; nothing to type.</item>
/// <item>Password: AES-256-GCM with a key derived from the user's password (PBKDF2-SHA256, 600,000 rounds, random
/// salt). The password is never stored; DeskBot asks for it at every start. Also works on another computer.</item>
/// </list>
/// </summary>
public sealed class SecretStore
{
    public const string AnthropicKey = "anthropic_api_key";
    public const string OpenRouterKey = "openrouter_api_key";
    public const string OpenWebUiKey = "openwebui_api_key";
    /// <summary>Read-only GitHub token, only needed for updates while the repository is private.</summary>
    public const string GitHubToken = "github_token";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DeskBot.secrets.v1");

    // Password file layout: "DBSEC1" | iterations (int32 LE) | salt (16) | nonce (12) | tag (16) | ciphertext.
    private static readonly byte[] Magic = "DBSEC1"u8.ToArray();
    private const int Iterations = 600_000;
    private const int SaltSize = 16, NonceSize = 12, TagSize = 16, KeySize = 32;
    public const int MinPasswordLength = 8;

    private readonly string _path;
    private Dictionary<string, string> _values = new();
    private byte[]? _passwordFile;   // the encrypted file while locked
    private byte[]? _key;            // derived key while unlocked (password mode)
    private byte[]? _salt;
    private int _iterations = Iterations;

    /// <summary>Set when secrets.dat exists but belongs to another user or PC.</summary>
    public string? LoadWarning { get; private set; }

    /// <summary>The keys are protected with the user's own password (instead of the Windows account).</summary>
    public bool IsPasswordProtected { get; private set; }

    /// <summary>Password-protected and not unlocked yet: no key can be read or saved.</summary>
    public bool IsLocked => IsPasswordProtected && _key is null;

    public SecretStore(BotHome home)
    {
        _path = home.SecretsPath;
        Load();
    }

    private void Load()
    {
        if (!File.Exists(_path)) return;
        var bytes = File.ReadAllBytes(_path);
        if (bytes.AsSpan().StartsWith(Magic))
        {
            IsPasswordProtected = true;
            _passwordFile = bytes;
            return;
        }
        try
        {
            var plain = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser);
            _values = JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? new();
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            LoadWarning = "The saved API key was encrypted on another Windows account or computer and can't be read here. Enter it again on the Model tab.";
            _values = new();
        }
    }

    /// <summary>Unlocks password-protected keys. False when the password is wrong.</summary>
    public bool TryUnlock(string password)
    {
        if (!IsLocked || _passwordFile is null) return true;
        var file = _passwordFile.AsSpan();
        var header = Magic.Length;
        if (file.Length < header + 4 + SaltSize + NonceSize + TagSize) return false;
        var iterations = BinaryPrimitives.ReadInt32LittleEndian(file[header..]);
        if (iterations is < 100_000 or > 10_000_000) return false; // damaged or tampered file
        var salt = file.Slice(header + 4, SaltSize).ToArray();
        var nonce = file.Slice(header + 4 + SaltSize, NonceSize);
        var tag = file.Slice(header + 4 + SaltSize + NonceSize, TagSize);
        var cipher = file[(header + 4 + SaltSize + NonceSize + TagSize)..];

        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, KeySize);
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain);
            _values = JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? new();
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            CryptographicOperations.ZeroMemory(key);
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
        _key = key;
        _salt = salt;
        _iterations = iterations;
        _passwordFile = null;
        return true;
    }

    /// <summary>
    /// Protects the keys with a password from now on (null = back to the Windows account). The keys are re-encrypted
    /// right away. Only when unlocked.
    /// </summary>
    public void SetPassword(string? password)
    {
        if (IsLocked) throw new InvalidOperationException("Unlock the keys first.");
        if (password is not null && password.Length < MinPasswordLength)
            throw new ArgumentException($"Use a password of at least {MinPasswordLength} characters.");
        if (_key is not null) CryptographicOperations.ZeroMemory(_key);
        if (password is null)
        {
            IsPasswordProtected = false;
            _key = null;
            _salt = null;
        }
        else
        {
            IsPasswordProtected = true;
            _salt = RandomNumberGenerator.GetBytes(SaltSize);
            _iterations = Iterations;
            _key = Rfc2898DeriveBytes.Pbkdf2(password, _salt, _iterations, HashAlgorithmName.SHA256, KeySize);
        }
        Save();
    }

    /// <summary>
    /// True when this is the current password (checked before switching to Windows protection or changing it, so
    /// someone at an unlocked computer can't simply remove the protection). Always true without a password.
    /// </summary>
    public bool VerifyPassword(string password)
    {
        if (!IsPasswordProtected) return true;
        if (_key is null || _salt is null) return false;
        var key = Rfc2898DeriveBytes.Pbkdf2(password, _salt, _iterations, HashAlgorithmName.SHA256, KeySize);
        try { return CryptographicOperations.FixedTimeEquals(key, _key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Forgotten password: deletes all saved keys and goes back to Windows-account protection.</summary>
    public void Reset()
    {
        _values = new();
        _passwordFile = null;
        _key = null;
        _salt = null;
        IsPasswordProtected = false;
        if (File.Exists(_path)) File.Delete(_path);
    }

    public string? Get(string name) =>
        _values.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    public bool Has(string name) => Get(name) is not null;

    public void Set(string name, string? value)
    {
        if (IsLocked) throw new InvalidOperationException("The keys are locked with a password. Restart DeskBot and enter it.");
        if (string.IsNullOrWhiteSpace(value)) _values.Remove(name);
        else _values[name] = value.Trim();
        Save();
        LoadWarning = null;
    }

    private void Save()
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(_values);
        try
        {
            if (!IsPasswordProtected)
            {
                File.WriteAllBytes(_path, ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser));
                return;
            }

            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var tag = new byte[TagSize];
            var cipher = new byte[plain.Length];
            using (var aes = new AesGcm(_key!, TagSize)) aes.Encrypt(nonce, plain, cipher, tag);

            using var ms = new MemoryStream();
            ms.Write(Magic);
            Span<byte> iterations = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(iterations, _iterations);
            ms.Write(iterations);
            ms.Write(_salt);
            ms.Write(nonce);
            ms.Write(tag);
            ms.Write(cipher);
            // Write to a temporary file first, so a crash never leaves a half-written secrets.dat.
            var temp = _path + ".tmp";
            File.WriteAllBytes(temp, ms.ToArray());
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>The Anthropic key from secrets.dat, or else from the ANTHROPIC_API_KEY environment variable.</summary>
    public string? GetAnthropicKey() =>
        Get(AnthropicKey) ?? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
}
