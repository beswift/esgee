using System.IO;
using System.Runtime.InteropServices;
using Esgee.Store;

namespace Esgee;

/// <summary>
/// Headless queries against the archive. Beyond being the easiest way to verify
/// the OCR index, it means an agent can find a past screenshot by its contents:
///   esgee --search "connection refused"
/// The WPF-only diagnostic verbs (--check-drag, --check-peer) live in the app's
/// CliChecks — everything here runs identically in the app and the node.
/// </summary>
public static partial class Cli
{
    private const int AttachParentProcess = -1;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int processId);

    /// <summary>Returns true if the process handled a command and should exit.</summary>
    public static bool TryRun(string[] args, Settings settings)
    {
        if (args.Length == 0) return false;

        var verb = args[0].TrimStart('-').ToLowerInvariant();
        if (verb is not ("search" or "recent" or "doctor" or "latest")) return false;

        // A WinExe host has no console of its own; borrow the calling shell's.
        // (Harmless no-op for the node — a real console app already has one.)
        if (OperatingSystem.IsWindows()) AttachConsole(AttachParentProcess);

        try
        {
            using var store = new ShotStore(settings.ArchiveRoot);

            if (verb == "doctor")
            {
                if (Option(args, "from") is { } from) DoctorMesh(store, settings, from);
                else Doctor(store, settings);
                return true;
            }

            if (verb == "latest")
            {
                Latest(store, settings, args);
                return true;
            }

            // FtsQuery, not raw text: PROTOCOL.md promises the same quoting
            // rules everywhere, and raw FTS5 turns "text:" into a syntax error.
            var shots = verb == "search"
                ? store.Search(ShotStore.FtsQuery(string.Join(' ', args.Skip(1))))
                : store.Recent(Math.Max(1, args.Length > 1 && int.TryParse(args[1], out var n) ? n : 20));

            if (shots.Count == 0)
            {
                Console.WriteLine("no matches");
                return true;
            }

            foreach (var shot in shots)
                Console.WriteLine($"{shot.TakenAt:yyyy-MM-dd HH:mm:ss}  {shot.Width}x{shot.Height}  {shot.Path}");

            Console.WriteLine($"\n{shots.Count} result(s)");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"esgee: {ex.Message}");
        }

        return true;
    }

    /// <summary>Only the desktop recorder ever invokes ffmpeg, but doctor output
    /// is a machine report people paste into bug reports — so check where the
    /// Windows app installs it AND the PATH, instead of probing a Windows-only
    /// location that reads "missing" on every Linux node regardless of
    /// /usr/bin/ffmpeg.</summary>
    private static bool FfmpegPresent()
    {
        if (OperatingSystem.IsWindows() && File.Exists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "esgee", "bin", "ffmpeg.exe")))
            return true;

        var exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir.Trim(), exe)));
    }

    /// <summary>
    /// Local health report — the "telemetry" that never phones home. Everything
    /// here comes from the machine it runs on: archive stats, duplicate-content
    /// groups (the double-shot signature), and a digest of the local log. Users
    /// can paste the output into a bug report; nothing is ever transmitted.
    /// </summary>
    /// <summary>
    /// `esgee --latest [n] [--from any|local|MACHINE]` — the newest captures
    /// across the whole mesh, each as a real local path (remote ones are pulled
    /// into the peer cache first). The one-liner an agent on SwiftHub runs to
    /// see what was just grabbed on alphalfa.
    /// </summary>
    private static void Latest(ShotStore store, Settings settings, string[] args)
    {
        var count = args.Skip(1).Select(a => int.TryParse(a, out var n) ? n : 0).FirstOrDefault(n => n > 0);
        var fromAt = Array.FindIndex(args, a => a.TrimStart('-').Equals("from", StringComparison.OrdinalIgnoreCase));
        var from = fromAt >= 0 && fromAt + 1 < args.Length ? args[fromAt + 1] : null;

        var mesh = new Peers.Mesh(store, settings);
        var shots = mesh.RecentAsync(Math.Clamp(count == 0 ? 1 : count, 1, 50), from).GetAwaiter().GetResult();
        if (shots.Count == 0)
        {
            Console.WriteLine("no captures");
            return;
        }

        foreach (var shot in shots)
        {
            string path;
            try { path = mesh.MaterializeAsync(shot).GetAwaiter().GetResult(); }
            catch (Exception ex) { path = $"(unavailable: {ex.Message})"; }
            Console.WriteLine($"{shot.TakenAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {shot.Ref,-18} {shot.Width}x{shot.Height}  {path}");
        }
    }

    private static void Doctor(ShotStore store, Settings settings)
    {
        Console.WriteLine($"esgee v{AppVersion.Current}");
        Console.WriteLine($"archive : {store.Root}");
        Console.WriteLine($"settings: {Settings.Path}");
        Console.WriteLine();

        var (total, videos, pending, dups) = store.Doctor();
        Console.WriteLine($"captures     : {total} ({videos} recordings)");
        Console.WriteLine($"ocr backlog  : {pending}");
        Console.WriteLine($"ffmpeg       : {(FfmpegPresent() ? "present" : "missing")}");
        Console.WriteLine();

        Console.WriteLine(dups.Count == 0
            ? "duplicate-content groups: none"
            : $"duplicate-content groups ({dups.Count} shown, newest first):");
        foreach (var d in dups) Console.WriteLine($"  {d}");
        Console.WriteLine();

        var logPath = Log.FilePath;
        if (!File.Exists(logPath))
        {
            Console.WriteLine("log: none");
            return;
        }

        string[] lines;
        using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(fs))
            lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var errors = lines.Count(l => l.Contains(" ERR "));
        var warns = lines.Count(l => l.Contains(" WARN "));
        Console.WriteLine($"log: {logPath} ({lines.Length} lines, {errors} errors, {warns} warnings)");
        Console.WriteLine();

        // The same report /health serves, from this machine's log and index.
        // Hotkey and hot-corner state live in the running resident; ask it
        // through the peer API for those (`--doctor --from <this machine>`).
        Console.WriteLine("---- health (log + index; `--doctor --from any` asks every machine's resident) ----");
        Diagnostics.HealthReport.Print(Diagnostics.HealthReport.Build(store, "cli", null, null), Console.Out);
    }

    private static string? Option(string[] args, string name)
    {
        var at = Array.FindIndex(args, a => a.TrimStart('-').Equals(name, StringComparison.OrdinalIgnoreCase));
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    /// <summary>
    /// `esgee --doctor --from any|local|MACHINE`: each machine's own /health,
    /// fetched over the token-gated peer API — how a "random capture" on HQ
    /// gets diagnosed from alphalfa. Machines are found the way every mesh
    /// verb finds them (tailnet discovery + Settings.Peers); one that's
    /// offline, or too old to serve /health, says so instead of vanishing.
    /// </summary>
    private static void DoctorMesh(ShotStore store, Settings settings, string from)
    {
        from = from.Trim();
        var everywhere = from is "*" || from.Equals("any", StringComparison.OrdinalIgnoreCase) ||
                         from.Equals("all", StringComparison.OrdinalIgnoreCase);
        var localOnly = from.Equals("local", StringComparison.OrdinalIgnoreCase) ||
                        from.Equals("this", StringComparison.OrdinalIgnoreCase) ||
                        from.Equals("here", StringComparison.OrdinalIgnoreCase);
        var self = AppIdentity.Machine;
        bool IsSelf(string machine) => machine.Equals(self, StringComparison.OrdinalIgnoreCase);

        void PrintLocal(string why)
        {
            Console.WriteLine(new string('-', 78));
            Console.WriteLine($"({why})");
            Diagnostics.HealthReport.Print(Diagnostics.HealthReport.Build(store, "cli", null, null), Console.Out);
        }

        if (string.IsNullOrEmpty(settings.PeerToken))
        {
            PrintLocal("peers aren't set up on this machine (no PeerToken) — local log and index only");
            if (!everywhere && !localOnly && !IsSelf(from)) Environment.ExitCode = 1;
            return;
        }

        var found = Task.Run(() => Peers.PeerClient.DiscoverAsync(settings)).GetAwaiter().GetResult()
            .DistinctBy(p => p.Ping.Machine, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var targets = found
            .Where(p => everywhere ||
                        (localOnly ? IsSelf(p.Ping.Machine)
                            : p.Ping.Machine.Equals(from, StringComparison.OrdinalIgnoreCase) ||
                              p.Info.Name.Equals(from, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(p => IsSelf(p.Ping.Machine))
            .ThenBy(p => p.Ping.Machine, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // This machine without its resident answering on the tailnet (peers
        // off, Tailscale down): its log and index still say most of it.
        if ((everywhere || localOnly || IsSelf(from)) && !targets.Any(p => IsSelf(p.Ping.Machine)))
            PrintLocal($"{self}: no resident answering on the peer API — local log and index only");

        if (targets.Count == 0)
        {
            if (!everywhere && !localOnly && !IsSelf(from))
            {
                Console.WriteLine($"{from}: not reachable (offline, esgee not running there, peers off, or not on the tailnet). " +
                                  $"Reachable: {(found.Count == 0 ? "none" : string.Join(", ", found.Select(p => p.Ping.Machine)))}");
                Environment.ExitCode = 1;
            }
            return;
        }

        // Fetch in parallel, print in order.
        var reports = Task.Run(() => Task.WhenAll(targets.Select(async p =>
        {
            if (!p.Ping.EffectiveCapabilities.Contains("health"))
                return (p, (Diagnostics.HealthDto?)null,
                    $"v{p.Ping.Version} has no /health — update esgee there to see its hotkeys, triggers and drags");
            try
            {
                using var client = new Peers.PeerClient(p.Info, settings.PeerToken);
                var h = await client.HealthAsync().WaitAsync(TimeSpan.FromSeconds(15));
                return (p, h, h is null ? "empty /health answer" : null);
            }
            catch (Exception ex)
            {
                return (p, null, $"/health failed: {ex.GetType().Name}: {ex.Message}");
            }
        }))).GetAwaiter().GetResult();

        foreach (var (peer, health, problem) in reports)
        {
            Console.WriteLine(new string('-', 78));
            if (health is null)
            {
                Console.WriteLine($"{peer.Ping.Machine}  v{peer.Ping.Version}  at {peer.Info.BaseUrl}: {problem}");
                continue;
            }
            Diagnostics.HealthReport.Print(health, Console.Out);
        }
    }
}

