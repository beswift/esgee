# Integrations — triggers, agents, projects

Built 2026-11-02 on branch `integrations` (Ben: "how crazy deep and integrated
can you make this while still keeping everything super fast and simple?").
This is the user-facing guide plus the architecture notes. The designs it grew
from are [PROJECTS.md](PROJECTS.md) and [CAPTURE-ANYWHERE.md](CAPTURE-ANYWHERE.md).

The rule everything below follows: **nothing new touches the capture path.**
Filing, pushing, and agent work happen after a shot is saved, shelved, and on
the clipboard, on background tasks. The only new idle cost in the resident is
one thread parked on a named pipe and a ~12 Hz cursor poll (hot corner).

## Ways to start a capture

| Trigger | How | Works over full-screen RDP? |
|---|---|---|
| Hotkeys | Win+Shift+C / F / L / D / G (as before) | No — the remote gets the keys |
| **Hot corner** | Rest the mouse in the primary screen's bottom-right corner (~0.3 s) → Region · Screen · Last · Timer · Record strip | **Yes** |
| **Right-click menu** | Desktop or folder background → *Show more options* → **esgee ▸** | Local desktop only |
| **Start actions** | Start → type "capture region" ↵ (also: screen, last, timed, record) | — |
| **Mouse button** | Logi Options+ → button → *Open application* → `esgee Capture region` from Start (or `esgee.exe --capture region`) | **Yes** (launches a program, no keystrokes) |
| **Archive +** | The + next to search, or **Ctrl+N** in the archive | — |
| **Command line** | `esgee --capture region\|screen\|last\|timer [--wait]`, `esgee --record` | — |
| **Agents** | MCP `take_screenshot` (below) | — |

The right-click menu and Start actions are on by default for installed
copies (tray → *Right-click menu & Start actions* to turn off); the hot corner
is on by default (tray → *Hot corner*) but, since 0.3.7, **armed only while a
remote-desktop or streaming client is in front** (mstsc, msrdc, Hyper-V,
Moonlight, Parsec, RustDesk, AnyDesk, TeamViewer, VNC, Horizon, Citrix — or the
session itself is remote). Everywhere else the corner is the clock and Show
Desktop, and the strip only got in the way (alphalfa: shown 13 times, used 0).
`"HotCornerMode": "always"` in settings.json restores the old behavior;
`"HotCornerApps": ["MyClient"]` adds process names. On Windows 11 the right-click entries
live under *Show more options* (Shift+right-click goes straight there): the new
top-level menu requires a signed app package, and esgee is unsigned.

All of them are thin wrappers around one primitive: **the command channel**, a
per-session named pipe (`\\.\pipe\esgee.cmd.<session>`, current user only) into
the resident. `esgee --capture` is handled before WPF starts, so a right-click
or mouse-button capture costs ~150 ms of process start; `--wait` returns the
saved shot (`ok <id> <path>`) in ~350 ms. If esgee isn't running, the command
starts it first.

Every caller names itself with a trailing `via:<caller>` word (`capture region
wait via:mcp`), so each capture's log line and context row say who asked:
`archive window`, `command (mcp)`, `command (menu)` (right-click entries run
`--capture … --via menu`), `command (start)` (Start actions), `command (cli)`
(anything else running `esgee --capture`; pass `--via <name>` to label your
own script or Stream Deck button). The tray says `tray`, hotkeys
`hotkey <chord>`, the hot corner `hot corner`. `esgee --doctor` counts them.

## Agents (Claude Code, Codex, Claude desktop)

### MCP server

`esgee --mcp` is a stdio MCP server the agent launches on demand — zero cost
until an agent asks for something. Tools:

| Tool | What it does |
|---|---|
| `latest_captures` | Newest captures **from any of your machines** (count, machine), with images |
| `search_captures` | OCR full-text search across every machine |
| `get_capture` | One capture by ref (`MACHINE:ID`): image + local path + screen text |
| `get_screen_text` | Just the OCR text (cheap, no image) |
| `list_machines` | Reachable machines and capture counts |
| `take_screenshot` | Capture this machine now (`screen`, `last`, or `region` = ask the user to drag) |
| `list_projects` / `project_captures` | Projects, and what's new in one (defaults to the project containing the agent's working directory) |

Images are sized for vision models: a capture that fits (≤ 1568 px long edge,
≤ 2 MB) is sent as the original PNG; bigger ones are decoded straight to 1568 px
and sent as JPEG (ultrawide grabs land around 200 KB). Remote captures are
pulled into the local peer cache so every path an agent sees is a real file.

Setup — tray → **Project ▸ Copy agent setup (MCP)** copies both of these:

```
claude mcp add --scope user --transport stdio esgee -- "%LOCALAPPDATA%\esgee\current\esgee.exe" --mcp
```

```toml
# ~/.codex/config.toml
[mcp_servers.esgee]
command = 'C:\Users\<you>\AppData\Local\esgee\current\esgee.exe'
args = ["--mcp"]
```

Without MCP, the same reach is one command away:
`esgee --latest [n] [--from any|local|MACHINE]` prints the newest captures
across the mesh as local paths.

### Projects

An **active project** files every capture into a folder agents read:
`<folder>/.esgee/captures/` gets a hard link to the archive file (no extra
disk) and a markdown sidecar (title/note, time, machine, window and app at
capture time, screen text); `.esgee/inbox.jsonl` gets one line per capture.
`.esgee/` is added to the repo's `.git/info/exclude` — a local-only ignore.

- Tray → **Project ▸ New project from folder…** (or `esgee --project add <name> [folder]`).
- Pick the active project in the same menu (or `esgee --project use <name|none>`).
- Filed cards show **→ project**; hover → ✎ to add a one-line note (Enter saves,
  Esc cancels). The shelf takes focus only while you type, then hands it back.
- **Connect to Claude Code** (tray, or `esgee --project connect`) adds a
  `UserPromptSubmit` hook to the project's `.claude/settings.local.json`. On
  your next message Claude sees *"2 new captures in project unipy since your
  last message"* with paths, notes, and where they came from — no drag, no
  paste. Each Claude session gets each capture once; a fresh session sees the
  last two hours. The hook adds ~190 ms to a prompt and never blocks one.

### Projects on another machine

The thing Ben actually asked for: working on unipy on SwiftHub, spotting a
portal bug on alphalfa. Projects that live on other machines appear in the
tray's Project menu as **unipy · SWIFTHUB**. With one of those active, each
capture on alphalfa is pushed to SwiftHub (over the existing `/ingest`, with
the project named) and filed into the unipy repo there, OCR text and window
context included; the Claude Code hook in that repo announces it as *"from
ALPHALFA"*. Measured end to end on one box (a headless instance playing the
remote): 260 ms from capture to filed. A note added on the card is re-sent and
updates the far sidecar.

## Performance notes

| Thing | Cost |
|---|---|
| Command channel idle | One thread blocked in `WaitForConnection` |
| `esgee --capture screen` | ~150 ms (process start + pipe), no WPF init |
| `--capture … --wait` round trip | ~350 ms including the encode |
| Window context per capture | Two Win32 calls + a process-name lookup, < 1 ms, at hotkey time |
| Project filing | Background task after save; waits ≤ 8 s for OCR, then link + sidecar |
| Claude Code hook | ~190 ms per prompt (one indexed query); silent outside projects |
| MCP server | Separate process owned by the agent; peer discovery cached 60 s |
| Hot corner | Cursor poll every 80 ms on the dispatcher; strip built once, reused |

## Security notes

- The command pipe is `CurrentUserOnly`; another account on the machine can't
  connect. Anything running as you could already take screenshots.
- `take_screenshot` lets an agent capture your screen. MCP clients ask before
  running a tool unless you allow it; the capture also lands on your shelf, so
  it never happens invisibly.
- Project routing rides the peer token like everything else in the mesh. The
  window title and app name travel only to your own machines' projects — share
  pushes never carry them.
- The Claude Code hook writes only `.claude/settings.local.json` (Claude Code's
  uncommitted per-user file) and adds it to `.git/info/exclude`.

## Test harness knobs

- `ESGEE_INSTANCE=<name>` — side-by-side resident (own singleton and command
  pipe; its shelf stacks bottom-left so it never covers the real one).
- `ESGEE_SETTINGS=<json>` — scratch settings file.
- `ESGEE_MACHINE=<name>` — what this process calls itself on the mesh, so a
  headless `--serve` instance can play "another machine" for routing tests.

## Not built yet (next candidates)

- **Keyboard hook that outranks Remote Desktop** (CAPTURE-ANYWHERE.md option 2):
  makes the existing hotkeys work over RDP. Needs a spike.
- **Sensitive-capture rule**: local patterns (secrets, patient identifiers,
  clinical apps by window/process) that lock a capture out of sync, shares,
  agents, and project routing until released. Comes before any cloud tagging.
- **Auto-routing**: suggest the project from the window/app context now stored
  with every capture.
- **Unified**: screen-to-PACS (a capture wrapped as a DICOM secondary capture
  into a study) once the API is known.
- **Mac app** parity for the command channel, MCP, and projects (the wire
  additions are optional, so the current Mac app is unaffected).
