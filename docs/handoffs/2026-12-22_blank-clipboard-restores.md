---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: claude/nervous-satoshi-f7dad1
machine: alphalfa
tool: claude
agent: claude
status: done
next: Ben reviews the PR, merges and tags the next version; HQ gets the fix with that update
---

# Zero-filled captures on HQ are blank clipboard restores (2026-12-22)

Full record: `docs/agent-worklogs/windows-app/2026-12-22_claude_blank-clipboard-restores.md`.
Design notes: `docs/NOTES.md` "Clipboard save/restore tools".

## State
- 16 of HQ's 2,457 captures are all zeros. No image was lost: each is a blank
  copy of an earlier capture that is still intact. HQ's disk is not the cause.
- Fixed on the branch: the clipboard watcher drops or repairs damaged PNGs and
  logs a WARN; `ShotStore.Add` refuses non-PNG bytes. No release tagged.

## After HQ updates
- `esgee --doctor --from HQ`: a `clipboard: ignoring a damaged copy …` WARN
  means it happened again and was caught. New 0x0 captures should not appear.

## Open
- Which program on HQ blanks the buffer is not proven (Wispr Flow likely).
- HQ's 16 blank rows are still in its archive: 560, 624, 728, 730, 732, 900,
  1023, 2284, 2287, 2307, 2371, 2383, 2390, 2429, 2433, 2438. Deleting them is
  Ben's call. Id 1069's file is missing; cause unknown.
