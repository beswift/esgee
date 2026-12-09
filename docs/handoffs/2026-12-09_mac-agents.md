---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: claude/fervent-haslett-0485fc
machine: alphalfa
tool: claude
agent: claude
status: in-progress
next: Ben merges #3 and #4 then this PR; on blackbook rebuild esgee in Xcode with the .NET 10 SDK installed, replace /Applications/esgee.app, then menu bar > Connect my agents
---

# esgee MCP tools for agents on the Mac (2026-12-09)

Full record: `docs/agent-worklogs/mac-app/2026-12-09_claude_mac-agents.md`.
User guide: `docs/INTEGRATIONS.md` "Macs". Build notes: `docs/MAC.md` "Agents".

## State
- Branch `claude/fervent-haslett-0485fc`, stacked on PR #4
  (`claude/optimistic-joliot-51e226`), which stacks on #3. Merge those first.
- Both dotnet projects build on Windows. The Mac app builds on blackbook
  (Debug, ad hoc) with the helper bundled and signed.
- Verified in a scratch home on blackbook: `claude mcp get esgee` →
  ✔ Connected. Every MCP tool works against the live mesh (blackbook,
  ALPHALFA, HQ, SWIFTHUB), and the live `~/esgee/index.db` is untouched.
- No release tagged. `/Applications/esgee.app` was not replaced, and Ben's
  real agent configs were not touched.

## What Ben gets
- Menu bar → **Connect my agents (Claude Code + Codex)**, plus a status line
  under it. Release builds turn it on once by themselves and re-check and
  repair it 20 s after each launch.
- Claude Code / Codex launch `/Applications/esgee.app/Contents/Helpers/esgee-node mcp`.
  Tools: latest_captures, search_captures, get_capture, get_screen_text,
  list_machines. No take_screenshot or projects on the Mac yet.

## To do on blackbook
1. Install the .NET 10 SDK if it isn't already there (Homebrew has 10.0.300). The Xcode
   phase needs it, and without it the menu item is disabled.
2. Pull, open `mac/esgee.xcodeproj`, build (⌘R or Archive), and replace
   `/Applications/esgee.app`.
3. A dev build (0.0.0) does not take the default: click the menu item once.
   A release build does it on its own.
4. Screen Recording: if esgee still says it can't see the screen while
   Settings shows it allowed, run `tccutil reset ScreenCapture com.esgee.mac`,
   relaunch, and grant again (the grant is pinned to an old ad-hoc build).

## Open
- `xcodegen generate` was not run (not installed), and the pbxproj was edited
  by hand to match project.yml. Regenerate once and commit if it differs.
- Untested: team-signed or notarized builds (with library validation
  re-enabled), and the Local Network prompt when the Claude desktop app
  spawns the helper.
- Follow-ups: trim the 83 MB helper; Mac `take_screenshot` and projects;
  blackbook duplicate captures 690–693.
