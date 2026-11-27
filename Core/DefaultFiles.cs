namespace DeskBot.Core;

/// <summary>Contents of the files created in a new .bot folder.</summary>
internal static class DefaultFiles
{
    public const string Readme = """
        # DeskBot data folder

        Everything DeskBot knows and uses lives in this folder. Copy it together with
        DeskBot.exe to move your bot to another place.

        | Path | What it is |
        |---|---|
        | `config.json` | Settings (model, safety mode, limits). Edit in the app or here. |
        | `secrets.dat` | API keys, encrypted for your Windows account only. On another account or PC, enter the key again. |
        | `instructions/` | How the agent should behave. Every `.md` file here is given to the agent. |
        | `memory/` | Facts the agent should know (about you, your apps). The agent adds files here when it learns something. |
        | `skills/` | Step-by-step procedures that worked before. The agent can save new ones. |
        | `logs/` | One folder per run with the action log and screenshots. Old logs are removed automatically. |

        Files whose name starts with `_` (like this one) are NOT given to the agent.
        """;

    public const string SystemInstructions = """
        # How I want DeskBot to work

        Edit this file to change how the agent behaves. Write in any language.

        - Work carefully and verify each step with a screenshot.
        - Prefer keyboard shortcuts when they are reliable.
        - When you are unsure what I mean, ask me with ask_user instead of guessing.
        - Keep your final summary short: what you did and anything I need to check.
        """;

    public const string AboutMe = """
        # About me

        Facts that help the agent work for you. For example:

        - Preferred language for writing: English
        - My browser is: (fill in)
        - Work files are in: (fill in)
        """;

    public const string SkillsHelp = """
        # How skills work (not given to the agent)

        A skill is a short Markdown file with steps that worked for a specific task,
        for example `export-report-from-excel.md`. The agent saves skills itself when
        learning is enabled, and reads all of them before each task.

        You can write, correct or delete skills here. Keep each one short and specific.
        """;
}
