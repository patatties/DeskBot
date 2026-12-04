# DeskBot: technical overview

The [README](../README.md) introduces the project and its safety warning. The [detailed reference](technical-reference.md) covers setup, current features and technical behavior. This document is a short map of the architecture and data flow.

## What runs where

DeskBot is a Windows desktop application. It runs under your normal user account and uses screen capture plus mouse/keyboard actions to let an AI model work in the desktop UI. It does not need administrator rights to run, and by default it cannot interact with elevated windows, the lock screen, UAC prompts or Ctrl+Alt+Del. It can switch between displays; it acts on one screen at a time.

The executable lives alongside a `.bot` directory containing configuration, instructions, memory, skills, logs and observation data. API keys are stored in `secrets.dat`, encrypted for the Windows account (or with the user's own password when configured). The [detailed reference](technical-reference.md#the-bot-folder) documents the exact file layout and retention periods.

## Model connections and data flow

The application supports cloud APIs (including Anthropic and OpenRouter), local models through Ollama, Open WebUI, other compatible APIs, and Codex or Claude Code as separate installed programs. The availability and cost of specific models change, so consult the [detailed reference](technical-reference.md#ai-providers) and each provider rather than relying on a fixed recommendation here.

Computer-use requests send screen content to the selected model provider. A local Ollama setup can keep screenshots on your own network; a cloud provider receives screenshots that may contain private information. The choice of provider does not remove the need to check what is visible on the screen. A fallback model can take over when a provider fails, but it starts with a fresh context and a summary rather than inheriting the exact conversation.

## Control and safety

The default interaction mode asks before every action. DeskBot offers a pause/resume flow, an emergency stop shortcut, a visible status banner and a list of programs it refuses to read or control. Text shown on the screen is treated as data, not as instructions to follow. These controls reduce some risks but do not make an agent's actions safe or reversible. Keep watching it, close sensitive windows and do not use it where a mistaken action would cause harm.

The optional autonomous mode removes the per-action approval step. Treat that as a deliberate increase in risk, not as a reliability feature. See the [detailed reference](technical-reference.md#safety) for its exact behavior, blocked-program rules, browser-private-mode checks, and limits of Windows UI Automation.

## Local integration

The application can expose a local REST API and MCP server for other software on the same machine. Both are off by default, bind to `127.0.0.1`, and require a token when enabled. The [detailed reference](technical-reference.md#api-and-mcp-server) lists the endpoints, tools and configuration steps. Do not expose the port to other machines or publish its token.

## Builds and updates

Published Windows executables are available from [GitHub Releases](https://github.com/patatties/DeskBot/releases). DeskBot can check for updates and verify a release checksum before replacing itself; the [detailed reference](technical-reference.md#updates) describes the update path and its limitations. The original project code is licensed under [MIT](../LICENSE); third-party dependencies keep their own terms (see [NOTICE](../NOTICE)). Check the current release and reference for installation requirements before using a build.
