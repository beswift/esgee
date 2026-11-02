---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: integrations
machine: alphalfa
tool: claude
agent: claude
status: in-progress
next: Ben reviews branch integrations, merges to main and tags v0.3.5; then on each machine tray > Project > Copy agent setup (MCP) and paste into a terminal
---

# Integrations: capture triggers, mesh MCP server, projects, hot corner (2026-11-02)

Full record: `docs/agent-worklogs/windows-app/2026-11-02_claude_integrations.md`.
User guide + architecture: `docs/INTEGRATIONS.md`.

## State
- Branch `integrations` (local, not pushed), commits on top of main @ 1e2ab03.
  Both projects build; everything below was driven end to end on alphalfa.
- To ship: `git checkout main`, `git merge integrations`, `git tag v0.3.5`,
  `git push origin main v0.3.5` (PowerShell 5.1 in the Terminal panel: one
  command per line, no `&&`).

## What Ben gets in v0.3.5
- Hot corner (bottom-right dwell → capture strip; works over full-screen RDP).
- Right-click "esgee ▸" menu + Start actions (on by default; Win11: under
  "Show more options"); bind an MX button in Logi Options+ to a Start action.
- Archive + button / Ctrl+N; glass menus.
- `esgee --mcp` for Claude Code / Codex: latest capture from any machine,
  search, get image + text, take a screenshot, project tools.
  Verified with a real `claude -p` run.
- Projects: active project files every capture into `<repo>/.esgee/`; card
  note; Claude Code hook announces new captures; projects on other machines
  (`name · MACHINE` in the tray) receive captures pushed from this one.

## Watch after release
- Every machine must be on v0.3.5 to *receive* routed captures (older peers
  ignore the project field) and to list projects.
- First run of v0.3.5 registers the right-click menu once; turn off in tray.
- alphalfa: Win+Shift+C is still held by another app (amber tray badge).
- Codex: Ben's Codex default model `gpt-6.1-sol` is rejected for ChatGPT
  sign-ins — fix in Codex before testing the esgee MCP there.
