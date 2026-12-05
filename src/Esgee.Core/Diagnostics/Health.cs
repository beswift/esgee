using System.Diagnostics;
using System.Globalization;
using System.IO;
using Esgee.Store;

namespace Esgee.Diagnostics;

/// <summary>One configured chord and whether Windows gave it to esgee.</summary>
public sealed record HotkeyStatus(string Chord, string Action, bool Backup, bool Registered);

/// <summary>State only the desktop resident knows (hotkeys, the hot corner,
/// its own elevation). Core can't reference the WPF project, so the resident
/// hands this to <see cref="Peers.PeerServer.AppHealth"/>; a headless server
/// (the node, `--serve`) leaves it null and reports the portable subset.</summary>
public sealed record AppHealth(
    IReadOnlyList<HotkeyStatus> Hotkeys,
    bool HotCornerEnabled,
    string HotCornerMode,
    string? HotCornerArmedBy,
    bool Elevated,
    bool RemoteSession,
    int ShelfCards,
    bool CaptureBusy);

public sealed record HotCornerHealth(
    bool? Enabled, string? Mode, string? ArmedBy, int Shown7d, int Used7d, int Ignored7d);

/// <summary>
/// GET /health and `esgee --doctor`: why did that capture happen, did that
/// drag land, which hotkeys does this machine actually own. Everything is
/// derived on demand from this machine's own log and index — nothing is
/// collected anywhere, nothing phones home; another machine sees it only by
/// asking with the PeerToken.
/// </summary>
public sealed record HealthDto(
    string App,
    string Machine,
    string Version,
    string Host,
    string StartedAt,
    long UptimeSeconds,
    string LogFile,
    bool? UiResponsive,
    bool? Elevated,
    bool? RemoteSession,
    int? ShelfCards,
    List<HotkeyStatus>? Hotkeys,
    HotCornerHealth HotCorner,
    Dictionary<string, int> CaptureRequests7d,
    Dictionary<string, Dictionary<string, int>> OverlayOutcomes7d,
    Dictionary<string, Dictionary<string, int>> CaptureForeground7d,
    Dictionary<string, int> CapturesSaved7d,
    Dictionary<string, int> Drags7d,
    List<string> RecentDragFailures,
    Dictionary<string, int> Lifecycle7d,
    List<string> RecentProblems);

public static class HealthReport
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    /// <param name="host">"app" (the tray resident), "serve" (`esgee --serve`),
    /// "node" (esgee-node), "cli" (a local --doctor with no resident data).</param>
    public static HealthDto Build(ShotStore? store, string host, AppHealth? app, bool? uiResponsive)
    {
        var since = DateTimeOffset.Now - Window;
        var digest = LogDigest.Read(Log.FilePath, since);

        Dictionary<string, int> saved;
        try { saved = store?.TriggerCounts(since) ?? []; }
        catch (Exception ex)
        {
            Log.Warn($"health: trigger counts failed: {ex.Message}");
            saved = [];
        }

        DateTimeOffset started;
        try { started = Process.GetCurrentProcess().StartTime; }
        catch { started = DateTimeOffset.Now; }

        return new HealthDto(
            "esgee", AppIdentity.Machine, AppVersion.Current, host,
            started.ToString("o"), (long)(DateTimeOffset.Now - started).TotalSeconds,
            Path.GetFileName(Log.FilePath),
            uiResponsive,
            app?.Elevated, app?.RemoteSession, app?.ShelfCards,
            app?.Hotkeys.ToList(),
            new HotCornerHealth(app?.HotCornerEnabled, app?.HotCornerMode, app?.HotCornerArmedBy,
                digest.CornerShown, digest.CornerUsed, digest.CornerIgnored),
            digest.Requests, digest.Overlay, digest.Foreground, saved,
            digest.Drags, digest.DragFailures, digest.Lifecycle, digest.Problems);
    }

    /// <summary>The human rendering — `esgee --doctor` locally and once per
    /// machine for `--doctor --from`.</summary>
    public static void Print(HealthDto h, TextWriter o)
    {
        o.WriteLine($"{h.Machine}  v{h.Version}  ({h.Host}, up {Duration(h.UptimeSeconds)}" +
                    (h.UiResponsive == false ? ", UI THREAD NOT RESPONDING" : "") +
                    (h.Elevated == true ? ", running elevated" : "") +
                    (h.RemoteSession == true ? ", remote session" : "") + ")");

        if (h.Hotkeys is { Count: > 0 } keys)
        {
            o.WriteLine("hotkeys:");
            var width = Math.Max(16, keys.Max(k => k.Chord.Length));
            foreach (var k in keys)
                o.WriteLine($"  {k.Chord.PadRight(width)} {k.Action,-7}{(k.Backup ? " (backup)" : "         ")}  " +
                            (k.Registered ? "ok" : "NOT REGISTERED (held by another app)"));
        }
        else if (h.Host != "app")
        {
            o.WriteLine("hotkeys: n/a (no desktop resident answering here)");
        }

        var hc = h.HotCorner;
        var state = hc.Enabled switch
        {
            true => $"on, {hc.Mode ?? "?"} mode{(hc.ArmedBy is { } by ? $", armed now by {by}" : ", not armed now")}",
            false => "off",
            null => h.Host == "app" ? "state unknown (UI thread didn't answer)" : "n/a here",
        };
        o.WriteLine($"hot corner: {state}; 7d: {hc.Shown7d} shown, {hc.Used7d} used, {hc.Ignored7d} dwells ignored (not armed)");

        o.WriteLine("capture requests, 7d (from the log):");
        if (h.CaptureRequests7d.Count == 0) o.WriteLine("  none");
        foreach (var (trigger, n) in h.CaptureRequests7d.OrderByDescending(kv => kv.Value))
        {
            var extra = new List<string>();
            if (h.OverlayOutcomes7d.TryGetValue(trigger, out var outcomes))
                extra.Add(string.Join(", ", outcomes.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}")));
            if (h.CaptureForeground7d.TryGetValue(trigger, out var fg))
                extra.Add("in front: " + string.Join(", ", fg.OrderByDescending(kv => kv.Value).Take(4).Select(kv => $"{kv.Key} {kv.Value}")));
            o.WriteLine($"  {n,5}  {trigger}{(extra.Count > 0 ? "  —  " + string.Join("; ", extra) : "")}");
        }

        o.WriteLine("captures saved, 7d (from the index):");
        if (h.CapturesSaved7d.Count == 0) o.WriteLine("  none");
        foreach (var (trigger, n) in h.CapturesSaved7d.OrderByDescending(kv => kv.Value))
            o.WriteLine($"  {n,5}  {trigger}");

        o.WriteLine("drags, 7d:");
        if (h.Drags7d.Count == 0) o.WriteLine("  none");
        foreach (var (outcome, n) in h.Drags7d.OrderByDescending(kv => kv.Value))
            o.WriteLine($"  {n,5}  {outcome}");
        if (h.RecentDragFailures.Count > 0)
        {
            o.WriteLine("  recent drags that didn't land:");
            foreach (var line in h.RecentDragFailures) o.WriteLine($"    {line}");
        }

        if (h.Lifecycle7d.Count > 0)
            o.WriteLine("lifecycle, 7d: " + string.Join(", ", h.Lifecycle7d.Select(kv => $"{kv.Key} {kv.Value}")));

        o.WriteLine($"last {h.RecentProblems.Count} WARN/ERR lines:");
        foreach (var line in h.RecentProblems) o.WriteLine($"  {line}");
    }

    private static string Duration(long seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h"
            : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m"
            : $"{t.Minutes}m {t.Seconds}s";
    }
}

/// <summary>
/// One pass over esgee.log. The log is the source of truth on purpose: the
/// same lines a human greps are what /health counts, so the two can't drift.
/// The line shapes it reads are written by the capture and drag code:
///   capture: &lt;mode&gt; via &lt;trigger&gt;[; foreground &lt;process&gt; "&lt;title&gt;"]
///   capture: &lt;mode&gt; via &lt;trigger&gt; ignored (busy)
///   overlay: committed by &lt;how&gt; … | overlay: cancelled by &lt;how&gt; …
///   drag: &lt;source&gt; &lt;what&gt; -> &lt;effect&gt; …
///   hot corner: strip shown | hot corner: &lt;action&gt; | hot corner: dwell ignored …
/// </summary>
internal sealed class LogDigest
{
    public Dictionary<string, int> Requests { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, int>> Overlay { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, int>> Foreground { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> Drags { get; } = new(StringComparer.Ordinal);
    public List<string> DragFailures { get; } = [];
    public Dictionary<string, int> Lifecycle { get; } = new(StringComparer.Ordinal);
    public List<string> Problems { get; } = [];
    public int CornerShown { get; private set; }
    public int CornerUsed { get; private set; }
    public int CornerIgnored { get; private set; }

    private const int ProblemLines = 20;
    private const int DragFailureLines = 10;
    private static readonly string[] CornerActions = ["region", "screen", "last", "timer", "record"];

    public static LogDigest Read(string path, DateTimeOffset since)
    {
        var d = new LogDigest();
        if (!File.Exists(path)) return d;

        try
        {
            // The resident appends while we read; never lock it out.
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            var problems = new Queue<string>();
            var dragFailures = new Queue<string>();
            string? lastCapture = null;

            while (reader.ReadLine() is { } line)
            {
                // "yyyy-MM-dd HH:mm:ss.fff LEVL message" — lines from before
                // dated logging (Oct 2026) can't be placed in the window.
                if (line.Length < 18) continue;
                var level = line[4] == '-' && line.Length >= 28 ? line.Substring(24, 4)
                    : line[2] == ':' ? line.Substring(13, 4) // "HH:mm:ss.fff LEVL …"
                    : "";
                if (level is "WARN" or "ERR ")
                {
                    problems.Enqueue(line);
                    if (problems.Count > ProblemLines) problems.Dequeue();
                }
                if (line.Length < 29) continue;

                if (line[4] != '-' || !DateTime.TryParseExact(line.AsSpan(0, 23), "yyyy-MM-dd HH:mm:ss.fff",
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at) ||
                    at < since.LocalDateTime)
                    continue;

                var msg = line.AsSpan(29);
                if (msg.StartsWith("capture: "))
                {
                    var text = msg[9..].ToString();
                    var via = text.IndexOf(" via ", StringComparison.Ordinal);
                    if (via < 0) continue;
                    var ignored = text.EndsWith(" ignored (busy)", StringComparison.Ordinal);
                    var semi = text.IndexOf("; ", via, StringComparison.Ordinal);
                    var core = ignored ? text[..^" ignored (busy)".Length]
                        : semi >= 0 ? text[..semi] : text;
                    if (ignored)
                    {
                        Bump(d.Overlay, core, "ignored (busy)");
                        continue;
                    }

                    d.Requests[core] = d.Requests.GetValueOrDefault(core) + 1;
                    lastCapture = core;
                    // Process names can hold spaces ("Wispr Flow"); the title
                    // that follows is always quoted.
                    var fg = semi >= 0 ? text.IndexOf("foreground ", semi, StringComparison.Ordinal) : -1;
                    if (fg >= 0)
                    {
                        var rest = text[(fg + "foreground ".Length)..];
                        var end = rest.IndexOf(" \"", StringComparison.Ordinal);
                        Bump(d.Foreground, core, end > 0 ? rest[..end] : rest);
                    }
                }
                else if (msg.StartsWith("overlay: committed by ") || msg.StartsWith("overlay: cancelled by "))
                {
                    var text = msg[9..].ToString(); // "committed by click on window …"
                    var words = text.Split(' ', 4);
                    var outcome = words.Length >= 3 ? $"{words[0]} by {words[2]}" : text;
                    Bump(d.Overlay, lastCapture ?? "(no trigger logged)", outcome);
                }
                else if (msg.StartsWith("drag: "))
                {
                    var text = msg[6..].ToString();
                    var arrow = text.IndexOf(" -> ", StringComparison.Ordinal);
                    if (arrow < 0) continue;
                    var source = text[..text.IndexOf(' ')];
                    var after = text[(arrow + 4)..];
                    var effect = after.Split(' ', 2)[0].TrimEnd(':', ';');
                    var elevated = text.Contains("[target elevated", StringComparison.Ordinal);
                    var key = $"{source} {effect.ToLowerInvariant()}{(elevated ? " (elevated target)" : "")}";
                    d.Drags[key] = d.Drags.GetValueOrDefault(key) + 1;
                    if (!effect.Equals("Copy", StringComparison.OrdinalIgnoreCase) &&
                        !effect.Equals("Move", StringComparison.OrdinalIgnoreCase) &&
                        !effect.Equals("Link", StringComparison.OrdinalIgnoreCase))
                    {
                        dragFailures.Enqueue(line);
                        if (dragFailures.Count > DragFailureLines) dragFailures.Dequeue();
                    }
                }
                else if (msg.StartsWith("hot corner: "))
                {
                    var what = msg[12..];
                    if (what.StartsWith("strip shown")) d.CornerShown++;
                    else if (what.StartsWith("dwell ignored")) d.CornerIgnored++;
                    else if (CornerActions.Contains(what.ToString())) d.CornerUsed++;
                }
                else if (msg.StartsWith("esgee v") && msg.Contains(" up;", StringComparison.Ordinal))
                    Count(d.Lifecycle, "starts");
                else if (msg.StartsWith("windows session ending"))
                    Count(d.Lifecycle, "session endings");
                else if (msg.StartsWith("unhandled ("))
                    Count(d.Lifecycle, "unhandled exceptions");
                else if (msg.StartsWith("hotkey ") && msg.Contains(" unavailable", StringComparison.Ordinal))
                    Count(d.Lifecycle, "hotkeys unavailable at start");
                else if (msg.StartsWith("hotkey recovered"))
                    Count(d.Lifecycle, "hotkeys recovered");
                else if (msg.StartsWith("deduplicated identical capture"))
                    Count(d.Lifecycle, "duplicate captures collapsed");
            }

            d.Problems.AddRange(problems);
            d.DragFailures.AddRange(dragFailures);
        }
        catch (Exception ex)
        {
            d.Problems.Add($"(log unreadable: {ex.Message})");
        }
        return d;
    }

    private static void Count(Dictionary<string, int> map, string key)
        => map[key] = map.GetValueOrDefault(key) + 1;

    private static void Bump(Dictionary<string, Dictionary<string, int>> map, string outer, string inner)
    {
        if (!map.TryGetValue(outer, out var m)) map[outer] = m = new(StringComparer.Ordinal);
        m[inner] = m.GetValueOrDefault(inner) + 1;
    }
}
