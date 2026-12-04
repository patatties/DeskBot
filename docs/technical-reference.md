# DeskBot: detailed reference

This document preserves the detailed setup, model, safety, integration and build notes from the original README. For the shorter project introduction and current download link, see the [README](../README.md).

> ⚠️ **Experimental software. No warranty of any kind.** DeskBot lets an AI control your real mouse and keyboard and
> sends screenshots of your screen to an AI provider. It can make mistakes that cannot be undone. It is not guaranteed
> to be safe, reliable or sensible to use: use it entirely at your own risk, keep watching it while it works, and don't
> use it where mistakes could cause harm. Provided "AS IS" under the [MIT License](../LICENSE). At the first start,
> DeskBot asks you to confirm each of these points.

A Windows program that lets an AI operate your computer: it sees the screen,
moves the mouse and types, under your normal user account. No administrator rights,
no installation: one `DeskBot.exe` plus a `.bot` folder next to it.

## Using it

1. Put `DeskBot.exe` in a folder you own, for example `Documents\DeskBot`.
2. Start it. The first time, it creates a `.bot` folder next to the exe.
3. **Model** tab: choose a provider (see below), fill in what it asks, click **Save**, then **Test connection** / **Check**.
4. **Run** tab: describe a task, for example *"Open Notepad and write a shopping list with milk, bread and eggs"*, and click **Start**.
5. By default DeskBot asks before every action. Click **Allow**, **Deny**, or **Allow all for this task**.

## AI providers

| Provider | You need | Notes |
|---|---|---|
| Anthropic API key | Key from console.anthropic.com | Pay per use. Uses Claude's built-in computer-use tools. Fully standalone. |
| OpenRouter API key | Key from openrouter.ai/keys | Pay per use. **Load models** lists every model that can see images and use tools. Strong vision models click most accurately. Fully standalone. |
| Ollama (local) | Ollama running on this PC or in your network, with a model that can see images and use tools (e.g. `ollama pull qwen2.5vl:7b`) | Free and private: screenshots never leave your network. **Load models** shows which installed models are suitable. Set Ollama's context length to at least 32k. Local models click less accurately than large cloud models. |
| Open WebUI | Your Open WebUI server address and an API key (Settings → Account → API keys) | Uses any model your Open WebUI offers (local Ollama models or connected APIs). Costs are only counted when the server reports them. |
| Free tiers & other APIs | A free API key from Google AI Studio (Gemini), Groq, Mistral or GitHub (Models), or the address of any other OpenAI-compatible service (LM Studio, vLLM…) | See **Free AI** below. |
| ChatGPT subscription | OpenAI's **Codex** program, signed in with your ChatGPT account | Uses your ChatGPT usage limits. Needs Node.js + Codex on the PC (**Install…** button). |
| Claude subscription | Anthropic's **Claude Code** program, signed in with your Claude account | Uses your Claude usage limits. Needs Claude Code on the PC (**Install…** button). |

With the two subscription options, DeskBot never sees your login: you sign in to the official
program yourself, DeskBot starts it for each task and offers it DeskBot's screen/mouse/keyboard
tools (via MCP). Codex and Claude Code get no shell or file tools of their own for these runs.
Approvals, blocked programs, the stop hotkey, memory, skills and logs work the same for every provider.
Screenshots use a lot of your subscription allowance, so long tasks can reach the limit quickly.

**Fallback model** (AI model page): when the main model fails during a task (outage, rate limit, no credit, server down),
a second provider/model takes over. Conversations can't move between providers, so the fallback starts fresh with the
task, a list of what was already done and a new screenshot, and continues from there. It uses the key or address
saved on the AI model page for that provider. Anthropic, OpenRouter, Ollama, Open WebUI and the free tiers can be a fallback.

### Recommended models

The AI model page shows a green **Recommended for DeskBot** box for the chosen provider (and free-tier service). In
**Choose model…** recommended models are marked ★ and listed first; OpenRouter's `:batch` variants are left out because
they don't work for live tasks. In short:

| Provider | Recommended |
|---|---|
| Anthropic | `claude-sonnet-5-5` (best value), `claude-opus-5-5` (most precise) |
| OpenRouter | `anthropic/claude-sonnet-5.5` or `anthropic/claude-opus-5.5`; Gemini Pro/Flash and GPT also work |
| Ollama | the largest Qwen-VL model your PC can run (`qwen3-vl`, `qwen2.5vl`) |
| Gemini free tier | a current Gemini Flash (not Lite) |
| Groq | a Llama 4 model (Scout or Maverick) |
| Mistral | Mistral Medium or Large |
| GitHub Models | `openai/gpt-4.1` or newer |
| Codex / Claude Code | Codex: leave empty; Claude Code: `sonnet`, or `opus` for the most precise clicking |

Small, "lite", "mini", "nano" and most free models aim poorly; avoid them for games and precise work.

**Choose model…** (next to every model field) opens the model picker: a table with three ratings of 1–3 stars, where
**more stars is always better**: **Smart** (more capable), **Fast** (quicker) and **Price** (cheaper; ★★★ = cheapest or
free), plus their **Total**. Click a column header to sort; filter on search text, a minimum number of stars per
category, **Recommended only** and **Free only**. Double-click a model (or **Use this model**), then **Save**. You can
still type a model name in the field yourself.

The stars are rough estimates, not benchmarks: Smart and Fast come from the model family and size (Opus/Pro/Large vs.
Flash/Haiku/Mini, 32B vs. 7B), Price from the real list price where the provider gives it (Anthropic, OpenRouter: under
$1 per million input tokens = ★★★, under $5 = ★★, more = ★); local models and free tiers get three price stars.

### Free AI

DeskBot needs a model that can **see images** and **use tools**. Free options, from most private to least:

- **Ollama** (provider "Ollama"): runs on your own computer. Free and private, but needs a capable PC and local models
  click less precisely.
- **OpenRouter free models**: tick **Free models only** before **Load models**. Low daily limits (about 50 requests a
  day, more after buying credit), and the providers behind free models may log what you send.
- **Free tiers & other APIs** (provider): choose a service, paste its free API key, click **Load models**:
  - **Google Gemini** (key from aistudio.google.com): Flash models can see images and use tools. Per-minute and per-day
    limits that Google changes now and then; on the free tier Google may use what you send to improve its products.
  - **Groq**: very fast free tier; only some models accept images, pick one that does.
  - **Mistral**: free/experiment plans have changed often and may require that your data is used for training.
  - **GitHub Models**: free with a GitHub account and a token with "Models: read", low daily limits per model. If no
    list appears, type the model name.
  - **Other**: any OpenAI-compatible endpoint, e.g. LM Studio (`http://localhost:1234/v1`) or vLLM.

Free tiers say "too many requests" quickly. DeskBot then waits as long as the service asks (or 10, 20, 40 s) and tries
again, up to 4 times, showing this on the avatar. When a daily limit is reached it stops waiting, so a **fallback
model** can take over. Free limits and models change often: check each service's own page. Never use a free tier on
screens with private data, since what you send may be used for training.

**Emergency stop:** press **Ctrl+Alt+Escape** at any time (changeable in Settings), or use the tray icon.
While DeskBot is in control, a red banner is shown at the top of the screen.

## Tabs

| Tab | What it does |
|---|---|
| Home | Give a task, follow its activity, read the result, pause / resume, give a new direction. |
| Chat | Talk with DeskBot about itself without it doing anything on the computer: what it knows, its skills and instructions, why a past task went well or wrong. It can read, correct, merge and clean up its own notes when you ask. It has no screen, mouse or keyboard tools here at all (enforced by DeskBot, not just by the prompt). Works with every provider; costs count toward the spending limits. |
| AI model | Choose the provider and model, store API keys (encrypted for your Windows account), install / sign in to Codex or Claude Code. |
| Knowledge | Edit everything the agent knows: instructions, memory and skills in `.bot`. |
| Observe | Observe mode: DeskBot watches how you work (without screenshots, never what you type) and keeps a journal, a profile of how you work and step-by-step workflows in `.bot/observe`. See [Observe mode](#observe-mode). |
| Settings | Safety mode, blocked programs, stop hotkey, limits, autostart. |
| History | Every run, with its action log and screenshots. |

## The `.bot` folder

| Path | Contents |
|---|---|
| `config.json` | Settings |
| `secrets.dat` | API keys, encrypted for your Windows account (DPAPI), or with your own password (Settings) |
| `instructions/*.md` | How the agent should behave. All files are given to the agent. |
| `memory/*.md` | Facts about you and your apps. The agent adds notes here when it learns something. |
| `skills/*.md` | Procedures that worked. The agent saves new ones and reuses them. |
| `logs/` | One folder per run: `run.log` and screenshots. Removed after 14 days by default. |
| `observe/` | Observe mode: `raw/` events (kept 7 days), `journal/`, `workflows/` and `profile.md`. Not given to the agent. |

Files whose name starts with `_` are not given to the agent. Copy `DeskBot.exe` together
with `.bot` to move a bot; on another PC or account, enter the API key again.

## Limits (by Windows design)

- No input into programs that run **as administrator** (Task Manager, installers, admin terminals).
- No access to the lock screen, UAC prompts or Ctrl+Alt+Del.
- Multiple screens: the agent works on one screen at a time (at full sharpness) and switches with its
  `switch_screen` tool. Screen 1 is the main screen, the others are numbered left to right; the agent is told how they
  are arranged. Settings → Behaviour can limit it to the main screen. Wide screens (ultrawide) keep at least
  720 pixels of height in screenshots so text stays readable.
- Runs on Windows 10 (1809 or newer) and Windows 11, 64-bit Intel/AMD and ARM.

## Safety

- Default mode asks before every action. The agent is also instructed to ask before sending, deleting,
  paying, submitting or changing settings, and never to type passwords.
- Text on screen is treated as data, not as instructions.
- Programs in the blocked list (by default Task Manager, terminals, Registry Editor, password managers and DeskBot itself)
  never receive input and can't be read. An entry matches the process name (`olk`), the program's description or
  product name (`Outlook`), and for Windows apps such as Settings or Calculator the app inside its frame
  (`SystemSettings`, `CalculatorApp`). Typing a blocked program's name into the Run box (Win+R), Start search or
  Explorer's address bar is refused too, so the agent can't start e.g. `cmd` or `powershell -c …` that way.
  Shells run as tabs in Windows Terminal (or in a console window) that don't own the window, so when any shell is
  blocked (`powershell`, `pwsh`, `cmd`, `wsl`, `bash`), every terminal window is blocked as well.
- Every pop-up (question, approval, step limit, "do it myself") can be confirmed with **Ctrl+Enter**. In a question
  from the agent, an empty answer with Ctrl+Enter means "OK, go ahead".
- DeskBot's own windows are hidden from its screenshots.
- Each request sends a screenshot of your main screen to the AI provider. Close anything you don't want sent.

### Avatar

While a task runs, a small robot appears in the bottom-right corner with a speech bubble:

- **Main line** (stays until the next note): what the agent is working on and why, e.g. "Opening Settings to look
  for the dark mode switch." With Claude Opus 5.5 / Sonnet 5.5 / Fable these are the model's own progress notes
  (its reasoning itself stays hidden); other models are instructed to write one such sentence before each step.
- **Small line**: the action of this moment ("Left-click at (512,300)", "deciding the next step…").
- **Title**: the mood (thinking, working, waiting for you, question, done) and the step number.

Its face and antenna colour follow the mood. It is invisible to the agent and lets clicks through while the agent clicks.
Turn it off under Settings → Behaviour.

Under the robot are two buttons. **Pause / Resume** pauses or resumes the task without opening the DeskBot window
(clicking the robot itself does the same). **Open** brings up the window, with the box for a new direction when paused.
Pausing from the window, the tray or the hotkey still opens the window as before.

When you pause from the avatar, a one-line box appears right under it: type what DeskBot should know or do differently
and press **Enter** (or **Send ▶**). The agent gets it as a new direction and the task continues at once. Send it empty
to just continue; **Esc** closes the box and stays paused. Only while this box is open can the avatar take keyboard
focus; the rest of the time the agent's own typing can never land in it.

## Updates

At every start DeskBot checks the latest release of `patatties/DeskBot` on GitHub (at most 5 seconds). When it is
newer, DeskBot downloads it, checks its SHA-256 against the published `SHA256SUMS.txt`, swaps the exe and restarts
itself, before the main window opens. The `.bot` folder is not touched. Without internet or on any error the current
version simply starts; details are in `.bot\logs\updates.log`. Settings → Updates has the on/off switch, the
repository, a **Check now** button and an optional GitHub token (only needed for a private fork).

While DeskBot runs it also looks for updates every 4 hours. The button at the bottom right of the window then reads
**Update to vX**. Clicking it installs the update in place and restarts DeskBot. When a task is running, it stops after
its current action, DeskBot updates and restarts, and a green bar at the top of the Home page shows the interrupted task
with **▶ Resume now** and **Don't resume**. Without a click it resumes by itself after 15 seconds. The new version gets
the task plus a list of what was already done, takes a fresh look at the screen and goes on from there. If the update
fails, the task continues right away in the current version.

With a password on your API keys, the update button hands the unlocked key to the new version, so you don't type the
password again. The key is passed in `.bot\runtime\unlock-handoff.bin`, encrypted with Windows DPAPI for your account
plus a one-time random token that only exists on the new process's command line; the new version deletes the file at
once, and it is useless after 2 minutes. (An update found at start, before you typed the password, simply asks once.)

## API and MCP server

Settings → **API and MCP server (local)** lets other programs on this computer control DeskBot. The **REST API** and the
**MCP server** are switched on and off separately; both are off by default and the choice is remembered. No admin
rights needed. Both share one port and one token.

- **REST** at `http://127.0.0.1:8765/api`: `GET /api/status`, `GET /api/activity?lines=50`, `POST /api/tasks`
  `{"task": "...", "wait_seconds": 120}`, `POST /api/continue` `{"direction": "..."}`, `POST /api/pause`, `/api/resume`,
  `/api/stop`, `POST /api/chat` `{"message": "...", "reset": false}`.
- **MCP** (Streamable HTTP) at `http://127.0.0.1:8765/mcp`, tools `deskbot_run_task`, `deskbot_status`,
  `deskbot_activity`, `deskbot_wait`, `deskbot_continue`, `deskbot_pause`, `deskbot_resume`, `deskbot_stop`,
  `deskbot_chat`. Claude Code: `claude mcp add --transport http deskbot http://127.0.0.1:8765/mcp --header "Authorization: Bearer <token>"`.
- **MCP over stdio** for clients like Claude Desktop: command `DeskBot.exe` with arguments
  `--mcp-stdio --port 8765 --token <token>` (forwards to the running DeskBot).
- **Security:** only programs on this computer can connect (127.0.0.1), every request needs the token
  (`Authorization: Bearer <token>`; stored encrypted in `secrets.dat`, "New token" makes a new one), and requests from web pages
  (with an `Origin` header) are refused, so a website can't drive DeskBot. Tasks started this way follow the same safety
  mode, blocked programs and approval pop-ups, which appear on this screen. Only one task runs at a time.
  The Settings page shows ready-to-copy connection details.

### Web browser

- **Always browse in a private / incognito window** (Settings → Web browser): the agent opens pages with its
  `open_browser` tool, which starts your default browser privately (Edge InPrivate, Chrome / Brave / Vivaldi incognito,
  Firefox private window, Opera private; Edge as fallback), and is told never to use a normal window.
  Only http(s) addresses can be opened.
- **This is enforced, not just requested.** Before every click, scroll or key press DeskBot checks the browser window
  that receives the input. Allowed are only:
  1. windows DeskBot itself opened privately (registered right after opening), plus their own dialogs and pop-ups;
  2. windows that prove they are private through a marker the *browser* adds after its own name, in the window title
     or in its own interface (e.g. Chrome's "… - Google Chrome (Incognito)"). Web page content is never used for this,
     so a page cannot fake it.

  Anything that can't be verified is refused, and the agent is told to open the page again with `open_browser`.
  Clicking outside browsers (taskbar, Start, other apps) and Windows shortcuts (Windows key, Alt+Tab) stay possible.
  Tested live: Edge InPrivate and Chrome incognito verified; a normal Chrome window refused; fake page titles refused.
- **Cookie banners**: let the agent handle them itself (only necessary, or accept all), or have it ask you.

### Reading windows as text

The `read_window` tool reads the window in front through Windows UI Automation (the accessibility layer screen
readers use). For a browser it returns the **whole page** as text in one go, including what is scrolled out of view,
so the agent no longer scrolls through long lists with one screenshot per screen. Visible links, buttons and fields
come with their position, so the agent can click them without a new screenshot. It works in your normal browser and
in most other apps, needs no extension or debug port, never reads password fields, masks values that look like keys,
and follows the same rules as input: blocked programs and (in private mode) non-private browser windows are refused.
Apps that draw their own content (games, remote desktops) return little; then the agent uses screenshots.

`window_screenshot` takes a screenshot of only the window in front: fewer pixels, so cheaper and sharper. It is offered
to OpenRouter, Ollama, Open WebUI, Codex and Claude Code; the Anthropic API keeps full-screen screenshots, because
Claude's computer tool assumes the screen size declared at the start.

### Pause and resume

Click the avatar (or **Pause** on the Home page, or the tray menu) to pause. The agent finishes the action it is doing,
then waits and makes no model calls. The DeskBot window opens with a **Resume** button. After resuming, the agent
first looks at the screen again, because you may have changed things.

### Giving a new direction

- **While paused** (click the avatar): type a direction in the box under the result, e.g. "don't use the menu,
  use the search box", and click **Resume**. Actions the agent had already planned are cancelled, and it continues
  in the new direction after a fresh look at the screen. Works for every provider.
- **After a task**: the same box appears with **Continue** (highlighted in orange when the task failed, was stopped
  or hit a limit). With Anthropic and OpenRouter the agent continues the same conversation, so it remembers what it
  did; with Codex and Claude Code it starts again with the original task, the previous result and your direction.

### The AI pointer

The agent has its own pointer: an arrow with a rotating rainbow neon outline. Before every click it glides to the
target in 200 ms, and only then clicks, so you can follow what happens. When the computer is not shared with you,
the real mouse glides along; when shared, only the AI arrow glides and your pointer jumps back right after the click.
Before typing, the pointer first glides to where the text will appear (the text cursor, or else the input field that
has the focus), so you can see where the text goes.

In screenshots the agent sees its own pointer as a magenta crosshair, so it can check whether a click landed where it meant.

### Clicking precisely

Vision models estimate coordinates, and many (especially small, cheap or "flash" models) estimate badly; some also
think in a different coordinate system than the screenshot. So DeskBot avoids estimating where it can, and checks
where it can't (all three on by default, Settings → Behaviour):

1. **Click by number.** Every screenshot numbers the clickable elements that are really visible (buttons, links,
   fields, tabs, menu items, list items… found through Windows UI Automation, not hidden behind other windows, not in
   blocked programs) and comes with a list like `[12] button "Save"`. The agent uses `click_element(12)` and DeskBot
   clicks the exact centre, after checking that the element is still there. This is the normal way to click.
2. **Check before a coordinate click.** For things without a number (games, drawings, empty areas) the agent clicks by
   coordinates and says what it means to hit (`target`). If something else is under that point while a numbered
   element matches the target, DeskBot doesn't click at all and tells the agent which number to use. A wrong click
   becomes a missed turn instead of damage.
3. **Aim measurement per model.** The first time a non-Claude model is used, it gets a test image with 7 numbered
   dots at known places. When it points systematically beside them (a shift, or a different scale because the provider
   resized the image), DeskBot corrects its coordinates from then on. Models that aim well, or answer inconsistently,
   get no correction. "Measure again" forgets the measurements.

**Near-miss correction** (Settings → Behaviour, on by default): screenshots are scaled down, so on a large or
ultrawide screen one screenshot pixel is two or more real pixels and small targets are easily missed by a hair. When a
click lands just beside a button, link, checkbox, field or list item, DeskBot moves it to the centre of that element
(found through Windows UI Automation). It only does this when the point itself is not on anything clickable and exactly
one clickable element in the same window is within about 10 screenshot pixels; the agent is told when a click was
moved. Raising the screenshot size (Settings → Agent) also helps, at a higher cost per step.

**Games and canvases** have no UI elements, so near-miss correction can't help there and the model's estimate from a
scaled-down screenshot is all there is. Two things make that precise:

- **Zoom with a coordinate grid.** Zoom images carry a grid whose labels are full-screenshot coordinates, so the model
  reads the exact coordinates of a target instead of converting zoomed pixels itself (which vision models do badly).
- **Pointer close-ups** (Settings → Behaviour, on by default). After hovering, and after a click where no UI element is
  known, the model gets a sharp close-up of its pointer with the magenta crosshair and the same grid, taken after the
  screen has updated. It sees at once that it is, say, 10 pixels above an item and moves by exactly that difference.

Stronger vision models (Claude, GPT, Gemini) aim far better than small or "flash" models; for games that matters most.

### Thoroughness: looking around before acting

Small, fast models tend to act on the first thing they see. **Thoroughness** on the Home page sets how much the agent
looks around first:

- **Quick**: acts on what is visible (cheapest).
- **Normal**: gets an overview (read_window shows the whole page, also what is scrolled out of view) before choosing
  between options, and doesn't click the first thing unless it clearly fits.
- **Thorough** (default): reads all of a page or list first, names the candidates and why it picks one, searches
  properly (scroll, tabs, menus, ctrl+f) before concluding something isn't there, and checks each important result.
  On OpenRouter, reasoning models are also asked to think harder.

Whatever the setting, every screenshot says when many clickable items are scrolled out of view ("about 40 more
clickable items are OUT OF VIEW…"), so the agent knows that what it sees is not everything.

### Running autonomously, and administrator windows

On the **Run** tab:

- **Run autonomously** switches off the approval per action in one click (it sets the safety mode to Autonomous;
  unticking it restores the mode you had). The agent still asks before irreversible or outward-facing steps, and is told
  to finish routine steps on its own. The stop hotkey always works.
- **Administrator windows** chooses how DeskBot deals with programs that run as administrator (Device Manager, Registry
  Editor, installers, admin terminals). Windows doesn't let normal programs click or type in them; the input is lost.
  - **Avoid them (normal user)** (default): the agent knows this from the start. It prefers ways that need no admin
    rights (per-user settings and installs), never chooses "Run as administrator" itself, and when a step really needs
    admin rights it asks you to do that one step, then continues. So it doesn't get stuck.
  - **Run DeskBot as administrator**: DeskBot restarts itself elevated (Windows asks for permission, also at every next
    start) and can then control administrator windows too. Its mistakes can then do more damage. Web pages it opens
    still run with normal rights (the browser is started de-elevated). Switching back restarts DeskBot as a normal user.

No program can click the UAC prompt itself (the dimmed "Do you want to allow…" screen): Windows runs it on a separate,
protected desktop on purpose. The agent knows this and asks you to answer it. Programs on the blocked list stay blocked
in both modes.

### Step limit

Every 100 steps (actions: clicks, typing, screenshots, questions) DeskBot asks whether the agent may continue
with another 100. It asks every time the count is reached; **Stop task** ends the task. The number is set on the
Settings page ("Ask to continue every … steps") and applies to all providers, including Codex and Claude Code.
Set it to **0** to never be asked: the agent then keeps going until the task is done, you pause or stop it, or a
spending limit is reached. With a subscription (no spending limits) only you can stop it, so keep the stop hotkey in mind.

### Sharing the computer with the agent

Windows has only one mouse pointer, so the agent and you share it. With **Share the computer** (Settings, on by default):

- After each click, scroll or drag your pointer goes back to where you left it.
- When you use the mouse or keyboard, the agent pauses (the banner turns orange) and continues once you
  have stopped for 2 seconds (adjustable). It then looks at a fresh screenshot first, because the screen may have changed.
- A purple **AI** ring shows where the agent acts. It is click-through and not visible to the agent.
- DeskBot can tell your input from its own (Windows marks program input as "injected"). Input into DeskBot's
  own windows, such as clicking Allow, does not count. In the mode "ask before every action" the pause check is
  skipped, because you approve each step anyway.
- Input is only watched while a task runs.

### Passwords and keys

- API keys are stored encrypted in `.bot\secrets.dat`, never in `config.json` or logs. Two choices
  (Settings → Protection of API keys):
  - **Windows account** (default): Windows DPAPI. Only your account on this computer can read them; nothing to type.
  - **Your own password**: AES-256-GCM with a key derived from the password (PBKDF2-SHA256, 600,000 rounds, random
    salt). The password is never stored. DeskBot asks for it at every start, before the main window opens (after the
    update check, so an update never makes you type it twice). The `.bot` folder then also works on another computer.
    Forgot it? "Forgot password…" deletes the saved keys so you can enter them again; nobody can recover them.
  - Switch both ways at any time with **Switch to my own password…** / **Switch to Windows account…**; the keys are
    re-encrypted and stay the same. Switching back to the Windows account, or **Change password…**, first asks for the
    current password, so someone at an unlocked computer can't remove the protection.
- The agent never types passwords. When a login is needed it asks you, and you click **I'll do it myself**:
  DeskBot pauses, does not watch, and continues after you click **Done**.
- The question window warns you, and asks for confirmation if your answer looks like a password.
- If the agent tries to type something that looks like a password or key, DeskBot always asks first (in every safety mode)
  and hides it in the log.
- API keys and labeled passwords ("password: …") are masked as `••••` in all logs.
- **Privacy mode** (Settings): never save screenshots, delete logs after 1 day.
- Tip: set a spending limit on your API keys (openrouter.ai/keys, or per workspace at console.anthropic.com).

### Spending limits

DeskBot records the cost of every model call in `.bot\usage\usage-yyyy-MM.jsonl` and checks three limits
(Settings page, in US dollars, 0 = no limit) before every step:

| Limit | Default |
|---|---|
| Per task | $2 |
| Per day | $10 |
| Per month | $50 |

When a limit is reached the task stops, and new tasks can't start until the limit is raised or the day/month changes.
One step can go slightly over. OpenRouter costs are exact (reported by OpenRouter); Anthropic costs are estimated
from list prices. The Home page shows the cost of the running task, and today's and this month's totals.
Under the avatar a small label shows the cost of this task and the total for this month at a glance; it turns
orange from 80% of the task or month limit.
Subscriptions (Codex, Claude Code) cost nothing per step and are not counted. Ollama runs locally and costs $0.
Open WebUI does not always report costs; then the label says "Cost not reported".

### Observe mode

Observe mode (the Observe page, or Ctrl+Alt+O) lets DeskBot watch how you work, so it can later do your productive
work the way you do it. It uses no screenshots. Through Windows UI Automation it records:

- which window is in front, and in a browser the web address (without the part after `?` or `#`);
- what you click: the name of the button, link, tab or list item;
- where you type and how much ("typed ~120 characters in Subject"), never what you type;
- keyboard shortcuts (Ctrl+C, Ctrl+S, Alt+Tab …) and keys such as Enter and F5.

Never recorded: password fields, private / incognito browser windows, the programs and title words you exclude
(password managers and banking by default), DeskBot itself, and anything while a DeskBot task runs. A red
"● Observing" in the status bar shows when it is on.

The raw events stay on your computer in `.bot/observe/raw` for 7 days. Every 15 minutes a model (by default the
main one; a cheap one such as Haiku is enough, Ollama keeps everything local) turns the new events into
`journal/yyyy-MM-dd.md`. Once a day it updates `profile.md` (how you work) and `workflows/*.md` (work you repeat,
step by step). For that, the event lines (window titles, button names, addresses) go to the chosen provider.
Nothing in `observe/` is given to the agent yet: reviewing and approving workflows as skills comes in a next version.

## License and disclaimer

DeskBot's original code and documentation are licensed under [MIT](../LICENSE). Copyright 2026 patatties (see [NOTICE](../NOTICE)). Previously distributed Apache-2.0 versions retain the permissions already granted under that license; third-party dependencies keep their own terms.

It is experimental software, distributed on an "AS IS" BASIS, WITHOUT WARRANTIES OF ANY KIND, either
express or implied (see the disclaimer in the MIT license). You are responsible for how you use it, for what it does on your
computer, and for any costs of the AI providers you connect.

## Building (only needed to make a new DeskBot.exe)

1. Install the .NET 10 SDK once: `winget install Microsoft.DotNet.SDK.10`
2. Double-click `build.cmd`.
3. The result is `dist\win-x64\DeskBot.exe` (and an ARM version in `dist\win-arm64`).

### Publishing a new version

1. Raise `<Version>` in `DeskBot.csproj` (e.g. 0.2.0 → 0.3.0), commit and push.
2. Run `powershell -File release.ps1 "What changed"`. It builds both versions and creates the GitHub release
   `v0.3.0` with `DeskBot-win-x64.exe`, `DeskBot-win-arm64.exe` and `SHA256SUMS.txt`.
3. Every DeskBot with auto-update installs it at its next start.