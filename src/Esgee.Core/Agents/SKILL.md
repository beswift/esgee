---
name: esgee
description: The user's screenshot archive across all their machines (esgee MCP tools). Use without being asked whenever they point at something visual - "this screenshot", "what I just captured", "the error I grabbed", "look at my screen", "the bug on SwiftHub" (any machine) - or when you need to see UI you changed. Fetch it yourself; never ask them to paste a screenshot.
---
<!-- esgee-managed: installed by the esgee app (tray or menu bar > Connect my agents) and replaced when it changes. Turn the toggle off to remove it. -->

# esgee: see what the user sees

The user screenshots constantly, mostly to show you something. Every capture
on every one of their machines is in esgee, OCR-indexed. Go get it.

| They say | Call |
|---|---|
| "this screenshot", "what I just captured", "see that error?" | `latest_captures` (count 1-3; covers every machine) |
| "the bug on SwiftHub", "that dialog from yesterday" | `search_captures` with words that were on screen; `machine` narrows it (`list_machines` names them) |
| "look at my screen", or you need to check UI you just changed | `take_screenshot` (`screen`, or `window` with an app/title; `region` only when they offer to drag one) |
| "I'll grab it", "hang on, screenshotting" | `wait_for_capture` (returns the capture they're about to take) |
| you made an image they should look at or paste somewhere | `show_on_shelf` (puts it on their shelf and clipboard) |

- Refs look like `MACHINE:ID`: `get_capture` returns image + screen text,
  `get_screen_text` just the text (cheap).
- In a project folder, read `.esgee/inbox.jsonl` first (one JSON line per
  capture filed there, newest last: note, window, app, machine) and the `.md`
  sidecar beside each file in `.esgee/captures/`. `project_captures` returns
  only the ones you haven't seen yet.
- `take_screenshot` / `show_on_shelf` here need esgee running on this Windows
  machine; on a Mac or Linux box they only work with `machine` = another
  machine (`list_machines` says which allow capture). If esgee isn't running,
  ask the user to start it; don't start it yourself.
- No esgee tools in this session? `esgee --latest 3` and
  `esgee --search "words"` print local file paths you can read (on a Mac:
  `/Applications/esgee.app/Contents/Helpers/esgee-node --latest 3`).
