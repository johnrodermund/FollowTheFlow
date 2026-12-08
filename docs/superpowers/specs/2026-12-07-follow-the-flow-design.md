# Follow the Flow — design

Status: v0.5.0 built (began as a throwaway spike, kept by request), including History, a narrow-column layout, wait stats and limit pace.

**Layout:** the panel is viewed mostly as a narrow, tall column (user, 2026-12-07). Every line is short and stacked; long text is clipped to the pane's width; session cards come first, then the all-sessions split, plan usage, history and memory.

## Intent

The user runs several Claude Code sessions at once on Windows, mostly in the desktop app's Code tab, on a Pro/Max plan. They want one glanceable place, inside Claude, that answers:

1. **Time and cost:** where each session spends its time (LLM, tools, waiting on the user) and how much plan usage it consumes.
2. **When I'm needed:** which session waits on the user, right away.
3. **What's next:** each session's current and next step.
4. **RAM:** what each session costs in memory, and which to close when memory runs low.

## Goals

- Plain-words status per session ("Sent to Opus, LLM processing", "Java Gradle running").
- An overall split: % LLM / % tools / % you.
- Real plan-limit percentages (5-hour, weekly), not estimates.
- Everything inside the Claude desktop app (user's choice: "all in claude").

## Non-goals

- A separate window, tray app or web dashboard.
- Switching to a session by clicking it (the mod API has no way to focus another session).
- Pay-per-token dollar accounting (Pro/Max plan; dollar figures are shown only as an "API-equivalent" hint).

## Anti-goals

- Slowing sessions down: no process spawned per tool call, no blocking work in hooks.
- Acting on the user's behalf: RAM advice only suggests; nothing is ever killed.
- Notification spam: quick approvals must not notify.

## Constraints

- Claude Code mod API (engine 2.1.335+). The `claude` on the user's PATH was 2.1.316, which rejects `session.state`; terminal sessions need `claude update`.
- A module may only pass `$` to functions declared at the top of the file (the validator refuses otherwise, silently at load).
- `$.store` is one locked JSON file shared by all sessions; no cross-session subscription, so readers poll.
- Each desktop session is its own `claude.exe` process (checked 2026-12-07), so per-session RAM is measurable from `CLAUDE_PID`.

## Approaches considered

| Approach | Trade-off | Outcome |
|---|---|---|
| A. Python tray app + async/HTTP hooks + session logs | Own window, Windows notifications, easy RAM; one more background program; outside Claude | Not chosen: user wants it all in Claude |
| **B. Claude Code mod with a pane** | In-process (no per-call overhead), real rate-limit %, live state events; panel only inside the app, no session switching | **Chosen** (user picked B, then widget mode) |
| C. Local web dashboard | Easy to make pretty; a browser tab gets lost, bad for "needs you" | Not chosen |
| OpenTelemetry to a local collector | Great finished-call stats, no hooks; no live "now" or "needs you" | Possible later add-on for history |
| Reading session logs (claudectl-style) | No hooks; lags, no limit % | Not chosen |

## What is built (v0.3.0)

- **Card per session** in `$.store` under `s:<sessionId>`: phase (`model` / `tool` / `you` / `idle`), activity text, ms spent per phase, model, context %, cost estimate, limits + `measuredAt`, helpers, tasks, pid. Written at most once a second (immediately for "needs you"), heartbeat every 20 s, dropped after 90 s silent.
- **Phases:** `turn.start` → model; `tool.call` (main agent, counted in flight) → tool; `session.state` waiting → you, idle → idle, busy-after-wait → back to tool or model. Subagent calls only update their helper row.
- **Helpers:** `agent.spawn` adds, `agent.report` removes.
- **What's next:** `TodoWrite`, `TaskCreate`, `TaskUpdate` inputs tracked on the card. Sessions that plan with app-only tools show none.
- **Notifications:** `$.ui.notify` with a 10 s delay and `untilBack`, cancelled when the wait ends.
- **RAM:** a lease (`scanner` key, versioned set) elects one session to run one PowerShell process-table query every 30 s, writing `ram` (per-pid tree MB, free/total, Gradle daemons apart). Low = under 2 GB or 10% free; suggests the biggest idle or waiting session.
- **Views:** widget (needs-you line, overall split, usage, RAM warning) and full pane (overall, plan usage, memory, session cards). Panes poll the store only while shown.

## History (v0.4) — approved and built

Problem: the split and costs vanish when a session closes, so there is no "this week" view.

- **Storage:** daily buckets in `$.store` under `h:YYYY-MM-DD` (local date) → `{ [project]: { model, tool, you, idle, costUsd } }` (ms and API-equivalent dollars).
- **Writing:** each session keeps the time and cost it has not yet committed, and adds it to today's bucket every 60 s and at session end, with a versioned set that retries on conflict. Time crossing midnight goes to the day it is committed in (my call: simpler, at most a minute off).
- **Retention:** 35 days; the RAM-lease holder deletes older buckets (my call).
- **View:** a "History" section in the full pane: **Today** and **Last 7 days**, each with the % LLM / tools / you split, active time, API-equivalent cost, and the top 3 projects by active time. The widget is unchanged.
- **Not in scope:** charts, export, per-session (rather than per-project) history.

## Waits, pace and fixes (v0.5) — approved and built

Asked for after a review on 2026-12-07.

- **Plan tool:** the desktop app's `mcp__ccd_turn__update_plan` (`items`, `advance`, `done`, `start`) is tracked like `TodoWrite`. The app checks off the last step when the turn ends, so the card does too when the session goes idle with nothing pending.
- **Width:** lines are cut to the pane's own `bodyColumns`, not the window's `viewport.columns`.
- **Sleep:** every tick, flush and phase change checks the clock; a gap over 60 s means the machine slept, and that time is taken out of the running phase (and helper rows). A real overnight wait with the machine awake still counts as waiting on the user (my call).
- **Waits:** each card counts its stops for the user, by what it waited on (`waits.count`, `waits.kinds`); the time is the existing `spent.you`. The pane shows count, average wait and permission prompts per session and overall. History buckets gain optional `waits` and `prompts`, so older buckets still read.
- **Pace:** each card keeps a short trail of limit readings (`burn`, up to 30 per window, 6 hours). The pane merges every session's trail (the limit is the account's), drops readings from before a reset, and needs 10 minutes of rising readings. Rate is taken over the last hour of use for the 5-hour window and six hours for the weekly one. It shows `%/h` or `%/day`, then either a warning with the time the limit fills (if before the reset) or the percentage expected by the reset. The widget shows only the warning. The trail is lost when its session closes (my call: no extra shared-store writes).

## Tray app (v0.1) — asked for and built 2026-12-08

The user asked for a Windows app / tray icon with the same or more information, collapsible. This reverses the earlier "all in Claude" choice (approach A) in part: the pane and widget stay, and the tray app is a second view.

- **Split:** the add-on stays the only collector. The tray app (`tray/`, .NET 10, WPF window plus a Windows Forms tray icon) only reads the store file the engine keeps for the add-on, `~/.claude/plugins/store/follow-the-flow_*.json`, a flat JSON object of the same keys (`s:`, `h:`, `ram`). It polls every 2 s, takes the most recently written matching file, and keeps its last good reading when it catches the file half written.
- **Risk accepted (my call):** the store file's place and layout are the engine's own, not a promised interface. If an engine update moves it, the app shows "Add-on data not found"; the fix would be for the add-on to write its own snapshot file.
- **Tray light:** needs-you (orange, with a count) over a warning (red "!") over working (blue) over idle (grey). A balloon is shown once when a warning begins (memory low, or a limit set to fill before its reset). The add-on already notifies for "needs you", so the app does not.
- **Window:** a 380-wide column at the bottom right. It no longer hides on losing focus (user, 2026-12-08: "should stay on top when I move to another app, unless it's the one in the same area"). I read that as: topmost by default, but when the window in front overlaps the popup, the popup sits right behind it until a non-overlapping window is in front. The desktop and taskbar never count as overlapping. "Always on top" overrides. The window in front is watched with a foreground hook and rechecked on each refresh. Memory comes first in the popup and in the add-on's pane (same request). Sections fold and are remembered in `%LOCALAPPDATA%\FollowTheFlow\settings.json`. Session cards fold too, for the run only.
- **More than the pane:** a 35-day stacked chart, 30-day totals, per-project time and cost, per-session memory list, and a limit trail of its own (24 h, `trail.json`) merged with the sessions' trails.
- **Not built:** focusing a session from the app (no API for it), an installer, an icon file. "Start when I sign in" writes one value under the user's Run key, only when ticked.

## Left to the builder

- Wording and layout details of the History section.
- Whether to show a "this week's share of the usage limit" estimate per project (needs the cost-delta attribution idea; not yet requested).
