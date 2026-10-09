---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: main
machine: alphalfa
tool: claude
agent: claude
status: in-progress
next: tag v0.3.4 and push (git push origin main v0.3.4); then answer the open questions in docs/PROJECTS.md and build the hot corner (docs/CAPTURE-ANYWHERE.md)
---

# Hotkey-loss warning, dated logs, RDP + projects designs (2026-10-05)

Full record: `docs/agent-worklogs/windows-app/2026-10-05_claude_hotkey-loss-and-designs.md`.

## State
- Committed on main 2026-10-09; **not tagged, not pushed** yet:
  - Lost hotkeys are surfaced and retried: tray badge, tooltip, a ⚠ tray-menu
    line, one notification per chord, and a 30 s retry that takes the chord
    back. Verified end to end with a dev instance (see the worklog).
  - Log lines carry the date (`yyyy-MM-dd HH:mm:ss.fff`) on Windows and Mac;
    `SystemEvents.SessionEnding` is logged.
  - New designs: `docs/CAPTURE-ANYWHERE.md`, `docs/PROJECTS.md` (includes
    the Tailcat assessment); DIRECTION.md and NOTES.md updated.
- To ship: `git tag v0.3.4`, then `git push origin main v0.3.4` (two
  commands — the Terminal panel is Windows PowerShell 5.1, no `&&`).

## What was actually wrong on alphalfa
- No crashes. Every gap in the log was a whole-PC restart (two Windows Update
  reboots, two unexpected shutdowns on 10/2), and autostart came back each
  time.
- Since the 10/2 reboot another app has held **Win+Shift+C**. The region
  chord silently did nothing — that is the "not running" feeling.
  Ctrl+Shift+S works. The holder is still unknown.

## Mac
blackbook runs the Mac app and serves the peer port, but with its own token:
it never paired. Likely discovery returns 0 candidates. See the worklog for
the log lines to check and the manual-Peers workaround. Pair Windows-shows-PIN
→ Mac-enters-PIN.

## Open questions waiting on Ben
docs/PROJECTS.md "Open questions" (folder location, note UX, clipboard,
peer sync) and docs/CAPTURE-ANYWHERE.md (hot corner default on/off).
