---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: claude/trusting-swanson-a2b1b4
machine: alphalfa
tool: claude
agent: claude
status: in-progress
next: Ben reviews PR #5 and merges to main; release tag is his call
---

# Agents: two-way, in-turn access over MCP (2026-12-05)

Full record: `docs/agent-worklogs/windows-app/2026-12-05_claude_agent-two-way.md`.
User guide: `docs/INTEGRATIONS.md` "Two-way". Wire: `docs/PROTOCOL.md`.

## State
- Branch pushed with a PR against main. Both projects build; every tool was
  driven end to end on alphalfa (test resident + `--serve` loopback + a
  read-only compat pass against the real v0.3.5 mesh). No release tagged.

## What agents get
- `wait_for_capture` — "grab the bug" and get the image in the same turn,
  from any machine (peer long-poll, ~200 ms).
- `take_screenshot` `mode: window` (one window, even covered, no overlay) and
  `machine: X` (another machine's screen — only where the user turned on
  tray → Peers → **Let agents capture this screen**; off by default).
- `search_captures` by `app`, `window`, `since`/`until` on top of text.
- `show_on_shelf` — an agent's image becomes a shelf card on the user's
  clipboard (here or on another machine), through the normal pipeline.

## Open
- **AgentRemoteCapture defaults to OFF** — Ben's decision (2026-12-05, via the
  parent session): off until he ticks "Let agents capture this screen" in that
  machine's tray. A refused take_screenshot(machine=…) tells the agent exactly
  that (machine, tray path, alternatives) so it can tell Ben what to flip.
- Each machine needs the new build before its screen/shelf is reachable;
  older peers are handled (skipped or polled) by capability.
