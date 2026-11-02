# 2026-11-02 — claude — integrations: triggers, mesh MCP, projects, hot corner

Machine: alphalfa. Branch: `integrations` (off main @ 1e2ab03 + v0.3.4 tag).
Not pushed, not tagged.

Ben's ask (2026-10-18, "just go for it", 2026-11-02): right-click / mouse
capture, an archive "+" for screenshots and videos, integrations (Unified,
Typesafe/Jev, local Claude/Codex via MCP), and automating "capture on alphalfa →
agent working on unipy on SwiftHub sees it" — while keeping esgee fast and
simple. He clarified: Logi MX mice + Options+ (some Deskflow); esgee runs on
real machines with patient data he controls; no Typesafe access (so Jev
tagging was dropped).

## What was built (details: docs/INTEGRATIONS.md)
- **Command channel** (`src/Esgee/CommandChannel.cs`): per-session named pipe,
  CurrentUserOnly, one line in/out; resident handler in App
  (`HandleCommandAsync`, `CaptureForCommandAsync` waits on a `ShotSaved` event
  or 4 s idle = cancelled). CLI verbs in `src/Esgee/CommandCli.cs`, dispatched
  from `Program.Main` before WPF: `--capture`, `--record`, `--mcp`,
  `--project-hook`, `--project(s)`, `--context-menu`.
- **Right-click menu + Start actions** (`ShellMenu.cs`): HKCU
  DesktopBackground + Directory\Background cascading "esgee" submenu, Start
  `Programs\esgee\*.lnk`; default-on once for managed installs
  (`ShellMenuConfigured`), tray toggle, Velopack uninstall hook removes them.
- **Archive +** / Ctrl+N: dropdown (Region/Screen/Last/Timed/Record) via the
  channel; window hides during capture and returns. Glass ContextMenu/MenuItem
  styles app-wide (Theme.xaml).
- **Mesh** (`Esgee.Core/Peers/Mesh.cs`): latest/search across local + peers,
  sha-dedupe preferring local, 4 s per-peer deadline, discovery cached 60 s;
  `esgee --latest [n] [--from M]` (Core Cli).
- **MCP server** (`Esgee.Core/Mcp/McpServer.cs`): stdio JSON-RPC, 2025-11-25
  handshake (echoes older), -32601 for unknown incl. `server/discover`,
  concurrent requests, exits on EOF. Tools: latest_captures, search_captures,
  get_capture, get_screen_text, list_machines, take_screenshot, list_projects,
  project_captures. Images via `WpfAgentImageEncoder` (original PNG if ≤1568 px
  and ≤2 MB, else decode-to-1568 JPEG q90).
- **Projects** (`Esgee.Core/Projects/ProjectHub.cs`,
  `Store/ShotStore.Projects.cs`): tables projects / project_shots(seq) /
  project_reads / shot_context; filing = hard link + markdown sidecar +
  inbox.jsonl, `.git/info/exclude`; window/app context captured at trigger
  time (`Interop/WindowContext.cs`); card badge + ✎ note (shelf takes focus
  only while typing, then hands it back); tray Project menu (local + remote
  projects, New from folder, Open captures, Connect to Claude Code, Copy agent
  setup); Claude Code `UserPromptSubmit` hook with per-session read cursors
  (first read = last 2 h).
- **Cross-machine projects**: `ActiveProject = "name@MACHINE"` → push over
  `/ingest` with optional `project/note/window_title/process_name`; receiver
  files on arrival (even when deduplicated); `GET /projects`; capability
  `projects`. `AppIdentity.Machine` / `ESGEE_MACHINE` harness override.
- **Hot corner** (`Capture/HotCorner.cs`): 80 ms cursor poll, 300 ms dwell in
  the primary screen's bottom-right corner → NoActivate glass strip (Region ·
  Screen · Last · Timer · Record); settings `HotCornerEnabled` (default on),
  `HotCornerDwellMs`; tray toggle.
- Test-instance shelf anchors bottom-left (`ESGEE_INSTANCE`).

## Verification (all on alphalfa; dev build; scratch archives unless noted)
- Builds: `dotnet build src/Esgee/Esgee.csproj` PASS (0 warnings);
  `dotnet build src/Esgee.Node/Esgee.Node.csproj` PASS.
- Command channel: `--capture region --wait` + Esc → `cancelled`; `--capture
  screen --wait` → `ok <id> <path>` in 352 ms; fire-and-forget 144 ms; bad
  mode rejected. PASS
- Archive +: menu renders (glass after theming); Screen → window hidden,
  capture saved and filed, window back; Ctrl+N → hidden during overlay, Esc →
  `archive: new region -> cancelled`, window back. PASS
- Right-click menu, **real registry via schtasks escape**: registered, Shift+
  right-click in an Explorer folder shows "esgee ▸" with icon and the six
  verbs; Start shortcuts created; then removed and verified gone. PASS
- MCP (scripted client, snapshot of the real index + real peer token):
  initialize/discover/tools/list OK; list_machines found HQ (2020) and
  SWIFTHUB (1207); latest_captures any (3 images ~200 KB JPEG, 205 ms), HQ
  (original PNG 14 KB, 24 ms); search merged SWIFTHUB/HQ/ALPHALFA (51 ms);
  bad ref → isError; take_screenshot 319 ms with image; project tools OK;
  server exits on stdin EOF. PASS
- **Real Claude Code** (`claude -p --mcp-config … --strict-mcp-config`,
  Haiku): called latest_captures for HQ and correctly described the image.
  PASS. **Codex**: config accepted, run blocked by Ben's Codex default model
  (`gpt-6.1-sol` rejected for ChatGPT accounts) — not run; unrelated to esgee.
- Projects: add/use/list via CLI; capture filed in ~240 ms; hard link
  confirmed (`fsutil hardlink list` → 2 names); sidecar + inbox; exclude line;
  window context "civbench.txt - Notepad"/Notepad (Notepad opened for the
  test and closed; it restored one of Ben's session tabs, nothing lost). PASS
- Hook: announces once per session (215 ms), silent on repeat, new session
  sees recent, silent outside projects and on garbage stdin (~185 ms). First
  run FAILED (no output) — `Console.In` reads empty in a WinExe; fixed by
  reading `Console.OpenStandardInput()`. PASS after fix.
- Connect to Claude Code: merged into an existing settings.local.json
  (kept permissions + PreToolUse hook), idempotent, exclude line. PASS
- Cross-machine: headless `--serve` with `ESGEE_MACHINE=RECVBOX` on port 43217
  (so real peers never saw test traffic) + project unipy there; sender with
  `ActiveProject=unipy@RECVBOX` → pushed + ingested (OCR from sidecar) + filed
  260 ms after capture; RECVBOX hook says "from ALPHALFA · Notepad". Card ✎
  note → re-push (dedup) → far sidecar heading "# portal 500 on save". PASS
- Hot corner: no strip at 150 ms, strip at 650 ms; Region click →
  `region capture requested`; after Esc + moving away no visible windows. PASS
- Tray: Project submenu shows None/demo/unipy · RECVBOX and actions; toggles
  present. PASS (screenshots)

## Independent review (subagent, read-only) and fixes
Reviewed `1e2ab03..ff50f04`; 12 findings, all verified against the code and
fixed in the follow-up commit:
1. HIGH — hook / `project_captures` went permanently silent past 500 filed
   captures (oldest-500 page filtered to the last 2 h). Now: newest-N unread,
   total count, cursor marked to MaxSeq; MCP cursor per server process.
2. HIGH here — auto-start made the resident a child of the caller (inherited
   stdio pipes; inside the Claude MSIX container it would be containerized —
   the 2026-08 trap). Now: MCP never auto-starts (clear error); CLI/shell
   triggers start it via `explorer.exe "<exe>"`. **Verified**: an Explorer
   launch from inside the container logged to the REAL esgee.log, nothing
   in the shadow log.
3. Remote pushes ran `tailscale status` on the UI thread → `Task.Run`.
4. Captures could be committed from worktrees/subfolders → `.esgee/.gitignore`
   (`*`) + exclude resolved by walking up / following a worktree's `.git`
   file to the common dir. **Verified** on a real worktree: `git status` clean.
5. Note saved before filing finished was lost; filed name re-derived →
   `SetNote` upserts the row; `project_shots.file` stores the real link;
   filing re-reads the note and re-writes if one lands mid-write.
6. Pipeline: SetContext could abort shelving; filing ran before the clipboard
   → context in try/catch, first-write-wins; filing strictly after clipboard,
   off the UI thread; dedupe echoes neither re-context nor re-file.
7. Note editor could leave the shelf focus-capable → closes on click-away
   (saves) and when the card leaves. **Verified**: click-away saved, pushed,
   far sidecar updated, `WS_EX_NOACTIVATE` back on.
8. `SendAsync` threw on timeouts → returns "error …".
9. Concurrent capture commands → synchronous in-flight flag.
10. Peer text in sidecar front matter / hook → JSON-quoted, control chars stripped.
11. Tray "New project from folder" re-pointed a same-named project → suffix.
12. New CLI verbs ignored `--archive-root` → honored everywhere.
Also: a non-string JSON-RPC `method` now gets an error reply.

Self-found after review: hot corner idle cost was 94 ms CPU / 20 s
(`Screen.PrimaryScreen` per tick at 12.5 Hz) → cached bounds + adaptive
4/16 Hz poll; steady state measured 0 ms / 20 s (same as v0.3.4). Concurrent
inbox appends serialized.

## Side effects on Ben's real install
- Each test capture also went to the clipboard, so Ben's real resident
  archived ~8 test screenshots of the desktop (13:15–13:37) and showed them on
  its shelf.
- Test-instance log lines are in the container's shadow esgee.log; the
  real-registry right-click test registered then removed entries (verified).
- Two blind injected clicks landed on Ben's Chrome window (context menu
  opened, dismissed with Escape, nothing selected). Lesson: never chain
  chevron clicks without a screenshot in between.
- The real v0.3.4 tray icon shows the amber lost-hotkey badge: Win+Shift+C is
  still held by another app on alphalfa.

## Out of scope / follow-ups
- Keyboard hook that outranks RDP (CAPTURE-ANYWHERE option 2) — spike.
- Sensitive-capture rule before any cloud/agent automation of PHI screens.
- Capture-with-note chord (Win+Shift+N free on alphalfa).
- Mac parity (command channel, MCP, projects); wire additions are optional.
- Release: merge `integrations`, tag v0.3.5; then on each machine run tray →
  Project ▸ Copy agent setup.
