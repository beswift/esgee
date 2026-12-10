---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: claude/mac-clipboard-restore-dedupe
machine: alphalfa
tool: claude
agent: claude
status: done
next: Ben reviews and merges the PR, rebuilds the Mac app into /Applications, then dictates with an image on the pasteboard and checks esgee.log for "clipboard: ignoring image"
---

# Mac: Wispr Flow pasteboard restores were saved as new captures (2026-12-09)

Full record: `docs/agent-worklogs/mac-app/2026-12-09_claude_clipboard-restore-dedupe.md`.

## Cause
Wispr Flow saves the pasteboard, pastes its dictated text, and then restores
the saved contents on every insertion. When the saved contents are an image,
the restore bumps `changeCount` with the same bytes. The Mac
`ClipboardWatcher` only collapsed repeats within 3 s, so each dictation
re-archived whatever image was on the pasteboard. On blackbook, 246 of 693
captures repeat an earlier hash; 217 of those land within 2.5 s of a Wispr
paste (from Wispr's own `flow.sqlite` History), against 1 of the 447
originals. Windows fixed the same thing in August; the Mac port never got it.

## Fix (this branch)
- The watcher keeps a 64-entry known-SHA set with no time expiry. It holds
  accepted images, esgee's own pasteboard writes (hashed inside the 750 ms
  ignore window), and the 16 newest shots seeded at launch. Known images are
  dropped and logged as `clipboard: ignoring image esgee already captured
  (re-published or echoed)`.
- Built clean on blackbook with xcodebuild (scratch DerivedData). A harness
  on a private named pasteboard reproduces the bug on main and passes on the
  fix.

## Left for Ben
- Install: rebuild and replace `/Applications/esgee.app` as usual. Signing
  must happen in the GUI session, and the Screen Recording TCC pin trap
  applies (see the memory notes).
- The 246 existing duplicate rows and files on blackbook are untouched.
  Cleaning them up is a separate decision.
