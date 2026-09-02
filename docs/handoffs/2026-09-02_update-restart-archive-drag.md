---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: main
machine: alphalfa
tool: claude
agent: claude
status: done
next: tag v0.3.3 and push; then confirm on each Windows machine that the resident survives the apply ("post-update hook: v0.3.3 in place" in esgee.log) and that archive drag-out works
---

# Update restart + archive drag-out (2026-09-02)

Both of Ben's standing complaints traced and fixed in one commit; details
and the full verification record are in
`docs/agent-worklogs/windows-app/2026-09-02_claude_update-restart-and-archive-drag.md`.

## What was wrong
- **Updates killed the app instead of restarting it.** Through v0.3.1 the
  resident pre-spawned `Update.exe apply --waitPid … --norestart` at download
  time; Velopack gives up waiting after 60 s, force-stops the app and applies.
  This machine was found with v0.3.2 installed and nothing running (killed
  at 08:49 today). v0.3.2 already stopped the pre-spawn but had never been
  exercised, and Velopack's default "apply pending update at every launch"
  would still fire from `esgee --archive` and the CLI verbs.
- **Archive drag-out dead since v0.3.0.** The grid is a ListBox; ListBoxItem
  steals mouse capture on click, and the v0.3.0 async drag gated on
  `panel.IsMouseCaptured` → silent cancel every time. Clicks never checked
  capture, hence "click works, drag doesn't".

## What changed
- Staged updates are applied only by the resident restarting itself: quiet
  window, tray "Restart now", or the next resident start
  (`UpdateService.ApplyPendingAtStartup`). Nothing is handed to Update.exe on
  exit. Velopack auto-apply is off. A `--veloapp-updated` hook relaunches the
  stub after any apply, so a resident comes back even when an older version
  did the killing.
- Drag gate uses the mouse button state, not capture; tiles swallow the
  bubbling click so the ListBox never captures.
- Harness knobs for a side-by-side Velopack install: `ESGEE_INSTANCE`,
  `ESGEE_UPDATE_SOURCE=<vpk output dir>`, `ESGEE_UPDATE_TEST_SECONDS=5`.

## State on this machine
- Real install v0.3.2, resident relaunched at 09:35 via the schtasks escape.
- Working tree committed on main; **not tagged, not pushed** — cutting a
  release is Ben's call (`git tag v0.3.3 && git push origin main v0.3.3`).
- Throwaway `esgee-updtest` install and `build\tmp\upd` packages removed.

## Watch after v0.3.3 ships
- alphalfa (v0.3.2): expect "update v0.3.3 downloaded" → "quiet window:
  restarting into v0.3.3" → "post-update hook: v0.3.3 in place" →
  "esgee v0.3.3 up".
- Machines still on ≤v0.3.1: they will be force-stopped one last time by
  their own pre-spawned apply; v0.3.3's hook should bring them back ~8 s
  later. Any machine currently dead from the earlier kill needs one manual
  launch first.
