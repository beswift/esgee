using System.IO;
using Esgee.Agents;

namespace Esgee;

/// <summary>The app's side of "Connect my agents" (Core's AgentSetup does the work).</summary>
internal static class AgentLink
{
    /// <summary>What agents launch: Velopack's current\esgee.exe whenever this
    /// PC has an install — that path survives every update, and a dev build
    /// run on an installed machine never steals the registration — else this
    /// exe. <paramref name="exeOverride"/> is the CLI's test hook.</summary>
    public static AgentTarget Target(string? exeOverride = null)
    {
        if (exeOverride is not null) return new(Path.GetFullPath(exeOverride), ["mcp"]);
        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "esgee", "current", "esgee.exe");
        return new(File.Exists(installed) ? installed : Environment.ProcessPath!, ["mcp"]);
    }

    /// <summary>One tray line: "connected: Claude Code, Codex" or the first problem.</summary>
    public static string Summary(IReadOnlyList<AgentReport> reports)
    {
        var problem = reports.FirstOrDefault(r => !r.Ok && r.Agent != AgentSetup.Skill)
                      ?? reports.FirstOrDefault(r => !r.Ok);
        if (problem is not null)
            return $"⚠ {problem.Agent}: {problem.State switch
            {
                AgentState.Off => "not connected",
                AgentState.Stale => "points at another esgee",
                AgentState.Foreign => "left alone (yours)",
                _ => "failed (see tooltip)",
            }}";

        var connected = reports
            .Where(r => r.State == AgentState.Connected && r.Agent != AgentSetup.Skill)
            .Select(r => r.Agent).ToList();
        return connected.Count == 0
            ? "no Claude Code or Codex on this PC yet"
            : $"✓ connected: {string.Join(", ", connected)}";
    }
}
