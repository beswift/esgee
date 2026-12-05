using System.IO;

namespace Esgee;

/// <summary>
/// Finds and retires private copies of esgee's %LOCALAPPDATA% folder that an
/// MSIX-packaged app (the Claude desktop app, in practice) accumulated in its
/// own LocalCache. Processes launched from such an app — including agents'
/// `esgee mcp`, even when they carry no package identity — see that copy
/// merged OVER the real folder: stale settings, a stale log, and, worst, a
/// stale Velopack install whose old binaries once auto-applied an update and
/// force-stopped the real resident (2026-11-28, docs/NOTES.md "Launched
/// inside another app's container"). With no shadow, those processes simply
/// see the real files. So the real resident retires any shadow it finds.
/// </summary>
internal static class ContainerShadows
{
    /// <summary>Shadow folders that currently exist, one per package.</summary>
    public static IReadOnlyList<string> Find()
    {
        try
        {
            var packages = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
            if (!Directory.Exists(packages)) return [];
            return Directory.EnumerateDirectories(packages)
                .Select(p => Path.Combine(p, "LocalCache", "Local", "esgee"))
                .Where(Directory.Exists)
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Warn($"container shadows: scan failed: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Moves every shadow into %LOCALAPPDATA%\esgee\container-shadows\ (kept,
    /// not deleted: it may hold the only copy of a log worth reading). A
    /// shadow whose files are still in use — an agent's MCP server running
    /// its stale binaries — is left for the next start, and logged.
    /// </summary>
    public static void Heal()
    {
        foreach (var shadow in Find())
        {
            // ...\Packages\<family>\LocalCache\Local\esgee → <family>
            var family = new DirectoryInfo(shadow).Parent?.Parent?.Parent?.Name ?? "unknown";
            var dest = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "esgee", "container-shadows", $"{family}-{DateTime.Now:yyyyMMdd-HHmmss}");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                Directory.Move(shadow, dest);
                Log.Warn($"container shadows: {family} had a private copy of esgee's data " +
                         $"(agents launched from it saw stale settings/binaries); moved to {dest}");
            }
            catch (Exception ex)
            {
                Log.Warn($"container shadows: {family} has a private copy of esgee's data at {shadow} " +
                         $"that could not be moved yet ({ex.Message}); agents launched from it may " +
                         "see stale settings until it is");
            }
        }
    }
}
