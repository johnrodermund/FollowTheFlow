# Compact tray popup Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A denser tray popup: sessions grouped by project with step progress, usage as two percentages, sections you can reorder, a window you can resize, no dollar figures. The add-on no longer opens its panel by itself.

**Architecture:** Grouping and step math go in `FlowTray.Core/Calc.cs` (tested). `FlowWindow.cs` is reworked in place; `Settings.cs` gains section order and window bounds. The add-on loses one line.

**Tech Stack:** .NET 10, WPF, xUnit; the add-on is TSX run by Claude Code.

**Spec:** `docs/superpowers/specs/2026-12-08-compact-tray-design.md`

## Global Constraints

- Phase colours stay: LLM `#4C8DF6`, Tools `#2BB3A3`, You `#F29D38`, idle `#8A8F98`.
- No `$` text anywhere in the tray.
- No limit warnings (text, red icon, balloon). The low-memory notice stays.
- Section keys: `usage`, `sessions`, `memory`, `history`. Default order: sessions, usage, memory, history.

## Review Focus

- A session with no tasks: the row shows no pips and no "0/0".
- A session whose task list has no `in_progress` step: no pip is ringed.
- A long task list (20+ steps): pips must not push the row wider than the window; past 12 steps show the count only.
- A saved section order missing a key, or holding an unknown one: unknown keys dropped, missing ones appended in default order.
- A saved window position that is off every screen now (monitor unplugged): fall back to the corner.

---

### Task 1: Groups and steps in Core

**Files:** Modify `tray/FlowTray.Core/Calc.cs`; Test `tray/FlowTray.Tests/CoreTests.cs`

**Produces:**
- `public sealed record ProjectGroup(string Project, List<Card> Cards, Bucket Spent);`
- `Calc.Groups(IReadOnlyList<Card> cards, long now) -> List<ProjectGroup>`: groups with a needs-you session first, then by name (case-insensitive). Within a group, the card order given is kept. `Spent` sums `Calc.Spent`.
- `public sealed record Steps(int Done, int Total, int? Current);` and `Calc.StepsOf(Card c) -> Steps?`: null when there are no tasks. `Current` is the index of the first `in_progress` task.
- `Calc.Label(Card c, int indexInGroup) -> string`: the short model name (`claude-opus-5-5` → `Opus 5.5`, a model without the `claude-` prefix as is) plus ` #n` (n = index + 1) when the group has more than one session; the caller passes -1 for a group of one.

- [ ] Tests: `Groups_put_needs_you_first_and_sum_time`, `StepsOf_counts_and_finds_current` (including no tasks → null, no in_progress → Current null), `Label_shortens_model`.
- [ ] Run `dotnet test tray/FlowTray.Tests`: expect them to fail.
- [ ] Implement, then run again: expect all to pass.

### Task 2: No limit warnings; settings for layout

**Files:** Modify `tray/FlowTray/View.cs`, `tray/FlowTray/App.xaml.cs`, `tray/FlowTray/Settings.cs`

- [ ] `View.HasWarning => Advice is not null`. Remove `Filling` and its uses, and the fill balloons and `_fillWarned` in `App.xaml.cs`.
- [ ] `Settings`: `List<string> SectionOrder`, `double? Width, Height, Left, Top`. Add `static List<string> Calc.Order(IEnumerable<string>? saved, string[] all)` in Core, with a test `Order_drops_unknown_and_appends_missing`.
- [ ] Build: `dotnet build tray/FlowTray.slnx`, with no errors.

### Task 3: Compact window

**Files:** Modify `tray/FlowTray/FlowWindow.cs`

- [ ] Header: title, a headline when someone needs you, then `5h 42%` and `Wk 18%`, each with a 40px bar, on one line; Always on top as a pin glyph button, ✕. Font size 11 for the window, with 6px margins instead of 12.
- [ ] Sessions section: a header showing the overall split. Per `ProjectGroup`, an Expander whose header holds the name, `(n)`, the split as `LLM a% · Tools b% · You c%` and a 4px split bar. Per card, one line: phase dot · `Calc.Label` · activity (trimmed) · pips (8px circles, done filled with `Ink.Tool`, pending as a track, current ringed 2px in `Ink.Of(c.Phase)`; count only past 12) · `d/t` · `ctx n%`. Clicking the line toggles a detail panel: Now / Next step text, helpers, waits, RAM, model, time in the phase.
- [ ] Remove the Usage pace lines, the Totals section and every `Fmt.Usd` use (History rows, tooltips, the History summary).
- [ ] Section headers drag to reorder: mouse down on a header plus a move past `SystemParameters.MinimumVerticalDragDistance` starts `DragDrop`. Dropping on another section inserts above it. The order is saved to `Settings.SectionOrder` and applied with `Calc.Order`.
- [ ] Resizable: `ResizeMode = CanResizeWithGrip`, a `WindowChrome` with a 6px resize border, no `SizeToContent` once the user resizes (keep `SizeToContent.Height` until then). Save the bounds on `SizeChanged` / `LocationChanged` after a drag. Restore them at start if they intersect a screen's work area. A double click on the header clears the saved position and goes back to the corner.
- [ ] Remove the fixed `Inner` width: headers stretch with the window.
- [ ] Check: `FlowTray.exe --snapshot` against a sample store with 2 projects and 3 sessions, then look at the picture.

### Task 4: Add-on stops opening its panel

**Files:** Modify `follow-the-flow/hooks/register.tsx:528`, `follow-the-flow/.claude-plugin/plugin.json`

- [ ] Delete the `$.ui.open({ ... placement: 'widget' })` line in `session.start`. Bump the version to `0.5.3`.
- [ ] Check whether `session.measure` carries token counts (plugin-authoring docs). If it does, add `contextTokens?: number` to the card and to the tray's `Card`, and show `ctx n% · 54k`.
- [ ] Run `claude plugin test follow-the-flow`, then update the marketplace and the installed plugin.

### Task 5: Docs and pictures

- [ ] Update the README tray and add-on bullets (no widget at start, drag/resize, grouped sessions, no pace warnings). Redraw `docs/images/tray-*.png` with `--snapshot` from sample data.
