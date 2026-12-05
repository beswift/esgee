---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: claude/eager-almeida-71a5b2
machine: alphalfa
tool: claude
agent: claude
status: done
next: Ben reviews the PR, merges and tags v0.3.7; once HQ and SwiftHub update, run esgee --doctor --from any after the next random capture or dead drag
---

# Capture & drag diagnostics, GET /health, hot corner arming (2026-12-05)

Full record: `docs/agent-worklogs/windows-app/2026-12-05_claude_capture-drag-diagnostics.md`.
Design notes: `docs/NOTES.md` "Diagnosing random captures and dead drags";
wire format: `docs/PROTOCOL.md` "Health".

## State
- Branch pushed, PR open against main. Both projects build; every capture
  trigger, overlay outcome, drag outcome, /health (app/serve/node) and
  `--doctor --from` were driven end to end on alphalfa with isolated test
  instances. Not exercised: a drop onto an elevated window (needs UAC).
- No release tagged.

## What Ben gets
- Every capture logs `capture: <mode> via <trigger>; foreground <app>` (hotkey
  chord, tray, hot corner, archive window, agent/CLI/right-click/Start, or the
  app that put an image on the clipboard) and stores the trigger with the shot.
- Every drag logs effect, duration, and the window it ended over (with an
  elevated-target flag).
- `esgee --doctor --from any` shows each machine's hotkeys, hot corner, capture
  triggers, drag outcomes and recent problems, over the token-gated peer API.
- Hot corner pops up only while a Remote Desktop / streaming client is in
  front (`"HotCornerMode": "always"` restores the old behavior).

## Watch after release
- The answers come from machines running this build: update HQ and SwiftHub
  before expecting `--doctor --from HQ` to say anything.
- First start re-registers the right-click entries and Start actions with
  `--via menu` / `--via start` (same names; mouse-button bindings keep working).

## Decisions left to Ben
- Ctrl+Shift+S backup chord (steals Save As in editors). On alphalfa only 6
  hotkey region captures in 7 weeks and 3 cancels total — no evidence it fires
  by accident there; HQ/SwiftHub unknown.
- Overlay click-commits the window under the cursor.
