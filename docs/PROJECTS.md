# Projects — captures that go straight to where the work is

Design, 2026-10-05. Status (2026-11-02): **built on branch `integrations`**
with the recommended answers to every open question below — repo-local
`.esgee/`, click-to-note on cards (the dedicated capture-with-note chord is not
built yet), clipboard unchanged, and cross-machine routing done via
`name@MACHINE` rather than synced project rows. How it works now:
[INTEGRATIONS.md](INTEGRATIONS.md). Tailcat lending is still a spike.

## Why

During debugging and product work Ben takes dozens of captures per session
to show agents what's wrong. Each one today goes: capture → drag or paste
into the agent → type what's wrong. Projects remove the middle step. The
capture lands in the project's folder with an optional note, and the agent
finds it on its next turn.

The constraints from DIRECTION.md's non-negotiables apply in full:
capture-to-shelf latency doesn't change, no capture gains a required step,
the UI stays small. With no active project, esgee behaves exactly as it
does today.

## The model

- A **project** is a name and a folder. That's all.
- There is at most one **active project**. While one is active, every
  capture — hotkey, clipboard watcher, hot corner (CAPTURE-ANYWHERE.md) — is
  also filed into it. This is additive: save → shelf → clipboard → index
  still happen exactly as now, and filing is one more step after save.
- A capture can be filed into more than one project, including after the
  fact. The archive stays the single source of truth; a project folder
  holds links to archive files, never the only copy.

### Storage

- index.db, additive migrations as usual:
  `projects(id, name, folder, created_at, archived_at)` and
  `project_shots(project_id, shot_id, seq, title, note, filed_at)`.
  `seq` increases per project and drives "what's new" for agents.
  Settings: `ActiveProject`.
- Capture metadata worth adding now: the foreground window's title and
  process name at capture time (`shots.window_title`,
  `shots.process_name`). They go into the sidecar, they help search, and
  later they power auto-routing. Local only — share pushes don't carry them.

### Folder layout

The default is `<repo>/.esgee/` when the chosen folder is a git repo; any
folder works otherwise.

```
.esgee/
  captures/2026-10-05_16-13-31.png   hard link to the archive file (copy if another volume)
  captures/2026-10-05_16-13-31.md    sidecar: title, note, time, window, screen text
  inbox.jsonl                        append-only, one line per filed capture (seq, paths, title)
```

- For git repos esgee adds `.esgee/` to `.git/info/exclude`. That's a local
  ignore: the repo's `.gitignore` isn't touched and nothing shows up in
  commits. Ben can commit captures deliberately by removing the line.
- Hard links cost no disk space. The archive (`%USERPROFILE%\esgee`) and
  `~\code\*` share a volume on every machine today. Deleting from the
  project folder never deletes from the archive.

The sidecar is markdown with front matter, readable by people and agents
alike:

```markdown
---
captured: 2026-10-05T16:13:31-04:00
machine: alphalfa
window: "Settings — Google Chrome"
app: chrome.exe
shot: 633
---
# Save button misaligned at 1280px

Clips the right edge once the sidebar opens.

## Screen text
<OCR text>
```

## UX

### The project chip

- With a project active, a small chip sits on top of the shelf stack:
  `● esgee-web`. Clicking it opens a picker: recent projects, "New
  project…" (a folder picker; the name defaults to the folder name), and
  "None". The tray mirrors it with a "Project ▸" submenu.
- Cards filed into the active project carry a tiny project glyph, so it's
  visible at a glance where a capture went.

### Notes, without breaking paste

**A note field never takes focus on its own.** The shelf is deliberately
`NoActivate`. After a capture, the next thing Ben usually does is Ctrl+V
into an agent; a note box that grabbed focus would swallow that paste.
That rules out "prompt for a note on every capture."

Two ways to add a note:

1. **Capture with note** — a dedicated chord. `Win+Shift+N` registers
   cleanly on alphalfa (probed 2026-10-05; re-probe on each machine, since
   the shell can still intercept a chord that registers). It opens the
   region overlay as usual; after the drag, a one-line field appears just
   under the selection. The overlay already has focus, so typing is
   natural. Enter files the capture with the note, Esc files it without.
   The note's first line becomes the title. This is the "describe the issue
   in one motion" path.
2. **Note later** — a ✎ button on the card opens an inline single-line
   field. Clicking it is the one moment the shelf takes focus, because Ben
   asked for it.

### Filing after the fact

- Drag a shelf card onto the project chip.
- Right-click an archive tile → "Add to project ▸".
- An archive filter, "Project: X", next to search. The machine switcher
  stays about machines.

## The agent side — where the drag-and-drop step actually disappears

1. **The folder is the API.** Any agent can list `.esgee/captures/` and
   read the sidecars, with zero integration. That alone already covers
   Codex, Claude Code and Ben's own systems.
2. **CLI**, in the same style as `--search` / `--recent`:
   `esgee --project <name> --list [--since <seq>] [--json]` and
   `esgee --project <name> --unread --consumer <id> --mark-read`. Read
   cursors live in `project_reads(project_id, consumer, last_seq)`.
3. **A Claude Code hook — the payoff.** The repo's
   `.claude/settings.local.json` gets a `UserPromptSubmit` hook that runs
   `esgee --project <name> --unread --consumer claude --mark-read --format
   hook`. Its output — "2 new captures since your last message: <path> —
   <title>" — is added to the prompt's context, and Claude reads the images
   from the paths. Ben captures, types a note, and his next message to the
   agent already includes them. esgee offers "Connect this project to
   Claude Code…" to write that hook. It's opt-in and goes in the `.local`
   file, so it's never committed. *Before building, re-verify the hook
   output-to-context behavior against current Claude Code docs.*
4. **MCP server** (DIRECTION.md goal 3). It generalizes the hook: tools
   like `list_projects`, `project_captures(name, since)`,
   `get_capture(id)` (image + screen text + note), `search(q)`. Projects
   make the MCP server more useful rather than redundant, because "what's
   new in this project" is the question agents actually need answered.

## GitHub

v1 has no GitHub integration. The folder plus an agent covers it: an agent
with `gh` can open an issue from a sidecar. Direct "file as issue" is harder
than it looks. GitHub's REST API has no upload endpoint for issue image
attachments, so the choices are committing images to the repo, hosting
them somewhere (a team share), or letting the agent decide. Revisit after
v1.

Later — auto-routing: rules from foreground app / window title / URL host
(`localhost:3000`, "esgee — Visual Studio Code") to a project. At first
these *suggest* (the chip pulses "file to esgee-web?") rather than file
automatically.

## Tailcat — lending a project to an agent outside the tailnet

[Tailcat](https://tailscale.com/tailcat) ([repo](https://github.com/tailscale/tailcat),
BSD-3) is Tailscale's netcat-style CLI and Go library. It runs over
Tailscale's data plane (WireGuard, NAT traversal, DERP relays) without
Tailscale's control plane: no account, no tailnet. One side runs `tailcat
listen` or a `serve` mode and prints a `tc…` address; the other side runs
`tailcat connect <addr>`. Serve modes include TCP port forwarding
(`serve <ports>`, `host:port` targets allowed), SFTP (`serve files`), SSH
and exec. Keys are ephemeral by default — when the process exits, "the
address is dead forever" — and `genkey` gives a persistent address. It runs
on Windows, macOS, Linux and in the browser (WASM). Caveat from its README:
"no API or CLI stability promises."

**What it isn't:** remote desktop. It's an encrypted pipe. It *can* carry
RDP or VNC (forward 3389) to a machine that isn't on the tailnet — handy
for general ops, but that isn't esgee's job, and it doesn't fix the
hotkeys-in-RDP problem (CAPTURE-ANYWHERE.md does).

**Where it fits esgee**, best fit first:

1. **Lend a project to a sandboxed agent.** Cloud agents (Claude Code on
   the web, CI runners, a contractor's container) can't reach Ben's
   tailnet. "Lend project…" would start a project-scoped, read-only
   endpoint on loopback, run `tailcat serve` in front of it, and show the
   `tc…` address plus a scoped token. The agent connects and speaks the
   existing HTTP protocol (`/recent`, `/meta`, `/file`, filtered to the
   project). "Stop lending" — or quitting esgee — kills the address for
   good. Project scope, an expiry and an ephemeral key keep the blast radius
   small.
2. **Team shares without a shared tailnet.** A share node with a persistent
   tailcat key gives members a stable address without joining Ben's
   tailnet. That's one answer to SHARES.md's open question of whether
   Tailscale is the substrate or one transport. Relays are Tailscale's
   public DERP servers unless self-hosted.
3. **One-off send to a person outside the mesh.** `serve files` on a temp
   folder of selected captures works, but the recipient needs the tailcat
   CLI (or a hosted WASM page). Too much friction to beat Slack for people;
   fine for agents and engineers.

**Implementation shape:** shell out to the `tailcat` CLI the same way
`Tailscale.cs` wraps the `tailscale` CLI — no Go inside the .NET app. Pin a
version because of the stability caveat. Treat `tc…` addresses as secrets
and never log them (the same rule as PeerToken and PINs). The
tailcat-facing listener binds loopback only; the peer server keeps binding
only the Tailscale IP.

**Spike** (an hour or so, before any product work): install tailcat on
alphalfa, `tailcat serve 43117:<tailscale-ip>:43117`, then from a machine
off the tailnet `tailcat forward` and `curl -H "X-Esgee-Token: …"
localhost:<port>/ping`. That proves the transport. The product version needs
the project-scoped endpoint, because the spike exposes the whole archive to
anyone holding the address and token.

## Open questions for Ben

1. **Where does the project folder live?** Repo-local `.esgee/` (locally
   ignored), a central `~/esgee/projects/<name>/`, or user-picked every
   time. *Recommendation: repo-local when the folder is a git repo,
   otherwise wherever he points it.*
2. **How do notes work?** A dedicated "capture with note" chord plus a
   click-to-note on cards, or a prompt on every capture while a project is
   active. *Recommendation: the chord plus click-to-note. Prompting every
   time breaks the paste flow (see above).*
3. **Does an active project change what goes on the clipboard?** For
   example, the image path plus note text instead of the bitmap.
   *Recommendation: no. The clipboard stays the image; projects are purely
   additive.*
4. **Do projects sync across peers?** *Recommendation: not in v1 — the
   active project is per machine. Later, project rows can ride proto 2 as
   optional fields.*

## Build order

1. Schema, plus window/app metadata on captures.
2. Active project + folder filing + sidecar + inbox.jsonl, with a tray
   submenu as the only UI.
3. Shelf chip, card note, capture-with-note chord.
4. CLI verbs, the Claude Code hook, "Connect this project to Claude Code…".
5. Archive filter and "Add to project".
6. MCP server; Tailcat lending spike.
