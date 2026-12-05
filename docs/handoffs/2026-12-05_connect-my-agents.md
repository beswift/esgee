---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: claude/optimistic-joliot-51e226
machine: alphalfa
tool: claude
agent: claude
status: in-progress
next: Ben merges PR #3 (container-shadows) then this PR, tags a release; on each machine tray > Connect my agents (Claude Code + Codex)
---

# Connect my agents (2026-12-05)

Full record: `docs/agent-worklogs/windows-app/2026-12-05_claude_connect-my-agents.md`.
User guide: `docs/INTEGRATIONS.md` "Connect my agents" and "Linux boxes".

## State
- Branch `claude/optimistic-joliot-51e226`, stacked on `container-shadows`
  (v0.3.6, PR #3). Merge #3 first; this PR's diff is then only its own commit.
- Both projects build; everything verified against scratch homes, the real
  `claude` and `codex` CLIs, and a test resident. No release tagged.

## What Ben gets
- Tray → **Connect my agents (Claude Code + Codex)**: registers the MCP server
  with Claude Code (user scope, via its CLI) and Codex (config.toml table,
  backed up), installs the `esgee` Claude Code skill; status line under it;
  re-checked and repaired 20 s after every start. Off by default.
- `esgee --agents status|connect|disconnect` (connect/disconnect flip the
  running resident's toggle).
- `esgee-node mcp` + `esgee-node agents connect` for minimax.

## After release
- alphalfa: toggling on changes nothing in the existing registrations (they
  already match, `--mcp` included) — it only adds the skill.
- HQ / SwiftHub: one click each (Remote Desktop), then self-repairing.
- minimax (not done — touches a shared box): `esgee-node agents connect
  --archive-root <node archive> --token-file <token file>` as the user whose
  agents should get it.
