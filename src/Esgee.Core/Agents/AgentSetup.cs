using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Esgee.Agents;

/// <summary>The command line an agent launches to get esgee's MCP tools:
/// `esgee.exe mcp` from the app, `esgee-node mcp [--archive-root …]` on a node.</summary>
public sealed record AgentTarget(string Exe, IReadOnlyList<string> Args)
{
    /// <summary>Does an existing registration launch this same server? The
    /// verb compares without dashes, so the `--mcp` an earlier setup text
    /// wrote still counts — repair never churns a config that works.</summary>
    public bool Matches(string? command, IReadOnlyList<string>? args)
    {
        if (command is null || args is null || args.Count != Args.Count) return false;
        var paths = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(NormalizePath(command), NormalizePath(Exe), paths)) return false;
        for (var i = 0; i < args.Count; i++)
        {
            var (have, want) = i == 0 ? (args[i].TrimStart('-'), Args[i].TrimStart('-')) : (args[i], Args[i]);
            if (!string.Equals(have, want, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    public override string ToString() =>
        string.Join(' ', new[] { Quote(Exe) }.Concat(Args.Select(Quote)));

    private static string Quote(string s) => s.Contains(' ') ? $"\"{s}\"" : s;

    private static string NormalizePath(string p)
    {
        p = p.Trim().Trim('"');
        return OperatingSystem.IsWindows() ? p.Replace('/', '\\') : p;
    }
}

public enum AgentState
{
    /// <summary>Registered and pointing at this esgee.</summary>
    Connected,
    /// <summary>Registered, but for a different command line (status only).</summary>
    Stale,
    /// <summary>Not registered.</summary>
    Off,
    /// <summary>That agent isn't on this machine — nothing to do.</summary>
    NotInstalled,
    /// <summary>Something esgee won't touch holds the slot (your own skill,
    /// a config shape esgee can't edit safely).</summary>
    Foreign,
    Failed,
}

public sealed record AgentReport(string Agent, AgentState State, string Detail, bool Changed = false)
{
    /// <summary>Nothing for the user to do.</summary>
    public bool Ok => State is AgentState.Connected or AgentState.NotInstalled;

    public override string ToString() => $"{Agent,-12} {State.ToString().ToLowerInvariant()}{(Changed ? " (changed)" : "")}: {Detail}";
}

/// <summary>Where each agent keeps its config, resolved the way the agents
/// themselves resolve it: Claude Code and Codex honor CLAUDE_CONFIG_DIR /
/// CODEX_HOME, and otherwise use the USERPROFILE / HOME variable — so a test
/// with a scratch home redirects all of it (GetFolderPath ignores both).</summary>
public sealed class AgentPaths
{
    public string Home { get; }
    public string ClaudeDir { get; }
    public string ClaudeJson { get; }
    public string CodexDir { get; }
    public string CodexConfig => Path.Combine(CodexDir, "config.toml");
    public string SkillDir => Path.Combine(ClaudeDir, "skills", "esgee");
    public string SkillFile => Path.Combine(SkillDir, "SKILL.md");

    public AgentPaths(string? home = null)
    {
        Home = home ?? Env(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var claudeConfig = Env("CLAUDE_CONFIG_DIR");
        ClaudeDir = claudeConfig ?? Path.Combine(Home, ".claude");
        ClaudeJson = Path.Combine(claudeConfig ?? Home, ".claude.json");
        CodexDir = Env("CODEX_HOME") ?? Path.Combine(Home, ".codex");
    }

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
}

/// <summary>
/// "Connect my agents": esgee registers itself with the coding agents on this
/// machine and keeps itself registered. Three pieces, each idempotent and each
/// touching only its own slot:
/// <list type="bullet">
/// <item>Claude Code — a user-scope MCP server, through the `claude` CLI
/// (~/.claude.json is a large file Claude Code rewrites constantly; only its
/// own CLI edits it). Read straight from the file to decide, so a healthy
/// registration costs no process spawn.</item>
/// <item>Codex — the `[mcp_servers.esgee]` table in ~/.codex/config.toml,
/// edited in place (<see cref="CodexToml"/>): backup, only that table, atomic
/// replace.</item>
/// <item>The esgee skill — ~/.claude/skills/esgee/SKILL.md, shipped inside
/// the app, telling agents when to reach for esgee without being asked.</item>
/// </list>
/// Everything is synchronous and may spawn processes: call it off the UI thread.
/// </summary>
public static class AgentSetup
{
    public const string ClaudeCode = "Claude Code";
    public const string Codex = "Codex";
    public const string Skill = "esgee skill";

    /// <summary>Marks the installed SKILL.md as ours; a file without it is the
    /// user's own and is never overwritten or deleted.</summary>
    internal const string SkillMarker = "<!-- esgee-managed";

    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(60);

    // Two clicks in a row, or the startup repair racing a click, must not
    // interleave remove/add or two config rewrites.
    private static readonly Lock Gate = new();

    public static IReadOnlyList<AgentReport> Connect(AgentTarget target, AgentPaths? paths = null)
    {
        paths ??= new AgentPaths();
        lock (Gate)
            return [Guard(ClaudeCode, () => ConnectClaude(target, paths)),
                    Guard(Codex, () => ConnectCodex(target, paths)),
                    Guard(Skill, () => InstallSkill(paths))];
    }

    public static IReadOnlyList<AgentReport> Disconnect(AgentTarget target, AgentPaths? paths = null)
    {
        paths ??= new AgentPaths();
        lock (Gate)
            return [Guard(ClaudeCode, () => DisconnectClaude(paths)),
                    Guard(Codex, () => DisconnectCodex(paths)),
                    Guard(Skill, () => RemoveSkill(paths))];
    }

    /// <summary>Read-only: no process spawns, no writes. Cheap enough for a
    /// tray menu opening (a few hundred KB of JSON at most).</summary>
    public static IReadOnlyList<AgentReport> Status(AgentTarget target, AgentPaths? paths = null)
    {
        paths ??= new AgentPaths();
        return [Guard(ClaudeCode, () => ClaudeStatus(target, paths)),
                Guard(Codex, () => CodexStatus(target, paths)),
                Guard(Skill, () => SkillStatus(paths))];
    }

    /// <summary>One status line for a menu: "✓ connected: Claude Code, Codex"
    /// or the first problem. Shared by the Windows tray and the Mac menu (via
    /// `esgee-node agents --json`) so both say the same thing.</summary>
    public static string Summary(IReadOnlyList<AgentReport> reports, string where = "this PC")
    {
        var problem = reports.FirstOrDefault(r => !r.Ok && r.Agent != Skill)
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
            .Where(r => r.State == AgentState.Connected && r.Agent != Skill)
            .Select(r => r.Agent).ToList();
        return connected.Count == 0
            ? $"no Claude Code or Codex on {where} yet"
            : $"✓ connected: {string.Join(", ", connected)}";
    }

    private static AgentReport Guard(string agent, Func<AgentReport> work)
    {
        try { return work(); }
        catch (Exception ex)
        {
            Log.Warn($"agents: {agent}: {ex.Message}");
            return new(agent, AgentState.Failed, ex.Message);
        }
    }

    // ---- Claude Code ----------------------------------------------------------

    private static bool ClaudePresent(AgentPaths paths, out string? cli)
    {
        cli = FindClaudeCli(paths);
        return cli is not null || Directory.Exists(paths.ClaudeDir) || File.Exists(paths.ClaudeJson);
    }

    private static AgentReport ClaudeStatus(AgentTarget target, AgentPaths paths)
    {
        var reg = ReadClaudeRegistration(paths.ClaudeJson);
        if (reg is null)
            return ClaudePresent(paths, out _)
                ? new(ClaudeCode, AgentState.Off, "no esgee MCP server in user scope")
                : new(ClaudeCode, AgentState.NotInstalled, "not on this machine");
        return target.Matches(reg.Value.Command, reg.Value.Args)
            ? new(ClaudeCode, AgentState.Connected, $"user-scope MCP server -> {target}")
            : new(ClaudeCode, AgentState.Stale, $"registered for {reg.Value.Command} {string.Join(' ', reg.Value.Args)}");
    }

    private static AgentReport ConnectClaude(AgentTarget target, AgentPaths paths)
    {
        var before = ReadClaudeRegistration(paths.ClaudeJson);
        if (before is { } b && target.Matches(b.Command, b.Args))
            return new(ClaudeCode, AgentState.Connected, $"user-scope MCP server -> {target}");

        if (!ClaudePresent(paths, out var cli))
            return new(ClaudeCode, AgentState.NotInstalled, "not on this machine");
        if (cli is null)
            return new(ClaudeCode, AgentState.Failed,
                "the claude CLI isn't on PATH, so esgee can't register itself (install Claude Code's CLI, then toggle again)");

        if (before is not null)
        {
            var (rc, output) = RunCli(cli, ["mcp", "remove", "--scope", "user", "esgee"], paths);
            Log.Info($"agents: claude mcp remove (stale esgee entry) → exit {rc} {Squash(output)}");
        }

        // `mcp add <name> <exe> mcp` — no `--` separator: Windows PowerShell
        // strips it, and the app's args never start with a dash anyway. A
        // node target carries dashed options (--archive-root), which `mcp add`
        // would take as its own; those go through add-json, one argv element.
        string[] add = target.Args.Any(a => a.StartsWith('-'))
            ? ["mcp", "add-json", "--scope", "user", "esgee", new JsonObject
              {
                  ["type"] = "stdio",
                  ["command"] = target.Exe,
                  ["args"] = new JsonArray([.. target.Args.Select(a => (JsonNode)a)]),
              }.ToJsonString()]
            : ["mcp", "add", "--scope", "user", "--transport", "stdio", "esgee", target.Exe, .. target.Args];
        var (code, addOutput) = RunCli(cli, add, paths);

        var after = ReadClaudeRegistration(paths.ClaudeJson);
        if (after is { } a && target.Matches(a.Command, a.Args))
        {
            Log.Info($"agents: Claude Code {(before is null ? "registered" : "re-pointed")} → {target}");
            return new(ClaudeCode, AgentState.Connected, $"user-scope MCP server -> {target}", Changed: true);
        }
        return new(ClaudeCode, AgentState.Failed, $"claude mcp add exited {code}: {Squash(addOutput)}");
    }

    private static AgentReport DisconnectClaude(AgentPaths paths)
    {
        if (ReadClaudeRegistration(paths.ClaudeJson) is null)
            return new(ClaudeCode, ClaudePresent(paths, out _) ? AgentState.Off : AgentState.NotInstalled, "not registered");
        if (FindClaudeCli(paths) is not { } cli)
            return new(ClaudeCode, AgentState.Failed, "the claude CLI isn't on PATH; run `claude mcp remove --scope user esgee` yourself");

        var (code, output) = RunCli(cli, ["mcp", "remove", "--scope", "user", "esgee"], paths);
        if (ReadClaudeRegistration(paths.ClaudeJson) is null)
        {
            Log.Info("agents: Claude Code esgee MCP server removed");
            return new(ClaudeCode, AgentState.Off, "removed", Changed: true);
        }
        return new(ClaudeCode, AgentState.Failed, $"claude mcp remove exited {code}: {Squash(output)}");
    }

    /// <summary>The user-scope `mcpServers.esgee` entry in ~/.claude.json, or
    /// null when there is none. Shared read: Claude Code may be writing it.</summary>
    internal static (string? Command, string[] Args)? ReadClaudeRegistration(string claudeJson)
    {
        if (!File.Exists(claudeJson)) return null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(claudeJson, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                });
                if (!doc.RootElement.TryGetProperty("mcpServers", out var servers) ||
                    servers.ValueKind != JsonValueKind.Object ||
                    !servers.TryGetProperty("esgee", out var entry) ||
                    entry.ValueKind != JsonValueKind.Object)
                    return null;
                var command = entry.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String
                    ? c.GetString() : null;
                var args = entry.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array
                    ? a.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.ToString()).ToArray()
                    : [];
                return (command, args);
            }
            // Caught mid-rewrite by Claude Code: once more, shortly.
            catch (JsonException) when (attempt < 2) { Thread.Sleep(400); }
            catch (IOException) when (attempt < 2) { Thread.Sleep(400); }
        }
    }

    /// <summary>The claude CLI, looked up the way a fresh terminal would: the
    /// resident's own PATH is from logon and misses a CLI installed since, so
    /// the registry's user and machine PATH are searched too, then the
    /// installers' usual homes. An npm shim (claude.cmd) is resolved to the
    /// native claude.exe it wraps when that exists — no cmd.exe quoting.</summary>
    internal static string? FindClaudeCli(AgentPaths paths)
    {
        var extra = OperatingSystem.IsWindows()
            ? new[]
            {
                Path.Combine(paths.Home, ".local", "bin"),
                Path.Combine(paths.Home, ".claude", "local"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"),
            }
            : [Path.Combine(paths.Home, ".local", "bin"), Path.Combine(paths.Home, ".claude", "local"),
               "/usr/local/bin", "/usr/bin", "/opt/homebrew/bin"];
        var found = FindExecutable("claude", extra);
        if (found is null || !found.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)) return found;

        var native = Path.Combine(Path.GetDirectoryName(found)!, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
        return File.Exists(native) ? native : found;
    }

    /// <summary>Full path of an executable on the (fresh) PATH or in one of
    /// <paramref name="extraDirs"/>, or null.</summary>
    internal static string? FindExecutable(string name, IEnumerable<string> extraDirs)
    {
        var names = OperatingSystem.IsWindows() ? new[] { name + ".exe", name + ".cmd" } : [name];
        foreach (var dir in SearchPath().Concat(extraDirs))
        {
            foreach (var n in names)
            {
                try
                {
                    var candidate = Path.Combine(dir, n);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { /* a junk PATH entry */ }
            }
        }
        return null;
    }

    private static IEnumerable<string> SearchPath()
    {
        var parts = new List<string?> { Environment.GetEnvironmentVariable("PATH") };
        if (OperatingSystem.IsWindows())
        {
            parts.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User));
            parts.Add(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
        }
        return parts.OfType<string>()
            .SelectMany(p => p.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(Environment.ExpandEnvironmentVariables)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    private static (int Code, string Output) RunCli(string cli, IReadOnlyList<string> args, AgentPaths paths)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Directory.Exists(paths.Home) ? paths.Home : Environment.CurrentDirectory,
        };
        if (cli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            // Only an npm shim with no native binary beside it lands here.
            // cmd.exe re-parses the line: refuse what it would mangle.
            if (args.Any(a => a.IndexOfAny(['"', '%', '\r', '\n']) >= 0))
                return (-1, "can't pass these arguments through claude.cmd safely");
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.Arguments = $"/d /s /c \"\"{cli}\" {string.Join(' ', args.Select(a => a.Contains(' ') || a.Length == 0 ? $"\"{a}\"" : a))}\"";
        }
        else
        {
            psi.FileName = cli;
            foreach (var a in args) psi.ArgumentList.Add(a);
        }

        // A CLI installed after logon may need its own directory (an old npm
        // shim calls node) — hand the child the fresh PATH. And never let it
        // think it's nested inside a Claude Code session.
        psi.Environment["PATH"] = string.Join(Path.PathSeparator, SearchPath());
        psi.Environment.Remove("CLAUDECODE");
        psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");

        var sw = Stopwatch.StartNew();
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"couldn't start {cli}");
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(CliTimeout))
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return (-1, $"timed out after {CliTimeout.TotalSeconds:0}s");
        }
        p.WaitForExit();
        var output = (stdout.Result + "\n" + stderr.Result).Trim();
        Log.Info($"agents: {Path.GetFileName(cli)} {string.Join(' ', args.Take(2))} → exit {p.ExitCode} in {sw.ElapsedMilliseconds} ms");
        return (p.ExitCode, output);
    }

    // ---- Codex ----------------------------------------------------------------

    /// <summary>The config.toml table esgee writes, for copy-paste setups.</summary>
    public static string CodexBlock(AgentTarget target) => CodexToml.Block(target);

    private static bool CodexPresent(AgentPaths paths) =>
        Directory.Exists(paths.CodexDir) ||
        FindExecutable("codex", OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OpenAI", "Codex", "bin")]
            : [Path.Combine(paths.Home, ".local", "bin"), "/usr/local/bin", "/opt/homebrew/bin"]) is not null;

    private static AgentReport CodexStatus(AgentTarget target, AgentPaths paths)
    {
        if (!CodexPresent(paths)) return new(Codex, AgentState.NotInstalled, "not on this machine");
        var text = File.Exists(paths.CodexConfig) ? ReadText(paths.CodexConfig).Text : "";
        var doc = CodexToml.Analyze(text);
        if (doc.Unsupported is { } why) return new(Codex, AgentState.Foreign, why);
        if (!doc.HasEsgee) return new(Codex, AgentState.Off, $"no [mcp_servers.esgee] in {paths.CodexConfig}");
        return target.Matches(doc.Command, doc.Args)
            ? new(Codex, AgentState.Connected, $"[mcp_servers.esgee] in {paths.CodexConfig}")
            : new(Codex, AgentState.Stale, $"[mcp_servers.esgee] runs {doc.Command} {string.Join(' ', doc.Args ?? [])}");
    }

    private static AgentReport ConnectCodex(AgentTarget target, AgentPaths paths)
    {
        if (!CodexPresent(paths)) return new(Codex, AgentState.NotInstalled, "not on this machine");
        return EditCodex(paths, text =>
        {
            var doc = CodexToml.Analyze(text);
            if (doc.Unsupported is { } why) return (null, new(Codex, AgentState.Foreign, why));
            if (doc.HasEsgee && target.Matches(doc.Command, doc.Args))
                return (null, new(Codex, AgentState.Connected, $"[mcp_servers.esgee] in {paths.CodexConfig}"));
            return (CodexToml.WithEsgee(text, target),
                new(Codex, AgentState.Connected, $"[mcp_servers.esgee] in {paths.CodexConfig}", Changed: true));
        });
    }

    private static AgentReport DisconnectCodex(AgentPaths paths)
    {
        if (!File.Exists(paths.CodexConfig))
            return new(Codex, CodexPresent(paths) ? AgentState.Off : AgentState.NotInstalled, "not registered");
        return EditCodex(paths, text =>
        {
            var doc = CodexToml.Analyze(text);
            if (doc.Unsupported is { } why) return (null, new(Codex, AgentState.Foreign, why));
            if (!doc.HasEsgee) return (null, new(Codex, AgentState.Off, "not registered"));
            return (CodexToml.WithoutEsgee(text), new(Codex, AgentState.Off, "removed", Changed: true));
        });
    }

    /// <summary>Read → decide → write, where the write only lands if the file
    /// is still byte-for-byte what was read (Codex rewrites its own config —
    /// trust prompts, model switches). Backup first, then an atomic replace.</summary>
    private static AgentReport EditCodex(AgentPaths paths, Func<string, (string? NewText, AgentReport Report)> decide)
    {
        // A dotfiles setup symlinks config.toml: edit what it points at, or the
        // rename below would replace the link with a plain file.
        var file = paths.CodexConfig;
        if (File.Exists(file) && new FileInfo(file).ResolveLinkTarget(returnFinalTarget: true) is { } real)
            file = real.FullName;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (text, raw, bom) = File.Exists(file) ? ReadText(file) : ("", null, false);
            var (newText, report) = decide(text);
            if (newText is null) return report;

            if (raw is null ? File.Exists(file) : !File.ReadAllBytes(file).AsSpan().SequenceEqual(raw)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!); // Codex on PATH, never run yet
            var backup = raw is null ? null : Backup(file);
            WriteAtomic(file, newText, bom);
            Log.Info($"agents: Codex {file} updated ({report.Detail}){(backup is null ? "" : $"; backup {backup}")}");
            return report;
        }
        return new(Codex, AgentState.Failed, $"{file} kept changing while esgee tried to edit it; try again");
    }

    /// <summary>config.toml.esgee-backup-&lt;stamp&gt; beside it; the newest three are kept.</summary>
    private static string Backup(string file)
    {
        var dir = Path.GetDirectoryName(file)!;
        var name = Path.GetFileName(file);
        var backup = Path.Combine(dir, $"{name}.esgee-backup-{DateTime.Now:yyyyMMdd-HHmmss}");
        File.Copy(file, backup, overwrite: true);
        foreach (var old in Directory.GetFiles(dir, $"{name}.esgee-backup-*").OrderDescending().Skip(3))
        {
            try { File.Delete(old); } catch { /* next time */ }
        }
        return backup;
    }

    // ---- skill ----------------------------------------------------------------

    /// <summary>The SKILL.md shipped inside the app (LF line endings, whatever
    /// the checkout used, so builds agree on "unchanged").</summary>
    internal static string SkillText()
    {
        using var stream = typeof(AgentSetup).Assembly.GetManifestResourceStream("esgee.SKILL.md")
            ?? throw new InvalidOperationException("esgee.SKILL.md resource missing from the build");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    private static AgentReport SkillStatus(AgentPaths paths)
    {
        if (!File.Exists(paths.SkillFile))
            return ClaudePresent(paths, out _)
                ? new(Skill, AgentState.Off, "not installed")
                : new(Skill, AgentState.NotInstalled, "no Claude Code here");
        var existing = ReadText(paths.SkillFile).Text;
        if (!existing.Contains(SkillMarker)) return new(Skill, AgentState.Foreign, $"{paths.SkillFile} is your own; esgee leaves it alone");
        return existing.Replace("\r\n", "\n") == SkillText()
            ? new(Skill, AgentState.Connected, paths.SkillFile)
            : new(Skill, AgentState.Stale, $"{paths.SkillFile} is from another esgee version");
    }

    private static AgentReport InstallSkill(AgentPaths paths)
    {
        if (!ClaudePresent(paths, out _)) return new(Skill, AgentState.NotInstalled, "no Claude Code here");
        var want = SkillText();
        if (File.Exists(paths.SkillFile))
        {
            var existing = ReadText(paths.SkillFile).Text;
            if (!existing.Contains(SkillMarker))
                return new(Skill, AgentState.Foreign, $"{paths.SkillFile} is your own; esgee leaves it alone");
            if (existing.Replace("\r\n", "\n") == want) return new(Skill, AgentState.Connected, paths.SkillFile);
        }
        Directory.CreateDirectory(paths.SkillDir);
        WriteAtomic(paths.SkillFile, want, bom: false);
        Log.Info($"agents: skill written to {paths.SkillFile}");
        return new(Skill, AgentState.Connected, paths.SkillFile, Changed: true);
    }

    private static AgentReport RemoveSkill(AgentPaths paths)
    {
        if (!File.Exists(paths.SkillFile)) return new(Skill, AgentState.Off, "not installed");
        if (!ReadText(paths.SkillFile).Text.Contains(SkillMarker))
            return new(Skill, AgentState.Foreign, $"{paths.SkillFile} is your own; esgee leaves it alone");
        File.Delete(paths.SkillFile);
        try { if (!Directory.EnumerateFileSystemEntries(paths.SkillDir).Any()) Directory.Delete(paths.SkillDir); }
        catch { /* something else lives there; fine */ }
        Log.Info($"agents: skill removed from {paths.SkillFile}");
        return new(Skill, AgentState.Off, "removed", Changed: true);
    }

    // ---- files ----------------------------------------------------------------

    private static (string Text, byte[]? Raw, bool Bom) ReadText(string file)
    {
        var raw = File.ReadAllBytes(file);
        var bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        return (Encoding.UTF8.GetString(raw, bom ? 3 : 0, raw.Length - (bom ? 3 : 0)), raw, bom);
    }

    /// <summary>Temp file beside the target, then one rename over it: a reader
    /// (Codex starting up) sees the old file or the new one, never half.</summary>
    internal static void WriteAtomic(string file, string text, bool bom)
    {
        var tmp = $"{file}.esgee-tmp-{Environment.ProcessId}";
        File.WriteAllText(tmp, text, new UTF8Encoding(bom));
        try
        {
            if (File.Exists(file)) File.Replace(tmp, file, null);
            else File.Move(tmp, file);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    private static string Squash(string s)
    {
        var flat = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= 300 ? flat : flat[..300] + "...";
    }
}
