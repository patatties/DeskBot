using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeskBot.Agent.Mcp;
using DeskBot.Core;

namespace DeskBot.Agent;

/// <summary>
/// Turns observe mode's raw events into Markdown in .bot/observe:
/// <list type="bullet">
/// <item>journal/yyyy-MM-dd.md — every few minutes: what the user did, and above all how (programs, order, shortcuts).</item>
/// <item>profile.md and workflows/*.md — once a day (or on request): how the user works in general, and work they do
/// repeatedly, step by step. Workflows are drafts until the user approves them (a later version).</item>
/// </list>
/// The model gets no tools: it only reads the event lines and writes text. The raw events stay on this computer;
/// the event lines (window titles, button names) do go to the chosen AI provider to be summarized.
/// </summary>
internal sealed partial class ObserveSummarizer
{
    private const int MaxLinesPerCall = 1500;
    private const int MaxReviewContextChars = 60_000;

    private readonly BotHome _home;
    private readonly SecretStore _secrets;
    private readonly UsageTracker _usage;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private RunLog? _log;
    private DateTime _logDay;

    public ObserveSummarizer(BotHome home, SecretStore secrets, UsageTracker usage)
    {
        _home = home;
        _secrets = secrets;
        _usage = usage;
    }

    public string Dir => _home.ObserveDir;
    public string RawDir => Path.Combine(Dir, "raw");
    public string JournalDir => Path.Combine(Dir, "journal");
    public string WorkflowsDir => Path.Combine(Dir, "workflows");
    public string ProfilePath => Path.Combine(Dir, "profile.md");
    private string StatePath => Path.Combine(Dir, "state.json");

    /// <summary>Progress lines for the Observe page.</summary>
    public event Action<string>? Status;

    private sealed class State
    {
        public DateTime SummarizedUntil { get; set; }
        public string ReviewedDay { get; set; } = "";
    }

    /// <summary>
    /// Writes journal entries for everything recorded since the last summary (also from earlier days that were not
    /// summarized yet), then reviews any finished day whose profile/workflow review is still due.
    /// </summary>
    /// <param name="force">Also summarize a handful of events (otherwise it waits until there is enough).</param>
    public async Task<int> SummarizeAsync(BotConfig config, int rawDays, bool force, CancellationToken ct)
    {
        if (!await _oneAtATime.WaitAsync(0, ct)) return 0; // already busy
        try
        {
            var state = LoadState();
            var written = 0;
            var first = state.SummarizedUntil == default ? DateTime.Today : state.SummarizedUntil.Date;
            if (first < DateTime.Today.AddDays(-rawDays)) first = DateTime.Today.AddDays(-rawDays);

            for (var day = first; day <= DateTime.Today; day = day.AddDays(1))
            {
                var events = ActivityRecorder.ReadDay(RawDir, day).Where(e => e.Time > state.SummarizedUntil).ToList();
                var meaningful = events.Count(e => e.Kind is not ("note" or "idle" or "back" or "excluded"));
                if (meaningful == 0) continue;
                if (day == DateTime.Today && !force && meaningful < 15) continue; // too little yet; next time

                for (var i = 0; i < events.Count; i += MaxLinesPerCall)
                {
                    var chunk = events.Skip(i).Take(MaxLinesPerCall).ToList();
                    Status?.Invoke($"Summarizing {chunk.Count} events of {day:d MMM}…");
                    var entry = await AskAsync(config, JournalSystem, JournalPrompt(day, chunk), "observe-journal", ct);
                    AppendJournal(day, entry);
                    state.SummarizedUntil = chunk[^1].Time;
                    SaveState(state);
                    written++;
                }
            }

            // Review finished days (and keep going while the model is cheap and the days are few).
            foreach (var day in JournalDays().Where(d => d < DateTime.Today && string.CompareOrdinal(d.ToString("yyyy-MM-dd"), state.ReviewedDay) > 0))
            {
                await ReviewAsync(config, day, ct);
                state.ReviewedDay = day.ToString("yyyy-MM-dd");
                SaveState(state);
            }

            Status?.Invoke(written > 0 ? $"Journal updated at {DateTime.Now:HH:mm}." : $"Nothing new to summarize ({DateTime.Now:HH:mm}).");
            return written;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>Updates profile.md and the workflows from one day's journal (today when asked from the Observe page).</summary>
    public async Task ReviewAsync(BotConfig config, DateTime day, CancellationToken ct)
    {
        var journalFile = Path.Combine(JournalDir, $"{day:yyyy-MM-dd}.md");
        if (!File.Exists(journalFile)) { Status?.Invoke($"No journal for {day:d MMM} yet."); return; }
        Status?.Invoke($"Updating profile and workflows from {day:d MMM}…");

        var sb = new StringBuilder();
        sb.AppendLine($"# Journal of {day:dddd d MMMM yyyy}").AppendLine().AppendLine(Read(journalFile, 30_000)).AppendLine();
        sb.AppendLine("# Current profile.md").AppendLine().AppendLine(File.Exists(ProfilePath) ? Read(ProfilePath, 15_000) : "(empty: none yet)").AppendLine();
        sb.AppendLine("# Current workflows");
        var budget = MaxReviewContextChars - sb.Length;
        if (Directory.Exists(WorkflowsDir))
        {
            foreach (var file in Directory.GetFiles(WorkflowsDir, "*.md").OrderBy(f => f))
            {
                var text = Read(file, 6_000);
                if (text.Length + 200 > budget) { sb.AppendLine($"(more workflows not shown: {Path.GetFileName(file)} …)"); break; }
                sb.AppendLine().AppendLine($"## workflows/{Path.GetFileName(file)}").AppendLine(text);
                budget -= text.Length + 200;
            }
        }
        else sb.AppendLine("(none yet)");

        var answer = await AskAsync(config, ReviewSystem, sb.ToString(), "observe-review", ct);
        var changed = ApplyFiles(answer);
        Status?.Invoke(changed.Count == 0 ? "Profile and workflows: no changes." : $"Updated: {string.Join(", ", changed)}.");
    }

    // ------------------------------------------------------------------ prompts

    private const string JournalSystem = """
        You keep a work journal for one person, from events that their computer recorded while they worked: which window
        was in front, web addresses (without query strings), what they clicked (button, link, list item names), where they
        typed and how much (never what), and keyboard shortcuts. An assistant will later learn from this journal to do the
        same productive work in the same way, so the most important thing is HOW the person works, not only what.

        Write one block per coherent piece of work, in time order:

        ## HH:MM–HH:MM · <short name of the activity> (<main programs>)
        - Goal: what they were trying to get done, as far as the events show it.
        - How: the steps in order, with programs, menus, buttons and shortcuts actually used, and where they moved
          information from and to (e.g. "copied from the Excel sheet into the e-mail" when Ctrl+C / Ctrl+V show that).
        - Notable: habits, a preferred way of doing something, a detour or a step that went wrong, anything repeated.

        Rules:
        - Only what the events show. Mark guesses with "probably". Never invent content.
        - Leave out personal data you see in titles or names: e-mail addresses, phone numbers, names of private
          persons, amounts, health and other sensitive details. Describe them generically ("an e-mail from a client").
        - Skip idle time, DeskBot's own notes and excluded windows, but say briefly when there was a long break.
        - Keep it short: a busy hour should fit in a few blocks. No introduction, no closing remarks.
        - Write in the language the person mostly works in (judge from the window titles); if unclear, English.
        Answer with the Markdown blocks only.
        """;

    private static string JournalPrompt(DateTime day, List<ObserveEvent> events)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Events of {day:dddd d MMMM yyyy} ({events.Count}):").AppendLine();
        string? previous = null;
        var repeats = 0;
        foreach (var e in events)
        {
            var line = Redactor.MaskSecrets(e.Line);
            var key = line.Length > 10 ? line[10..] : line; // without the time: the same thing again
            if (key == previous) { repeats++; continue; }
            if (repeats > 0) sb.AppendLine($"          (same again ×{repeats})");
            repeats = 0;
            previous = key;
            sb.AppendLine(line);
        }
        if (repeats > 0) sb.AppendLine($"          (same again ×{repeats})");
        return sb.ToString();
    }

    private const string ReviewSystem = """
        You maintain a picture of how one person works on their computer, so that an assistant can later take over their
        productive work in the same way. You get one day's work journal, the current profile.md and the current workflows.

        Update two kinds of files:

        1. profile.md — how this person works in general. Sections: "Programs and tools" (what they use for what),
           "Working style" (order of work, checking habits, how they file and name things), "Shortcuts and techniques",
           "Recurring rhythm" (what happens at which time of day or week), "Open questions" (things to ask the person
           because the journal can't tell). Merge new findings into what is there; keep it under about 1500 words;
           remove things that turned out wrong.

        2. workflows/<name>.md — one file per piece of work the person does repeatedly in a recognisable way (seen at
           least twice, or once when it is clearly a routine like a weekly report). Use a short lowercase name with
           hyphens, e.g. workflows/weekly-sales-report.md. Format:

           # <Title>
           Status: draft (not yet approved by the user)
           Seen: <dates seen, newest first>
           When: <what triggers it, how often>
           Programs: <…>

           ## Steps
           1. <concrete step, with the program, menu / button names and shortcuts the person uses>
           …

           ## Variations and checks
           - <differences between times, what they check before finishing>

           Update an existing workflow when the journal shows it again (add the date, refine the steps).

        Rules: only what the journals show; mark guesses with "probably"; no personal data (e-mail addresses, names of
        private persons, amounts, sensitive details): describe generically. Write in the language of the journal.

        Answer ONLY with the files that change, each as its full new content, in exactly this format:

        === FILE: profile.md
        <full content>
        === FILE: workflows/<name>.md
        <full content>
        === END

        When nothing changes, answer only: === END
        """;

    // ------------------------------------------------------------------ files

    private void AppendJournal(DateTime day, string entry)
    {
        entry = entry.Trim();
        if (entry.Length == 0) return;
        Directory.CreateDirectory(JournalDir);
        var file = Path.Combine(JournalDir, $"{day:yyyy-MM-dd}.md");
        var header = File.Exists(file) ? "" : $"# Journal {day:yyyy-MM-dd} ({day:dddd})\n\n";
        File.AppendAllText(file, header + entry + "\n\n", new UTF8Encoding(false));
    }

    [GeneratedRegex(@"^===\s*FILE:\s*(\S+)\s*$", RegexOptions.Multiline)]
    private static partial Regex FileHeader();

    [GeneratedRegex(@"^workflows/[a-z0-9][a-z0-9-]{0,60}\.md$")]
    private static partial Regex WorkflowName();

    /// <summary>Writes the files from a review answer. Only profile.md and workflows/*.md with a safe name are accepted.</summary>
    private List<string> ApplyFiles(string answer)
    {
        var changed = new List<string>();
        var end = answer.LastIndexOf("=== END", StringComparison.Ordinal);
        if (end >= 0) answer = answer[..end];
        var matches = FileHeader().Matches(answer);
        for (var i = 0; i < matches.Count; i++)
        {
            var name = matches[i].Groups[1].Value.Replace('\\', '/').ToLowerInvariant();
            if (name != "profile.md" && !WorkflowName().IsMatch(name)) continue;
            var start = matches[i].Index + matches[i].Length;
            var stop = i + 1 < matches.Count ? matches[i + 1].Index : answer.Length;
            var content = answer[start..stop].Trim();
            if (content.Length < 20) continue;
            var path = Path.Combine(Dir, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content + "\n", new UTF8Encoding(false));
            changed.Add(name);
        }
        return changed;
    }

    private IEnumerable<DateTime> JournalDays()
    {
        if (!Directory.Exists(JournalDir)) yield break;
        foreach (var file in Directory.GetFiles(JournalDir, "*.md").OrderBy(f => f))
            if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd", null,
                    System.Globalization.DateTimeStyles.None, out var day))
                yield return day;
    }

    private static string Read(string path, int max)
    {
        var text = File.ReadAllText(path);
        return text.Length <= max ? text : text[..max] + "\n…(cut)";
    }

    private State LoadState()
    {
        try { return File.Exists(StatePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath)) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    private void SaveState(State state)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(StatePath, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    // ------------------------------------------------------------------ model

    /// <summary>The provider and model for summaries: the Observe page's choice, or the main ones.</summary>
    public static (string Provider, string? Model) ModelFor(BotConfig config) =>
        config.ObserveProvider.Length == 0
            ? (config.Provider, null)
            : (config.ObserveProvider, config.ObserveModel.Length == 0 ? null : config.ObserveModel);

    private async Task<string> AskAsync(BotConfig config, string system, string prompt, string usageTag, CancellationToken ct)
    {
        var (provider, model) = ModelFor(config);
        var log = Log();
        log.Write($"{usageTag}: {Providers.Label(provider)}, model: {model ?? (Providers.IsSubscription(provider) ? "default" : SessionFactory.SavedModel(config, provider))}, {prompt.Length} characters");

        if (Providers.IsSubscription(provider))
        {
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var dispatcher = new ToolDispatcher(config, new ChatAssistant.NullHost(), log, new ComputerExecutor(config), new BotTools(_home),
                describeScreenshots: false, new PauseGate(), new Guidance()) { AllowedTools = new HashSet<string>() };
            await using var pipe = new ToolPipeServer([], dispatcher, runCts.Token, runCts.Cancel);
            pipe.Start();
            var message = prompt + "\n\nAnswer directly; you have no tools and need none.";
            return provider == Providers.Codex
                ? await CodexRunner.RunAsync(_home, config, system, message, pipe, log, _ => { }, runCts.Token, workName: "codex-observe")
                : await ClaudeCodeRunner.RunAsync(_home, config, system, message, pipe, log, _ => { }, runCts.Token, workName: "claude-code-observe");
        }

        if (Providers.IsPayPerUse(provider) && _usage.LimitReached(config, 0) is { } limit)
            throw new InvalidOperationException($"Not summarized: {limit} (Settings page).");

        var session = SessionFactory.Create(config, _secrets, provider, model, system, [], computer: false);
        session.AddUserText(prompt);
        var text = new StringBuilder();
        for (var round = 0; round < 3; round++)
        {
            var turn = await session.SendAsync(ct);
            var estimated = turn.ReportedCostUsd is null;
            var cost = turn.ReportedCostUsd ?? AnthropicPricing.Estimate(turn.ServedBy, turn.InputTokens, turn.OutputTokens,
                                                                         turn.CacheReadTokens, turn.CacheWriteTokens);
            _usage.Record(new UsageRecord(DateTime.Now, provider, turn.ServedBy, turn.InputTokens, turn.OutputTokens,
                turn.CacheReadTokens, turn.CacheWriteTokens, cost, estimated, usageTag));
            text.Append(turn.Text);
            if (turn.StopReason != "pause_turn") break;
        }
        log.Write($"{usageTag}: answer of {text.Length} characters");
        return text.ToString();
    }

    private RunLog Log()
    {
        if (_log is null || _logDay != DateTime.Today)
        {
            _log = new RunLog(_home, "observe", saveScreenshots: false);
            _logDay = DateTime.Today;
        }
        return _log;
    }
}
