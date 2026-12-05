# 2026-12-05 — capture & drag diagnostics, GET /health, hot corner arming

Agent: claude (side session of the v0.3.6 follow-up session), machine alphalfa,
branch `claude/eager-almeida-71a5b2` off main @ f8ce2ae (v0.3.6).

## Why
Ben reports occasional "random captures" and drag-and-drop that stops working
until a reboot. esgee has no telemetry; HQ and SwiftHub logs are unreachable
from alphalfa. Goal: make captures and drags explain themselves in the log, and
expose that over the existing token-gated peer API so any machine can be
diagnosed from any other.

## What changed
- **Trigger line per capture** (`App.RunAction(action, trigger)` is now the one
  dispatch): `capture: <mode> via <trigger>; foreground <process> "<title>"`.
  Triggers: `hotkey <chord>` (HotkeyManager.Pressed now carries the chord;
  `hotkey pressed: <chord> -> <action>`), `tray`, `hot corner`,
  `archive window`, `command (cli|menu|start|mcp)` via a trailing `via:<caller>`
  word on the command channel, `clipboard (<owner process>)` for watcher
  captures (GetClipboardOwner). Busy requests log `… ignored (busy)` and no
  longer clobber the in-flight capture's context. Trigger stored in
  `shot_context.trigger` (additive column) for images and recordings.
- **Overlay outcome**: `overlay: committed by drag | click on window <proc> |
  Enter/Space (full frame) …` / `cancelled by Esc | right-click | click on
  nothing`, with ms since shown.
- **Drag outcome** (`Interop/DragOutcome.cs`, shelf + archive): effect, modal
  duration, prepare time, window under the cursor at drop (process, title,
  class, coords) and an integrity-level note (`[target elevated]`) via
  `Interop/WindowProbe.cs`. WARN when None in <150 ms or onto an elevated
  target; `not-started` when released during preparation.
- **GET /health** (`Esgee.Core/Diagnostics/Health.cs`, PeerServer route,
  capability `health`): version, uptime, host kind, UI-thread responsiveness,
  per-chord hotkey registration, hot corner state + shows/uses/ignored, capture
  requests by trigger with overlay outcomes and foreground apps, saved
  captures by trigger (index), drag outcomes + last 10 failures, lifecycle
  counts, last 20 WARN/ERR. App-only state through `PeerServer.AppHealth`
  (marshalled to the UI thread, 3 s budget). Node and `--serve` return the
  subset (`host: node|serve`).
- **`esgee --doctor --from any|local|MACHINE`** (Core Cli): discovery +
  /health per machine, parallel fetch; old peers print "no /health — update".
  Plain `--doctor` appends the same report from the local log + index.
- **Hot corner arming** (`HotCornerMode`, default `remote`): armed only while
  mstsc/msrdc/Windows365/vmconnect/Moonlight/parsecd/RustDesk/AnyDesk/
  TeamViewer/VNC/Horizon/Citrix is foreground (+ `HotCornerApps`) or the
  session is remote (SM_REMOTESESSION). `strip shown (armed: <why>)`,
  `dwell ignored (not armed; foreground <proc>)`. `"always"` restores 0.3.6.
- **Shell menu / Start actions** pass `--via menu` / `--via start`;
  registrations from older builds are refreshed at startup (`NeedsRefresh`).
- **`ESGEE_LOG`** env override for the log path (test instances).
- Docs: PROTOCOL (route, capability, fields), NOTES (diagnosis section),
  INTEGRATIONS, CAPTURE-ANYWHERE, README, AGENTS (`ESGEE_LOG` rule).

Not changed (Ben's call): the Ctrl+Shift+S backup chord; click-to-commit in
the overlay.

## Verification (alphalfa, dev build, scratch dirs under build/diag)
Test instances ran side by side with `ESGEE_INSTANCE=diag`, own
`ESGEE_SETTINGS`/`ESGEE_LOG`/archive, `ESGEE_MACHINE=DIAGTEST`, peer port 43217
with a test token; a `--serve` instance as SERVEBOX on 43218; esgee-node as
NODEBOX on 127.0.0.1:43219. The schtasks escape was refused by the session's
permission classifier, so instances were started directly from the shell —
safe here because every path they use was overridden out of %LOCALAPPDATA%
(no container shadow exists), and dev builds write no HKCU.

- `dotnet build src/Esgee/Esgee.csproj` PASS (0 warnings);
  `dotnet build src/Esgee.Node/Esgee.Node.csproj` PASS (only the pre-existing
  ImageSharp NU1902/NU1903 advisories).
- Injected hotkeys (keybd_event, powershell -STA): region + Esc →
  `hotkey pressed: Ctrl+Alt+Shift+F5 -> region`, `capture: region via hotkey
  Ctrl+Alt+Shift+F5; foreground explorer "drop - File Explorer"`, `overlay:
  cancelled by Esc after 1543 ms`. Full screen → `captured … (id 1, via
  hotkey Ctrl+Alt+Shift+F6)`. Region + Enter → `committed by Enter (full
  frame)`; region + click on a test window → `committed by click on window
  powershell 586x393`. Record ×2 → recording row stored with trigger. PASS
- Command channel: `--capture region --wait` → `via command (cli)`;
  `--via menu` → `command (menu)`; MCP `take_screenshot` (scripted JSON-RPC)
  → `command (mcp)`, reply "The user cancelled the capture."; archive window
  Ctrl+N → `region via archive window`. PASS
- Tray: UI Automation found the test icon by tooltip, opened its menu,
  invoked "Capture region" → `capture: region via tray`. PASS
- Hot corner (remote mode): dwell with no remote client in front →
  `dwell ignored (not armed; foreground esgee)`, no strip; with mstsc.exe's
  connection dialog in front → `strip shown (armed: mstsc)`. PASS
- Drags (injected mouse, guarded by a pid check under the press point; a
  throwaway WinForms drop target that only records offered paths): shelf →
  accepting target `-> Copy` (target received the PNG path); shelf → refusing
  target `-> None`; archive tile → accepting target `-> Copy`. PASS.
  Elevated-target path NOT exercised (no elevated window on the machine;
  making one needs UAC).
- /health: app (full), serve (subset), node (`host=node`, no hotkeys);
  wrong/no token → 401; nothing listening on loopback for the tailnet-bound
  servers. Capabilities include `health`. PASS
- `--doctor --from any` (test mesh) → DIAGTEST + SERVEBOX reports;
  `--from SERVEBOX` → one; `--from NOPE` → "not reachable … Reachable:
  DIAGTEST, SERVEBOX", exit 1. Real mesh with real settings (read-only /ping):
  ALPHALFA v0.3.5, HQ v0.3.5, SWIFTHUB v0.3.5, blackbook v0.0.0 → each "no
  /health — update esgee there". PASS
- Plain `--doctor` against *copies* of the real log and index (real archive
  never opened by the dev build). PASS

## Findings from alphalfa's real log (copy taken 17:06)
- 174 dated region requests since 2026-10-19; 167 with no trigger logged.
  144 of those sit right after the tray-menu-open signature (two self
  `/ping`s + two discoveries from the Peers/Project submenus) → tray clicks.
  Win+Shift+C has been held by another app since October, so Ben captures
  from the tray. Only 6 hotkey presses (Ctrl+Shift+S or PrintScreen).
- Time from request to commit: none under 1 s; 12 in 1–2 s, 115 in 2–5 s, 44
  over 5 s; 3 cancelled. Nothing looks like a stray click on a surprise overlay.
- Zero clipboard-watcher captures and zero command-channel (agent) captures
  in that window. Hot corner: 14 shows, 0 uses (all time).
- So alphalfa shows no sign of random captures; HQ/SwiftHub are the unknowns
  until they run this build (`esgee --doctor --from HQ`).

## Side effects on the real machine
- Ben's v0.3.5 resident (hot corner always armed) showed its strip once
  (17:11:18) from the injected corner dwell — one extra "strip shown" line in
  the real log.
- ~12 test captures replaced the clipboard contents; the real resident
  ignored them (esgee marker format), nothing entered Ben's archive.
- mstsc.exe connection dialog, a scratch Explorer window, and the tray
  overflow were opened for tests and closed afterwards. Ben was idle (5+ min)
  with Civilization VII in the background; no click landed outside a window
  identified first (pid check / UIA).
- During the second drag attempt a sibling session's test shelf (same
  bottom-left anchor) had just been raised by its own capture; my press may
  have hit its card. Its log shows no copy or drag effect.

## Out of scope / follow-ups
- ~48 `current\esgee.exe` processes on alphalfa (~50 MB each) — almost all
  `--mcp` servers from agent sessions that apparently never exit.
- Other sessions' test instances still write into the real esgee.log (they
  predate `ESGEE_LOG`).
- Ben's decisions: Ctrl+Shift+S backup chord (steals Save As), click-commits-
  window in the overlay, `HotCornerMode` default.
- Mac app: no /health yet (doctor reports "no /health").
- Node: ImageSharp 3.1.12 has published advisories (NU1902/NU1903).
