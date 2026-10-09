# 2026-10-05 — claude — hotkey-loss warning, dated logs, RDP + projects designs

Machine: alphalfa. Branch: main (uncommitted at time of writing — Ben's call).

Ben asked where the project stands, reporting: the Mac never connects to the
peer network, small drag-and-drop issues, and "sometimes it is not launching
on start or crashing maybe." He wants better triggers over Remote Desktop and
a "projects" concept for feeding agents. He asked mid-session about
Tailscale's Tailcat.

## Findings (evidence, not guesses)

### "Not launching / crashing" on alphalfa
- Real install probed through the Task Scheduler escape: v0.3.3 resident
  running; the HKCU Run entry is present outside the container.
- v0.3.3 self-update worked as designed: "update v0.3.3 downloaded" →
  "quiet window: restarting into v0.3.3" → "post-update hook: v0.3.3 in
  place" → "esgee v0.3.3 up" (the hook's duplicate launch exited at the
  singleton).
- Application event log, last 35 days: no esgee crash (1000/1001/1026).
  esgee's own unhandled-exception handlers logged nothing.
- Every gap in esgee.log lines up with the whole PC going down (System log):
  Windows Update restarts 9/9 02:29 and 9/19 02:59; unexpected shutdowns
  (Kernel-Power 41 / 6008) at 10/2 11:05 and 10/2 11:55. Each time, esgee came
  back within ~1 min of the next logon (Winlogon 7001): autostart works.
- **The real bug:** from the 10/2 11:09 start on, `Win+Shift+C unavailable
  (likely claimed by another app)`. Still held by something else at probe
  time (RegisterHotKey → 1409). The only trace was that WARN line; to Ben the
  region chord just looked dead, i.e. "esgee isn't running." Couldn't
  identify the holder (no API). Ctrl+Shift+S still worked.
- The log had time-of-day only, which made all of the above a
  cross-referencing exercise.
- Curiosity, not chased: a dev instance could register PrintScreen while
  the real resident (which logged "hotkey registered: PrintScreen") was
  running. That should have failed with 1409. Either the shell owns
  PrintScreen routing differently or the resident's registration lapsed.

### Mac (blackbook, 100.105.3.5)
- `curl http://100.105.3.5:43117/ping` → 401 `{"error":"missing or wrong
  token"}` with and without alphalfa's token. So the Mac app is running and
  serving, with a different token: it was never paired into the mesh.
- alphalfa's log has never received a `/pair` from blackbook. The only
  blackbook traffic ever was one 401 /ping in August.
- Hypothesis (unverified, no SSH access): `Tailnet.nodes()` (shells out to
  `tailscale status --json`) returns nothing when run as a menu-bar app, so
  `pairWithAny` probes 0 candidates and shows "No machine is offering a PIN"
  — the same message as a real no-PIN case. Check the Mac's
  `~/Library/Application Support/esgee/esgee.log` for `tailscale CLI
  unavailable` / `pairing — probing 0 candidate(s)`. Workaround: add
  `"Peers": ["alphalfa=100.72.104.102:43117"]` to the Mac settings.json, show
  a PIN on Windows, and enter it on the Mac. The direction matters: the
  joiner adopts the host's token.

## Changes
- `src/Esgee/Capture/HotkeyManager.cs` — bindings carry a `Backup` flag;
  every unregistered chord is retried on a dispatcher timer every 30 s
  (RegisterHotKey must run on the sink window's thread). The timer runs only
  while something is missing. New `Unavailable` (non-backup chords another
  app holds), `ChordFor(action)` (first registered chord in declaration
  order, so a recovered primary displaces its backup), `RetryNow()`, and a
  `Changed` event. Logs `hotkey recovered: X -> action`.
- `src/Esgee/App.xaml.cs` — `UpdateHotkeyWarning()`: amber-dot badge on the
  tray icon (drawn from the live icon), tooltip, a first tray-menu line
  "⚠ X is in use by another app — retry now" (click = RetryNow), and one
  balloon per chord per run naming the fallback that still works. All of it
  clears on recovery. Tray chord labels are recomputed on every menu open.
  `SystemEvents.SessionEnding` now logs "windows session ending (…)" so a
  reboot and a crash no longer leave the same silent gap.
- `src/Esgee/Interop/Win32.cs` — `DestroyIcon` (the badge's HICON).
- `src/Esgee.Core/Log.cs`, `mac/Sources/App/Log.swift` — lines are now
  `yyyy-MM-dd HH:mm:ss.fff LEVEL msg` on both platforms. `--doctor`'s digest
  matches on " ERR " / " WARN " and is unaffected.
- Docs: `docs/CAPTURE-ANYWHERE.md` (new), `docs/PROJECTS.md` (new, includes
  the Tailcat assessment), `docs/DIRECTION.md` (pointer + sequencing note),
  `docs/NOTES.md` (contested hotkeys; both directions of Remote Desktop).

## Verification
- `dotnet build src/Esgee/Esgee.csproj` — PASS (0 warnings)
- `dotnet build src/Esgee.Node/Esgee.Node.csproj` — PASS
- Mac: not compiled (no Mac reachable). The change is one DateFormatter
  pattern plus a comment.
- Behavior, dev build with `ESGEE_INSTANCE=hktest*` and `ESGEE_SETTINGS=<scratch>`
  (chords Ctrl+Alt+Shift+F8..F12, scratch archive), a `powershell -STA`
  helper holding Ctrl+Alt+Shift+F9 via RegisterHotKey:
  - startup with the chord held → `WARN hotkey Ctrl+Alt+Shift+F9 unavailable
    …; retrying every 30s` + `tray: hotkey warning shown for
    Ctrl+Alt+Shift+F9`. PASS (container run, and again outside the
    container via schtasks — real esgee.log, 16:16:34)
  - helper releases → `hotkey recovered: Ctrl+Alt+Shift+F9 -> region` on the
    next 30 s tick (16:12:33 container; 16:17:34 outside; 16:38:23). PASS
  - injected Ctrl+Alt+Shift+F9 after recovery → `hotkey pressed -> region`,
    `region capture requested`; Escape closed the overlay. PASS
  - screenshots: balloon "Ctrl+Alt+Shift+F9 is in use by another app /
    Region capture still works with PrintScreen. esgee takes … back as soon
    as it's free." PASS. Amber-dot badge visible in the tray overflow while
    the chord was missing, gone after recovery. PASS. Tray menu showed the
    ⚠ line and "Capture region (PrintScreen)" while missing, and "Capture
    region (Ctrl+Alt+Shift+F9)" with no ⚠ line after recovery. PASS
  - multi-chord case (five chords lost at once) worked but read badly; the
    copy now collapses to "N esgee hotkeys are in use by other apps".
    Single-chord copy re-verified after the change.
  - `esgee --doctor` against the dated + undated mixed log: digest correct. PASS
- Not run: the `SessionEnding` log line. It needs a real logoff or reboot;
  watch for "windows session ending" in esgee.log after the next Windows
  Update restart.

## Gotchas met
- Under heavy CPU load (another workload's Python processes at 100%),
  processes launched through the schtasks escape took 20–60 s to start, and
  two PowerShell scripts run that way hung indefinitely at <1 s of CPU. A
  plain `cmd /c copy` of esgee.log worked. My first balloon "failure" was
  timing: startup took ~8 s under load and the screenshots missed the
  window. Trigger screenshots off the log line, not a fixed sleep.
- Scripts run outside the container need `-ExecutionPolicy Bypass`.
- Blind injected clicks on the tray chevron toggle it, so check the state
  with a screenshot first. One right-click landed on Ben's Chrome window
  (context menu dismissed with Escape, nothing selected).
- The dev instance's log lines from the outside-container run (16:16–16:17,
  archive root `build\hk-test\archive`) are in the real esgee.log.

## Out of scope / follow-ups
- Find what holds Win+Shift+C on alphalfa since 10/2. Once v0.3.4 ships,
  the tray will at least say so; Ctrl+Shift+S keeps working meanwhile.
- Mac pairing: confirm the discovery hypothesis from the Mac's log, then
  make the pairing error distinguish "found 0 machines" from "no machine is
  offering a PIN."
- Remaining drag-and-drop issues: Ben to say where (shelf vs archive,
  target app).
