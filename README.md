# Follow the Flow

A Claude Code add-on (a "mod") that shows what every running Claude session is doing, in one panel inside the Claude desktop app.

- **Status per session:** "Sent to Opus, LLM processing", "Java Gradle running: ./gradlew build", "Needs you: permission prompt", plus helper subagents as sub-rows.
- **Time split:** how much time went to the LLM, to tools, and to waiting on you, per session and overall. Time the computer was asleep is left out.
- **Waits:** how often each session stopped for you, the average wait, and how many of those were permission prompts (many of them means more could be allowlisted). Kept per day in History too.
- **Plan usage:** the real 5-hour and weekly limit percentages from Claude itself, with the pace they are filling at and a warning when a limit would fill before it resets.
- **What's next:** the current and next step of each session's task list, including the desktop app's own plan list.
- **Needs you:** a Windows notification 10 seconds after a session starts waiting on you (cancelled if you answer first).
- **RAM:** memory per session, Gradle daemons counted apart, and a suggestion of which session to close when memory runs low. It never closes anything itself.

It opens as a small widget in each session; expand it, or type `/flow`, for the full panel.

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
  <img src="docs/images/tray-sessions.png" alt="The Claude Flow popup: the headline, memory per session, and three sessions with their status, task steps and time split" width="380" valign="top">
  <img src="docs/images/tray-usage-history.png" alt="The lower part of the popup: plan usage with pace, the totals of the open sessions, and the 35-day history chart" width="380" valign="top">
</p>

*The popup, top and bottom, drawn from sample data.*

- **Tray icon:** grey when all sessions are idle, blue when one is working, orange with a count when sessions need you, red "!" when memory is low or a limit would fill before it resets. Hover for the headline and limits.
- **Popup:** left-click the icon to open or hide it. Memory, Sessions, Plan usage, Open sessions and History (35-day chart; today, 7 and 30 days; projects) each fold, and stay as you left them. Drag it by its header; double-click the header to send it back to its corner.
- **Staying on top:** it stays above other windows while you work elsewhere. When the window you switch to lies over the popup (a maximised app on the same screen, say), the popup drops behind that one, and comes back on top when you move to a window that does not. **Always on top** keeps it above everything.
- **Right-click menu:** Open, Always on top, Start when I sign in, Exit.
- **Pace trail:** it keeps its own trail of limit readings in `%LOCALAPPDATA%\FollowTheFlow`, so the pace survives sessions closing.

Build and run (needs the .NET 10 SDK):

```powershell
dotnet publish tray\FlowTray -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o tray\publish
```

```powershell
tray\publish\FlowTray.exe
```

Tests: `dotnet test tray\FlowTray.Tests`. To draw the window into a picture without opening it: `FlowTray.exe --snapshot out.png` (add `--store <file>` to read another store file).

## Layout

- `tray/FlowTray.Core`: reading the store file and the sums (no UI). `tray/FlowTray`: the tray icon and window. `tray/FlowTray.Tests`: tests of the core.

- `follow-the-flow/hooks/register.tsx`: the add-on's code (all logic and the panel). The folder is named `hooks/` because that is where Claude Code loads plugin code from; these are not `settings.json` hooks.
- `follow-the-flow/types/index.d.ts`: the shapes of the shared data.
- `.claude-plugin/marketplace.json`: makes this folder an install source.
- `docs/superpowers/specs/`: the design.

## How it works

Each session writes its own card to a JSON store shared by all sessions (`$.store`), at most once a second. Every panel that is visible reads all the cards every 2 seconds. One session at a time holds a lease and scans memory with PowerShell every 30 seconds.
