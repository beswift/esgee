---
kind: handoff
project: esgee
repo: github.com/beswift/esgee
branch: mac-peer-ats
machine: alphalfa
tool: claude
agent: claude
status: in-progress
next: Ben opens the archive on blackbook, picks another machine, then merges the mac-peer-ats PR
---

# Mac: peers were refused by App Transport Security (2026-12-22)

Full record: `docs/agent-worklogs/mac-app/2026-12-22_claude_mac-peer-ats.md`.

## Cause
The Mac app calls peers over plain http with `URLSession`, and `Info.plist`
had no App Transport Security exception. macOS refused every request except to
the Mac's own address, and the code reported that as "offline".

## Fix (this branch)
- `Info.plist` / `project.yml` except `ts.net` and its subdomains.
- Peer URLs use the MagicDNS name instead of the tailnet IP.
- Unexpected probe failures are logged with their reason.

Do not replace this with a `100.64.0.0/10` exception: macOS 15.7 accepted it
and still refused 148 of 160 requests.

## State
- 0.3.8.1, built from this branch, is installed on blackbook. It is not a
  tagged release. Roll back with
  `~/esgee-mac-backup-2026-12-22/esgee-0.3.8.app`.
- The next Mac build must include this branch or the bug returns.
- Build into a fresh `-derivedDataPath`; `bundle-esgee-node.sh` fails on a
  second build into the same one.
