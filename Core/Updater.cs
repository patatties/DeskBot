using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace DeskBot.Core;

/// <summary>A newer release found on GitHub.</summary>
public sealed record UpdateInfo(Version Version, string Tag, string AssetName, string AssetApiUrl, string ChecksumsApiUrl, string Notes);

/// <summary>
/// Updates DeskBot from the GitHub releases of <see cref="BotConfig.UpdateRepo"/>.
/// A release holds DeskBot-win-x64.exe, DeskBot-win-arm64.exe and SHA256SUMS.txt (made by release.ps1).
/// An update is only installed when its SHA-256 matches SHA256SUMS.txt. The running exe is renamed to
/// DeskBot.exe.old (Windows allows renaming a running exe), the new one takes its place, and DeskBot restarts.
/// The .bot folder next to the exe is never touched.
/// </summary>
internal static class Updater
{
    public const string UpdatedArgument = "--updated";
    /// <summary>Followed by the one-time token for the unlocked key (see SecretStore.CreateUpdateHandoff).</summary>
    public const string UnlockTokenArgument = "--unlock-token";
    private const string ChecksumsName = "SHA256SUMS.txt";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DeskBot-Updater", CurrentVersion.ToString()));
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return http;
    }

    /// <summary>The version of this DeskBot.exe (from &lt;Version&gt; in DeskBot.csproj).</summary>
    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    /// <summary>The release asset that matches this exe: the ARM build updates to ARM, the x64 build to x64.</summary>
    private static string AssetName =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "DeskBot-win-arm64.exe" : "DeskBot-win-x64.exe";

    /// <summary>Path of the running DeskBot.exe, or null when running from a development build.</summary>
    private static string? ExePath
    {
        get
        {
#if DEBUG
            return null; // never replace a development build
#else
            var path = Environment.ProcessPath;
            return path is not null && Path.GetFileName(path).Equals("DeskBot.exe", StringComparison.OrdinalIgnoreCase) ? path : null;
#endif
        }
    }

    /// <summary>Removes DeskBot.exe.old / .new left by the previous update.</summary>
    public static void CleanUpOldFiles()
    {
        if (ExePath is not { } exe) return;
        foreach (var leftover in new[] { exe + ".old", exe + ".new" })
        {
            try { if (File.Exists(leftover)) File.Delete(leftover); } catch { /* still in use: next start */ }
        }
    }

    /// <summary>The newest release when it is newer than this exe; null when up to date.</summary>
    /// <exception cref="InvalidOperationException">With a readable reason when the check failed.</exception>
    public static async Task<UpdateInfo?> CheckAsync(string repo, string? token, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        HttpResponseMessage response;
        try { response = await Http.SendAsync(request, ct); }
        catch (HttpRequestException ex) { throw new InvalidOperationException($"GitHub is not reachable ({ex.Message})."); }

        using (response)
        {
            if ((int)response.StatusCode == 404)
                throw new InvalidOperationException(token is null
                    ? $"No release found for {repo}. While the repository is private, enter a GitHub token in Settings."
                    : $"No release found for {repo}, or the token has no access to it.");
            if ((int)response.StatusCode is 401 or 403)
                throw new InvalidOperationException($"GitHub refused access ({(int)response.StatusCode}). Check the GitHub token in Settings.");
            response.EnsureSuccessStatusCode();

            var release = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            var tag = release?["tag_name"]?.GetValue<string>() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;
            version = new Version(version.Major, version.Minor, Math.Max(0, version.Build));
            if (version <= CurrentVersion) return null;

            string? Asset(string name) => release?["assets"]?.AsArray()
                .FirstOrDefault(a => a?["name"]?.GetValue<string>() == name)?["url"]?.GetValue<string>();
            var asset = Asset(AssetName);
            var sums = Asset(ChecksumsName);
            if (asset is null || sums is null)
                throw new InvalidOperationException($"Release {tag} is missing {(asset is null ? AssetName : ChecksumsName)}.");
            return new UpdateInfo(version, tag, AssetName, asset, sums, release?["body"]?.GetValue<string>() ?? "");
        }
    }

    /// <summary>
    /// Downloads and checks the update, puts it in place of the running exe and starts it.
    /// Returns true when the new version was started (the caller then shuts down).
    /// </summary>
    /// <param name="restartArgs">Extra arguments for the new version (e.g. --tray when started hidden).</param>
    public static async Task<bool> InstallAsync(UpdateInfo update, string? token, IProgress<string> progress,
        IEnumerable<string> restartArgs, CancellationToken ct)
    {
        if (ExePath is not { } exe) throw new InvalidOperationException("This is a development build; it is not updated.");
        var newPath = exe + ".new";
        var oldPath = exe + ".old";

        progress.Report($"Downloading DeskBot {update.Tag}…");
        var expected = ExpectedHash(await DownloadStringAsync(update.ChecksumsApiUrl, token, ct), update.AssetName)
                       ?? throw new InvalidOperationException($"{ChecksumsName} has no line for {update.AssetName}.");
        await DownloadFileAsync(update.AssetApiUrl, token, newPath, progress, ct);

        progress.Report("Checking the download…");
        string actual;
        await using (var file = File.OpenRead(newPath))
            actual = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(newPath);
            throw new InvalidOperationException("The download does not match the published checksum; it was not installed.");
        }

        progress.Report("Installing…");
        if (File.Exists(oldPath)) File.Delete(oldPath);
        File.Move(exe, oldPath);
        try
        {
            File.Move(newPath, exe);
        }
        catch
        {
            File.Move(oldPath, exe); // put the working version back
            throw;
        }

        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { UpdatedArgument } };
        foreach (var a in restartArgs) psi.ArgumentList.Add(a);
        Process.Start(psi);
        return true;
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, string? token)
    {
        var request = new HttpRequestMessage(method, url);
        // Sent to api.github.com only; HttpClient drops it when GitHub redirects the download elsewhere.
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async Task<string> DownloadStringAsync(string assetApiUrl, string? token, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, assetApiUrl, token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        using var response = await Http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }

    private static async Task DownloadFileAsync(string assetApiUrl, string? token, string target, IProgress<string> progress, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, assetApiUrl, token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;

        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(target);
        var buffer = new byte[81920];
        long done = 0;
        var lastPercent = -1;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            if (total is > 0)
            {
                var percent = (int)(done * 100 / total.Value);
                if (percent != lastPercent) { lastPercent = percent; progress.Report($"Downloading… {percent}%"); }
            }
        }
    }

    /// <summary>The hash for one file from a "hash  filename" checksum list.</summary>
    private static string? ExpectedHash(string sums, string fileName)
    {
        foreach (var line in sums.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*') == fileName && parts[0].Length == 64) return parts[0];
        }
        return null;
    }
}
