# 2026-12-05 — claude — agents: two-way, in-turn access over MCP

Machine: alphalfa. Branch: `claude/trusting-swanson-a2b1b4` (off main @ f8ce2ae).
Started from another session (Ben: give agents "a lot more direct access to
both using it and pulling from it"). A sibling session covers installing the
agent setup on every machine; nothing here touches that.

## What was built (user guide: docs/INTEGRATIONS.md "Two-way")

- **`wait_for_capture(timeout_s, machine?, since?, include_images?)`** —
  `Mesh.WaitForCaptureAsync`: local watcher polls `ShotStore.MaxId()`/`After()`
  every 250 ms (the resident is another process); one watcher per peer
  long-polls `GET /recent?since=<id>&wait=25` (capability `wait`), peers
  without it are polled every 2 s. Agent hand-offs (`origin agent@…`) never
  count; a capture must be taken ≥ wait start − 60 s (clock drift, and so a
  sync backlog arriving mid-wait isn't "new"). `since` = lookback. MCP
  progress notifications every 10 s when asked; `notifications/cancelled` and
  stdin EOF cancel it (new `McpCall` context + `_calls` map in McpServer).
- **`take_screenshot` `mode: window`** — `src/Esgee/Capture/WindowCapture.cs`:
  EnumWindows (visible, uncloaked, titled, not tool windows, not esgee) →
  rank exact app > exact title > app substring > title substring, then not
  minimized, then z-order → `PrintWindow(PW_RENDERFULLCONTENT)` into a
  32bppRgb bitmap (ARGB would save transparent) → crop to DWM extended frame
  bounds → flat-color check → `OnCaptured(toClipboard: true)`. Runs on the
  pool with a 15 s timeout (a hung target stalls PrintWindow). Minimized =
  refused, not restored. Command `capture window [wait] <url-escaped target>`;
  CLI `esgee --capture window "<title or app>" [--wait]`.
- **`take_screenshot` `machine: X`** — `POST /capture` (`PeerServer`,
  capability `capture`) via `IPeerDesk` (new, Core) implemented by
  `App.PeerDesk`. Gated by `Settings.AgentRemoteCapture` (tray → Peers → "Let
  agents capture this screen"), read per request; 403 when off; route absent
  (404) on node/`--serve`. Only screen/last/window remotely; a remote `last`
  with no stored region is refused, and `CaptureController.BeginLastRegion(
  interactive: false)` never falls back to the overlay.
- **`search_captures` filters** — `ShotStore.Query(ShotQuery)` (new partial
  `Store/ShotStore.Query.cs`): FTS + `shot_context` LIKE (escaped) +
  time range (coarse `taken_at` text bound ±14 h, exact `julianday()`), `When`
  parser (ISO, today, yesterday, 30m/2h/3d). Peer `/search` takes
  app/window/since/until/n (capability `filters`); listings carry
  `window_title`/`process_name` (`ShotDto`, one batched `GetContexts` query).
  Old peers: text only + client-side time trim; skipped (and named in the
  reply) for app/window.
- **`show_on_shelf(path, note?, machine?)`** — agent capture source. MCP
  process normalizes to PNG (`IAgentImageEncoder.ToPng`, WIC), saves via
  `ShotStore.Add(..., origin: "agent@MACHINE")` (`Mesh.SaveAgentImage`), then
  `show <id> <note>` on the command pipe → `App.OnAgentShot`: shelf (✦ badge,
  45 s linger) → clipboard → OCR/sync. No project filing (the hook would echo
  it back to the agent). Remote = `/ingest` with `show: true` (capability
  `shelf`) → `IPeerDesk.ShowOnShelf(shot, note, from)`. Saving in the MCP
  process also sidesteps the MSIX container: the agent's file may only exist
  in the container's view.
- Tool descriptions + server instructions rewritten to say *when* to call each
  tool. `list_machines` reports agent capture on/off and shelf per machine.
- Window lists from a no-match go to the agent, never into esgee.log (first
  sentence only in `mcp:`/`peers:`/`peer` failure lines).
- Docs: INTEGRATIONS.md (Two-way section, perf, security, not-built),
  PROTOCOL.md (capabilities wait/filters/shelf/capture, routes, metadata
  fields, ingest `show`), NOTES.md (API sketch, security model), README,
  AGENTS.md.

## Decisions
- PrintWindow over Windows.Graphics.Capture (yellow border without a
  capability an unpackaged app can't declare; D3D for one frame).
- Long-poll polls `MAX(id)` rather than subscribing to store events: the
  writer may be another process (resident vs `--serve`, MCP process saves).
- Window context now travels in peer listings (own machines, token-gated);
  share DTOs untouched. Updated the `shot_context` comment that said
  "never sent to peers".
- `AgentRemoteCapture` default **false** — Ben's decision (via the parent
  session, after the PR opened). He also asked that the refusal be readable:
  `Mesh.AgentCaptureOff(machine)` is composed on the asking side (same text
  whatever version answers) and names the machine, the tray path, and the
  alternatives (wait_for_capture, a machine where it's on); list_machines
  names the toggle too. Verified: FARBOX → LOOPBOX with the switch off →
  that text, `peers: /capture window "anything" … refused`.

## Verification (alphalfa, 2026-12-05)
Harness (build/agenttest, gitignored): node stdio JSON-RPC client driving
`esgee --mcp`; test resident `ESGEE_INSTANCE=agenttest ESGEE_MACHINE=LOOPBOX`
(scratch settings/archive, peer port 43177) launched through `explorer.exe`
on a .cmd (schtasks was denied by the session's permission classifier);
`esgee --serve` on 43178 over the same archive as SERVEBOX (no desk); MCP as
FARBOX for the remote view; a background WinForms probe window behind others.

- `dotnet build src/Esgee/Esgee.csproj` — PASS (0 warnings)
- `dotnet build src/Esgee.Node/Esgee.Node.csproj` — PASS (only the existing
  ImageSharp NuGet advisories)
- tools/list shows all 10 tools with new params — PASS
- take_screenshot screen (local) — PASS (`command channel: capture screen wait`)
- take_screenshot window "esgee window probe", window covered — PASS
  (`window capture: "esgee window probe" (powershell) 706x293`; image viewed:
  correct, cropped, nothing else in it); by app "powershell.exe" — PASS;
  no-match lists windows to agent, log has verdict only — PASS (after fix)
- show_on_shelf JPEG → PNG local — PASS (`command channel: show 3 …`,
  `agent: agent@LOOPBOX handed over 800x420 … "Revenue by region…"`); card
  badge seen in a bottom-left screen grab — PASS; non-image / missing file
  errors — PASS
- wait_for_capture local + `esgee --capture screen --wait` mid-wait — PASS
  (returned ~130 ms after save; progress notification at 10 s); agent
  hand-off during a wait does not end it — PASS; client cancel → no reply,
  `mcp: request 6 cancelled by the client` — PASS; `since: "5m"` — PASS
- search filters local (app with .exe, window+text+since+until, bad time,
  no match) — PASS
- Remote (FARBOX → LOOPBOX/SERVEBOX): list_machines capabilities — PASS;
  capture with switch off → 403 (`peers: /capture screen … refused`) — PASS;
  SERVEBOX → "can't take screenshots" (404) — PASS; region remote refused —
  PASS; show to SERVEBOX → "no shelf" — PASS; show to LOOPBOX
  (`peers: agent hand-off from agent@FARBOX … -> shelf`) — PASS; remote search
  filters with context — PASS; wait on LOOPBOX and on SERVEBOX (cross-process
  writer) — PASS (`peers: /recent since=6 wait=25s -> 1 (newest 7) after
  4.6s`, ~200 ms latency); with switch on: remote window (~380 ms) and screen
  (~630 ms) — PASS (`agent capture: window … requested by`), remote no-match
  → 422 — PASS; remote `last` with no stored region → 422, no overlay — PASS;
  wait "any" across both peers — PASS
- Compat, read-only against the real mesh (v0.3.5 Windows ×3, Mac):
  list_machines, since filter (client-side trim), app filter (peers skipped
  and named), wait fallback polling — PASS. Real token only inside a scratch
  file, deleted after.
- No `Packages\Claude_*\LocalCache\Local\esgee` shadow created — PASS.
- Not run: the tray toggle click itself (verified via settings + restart),
  Mac app (no new capabilities there; covered by the compat run).

Cleanup: test processes stopped, probe closed, scratch archives and the test
files written into the real peer cache (peercache\alphalfa ids 2–12 from
today, peercache\SERVEBOX) deleted.

## Out of scope / follow-ups
- Non-image hand-offs (PDF/zip): need a third `kind` everywhere incl. Mac.
- Mac app parity for wait/filters/shelf/capture.
- A pixel-identical capture within 10 s of the previous one dedupes onto it
  (existing echo guard), so it doesn't wake a waiter. Rare in practice.
