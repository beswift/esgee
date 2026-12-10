# Capture anywhere — Remote Desktop and keyboard-grabbing windows

Design, 2026-10-05. Status (2026-11-02): **option 1 (hot corner) built** on
branch `integrations`, on by default, plus a mouse-button route (Logi Options+
launching a Start action — no keystrokes, so RDP can't intercept it). Option 2
(keyboard hook) is still a spike; option 3 is still untested. See
[INTEGRATIONS.md](INTEGRATIONS.md). Update 2026-12: the corner is now armed
only while a remote-desktop/streaming client is in front or the session is
remote (`HotCornerMode` = `remote` default | `always`) — on alphalfa it had
popped up 13 times in a month at the clock / Show Desktop corner and was
never clicked.

## The problem

Ben's report: "when I am on remote desktop the hotkeys don't work."

- Full-screen Remote Desktop (mstsc's default "Apply Windows key
  combinations: only when using the full screen") installs its own
  low-level keyboard hook and forwards keystrokes to the remote machine.
  `RegisterHotKey` never sees the chord, so every esgee hotkey is dead
  while the RDP window has focus. The same family: the Windows App / msrdc
  (AVD, Windows 365), Hyper-V's vmconnect, VMware consoles, Citrix, Parsec,
  some games.
- The tray icon is unreachable too — the local taskbar is hidden in full
  screen. Today the only way to capture is to leave full screen first.
- Capturing itself is fine: esgee grabs local pixels, and the remote screen
  is local pixels. Only the **trigger** is broken.

So the fix is a trigger that doesn't depend on the keyboard reaching
`RegisterHotKey`. Both options below feed `CaptureController` exactly like
the hotkeys do — new capture triggers, same pipeline (AGENTS.md rule: no
side channels around save → shelf → clipboard → index).

## Option 1 — hot corner (build first: guaranteed to work)

The keyboard belongs to the remote client; the mouse cursor position never
stops being local. `GetCursorPos` keeps reporting the real position while
the RDP window has focus.

- **Trigger:** dwell ~300 ms in the bottom-right corner of any monitor.
  - *Corner* because it is an infinitely deep target — slam the mouse
    there, no aiming.
  - *Bottom-right* because that's where esgee already lives (the shelf
    stacks there, `ShelfWindow` anchors to the work area's bottom-right).
    The connection bar of full-screen RDP sits top-center, so the top edge
    is out.
  - *Dwell, never hover-to-act:* the local bottom-right is the Show Desktop
    sliver (hover is inert unless "peek" is on); in full-screen RDP it's
    the remote's corner. Dwelling without a click is harmless in both.
- **The strip:** a small glass pill slides up out of the corner with four
  buttons — Region · Screen · Last · Record. Same glass, same IconButton
  style as shelf cards.
  - `Topmost` + `NoActivate`, like the shelf: clicks land, focus stays
    with whatever had it. Re-assert `HWND_TOPMOST` on every show — the
    full-screen RDP window is itself topmost, and the most recently raised
    topmost window wins.
  - Dismisses when the cursor leaves its bounds for ~400 ms. No keyboard
    dismissal (the keyboard is the remote's).
  - Region hides the strip, then opens the normal overlay (a local
    topmost window — works over RDP today).
- **Detection:** poll `GetCursorPos` every ~60 ms on a background timer.
  Not a `WH_MOUSE_LL` hook — polling is cheap, can't stall input, and
  doesn't look like a hook to antivirus heuristics.
- **Multi-monitor:** each monitor's bottom-right counts. Inner corners
  between monitors aren't infinitely deep, but the dwell filters out a
  cursor merely passing through.
- **Settings:** `HotCorner` = `bottom-right` (default) | `bottom-left` |
  `top-left` | `top-right` | `off`; `HotCornerDwellMs` = 300. Tray menu
  toggle "Hot corner".
- **Bonus:** the same strip serves full-screen games and video, kiosk-ish
  setups, and touch/pen use — anywhere a chord is awkward.

## Option 2 — a keyboard hook that outranks the remote client (spike)

Low-level keyboard hooks are called most-recently-installed first. mstsc
installs its hook when it gets focus, which is why it wins. AutoHotkey users
beat it by reinstalling their hook *after* the RDP window activates — the
widely used `RemoteDesktop.ahk` script toggles Suspend (which recreates the
hook) whenever `TscShellContainerClass` becomes active, with a short sleep
"to make sure remote desktop's hook is in place first."

esgee would do the same, scoped tightly:

- `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` watches for a remote client
  becoming the foreground window (class names: `TscShellContainerClass`
  for mstsc, plus the Windows App / vmconnect / Citrix classes, collected
  during the spike).
- ~100 ms after such a window activates, install `WH_KEYBOARD_LL` on a
  **dedicated thread with its own message loop**. Uninstall when focus
  leaves. There is no global hook while no remote window is in front —
  esgee sees no keystrokes it doesn't need, and the AV and latency surface
  stays small.
- The hook proc matches only esgee's configured chords, tracking modifier
  state from the hook stream itself. On a match it swallows the key
  (returns 1) and posts the action name to the UI thread — the same
  strings `HotkeyManager.Pressed` raises today. Everything else goes to
  `CallNextHookEx` immediately.
- The proc must return in microseconds: Windows silently removes hooks that
  repeatedly exceed `LowLevelHooksTimeout`. Hence the dedicated thread, and
  no allocation or logging inside the proc (log from the UI side).
- **Win-key chords need a mask.** The Win key-down reaches the remote before
  esgee knows a chord is coming. If esgee then swallows the C, the remote
  sees a lone Win down/up and opens *its* Start menu. Fix: inject a dummy
  key before the Win key-up (AutoHotkey's "menu mask" trick, e.g. vk 0xE8).
  Ctrl+Shift+S doesn't have this problem.

Spike checklist (prove before shipping): mstsc full screen and windowed,
the Windows App, every configured chord. Pass criteria: the remote never
reacts to the chord, and esgee.log shows `hotkey pressed (remote hook) ->
region`. Drive it with injected `keybd_event` while an RDP session to HQ or
SwiftHub is in front, per the AGENTS.md verification bar. Ship behind
`RemoteHotkeys` (default on if the spike is clean).

Risks: antivirus heuristics around keyboard hooks; RDP client versions
behaving differently; the Windows App may grab keys differently from
mstsc.

## Option 3 — may already work for Ben's own machines (untested, zero code)

If the remote machine is one of Ben's and runs esgee (HQ, SwiftHub): chords
pressed in full-screen RDP reach the *remote* esgee. It captures the remote
screen and copies it to the remote clipboard. RDP clipboard redirection syncs
that to the local clipboard, where the local clipboard watcher picks it up and
it lands on the local shelf. Peers sync it either way. Worth a two-minute test
before building anything for own-machine sessions. It does nothing for
machines without esgee (clinic workstations, customer boxes) — Options 1 and
2 cover those.

## Rejected

- **Right-click menu on the desktop / a shell extension:** right-clicks
  inside RDP go to the remote, and the local desktop isn't visible in full
  screen anyway.
- **Mouse chords** (right-button + wheel, etc.): collide with apps,
  invisible, undiscoverable.
- **An always-on global `WH_KEYBOARD_LL`:** keystroke visibility esgee
  doesn't need, AV risk, and a latency tax on every keystroke on the
  machine — for a problem that only exists while a remote window is in
  front.

## Recommended order

1. Hot corner. Small: a poller, one glass window, four buttons, two
   settings, one tray toggle.
2. Two-minute test of Option 3 on HQ.
3. Hook spike; ship it if the checklist passes.

Related: the lost-hotkey warning (2026-10-05) — when another app takes an
esgee chord at logon, the tray badges, a notification names the fallback,
and the chord is retried every 30 s.
