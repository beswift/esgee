using System.IO;
using System.Runtime.InteropServices;
using Esgee.Interop;
using Esgee.Mcp;
using Esgee.Peers;
using Esgee.Projects;
using Esgee.Store;

namespace Esgee;

/// <summary>
/// Verbs handled in Main before WPF spins up — every one of them is either a
/// one-line message to the resident (fast: no WPF init for a right-click
/// "Capture region") or a long-running headless loop (the MCP server).
/// </summary>
internal static partial class CommandCli
{
    private const int AttachParentProcess = -1;

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int processId);

    /// <summary>Exit code when a verb was handled; null to continue into WPF.</summary>
    public static int? TryRun(string[] args)
    {
        // `--archive-root <path>` is valid on every verb (AGENTS.md); pull it out
        // wherever it sits so the verb is the first remaining argument.
        var list = args.ToList();
        var at = list.FindIndex(a => a.TrimStart('-').Equals("archive-root", StringComparison.OrdinalIgnoreCase));
        if (at >= 0 && at + 1 < list.Count)
        {
            _archiveRoot = list[at + 1];
            list.RemoveRange(at, 2);
        }
        // `--via <caller>` names who ran us in the capture's trigger line —
        // the right-click entries say "menu", Start actions "start"; a bare
        // command line (scripts, Stream Deck, a terminal) is "cli".
        var via = "cli";
        var viaAt = list.FindIndex(a => a.TrimStart('-').Equals("via", StringComparison.OrdinalIgnoreCase));
        if (viaAt >= 0 && viaAt + 1 < list.Count)
        {
            via = list[viaAt + 1];
            list.RemoveRange(viaAt, 2);
        }
        args = [.. list];

        if (args.Length == 0) return null;
        var verb = args[0].TrimStart('-').ToLowerInvariant();

        switch (verb)
        {
            case "capture":
            {
                var mode = args.Skip(1).FirstOrDefault(a => !a.StartsWith('-')) ?? "region";
                if (App.NormalizeCaptureMode(mode) is not { } normalized)
                    return Fail($"unknown capture mode '{mode}' (region|screen|last|timer)");
                var wait = args.Any(a => a.TrimStart('-').Equals("wait", StringComparison.OrdinalIgnoreCase));
                return Send($"capture {normalized}{(wait ? " wait" : "")} via:{via}");
            }
            case "record":
                return Send($"record via:{via}");
            case "mcp":
                return RunMcp();
            case "project-hook":
                return RunProjectHook();
            case "projects":
            case "project":
                return RunProject(args.Skip(1).ToArray());
            case "context-menu":
            {
                AttachConsole(AttachParentProcess);
                var on = args.ElementAtOrDefault(1)?.ToLowerInvariant() is not ("off" or "remove" or "uninstall");
                ShellMenu.Set(on, Environment.ProcessPath!);
                Console.WriteLine(on ? $"right-click menu registered -> {ShellMenu.RegisteredExe}" : "right-click menu removed");
                return 0;
            }
            default:
                return null;
        }
    }

    private static string? _archiveRoot;

    private static Settings LoadSettings()
    {
        var settings = Settings.Load();
        if (_archiveRoot is not null) settings.ArchiveRoot = _archiveRoot;
        return settings;
    }

    /// <summary>`esgee --mcp`: the agent's process. stdin/stdout are the agent's
    /// pipes, so no console attach and nothing written to stdout but protocol.</summary>
    private static int RunMcp()
    {
        try
        {
            var settings = LoadSettings();
            using var store = new ShotStore(settings.ArchiveRoot);
            var mesh = new Mesh(store, settings);
            var server = new McpServer(
                mesh,
                new WpfAgentImageEncoder(),
                // Never auto-start from an agent's process tree (see
                // CommandChannel.StartResidentDetached); a clear error is better.
                capture: mode => CommandChannel.SendAsync($"capture {mode} wait via:mcp",
                    TimeSpan.FromMilliseconds(800), TimeSpan.FromMinutes(4)),
                extraTools: ProjectHub.McpTools(store, $"mcp:{Environment.ProcessId}"));
            Task.Run(() => server.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput()))
                .GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error($"mcp: fatal: {ex}");
            return 1;
        }
    }

    /// <summary>
    /// Claude Code's UserPromptSubmit hook (wired by "Connect to Claude Code"):
    /// stdin is the hook JSON, stdout becomes context for the prompt. Runs on
    /// every prompt in the repo, so it's the lean path — no WPF, one indexed
    /// query — and it must never fail the prompt: every error exits 0, silent.
    /// </summary>
    private static int RunProjectHook()
    {
        try
        {
            // The raw stream, not Console.In: in a WinExe, Console.In doesn't see
            // a redirected stdin (it reads empty), while the handle itself works.
            using var reader = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false));
            var input = reader.ReadToEnd();
            var settings = LoadSettings();
            using var store = new ShotStore(settings.ArchiveRoot);
            if (ProjectHub.HookContext(store, input) is { } context)
            {
                var stdout = Console.OpenStandardOutput();
                var bytes = new System.Text.UTF8Encoding(false).GetBytes(context);
                stdout.Write(bytes);
                stdout.Flush();
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"project hook: {ex.Message}");
        }
        return 0;
    }

    /// <summary>
    /// esgee --projects                       list
    /// esgee --project add &lt;name&gt; [folder]     create (folder defaults to the current directory)
    /// esgee --project use &lt;name|none&gt;         make active (via the resident, so it takes effect now)
    /// esgee --project connect [name]          add the Claude Code hook to the project's repo
    /// </summary>
    private static int RunProject(string[] rest)
    {
        AttachConsole(AttachParentProcess);
        var settings = LoadSettings();
        using var store = new ShotStore(settings.ArchiveRoot);
        var sub = rest.FirstOrDefault()?.ToLowerInvariant() ?? "list";

        switch (sub)
        {
            case "list":
            {
                var projects = store.Projects();
                if (projects.Count == 0) Console.WriteLine("no projects (esgee --project add <name> [folder])");
                foreach (var p in projects)
                    Console.WriteLine($"{(p.Name.Equals(settings.ActiveProject, StringComparison.OrdinalIgnoreCase) ? "*" : " ")} {p.Name,-20} {store.MaxSeq(p.Id),5} captures  {p.Folder}");
                return 0;
            }
            case "add":
            {
                var name = rest.ElementAtOrDefault(1);
                if (string.IsNullOrWhiteSpace(name)) return Fail("usage: esgee --project add <name> [folder]");
                var folder = rest.ElementAtOrDefault(2) ?? Environment.CurrentDirectory;
                if (!Directory.Exists(folder)) return Fail($"no such folder: {folder}");
                var p = store.SaveProject(name, folder);
                Console.WriteLine($"project {p.Name} -> {p.Folder}");
                return 0;
            }
            case "use":
            {
                var name = rest.ElementAtOrDefault(1) ?? "none";
                var reply = Task.Run(() => CommandChannel.SendEnsuringResidentAsync($"project use {name}", TimeSpan.FromSeconds(30)))
                    .GetAwaiter().GetResult();
                Console.WriteLine(reply ?? "error esgee is not running");
                return reply?.StartsWith("ok", StringComparison.Ordinal) == true ? 0 : 1;
            }
            case "connect":
            {
                var name = rest.ElementAtOrDefault(1);
                var p = name is not null ? store.ProjectByName(name) : store.ProjectForPath(Environment.CurrentDirectory);
                if (p is null) return Fail(name is null ? "the current directory isn't in a project" : $"no project named {name}");
                Console.WriteLine($"Claude Code hook written: {ProjectHub.ConnectClaudeCode(p, Environment.ProcessPath!)}");
                return 0;
            }
            default:
                return Fail($"unknown project command '{sub}' (list|add|use|connect)");
        }
    }

    private static int Send(string command)
    {
        AttachConsole(AttachParentProcess);
        var reply = Task.Run(() => CommandChannel.SendEnsuringResidentAsync(command, TimeSpan.FromMinutes(4)))
            .GetAwaiter().GetResult();
        Console.WriteLine(reply ?? "error esgee is not running and could not be started");
        return reply?.StartsWith("ok", StringComparison.Ordinal) == true ? 0 : 1;
    }

    private static int Fail(string message)
    {
        AttachConsole(AttachParentProcess);
        Console.Error.WriteLine("esgee: " + message);
        return 2;
    }
}
