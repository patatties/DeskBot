# DeskBot

![An original illustration of a little cursor-shaped helper working at a desktop; not a screenshot of DeskBot](Assets/deskbot-banner.webp)

**An extra pair of hands for your PC.** Give an AI agent a task, watch it use your Windows desktop, and step in whenever you want. It sees the screen, moves the mouse and types, under your own user account.

I started DeskBot because I kept running into locked-down devices where installing Claude Code or Codex was not allowed. Very frustrating when you have work that an AI could help with, but cannot put its usual tools on the machine. DeskBot is my experiment with a different approach: let an approved AI model work through the desktop, using the same interface I do. **This is not a way around your organisation's rules.** Only use it where running DeskBot itself and connecting the chosen AI provider have been approved by the relevant IT, security and AI teams. If the device or policy does not allow it, do not use it.

> **Experimental software.** DeskBot can make mistakes with your real mouse and keyboard, including mistakes you cannot undo. Screenshots may be sent to the AI provider you choose. Keep watching it, close anything sensitive and do not give it tasks where a wrong action could cause harm. No warranty; use it at your own risk. See the [full safety notes](docs/technical-reference.md#safety).

## What you get

**An agent you can actually watch.** Describe a task in plain language. DeskBot looks at the screen, works out the next step and uses the mouse and keyboard. Its little on-screen avatar tells you what it is doing; its pointer shows where it is about to click. Watching it figure out a stubborn button is half the fun. Watching it miss one is a good reminder to stay nearby.

**You're still in charge.** By default it asks before each action. Allow it, deny it, pause it, give it a new direction or stop it with **Ctrl+Alt+Escape**. It has a blocked-programs list and does not run as administrator by default. These are safeguards, not a promise that it cannot do something foolish.

**Use the model that fits the job.** It works with cloud APIs such as Anthropic and OpenRouter, local models through Ollama, Open WebUI and other compatible services. If your environment permits them, it can also work with installed Codex or Claude Code. Those integrations still require their own installation and approval; DeskBot does not make a prohibited install acceptable. A local model can keep screenshots on your network, though local models may be less precise with the mouse. The [detailed reference](docs/technical-reference.md#ai-providers) has the setup and trade-offs.

**It learns the way you like to work.** You can edit its instructions, memory and reusable skills in the `.bot` folder beside the program. There is also a separate chat for talking through what it knows without giving it control of your screen.

## Getting started

Use this only on a device and with an AI provider your organisation permits.

1. Download the Windows build for your machine from [Releases](https://github.com/patatties/DeskBot/releases). DeskBot runs on Windows 10/11; x64 and ARM64 builds are available.
2. Rename the downloaded `DeskBot-win-x64.exe` or `DeskBot-win-arm64.exe` to `DeskBot.exe`, put it in a folder you own and start it. It creates a `.bot` folder next to itself. It does not need an installer or administrator rights for normal use.
3. On the **AI model** page, choose a provider, save its settings and test the connection. For cloud models, check what data your organisation allows you to send.
4. On **Home**, start with something harmless: "Open Notepad and write a shopping list with milk, bread and eggs." Watch the actions, approve them one by one, and use **Pause** or **Ctrl+Alt+Escape** if needed.

Need a different build? See [building from source](docs/technical-reference.md#building-only-needed-to-make-a-new-deskbotexe).

## Before you let it loose

DeskBot works in your user session, so it can touch things that you can touch. The default approval prompt helps you catch bad clicks, but it does not make a wrong click reversible. Do not leave it unattended with important work. Cloud providers receive screenshots; local models keep that traffic local but bring their own limitations. Some providers charge per use, and long tasks can add up. The full [provider, privacy, safety and cost notes](docs/technical-reference.md) are worth reading before your first real task.

## More details

- [Full technical and user reference](docs/technical-reference.md) — providers, settings, safety controls, integrations and build instructions.
- [Short technical overview](docs/technical-overview.md) — the architecture and data-flow version.
- [Releases](https://github.com/patatties/DeskBot/releases) and [issues](https://github.com/patatties/DeskBot/issues).

DeskBot's original code and documentation are licensed under [MIT](LICENSE). Third-party dependencies retain their own licenses (see [NOTICE](NOTICE)); previous Apache-2.0 versions retain their earlier license grants. The banner above is an original AI-generated illustration, not a screenshot of the application.
