using System.Diagnostics;
using System.IO;
using System.Text;

namespace DeskBot.Agent;

/// <summary>Finding, checking and starting the official Codex and Claude Code command-line programs.</summary>
internal static class CliTools
{
    public const string Codex = "codex";
    public const string ClaudeCode = "claude";

    /// <summary>Finds the program: the configured path, else PATH (also the PATH saved for the user/machine), else the default install places.</summary>
    public static string? Locate(string program, string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath)) return configuredPath;

        var dirs = new List<string>();
        foreach (var scope in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            dirs.AddRange((Environment.GetEnvironmentVariable("PATH", scope) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        dirs.Add(Path.Combine(home, ".local", "bin"));   // Claude Code native installer
        dirs.Add(Path.Combine(appData, "npm"));          // npm global installs

        foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var ext in new[] { ".exe", ".cmd" })
            {
                try
                {
                    var candidate = Path.Combine(Environment.ExpandEnvironmentVariables(dir), program + ext);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { /* malformed PATH entry */ }
            }
        }
        return null;
    }

    /// <summary>Process start info that works for both .exe and .cmd (npm) programs, without a console window.</summary>
    public static ProcessStartInfo StartInfo(string program, IEnumerable<string> args, string workingDir)
    {
        ProcessStartInfo psi;
        if (program.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || program.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            // cmd.exe needs the whole command line in one quoted string; arguments must not contain quotes.
            var line = new StringBuilder().Append('"').Append(program).Append('"');
            foreach (var a in args)
            {
                if (a.Contains('"')) throw new ArgumentException("Argument contains a double quote: " + a);
                line.Append(" \"").Append(a).Append('"');
            }
            psi = new ProcessStartInfo("cmd.exe") { Arguments = $"/d /s /c \"{line}\"" };
        }
        else
        {
            psi = new ProcessStartInfo(program);
            foreach (var a in args) psi.ArgumentList.Add(a);
        }
        psi.WorkingDirectory = workingDir;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = new UTF8Encoding(false);
        psi.StandardErrorEncoding = new UTF8Encoding(false);
        psi.StandardInputEncoding = new UTF8Encoding(false);

        // Use the latest PATH, so programs installed after DeskBot started are found by the CLI too.
        psi.Environment["PATH"] = string.Join(';', new[]
        {
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
        }.Where(p => !string.IsNullOrEmpty(p)));
        return psi;
    }

    /// <summary>Runs a process, feeds stdin, reports each stdout line, and kills it (with children) when cancelled.</summary>
    public static async Task<(int ExitCode, string StdErrTail)> RunAsync(ProcessStartInfo psi, string? stdin, Action<string> onLine, CancellationToken ct)
    {
        using var process = new Process { StartInfo = psi };
        var errTail = new Queue<string>();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (errTail)
            {
                errTail.Enqueue(e.Data);
                while (errTail.Count > 15) errTail.Dequeue();
            }
        };

        process.Start();
        process.BeginErrorReadLine();
        if (stdin is not null) await process.StandardInput.WriteAsync(stdin);
        process.StandardInput.Close();

        await using var kill = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        string? line;
        while ((line = await process.StandardOutput.ReadLineAsync(CancellationToken.None)) is not null)
        {
            if (line.Length > 0) onLine(line);
        }
        await process.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();

        lock (errTail) return (process.ExitCode, string.Join(Environment.NewLine, errTail));
    }

    /// <summary>Runs a short command and returns exit code and output (for status checks).</summary>
    public static async Task<(int ExitCode, string Output)> QuickAsync(string program, string[] args, CancellationToken ct)
    {
        var psi = StartInfo(program, args, Path.GetTempPath());
        var output = new StringBuilder();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var (code, err) = await RunAsync(psi, null, l => output.AppendLine(l), timeout.Token);
        if (output.Length == 0) output.Append(err);
        return (code, output.ToString().Trim());
    }

    /// <summary>A short status text for the AI model page.</summary>
    public static async Task<string> CheckAsync(string program, string? configuredPath, CancellationToken ct)
    {
        var path = Locate(program, configuredPath);
        if (path is null)
            return program == Codex
                ? "Codex is not installed. Click 'Install…'."
                : "Claude Code is not installed. Click 'Install…'.";

        var (_, version) = await QuickAsync(path, ["--version"], ct);
        if (program == Codex)
        {
            var (code, status) = await QuickAsync(path, ["login", "status"], ct);
            return code == 0
                ? $"Codex found ({version}). {status}"
                : $"Codex found ({version}), but you are not signed in. Click 'Sign in'.";
        }
        return $"Claude Code found ({version}). If it is not signed in yet, click 'Sign in'.";
    }

    /// <summary>Opens a visible console window where the user signs in themselves (Anthropic's / OpenAI's own login flow).</summary>
    public static void OpenSignIn(string program, string? configuredPath)
    {
        var path = Locate(program, configuredPath)
                   ?? throw new InvalidOperationException("Install it first with 'Install…'.");
        var command = program == Codex ? $"\"{path}\" login" : $"\"{path}\" auth login";
        OpenConsole(command);
    }

    /// <summary>Opens a visible console that runs the official installer, so the user sees what happens.</summary>
    public static void OpenInstaller(string program)
    {
        if (program == ClaudeCode)
        {
            Process.Start(new ProcessStartInfo("powershell.exe",
                "-NoExit -NoProfile -Command \"Write-Host 'Installing Claude Code (official installer from claude.ai)...'; irm https://claude.ai/install.ps1 | iex\"")
            { UseShellExecute = true });
            return;
        }
        // Codex is installed with npm, which comes with Node.js.
        var npm = Locate("npm", null);
        OpenConsole(npm is null
            ? "echo Codex needs Node.js. Install it with:  winget install OpenJS.NodeJS.LTS  and then click Install again. & winget install OpenJS.NodeJS.LTS"
            : $"echo Installing Codex (official package @openai/codex)... & \"{npm}\" install -g @openai/codex");
    }

    private static void OpenConsole(string command) =>
        Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"{command}\"") { UseShellExecute = true });
}
