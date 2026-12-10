using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Esgee.Store;

namespace Esgee.Peers;

/// <summary>A peer we can talk to: display name + the base URL its API lives
/// at (e.g. http://100.72.104.102:43117). The URL is opaque past construction
/// — routes are appended to it, never rebuilt from host/port parts, so a
/// future https endpoint with a path differs only in this string
/// (docs/PROTOCOL.md "Addressing").</summary>
public sealed record PeerInfo(string Name, string BaseUrl)
{
    public override string ToString() => Name;
}

/// <summary>A peer answered, but with a refusal (status + its own reason) —
/// "agent capture is off", "busy", "no window matches". Callers show the
/// reason; it is written for a person to act on.</summary>
public sealed class PeerRefusedException(int status, string reason) : Exception(reason)
{
    public int Status { get; } = status;
}

/// <summary>
/// Client side of the peer API. One instance per peer; all calls are async and
/// safe from any thread — the archive window keeps its dispatcher clean by
/// doing every network hop through Task-returning methods here.
///
/// Files fetched from a peer land in a local cache
/// (%LOCALAPPDATA%\esgee\peercache\&lt;peer&gt;\) so drag-out can hand
/// CF_HDROP a REAL local file — a drop target can't stream from a tailnet.
/// </summary>
public sealed class PeerClient : IDisposable
{
    private readonly HttpClient _http;

    public PeerInfo Peer { get; }

    public PeerClient(PeerInfo peer, string token)
    {
        Peer = peer;
        _http = new HttpClient
        {
            // Trailing slash + relative route paths = true concatenation, so a
            // base URL that carries a path (a hosted relay) keeps working.
            BaseAddress = new Uri(peer.BaseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromMinutes(5), // big MP4 pulls over a relay link
        };
        _http.DefaultRequestHeaders.Add(PeerProtocol.TokenHeader, token);
    }

    public static string CacheRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "esgee", "peercache");

    // ---- queries ------------------------------------------------------------

    public async Task<PingDto?> PingAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        return await _http.GetFromJsonAsync<PingDto>("ping", PeerProtocol.Json, cts.Token);
    }

    public async Task<List<ShotDto>> RecentAsync(int n)
    {
        var list = await _http.GetFromJsonAsync<List<ShotDto>>(
            $"recent?n={n}", PeerProtocol.Json) ?? [];
        Log.Info($"peer {Peer.Name}: /recent n={n} -> {list.Count} items");
        return list;
    }

    public async Task<List<ShotDto>> SearchAsync(string query)
    {
        var list = await _http.GetFromJsonAsync<List<ShotDto>>(
            $"search?q={Uri.EscapeDataString(query)}", PeerProtocol.Json) ?? [];
        Log.Info($"peer {Peer.Name}: /search \"{query}\" -> {list.Count} items");
        return list;
    }

    /// <summary>Filtered search. Filters are sent only to a peer that
    /// advertises "filters" (<paramref name="peerFilters"/>); an older one gets
    /// the text alone and the caller applies the time range to the answer.</summary>
    public async Task<List<ShotDto>> SearchAsync(ShotQuery query, int n, bool peerFilters, CancellationToken ct = default)
    {
        var url = new System.Text.StringBuilder($"search?q={Uri.EscapeDataString(query.Text ?? "")}&n={n}");
        if (peerFilters)
        {
            if (query.NormalizedApp is { } app) url.Append("&app=").Append(Uri.EscapeDataString(app));
            if (!string.IsNullOrWhiteSpace(query.Window)) url.Append("&window=").Append(Uri.EscapeDataString(query.Window));
            if (query.Since is { } since) url.Append("&since=").Append(Uri.EscapeDataString(since.ToUniversalTime().ToString("o")));
            if (query.Until is { } until) url.Append("&until=").Append(Uri.EscapeDataString(until.ToUniversalTime().ToString("o")));
        }
        var list = await _http.GetFromJsonAsync<List<ShotDto>>(url.ToString(), PeerProtocol.Json, ct) ?? [];
        Log.Info($"peer {Peer.Name}: /search {(peerFilters ? query.ToString() : $"\"{query.Text}\"")} -> {list.Count} items");
        return list;
    }

    /// <summary>GET /recent?since=&amp;wait= (capability "wait"): rows newer than
    /// the cursor, held open up to <paramref name="waitSeconds"/> while there
    /// are none. Newest first, like /recent.</summary>
    public async Task<List<ShotDto>> RecentSinceAsync(long since, int waitSeconds, int n, CancellationToken ct)
    {
        var list = await _http.GetFromJsonAsync<List<ShotDto>>(
            $"recent?since={since}&wait={waitSeconds}&n={n}", PeerProtocol.Json, ct) ?? [];
        Log.Info($"peer {Peer.Name}: /recent since={since} wait={waitSeconds}s -> {list.Count} items");
        return list;
    }

    /// <summary>POST /capture (capability "capture"): that machine takes a
    /// screenshot now and answers with its metadata. Failures come back as
    /// <see cref="PeerRefusedException"/> carrying the server's own reason.</summary>
    public async Task<ShotDto> CaptureAsync(CaptureRequest request, CancellationToken ct = default)
    {
        using var body = new StringContent(JsonSerializer.Serialize(request, PeerProtocol.Json),
            System.Text.Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync("capture", body, ct);
        if (!response.IsSuccessStatusCode)
        {
            var reason = await ErrorText(response, ct);
            Log.Warn($"peer {Peer.Name}: /capture {request.Mode} -> {(int)response.StatusCode} {reason.Split(". ")[0]}");
            throw new PeerRefusedException((int)response.StatusCode, reason);
        }
        var dto = await response.Content.ReadFromJsonAsync<ShotDto>(PeerProtocol.Json, ct)
                  ?? throw new HttpRequestException("empty capture response");
        Log.Info($"peer {Peer.Name}: /capture {request.Mode} -> shot {dto.Id}");
        return dto;
    }

    private static async Task<string> ErrorText(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("error", out var e) && e.GetString() is { } s) return s;
        }
        catch (JsonException) { }
        return text.Length > 0 ? text : response.ReasonPhrase ?? "request failed";
    }

    public Task<ShotDto?> MetaAsync(long id)
        => _http.GetFromJsonAsync<ShotDto?>($"meta/{id}", PeerProtocol.Json);

    /// <summary>Projects that live on that machine (capability "projects";
    /// older peers 404, which callers treat as none).</summary>
    public async Task<List<ProjectDto>> ProjectsAsync()
        => await _http.GetFromJsonAsync<List<ProjectDto>>("projects", PeerProtocol.Json) ?? [];

    /// <summary>GET /health (capability "health"): the machine's own account
    /// of its hotkeys, capture triggers, drags, and recent problems.</summary>
    public Task<Diagnostics.HealthDto?> HealthAsync()
        => _http.GetFromJsonAsync<Diagnostics.HealthDto?>("health", PeerProtocol.Json);

    public Task<byte[]> ThumbAsync(long id)
        => _http.GetByteArrayAsync($"thumb/{id}");

    // ---- local materialization ----------------------------------------------

    /// <summary>Cache path this peer's shot will occupy locally. Prefixed with
    /// the id so two same-named captures from different days can't collide.
    /// FileName is wire data — a hostile or compromised server could send
    /// "..\..\Start Menu\…\x.bat" — so it is flattened through Sanitize (path
    /// separators and every other invalid file-name char become '_') before it
    /// may name a file under the cache. The numeric id prefix already blocks a
    /// rooted path; Sanitize closes the relative-traversal half.</summary>
    public string CachePathFor(ShotDto shot)
        => Path.Combine(CacheRoot, Sanitize(Peer.Name), $"{shot.Id}_{Sanitize(shot.FileName)}");

    public bool IsCached(ShotDto shot) => File.Exists(CachePathFor(shot));

    /// <summary>
    /// Downloads the shot's file (and, for recordings, the GIF + preview-frame
    /// siblings) into the peer cache, then returns a Shot pointing at the LOCAL
    /// copy — from there the ordinary DragSource/preview code paths work
    /// unchanged. No-op when already cached.
    /// </summary>
    public async Task<Shot> EnsureLocalAsync(ShotDto shot)
    {
        var dest = CachePathFor(shot);
        if (!File.Exists(dest))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

            await DownloadAsync($"file/{shot.Id}", dest);
            if (shot.Kind == "video")
            {
                if (shot.HasGif)
                    await DownloadAsync($"file/{shot.Id}?alt=gif", Path.ChangeExtension(dest, ".gif"));
                await DownloadAsync($"file/{shot.Id}?alt=thumb", dest + ".png", optional: true);
            }

            Log.Info($"peer {Peer.Name}: cached shot {shot.Id} -> {dest} " +
                     $"({new FileInfo(dest).Length / 1024} KB)");
        }

        return ToLocalShot(shot, dest);
    }

    public Shot ToLocalShot(ShotDto shot, string localPath) => new(
        shot.Id, localPath, DateTimeOffset.Parse(shot.TakenAt),
        shot.Width, shot.Height, shot.Sha256, shot.Kind, shot.DurationMs,
        shot.Origin.Length > 0 ? shot.Origin : Peer.Name);

    private async Task DownloadAsync(string route, string dest, bool optional = false)
    {
        // Unique per attempt — two fetches of the same shot (Entry replaced by
        // a refresh mid-prefetch, or a second archive process) must not fight
        // over one temp name or delete each other's in-flight file.
        var tmp = dest + "." + Guid.NewGuid().ToString("N")[..8] + ".part";
        try
        {
            using var response = await _http.GetAsync(route, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                if (optional) return;
                throw new HttpRequestException($"{route}: {(int)response.StatusCode}");
            }
            await using (var fs = File.Create(tmp))
                await response.Content.CopyToAsync(fs);
            try
            {
                File.Move(tmp, dest, overwrite: true);
            }
            catch (Exception) when (File.Exists(dest))
            {
                // Two racing moves can collide on the destination itself; the
                // bytes are identical, so whoever landed is right.
            }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    // ---- push ---------------------------------------------------------------

    /// <summary>POST /ingest: the media file plus its JSON sidecar (and any
    /// recording siblings). The receiver dedupes by sha256, so retries are safe.</summary>
    public async Task<IngestResult> IngestAsync(
        IngestMeta meta, string filePath, string? gifPath, string? thumbPath)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(JsonSerializer.Serialize(meta, PeerProtocol.Json)), "meta");
        form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(filePath)),
            "file", Path.GetFileName(filePath));
        if (gifPath is not null && File.Exists(gifPath))
            form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(gifPath)),
                "gif", Path.GetFileName(gifPath));
        if (thumbPath is not null && File.Exists(thumbPath))
            form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(thumbPath)),
                "thumb", Path.GetFileName(thumbPath));

        using var response = await _http.PostAsync("ingest", form);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<IngestResult>(PeerProtocol.Json)
               ?? throw new HttpRequestException("empty ingest response");
    }

    /// <summary>POST /ingest of bytes held in memory — an agent's hand-off,
    /// normalized to PNG before it leaves the agent's machine.</summary>
    public async Task<IngestResult> IngestAsync(IngestMeta meta, byte[] file, string fileName, CancellationToken ct = default)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(JsonSerializer.Serialize(meta, PeerProtocol.Json)), "meta");
        form.Add(new ByteArrayContent(file), "file", fileName);
        using var response = await _http.PostAsync("ingest", form, ct);
        if (!response.IsSuccessStatusCode)
            throw new PeerRefusedException((int)response.StatusCode, await ErrorText(response, ct));
        return await response.Content.ReadFromJsonAsync<IngestResult>(PeerProtocol.Json, ct)
               ?? throw new HttpRequestException("empty ingest response");
    }

    // ---- discovery ----------------------------------------------------------

    /// <summary>
    /// Peers worth showing in the machine switcher: every tailnet node (from
    /// `tailscale status --json`) that answers /ping with our token, plus any
    /// manual Settings.Peers entries ("name=host:port" or "host:port"). Probes
    /// run in parallel with a short timeout; offline nodes just don't appear.
    /// Includes this machine itself when its own server is up — that self-peer
    /// loopback is the supported way to test the peer layer with one machine.
    /// </summary>
    public static async Task<List<(PeerInfo Info, PingDto Ping)>> DiscoverAsync(Settings settings)
    {
        var probes = CandidatePeers(settings)
            .Select(async info =>
            {
                try
                {
                    // Construction inside the try: one malformed entry must not
                    // fault the batch and hide every healthy peer.
                    using var client = new PeerClient(info, settings.PeerToken);
                    var ping = await client.PingAsync(TimeSpan.FromSeconds(2));
                    return ping is { App: "esgee" } ? (info, ping) : ((PeerInfo, PingDto)?)null;
                }
                catch
                {
                    return null; // not running esgee peers, or offline — fine
                }
            })
            .ToList();

        var results = await Task.WhenAll(probes);
        var found = results.Where(r => r is not null).Select(r => r!.Value).ToList();
        Log.Info($"peers: discovery probed {probes.Count} candidates, found {found.Count}");
        return found;
    }

    /// <summary>Everywhere a peer might live: online tailnet nodes (self
    /// included — the loopback config is supported) plus manual Settings.Peers
    /// entries, deduped by address. Shared by discovery and pairing.</summary>
    public static List<PeerInfo> CandidatePeers(Settings settings)
    {
        var candidates = new List<PeerInfo>();

        foreach (var node in Tailscale.Nodes().Where(n => n.Online))
            candidates.Add(new PeerInfo(node.HostName, $"http://{node.Ip}:{settings.PeerPort}"));

        foreach (var entry in settings.Peers)
        {
            var name = entry;
            var addr = entry;
            var eq = entry.IndexOf('=');
            if (eq > 0) { name = entry[..eq]; addr = entry[(eq + 1)..]; }

            if (ToBaseUrl(addr, settings.PeerPort) is { } url)
                candidates.Add(new PeerInfo(name, url));
            else
                Log.Warn($"peers: ignoring malformed Peers entry '{entry}'");
        }

        return candidates.DistinctBy(c => c.BaseUrl).ToList();
    }

    /// <summary>Manual-entry address → base URL, or null when the entry can't
    /// name an endpoint (truncated paste, non-numeric port). Full http(s) URLs
    /// pass through (an endpoint may carry a path); bare "host" and
    /// "host:port" expand to the same http://host:port they always have.
    /// Validated here so one bad settings entry is dropped at the edge instead
    /// of throwing later inside a batch of healthy peers.</summary>
    public static string? ToBaseUrl(string addr, int defaultPort)
    {
        addr = addr.Trim();
        if (!addr.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !addr.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var port = defaultPort;
            var colon = addr.LastIndexOf(':');
            if (colon > 0 && int.TryParse(addr[(colon + 1)..], out var p))
            {
                port = p;
                addr = addr[..colon];
            }
            addr = $"http://{addr}:{port}";
        }

        addr = addr.TrimEnd('/');
        return Uri.TryCreate(addr + "/", UriKind.Absolute, out _) ? addr : null;
    }

    /// <summary>Sync-target / --check-peer address → base URL. Accepts
    /// everything ToBaseUrl does plus bare tailnet machine names, which
    /// resolve through `tailscale status`. Null when the entry is malformed
    /// or the name isn't on the tailnet right now. Can shell out — keep off
    /// the UI thread.</summary>
    public static string? ResolveTargetUrl(string target, int defaultPort)
    {
        target = target.Trim();
        if (!target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var host = target;
            var port = defaultPort;
            var colon = target.LastIndexOf(':');
            if (colon > 0 && int.TryParse(target[(colon + 1)..], out var p))
            {
                host = target[..colon];
                port = p;
            }

            if (!IPAddress.TryParse(host, out _))
            {
                var node = Tailscale.Nodes().FirstOrDefault(n =>
                    n.HostName.Equals(host, StringComparison.OrdinalIgnoreCase));
                if (node is null) return null;
                host = node.Ip;
            }
            target = $"{host}:{port}";
        }

        return ToBaseUrl(target, defaultPort);
    }

    // ---- pairing ------------------------------------------------------------

    public enum PairOutcome
    {
        Paired,
        WrongPin,    // a pairing window IS open over there, but the PIN missed
        NoPairing,   // offline, not esgee, or no pairing window open
    }

    public sealed record PairAttempt(PairOutcome Outcome, PairResult? Result, PeerInfo Peer);

    /// <summary>One POST /pair to one candidate. No token header — the PIN is
    /// the credential; the token is what comes back. Never logs either value.</summary>
    public static async Task<PairAttempt> TryPairAsync(PeerInfo peer, string pin, TimeSpan timeout)
    {
        using var http = new HttpClient { Timeout = timeout };
        try
        {
            var body = new StringContent(
                JsonSerializer.Serialize(new PairRequest(pin, Environment.MachineName), PeerProtocol.Json),
                System.Text.Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync($"{peer.BaseUrl.TrimEnd('/')}/pair", body);

            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                // Only a live pairing session says "wrong pin". A pre-pairing
                // esgee answers every tokenless request 401 with a different
                // error — that's NoPairing, not a missed PIN.
                var text = await resp.Content.ReadAsStringAsync();
                return new(text.Contains("wrong pin") ? PairOutcome.WrongPin
                    : PairOutcome.NoPairing, null, peer);
            }
            if (!resp.IsSuccessStatusCode)
                return new(PairOutcome.NoPairing, null, peer);

            var result = await resp.Content.ReadFromJsonAsync<PairResult>(PeerProtocol.Json);
            return result is { Token.Length: > 0 }
                ? new(PairOutcome.Paired, result, peer)
                : new(PairOutcome.NoPairing, null, peer);
        }
        catch
        {
            return new(PairOutcome.NoPairing, null, peer); // unreachable — fine
        }
    }

    private static string Sanitize(string name)
        => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    public void Dispose() => _http.Dispose();
}
