using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskBot.Core;

public enum SafetyMode
{
    /// <summary>Every mouse or keyboard action needs a click on "Allow".</summary>
    ConfirmEach,
    /// <summary>Mouse actions run freely; typing and key presses need approval.</summary>
    ConfirmKeyboard,
    /// <summary>No approval per action. The agent still asks before irreversible steps.</summary>
    Autonomous,
}

/// <summary>Settings stored in .bot/config.json.</summary>
public sealed class BotConfig
{
    /// <summary>anthropic | openrouter | ollama | openwebui | codex | claude-code</summary>
    public string Provider { get; set; } = "anthropic";

    /// <summary>Model for the Anthropic API.</summary>
    public string Model { get; set; } = "claude-opus-5-5";
    /// <summary>Effort for the Anthropic API: low | medium | high | xhigh | max</summary>
    public string Effort { get; set; } = "medium";

    /// <summary>OpenRouter model id, e.g. as listed by "Choose model…" on the AI model page.</summary>
    public string OpenRouterModel { get; set; } = "";

    /// <summary>Address of the Ollama server (runs models on this or another computer).</summary>
    public string OllamaUrl { get; set; } = DefaultOllamaUrl;
    /// <summary>Ollama model name, e.g. "qwen2.5vl:7b". Needs vision and tool support.</summary>
    public string OllamaModel { get; set; } = "";

    /// <summary>Address of the Open WebUI server; its API key is kept in secrets.dat.</summary>
    public string OpenWebUiUrl { get; set; } = DefaultOpenWebUiUrl;
    /// <summary>Model id as listed by Open WebUI.</summary>
    public string OpenWebUiModel { get; set; } = "";

    /// <summary>
    /// Provider that takes over when the main one fails during a task (anthropic | openrouter | ollama | openwebui;
    /// empty = no fallback). It uses the key/address saved for it on the AI model page.
    /// </summary>
    public string FallbackProvider { get; set; } = "";
    /// <summary>Model for the fallback; empty = the model saved for that provider.</summary>
    public string FallbackModel { get; set; } = "";

    /// <summary>At every start, check GitHub for a newer release and install it first.</summary>
    public bool AutoUpdate { get; set; } = true;
    /// <summary>GitHub repository ("owner/name") whose releases hold new DeskBot versions.</summary>
    public string UpdateRepo { get; set; } = DefaultUpdateRepo;

    public const string DefaultUpdateRepo = "patatties/DeskBot";
    public const string DefaultOllamaUrl = "http://localhost:11434";
    public const string DefaultOpenWebUiUrl = "http://localhost:3000";

    /// <summary>Optional model for Codex; empty = Codex's own default.</summary>
    public string CodexModel { get; set; } = "";
    /// <summary>Optional full path to codex(.exe/.cmd); empty = find automatically.</summary>
    public string CodexPath { get; set; } = "";

    /// <summary>Optional model for Claude Code (e.g. "opus", "sonnet"); empty = its default.</summary>
    public string ClaudeCodeModel { get; set; } = "";
    /// <summary>Optional full path to claude(.exe); empty = find automatically.</summary>
    public string ClaudeCodePath { get; set; } = "";

    public SafetyMode SafetyMode { get; set; } = SafetyMode.ConfirmEach;
    /// <summary>The mode to go back to when "Run autonomously" on the Home page is switched off again.</summary>
    public SafetyMode SafetyModeBeforeAutonomous { get; set; } = SafetyMode.ConfirmEach;

    /// <summary>
    /// Start DeskBot as administrator (Windows asks for permission at every start), so it can also control programs that
    /// run as administrator. False = stay a normal user and plan around administrator windows.
    /// </summary>
    public bool RunAsAdmin { get; set; } = false;

    /// <summary>
    /// How much the agent looks around before acting: quick (act on what is visible), normal (get an overview before
    /// choosing between options) or thorough (read everything, compare the candidates, think harder).
    /// </summary>
    public string Thoroughness { get; set; } = "thorough";
    /// <summary>
    /// Steps (actions) the agent may take before DeskBot asks the user whether to continue with
    /// the same number again. Asked every time the count is reached. 0 = never ask (no step limit).
    /// </summary>
    public int MaxSteps { get; set; } = 100;
    /// <summary>Screenshots are scaled down so their longest side is at most this many pixels.</summary>
    public int ScreenshotMaxLongEdge { get; set; } = 1280;
    /// <summary>Pause after each mouse/keyboard action so the screen can update.</summary>
    public int ActionDelayMs { get; set; } = 500;
    /// <summary>Move a click that lands just beside a button, link, checkbox or field onto that element.</summary>
    public bool SnapClicks { get; set; } = true;
    /// <summary>After hovering and after clicks in games/canvases, send the model a close-up of its pointer with a coordinate grid.</summary>
    public bool PointerCloseups { get; set; } = true;
    /// <summary>Number the clickable elements on screenshots, so the agent clicks by number instead of estimating coordinates.</summary>
    public bool ElementMarks { get; set; } = true;
    /// <summary>Before a coordinate click, check that what is under the point matches what the agent says it wants to click.</summary>
    public bool VerifyClickTargets { get; set; } = true;
    /// <summary>Measure each non-Claude model's systematic aiming error once and correct it.</summary>
    public bool CalibrateModels { get; set; } = true;

    /// <summary>Local REST API (127.0.0.1 only, token required). Off by default.</summary>
    public bool RestApiEnabled { get; set; } = false;
    /// <summary>Local MCP server (127.0.0.1 only, token required). Off by default.</summary>
    public bool McpEnabled { get; set; } = false;
    /// <summary>Port shared by the REST API (/api) and the MCP server (/mcp).</summary>
    public int ApiPort { get; set; } = 8765;
    /// <summary>Old single switch (v0.5.0), read once and moved to the two switches above.</summary>
    [JsonPropertyName("apiEnabled")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LegacyApiEnabled { get; set; }

    /// <summary>
    /// The "Free tiers &amp; other APIs" provider: any OpenAI-compatible Chat Completions service.
    /// Preset: gemini | groq | mistral | github | other. The API key is kept per preset in secrets.dat.
    /// </summary>
    public string CompatPreset { get; set; } = "gemini";
    public string CompatUrl { get; set; } = "";
    public string CompatModel { get; set; } = "";

    /// <summary>Version of the first-start warning the user accepted (0 = not yet). Shown again when it changes.</summary>
    public int AcceptedDisclaimer { get; set; } = 0;

    /// <summary>Process names (without .exe) the agent may never send input to.</summary>
    public List<string> BlockedProcesses { get; set; } =
    [
        "DeskBot", "Taskmgr", "regedit", "mmc", "cmd", "powershell", "pwsh", "WindowsTerminal",
        "KeePass", "KeePassXC", "1Password", "Bitwarden",
    ];

    /// <summary>
    /// Share the computer with the user: put the user's pointer back after each click, pause while the
    /// user uses mouse or keyboard, and show the agent's own pointer.
    /// </summary>
    public bool ShareWithUser { get; set; } = true;
    /// <summary>Seconds without user input before the agent continues.</summary>
    public int UserIdleSeconds { get; set; } = 2;

    /// <summary>Let the agent use every screen (it switches between them); false = main screen only.</summary>
    public bool UseAllScreens { get; set; } = true;

    /// <summary>Show the robot avatar with a speech bubble (bottom-right) while a task runs.</summary>
    public bool ShowAvatar { get; set; } = true;

    /// <summary>Web pages must be opened in a private / incognito browser window.</summary>
    public bool BrowserPrivateMode { get; set; } = false;
    /// <summary>The agent may handle cookie banners itself (otherwise it asks the user).</summary>
    public bool HandleCookieBanners { get; set; } = true;
    /// <summary>"reject" = only necessary cookies, "accept" = accept all.</summary>
    public string CookieChoice { get; set; } = "reject";

    public bool AllowLearning { get; set; } = true;
    public bool MinimizeWhileRunning { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool StartMinimized { get; set; } = false;
    public bool SaveScreenshots { get; set; } = true;
    public int LogRetentionDays { get; set; } = 14;
    /// <summary>Spending limits in USD for API keys (0 = no limit). Subscriptions are not counted.</summary>
    public decimal TaskBudgetUsd { get; set; } = 2m;
    public decimal DailyBudgetUsd { get; set; } = 10m;
    public decimal MonthlyBudgetUsd { get; set; } = 50m;

    /// <summary>Privacy mode: never save screenshots, and delete logs after 1 day.</summary>
    public bool PrivacyMode { get; set; } = false;

    [JsonIgnore] public bool EffectiveSaveScreenshots => SaveScreenshots && !PrivacyMode;
    [JsonIgnore] public int EffectiveRetentionDays => PrivacyMode ? 1 : LogRetentionDays;
    /// <summary>Days observe mode keeps its raw events: 1 in privacy mode.</summary>
    [JsonIgnore] public int EffectiveObserveRawDays => PrivacyMode ? 1 : ObserveRawDays;
    /// <summary>Global emergency stop, e.g. "Ctrl+Alt+Escape" or "Ctrl+Shift+F12".</summary>
    public string StopHotkey { get; set; } = "Ctrl+Alt+Escape";
    /// <summary>Observe mode: start watching what the user does as soon as DeskBot starts.</summary>
    public bool ObserveAutoStart { get; set; } = false;
    /// <summary>Global hotkey that switches observe mode on and off.</summary>
    public string ObserveHotkey { get; set; } = "Ctrl+Alt+O";
    /// <summary>Days the raw observe events (.bot/observe/raw) are kept; the journal, workflows and profile stay.</summary>
    public int ObserveRawDays { get; set; } = 7;
    /// <summary>Minutes between journal summaries while observing.</summary>
    public int ObserveSummaryMinutes { get; set; } = 15;
    /// <summary>Provider for the observe summaries; empty = the main provider (AI model page).</summary>
    public string ObserveProvider { get; set; } = "";
    /// <summary>Model for the observe summaries; empty = the model saved for that provider.</summary>
    public string ObserveModel { get; set; } = "";
    /// <summary>Programs (process names) observe mode never records.</summary>
    public List<string> ObserveExcludedProcesses { get; set; } =
    [
        "KeePass", "KeePassXC", "1Password", "Bitwarden", "LastPass", "Dashlane", "Proton Pass", "CredentialUIBroker", "LogonUI",
    ];
    /// <summary>Windows whose title contains one of these words are never recorded (banking, health…).</summary>
    public List<string> ObserveExcludedTitleWords { get; set; } =
    [
        "bankieren", "internetbankieren", "online banking", "mijn ing", "rabobank", "abn amro", "bunq", "triodos", "knab",
        "digid", "mijngezondheid", "patiëntenportaal", "wachtwoord", "password",
    ];

    /// <summary>Upper limit on the size of all instructions/memory/skills given to the agent.</summary>
    public int MaxKnowledgeChars { get; set; } = 200_000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        // Keep the file readable for hand-editing (e.g. "Ctrl+Alt+Escape" instead of "Ctrl+Alt...").
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Loads config.json. A broken file is kept as config.broken-*.json and defaults are used.</summary>
    public static BotConfig Load(BotHome home, out string? warning)
    {
        warning = null;
        if (!File.Exists(home.ConfigPath))
        {
            var fresh = new BotConfig();
            fresh.Save(home);
            return fresh;
        }
        try
        {
            var cfg = JsonSerializer.Deserialize<BotConfig>(File.ReadAllText(home.ConfigPath), JsonOptions)
                      ?? new BotConfig();
            cfg.Normalize();
            return cfg;
        }
        catch (JsonException ex)
        {
            var backup = Path.Combine(home.Root, $"config.broken-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Copy(home.ConfigPath, backup, overwrite: true);
            warning = $"config.json could not be read ({ex.Message}). It was saved as {Path.GetFileName(backup)} and default settings are used.";
            var fresh = new BotConfig();
            fresh.Save(home);
            return fresh;
        }
    }

    public void Save(BotHome home)
    {
        Normalize();
        File.WriteAllText(home.ConfigPath, JsonSerializer.Serialize(this, JsonOptions), new UTF8Encoding(false));
    }

    private void Normalize()
    {
        MaxSteps = MaxSteps <= 0 ? 0 : Math.Clamp(MaxSteps, 5, 100_000); // 0 = no limit
        ScreenshotMaxLongEdge = Math.Clamp(ScreenshotMaxLongEdge, 640, 2560);
        ActionDelayMs = Math.Clamp(ActionDelayMs, 0, 10_000);
        LogRetentionDays = Math.Clamp(LogRetentionDays, 0, 3650);
        MaxKnowledgeChars = Math.Clamp(MaxKnowledgeChars, 10_000, 2_000_000);
        BlockedProcesses ??= [];
        UserIdleSeconds = Math.Clamp(UserIdleSeconds, 1, 60);
        if (CookieChoice is not ("reject" or "accept")) CookieChoice = "reject";
        TaskBudgetUsd = Math.Max(0, TaskBudgetUsd);
        DailyBudgetUsd = Math.Max(0, DailyBudgetUsd);
        MonthlyBudgetUsd = Math.Max(0, MonthlyBudgetUsd);
        if (string.IsNullOrWhiteSpace(Provider)) Provider = "anthropic";
        OpenRouterModel ??= "";
        OllamaModel ??= "";
        if (Thoroughness is not ("quick" or "normal" or "thorough")) Thoroughness = "thorough";
        FallbackProvider = (FallbackProvider ?? "").Trim();
        FallbackModel = (FallbackModel ?? "").Trim();
        if (ApiPort is < 1024 or > 65535) ApiPort = 8765;
        if (LegacyApiEnabled)
        {
            RestApiEnabled = McpEnabled = true; // it was on before the split: keep both on
            LegacyApiEnabled = false;
        }
        CompatPreset = string.IsNullOrWhiteSpace(CompatPreset) ? "gemini" : CompatPreset.Trim().ToLowerInvariant();
        CompatUrl = (CompatUrl ?? "").Trim().TrimEnd('/');
        CompatModel = (CompatModel ?? "").Trim();
        UpdateRepo = string.IsNullOrWhiteSpace(UpdateRepo) ? DefaultUpdateRepo : UpdateRepo.Trim().Trim('/');
        OpenWebUiModel ??= "";
        OllamaUrl = CleanUrl(OllamaUrl, DefaultOllamaUrl);
        OpenWebUiUrl = CleanUrl(OpenWebUiUrl, DefaultOpenWebUiUrl);
        CodexModel ??= "";
        CodexPath ??= "";
        ClaudeCodeModel ??= "";
        ClaudeCodePath ??= "";
        if (string.IsNullOrWhiteSpace(Model)) Model = "claude-opus-5-5";
        if (string.IsNullOrWhiteSpace(Effort)) Effort = "medium";
        if (string.IsNullOrWhiteSpace(StopHotkey)) StopHotkey = "Ctrl+Alt+Escape";
        ObserveHotkey = (ObserveHotkey ?? "").Trim();
        ObserveRawDays = Math.Clamp(ObserveRawDays, 1, 365);
        ObserveSummaryMinutes = Math.Clamp(ObserveSummaryMinutes, 5, 240);
        ObserveProvider = (ObserveProvider ?? "").Trim();
        ObserveModel = (ObserveModel ?? "").Trim();
        ObserveExcludedProcesses ??= [];
        ObserveExcludedTitleWords ??= [];
    }

    /// <summary>Trims spaces and a trailing slash; adds http:// when no scheme was typed.</summary>
    public static string CleanUrl(string? url, string fallback)
    {
        var u = (url ?? "").Trim().TrimEnd('/');
        if (u.Length == 0) return fallback;
        return u.Contains("://", StringComparison.Ordinal) ? u : "http://" + u;
    }
}
