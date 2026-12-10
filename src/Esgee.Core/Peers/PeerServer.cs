using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Esgee.Store;

namespace Esgee.Peers;

/// <summary>
/// The peer API: a deliberately tiny HTTP/1.1 responder on a raw TcpListener,
/// bound ONLY to this machine's Tailscale address. Why hand-rolled:
/// HttpListener on a non-localhost prefix needs a netsh URL ACL (admin —
/// unacceptable for a per-user app), and embedding Kestrel adds the ASP.NET
/// Core framework to every self-contained update (~40 MB — the same reason
/// ffmpeg isn't bundled). Eight fixed routes for one trusted client don't
/// need a framework.
///
/// Security model: reachability = tailnet membership (WireGuard-encrypted,
/// invite-only), authorization = the shared PeerToken on every request.
/// Never binds 0.0.0.0; if the Tailscale IP can't be determined the server
/// simply doesn't start.
/// </summary>
public sealed class PeerServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly ShotStore _store;
    private readonly IThumbEncoder _thumbs;
    private readonly byte[] _token;
    private readonly string _tokenString;
    private readonly CancellationTokenSource _cts = new();

    // What this implementation serves (docs/PROTOCOL.md "Capability
    // negotiation"): the peer routes, over an archive that may hold
    // recordings, plus the agent routes. "shelf" and "capture" depend on the
    // desk (a resident, not the node) and on the user's switch, so the list is
    // computed per /ping. No share or annotate routes here. "health" = GET
    // /health (2026-12); `--doctor --from` skips machines that don't list it.
    private static readonly string[] BaseCapabilities =
        ["peer", "record", "projects", "health", PeerProtocol.CapWait, PeerProtocol.CapFilters];

    private string[] Capabilities()
    {
        if (Desk is not { } desk) return BaseCapabilities;
        return desk.RemoteCaptureAllowed
            ? [.. BaseCapabilities, PeerProtocol.CapShelf, PeerProtocol.CapCapture]
            : [.. BaseCapabilities, PeerProtocol.CapShelf];
    }

    // Long-poll bounds for /recent?since=&wait=. A waiting request holds one
    // connection and polls MAX(id) — a single b-tree seek — four times a second.
    private const int MaxWaitSeconds = 60;
    private static readonly TimeSpan WaitPoll = TimeSpan.FromMilliseconds(250);

    private volatile IPeerDesk? _desk;

    /// <summary>The resident's screen and shelf, lent to agents on other
    /// machines. Null on the node and in --serve: no capture, no shelf.</summary>
    public IPeerDesk? Desk
    {
        get => _desk;
        set => _desk = value;
    }

    /// <summary>What kind of process is serving, as /health reports it: "app"
    /// (the tray resident), "serve" (`esgee --serve`), "node" (esgee-node).</summary>
    public string HostKind { get; set; } = "headless";

    /// <summary>The resident's own state for /health (hotkeys, hot corner).
    /// Called on a connection thread; the resident marshals to its UI thread
    /// and answers null if that thread doesn't respond in time — which /health
    /// then reports as such, because a wedged UI thread IS the diagnosis.</summary>
    public Func<Task<Diagnostics.AppHealth?>>? AppHealth { get; set; }

    // Non-null only while a pairing window is open — the sole time POST /pair
    // is routed at all (closed, it falls through the token gate like any
    // unknown route). Volatile: set on the UI thread, read on connection
    // worker threads.
    private volatile PairingSession? _pairing;

    public string BoundAddress { get; }

    private PeerServer(TcpListener listener, ShotStore store, string token, string bound,
        IThumbEncoder thumbs)
    {
        _listener = listener;
        _store = store;
        _thumbs = thumbs;
        _token = Encoding.UTF8.GetBytes(token);
        _tokenString = token;
        BoundAddress = bound;
        _ = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Opens the /pair route for this session's lifetime. Called by the
    /// pairing window on open; the session's own expiry/lockout/consumed state
    /// still gates every attempt, so a stale registration can't leak anything.</summary>
    public void BeginPairing(PairingSession session)
    {
        _pairing = session;
        Log.Info($"peers: pairing open — /pair answering until {session.ExpiresAt.ToLocalTime():HH:mm:ss}");
    }

    /// <summary>Closes the /pair route (window closed, expired, or locked out).</summary>
    public void EndPairing(PairingSession session)
    {
        if (ReferenceEquals(_pairing, session))
        {
            _pairing = null;
            Log.Info("peers: pairing closed — /pair disabled");
        }
    }

    /// <summary>Starts the server on the machine's Tailscale IPv4 (or, for the
    /// headless node's --bind, an explicit interface address — loopback is fine
    /// for local testing, the unspecified address never is). Returns null (and
    /// logs why) when tailscale is unavailable or the port is taken — never
    /// falls back to a wider bind.</summary>
    public static PeerServer? TryStart(ShotStore store, string token, int port,
        IThumbEncoder thumbs, string? bindIp = null)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            Log.Warn("peers: no PeerToken set; server not started");
            return null;
        }

        var ip = HttpIo.ResolveBindAddress(bindIp, "peers");
        if (ip is null) return null;

        try
        {
            var listener = new TcpListener(IPAddress.Parse(ip), port);
            listener.Start();
            var bound = $"{ip}:{port}";
            Log.Info($"peers: serving archive on http://{bound} " +
                     (bindIp is null ? "(tailscale interface only)" : "(explicit --bind)"));
            return new PeerServer(listener, store, token, bound, thumbs);
        }
        catch (Exception ex)
        {
            Log.Error($"peers: failed to bind {ip}:{port}: {ex.Message}");
            return null;
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                Log.Warn($"peers: accept failed: {ex.Message}");
                continue;
            }

            _ = Task.Run(() => HandleConnectionAsync(client));
        }
    }

    private async Task HandleConnectionAsync(TcpClient client)
    {
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        try
        {
            client.ReceiveTimeout = 30_000;
            client.SendTimeout = 60_000;
            using var stream = client.GetStream();

            var request = await HttpRequest.ReadAsync(stream, _cts.Token);
            if (request is null) return;

            // Bodies are Content-Length framed only (docs/PROTOCOL.md
            // "Transport"). A chunked body would silently parse as empty and
            // fail downstream as a baffling 400 — refuse it by name instead.
            if (request.Headers.TryGetValue("Transfer-Encoding", out var te) &&
                te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                Log.Warn($"peers: 411 {request.Method} {request.RawPath} from {remote} (chunked body)");
                await WriteJsonAsync(stream, 411, new { error = "content-length required" });
                return;
            }

            // /pair is the one PIN-authenticated route — the caller doesn't
            // have the token yet; getting it is the point. Only while a window
            // is open, though: closed, the route must be indistinguishable
            // from one that doesn't exist (401 without a token, 404 with one),
            // or any host that can reach the port could fingerprint an esgee
            // server and its pairing state without holding a token.
            if (request.Method == "POST" && request.Path == "/pair" &&
                _pairing is { Active: true })
            {
                await HandlePairAsync(stream, request, remote);
                return;
            }

            if (!Authorized(request))
            {
                Log.Warn($"peers: 401 {request.Method} {request.RawPath} from {remote}");
                await WriteJsonAsync(stream, 401, new { error = "missing or wrong token" });
                return;
            }

            await RouteAsync(stream, request, remote);
        }
        catch (Exception ex)
        {
            Log.Warn($"peers: connection from {remote} failed: {ex.Message}");
        }
        finally
        {
            client.Dispose();
        }
    }

    private bool Authorized(HttpRequest req)
    {
        if (!req.Headers.TryGetValue(PeerProtocol.TokenHeader, out var supplied))
            return false;
        var bytes = Encoding.UTF8.GetBytes(supplied);
        return bytes.Length == _token.Length &&
               CryptographicOperations.FixedTimeEquals(bytes, _token);
    }

    private async Task RouteAsync(NetworkStream stream, HttpRequest req, string remote)
    {
        var path = req.Path;

        if (req.Method == "GET" && path == "/ping")
        {
            Log.Info($"peers: /ping from {remote}");
            await WriteJsonAsync(stream, 200, new PingDto(
                "esgee", AppVersion.Current, PeerProtocol.Version,
                AppIdentity.Machine, _store.Count(), Capabilities()));
            return;
        }

        if (req.Method == "GET" && path == "/recent")
        {
            var n = Math.Clamp(req.QueryInt("n") ?? 200, 1, 1000);
            if (long.TryParse(req.Query("since"), out var since))
            {
                await HandleRecentSinceAsync(stream, req, remote, since, n);
                return;
            }
            var shots = _store.Recent(n);
            Log.Info($"peers: /recent n={n} -> {shots.Count} from {remote}");
            await WriteJsonAsync(stream, 200, ToDtos(shots));
            return;
        }

        if (req.Method == "GET" && path == "/search")
        {
            var q = req.Query("q") ?? "";
            var n = Math.Clamp(req.QueryInt("n") ?? 200, 1, 200);
            List<Shot> shots;
            ShotQuery? filter = null;
            try
            {
                filter = new ShotQuery
                {
                    Text = q,
                    App = req.Query("app"),
                    Window = req.Query("window"),
                    Since = ParseInstant(req.Query("since")),
                    Until = ParseInstant(req.Query("until")),
                };
                shots = filter.IsEmpty ? _store.Recent(n)
                    : filter.HasContextFilter || filter.Since is not null || filter.Until is not null
                        ? _store.Query(filter, n)
                        : _store.Search(ShotStore.FtsQuery(q), n);
            }
            catch (Exception ex)
            {
                Log.Warn($"peers: /search {filter?.ToString() ?? $"\"{q}\""} failed: {ex.Message}");
                shots = [];
            }
            Log.Info($"peers: /search {filter?.ToString() ?? $"\"{q}\""} -> {shots.Count} from {remote}");
            await WriteJsonAsync(stream, 200, ToDtos(shots));
            return;
        }

        if (req.Method == "POST" && path == "/capture" && Desk is { } desk)
        {
            await HandleCaptureAsync(stream, req, remote, desk);
            return;
        }

        if (req.Method == "GET" && TryId(path, "/meta/", out var metaId))
        {
            if (_store.GetById(metaId) is not { } shot)
            {
                await WriteJsonAsync(stream, 404, new { error = "no such shot" });
                return;
            }
            var (_, text, engine) = _store.GetOcr(shot.Id);
            Log.Info($"peers: /meta/{metaId} from {remote}");
            await WriteJsonAsync(stream, 200, ToDtos([shot])[0] with
            {
                OcrText = text,
                OcrEngineVersion = engine,
            });
            return;
        }

        if (req.Method == "GET" && TryId(path, "/thumb/", out var thumbId))
        {
            if (_store.GetById(thumbId) is not { } shot || !File.Exists(shot.ThumbPath))
            {
                await WriteJsonAsync(stream, 404, new { error = "no thumbnail" });
                return;
            }
            byte[] jpeg;
            try
            {
                jpeg = _thumbs.EncodeThumb(shot.ThumbPath);
            }
            catch (Exception ex)
            {
                Log.Warn($"peers: thumb {thumbId} failed: {ex.Message}");
                await WriteJsonAsync(stream, 500, new { error = "thumbnail failed" });
                return;
            }
            await WriteBytesAsync(stream, 200, "image/jpeg", jpeg);
            return;
        }

        if (req.Method == "GET" && TryId(path, "/file/", out var fileId))
        {
            if (_store.GetById(fileId) is not { } shot)
            {
                await WriteJsonAsync(stream, 404, new { error = "no such shot" });
                return;
            }

            // ?alt=gif → the sibling GIF of a recording; ?alt=thumb → the
            // extracted preview frame beside an MP4. Both exist so a pulling
            // peer can reconstruct the full on-disk shape of a recording.
            var alt = req.Query("alt");
            var filePath = alt switch
            {
                "gif" => shot.GifPath,
                "thumb" => shot.IsVideo && File.Exists(shot.ThumbPath) ? shot.ThumbPath : null,
                _ => shot.Path,
            };
            if (filePath is null || !File.Exists(filePath))
            {
                await WriteJsonAsync(stream, 404, new { error = "file missing" });
                return;
            }

            Log.Info($"peers: /file/{fileId}{(alt is null ? "" : $"?alt={alt}")} " +
                     $"({new FileInfo(filePath).Length / 1024} KB) from {remote}");
            await WriteFileAsync(stream, filePath);
            return;
        }

        if (req.Method == "POST" && path == "/ingest")
        {
            await HandleIngestAsync(stream, req, remote);
            return;
        }

        if (req.Method == "GET" && path == "/health")
        {
            Diagnostics.AppHealth? app = null;
            bool? uiResponsive = null;
            if (AppHealth is { } provider)
            {
                try
                {
                    app = await provider().WaitAsync(TimeSpan.FromSeconds(3));
                    uiResponsive = app is not null;
                }
                catch (TimeoutException) { uiResponsive = false; }
                catch (Exception ex)
                {
                    Log.Warn($"peers: /health app state failed: {ex.Message}");
                }
            }
            var health = Diagnostics.HealthReport.Build(_store, HostKind, app, uiResponsive);
            Log.Info($"peers: /health from {remote}");
            await WriteJsonAsync(stream, 200, health);
            return;
        }

        if (req.Method == "GET" && path == "/projects")
        {
            var projects = _store.Projects().Select(p => new ProjectDto(p.Name, _store.MaxSeq(p.Id))).ToList();
            Log.Info($"peers: /projects -> {projects.Count} from {remote}");
            await WriteJsonAsync(stream, 200, projects);
            return;
        }

        await WriteJsonAsync(stream, 404, new { error = "no such endpoint" });
    }

    /// <summary>POST /pair: redeem the on-screen PIN for the PeerToken. Only
    /// reached while a pairing window is open — closed, the connection handler
    /// lets the route fall through the ordinary token gate so it looks exactly
    /// like a route that doesn't exist. 401 "wrong pin" on a miss, 200 with the
    /// token exactly once. PIN and token values never reach the log — only
    /// outcomes do.</summary>
    private async Task HandlePairAsync(NetworkStream stream, HttpRequest req, string remote)
    {
        var session = _pairing;
        if (session is null || !session.Active)
        {
            // The window closed between the handler's gate and here: answer
            // exactly like any other tokenless request so the race can't leak
            // the route's existence.
            Log.Info($"peers: /pair from {remote} rejected — no pairing in progress");
            await WriteJsonAsync(stream, 401, new { error = "missing or wrong token" });
            return;
        }

        PairRequest? pair = null;
        try { pair = JsonSerializer.Deserialize<PairRequest>(req.Body, PeerProtocol.Json); }
        catch { /* falls through to 400 */ }
        if (pair is null || string.IsNullOrEmpty(pair.Pin))
        {
            await WriteJsonAsync(stream, 400, new { error = "bad pair request" });
            return;
        }

        var machine = string.IsNullOrWhiteSpace(pair.Machine) ? remote : pair.Machine.Trim();
        switch (session.TryRedeem(pair.Pin, machine))
        {
            case PairAttemptResult.Accepted:
                Log.Info($"peers: /pair from {remote} ('{machine}') accepted — PIN consumed, token issued");
                await WriteJsonAsync(stream, 200, new PairResult(_tokenString, Environment.MachineName));
                return;
            case PairAttemptResult.WrongPin:
                Log.Warn($"peers: /pair from {remote} wrong PIN " +
                         $"({session.FailuresSoFar}/{PairingSession.MaxAttempts})");
                await WriteJsonAsync(stream, 401, new { error = "wrong pin" });
                return;
            default:
                // Spent mid-request (consumed, expired, or locked out) — same
                // shape as the closed-window answer, for the same reason.
                Log.Info($"peers: /pair from {remote} rejected — no pairing in progress");
                await WriteJsonAsync(stream, 401, new { error = "missing or wrong token" });
                return;
        }
    }

    private async Task HandleIngestAsync(NetworkStream stream, HttpRequest req, string remote)
    {
        var parts = Multipart.Parse(req);
        if (parts is null)
        {
            await WriteJsonAsync(stream, 400, new { error = "expected multipart/form-data" });
            return;
        }

        var metaPart = parts.FirstOrDefault(p => p.Name == "meta");
        var filePart = parts.FirstOrDefault(p => p.Name == "file");
        if (metaPart is null || filePart is null)
        {
            Log.Warn($"peers: ingest from {remote} missing parts " +
                     $"(got: {string.Join(", ", parts.Select(p => p.Name))})");
            await WriteJsonAsync(stream, 400, new { error = "need 'meta' and 'file' parts" });
            return;
        }

        IngestMeta? meta;
        try
        {
            meta = JsonSerializer.Deserialize<IngestMeta>(metaPart.Body, PeerProtocol.Json);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(stream, 400, new { error = $"bad meta json: {ex.Message}" });
            return;
        }
        if (meta is null || !DateTimeOffset.TryParse(meta.TakenAt, out var takenAt))
        {
            await WriteJsonAsync(stream, 400, new { error = "bad meta" });
            return;
        }

        var sha = Convert.ToHexString(SHA256.HashData(filePart.Body));
        if (!sha.Equals(meta.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            await WriteJsonAsync(stream, 400, new { error = "sha256 mismatch" });
            return;
        }

        var ext = ShotStore.SafeExtension(Path.GetExtension(meta.FileName ?? ""), meta.Kind);

        var dest = _store.PlanIngestPath(takenAt, ext);
        await File.WriteAllBytesAsync(dest, filePart.Body, _cts.Token);

        // Recordings arrive with their sidecar files so the local archive gets
        // the same on-disk shape a native recording has (thumb for the grid,
        // GIF as the paste artifact).
        if (parts.FirstOrDefault(p => p.Name == "gif") is { } gif)
            await File.WriteAllBytesAsync(Path.ChangeExtension(dest, ".gif"), gif.Body, _cts.Token);
        if (parts.FirstOrDefault(p => p.Name == "thumb") is { } thumb)
            await File.WriteAllBytesAsync(dest + ".png", thumb.Body, _cts.Token);

        var (shot, duplicate) = _store.Ingest(dest, sha, takenAt, meta.Width, meta.Height,
            meta.Kind, meta.DurationMs, meta.OcrText, meta.OcrEngineVersion ?? "",
            meta.Origin ?? "");

        if (duplicate)
        {
            // Lost the race (or a retry of an already-landed push): keep the
            // original row, discard the fresh copy.
            try { File.Delete(dest); } catch { }
            try { File.Delete(Path.ChangeExtension(dest, ".gif")); } catch { }
            try { File.Delete(dest + ".png"); } catch { }
            Log.Info($"peers: ingest from {remote} deduplicated (sha match, shot {shot.Id})");
        }
        else
        {
            Log.Info($"peers: ingested {meta.Kind} {shot.Width}x{shot.Height} from " +
                     $"{meta.Origin ?? "?"} -> {shot.Path} (id {shot.Id}, " +
                     $"ocr {(meta.OcrText is null ? "pending" : $"imported from sidecar [{meta.OcrEngineVersion}]")})");
        }

        // Routed to one of this machine's projects (the sender's active project
        // lives here). Filed even when deduplicated — the capture may already
        // have arrived by ordinary sync.
        if (!string.IsNullOrWhiteSpace(meta.Project))
        {
            if (_store.ProjectByName(meta.Project) is { } project)
            {
                _store.SetContext(shot.Id, meta.WindowTitle, meta.ProcessName);
                var origin = meta.Origin ?? remote;
                _ = Task.Run(async () =>
                {
                    try { await Projects.ProjectHub.FileAsync(_store, project, shot, meta.Note, origin); }
                    catch (Exception ex) { Log.Error($"peers: filing shot {shot.Id} into {project.Name} failed: {ex.Message}"); }
                });
            }
            else Log.Warn($"peers: ingest from {remote} names unknown project '{meta.Project}'; kept in archive only");
        }

        // Agent hand-off: the rest of the pipeline (shelf → clipboard → index)
        // belongs to the resident. Shown even when deduplicated — handing the
        // same image over twice is still a request to see it.
        if (meta.Show == true)
        {
            if (Desk is { } desk)
            {
                Log.Info($"peers: agent hand-off from {meta.Origin ?? remote} ({remote}) -> shelf, shot {shot.Id}" +
                         (string.IsNullOrWhiteSpace(meta.Note) ? "" : $" \"{meta.Note}\""));
                try { desk.ShowOnShelf(shot, meta.Note, meta.Origin ?? remote); }
                catch (Exception ex) { Log.Error($"peers: shelf hand-off of shot {shot.Id} failed: {ex.Message}"); }
            }
            else Log.Warn($"peers: ingest from {remote} asked for a shelf card but this server has no shelf; archived only");
        }

        await WriteJsonAsync(stream, 200, new IngestResult(shot.Id, duplicate));
    }

    /// <summary>GET /recent?since=&lt;id&gt;[&amp;wait=&lt;s&gt;]: rows newer than the
    /// cursor, newest first. With wait, an empty answer is held back until a
    /// row lands or the wait (≤ 60 s) runs out — how wait_for_capture on
    /// another machine hears about a capture within a quarter second without
    /// hammering the network. Polls MAX(id) rather than subscribing to the
    /// store: the resident's captures, /ingest arrivals, and a second process
    /// writing the same archive all show up the same way.</summary>
    private async Task HandleRecentSinceAsync(NetworkStream stream, HttpRequest req, string remote, long since, int n)
    {
        var wait = TimeSpan.FromSeconds(Math.Clamp(req.QueryInt("wait") ?? 0, 0, MaxWaitSeconds));
        var started = DateTime.UtcNow;
        var deadline = started + wait;
        while (_store.MaxId() <= since && DateTime.UtcNow < deadline)
            await Task.Delay(WaitPoll, _cts.Token);

        var shots = _store.After(since, n);
        shots.Reverse(); // /recent order: newest first
        var waited = DateTime.UtcNow - started;
        Log.Info($"peers: /recent since={since} wait={wait.TotalSeconds:0}s -> {shots.Count}" +
                 $"{(shots.Count > 0 ? $" (newest {shots[0].Id})" : "")} after {waited.TotalSeconds:0.0}s from {remote}");
        await WriteJsonAsync(stream, 200, ToDtos(shots));
    }

    /// <summary>POST /capture: an agent on another machine takes a screenshot
    /// of this one. Exists only where there is a desk (a resident), and runs
    /// only while the user's "Let agents capture this screen" switch is on —
    /// the token alone grants reading, never acting. Interactive modes
    /// (region, timer) are refused: they would wait on a person who may not be
    /// at this screen, with an overlay over everything until they came back.</summary>
    private async Task HandleCaptureAsync(NetworkStream stream, HttpRequest req, string remote, IPeerDesk desk)
    {
        CaptureRequest? capture = null;
        try { capture = JsonSerializer.Deserialize<CaptureRequest>(req.Body, PeerProtocol.Json); }
        catch { /* 400 below */ }
        var mode = capture?.Mode?.Trim().ToLowerInvariant();
        var window = capture?.Window?.Trim();
        var what = mode == "window" ? $"window \"{window}\"" : mode ?? "?";

        if (!desk.RemoteCaptureAllowed)
        {
            Log.Warn($"peers: /capture {what} from {remote} refused — agent capture is off on this machine");
            await WriteJsonAsync(stream, 403, new
            {
                error = Mesh.AgentCaptureOff(AppIdentity.Machine),
            });
            return;
        }
        if (mode is not ("screen" or "last" or "window") || (mode == "window" && string.IsNullOrEmpty(window)))
        {
            await WriteJsonAsync(stream, 400, new
            {
                error = "mode must be screen, last, or window (with a window title or app); " +
                        "region and timer need a person at that screen and only run locally",
            });
            return;
        }

        Log.Info($"peers: /capture {what} from {remote}");
        string reply;
        try { reply = await desk.CaptureAsync(mode, mode == "window" ? window : null, remote); }
        catch (Exception ex) { reply = "error " + ex.Message; }

        if (reply.StartsWith("ok ", StringComparison.Ordinal) &&
            long.TryParse(reply.Split(' ', 3)[1], out var id) && _store.GetById(id) is { } shot)
        {
            Log.Info($"peers: /capture {what} from {remote} -> shot {shot.Id} {shot.Width}x{shot.Height}");
            await WriteJsonAsync(stream, 200, ToDtos([shot])[0]);
            return;
        }

        var (status, error) = reply switch
        {
            "busy" => (409, "a capture is already in progress on " + AppIdentity.Machine),
            "cancelled" => (409, "the capture didn't complete"),
            // "no window matches…", "no last region…": the request can't be met as asked.
            _ when reply.StartsWith("error no ", StringComparison.Ordinal) => (422, reply[6..]),
            _ => (500, reply.StartsWith("error ", StringComparison.Ordinal) ? reply[6..] : reply),
        };
        // First sentence only: a no-match error lists open window titles, which
        // are for the asking agent, not for the log.
        Log.Warn($"peers: /capture {what} from {remote} failed ({status}): {error.Split(". ")[0]}");
        await WriteJsonAsync(stream, status, new { error });
    }

    /// <summary>Listing DTOs with window context attached (one query for the
    /// whole list). Context goes only to token holders — your own machines.</summary>
    private List<ShotDto> ToDtos(List<Shot> shots)
    {
        var contexts = _store.GetContexts(shots.Select(s => s.Id).ToList());
        return shots.Select(s =>
        {
            contexts.TryGetValue(s.Id, out var c);
            return new ShotDto(
                s.Id, s.FileName, s.TakenAt.ToString("o"), s.Width, s.Height,
                s.Sha256, s.Kind, s.DurationMs, s.Origin, s.GifPath is not null,
                WindowTitle: c.WindowTitle, ProcessName: c.ProcessName);
        }).ToList();
    }

    /// <summary>Filter instants arrive as ISO 8601 (clients resolve "2h" and
    /// "yesterday" on their own clock before asking).</summary>
    private static DateTimeOffset? ParseInstant(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? t
            : throw new ArgumentException($"bad time '{value}' (ISO 8601 expected)");
    }

    private static bool TryId(string path, string prefix, out long id)
    {
        id = 0;
        return path.StartsWith(prefix, StringComparison.Ordinal) &&
               long.TryParse(path.AsSpan(prefix.Length), out id);
    }

    // ---- HTTP plumbing (shared with the node's share server — Http.cs) ------

    private static Task WriteJsonAsync(NetworkStream stream, int status, object body)
        => HttpIo.WriteJsonAsync(stream, status, body);

    private static Task WriteBytesAsync(
        NetworkStream stream, int status, string contentType, byte[] body)
        => HttpIo.WriteBytesAsync(stream, status, contentType, body);

    private static Task WriteFileAsync(NetworkStream stream, string path)
        => HttpIo.WriteFileAsync(stream, path);

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
        Log.Info("peers: server stopped");
    }
}
