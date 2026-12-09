using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace Esgee.Peers;

/// <summary>One tailnet machine, as reported by `tailscale status --json`.</summary>
public sealed record TailnetNode(string HostName, string Ip, bool Online, bool Self);

/// <summary>
/// Thin wrapper over the tailscale CLI. The CLI is the source of truth for
/// "what is my tailnet address" and "who else is on the tailnet" — no config
/// duplication, and it works with whatever login the user already has. The
/// one shortcut is reading the self address straight off Tailscale's own
/// adapter, which reports the same answer without a process spawn.
/// All other calls shell out, so callers must stay off the UI thread.
/// </summary>
public static class Tailscale
{
    /// <summary>This machine's IPv4 tailnet address (100.x.y.z), or null when
    /// tailscale is not installed / not running / logged out. The interface
    /// scan answers without spawning a process — this sits on the server
    /// startup path — but only the Tailscale adapter's own address counts;
    /// the CLI remains the fallback for setups (userspace networking) where
    /// no local adapter carries the tailnet address.</summary>
    public static string? SelfIPv4()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || !IsTailscaleNic(nic)) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                if (unicast.Address.AddressFamily == AddressFamily.InterNetwork &&
                    IsCgnat(unicast.Address))
                    return unicast.Address.ToString();
        }

        var output = Run("ip -4");
        var line = output?.Split('\n').Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0);
        return line is not null && IPAddress.TryParse(line, out _) ? line : null;
    }

    /// <summary>The adapter must identify itself as Tailscale's before its
    /// address is trusted. PeerServer binds whatever this class returns, and
    /// "reachability = tailnet membership" (docs/PROTOCOL.md) only holds when
    /// the socket sits on the tailnet interface itself.</summary>
    private static bool IsTailscaleNic(NetworkInterface nic)
        => nic.Name.Contains("tailscale", StringComparison.OrdinalIgnoreCase) ||
           nic.Description.Contains("tailscale", StringComparison.OrdinalIgnoreCase);

    /// <summary>Tailscale assigns from 100.64.0.0/10 — the CGNAT block. The
    /// range alone is not proof of tailnet membership (carrier CGNAT and other
    /// mesh VPNs hand out the same block), which is why the scan above also
    /// requires the Tailscale adapter itself.</summary>
    private static bool IsCgnat(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] == 100 && (b[1] & 0b1100_0000) == 0b0100_0000;
    }

    /// <summary>All tailnet nodes (self included) with an IPv4 address.</summary>
    public static List<TailnetNode> Nodes()
    {
        var nodes = new List<TailnetNode>();
        var json = Run("status --json");
        if (json is null) return nodes;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("Self", out var self) && Parse(self, self: true) is { } me)
                nodes.Add(me);

            if (root.TryGetProperty("Peer", out var peers) &&
                peers.ValueKind == JsonValueKind.Object)
            {
                foreach (var peer in peers.EnumerateObject())
                    if (Parse(peer.Value, self: false) is { } node)
                        nodes.Add(node);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"tailscale status parse failed: {ex.Message}");
        }

        return nodes;
    }

    private static TailnetNode? Parse(JsonElement el, bool self)
    {
        var host = el.TryGetProperty("HostName", out var h) ? h.GetString() : null;
        var online = el.TryGetProperty("Online", out var o) && o.GetBoolean();

        string? ip = null;
        if (el.TryGetProperty("TailscaleIPs", out var ips) &&
            ips.ValueKind == JsonValueKind.Array)
        {
            ip = ips.EnumerateArray().Select(e => e.GetString())
                .FirstOrDefault(s => s is not null && !s.Contains(':'));
        }

        return host is null || ip is null ? null : new TailnetNode(host, ip, online, self);
    }

    /// <summary>Where the CLI lives on a Mac when it isn't on PATH — an agent
    /// launched by the Claude desktop app, or esgee-node started by the Mac
    /// app, gets launchd's bare PATH. Same list the Swift app's Tailnet.cliPath
    /// walks: standalone install, Homebrew, and the App Store bundle (whose
    /// binary doubles as the CLI).</summary>
    private static readonly string[] MacCliHomes =
    [
        "/usr/local/bin/tailscale",
        "/opt/homebrew/bin/tailscale",
        "/Applications/Tailscale.app/Contents/MacOS/Tailscale",
    ];

    /// <summary>"tailscale" (PATH lookup by Process.Start) everywhere but
    /// macOS, where PATH is searched here first and then the usual homes.</summary>
    private static string CliPath()
    {
        if (!OperatingSystem.IsMacOS()) return "tailscale";
        var onPath = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, "tailscale"));
        return onPath.Concat(MacCliHomes).FirstOrDefault(File.Exists) ?? "tailscale";
    }

    private static string? Run(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(CliPath(), args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null) return null;

            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            return p.ExitCode == 0 ? output : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"tailscale CLI unavailable: {ex.Message}");
            return null;
        }
    }
}
