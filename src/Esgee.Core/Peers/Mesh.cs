using System.Security.Cryptography;
using Esgee.Store;

namespace Esgee.Peers;

/// <summary>One capture anywhere in the mesh. <see cref="Ref"/> ("MACHINE:ID")
/// is the handle agents pass back to fetch it.</summary>
public sealed record MeshShot(
    string Machine,
    long Id,
    DateTimeOffset TakenAt,
    int Width,
    int Height,
    string Kind,
    long DurationMs,
    string Sha256,
    string? LocalPath,
    PeerInfo? Peer,
    ShotDto? Dto,
    string Origin = "",
    string? WindowTitle = null,
    string? ProcessName = null)
{
    public string Ref => $"{Machine}:{Id}";
    public bool IsLocal => Peer is null;
    public bool IsVideo => Kind == "video";
}

/// <summary>A mesh answer plus what it couldn't cover ("HQ skipped: …").</summary>
public sealed record MeshResult(List<MeshShot> Shots, List<string> Notes);

/// <summary>
/// "Latest" and "search" across this machine and every reachable peer — the
/// layer that lets an agent on SwiftHub look at a capture taken on alphalfa
/// a second ago. Local results never wait on the network; each peer gets a
/// short deadline and a slow or dead one is simply absent from the answer.
/// Synced copies of the same capture (same sha256) collapse to one entry,
/// preferring the local file. Also the agent's way to act on other machines:
/// wait for their next capture, ask one to take a screenshot, hand a file to
/// its shelf.
/// </summary>
public sealed class Mesh
{
    private static readonly TimeSpan PeerDeadline = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DiscoveryTtl = TimeSpan.FromSeconds(60);

    // wait_for_capture: a capture counts if it was taken after the wait began,
    // minus this much for clock drift between machines. It also keeps a
    // backlog sync of old captures arriving mid-wait from posing as "new".
    private static readonly TimeSpan ClockSlack = TimeSpan.FromSeconds(60);
    private const int LongPollSeconds = 25;
    private static readonly TimeSpan LocalPoll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LegacyPoll = TimeSpan.FromSeconds(2);

    private readonly ShotStore _store;
    private readonly Settings _settings;
    private readonly SemaphoreSlim _discoverGate = new(1, 1);
    private List<(PeerInfo Info, PingDto Ping)> _peers = [];
    private DateTime _peersAt = DateTime.MinValue;

    public Mesh(ShotStore store, Settings settings) => (_store, _settings) = (store, settings);

    public static string LocalMachine => AppIdentity.Machine;

    /// <summary>Peers need a shared token; without one the mesh is just this machine.</summary>
    public bool PeersConfigured => !string.IsNullOrEmpty(_settings.PeerToken);

    /// <summary>The name this machine's own esgee peer server answers to on
    /// its tailnet address, or null when none answers (not running, peers
    /// off, no tailnet). Only a process on this machine can listen on this
    /// machine's address, so the answer is authoritative — it is what every
    /// other machine in the mesh calls this one.</summary>
    public static async Task<string?> ResidentMachineAsync(Settings settings, TimeSpan timeout)
    {
        if (string.IsNullOrEmpty(settings.PeerToken)) return null;
        try
        {
            if (Tailscale.SelfIPv4() is not { } ip) return null;
            using var client = new PeerClient(new PeerInfo("self", $"http://{ip}:{settings.PeerPort}"), settings.PeerToken);
            var ping = await client.PingAsync(timeout);
            return ping is { App: "esgee" } && !string.IsNullOrWhiteSpace(ping.Machine) ? ping.Machine : null;
        }
        catch
        {
            return null; // nothing listening, or not esgee — keep our own name
        }
    }

    /// <summary>Reachable peers other than this machine, cached for a minute so
    /// a chatty agent doesn't re-probe the tailnet on every call.</summary>
    public async Task<IReadOnlyList<(PeerInfo Info, PingDto Ping)>> PeersAsync(bool refresh = false)
    {
        if (!PeersConfigured) return [];
        await _discoverGate.WaitAsync();
        try
        {
            if (refresh || DateTime.UtcNow - _peersAt > DiscoveryTtl)
            {
                var found = await PeerClient.DiscoverAsync(_settings);
                _peers = found
                    .Where(p => !p.Ping.Machine.Equals(LocalMachine, StringComparison.OrdinalIgnoreCase))
                    .DistinctBy(p => p.Ping.Machine, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                _peersAt = DateTime.UtcNow;
            }
            return _peers;
        }
        finally
        {
            _discoverGate.Release();
        }
    }

    /// <summary>One named peer, re-probing the tailnet once if the cached list
    /// doesn't have it (it may have just come online).</summary>
    public async Task<(PeerInfo Info, PingDto Ping)?> FindPeerAsync(string machine)
    {
        foreach (var refresh in new[] { false, true })
        {
            var hit = (await PeersAsync(refresh)).FirstOrDefault(p => Names(p, machine));
            if (hit.Info is not null) return hit;
        }
        return null;
    }

    /// <summary>True when <paramref name="machine"/> means this machine:
    /// null/""/"local"/"this"/"here" or this machine's own name.</summary>
    public static bool IsLocal(string? machine)
    {
        var m = machine?.Trim();
        return string.IsNullOrEmpty(m) || m.Equals("local", StringComparison.OrdinalIgnoreCase)
            || m.Equals("this", StringComparison.OrdinalIgnoreCase) || m.Equals("here", StringComparison.OrdinalIgnoreCase)
            || m.Equals(LocalMachine, StringComparison.OrdinalIgnoreCase);
    }

    public Task<List<MeshShot>> RecentAsync(int count, string? machine = null)
        => QueryAsync(count, machine,
            () => _store.Recent(count),
            (client, _) => client.RecentAsync(count),
            notes: null);

    public Task<List<MeshShot>> SearchAsync(string query, int count, string? machine = null)
        => QueryAsync(count, machine,
            () => _store.Search(ShotStore.FtsQuery(query), count),
            (client, _) => client.SearchAsync(query),
            notes: null);

    /// <summary>Filtered search everywhere. A peer that predates filters gets
    /// the text alone and its answer is trimmed to the time range here; app and
    /// window can't be checked without its context, so such a peer is skipped
    /// (and named in the notes) when those are asked for.</summary>
    public async Task<MeshResult> SearchAsync(ShotQuery query, int count, string? machine = null)
    {
        var notes = new List<string>();
        var shots = await QueryAsync(count, machine,
            () => query.IsEmpty ? _store.Recent(count) : _store.Query(query, count),
            async (client, ping) =>
            {
                var filters = ping.EffectiveCapabilities.Contains(PeerProtocol.CapFilters);
                if (!filters && query.HasContextFilter)
                {
                    lock (notes) notes.Add($"{ping.Machine} skipped: its esgee ({ping.Version}) can't filter by app or window");
                    return [];
                }
                var list = await client.SearchAsync(query, filters ? count : 200, filters);
                if (filters) return list;
                return list.Where(d =>
                {
                    var t = DateTimeOffset.Parse(d.TakenAt);
                    return (query.Since is null || t >= query.Since) && (query.Until is null || t <= query.Until);
                }).ToList();
            },
            notes);
        return new MeshResult(shots, notes);
    }

    private async Task<List<MeshShot>> QueryAsync(int count, string? machine,
        Func<List<Shot>> local, Func<PeerClient, PingDto, Task<List<ShotDto>>> remote, List<string>? notes)
    {
        var scope = Scope(machine);
        var results = new List<MeshShot>();

        if (scope.IncludesLocal)
            results.AddRange(FromLocal(local()));

        if (scope.IncludesRemote)
        {
            var peers = (await PeersAsync())
                .Where(p => scope.Name is null || Names(p, scope.Name))
                .ToList();
            if (scope.Name is not null && peers.Count == 0 && await FindPeerAsync(scope.Name) is { } found)
                peers.Add(found);
            if (scope.Name is not null && peers.Count == 0)
                notes?.Add($"no reachable machine named {scope.Name}");

            var batches = await Task.WhenAll(peers.Select(async p =>
            {
                try
                {
                    using var client = new PeerClient(p.Info, _settings.PeerToken);
                    var dtos = await remote(client, p.Ping).WaitAsync(PeerDeadline);
                    return dtos.Select(d => FromRemote(p.Info, p.Ping.Machine, d)).ToList();
                }
                catch (Exception ex)
                {
                    Log.Warn($"mesh: {p.Ping.Machine} skipped ({ex.GetType().Name}: {ex.Message})");
                    if (notes is not null) lock (notes) notes.Add($"{p.Ping.Machine} didn't answer in time");
                    return [];
                }
            }));
            foreach (var batch in batches) results.AddRange(batch);
        }

        return results
            .OrderByDescending(s => s.IsLocal) // so DistinctBy keeps the local copy
            .DistinctBy(s => s.Sha256)
            .OrderByDescending(s => s.TakenAt)
            .Take(count)
            .ToList();
    }

    // ---- waiting for the user's next capture ---------------------------------

    /// <summary>
    /// Blocks until the user's next capture lands on any machine in scope (or
    /// one taken at/after <paramref name="since"/>, when given), and returns it;
    /// null on timeout. Locally it polls the archive's MAX(id) four times a
    /// second (another process — the resident — is the writer); each peer gets
    /// a long-poll that the peer holds open until something lands, so a remote
    /// capture is heard within ~¼ s at near-zero idle cost. Peers too old to
    /// long-poll are polled every 2 s. Files agents handed to the user never
    /// count — they aren't captures.
    /// </summary>
    public async Task<MeshShot?> WaitForCaptureAsync(TimeSpan timeout, string? machine, DateTimeOffset? since,
        Func<string, Task>? progress, CancellationToken ct)
    {
        var started = DateTimeOffset.Now;
        var floor = since is { } s && s < started - ClockSlack ? s : started - ClockSlack;
        var scope = Scope(machine);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(timeout);
        var winner = new TaskCompletionSource<MeshShot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watchers = new List<Task>();

        if (scope.IncludesLocal)
            watchers.Add(Task.Run(() => WatchLocalAsync(floor, since, winner, stop.Token)));

        var watched = new List<string>();
        if (scope.IncludesRemote)
        {
            var peers = (await PeersAsync()).Where(p => scope.Name is null || Names(p, scope.Name)).ToList();
            if (scope.Name is not null && peers.Count == 0 && await FindPeerAsync(scope.Name) is { } found)
                peers.Add(found);
            if (scope.Name is not null && peers.Count == 0)
                throw new InvalidOperationException($"no reachable machine named '{scope.Name}' (list_machines shows who's up)");
            foreach (var peer in peers)
            {
                watched.Add(peer.Ping.Machine);
                watchers.Add(Task.Run(() => WatchPeerAsync(peer.Info, peer.Ping, floor, since, winner, stop.Token)));
            }
        }

        Log.Info($"mesh: waiting up to {timeout.TotalSeconds:0}s for a capture on " +
                 $"{(scope.IncludesLocal ? LocalMachine + (watched.Count > 0 ? ", " : "") : "")}{string.Join(", ", watched)}" +
                 (since is null ? "" : $" (or one since {since:HH:mm:ss})"));

        var nextProgress = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!winner.Task.IsCompleted && !stop.IsCancellationRequested)
        {
            await Task.WhenAny(winner.Task, Task.Delay(TimeSpan.FromSeconds(1), stop.Token).ContinueWith(_ => { }));
            if (progress is not null && !winner.Task.IsCompleted && DateTime.UtcNow >= nextProgress)
            {
                nextProgress = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                var left = timeout - (DateTimeOffset.Now - started);
                try { await progress($"Waiting for the user's next capture ({Math.Max(0, left.TotalSeconds):0}s left)"); }
                catch { /* progress is best-effort */ }
            }
        }

        stop.Cancel(); // release every long-poll and the local poll
        try { await Task.WhenAll(watchers); } catch { /* watchers report through the winner only */ }
        ct.ThrowIfCancellationRequested();

        if (winner.Task.IsCompletedSuccessfully)
        {
            var shot = winner.Task.Result;
            Log.Info($"mesh: capture {shot.Ref} arrived after {(DateTimeOffset.Now - started).TotalSeconds:0.0}s");
            return shot;
        }
        Log.Info($"mesh: no capture within {timeout.TotalSeconds:0}s");
        return null;
    }

    private async Task WatchLocalAsync(DateTimeOffset floor, DateTimeOffset? since,
        TaskCompletionSource<MeshShot> winner, CancellationToken ct)
    {
        try
        {
            var cursor = _store.MaxId();
            if (since is not null &&
                _store.Query(new ShotQuery { Since = since, ExcludeAgent = true }, 1).FirstOrDefault() is { } recent)
            {
                winner.TrySetResult(FromLocal([recent])[0]);
                return;
            }

            while (!ct.IsCancellationRequested)
            {
                foreach (var row in _store.After(cursor, 50))
                {
                    cursor = Math.Max(cursor, row.Id);
                    if (!ShotOrigin.IsAgent(row.Origin) && row.TakenAt >= floor)
                    {
                        winner.TrySetResult(FromLocal([row])[0]);
                        return;
                    }
                }
                await Task.Delay(LocalPoll, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn($"mesh: local wait failed: {ex.Message}"); }
    }

    private async Task WatchPeerAsync(PeerInfo info, PingDto ping, DateTimeOffset floor, DateTimeOffset? since,
        TaskCompletionSource<MeshShot> winner, CancellationToken ct)
    {
        using var client = new PeerClient(info, _settings.PeerToken);
        var canWait = ping.EffectiveCapabilities.Contains(PeerProtocol.CapWait);
        long? cursor = null;

        bool Offer(IEnumerable<ShotDto> dtos)
        {
            foreach (var d in dtos.OrderBy(d => d.Id))
            {
                cursor = Math.Max(cursor ?? 0, d.Id);
                if (!ShotOrigin.IsAgent(d.Origin) && DateTimeOffset.Parse(d.TakenAt) >= floor)
                {
                    winner.TrySetResult(FromRemote(info, ping.Machine, d));
                    return true;
                }
            }
            return false;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (cursor is null)
                {
                    // Baseline: everything up to the newest row now is "before".
                    var top = await client.RecentAsync(1).WaitAsync(PeerDeadline, ct);
                    cursor = top.FirstOrDefault()?.Id ?? 0;
                    if (since is not null && ping.EffectiveCapabilities.Contains(PeerProtocol.CapFilters))
                    {
                        var recent = await client.SearchAsync(new ShotQuery { Since = since }, 5, peerFilters: true, ct)
                            .WaitAsync(PeerDeadline, ct);
                        var hit = recent.Where(d => !ShotOrigin.IsAgent(d.Origin)).MaxBy(d => d.Id);
                        if (hit is not null && winner.TrySetResult(FromRemote(info, ping.Machine, hit))) return;
                    }
                    continue;
                }

                if (canWait)
                {
                    var fresh = await client.RecentSinceAsync(cursor.Value, LongPollSeconds, 50, ct);
                    if (Offer(fresh)) return;
                }
                else
                {
                    var recent = await client.RecentAsync(20).WaitAsync(PeerDeadline, ct);
                    if (Offer(recent.Where(d => d.Id > cursor))) return;
                    await Task.Delay(LegacyPoll, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Log.Warn($"mesh: waiting on {ping.Machine}: {ex.GetType().Name}: {ex.Message}; retrying");
                try { await Task.Delay(TimeSpan.FromSeconds(3), ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    // ---- acting on other machines --------------------------------------------

    /// <summary>Asks another machine to take a screenshot now (POST /capture).
    /// Throws with the machine's own reason when it refuses — most often that
    /// the user hasn't turned on "Let agents capture this screen" there.</summary>
    public async Task<MeshShot> CaptureAsync(string machine, string mode, string? window, CancellationToken ct = default)
    {
        var peer = await FindPeerAsync(machine)
                   ?? throw new InvalidOperationException($"no reachable machine named '{machine}' (list_machines shows who's up)");
        using var client = new PeerClient(peer.Info, _settings.PeerToken);
        try
        {
            var dto = await client.CaptureAsync(new CaptureRequest(mode, window), ct);
            return FromRemote(peer.Info, peer.Ping.Machine, dto);
        }
        catch (PeerRefusedException ex) when (ex.Status == 404)
        {
            throw new InvalidOperationException(
                $"{peer.Ping.Machine} can't take screenshots for agents (esgee {peer.Ping.Version} there is too old, or it's a headless node)");
        }
        catch (PeerRefusedException ex) when (ex.Status == 403)
        {
            // Composed here, not relayed: the agent must be able to tell the
            // user exactly what to flip, whatever version answered.
            throw new InvalidOperationException(AgentCaptureOff(peer.Ping.Machine));
        }
        catch (PeerRefusedException ex)
        {
            throw new InvalidOperationException(ex.Message);
        }
    }

    /// <summary>What an agent hears when a machine's "Let agents capture this
    /// screen" switch is off (the default): what to ask the user to change,
    /// and what it can do meanwhile.</summary>
    public static string AgentCaptureOff(string machine) =>
        $"{machine} doesn't let agents take screenshots (off by default). Ask the user to turn it on " +
        $"there if they want that: on {machine}, right-click the esgee tray icon → Peers → " +
        "\"Let agents capture this screen\". Meanwhile you can ask them to capture it and call " +
        "wait_for_capture, or capture a machine where it's on (list_machines shows which).";

    /// <summary>Saves an agent's hand-off into THIS machine's archive (the
    /// pipeline's save step); the resident takes it from there to the shelf.</summary>
    public Shot SaveAgentImage(byte[] png, int width, int height)
        => _store.Add(png, width, height, DateTimeOffset.Now, ShotOrigin.Agent(LocalMachine));

    /// <summary>Hands an image to another machine's shelf: the ordinary
    /// /ingest with "show" set, so it is archived there and carried through
    /// that machine's shelf → clipboard → index.</summary>
    public async Task<MeshShot> ShowAsync(string machine, byte[] png, int width, int height, string? note,
        CancellationToken ct = default)
    {
        var peer = await FindPeerAsync(machine)
                   ?? throw new InvalidOperationException($"no reachable machine named '{machine}' (list_machines shows who's up)");
        if (!peer.Ping.EffectiveCapabilities.Contains(PeerProtocol.CapShelf))
        {
            // Capabilities are cached for a minute (it may have just updated);
            // ask again before giving up.
            var fresh = (await PeersAsync(refresh: true)).FirstOrDefault(p => Names(p, machine));
            if (fresh.Info is not null) peer = fresh;
            if (!peer.Ping.EffectiveCapabilities.Contains(PeerProtocol.CapShelf))
                throw new InvalidOperationException(
                    $"{peer.Ping.Machine} has no shelf to show it on (esgee {peer.Ping.Version} there is too old, or it's a headless node)");
        }

        var takenAt = DateTimeOffset.Now;
        var sha = Convert.ToHexString(SHA256.HashData(png));
        var meta = new IngestMeta(sha, takenAt.ToString("o"), width, height, "image", 0,
            OcrText: null, OcrEngineVersion: null, Origin: ShotOrigin.Agent(LocalMachine),
            FileName: $"agent-{takenAt:yyyyMMdd-HHmmss}.png", Note: string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            Show: true);

        using var client = new PeerClient(peer.Info, _settings.PeerToken);
        var result = await client.IngestAsync(meta, png, meta.FileName!, ct);
        Log.Info($"mesh: handed {width}x{height} to {peer.Ping.Machine}'s shelf (remote id {result.Id}" +
                 $"{(result.Duplicate ? ", already in its archive" : "")})");
        var dto = new ShotDto(result.Id, meta.FileName!, meta.TakenAt, width, height, sha, "image", 0,
            meta.Origin!, false);
        return FromRemote(peer.Info, peer.Ping.Machine, dto);
    }

    // ---- shared ---------------------------------------------------------------

    /// <summary>A real local file for the capture — the archive file itself for
    /// this machine, the peer cache (downloaded once) for a remote one.</summary>
    public async Task<string> MaterializeAsync(MeshShot shot)
    {
        if (shot.LocalPath is not null) return shot.LocalPath;
        using var client = new PeerClient(shot.Peer!, _settings.PeerToken);
        var local = await client.EnsureLocalAsync(shot.Dto!);
        return local.Path;
    }

    /// <summary>The capture's OCR text, or null while it's still pending (or a video).</summary>
    public async Task<string?> ScreenTextAsync(MeshShot shot)
    {
        if (shot.IsLocal) return _store.GetOcr(shot.Id).Text;
        using var client = new PeerClient(shot.Peer!, _settings.PeerToken);
        var meta = await client.MetaAsync(shot.Id).WaitAsync(PeerDeadline);
        return meta?.OcrText;
    }

    /// <summary>Resolves a handle from a listing: "MACHINE:ID", a bare id (this
    /// machine), or a path to a file in the local archive.</summary>
    public async Task<MeshShot?> ResolveAsync(string reference)
    {
        reference = reference.Trim();
        var colon = reference.LastIndexOf(':');
        if (colon > 1 && long.TryParse(reference[(colon + 1)..], out var remoteId))
        {
            var machine = reference[..colon];
            if (machine.Equals(LocalMachine, StringComparison.OrdinalIgnoreCase))
                return _store.GetById(remoteId) is { } s ? FromLocal([s])[0] : null;

            var peer = await FindPeerAsync(machine);
            if (peer is null) return null;
            using var client = new PeerClient(peer.Value.Info, _settings.PeerToken);
            var dto = await client.MetaAsync(remoteId).WaitAsync(PeerDeadline);
            return dto is null ? null : FromRemote(peer.Value.Info, peer.Value.Ping.Machine, dto);
        }

        if (long.TryParse(reference, out var localId))
            return _store.GetById(localId) is { } s ? FromLocal([s])[0] : null;

        // A full path from an earlier listing: match it against the archive.
        return _store.Recent(2000)
            .FirstOrDefault(s => string.Equals(s.Path, reference, StringComparison.OrdinalIgnoreCase)) is { } byPath
            ? FromLocal([byPath])[0]
            : null;
    }

    private List<MeshShot> FromLocal(List<Shot> shots)
    {
        var contexts = _store.GetContexts(shots.Select(s => s.Id).ToList());
        return shots.Select(s =>
        {
            contexts.TryGetValue(s.Id, out var c);
            return new MeshShot(LocalMachine, s.Id, s.TakenAt, s.Width, s.Height, s.Kind, s.DurationMs, s.Sha256,
                s.Path, null, null, s.Origin, c.WindowTitle, c.ProcessName);
        }).ToList();
    }

    private static MeshShot FromRemote(PeerInfo peer, string machine, ShotDto d) => new(
        machine, d.Id, DateTimeOffset.Parse(d.TakenAt), d.Width, d.Height, d.Kind, d.DurationMs, d.Sha256,
        null, peer, d, d.Origin ?? "", d.WindowTitle, d.ProcessName);

    private static bool Names((PeerInfo Info, PingDto Ping) peer, string name)
        => peer.Ping.Machine.Equals(name, StringComparison.OrdinalIgnoreCase)
           || peer.Info.Name.Equals(name, StringComparison.OrdinalIgnoreCase);

    private readonly record struct MachineScope(bool IncludesLocal, bool IncludesRemote, string? Name);

    /// <summary>null/"any"/"all" = everywhere; "local"/"this"/"here" or this
    /// machine's name = local only; anything else names one peer.</summary>
    private static MachineScope Scope(string? machine)
    {
        var m = machine?.Trim();
        if (string.IsNullOrEmpty(m) || m is "*" || m.Equals("any", StringComparison.OrdinalIgnoreCase)
            || m.Equals("all", StringComparison.OrdinalIgnoreCase))
            return new(true, true, null);
        if (IsLocal(m))
            return new(true, false, null);
        return new(false, true, m);
    }
}
