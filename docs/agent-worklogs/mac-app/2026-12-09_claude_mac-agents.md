# 2026-12-09 — claude — esgee MCP tools for agents on the Mac

Side session started from the 2026-12-09 agent-access session. Goal: Claude
Code and Codex on blackbook get the same esgee MCP tools as Windows agents.
Branch `claude/fervent-haslett-0485fc`, merged from
`origin/claude/optimistic-joliot-51e226` (PR #4, which stacks on #3), PR
against `main`. No release tagged; `/Applications/esgee.app` not touched.

## Decisions

- **Bundle the C# node rather than port to Swift.** `esgee-node` already has
  the MCP server (`mcp`) and the registration logic (`agents`, Core
  `AgentSetup`). The Xcode build publishes it self-contained (osx-arm64) into
  `esgee.app/Contents/Helpers`. The Swift menu item runs
  `esgee-node agents <verb> --json`. Result: one implementation of the server
  and of the Claude/Codex/skill registration across all three platforms.
- **Registered command is `<bundle>/Contents/Helpers/esgee-node mcp`, no flags.**
  On macOS, .NET's LocalApplicationData is `~/Library/Application Support`,
  so the node reads the Swift app's own settings.json (ArchiveRoot,
  PeerToken). No token in agent configs, and re-pairing needs no
  re-registration.
- **Read-only index.** `ShotStore(root, readOnly: true)` opens with
  `Mode=ReadOnly` and skips CreateDirectory and Migrate. The node's `mcp` uses
  it whenever `index.db` already exists (the Mac app's live archive, or the
  `--serve` archive on Linux).
- **Machine name = what the resident answers to.** .NET `MachineName` on
  blackbook is "Mac" (gethostname gives the DHCP name `Mac.attlocal.net`),
  while the Swift app calls itself "blackbook" (`ProcessInfo.hostName`). With
  the wrong name, the mesh would treat its own peer as a remote and list
  blackbook twice. `mcp` pings its own tailnet IP and adopts the resident's
  name (`AppIdentity.Adopt`, never over `ESGEE_MACHINE`). The fallback is
  `scutil --get LocalHostName`, lowercased.
- **Tailscale CLI homes on macOS.** A GUI-launched PATH has none of them, so
  the node also tries `/usr/local/bin`, `/opt/homebrew/bin`, and
  `Tailscale.app/Contents/MacOS/Tailscale`. Without this it found 0 peers.
- **Same toggle semantics as Windows**: `AgentsConnected` / `AgentsConfigured`
  keys (added to Swift Settings so Swift saves don't drop them), a one-time
  default for release builds only (version != 0.0.0), and a silent repair 20 s
  after launch. Clicks show an NSAlert; the status line reads the node's
  `AgentSetup.Summary` (moved to Core from the Windows AgentLink, with a
  `where` argument: "this PC" / "this Mac").
- **take_screenshot and projects are absent on the Mac** for v1 (the task
  allowed it). The SKILL.md and docs say so.
- **Log.swift appends with `O_APPEND`.** The node writes the same esgee.log,
  so seek-to-end-then-write could interleave.

## Build quirks found (all in `mac/Scripts/bundle-esgee-node.sh` comments + docs/MAC.md)

1. Homebrew's SDK publishes a runtime linked to `/opt/homebrew/opt/brotli`,
   which is refused under hardened runtime ("different Team IDs") and absent
   on other Macs. Fix: `-p:NetCoreTargetingPackRoot=<empty dir>` (Microsoft
   packs from NuGet) + `-p:AllowMissingPrunePackageData=true` (NETSDK1226),
   plus an `otool -L` guard.
2. Hardened runtime needs `cs.allow-jit` (otherwise "Failed to create CoreCLR,
   HRESULT: 0x80070008"). An ad-hoc helper also needs
   `cs.disable-library-validation`, or the SqliteConnection type initializer
   throws.
3. Xcode's environment leaks into MSBuild (case-insensitive property names):
   the publish runs under `env -i`.
4. `$SRCROOT/../src` through the `/tmp` symlink broke NuGet's project graph:
   the path is normalized with `pwd -P`.
5. A compressed single-file bundle crashes intermittently on osx-arm64 .NET
   10.0.8 (`AccessViolationException` in `Task.TrySetResult` while reading a
   child's stdout). That was 8 of 35 `agents connect` runs across variants;
   uncompressed, it was 0 of 90. Shipped uncompressed: 83 MB helper, 86 MB app.
6. `ENABLE_USER_SCRIPT_SANDBOXING = NO` (the phase reads `../src`).
7. CRLF: this checkout has `core.autocrlf=true`. A new `.gitattributes`
   pins `*.sh` to LF; the test tree was shipped via
   `git -c core.autocrlf=false archive`.

## Files

- Core: `Agents/AgentSetup.cs` (Summary), `Agents/CodexToml.cs` (comment
  wording), `Agents/SKILL.md` (menu bar, Mac fallback path, no
  take_screenshot on Macs/Linux), `AppVersion.cs` (AppIdentity Adopt /
  Overridden / scutil fallback), `Peers/Mesh.cs` (ResidentMachineAsync),
  `Peers/Tailscale.cs` (CliPath), `Store/ShotStore.cs` (readOnly).
- Node: `Program.cs` (`mcp` name adoption + read-only; `agents --json`;
  usage).
- Windows: `src/Esgee/AgentLink.cs` (Summary delegates to Core).
- Mac: `Sources/App/AgentLink.swift` (new), `AppDelegate.swift`,
  `MenuBarController.swift`, `Settings.swift`, `Log.swift`;
  `Scripts/bundle-esgee-node.sh` + `Scripts/esgee-node.entitlements` (new);
  `project.yml` (postBuildScripts, script sandboxing off);
  `esgee.xcodeproj/project.pbxproj` (**hand-edited** to match project.yml:
  xcodegen isn't installed on blackbook; regenerate to confirm).
- `.gitattributes` (new), docs: INTEGRATIONS.md ("Macs", knobs, not-built-yet),
  MAC.md (module map, "Agents" + build quirks), BLACKBOOK.md (.NET SDK at
  build time).

## Verification

Windows (alphalfa):
- `dotnet build src/Esgee/Esgee.csproj`: PASS (0 warnings)
- `dotnet build src/Esgee.Node/Esgee.Node.csproj`: PASS (only the
  pre-existing ImageSharp 3.1.12 NU1902/NU1903 advisories)

blackbook (macOS 15.7.9, Xcode 26.3, .NET SDK 10.0.300 via Homebrew, Claude Code
2.1.304). The source tree was synced to `/tmp/esgee-agents/src`, with DerivedData
in `/tmp/esgee-agents/dd`. All agent configs were in scratch homes under
`/tmp/esgee-agents/`; Ben's real `~/.claude.json` and `~/.codex` were never
touched.
- In `mac/`: `xcodebuild -project esgee.xcodeproj -scheme esgee
  -configuration Debug -derivedDataPath /tmp/esgee-agents/dd
  CODE_SIGN_IDENTITY=- CODE_SIGN_STYLE=Manual DEVELOPMENT_TEAM= build`: PASS,
  BUILD SUCCEEDED. The only Swift warnings were pre-existing; the helper
  phase ran.
- `codesign --verify --deep --strict esgee.app`: PASS. The helper has flags
  `adhoc,runtime` and both entitlements. `otool -L`: only `/usr/lib` and
  `/System`. Helper 82,805,776 bytes; app 86 MB.
- Swift `AgentLink` harness (AgentLink.swift + a main, compiled with swiftc)
  ran status → connect → status → disconnect → status → connect against the
  bundled helper in a scratch home: PASS. States and summaries were correct
  ("✓ connected: Claude Code, Codex" / "… not connected").
- Scratch home `/tmp/esgee-agents/final` with `HOME`, `CLAUDE_CONFIG_DIR`,
  `CODEX_HOME`, a launchd-like `PATH`, and `ESGEE_SETTINGS` = the real
  settings.json, running `esgee-node agents connect --json`: PASS.
  - `claude mcp get esgee` → `Status: ✔ Connected`, Command `<bundle>/Contents/Helpers/esgee-node`,
    Args `mcp`, user scope.
  - `$CODEX_HOME/config.toml` has the `[mcp_servers.esgee]` table
    (`args = ['mcp']`) plus a backup.
  - `skills/esgee/SKILL.md` was installed.
  - Codex itself is not installed on blackbook, so the `codex mcp get` CLI
    check was **not run** there. Windows/Linux covered it in #4.
- `python3 mcp_probe.py <helper> mcp -- …` (minimal stdio MCP client):
  - initialize: 0.14 s.
  - tools: latest_captures, search_captures, get_capture, get_screen_text,
    list_machines.
  - list_machines: blackbook (this machine), ALPHALFA 880, HQ 2396,
    SWIFTHUB 1624.
  - latest_captures count=3: 3 images (HQ, the newest).
  - Per-machine latest_captures returned images for blackbook:693,
    ALPHALFA:880 and SWIFTHUB:1624.
  - get_capture SWIFTHUB:1623 returned an image.
  - search "Plan 7" returned SWIFTHUB and blackbook hits.
  - Result: PASS.
- Stability: 12 consecutive MCP sessions with 0 failures, and 30 bundled
  `agents connect` runs with 0 crashes: PASS.
- Live `~/esgee/index.db` mtime/size before and after every run:
  `1796858014 1699840`, unchanged; tables unchanged: PASS (read-only holds).
- esgee.log (shared with the Mac app) shows
  `mcp: server up (v0.0.0, machine blackbook, peers on)`: PASS.

**Not run:**
- A live model turn in a Claude Code session on the scratch home. Scratch
  homes are "Not logged in" because credentials don't follow
  HOME/CLAUDE_CONFIG_DIR, and logging in would have meant touching Ben's real
  config. Covered instead: `claude mcp get` (Claude launched the server and
  saw it connect) and a direct MCP client calling every tool.
- Clicking the menu item in a running copy of the app. `/Applications/esgee.app`
  was not replaced (task constraint), and the Debug build wasn't launched
  beside it. The toggle's code path (AgentLink.run) was exercised by the
  harness.
- A team-signed / notarized Release build (the keychain is locked over SSH),
  including library validation on with a team-signed dylib.
- Local Network permission when the Claude desktop app (rather than a shell)
  spawns the helper.
- `xcodegen generate` (not installed); the pbxproj was edited by hand to
  match project.yml.

## Out of scope / noticed

- blackbook ids 690–693 are byte-identical captures (same sha, 903C0AFE…).
  That looks like the clipboard-watcher duplicate pattern (cf. the Wispr Flow
  restore issue on Windows). The mesh dedupes them for agents.
- Screen Recording on blackbook shows "allowed" but reads denied. The TCC
  row is pinned to an old ad-hoc cdhash; fix it with
  `tccutil reset ScreenCapture com.esgee.mac` + re-grant. That was explained
  to Ben and not run (TCC was out of scope here).
- Helper size could drop a lot with trimming. That needs
  `JsonSerializerIsReflectionEnabledByDefault` or source-generated JSON
  throughout Core first.
