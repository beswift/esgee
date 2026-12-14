---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: claude/optimistic-joliot-51e226
machine: alphalfa
tool: claude
agent: claude
status: done
next: optionally rotate the mesh PeerToken (it appeared in a session transcript on 2026-12-12; needs HQ and SwiftHub)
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
- HQ, SwiftHub and alphalfa reported 0.3.7 over the mesh by 2026-12-12.
- blackbook (2026-12-12): the signed 0.3.7 build is installed and the
  Screen Recording grant held. Connect my agents is on, which registered
  Claude Code and Codex and installed the skill. The rebuild recipe is in
  the worklog.
- minimax (2026-12-12, as `ben`): both Aug 17 services were upgraded to
  the hardened node from `main`, with a backup in
  `~/esgee-node-backup-2026-12-12`. Agents are connected (Claude Code ✔,
  Codex table, skill), using `--archive-root ~/esgee-agents/archive
  --token-file ~/esgee-agents/mesh.token`. INTEGRATIONS.md "Linux boxes"
  says why that isn't the node's own archive.
- **v0.3.8 (2026-12-13):** the node's image codec moved from ImageSharp to
  SkiaSharp (PR #9). The ImageSharp advisories are gone with the package.
  The node still decodes only PNG/JPEG/GIF/BMP/WebP and now refuses headers
  over 150 MP. Rolled out:
  - minimax: both services and the agents' MCP binary are on the release
    tarball; backup in `~/esgee-node-backup-2026-12-13`.
  - blackbook: the signed 0.3.8 app; backup in
    `~/esgee-mac-backup-2026-12-13`.
  - Windows machines: take it through the 12-hour update check; their app
    is unchanged.
  Details are in the worklog.
