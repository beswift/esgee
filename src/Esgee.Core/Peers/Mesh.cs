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
    ShotDto? Dto)
{
    public string Ref => $"{Machine}:{Id}";
    public bool IsLocal => Peer is null;
    public bool IsVideo => Kind == "video";
}

/// <summary>
/// "Latest" and "search" across this machine and every reachable peer — the
/// layer that lets an agent on SwiftHub look at a capture taken on alphalfa
/// a second ago. Local results never wait on the network; each peer gets a
/// short deadline and a slow or dead one is simply absent from the answer.
/// Synced copies of the same capture (same sha256) collapse to one entry,
/// preferring the local file.
/// </summary>
public sealed class Mesh
{
    private static readonly TimeSpan PeerDeadline = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan DiscoveryTtl = TimeSpan.FromSeconds(60);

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

    public Task<List<MeshShot>> RecentAsync(int count, string? machine = null)
        => QueryAsync(count, machine,
            () => _store.Recent(count),
            client => client.RecentAsync(count));

    public Task<List<MeshShot>> SearchAsync(string query, int count, string? machine = null)
        => QueryAsync(count, machine,
            () => _store.Search(ShotStore.FtsQuery(query), count),
            client => client.SearchAsync(query));

    private async Task<List<MeshShot>> QueryAsync(int count, string? machine,
        Func<List<Shot>> local, Func<PeerClient, Task<List<ShotDto>>> remote)
    {
        var scope = Scope(machine);
        var results = new List<MeshShot>();

        if (scope.IncludesLocal)
            results.AddRange(local().Select(FromLocal));

        if (scope.IncludesRemote)
        {
            var peers = (await PeersAsync())
                .Where(p => scope.Name is null || p.Ping.Machine.Equals(scope.Name, StringComparison.OrdinalIgnoreCase)
                                               || p.Info.Name.Equals(scope.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var batches = await Task.WhenAll(peers.Select(async p =>
            {
                try
                {
                    using var client = new PeerClient(p.Info, _settings.PeerToken);
                    var dtos = await remote(client).WaitAsync(PeerDeadline);
                    return dtos.Select(d => FromRemote(p.Info, p.Ping.Machine, d)).ToList();
                }
                catch (Exception ex)
                {
                    Log.Warn($"mesh: {p.Ping.Machine} skipped ({ex.GetType().Name}: {ex.Message})");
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
                return _store.GetById(remoteId) is { } s ? FromLocal(s) : null;

            var peer = (await PeersAsync()).FirstOrDefault(p =>
                p.Ping.Machine.Equals(machine, StringComparison.OrdinalIgnoreCase) ||
                p.Info.Name.Equals(machine, StringComparison.OrdinalIgnoreCase));
            if (peer.Info is null) return null;
            using var client = new PeerClient(peer.Info, _settings.PeerToken);
            var dto = await client.MetaAsync(remoteId).WaitAsync(PeerDeadline);
            return dto is null ? null : FromRemote(peer.Info, peer.Ping.Machine, dto);
        }

        if (long.TryParse(reference, out var localId))
            return _store.GetById(localId) is { } s ? FromLocal(s) : null;

        // A full path from an earlier listing: match it against the archive.
        return _store.Recent(2000)
            .FirstOrDefault(s => string.Equals(s.Path, reference, StringComparison.OrdinalIgnoreCase)) is { } byPath
            ? FromLocal(byPath)
            : null;
    }

    private static MeshShot FromLocal(Shot s) => new(
        LocalMachine, s.Id, s.TakenAt, s.Width, s.Height, s.Kind, s.DurationMs, s.Sha256,
        s.Path, null, null);

    private static MeshShot FromRemote(PeerInfo peer, string machine, ShotDto d) => new(
        machine, d.Id, DateTimeOffset.Parse(d.TakenAt), d.Width, d.Height, d.Kind, d.DurationMs, d.Sha256,
        null, peer, d);

    private readonly record struct MachineScope(bool IncludesLocal, bool IncludesRemote, string? Name);

    /// <summary>null/"any"/"all" = everywhere; "local"/"this"/"here" or this
    /// machine's name = local only; anything else names one peer.</summary>
    private static MachineScope Scope(string? machine)
    {
        var m = machine?.Trim();
        if (string.IsNullOrEmpty(m) || m is "*" || m.Equals("any", StringComparison.OrdinalIgnoreCase)
            || m.Equals("all", StringComparison.OrdinalIgnoreCase))
            return new(true, true, null);
        if (m.Equals("local", StringComparison.OrdinalIgnoreCase) || m.Equals("this", StringComparison.OrdinalIgnoreCase)
            || m.Equals("here", StringComparison.OrdinalIgnoreCase) || m.Equals(LocalMachine, StringComparison.OrdinalIgnoreCase))
            return new(true, false, null);
        return new(false, true, m);
    }
}
