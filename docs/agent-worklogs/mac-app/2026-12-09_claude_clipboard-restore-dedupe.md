# 2026-12-09 — claude — Mac clipboard watcher re-ingests Wispr Flow restores

Machine: alphalfa, working on blackbook (`ssh ben@100.105.3.5`) read-only.
Branch: `claude/mac-clipboard-restore-dedupe` (off main @ f8ce2ae).

## Ask
While PR beswift/esgee#7 was adding Mac MCP access, another session saw
captures 690–693 on blackbook: byte-identical, sha `903C0AFE…`, 1712x1260,
2026-12-09 around 12:52. The task was to find which Mac capture path saved
them and why, and to fix it.

## Findings
- **It is systemic, not four rows.** The 903C0AFE group is 11 rows
  (683–693, Dec 8 23:31 → Dec 9 12:52). Across blackbook's archive, 693
  shots have only 447 distinct hashes, so **246 rows repeat an earlier
  hash**.
- **Path: `ClipboardWatcher.poll()`.** No `capture requested` or `hotkey
  pressed` line precedes any of them; the hotkey flows always log one first.
  Every `taken_at` sits on the 500 ms poll phase (.305/.306/.304/.804).
- **Source: Wispr Flow's save → text → ⌘V → restore cycle.** Wispr's
  `~/Library/Application Support/Wispr Flow/flow.sqlite` `History` table
  (read-only; only timestamp/duration/e2eLatency/app, no text read) has 11
  dictations into Claude desktop in that window. Paste moment =
  `timestamp + duration + e2eLatency`. Every one is followed 0.62–1.24 s
  later by a re-ingest of 903C0AFE: ten new rows (684–693), plus one at
  23:31:30.272 that ShotStore's 10 s sha window absorbed (`deduplicated
  identical capture (echo of shot 683)`, log line 3192). Archive-wide,
  **217 of the 246 repeats land within 2.5 s after a Wispr paste, against
  1 of the 447 first-of-their-hash shots.** The other 29 repeats have no
  Wispr dictation or Command-mode entry nearby. Most come days or weeks after
  the previous copy, so they look like deliberate re-copies of old images.
  They stay unattributed.
- **Why esgee let them through:** the watcher's only content guard was
  `lastHash` within 3 s, and ShotStore's is the same sha within 10 s. A
  restore lands after a whole dictation, which is seconds to minutes. This
  is the exact bug Windows fixed on 2026-08-18 with a no-expiry known-hash
  set; the Mac port never got it.

## Change
- `mac/Sources/Capture/ClipboardWatcher.swift`: replaced the 3 s `lastHash`
  window with a 64-entry known-SHA set, evicted oldest-first with no time
  expiry (same as the Windows `KnownHashCapacity`). Accepted images are noted.
  So is esgee's own write: a change inside the 750 ms `ignoreNextChange`
  window hashes the raw `.png` bytes, which are the shot's file bytes, so the
  hash equals `shot.sha256`. That covers hotkey captures, shelf copies and
  archive copies of peer shots with no hook-signature change. A known image
  logs `clipboard: ignoring image esgee already captured (re-published or
  echoed)`, the same line as Windows. `init(pasteboard:)` defaults to
  `.general` and is injectable only for the harness.
- `mac/Sources/App/AppDelegate.swift`: seed the set from
  `store.recent(limit: 16)` (non-video, oldest first) at launch, like
  `App.xaml.cs`.
- `mac/SPEC.md` ClipboardWatcher contract, `docs/NOTES.md` new section
  "Clipboard save/restore tools (both platforms)".

## Decisions
- Kept ShotStore's 10 s sha window as defense in depth.
- Did not change `beforePasteboardWrite: () -> Void` into a sha-carrying
  hook (8 call sites in 4 files). Hashing in the ignore window covers the
  same writes in one file.
- FIFO like Windows, not refresh-on-hit. Once a newer image is copied,
  Wispr can only restore that newer image, so an old entry can't come back
  after 64 newer captures.
- A deliberate re-copy of an image still in the set is dropped too (Windows
  parity). It is already in the archive.

## Out of scope / follow-ups
- The 246 existing duplicate rows and files on blackbook are untouched. The
  live index was never written. A cleanup is Ben's call.
- `poll()` still decodes the pasteboard image (NSBitmapImageRep, for the
  pixel size) on the main actor. This predates the change.
- The fix ships only when Ben rebuilds and replaces `/Applications/esgee.app`.
  That was not done here (off limits).

## Verification
- Evidence queries: `sqlite3 -readonly ~/esgee/index.db` (dup groups,
  903C0AFE rows) and the same DB with Wispr's `flow.sqlite` attached as
  `file:…?mode=ro` for the correlation. PASS (numbers above).
- Harness on blackbook (`/tmp/esgee-dedupe/harness`, not committed): the
  real `ClipboardWatcher.swift` plus a stub `Log`, compiled with `swiftc
  -swift-version 6`, driving a **private named NSPasteboard** so the running
  esgee never saw it. Script: a launch-time image, a Shottr copy, Wispr-style
  save/text/restore 3.5 s later (twice), an esgee own copy then its restore,
  a new image, a second publish bump, and eviction after 64 entries.
  - origin/main watcher (sed-pointed at the private pasteboard): captures
    `S, A, A, A, B, C`. The bug reproduces: both restores of A, the restore
    of esgee's own copy B, and the restore of the pre-launch image all
    became captures.
  - fix: captures `A, C, A` (the last A comes after eviction), 5 `ignoring`
    log lines. **PASS**
  - The live archive stayed at max id 693 and esgee.log got no new lines
    during the runs.
- Full app build on blackbook (Xcode 26.3). This was a scratch copy of
  `~/code/esgee/mac` (main @ f8ce2ae, with its generated `Resources/`) plus
  the two changed Swift files; a byte check showed only those two differ.
  Command: `xcodebuild -project esgee.xcodeproj -scheme esgee -configuration
  Debug -derivedDataPath /tmp/esgee-dedupe/dd CODE_SIGNING_ALLOWED=NO build`
  → `** BUILD SUCCEEDED **`, 0 warnings or errors in the changed files (the
  existing warnings are elsewhere). **PASS**. The product stays in
  `/tmp/esgee-dedupe/dd`, and `/Applications/esgee.app` was untouched (Nov
  28 binary).
- Not run: the fixed app against the real `.general` pasteboard with Wispr
  Flow. That would mean replacing or stopping Ben's running esgee, which was
  off limits. After Ben installs it, confirm by dictating with an image on
  the pasteboard: esgee.log should show `clipboard: ignoring image esgee
  already captured`, and no new `captured` line should appear.
