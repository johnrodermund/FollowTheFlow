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

## Install

From this folder (uses the Claude Code that ships with the desktop app, or any `claude` 2.1.335 or newer):

```powershell
claude plugin marketplace add C:\Users\user\ClaudeProjects\FollowTheFlow
claude plugin install follow-the-flow@follow-the-flow-local --scope user
```

Restart open sessions to load it. To run the tests, `claude plugin test follow-the-flow` (needs 2.1.335 or newer). After changing the code, bump `version` in `follow-the-flow/.claude-plugin/plugin.json`, then:

```powershell
claude plugin marketplace update follow-the-flow-local
claude plugin update follow-the-flow@follow-the-flow-local
```

## Layout

- `follow-the-flow/hooks/register.tsx`: the hooks module (all logic and the panel).
- `follow-the-flow/types/index.d.ts`: the shapes of the shared data.
- `.claude-plugin/marketplace.json`: makes this folder an install source.
- `docs/superpowers/specs/`: the design.

## How it works

Each session writes its own card to a JSON store shared by all sessions (`$.store`), at most once a second. Every panel that is visible reads all the cards every 2 seconds. One session at a time holds a lease and scans memory with PowerShell every 30 seconds.
