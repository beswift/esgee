---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: claude/optimistic-joliot-51e226
machine: alphalfa
tool: claude
agent: claude
status: done
next: watch HQ/SwiftHub pick up v0.3.7 and connect their agents on their own; minimax by hand; Mac needs mac/Resources committed before a clean clone builds
---

# Connect my agents (2026-12-05)

Full record: `docs/agent-worklogs/windows-app/2026-12-05_claude_connect-my-agents.md`.
User guide: `docs/INTEGRATIONS.md` "Connect my agents" and "Linux boxes".

## State
- Shipped in **v0.3.7** (2026-12-10) together with PRs #3, #5, #6, #7, #8,
  merged into `main` in that order on Ben's go-ahead. Integration notes are
  in the worklog ("v0.3.7 integration").

## What Ben gets
- Tray → **Connect my agents (Claude Code + Codex)**: registers the MCP server
  with Claude Code (user scope, via its CLI) and Codex (config.toml table,
  backed up), installs the `esgee` Claude Code skill; status line under it;
  re-checked and repaired 20 s after every start. On by default for
  installed copies (once, `AgentsConfigured` guard; one notification if it
  changed anything); the toggle owns it afterward.
- `esgee --agents status|connect|disconnect` (connect/disconnect flip the
  running resident's toggle).
- `esgee-node mcp` + `esgee-node agents connect` for minimax.

## After release
- alphalfa: the default changes nothing in the existing registrations (they
  already match, `--mcp` included) — it only adds the skill.
- HQ / SwiftHub: nothing to do — they connect on the first start of the new
  version (if Claude Code / Codex are installed there), then self-repair.
- minimax (not done — touches a shared box): `esgee-node agents connect
  --archive-root <node archive> --token-file <token file>` as the user whose
  agents should get it.
