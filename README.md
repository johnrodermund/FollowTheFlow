# Follow the Flow

A Claude Code add-on (a "mod") that shows what every running Claude session is doing, in one panel inside the Claude desktop app.

- **Status per session:** "Sent to Opus, LLM processing", "Java Gradle running: ./gradlew build", "Needs you: permission prompt", plus helper subagents as sub-rows.
- **Time split:** how much time went to the LLM, to tools, to background agents, and to waiting on you, per session and overall. LLM and tools are the session's own turn; **agents** is time after its turn ended while background agents it started kept working (a Gradle build in a subagent, say), which before v0.6 was counted as LLM. The agents share is itself divided into **agent LLM** and **agent tools**, in the proportion the agents' own work went to each. Time the computer was asleep is left out.
- **Agent work:** what the subagents themselves spent their time on, LLM or tools, per helper, per session and per day (v0.7 on). It is shown apart from the split: agents running side by side each count, so it can add up to more than the clock time.
- **Waits:** how often each session stopped for you, the average wait, and how many of those were permission prompts (many of them means more could be allowlisted). Kept per day in History too.
- **Plan usage:** the real 5-hour and weekly limit percentages from Claude itself, with the pace they are filling at and a warning when a limit would fill before it resets (the tray app shows the two percentages only).
- **What's next:** the current and next step of each session's task list, including the desktop app's own plan list.
- **Needs you:** a Windows notification 10 seconds after a session starts waiting on you (cancelled if you answer first).
- **RAM:** memory per session, Gradle daemons counted apart, and a suggestion of which session to close when memory runs low. It never closes anything itself.

Type `/flow` in any session to open the panel. It no longer opens by itself in every session: the tray app below shows the same outside Claude.

**No hooks to set up, nothing added to your calls.** Installing the plugin is all there is: it adds no hooks to `settings.json` and needs none. It runs inside Claude Code as plugin code, which Claude Code tells when a turn starts or a tool is called. On a tool call it only notes the tool's name in memory: no process is started, and nothing is written or sent per call (the shared store is written at most once a second, however many calls there were). It sends nothing to the LLM and uses no tokens.

## Install

Clone this repository, then point Claude Code at the folder (uses the Claude Code that ships with the desktop app, or any `claude` 2.1.335 or newer):

```powershell
claude plugin marketplace add C:\path\to\FollowTheFlow
claude plugin install follow-the-flow@follow-the-flow-local --scope user
```

Restart open sessions to load it. To run the tests, `claude plugin test follow-the-flow` (needs 2.1.335 or newer). After changing the code, bump `version` in `follow-the-flow/.claude-plugin/plugin.json`, then:

```powershell
claude plugin marketplace update follow-the-flow-local
claude plugin update follow-the-flow@follow-the-flow-local
```

## Tray app (Windows)

`tray/` holds Claude Flow, a small Windows program that shows the same data outside Claude: a tray icon and a popup with sections that fold. It only reads the add-on's store file (`~/.claude/plugins/store/follow-the-flow_*.json`), so the add-on must be installed, and it never touches a session.

<p>
  <img src="docs/images/tray.png" alt="The Claude Flow popup: 5-hour and weekly usage in the header, sessions grouped by project with step dots, memory by kind of program, and the 35-day history" width="360" valign="top">
  <img src="docs/images/tray-steps.png" alt="The same popup with its session rows opened: the current and next step, steps done, helpers, time split, waits, memory and context" width="360" valign="top">
</p>

*The popup, and with its session rows opened (click a row), drawn from sample sessions. Memory is this machine's own reading.*

- **Tray icon:** grey when all sessions are idle, blue when one is working, orange with a count when sessions need you, red "!" when memory is low. Hover for the headline and limits.
- **Popup:** left-click the icon to open or hide it. The header shows the 5-hour and weekly percentages (hover for reset time and pace).
  - **Sessions** are grouped by project (a repository's worktrees count as the project). Each project shows its LLM / Tools / Agent LLM / Agent tools / You split (a share at 0% is left out; days saved before v0.7 show one Agents share). Under it, one row per session: a dot in its phase colour, its model, what it is doing, a dot per task step with the current step larger in the phase colour, and context %. Click a row for the steps in words, helpers, waits, memory and context tokens.
  - **Memory** shows one bar split by Claude, Docker, Browsers, Java, Windows and Other (the tray reads Windows' process list every 30 seconds), then memory per session.
  - **History**: a 35-day chart; today, 7 and 30 days; projects.
  - Sections fold and stay as you left them. Drag a section by its grip (⠇⠇) to reorder it. Drag the window by its header and resize it from any edge; it remembers both. Double-click the header to send it back to its corner.
  - **Text size:** Ctrl + mouse wheel, or Ctrl + plus / minus (Ctrl 0 for the default), over the popup; or **Text size** in the tray icon's menu. The window widens with it.
- **Staying on top:** it stays above other windows while you work elsewhere. When the window you switch to lies over the popup (a maximised app on the same screen, say), the popup drops behind that one, and comes back on top when you move to a window that does not. **Always on top** keeps it above everything.
- **Right-click menu:** Open, Text size, Always on top, Start when I sign in, Exit.
- **Pace trail:** it keeps its own trail of limit readings in `%LOCALAPPDATA%\FollowTheFlow`, so the pace survives sessions closing.

Build and run (needs the .NET 10 SDK):

```powershell
dotnet publish tray\FlowTray -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o tray\publish
```

```powershell
tray\publish\FlowTray.exe
```

Tests: `dotnet test tray\FlowTray.Tests`. To draw the window into a picture without opening it: `FlowTray.exe --snapshot out.png` (add `--store <file>` to read another store file, `--open` to open every session row). A picture uses the default layout, not your own.

## Layout

- `tray/FlowTray.Core`: reading the store file and the sums (no UI). `tray/FlowTray`: the tray icon and window. `tray/FlowTray.Tests`: tests of the core.

- `follow-the-flow/hooks/register.tsx`: the add-on's code (all logic and the panel). The folder is named `hooks/` because that is where Claude Code loads plugin code from; these are not `settings.json` hooks.
- `follow-the-flow/types/index.d.ts`: the shapes of the shared data.
- `.claude-plugin/marketplace.json`: makes this folder an install source.
- `docs/superpowers/specs/`: the design.

## How it works

Each session writes its own card to a JSON store shared by all sessions (`$.store`), at most once a second. Every panel that is visible reads all the cards every 2 seconds. One session at a time holds a lease and scans memory with PowerShell every 30 seconds.
