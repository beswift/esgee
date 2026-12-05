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

- Toggle is **off by default** (it edits other apps' configs); one click per
  machine, then self-repairing. A default-on rollout is Ben's call.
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
- Not run: the tray click itself and the balloon (would need driving Ben's
  desktop; the click handler is one line into the same SetAgentsConnected the
  pipe test exercised). Symlinked config.toml edit-through (symlink creation
  needs admin here). Linux build of esgee-node mcp (Windows build of the same
  code only). HQ/SwiftHub — needs a release.

## Out of scope / noticed

- ~50 `current\esgee.exe` processes on alphalfa, many from 11/28–12/01:
  MCP servers from Claude sessions. Possibly orphans whose stdin never
  closed — worth a look.
- SixLabors.ImageSharp 3.1.12 has known advisories (pre-existing; the node
  now also decodes captures for agents) — bump it.
