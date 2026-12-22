# esgee — design notes & Windows quirks

The README stays short; the reasoning and the sharp edges live here.

## Why it exists

Nothing on Windows ships the macOS-style floating-thumbnail drag-out — take a
screenshot, drag the little preview straight into another app. ShareX declined
exactly this ([ShareX#6991](https://github.com/ShareX/ShareX/issues/6991)).
The shelf is that feature, and the rest of esgee grew around it: if a capture
is worth taking it's worth saving, and if it's saved it should be findable —
hence the always-on archive and OCR index.

The design discipline: every feature is "another way to put a card on the
shelf." Capture sources (clipboard watcher, region overlay, recorder) feed one
pipeline — save → shelf → clipboard → index — and new sources can be added
without touching anything downstream.

## Architecture

Three projects since the Core/Node split (docs/SHARES.md "The node is a
Linux binary"): everything desktop-free lives in `Esgee.Core`, the WPF app
and the headless node both reference it. Build both
`src/Esgee/Esgee.csproj` and `src/Esgee.Node/Esgee.Node.csproj` to know a
Core change broke neither consumer.

```
src/Esgee.Core/          net10.0, no WPF anywhere in its closure
  Store/     PNG/MP4 on disk + SQLite/FTS5 index (thread-safe; WAL)
  Peers/     Opt-in machine-to-machine layer over Tailscale: PeerServer (the
             HTTP API), PeerClient (+ discovery + peer cache), SyncQueue
             (background push), Tailscale (NIC scan + CLI wrapper),
             PeerProtocol (DTOs), Http (shared request parser/response
             writer/bind policy for every esgee server)
  Shares/    ShareClient (browse/join/push wire half), SharePusher,
             ShareProtocol (DTOs)
  Settings / Log / Cli — shared config, the audit log, headless query verbs

src/Esgee/               the WPF app (references Core)
  Capture/   ClipboardWatcher + HotkeyManager + OverlayWindow + CaptureController
             + WindowFinder + CountdownWindow — the capture front ends
             + ScreenRecorder + RecordController + RecordingIndicatorWindow —
               the ffmpeg-backed recording front end
             + FfmpegSetup — pinned, hash-verified first-run ffmpeg download
  Ocr/       Background Windows.Media.Ocr indexer
  Ui/        ShelfWindow, ShotCard, ArchiveWindow, ShareJoinWindow, theme
  Interop/   Win32 + the OLE drag source
  Program.cs / UpdateService.cs — Velopack bootstrap + GitHub Releases self-update

src/Esgee.Node/          esgee-node, the headless peer/share server
  --serve (peer archive) / --serve-share + --share-invite (the team share
  node, docs/SHARES.md); ShareStore/ShareServer, SkiaSharp image codec;
  published self-contained linux-x64 (runs on Windows too for local tests)
```

### The search pattern

OCR runs once, at capture time, on a background queue (Windows' built-in
`Windows.Media.Ocr` — local, no network, ~100–300 ms/image). Text lands in a
SQLite **FTS5** index. Query time is therefore just an inverted-index lookup:
single-digit milliseconds at any archive size. Items that miss OCR (app was
closed, engine unavailable) are picked up by a backlog sweep on startup;
failures are marked done so a bad file can't wedge the queue.

### Recording internals

Capture is ffmpeg `gdigrab` → libx264 yuv420p 30fps `+faststart`. Stop is a
graceful `q` on ffmpeg's stdin — killing the process corrupts the MP4 (no
moov atom). Clips ≤ `GifMaxSeconds` also get a GIF via
`palettegen`/`paletteuse`. When a GIF exists it's the drag/clipboard payload
(a GIF is the thing you paste into a chat); the MP4 sits beside it. The
recording pill is excluded from capture via
`SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` — visible to you, absent
from the recording.

ffmpeg is deliberately not bundled in the app package (it would triple every
update). First press of the record hotkey offers a one-time download of a
pinned gyan.dev build, verified against a pinned SHA-256, into
`%LOCALAPPDATA%\esgee\bin\`. A copy from `winget install Gyan.FFmpeg` dropped
in that folder works too.

### Peers: protocol & security model

Everything peer-shaped is opt-in and additive. With `PeersEnabled: false`
(the default) and no `SyncTargetPeer`, esgee opens **zero sockets** and the
peer code never runs — behavior is identical to pre-peer releases.

**Security model in two sentences:** reachability is tailnet membership —
the server binds exclusively to this machine's Tailscale IPv4 (read off the
Tailscale adapter itself — the 100.64/10 address on the NIC that identifies
as Tailscale's — with `tailscale ip -4` as the fallback for userspace-
networking setups), never `0.0.0.0`, so only devices already admitted to
your WireGuard-encrypted tailnet can even connect. Authorization is a shared
secret: every request must carry the `X-Esgee-Token` header matching
`PeerToken` (generated on first enable, compared in constant time), so a
stray tailnet device without the token gets nothing but 401s. The token
grants reading and pushing captures, never triggering one: `POST /capture`
additionally needs the per-machine `AgentRemoteCapture` switch (tray → Peers →
*Let agents capture this screen*, off by default), answers 403 without it, and
can't open an overlay (docs/INTEGRATIONS.md "Two-way").

HTTPS is deliberately absent: the tailnet link is already
WireGuard-encrypted end to end, so TLS would add certificate management for
zero additional confidentiality. If no Tailscale IPv4 can be found — the
adapter is down or absent AND the CLI can't answer (not installed, logged
out) — the server simply doesn't start; it never falls back to a wider bind.

**Pairing (how the token travels):** machines exchange the token
Bluetooth-style, from the tray, so nobody edits settings.json. "Pair a new
machine…" opens a window showing a 6-digit PIN; while that window is open —
and only then — the server answers `POST /pair`, the single route that
authenticates by PIN instead of token (getting the token is its whole
point). The PIN is `RandomNumberGenerator`-uniform, compared in constant
time, single-use (the first success consumes it), dies with the window or at
the 2-minute mark, and 5 wrong guesses close the window in a
"too many attempts" state — so a guesser gets 5 tries against a keyspace of
10⁶ per human-supervised session, on a network that already requires tailnet
membership. "Pair with another machine…" discovers candidates (online
tailnet nodes + manual `Peers` entries), POSTs the PIN to each, adopts the
token from whoever accepts, saves settings, and brings the peer layer up
in-process — no restart. First use of "Pair a new machine…" on a fresh
machine auto-enables peers and mints the token. Disabling peers from the
tray closes every socket but keeps the token, so re-pairing is instant.
Neither PIN nor token values are ever logged; only outcomes are.

**The API** (HTTP/1.1 + JSON, snake_case, `proto: 2` in /ping). This section
describes what ships; [docs/PROTOCOL.md](PROTOCOL.md) is the normative
contract a second implementation writes against:

```
GET  /ping          {app, version, proto, machine, captures, capabilities}
                    Windows answers capabilities: ["peer", "record"]; a peer
                    that omits the field is proto 1 and implicitly ["peer"]
GET  /recent?n=     newest captures (metadata list); &since=<id>&wait=<s>
                    long-polls for newer rows (agents' wait_for_capture)
GET  /search?q=     FTS5 search, same quoting rules as the archive window;
                    &app= &window= &since= &until= filter (window context)
GET  /meta/{id}     one capture, including ocr_text + ocr_engine_version
GET  /thumb/{id}    pre-scaled JPEG for grid tiles
GET  /file/{id}     the original PNG/MP4; ?alt=gif / ?alt=thumb fetch a
                    recording's sibling GIF / preview frame
POST /ingest        multipart/form-data: "meta" JSON sidecar + "file" bytes
                    (+ optional "gif"/"thumb" parts for recordings)
POST /capture       {mode, window?}: an agent elsewhere takes a screenshot of
                    this machine — only while the user's "Let agents capture
                    this screen" switch is on, never region/timer
POST /pair          {pin, machine} → {token, machine}. PIN-authenticated (the
                    one tokenless route); answers only while a pairing window
                    is open on the serving machine. With NO window open the
                    route is indistinguishable from one that never existed —
                    the generic 401 "missing or wrong token" without a token,
                    the generic 404 with one — so an esgee server can't be
                    fingerprinted pre-pairing. Clients tell a missed PIN from
                    no-window by the 401 BODY ("wrong pin" appears only while
                    a window is open); PROTOCOL.md "Pairing" has the
                    normative outcome table
```

**Why a hand-rolled TcpListener responder** rather than HttpListener or
Kestrel: `HttpListener` on a non-localhost prefix requires a netsh URL ACL —
an admin step, unacceptable for a per-user app. Embedding Kestrel
(`FrameworkReference: Microsoft.AspNetCore.App`) means shipping the ASP.NET
Core framework inside every self-contained build, ballooning each full
update by tens of MB — the same reason ffmpeg isn't bundled. Eight fixed
routes serving one trusted client don't need a framework; the whole
responder (incl. a minimal multipart parser) is one file. Gotcha learned en
route: .NET's `MultipartFormDataContent` emits *unquoted* part names
(`name=meta`) while curl quotes them — the parser accepts both.

**Ingest & the versioned sidecar:** the receiver dedupes by sha256 (global,
not time-windowed — a retried push or a pull-then-sync must land exactly
once), writes the file into its own `yyyy\MM` tree, and **imports the OCR
text from the sidecar instead of re-OCRing**. `ocr_engine_version` (e.g.
`winocr/10.0.26200.0` — Windows.Media.Ocr has no version of its own, the OS
build is the honest proxy) is stored per row, so a future, better engine can
re-OCR selectively — only rows produced by older engines — instead of
blindly. A sidecar with `ocr_text: null` on an image leaves `ocr_done=0`, so
the receiver's own backlog sweep fills the hole. Rows gained two additive
columns (`origin`, `ocr_engine_version`); sync bookkeeping is a new
`sync_pushed` table — older app versions sharing the DB ignore all three.

**Push sync (SyncQueue):** the capture pipeline's only contribution is a
non-blocking channel write, so the hotkey → shelf path is untouched in every
configuration. The worker waits briefly for local OCR (so sidecars carry
text), pushes with exponential backoff when the target is offline, and a
startup sweep enqueues anything `sync_pushed` doesn't know about — captures
taken while the target was down, or before sync was enabled, catch up on
their own. Shots that *originated* at the target are skipped (no echo
loops).

**Remote browsing:** the archive window's machine switcher discovers peers
by probing `tailscale status --json` nodes for `/ping` with the token
(manual `Peers` entries — `name=host:port` or full `name=http(s)://…` URLs —
as fallback). A peer is a name plus an opaque base URL; routes are appended,
never rebuilt from host/port parts. A remote tile's thumbnail streams from
`/thumb` off the UI thread; drag-out **must** hand CF_HDROP a real file, so
remote files are materialized into `%LOCALAPPDATA%\esgee\peercache\<peer>\`
— prefetched on mouse-down and on preview, so the drag is usually instant; a
cold drag downloads inline (slower, never broken). "Pull to this PC" turns a
remote capture into a first-class local row via the same ingest path,
`origin` set to the source machine.

**Testing with one machine:** the self-peer loopback is a supported
configuration — the machine's own tailnet IP serves its real archive and
shows up in its own machine switcher. `esgee --serve --archive-root <dir>
--port <p> [--token <t>]` runs a headless receiver against a second archive
root, `esgee --check-peer [host[:port]|name]` exercises ping → recent →
cache download → CF_HDROP round-trip, and `--archive-root` works on every
CLI verb.

### Why Velopack (not MSIX/AppInstaller)

GitHub Releases is the entire update feed, delta updates come free, and —
decisive — **no package signing**. MSIX/AppInstaller requires a signed
package, which for a personal tool means installing a self-signed certificate
on every machine. Velopack needs nothing per-machine.

Two install caveats, verified the hard way: **re-running Setup.exe over an
existing install** and **uninstalling** both reset `%LOCALAPPDATA%\esgee`
entirely (settings.json and the downloaded ffmpeg included). Normal
self-updates only swap `current\` and are safe. The capture archive in
`%USERPROFILE%\esgee` survives everything.

### How an update lands (and why the app used to vanish)

The resident downloads a newer release and only *stages* it. The swap
happens when the app restarts into it itself: at the first quiet window
(input idle 10+ minutes, empty shelf, no overlay, no recording), from the
tray's "Restart now", or at the next resident start if the previous run died
before its window. `Update.exe` is never asked to apply "after we exit":
`apply --waitPid` gives up after 60 s, force-stops everything under the
install dir and applies anyway — so v0.3.1 and earlier killed themselves a
minute after every download, and with `--norestart` nothing relaunched them
(three releases of "the update didn't restart the app"). Whatever applies an
update, `Update.exe` then runs the new binary once with `--veloapp-updated`;
that hook schedules a relaunch of the stub, so a resident comes back even when
an older, still-buggy version did the killing. A duplicate launch exits at
the singleton mutex. Velopack's own "apply pending update at every launch"
default is switched off (Program.cs): it fired from `esgee --archive` (the
pinned shortcut) and from the CLI verbs agents run, and applying force-stops
the resident. The whole path is testable locally: `vpk pack` a couple
of versions with a throwaway id, install them side by side, and drive them
with `ESGEE_INSTANCE`, `ESGEE_UPDATE_SOURCE=<vpk output dir>` and
`ESGEE_UPDATE_TEST_SECONDS=5` (see the 2026-09-02 worklog).

### Why the archive isn't in Pictures

`Pictures` is frequently OneDrive-redirected, and thousands of PNGs a day
through sync is its own outage. `%USERPROFILE%\esgee` is flat, local, and
still trivially findable.

## Windows quirks

### PrintScreen routing

Windows 11 routes PrtScn to Snipping Tool by default, at shell level — below
`RegisterHotKey`, so a hotkey registration *succeeds* but never fires. To hand
PrtScn to esgee:

```powershell
Set-ItemProperty "HKCU:\Control Panel\Keyboard" PrintScreenKeyForSnippingEnabled 0
```

(same as unchecking Settings → Accessibility → Keyboard → "Use the Print
screen key to open screen capture"). The shell only re-reads this at sign-in,
so it takes effect after the next sign-out. If PrtScn ever seems dead, check
this setting first.

### Hotkey collisions

Chords are global `RegisterHotKey` registrations, so availability depends on
what the shell and other resident apps already own. `Win+Shift+S` is the
shell's own snip (its captures still reach the shelf via the clipboard
watcher). On some machines many `Win+Shift+<letter>` chords are taken, and any
chord can be changed in settings. A quick probe loop over `RegisterHotKey`
tells you what's free on a given machine.

Who wins a contested chord is decided by startup order, so a chord can be
free for weeks and then lost at one logon. On alphalfa, Win+Shift+C (the
region chord) was taken by another app from the 2026-10-02 reboot on, and the
only trace was a WARN line — which to the user looks exactly like "esgee
isn't running." So a lost chord now: badges the tray icon (amber dot), says
so in the tooltip and as the first tray-menu line (click = retry now), shows
one notification per chord per run naming the fallback that still works,
and is retried every 30 s (`HotkeyManager.RetryInterval`) until esgee takes
it back (`hotkey recovered:` in the log). The backup chords (Ctrl+Shift+S,
PrintScreen) are retried too but never warned about. There's no API that
names the app holding a chord.

### Remote desktop

Two directions, two problems:

- **esgee on the remote machine, controlled from elsewhere:** remote-control
  clients (TeamViewer et al.) don't forward Win-key chords by default.
  Enable the client's "send key combinations" option, or the Win+Shift
  hotkeys act on the local machine instead. Ctrl-based chords pass through
  regardless.
- **esgee on this machine, with a full-screen RDP window in front:** mstsc's
  low-level keyboard hook forwards everything to the remote, so no esgee
  hotkey fires and the tray is hidden. Designs for a fix are in
  [CAPTURE-ANYWHERE.md](CAPTURE-ANYWHERE.md): a hot corner first, then a
  keyboard hook that outranks the client.

### The command channel, and stdin in a WinExe

Every non-hotkey trigger (right-click menu, Start actions, mouse buttons, the
archive's +, agents) goes through one named pipe into the resident
(`CommandChannel`), and the CLI side is handled in `Program.Main` before WPF
starts so a capture launched from Explorer doesn't pay WPF's startup. Two
traps met building it: `Console.In` in a GUI-subsystem exe reads **empty**
even when stdin is redirected — read `Console.OpenStandardInput()` instead
(the MCP server and the Claude Code hook both do); and a freshly launched
test instance can briefly own the foreground through its message-only hotkey
window, so window-context tests need a real app in front.

### Launched inside another app's container

The Claude desktop app is MSIX-packaged. The Claude Code processes it starts
carry **no** package identity (`GetCurrentPackageFullName` → 15700), yet they
— and everything they spawn, including an agent's `esgee mcp` — still run
under the package's file-system virtualization: anything in
`%LOCALAPPDATA%\Packages\Claude_<id>\LocalCache\Local\esgee\` is merged
**over** the real `%LOCALAPPDATA%\esgee\`. With no such folder, those
processes read and write the real files (log appends land in the real log).
With one, they see whatever it holds.

2026-11-28, alphalfa: that folder held a whole stale install (August
`current\`, `Update.exe`, a test `settings.json` pointing at
`build\tmp\client-archive` with peers off) left by container-run testing.
Registering the MCP server (`claude mcp add` + its health check) ran esgee
through that view: the **old shadow binary** still auto-applied updates at
launch, so it applied v0.3.5, Velopack's apply **force-stopped the real
resident**, and the post-update hook relaunched a resident inside the
container — archiving to the test folder, off the mesh, until restarted by
hand. Every agent MCP server meanwhile served the test archive.

Defenses, all cheap:
- The real resident retires any shadow at startup (`ContainerShadows.Heal`,
  logged as `container shadows:`), keeping it under
  `%LOCALAPPDATA%\esgee\container-shadows\`.
- The post-update relaunch goes through `explorer.exe`, which hands it to the
  running shell — outside any container — like `StartResidentDetached`.
- A process that *does* carry a package identity never becomes the resident
  or opens the archive itself; it hands off to the shell / the resident.
- Verifying from an agent shell on Windows: assume this view. Read the real
  log via a scheduled task (`schtasks /create … /tr <a .cmd>`), and start the
  resident with `explorer.exe "<exe>"`, never as a child.

### Connecting agents (Claude Code, Codex)

The tray's "Connect my agents" (`Esgee.Core/Agents/`) replaced pasting
commands, which went wrong three ways: `--` eaten by Windows PowerShell,
`\U`/`\b` in a Windows path eaten by a shell `printf` into config.toml, and
HQ/SwiftHub never set up at all because nobody can SSH there. Choices:

- **Claude Code through its CLI, decided by reading.** `~/.claude.json` is a
  few hundred KB that every Claude Code process rewrites; only its CLI edits
  it. esgee reads `mcpServers.esgee` (shared read, retried mid-rewrite) and
  spawns `claude` only to repair, so the at-every-start check is free.
  An npm `claude.cmd` shim is resolved to the native `claude.exe` beside it
  (no cmd.exe re-parsing); the resident's logon-time PATH is topped up from
  the registry so a CLI installed since is still found.
- **No `--` when esgee spawns `claude` either**: the app's args (`mcp`) have no
  dash. The node's do (`--archive-root`), so it uses `claude mcp add-json`,
  where the whole entry is one argv element.
- **Codex by hand, surgically.** A line scanner that understands table
  headers, multi-line strings and multi-line arrays finds every line of
  `[mcp_servers.esgee]` and its subtables; nothing else changes (BOM, CRLF and
  a missing final newline survive). Shapes it won't edit around — `esgee =
  {…}` inside `[mcp_servers]`, dotted `mcp_servers.esgee.x` keys — would make
  a second table a duplicate key that stops Codex loading the file, so it
  reports them instead. Write = backup, temp file, `File.Replace`, and only if
  the bytes are still what was read (Codex rewrites its own config).
- **"Matches" ignores dashes on the verb**, so alphalfa's hand-made
  `args = ["--mcp"]` counts as connected and is never churned.
- **Scratch-home testing** works because esgee resolves homes like the agents
  do: `USERPROFILE`/`HOME` env first (`GetFolderPath` ignores them), then
  `CLAUDE_CONFIG_DIR`/`CODEX_HOME`. A CLI on a scratch home never hands
  `--agents connect` to the real resident.

### Diagnosing "random captures" and dead drags (2026-12)

esgee has no telemetry by design, so these are diagnosed from the machine's
own log, on request: `esgee --doctor` locally, or `esgee --doctor --from
any|MACHINE` over the peer API (`GET /health`, PROTOCOL.md) for HQ and
SwiftHub, whose logs are otherwise unreachable from alphalfa.

- **Every capture logs one trigger line:**
  `capture: region via hotkey Ctrl+Shift+S; foreground Code "App.xaml.cs - esgee"`.
  Triggers: `hotkey <chord>`, `tray`, `hot corner`, `archive window`,
  `command (cli|menu|start|mcp)`, `clipboard (<owner process>)` for images
  another tool put on the clipboard. A request that arrives mid-capture logs
  `… ignored (busy)`. The trigger is also stored in `shot_context.trigger`.
  Before this, 207 of alphalfa's 609 region captures logged no trigger at all
  (the tray item and the command channel called the controller directly).
- **The overlay logs how it was answered:** `overlay: committed by drag |
  click on window <process> | Enter (full frame)` or `cancelled by Esc |
  right-click | click on nothing`, with milliseconds since it appeared. A
  click turns the window under the cursor into a capture, so an overlay
  nobody asked for becomes a capture on the next click — the log now shows
  that as a trigger followed by a sub-second `click on window` commit.
- **The "foreground" part answers the Ctrl+Shift+S question.** Ctrl+Shift+S is
  registered globally as the always-alive backup region chord, which steals
  Save As from VS Code, Office and most editors. If `--doctor` shows
  `region via hotkey Ctrl+Shift+S` with `in front: Code` / `WINWORD` and
  sub-second `cancelled by Esc`, that's the culprit. The default is unchanged
  pending Ben's call.
- **Every drag logs its outcome:** `drag: shelf shot 851 -> None after 12 ms
  (prepare 3 ms); drop on WindowsTerminal "Administrator: …" (…) at x,y
  [target elevated]`. Things to look for: `None` in under 150 ms ("the OLE
  drag never really ran" — button already up, or OLE refused to start), drops
  onto elevated windows (UIPI blocks normal → elevated drops silently; WARN),
  and `not-started` (released while the payload was still being prepared).
- **Hot corner** shows log `strip shown (armed: mstsc)` and `dwell ignored (not
  armed; foreground …)`, so whether the remote-only arming is too strict or
  too loose is a count away.
- **Test instances must set `ESGEE_LOG`**, or their captures land in the real
  log and the counts above stop being Ben's (AGENTS.md).

### Clipboard save/restore tools (both platforms)

Dictation tools and clipboard managers save the clipboard, put their own
text on it, paste, then **restore** what was there. Wispr Flow does this on
every insertion. If the saved content was an image, the restore re-publishes
the same bytes as a brand-new clipboard change, seconds or hours after the
original copy. It strips private formats too, so a marker format can't spot
it. Nor can a time window: the restore lands after a dictation of any length.
Both watchers therefore drop any image whose SHA-256 is in a 64-entry known
set. The set holds every accepted image, esgee's own clipboard writes, and
the 16 newest shots seeded at launch. Entries are evicted oldest-first, never
by age. Windows got this in August 2026 ("Repeat Last Region fires when I
release Ctrl+Win" was really this). The Mac only got it in December 2026: by
then 246 of blackbook's 693 captures were restore echoes or other re-copies.
217 of them landed within 2.5 s of a Wispr paste, against 1 of the 447
first-of-their-hash captures. The drop logs `clipboard: ignoring image esgee
already captured (re-published or echoed)` on both platforms.

**A restore can come back blank (Windows, found December 2026).** Now and then
the restored "PNG" format has the right length and nothing in it: every byte
is zero. Blank bytes hash differently from the image, so the known-hash set
missed them and each was archived as a new capture. HQ had 16 in 2,431 images
(August to December). All 16 are recorded as 0x0, their SHA-256 in the index
matches the zeros on disk (so they were blank before esgee wrote them; the disk
is not involved), and all 16 are exactly as long as a good capture esgee had
saved earlier. The originals are intact. The watcher now checks for a PNG
header (`PngBytes.IsPng`). A damaged PNG as long as a known image is dropped
with `WARN clipboard: ignoring a damaged copy of an image esgee already
captured`. Any other damaged PNG falls back to the bitmap format, and is not
captured if there is none. `ShotStore.Add` refuses non-PNG bytes from any
source, before writing the file or the row. Which program blanked the buffer
on HQ is not proven; Wispr Flow's restore is the likely one.

## Known gaps

- Shelf/overlay anchor to the primary display work area; multi-monitor
  mixed-DPI is untested (developed on a single-monitor machine).
- No annotation (arrows/blur/crop-after-capture).
- No audio in recordings.
- Binaries are unsigned; SmartScreen asks for "More info → Run anyway" once.
- WPF's `InvariantGlobalization` incompatibility is documented in the csproj —
  don't re-add it.
