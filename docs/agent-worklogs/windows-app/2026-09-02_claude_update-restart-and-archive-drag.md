# 2026-09-02 — claude — update restart + archive drag-out

Machine: alphalfa. Branch: main. Two field reports from Ben:
1. "On update, the app does not restart itself."
2. "For the past few versions, drag-and-drop out of the archive window is
   broken" (shelf drag still works).

## Findings

### Update restart
- Real install probed via the Task Scheduler escape (build\probe.cmd):
  `current\` at v0.3.2, **no esgee process running**. esgee.log ends
  08:48:05 "update v0.3.2 downloaded; applies on next restart", `current\`
  rewritten 08:49 — the v0.3.1 resident pre-spawned `Update.exe apply
  --waitPid` with restart:false, which gave up after 60 s, force-stopped the
  resident and applied. Nothing relaunched it. Same mechanism as the
  2026-09-01 incident that commit 5ce5dfb describes; v0.3.2 carries that fix
  but had never been exercised.
- Velopack's `VelopackApp.Run()` defaults to **auto-apply on every launch**
  (`SetAutoApplyOnStartup` = true). With a package staged by the resident,
  `esgee --archive` (the pinned taskbar shortcut) and any CLI verb an agent
  runs would apply it and force-stop the resident too.
- Relaunched the real resident (v0.3.2) at 09:35 via the escape.

### Archive drag
- The results grid is a WPF `ListBox`. `ListBoxItem`'s click handling calls
  `Mouse.Capture(listBox, SubTree)`, taking capture away from the tile
  panel that captured it in `PreviewMouseLeftButtonDown`. The v0.3.0 async
  rewrite (4803149) gated the drag on `panel.IsMouseCaptured` after the
  payload prepared, so every drag returned silently. Clicks never checked
  capture, so click-to-preview kept working — exactly the report.
  Proven live: diagnostic log line "archive: mouse capture moved to ListBox
  during drag preparation" on an injected drag.

## Changes
- `src/Esgee/Ui/ArchiveWindow.xaml.cs` — drag gate no longer depends on
  capture ownership (button state is the truth; a stolen capture logs a
  WARN and drags anyway); the tile swallows the bubbling
  `MouseLeftButtonDown` so the ListBox never takes capture.
- `src/Esgee/UpdateService.cs` — never hands a staged update to Update.exe
  on exit (`ApplyStagedOnExit` removed). New `ApplyPendingAtStartup()`
  (resident only, after the singleton) finishes a download the previous run
  never restarted into. New `RelaunchAfterUpdate()` = Velopack
  `--veloapp-updated` hook: schedules `cmd /c ping … & start "" <stub>` so a
  resident comes back whichever version applied the update (duplicates exit
  at the singleton). Harness knobs `ESGEE_UPDATE_SOURCE` (vpk output dir)
  and `ESGEE_UPDATE_TEST_SECONDS` (first check / quiet poll / idle→0).
- `src/Esgee/Program.cs` — `SetAutoApplyOnStartup(false)` + hook wiring.
- `src/Esgee/App.xaml.cs` — `ESGEE_INSTANCE` singleton suffix (harness),
  startup pending-apply call, idle threshold from `UpdateService.QuietIdle`,
  dialog/comment wording, OnExit no longer touches updates.
- `docs/NOTES.md` — "How an update lands" section.

## Verification

Build: `dotnet build src/Esgee/Esgee.csproj` PASS, `dotnet build
src/Esgee.Node/Esgee.Node.csproj` PASS.

Archive drag (dev build, `esgee --archive`, injected `mouse_event` drag via
scratch `drag.ps1` into a WinForms `AllowDrop` form logging to a file):
- gate removed, no click swallow: WARN "capture moved to ListBox … dragging
  anyway" + DROP received (FileDrop, PNG, Bitmap) — cause confirmed. PASS
- with the click swallow: no WARN, DROP received with all formats. PASS
- injected click on a tile still opens the preview lightbox. PASS

Update path (side-by-side Velopack install: `vpk pack -u esgee-updtest`
0.0.1/0.0.2/0.0.3 from this tree, `Setup.exe --silent --installto <scratch>`,
env `ESGEE_INSTANCE=updtest ESGEE_SETTINGS=<scratch> ESGEE_UPDATE_SOURCE=<rel
dir> ESGEE_UPDATE_TEST_SECONDS=5`, evidence in the container-view esgee.log):
1. quiet window: v0.0.1 up → 0.0.2 downloaded → "quiet window: restarting"
   → hook → "esgee v0.0.2 up" 17 s after launch; the hook's delayed relaunch
   logged "another instance is already running; exiting". PASS
2. old-version kill: `Update.exe apply --silent --norestart --package
   0.0.3` force-stopped the v0.0.2 resident; hook fired; "esgee v0.0.3 up"
   8 s later with no other launcher involved. PASS
3. died after download: resident killed 0.2 s after "downloaded"; next stub
   launch logged "update v0.0.2 was downloaded but never applied; applying
   now" → hook → v0.0.2 up. PASS
4. `esgee --archive` launched with that pending package: window opened as
   v0.0.1, `current\` untouched, no hook. PASS

Not run: the real install can only exercise this once v0.3.3 exists on
GitHub Releases. The v0.3.2 resident on this machine will stage v0.3.3 and
restart at its quiet window; other machines still on ≤v0.3.1 will be
force-stopped once more by their own pre-spawned apply, and v0.3.3's hook
should bring them back — watch for "post-update hook: v0.3.3 in place".

## Decisions
- Kept `ApplyPendingAtStartup` even though Velopack could do it, because
  Velopack's version fires from every launch mode; ours runs only in the
  resident once it holds the singleton.
- Relauncher is `cmd.exe` + `ping` sleep rather than PowerShell: no
  execution-policy/AV surface, and `timeout` refuses to run without a
  console stdin.
- A staged update is no longer applied when the user quits: quit means
  quit; the next resident start finishes it.

## Gotchas met
- `vpk pack` into an existing output dir rebuilds Setup.exe for the newest
  version there; pack the "old" version into its own dir to get its installer.
- `Setup.exe --silent` does not launch the app and returns before the
  install finishes when run with `&` from PowerShell — `-PassThru` +
  `WaitForExit`, then launch the stub yourself.
- `Start-Process -Wait` on Update.exe waits for the whole descendant tree,
  i.e. for the relaunched resident — looks like a hang.
- A Bash heredoc wrote `C:\Users` (single backslash) into the harness
  settings.json; the app fell back to defaults (real archive root) and
  saved them. Write harness JSON from PowerShell and validate it.

## Out of scope / follow-ups
- A pending update applied while an `esgee --archive` window is open still
  force-stops that window (Velopack stops everything under the install
  dir); only the resident is relaunched.
- The fleet's other Windows machines need one manual relaunch if they are
  currently dead from the v0.3.1-era kill (check `Get-Process esgee`).
