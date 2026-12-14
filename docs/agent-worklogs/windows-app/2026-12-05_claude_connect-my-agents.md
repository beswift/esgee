# 2026-12-05 — claude — "Connect my agents" (distribution of esgee's MCP tools)

Side session started from the 2026-12-05 agent-access session. Goal: "my
agents can use esgee" true on every machine without Ben pasting commands
(HQ/SwiftHub have no SSH; v0.3.5's pasted `--` form failed in PowerShell, so
they were likely never set up).

Branch `claude/optimistic-joliot-51e226`, stacked on `container-shadows`
(v0.3.6, PR #3 — not yet on main; it carries the shell-safe `mcp` verb and
ContainerShadows.Heal this work leans on).

## Files

- `src/Esgee.Core/Agents/AgentSetup.cs` (new) — AgentTarget / AgentPaths /
  AgentReport; Connect / Disconnect / Status for Claude Code (via `claude`
  CLI, decided by reading `~/.claude.json`), Codex (config.toml table), skill.
- `src/Esgee.Core/Agents/CodexToml.cs` (new) — line scanner that owns only
  `[mcp_servers.esgee]` (+ subtables); literal strings for paths.
- `src/Esgee.Core/Agents/SKILL.md` (new, EmbeddedResource `esgee.SKILL.md`).
- `src/Esgee.Core/Settings.cs` — `AgentsConnected` (default false).
- `src/Esgee/AgentLink.cs` (new) — target exe (installed `current\esgee.exe`
  if present) + tray summary text.
- `src/Esgee/App.xaml.cs` — tray toggle + status line, startup repair (20 s
  after start), `agents connect|disconnect` command-channel verb, Copy agent
  setup now emits the same Codex block (`args = ['mcp']`).
- `src/Esgee/CommandCli.cs` — `esgee --agents [status|connect|disconnect] [--exe]`;
  connect/disconnect route through the resident only when the CLI's home is
  the real profile (or an ESGEE_INSTANCE test resident).
- `src/Esgee/CommandChannel.cs` — grammar doc.
- `src/Esgee.Node/Program.cs` — `esgee-node mcp`, `esgee-node agents`.
- `src/Esgee.Node/ImageSharpAgentImageEncoder.cs` (new).
- Docs: INTEGRATIONS.md (Connect my agents, Linux boxes, knobs, security),
  README, AGENTS.md, NOTES.md ("Connecting agents").

## Decisions

- Toggle was first shipped off by default; Ben then asked for **default-on
  for installed copies**: a one-time default guarded by `AgentsConfigured`
  (same pattern as AutostartConfigured / ShellMenuConfigured), skipped for
  dev builds and ESGEE_INSTANCE test residents; any use of the toggle sets
  the guard so "off" sticks. The first defaulted run shows one notification,
  only if it changed something.
- Existing registrations that launch the same exe count as connected even
  with the old `--mcp` spelling — alphalfa's hand-made configs are not churned.
- App registration uses `claude mcp add … esgee "<exe>" mcp` (no `--`);
  node registration (dashed args) uses `claude mcp add-json`.
- Startup repair also runs in ESGEE_INSTANCE test residents: safe because the
  target is always the real install path when one exists, and it only runs if
  that instance's own settings opted in.
- Startup repair never shows a balloon; clicks do.
- Node MCP: no take_screenshot, no project tools; `agents` refuses `--token`
  (token would land in plain text in two configs) — `--token-file` only.

## Verification (alphalfa, all against scratch homes under build/agents-test)

- `dotnet build src/Esgee/Esgee.csproj` — PASS (0 warnings)
- `dotnet build src/Esgee.Node/Esgee.Node.csproj` — PASS (only the
  pre-existing ImageSharp 3.1.12 NU1902/NU1903 advisories)
- `esgee agents status|connect` on an empty scratch home (real `claude`
  2.1.321 CLI, `codex` 0.171.0 on PATH) — PASS: Claude registered via
  `claude.exe mcp add` (npm shim resolved to native exe), config.toml created,
  skill written. Second/third connect: no changes, no CLI spawn — PASS.
- `codex mcp list` / `codex mcp get esgee` with CODEX_HOME=scratch — PASS:
  path `C:\Users\bswif\AppData\...` read back intact.
- Temp copy of Ben's real config.toml (`args = ["--mcp"]`) — PASS: reported
  connected, file byte-identical, no backup.
- Stale block + multi-line args + `[mcp_servers.esgee.env]` subtable + a
  later table containing `"[not a header]"` and a `"""[mcp_servers.esgee]"""`
  multi-line string — PASS: only the esgee lines replaced, backup written.
- Disconnect — PASS: exactly the 4 block lines removed; Claude entry removed
  via CLI; managed skill deleted. Connect→disconnect round trip on a small
  file is byte-identical — PASS.
- Unsupported shapes (`[mcp_servers] esgee = {…}`, root `mcp_servers.esgee.x`)
  — PASS: reported "foreign", file untouched.
- BOM + CRLF + `[ mcp_servers . "esgee" ]` + basic-string path + no final
  newline — PASS: all preserved, codex parses the result.
- Claude stale entry → `mcp remove` + `mcp add` — PASS. Hand-written
  SKILL.md (no marker) left alone on connect and disconnect — PASS.
- `claude mcp get esgee` (scratch home, dev build via `--exe`) — PASS
  "✔ Connected" (initialize from claude-code in esgee.log).
- `esgee-node mcp --archive-root C:\Users\bswif\esgee` raw JSON-RPC — PASS:
  5 tools (no take_screenshot), latest_captures with PNG images,
  list_machines reached HQ/blackbook/SWIFTHUB, get_capture of a 2060x1162
  capture → 1568x884 JPEG (ImageSharp encoder); unknown args → exit 2.
- `esgee-node agents connect --archive-root …` — PASS: add-json entry,
  Codex args array, idempotent rerun 0 changes; `claude mcp get esgee`
  "✔ Connected"; `--token` refused.
- Test resident (ESGEE_INSTANCE=agentstest, scratch settings with
  AgentsConnected=true, scratch home with a stale config.toml) — PASS: startup
  repair at +20 s registered Claude, repaired Codex with backup, wrote skill,
  logged `agents: tray shows "✓ connected: Claude Code, Codex"`. Then
  `ESGEE_INSTANCE=agentstest esgee --agents disconnect|connect` through the
  pipe — PASS, settings.json AgentsConnected flipped false/true. Instance
  stopped afterwards.
- Scratch-home CLI without ESGEE_INSTANCE never reached the real resident
  (no `command channel: agents` line) — PASS. Real `~/.codex/config.toml`
  (mtime 2026-11-28), `~/.claude.json` esgee entry and `~/.claude/skills`
  unchanged — PASS.
- Default-on follow-up: `dotnet build` both — PASS (0 warnings in the app).
  Test resident (dev build, settings without Agents* keys) — PASS: no default
  applied (dev builds aren't managed installs); `--agents connect` through its
  pipe wrote `AgentsConnected: true` + `AgentsConfigured: true`.
- Not run: the installed-copy default itself (needs a Velopack-managed
  install; the block mirrors the AutostartConfigured default).
- Not run: the tray click itself and the balloon (would need driving Ben's
  desktop; the click handler is one line into the same SetAgentsConnected the
  pipe test exercised). Symlinked config.toml edit-through (symlink creation
  needs admin here). Linux build of esgee-node mcp (Windows build of the same
  code only). HQ/SwiftHub — needs a release.

## Out of scope / noticed

- ~46 `esgee.exe mcp` processes on alphalfa (11/28 onward), checked at Ben's
  request (machine pinned near 100% CPU). Not orphans: every one has a live
  `claude.exe` parent (76 claude processes, ~20 GB). ~25 CPU-seconds each over
  a week, ~0% in a 5 s sample, ~50 MB each. Left running — killing them only
  breaks esgee in those sessions. The CPU was 74 python processes (~69% of 32
  cores; modelBenchmark `magnolia_dr_holdout_compare.py grade` alone ~4-5
  cores, plus other sessions' unittest/pytest runs and GPU job workers) and
  Civ VII (~13%).
- SixLabors.ImageSharp 3.1.12 has known advisories (pre-existing; the node
  now also decodes captures for agents) — bump it.

## v0.3.7 integration (2026-12-10, on Ben's "merge them all and tag v0.3.7")

Merged into `main` with merge commits, in order: #3 container-shadows, #4
this branch, #5 agent two-way, #6 diagnostics, #7 Mac MCP (stacked on #4),
#8 Mac clipboard-restore dedupe. Conflicts and what was decided:

- **#5 vs #4 (node).** #5 added `IAgentImageEncoder.ToPng` and renamed the
  McpServer `capture` parameter to `resident`. The node got a real ImageSharp
  `ToPng` (PNG passes through byte-for-byte, else upright + re-encode), since
  #5's `show_on_shelf` and `take_screenshot` with `machine` = another machine
  work from a node through the mesh. Docs and usage text no longer say a node
  has "no take_screenshot"; they say it only reaches other machines.
- **#6 vs #5 (command channel).** #6 tags every capture with `via:<caller>`
  and routes all of them through `RunAction(action, trigger)`; #5 added
  `capture window <title>`, `show`, and a non-interactive remote "last".
  Merged grammar: `capture window [wait] [via:<caller>] <escaped title>`; the
  parser drops `wait` / `via:` words before joining the target (an escaped
  target can't start with `via:`). Window captures log the same one-line
  trigger as RunAction but with the grabbed window as context. `RunAction`
  gained `interactiveLast` for remote "last". Remote captures log
  `via remote agent (<peer>)`; MCP capture lines carry `via:mcp` (added in
  McpServer, so the trigger is right whoever hosts it). The CLI's `--via`
  value is reduced to letters, digits and `-` so it stays one word.
  PeerServer capabilities = base `["peer","record","projects","health",
  "wait","filters"]` (+ shelf / capture from the desk); PROTOCOL.md updated.
- **#7 vs #5 (Mac, read-only index).** #7 opens the Swift app's index
  read-only; #5's listings and app/window filters join `shot_context`, which
  only the C# migrations create. Result before the fix: `latest_captures`
  and `search_captures` on a Mac failed with "no such table: shot_context".
  Fix: a read-only ShotStore creates an empty TEMP `shot_context` when main
  has none (memory only, can't shadow real rows).
- Docs: README agent bullet, AGENTS.md verbs, NOTES.md sections and
  INTEGRATIONS.md tool table combined from both sides; the skill now maps
  "I'll grab it" to `wait_for_capture` and agent images to `show_on_shelf`.

Verification:
- `dotnet build` app and node after every merge — PASS (0 C# warnings; the
  ImageSharp NU190x advisories remain).
- Test resident (ESGEE_INSTANCE=v037, scratch settings/archive/log, peers and
  agents off): `--capture screen --wait` logged `capture: screen via command
  (cli)`; `--capture window Claude --wait --via "my menu!"` logged `capture:
  window via command (mymenu); window claude "Claude"` and stored the trigger;
  a missing window returned the open-window list. MCP against it: 10 tools;
  `take_screenshot {window: Claude}` returned the image and logged `via
  command (mcp)`; `search_captures {app: claude}` found it. PASS.
  (A bare `esgee --capture` used as a liveness check opened a region overlay
  on Ben's screen — it defaults to region; the instance was killed. Don't.)
- `esgee-node mcp` read-only on a copy of blackbook's live index (Swift
  schema, no shot_context): latest, text search, app filter (empty, as
  expected), wait_for_capture all answer; index byte-identical. PASS after
  the fix above; FAIL before it.
- Mac compile of the merged tree on blackbook (temp clone, unsigned):
  BUILD SUCCEEDED, bundled esgee-node in Contents/Helpers. That node on the
  Mac's live ~/esgee (read-only): server up as `machine blackbook, peers
  on`; latest/search across SWIFTHUB/HQ/ALPHALFA; app filter skips 0.3.6
  peers with a "can't filter" note (clears once they update). PASS. A clean clone does not build at all: `mac/Resources/Info.plist` and
  `esgee.entitlements` are untracked files that live only in Ben's Mac
  checkout (pre-existing; copied in for the check).
- 2026-12-11: committed those two files (`mac/Resources/Info.plist`,
  `mac/Resources/esgee.entitlements`) from Ben's Mac checkout on his go-ahead;
  a fresh clone of `main` then builds on blackbook with nothing copied in.

## 2026-12-12 — rollout: blackbook, minimax, ImageSharp

**blackbook (Mac) install.** Built from a clean clone of `main` in
`~/esgee-build/src` and signed with the Apple Development identity
(D7C54W6BZA, team YM82TXQMQG). That identity is what the Screen Recording
grant is pinned to: `identifier "com.esgee.mac"` plus the certificate CN.
Over SSH, codesign fails with errSecInternalComponent because the keychain
is locked. So `build-esgee-<v>.command` runs xcodebuild Release in a
Terminal window in Ben's session (`open -a Terminal`), with
`CODE_SIGN_STYLE=Manual CODE_SIGN_IDENTITY=… MARKETING_VERSION=0.3.7`.

`install-esgee-0.3.7.sh` then runs over SSH. It checks that the build's
designated requirement equals the TCC csreq and that the bundled
`esgee-node mcp` lists its tools. Then it does `pkill -x esgee` (the app has
no SIGTERM handler), backs up the app, settings and index to
`~/esgee-mac-backup-…`, `ditto`s the new app in, opens it, and reads the log.

Results: no "screen recording not granted" warning, hotkeys registered, and
Connect my agents on by default (0.3.7 ≠ 0.0.0 counts as a release), which
connected Claude Code and Codex. Installed twice: 13:34, then 16:25 for the
hardened helper.

**ImageSharp 3.1.12 advisories (commit 4700353).** The patched 3.2 fails a
Release build without a Six Labors license key (it ships a build-time
license check). So the node keeps 3.1.12, and `ImageSharpFormats` registers
only PNG, JPEG, GIF, BMP and WebP.

- TIFF decoder (OOB write, BigTIFF hang): reachable before, because the
  format is sniffed from the bytes. Closed.
- TIFF encoders and HistogramEqualization: never used.
- ICC CLUT: in 3.1.12 only `IccProfile.Entries` parses tag data, and nothing
  on the node's paths reads it (checked in the v3.1.12 source).

Checked by a scratch program that drove the real encoders: TIFF and TGA
renamed `.png` are refused by thumbs, agent images and ToPng; PNG still
passes through byte-for-byte; an EXIF-rotated JPEG still comes out upright.
The Release binary served real captures over MCP. Both projects build.

**minimax.** `ben@100.104.12.54` works over SSH; `mb-minimax` is the
restricted `mb` user. Both services were on the Aug 17 binary, with their
own tokens, outside the mesh: a scratch `--serve` with one test PNG, and a
"Team" share with no items. They were upgraded to a linux-x64 publish of
`main` (release.yml flags, Version 0.3.7), with a backup in
`~/esgee-node-backup-2026-12-12`. Both answer `/ping` 200 with their own
tokens.

Agents: the mesh token was piped from alphalfa's settings.json into
`~/esgee-agents/mesh.token` (0600; hash-compared, never printed). Then:
`esgee-node agents connect --archive-root /home/ben/esgee-agents/archive
--token-file /home/ben/esgee-agents/mesh.token`. Results: `claude mcp get
esgee` reports ✔ Connected (user scope), and Codex got the table (`~/.codex`
exists). The MCP server sees ALPHALFA, HQ, SwiftHub and blackbook, and
returns images. Running Claude sessions there (fleet pager) get it on their
next restart.

Note: the mesh PeerToken was printed into this session's transcript once,
while reading blackbook's settings.json (a redaction regex missed
`"PeerToken" :` with a space before the colon). It is the mesh-wide token
(same hash on alphalfa and blackbook). It was not rotated, because HQ and
SwiftHub can't be reached to change it. That is Ben's call.

## 2026-12-13 — v0.3.8: ImageSharp out, SkiaSharp in

Ben chose to drop ImageSharp rather than buy a Six Labors key ("I am all for
dropping imageSharp"), and asked for v0.3.8.

**What ImageSharp did.** Only the C# node used it (minimax, and the helper in
esgee.app). The Windows app uses WIC, and the Swift app uses ImageIO. There
were three jobs: 448 px JPEG thumbnails for `/thumb` (peers and shares),
agent images over MCP (pass a small PNG through, otherwise scale to
`maxEdge` as JPEG 90), and `ToPng` for `show_on_shelf`.

**Options weighed.**
- SkiaSharp (MIT; Microsoft's binding of Google's Skia, fuzzed through
  Chrome/OSS-Fuzz). Chosen.
- Magick.NET: a huge native library and ImageMagick's CVE rate.
- NetVips: heavy for three jobs.
- Pure-managed StbImageSharp: unsafe pointer code from a C port that is
  explicitly not hardened, with no EXIF support.
- Platform codecs: ImageIO on Mac, but nothing on Linux.

**Change (PR #9, merge 4c5c33c, tag v0.3.8).**
- `SkiaImages` plus two thin encoders.
- The allow-list carries over: PNG/JPEG/GIF/BMP/WebP, judged from the bytes.
- New: a 150 MP header cap, checked before allocation.
- EXIF orientation is applied by exact pixel moves.
- Embedded color profiles are converted to sRGB.
- JPEG/PNG output is untagged (no EXIF, no ICC).
- `libSkiaSharp` ships beside the apphost like `libe_sqlite3`. Linux uses
  `NativeAssets.Linux.NoDependencies`, which needs only glibc and libstdc++.
- On the Mac the 16 MB universal dylib is thinned with `lipo` to the
  helper's arch (7.5 MB) and signed.
- The bundle phase's foreign-library check now covers every shipped file and
  skips each dylib's own install name (libe_sqlite3's is `./bin/...`). The
  check passed the real files on blackbook and failed on libFLAC++ (Homebrew
  deps).

**Tests.** `build/skia-test/t.cs` (gitignored) is a differential test
against the 0.3.7 ImageSharp encoders inlined as reference: 62/62 on
Windows, and 62/62 on minimax as a linux-x64 publish.
- Same dimensions for thumbs, agent images and ToPng.
- EXIF 1–8: quadrant colors match.
- Real captures: 33–38 dB PSNR, with 5–10% smaller JPEGs.
- GIF first frame; BMP/WebP; straight alpha exact through ToPng.
- TIFF/TGA/ICO/text/MP4 named `.png` refused, and a forged 20000×20000
  header refused.
- 8×200 parallel encodes with no errors.

On minimax the published single-file node served `/thumb` (a 448 px JPEG)
from a scratch `--serve`, and `mcp latest_captures` returned mesh captures:
Skia-encoded JPEGs for big ones, untouched PNGs for small ones.

**blackbook.** The signed build from d385458 is installed as 0.3.8, using
`build-esgee-0.3.8.command` and `install-esgee-0.3.8.sh` in
`~/esgee-build`. Backup: `~/esgee-mac-backup-2026-12-13` (the 0.3.7 app,
settings, index). Checks:
- The designated requirement still equals the TCC grant, and
  ScreenCapture auth=2.
- All 5 components are signed with Apple Development.
- The new helper's MCP returned 3 JPEGs it re-encoded through SkiaSharp
  under the hardened runtime.
- The log shows `esgee v0.3.8 up` and `agents: connect -> ✓ connected:
  Claude Code, Codex`.
- Sizes: the app grew from 87 to 93 MB; the helper shrank from 80 to 78 MB
  (ImageSharp.dll is gone), plus 7.5 MB of libSkiaSharp.

**minimax.** The release tarball (`gh release download v0.3.8`) went in with
`deploy-minimax-0.3.8.sh`; the backup is `~/esgee-node-backup-2026-12-13`.
- Both units are active and `/ping` reports 0.3.8 for each, each checked
  with its own token.
- The live node's `/thumb/1` returns a 200 JPEG.
- `~/esgee-node/esgee-node mcp` (what Claude Code and Codex launch there)
  returned 3 SkiaSharp-encoded JPEGs from the mesh.
- `libSkiaSharp.so` now sits beside the binary.

**Windows machines.** The app itself is unchanged; it never used ImageSharp.
The 12-hour update check moves alphalfa, HQ and SwiftHub to 0.3.8 on its own
schedule. At tag time they all reported 0.3.7.
