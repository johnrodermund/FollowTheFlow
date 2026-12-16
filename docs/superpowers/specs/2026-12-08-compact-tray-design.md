# Compact tray popup — design

## Why

The popup shows the right things but takes too much room. The aim is the same information in less space, sessions grouped by project, and a layout the user can arrange.

## Goals

- Plan usage as two figures only: 5-hour % and weekly %. No pace text, no "would fill before reset" warnings, and the tray icon does not turn red for limits.
- Sessions grouped by project (the repository's main folder, which the add-on already writes as `project`). Each group header shows the LLM / Tools / You split of all its sessions together.
- One compact row per session: phase dot, short name, activity, step pips with the current step ringed in the session's phase colour, "done/total", context %.
- No dollar figures anywhere.
- Sections (Usage, Sessions, Memory, History) reorder by dragging their headers; the order is saved.
- The window resizes from its edges; size and position are saved.
- The add-on no longer opens its panel at every session start; `/flow` still opens it.

## Non-goals

- No change to what the add-on collects, except tokens if the engine gives them (checked during the build).
- Sections do not tear off into separate windows.

## Approaches

1. **Rework the existing WPF window (picked).** Same code base, same tests, least risk.
2. Rebuild as a WebView page: more styling freedom, but a new runtime and no gain for this size.
3. A new WPF layout written from scratch: throws away the restacking and settings work already done.

## Decisions

- Low-memory notice and red tray icon for low memory stay (not a usage warning).
- The "Open sessions" section goes; the overall split moves into the Sessions header.
- A session row folds open on click to show the current and next step in full, helpers, waits and RAM.
- The card holds no folder or title, so a row is named by its model and a number within its group (builder's call).
- Grouping and the session label are worked out in `FlowTray.Core` so they are tested.
