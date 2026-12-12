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
| **Command line** | `esgee --capture region\|screen\|last\|timer [--wait]`, `esgee --capture window "<title or app>"`, `esgee --record` | — |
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
| `latest_captures` | Newest captures **from any of your machines** (count, machine), with images and the window/app each was taken over |
| `wait_for_capture` | **Blocks until the user's next capture** (any machine, or one) and returns it — the agent asks "grab the bug" and gets the image in the same turn |
| `search_captures` | Search every machine by any mix of screen text (OCR), `app`, `window` title, `since`/`until` |
| `get_capture` | One capture by ref (`MACHINE:ID`): image + local path + screen text |
| `get_screen_text` | Just the OCR text (cheap, no image) |
| `list_machines` | Reachable machines and capture counts |
| `take_screenshot` | Capture now: `screen`, `window` (one app window by title/app, even behind others), `last`, or `region` (ask the user to drag); `machine` = another machine's screen, if it allows agent capture. Agents on a Mac or Linux box (`esgee-node`) can only use `machine` |
| `show_on_shelf` | **Hand an image to the user**: a shelf card, already on their clipboard, saved in the archive — here or on another machine (from a Mac or Linux box: another machine only) |
| `list_projects` / `project_captures` | Projects, and what's new in one (defaults to the project containing the agent's working directory) |

### Two-way: asking for a capture, and handing one back

Built 2026-12-05 (Ben: "a lot more direct access to both using it and pulling
from it"). Before this, an agent could read captures but not ask for one
mid-turn, capture a particular window or another machine, filter by app or
time, or give anything back.

- **`wait_for_capture(timeout_s, machine?, since?)`** — the in-turn version
  of "take a screenshot and paste it to me". The agent says what it needs and
  calls this instead of ending its turn; the image comes back the moment it
  lands. Locally it polls the archive's `MAX(id)` four times a second (the
  resident is a different process, so there's no event to subscribe to); each
  peer gets a long-poll (`GET /recent?since=<id>&wait=25`) that the peer holds
  open until a row lands, so a capture on another machine is heard in ~200 ms
  with nothing on the wire while idle. Peers older than this get a 2 s poll.
  Agent hand-offs never count as captures, and neither do old captures a sync
  backlog delivers mid-wait (a capture must be taken after the wait began,
  ±60 s for clock drift). `since: "1m"` also accepts one the user beat the
  agent to. It sends MCP progress notifications every 10 s when the client
  asks for them, and stops at once on `notifications/cancelled` or stdin EOF.
- **`take_screenshot` `mode: "window"`** — `window` is a title or app-name
  substring (`"Chrome"`, `"powershell.exe"`, `"esgee window probe"`);
  exact app name beats exact title beats substrings, then front-most wins.
  `PrintWindow(PW_RENDERFULLCONTENT)` has DWM render the window's own
  surface: no overlay, no focus change, works while the window is covered,
  cropped to the visible frame (no invisible resize borders). Minimized
  windows are refused (restoring one would move the user's windows), as are
  windows that render as one flat color (DRM'd video) — the agent is told to
  capture the screen instead. A miss lists the open windows so the agent can
  retry; that list goes to the agent, never into esgee.log. Not
  Windows.Graphics.Capture: it draws a yellow border unless the app holds a
  capability an unpackaged app can't declare.
- **`take_screenshot` `machine: "HQ"`** — runs the capture on another
  machine (`POST /capture`). Off unless that machine's user turned on
  **tray → Peers → Let agents capture this screen**
  (`AgentRemoteCapture` in settings.json): the peer token grants *reading*;
  this is the one switch that lets it *act* on a machine. Only `screen`,
  `window`, and `last` run remotely — never anything that would open an
  overlay and wait for a person who may not be at that screen (a remote
  `last` with no stored region is refused, not turned into an overlay).
  `list_machines` shows which machines allow it.
- **`search_captures` filters** — `app` (process name, `.exe` optional),
  `window` (title substring), `since`/`until` (ISO 8601, `today`,
  `yesterday`, or `30m`/`2h`/`3d` back from now), all optional and
  combinable with the text query. Peers apply them server-side (capability
  `filters`); an older peer gets the text alone, its answer is trimmed to the
  time range here, and it's skipped — and named in the reply — when app or
  window is asked for. Listings now carry each capture's window and app.
- **`show_on_shelf(path, note?, machine?)`** — the agent capture source.
  The image (PNG, or anything WIC decodes — JPEG, GIF's first frame, BMP,
  TIFF, WebP — re-encoded to PNG) enters the normal pipeline: **save** (the MCP
  process writes it into the archive with origin `agent@MACHINE`, then tells
  the resident `show <id>` over the command pipe) → **shelf** (a card with a
  ✦ note badge that lingers 45 s, since the user didn't trigger it) →
  **clipboard** → **index** (OCR, sync). On another machine it's the ordinary
  `/ingest` with `show: true` (capability `shelf`), and that machine's
  resident runs the same shelf → clipboard → index steps. Agent hand-offs are
  never filed into the active project — the project hook would announce the
  agent's own output back to it. Non-image files are refused with a hint to
  tell the user the path instead.

Images are sized for vision models: a capture that fits (≤ 1568 px long edge,
≤ 2 MB) is sent as the original PNG; bigger ones are decoded straight to 1568 px
and sent as JPEG (ultrawide grabs land around 200 KB). Remote captures are
pulled into the local peer cache so every path an agent sees is a real file.

### Connect my agents (on by default)

Tray → **Connect my agents (Claude Code + Codex)** (Macs: the menu bar
item, see "Macs" below). Installed copies turn it on
by themselves once, on the first start of a version that has it — machines
nobody can reach to click anything get connected with the update — and say so
in one notification (only if it changed something). From then on the toggle
is yours: off sticks, through every update. Under it the tray shows
*✓ connected: Claude Code, Codex* (or the first problem; hover for detail).
What the toggle does, each piece idempotent and touching only its own slot:

| Agent | What esgee does |
|---|---|
| Claude Code | `claude mcp add --scope user --transport stdio esgee "<exe>" mcp` through Claude's own CLI (never hand-editing the big shared `~/.claude.json`). Decided by *reading* the file, so a healthy setup spawns nothing. |
| Codex | Adds or replaces the `[mcp_servers.esgee]` table in `~/.codex/config.toml`: backup beside it (`config.toml.esgee-backup-<time>`, newest 3 kept), only that table's lines change, atomic replace, TOML literal strings for Windows paths. |
| Claude Code skill | `~/.claude/skills/esgee/SKILL.md`, shipped inside the app: tells agents to call `latest_captures` / `search_captures` when you say "this screenshot", "what I just captured", "look at my screen", "the bug on SwiftHub", to use `take_screenshot` to check UI, and to read `.esgee/inbox.jsonl` + sidecars in project folders. A `SKILL.md` there without esgee's marker is yours and is left alone. |

- `<exe>` is `%LOCALAPPDATA%\esgee\current\esgee.exe`, which Velopack keeps
  stable across updates (a dev build on an installed machine registers the
  install, not itself).
- **Self-repairing:** with the toggle on, the resident re-checks 20 s after
  every start and silently puts back whatever an update, a reinstall, or
  another tool knocked out (log lines `agents:`). An existing registration
  that already launches this esgee — including the older `--mcp` spelling —
  is left exactly as it is.
- Turning the toggle off removes all three.
- Agents missing from a machine are skipped (*not on this machine*); install
  one later and the next start connects it. Claude Code needs its `claude` CLI
  (PATH, `~\.local\bin`, or an npm shim) for esgee to register it.
- From a terminal: `esgee --agents status|connect|disconnect`. `connect` and
  `disconnect` go through the running resident, so they flip the same toggle.

Copy-paste remains for other agents or by hand: tray → **Project ▸ Copy agent
setup (MCP)**. Its `claude mcp add` line uses a bare `mcp` verb on purpose —
Windows PowerShell strips a `--` separator (even quoted) before `claude` sees
it, so the familiar `-- "<exe>" --mcp` form fails there with
`unknown option '--mcp'`. esgee accepts its verbs with or without dashes.

Why the resident does this rather than a script an agent runs: on alphalfa,
agent shells live inside the Claude desktop app's MSIX file-system container
(docs/NOTES.md "Launched inside another app's container"); the resident runs
outside it, so the `claude` it spawns sees the real files.

### Linux boxes (`esgee-node mcp`)

Agents on a Linux machine with no esgee desktop (minimax) get the mesh tools
from the node binary:

```bash
esgee-node mcp --archive-root <node archive> --token-file <path to PeerToken>
esgee-node agents connect --archive-root <node archive> --token-file <path>   # registers exactly that
```

Same server as the app's — `latest_captures`, `search_captures`,
`get_capture`, `get_screen_text`, `list_machines`, images sized the same way
(ImageSharp instead of WPF) — minus `take_screenshot` (no screen) and the
project tools (projects live on desktops). Point `--archive-root` at the
archive the node serves: the mesh skips peers that report this machine's own
name, so a different, empty archive would hide the node's captures. The one
exception is a box whose node is *not* in the mesh. minimax's `--serve` node
is a test instance with its own token, so its agents use an empty archive
(`~/esgee-agents/archive`) and a copy of the mesh token
(`~/esgee-agents/mesh.token`, 0600). Keeping the test node out of the mesh
also keeps its test capture out of everyone's `list_machines`. The token
is never written to `settings.json` or to the agents' configs (`agents`
refuses a raw `--token`); `--token-file` is read at each start. `agents`
registers with Claude Code via `claude mcp add-json` (the args carry dashes)
and installs the same skill.

The server only reads: when the archive's `index.db` already exists (the
archive `--serve` writes) it is opened read-only, with no migrations. It
also takes the name this box's own esgee answers to on its tailnet address
(`/ping`), so "this machine" in `list_machines` matches what the rest of the
mesh calls it.

Without MCP, the same reach is one command away:
`esgee --latest [n] [--from any|local|MACHINE]` prints the newest captures
across the mesh as local paths.

### Macs (menu bar → Connect my agents)

The Mac app is Swift and has no MCP server of its own, so it ships the
Linux node's binary inside the bundle: `esgee.app/Contents/Helpers/esgee-node`
(self-contained osx-arm64, put there by the Xcode build; see docs/MAC.md
"Agents"). Menu bar → **Connect my agents (Claude Code + Codex)** runs
`esgee-node agents connect --json` and shows the result in the status line under
it, the same as the Windows tray: the same Core `AgentSetup` registers Claude Code
(`claude mcp add`, user scope), writes the Codex table, and installs the
skill. What agents launch is just:

```bash
/Applications/esgee.app/Contents/Helpers/esgee-node mcp
```

No flags and no token in any agent config: with no `--archive-root` /
`--token-file` the node reads the app's own `~/Library/Application
Support/esgee/settings.json` (.NET's LocalApplicationData on macOS is that
folder) for `ArchiveRoot` (`~/esgee`) and `PeerToken`, so re-pairing or
moving the archive needs no re-registration. It logs to the app's
`esgee.log` (`mcp:` / `agents:` lines).

- **Tools:** `latest_captures`, `search_captures`, `get_capture`,
  `get_screen_text`, `list_machines` over the Mac's archive plus every peer.
  No `take_screenshot` and no project tools yet (the Mac app has no command
  channel or projects).
- **Read-only** on the app's live `~/esgee/index.db`; the Swift app stays
  its only writer.
- **Name:** the node takes the name the Mac app answers to on `/ping`
  ("blackbook"). .NET's `Environment.MachineName` on a Mac is whatever the
  DHCP server called it ("Mac"); without the app it falls back to
  `scutil --get LocalHostName`.
- **Same lifecycle as Windows:** release builds turn it on once by themselves
  (`AgentsConfigured` guard); with it on, the app re-checks and repairs 20 s
  after every launch; off removes everything. Dev builds (version 0.0.0)
  never take the default — toggling one on registers *that* build's path.
- A build made without the .NET SDK has no helper; the menu item is then
  disabled with a tooltip that says so.
- **Local Network:** macOS 15 asks before a process reaches other devices on the
  network. The helper inherits that from whoever launched it: from Terminal
  or `claude` in a shell it just works (tested); spawned by the Claude
  desktop app, approve the prompt if one appears (untested).
- Terminal fallback, no MCP: `/Applications/esgee.app/Contents/Helpers/esgee-node --latest 3`.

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
| `take_screenshot` window | ~120 ms resident-side (find + PrintWindow + crop), ~190 ms MCP round trip; on another machine ~380 ms |
| `wait_for_capture` | Local: one `MAX(id)` seek every 250 ms in the agent's MCP process. Remote: one held HTTP request per peer, re-armed every 25 s; capture heard ~200 ms after it's saved |
| Peer `/recent?wait=` | Server polls `MAX(id)` every 250 ms per waiting request, ≤ 60 s each |
| Search filters | Indexed: a coarse `taken_at` string range (±14 h for offsets) prunes, then an exact `julianday()` check |

## Security notes

- The command pipe is `CurrentUserOnly`; another account on the machine can't
  connect. Anything running as you could already take screenshots.
- `take_screenshot` lets an agent capture your screen. MCP clients ask before
  running a tool unless you allow it; the capture also lands on your shelf, so
  it never happens invisibly.
- `take_screenshot` `window` captures a window the user may not be looking
  at — but it still lands on their shelf and in their archive, labelled with
  the window and app it came from.
- **Remote capture is opt-in per machine** (tray → Peers → *Let agents
  capture this screen*, off by default). The peer token alone can read
  archives and push captures, never trigger one; `/capture` answers 403 with
  the switch off and doesn't exist at all on the node or `--serve`. Remote
  requests can't open an overlay. Every remote capture is logged
  (`peers: /capture … from <ip>`) and lands on that machine's shelf.
- `show_on_shelf` puts an image on the user's clipboard (that's the point: drag
  or paste). Peers can do it too, over the same token-gated `/ingest` that
  already lets them push captures.
- Peer listings now include each capture's window title and app (capability
  `filters`). They go only to token holders — your own machines; share
  listings use their own DTO and never carry them.
- Project routing rides the peer token like everything else in the mesh. The
  window title and app name travel only to your own machines' projects — share
  pushes never carry them.
- The Claude Code hook writes only `.claude/settings.local.json` (Claude Code's
  uncommitted per-user file) and adds it to `.git/info/exclude`.
- "Connect my agents" edits other apps' config files, and is on by default
  for installed copies (dev builds and `ESGEE_INSTANCE` test residents never
  take the default). It writes only esgee's own entries (the `esgee` MCP server, the
  `[mcp_servers.esgee]` table, `skills/esgee/`), and backs up config.toml
  before every write.

## Test harness knobs

- `ESGEE_INSTANCE=<name>` — side-by-side resident (own singleton and command
  pipe; its shelf stacks bottom-left so it never covers the real one).
- `ESGEE_SETTINGS=<json>` — scratch settings file.
- `ESGEE_MACHINE=<name>` — what this process calls itself on the mesh, so a
  headless `--serve` instance can play "another machine" for routing tests.
- `USERPROFILE` / `HOME` (or `CLAUDE_CONFIG_DIR`, `CODEX_HOME`) — a scratch
  home for "Connect my agents": the `claude` and `codex` CLIs follow them too,
  so `esgee --agents connect` plus `claude mcp get esgee` / `codex mcp get
  esgee` verify the whole thing without touching real configs. `--exe <path>`
  registers a specific build.
- On a Mac, export the same scratch home plus `ESGEE_SETTINGS=<real
  home>/Library/Application Support/esgee/settings.json` (the node otherwise
  looks for settings under the scratch HOME). Then `<built
  app>/Contents/Helpers/esgee-node agents connect`, and the `claude` /
  `codex` that inherit that environment, run against the real archive and token,
  while every agent config written stays in the scratch home. The node never
  writes settings.json.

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
- **Non-image hand-offs** (`show_on_shelf` with a PDF, a log, a zip): needs a
  third `kind` across store, shelf, archive, peers, and the Mac app, which may
  reject an unknown kind. Images only for now.
- **Mac app** parity for wait/filters/shelf/capture (all capability-gated, so
  today's Mac app is simply skipped or polled the old way).
- **Mac app** parity for the command channel, local `take_screenshot`, and
  projects (the wire additions are optional, so the current Mac app is
  unaffected). The mesh MCP tools are done (bundled `esgee-node`, above).
