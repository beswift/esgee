# 2026-12-22 — claude — Mac app never pairs or sees other machines

Machine: alphalfa, working on blackbook over SSH.
Branch: `mac-peer-ats` (off main @ 50cd8e9).

## Ask
Ben: every Windows machine can browse the Mac's archive, but the Mac never
pairs and can't show other machines' captures. It also "still says 0.0.0".

## Findings
- **Cause: App Transport Security.** The Swift app calls peers with
  `URLSession` over `http://100.x.y.z:43117`, and `Info.plist` had no ATS
  exception, so macOS refuses each request before it leaves the Mac
  (NSURLErrorDomain -1022). Requests to the Mac's own address are exempt.
  That is why every GUI discovery since August logged `found 1`, and why the
  Mac could host a pairing but never join one.
- `PeerClient.discover` used `try?` and `tryPair` had a bare `catch`, so the
  refusal was reported as "offline" / "no machine is offering a PIN".
- **Not Local Network permission.** com.esgee.mac is already allowed there.
- **Agents on the Mac were unaffected.** The bundled `esgee-node` is .NET and
  finds 4 machines from the same settings and token.
- **0.0.0:** the installed and running app is 0.3.8. Old 0.0.0 copies remain
  on the Mac (Xcode DerivedData, `~/esgee-mac-backup-2026-11-28`,
  `~/esgee-mac-backup-2026-12-12`, `~/esgee-build/dd`). One was launched on
  2026-12-18 at 10:41 and quit because esgee was already running.

## Decisions
- **`ts.net` exception plus addressing by MagicDNS name.** Measured on macOS
  15.7.9 with throwaway signed bundles against a closed port, where -1022
  means ATS refused and any other code means it let the request through:

  | Exception | Refused |
  |---|---|
  | `100.64.0.0/10` | 148 of 160 |
  | the four exact IPs | 0 of 160 |
  | `NSAllowsArbitraryLoads` | 0 of 160 |
  | `ts.net` + subdomains | 0 of 780 |

  The range was the first choice, and two early runs passed by luck. The app
  harness below caught it. Exact IPs would tie the build to one tailnet;
  arbitrary loads would turn ATS off for the whole app. With `ts.net`,
  `http://example.com` and a bare tailnet IP both stay refused.
- Failed probes are logged, except the everyday ones (timed out, connection
  refused, connection lost, cancelled).
- Built as 0.3.8.1 so the menu shows which build is running. It is not a
  tagged release.

## Files
- `mac/project.yml`, `mac/Resources/Info.plist`: the exception (XcodeGen isn't
  on blackbook, so both were edited by hand and must stay in step).
- `mac/Sources/Peers/Tailnet.swift`: `dnsName`, `urlHost`.
- `mac/Sources/Peers/PeerClient.swift`: names in peer URLs, hand-typed tailnet
  IPs swapped for names (peers and sync target), probe failures logged.
- `docs/MAC.md`: "Peer layer".

## Verification
- App harness on blackbook: the app's real Swift sources plus a small `main`,
  real settings and token, in a throwaway bundle carrying each Info.plist.
  Each round runs discover, `/recent` and `/thumb` on every machine found.
  - shipped plist, IP addressing: found 1; every other probe logs -1022.
    Bug reproduced.
  - range exception: found 4, then one `/recent` refused and two thumbnails
    missing. **FAIL**, design dropped.
  - `ts.net` exception, name addressing: 12 of 12 rounds found 4 (alphalfa,
    HQ, SwiftHub, blackbook); 48 of 48 listings and thumbnails. **PASS**
  - sync target as name, IP, IP:port and URL all resolve to the name; a
    hand-typed `Manual=<tailnet IP>` folds into HQ; a LAN address is
    unchanged. **PASS**
- Release build of 0.3.8.1 on blackbook, signed Apple Development, clean
  derived data. **PASS**
  - A second build into the same derived data fails in
    `bundle-esgee-node.sh`: `out/libSkiaSharp.dylib: No such file or
    directory`. Not caused by this branch and not fixed here; use a fresh
    `-derivedDataPath`.
- Installed to `/Applications` on blackbook 2026-12-22 00:27; the previous app,
  settings and index are in `~/esgee-mac-backup-2026-12-22`. Log shows
  `esgee v0.3.8.1 up`, serving on the tailnet, agents connected; the Screen
  Recording grant still reads allowed. **PASS**
- Not run: the installed app's own archive window and "Pair with another
  machine…", which need someone at the Mac. Opening the archive should log
  `archive window: v0.3.8.1` and then `discovery probed … found 4`.
- Not run: `dotnet build` of the Windows app and node; no C# changed.

## Out of scope
- The old 0.0.0 copies on blackbook were left in place.
- minimax's node answers 401: it uses its own token and isn't in the mesh.
