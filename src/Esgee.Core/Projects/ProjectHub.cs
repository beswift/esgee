using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Esgee.Mcp;
using Esgee.Store;

namespace Esgee.Projects;

/// <summary>
/// Projects (docs/PROJECTS.md): an active project files every capture into a
/// folder agents read — hard-linked image, markdown sidecar, inbox.jsonl line —
/// and a Claude Code hook announces new ones on the next prompt. Everything
/// here runs off the capture path: filing starts after the shot is saved and
/// shelved, on a background task.
/// </summary>
public static partial class ProjectHub
{
    /// <summary>How long filing waits for OCR text before writing the sidecar
    /// without it (OCR normally lands in ~1 s).</summary>
    private static readonly TimeSpan OcrWait = TimeSpan.FromSeconds(8);

    /// <summary>A consumer that has never read a project sees what was filed
    /// this recently, not the whole history.</summary>
    private static readonly TimeSpan FirstReadWindow = TimeSpan.FromHours(2);

    private static readonly SemaphoreSlim InboxGate = new(1, 1);

    private const int HookMaxItems = 10;
    private const int HookMaxChars = 9000; // Claude Code caps hook context at 10,000

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string newFile, string existingFile, IntPtr reserved);

    // ---- filing ---------------------------------------------------------------

    /// <summary>
    /// Files <paramref name="shot"/> into <paramref name="project"/>: links the
    /// file(s) under .esgee/captures, writes the sidecar, appends to inbox.jsonl.
    /// <paramref name="machine"/> names where it was captured (the origin for a
    /// capture pushed from another machine).
    /// </summary>
    public static async Task<long> FileAsync(ShotStore store, Project project, Shot shot, string? note, string machine)
    {
        if (!shot.IsVideo)
        {
            var deadline = DateTime.UtcNow + OcrWait;
            while (!store.GetOcr(shot.Id).Done && DateTime.UtcNow < deadline)
                await Task.Delay(300);
        }

        Directory.CreateDirectory(project.CapturesDir);
        EnsureLocalIgnore(project.Folder, ".esgee/");

        var target = Path.Combine(project.CapturesDir, shot.FileName);
        if (File.Exists(target) && new FileInfo(target).Length != new FileInfo(shot.Path).Length)
            target = Path.Combine(project.CapturesDir, $"{shot.Id}_{shot.FileName}");
        LinkOrCopy(shot.Path, target);
        if (shot.IsVideo)
        {
            if (shot.GifPath is { } gif) LinkOrCopy(gif, Path.ChangeExtension(target, ".gif"));
            if (File.Exists(shot.ThumbPath)) LinkOrCopy(shot.ThumbPath, target + ".png");
        }

        var seq = store.FileShot(project.Id, shot.Id, note);
        var sidecar = WriteSidecar(store, project, shot, target, seq, note, machine);

        var (window, app) = store.GetContext(shot.Id);
        var line = new JsonObject
        {
            ["seq"] = seq,
            ["ref"] = $"{AppIdentity.Machine}:{shot.Id}",
            ["machine"] = machine,
            ["file"] = Rel(project, target),
            ["sidecar"] = Rel(project, sidecar),
            ["taken_at"] = shot.TakenAt.ToString("O"),
            ["kind"] = shot.Kind,
            ["note"] = note,
            ["window"] = window,
            ["app"] = app,
        };
        // Burst captures file concurrently; appends to one inbox must not collide.
        await InboxGate.WaitAsync();
        try { await File.AppendAllTextAsync(project.InboxPath, line.ToJsonString() + "\n"); }
        finally { InboxGate.Release(); }
        Log.Info($"project {project.Name}: filed shot {shot.Id} as #{seq} -> {target}");
        return seq;
    }

    /// <summary>Updates a filed capture's note (card ✎) and rewrites its sidecar.</summary>
    public static void SetNote(ShotStore store, Project project, Shot shot, string? note, string machine)
    {
        store.SetNote(project.Id, shot.Id, note);
        var target = Path.Combine(project.CapturesDir, shot.FileName);
        if (!File.Exists(target)) target = Path.Combine(project.CapturesDir, $"{shot.Id}_{shot.FileName}");
        var seq = store.FileShot(project.Id, shot.Id, null);
        WriteSidecar(store, project, shot, target, seq, string.IsNullOrWhiteSpace(note) ? null : note.Trim(), machine);
    }

    private static string WriteSidecar(ShotStore store, Project project, Shot shot, string target, long seq,
        string? note, string machine)
    {
        var (window, app) = store.GetContext(shot.Id);
        var ocr = store.GetOcr(shot.Id).Text;
        var title = note?.Split('\n', 2)[0].Trim() is { Length: > 0 } first
            ? first
            : $"{(shot.IsVideo ? "Recording" : "Capture")} {shot.TakenAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";

        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append($"captured: {shot.TakenAt:O}\n");
        sb.Append($"machine: {machine}\n");
        if (window is not null) sb.Append($"window: {JsonSerializer.Serialize(window)}\n");
        if (app is not null) sb.Append($"app: {app}\n");
        sb.Append($"shot: {AppIdentity.Machine}:{shot.Id}\n");
        sb.Append($"project: {project.Name} #{seq}\n");
        sb.Append($"size: {shot.Width}x{shot.Height}\n");
        if (shot.IsVideo) sb.Append($"duration: {shot.DurationText}\n");
        sb.Append($"file: {Path.GetFileName(target)}\n");
        sb.Append("---\n\n");
        sb.Append($"# {title}\n\n");
        var body = note?.Split('\n', 2) is [_, var rest] ? rest.Trim() : null;
        if (!string.IsNullOrEmpty(body)) sb.Append(body).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(ocr))
            sb.Append("## Screen text\n\n").Append(ocr.Trim()).Append('\n');

        var sidecar = Path.ChangeExtension(target, ".md");
        File.WriteAllText(sidecar, sb.ToString());
        return sidecar;
    }

    private static void LinkOrCopy(string source, string target)
    {
        if (File.Exists(target)) return;
        if (OperatingSystem.IsWindows() && CreateHardLink(target, source, IntPtr.Zero)) return;
        File.Copy(source, target); // different volume, or not NTFS
    }

    /// <summary>Adds a line to .git/info/exclude — a local-only ignore that
    /// never touches the repo's .gitignore or shows up in a commit.</summary>
    public static void EnsureLocalIgnore(string folder, string pattern)
    {
        try
        {
            var gitDir = Path.Combine(folder, ".git");
            if (!Directory.Exists(gitDir)) return; // worktrees/submodules use a .git file; skip them
            var exclude = Path.Combine(gitDir, "info", "exclude");
            Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
            var existing = File.Exists(exclude) ? File.ReadAllLines(exclude) : [];
            if (existing.Any(l => l.Trim() == pattern)) return;
            File.AppendAllText(exclude, (existing.Length > 0 && existing[^1].Length > 0 ? "\n" : "") +
                                        $"# esgee project captures (local only)\n{pattern}\n");
        }
        catch (Exception ex)
        {
            Log.Warn($"project: couldn't update .git/info/exclude in {folder}: {ex.Message}");
        }
    }

    private static string Rel(Project project, string path) =>
        Path.GetRelativePath(project.Folder, path).Replace('\\', '/');

    // ---- agent side: the Claude Code hook ----------------------------------------

    /// <summary>
    /// Body of the UserPromptSubmit hook: given the hook's stdin JSON, returns
    /// the text to inject ("2 new captures in project …" + paths), or null when
    /// the cwd isn't in a project or nothing is new. Marks what it reports as
    /// read for that Claude session.
    /// </summary>
    public static string? HookContext(ShotStore store, string hookJson)
    {
        string? cwd = null, session = null;
        try
        {
            var input = JsonNode.Parse(hookJson);
            cwd = input?["cwd"]?.GetValue<string>();
            session = input?["session_id"]?.GetValue<string>();
        }
        catch (JsonException) { }
        cwd ??= Environment.CurrentDirectory;

        var project = store.ProjectForPath(cwd);
        if (project is null) return null;

        var consumer = "claude:" + (session ?? "default");
        var unread = Unread(store, project, consumer, HookMaxItems * 5);
        if (unread.Count == 0) return null;

        store.MarkRead(project.Id, consumer, unread[^1].Seq);
        var shown = unread.TakeLast(HookMaxItems).ToList();

        var sb = new StringBuilder();
        sb.Append($"esgee: {unread.Count} new capture{(unread.Count == 1 ? "" : "s")} in project \"{project.Name}\" ")
          .Append("since your last message (oldest first). The user took these to show you; view them with the Read tool.\n");
        if (unread.Count > shown.Count)
            sb.Append($"({unread.Count - shown.Count} older ones omitted — see {project.InboxPath})\n");
        foreach (var f in shown)
        {
            var (window, app) = store.GetContext(f.Shot.Id);
            var file = Path.Combine(project.CapturesDir, f.Shot.FileName);
            if (!File.Exists(file)) file = f.Shot.Path;
            sb.Append($"- #{f.Seq} {f.Shot.TakenAt.ToLocalTime():HH:mm:ss}");
            if (f.Shot.Origin.Length > 0) sb.Append($" from {f.Shot.Origin}");
            if (f.Shot.IsVideo) sb.Append($" · recording {f.Shot.DurationText}");
            if (app is not null || window is not null) sb.Append($" · {app}{(window is not null ? $" \"{Clip(window, 80)}\"" : "")}");
            if (!string.IsNullOrWhiteSpace(f.Note)) sb.Append($" — note: {Clip(f.Note, 300)}");
            sb.Append($"\n  {file}\n");
            if (sb.Length > HookMaxChars) break;
        }
        return sb.Length > HookMaxChars ? sb.ToString()[..HookMaxChars] : sb.ToString();
    }

    /// <summary>Unread filed captures for a consumer, oldest first. A consumer
    /// that has never read gets only the recent window, not the backlog.</summary>
    public static List<FiledShot> Unread(ShotStore store, Project project, string consumer, int limit)
    {
        var last = store.LastRead(project.Id, consumer);
        var items = store.ProjectShots(project.Id, Math.Max(0, last), limit: 500);
        if (last < 0)
        {
            var cutoff = DateTimeOffset.Now - FirstReadWindow;
            items = items.Where(f => f.FiledAt >= cutoff).ToList();
        }
        return items.TakeLast(limit).ToList();
    }

    private static string Clip(string s, int max)
    {
        var flat = s.ReplaceLineEndings(" ").Trim();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    /// <summary>
    /// Adds esgee's UserPromptSubmit hook to &lt;folder&gt;/.claude/settings.local.json
    /// (merging with whatever is there; re-pointing an existing esgee entry),
    /// and keeps that file out of git locally. Returns the file written.
    /// </summary>
    public static string ConnectClaudeCode(Project project, string exe)
    {
        var dir = Path.Combine(project.Folder, ".claude");
        var file = Path.Combine(dir, "settings.local.json");
        Directory.CreateDirectory(dir);

        JsonObject root;
        if (File.Exists(file))
        {
            root = JsonNode.Parse(File.ReadAllText(file),
                       documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                   as JsonObject ?? throw new InvalidDataException($"{file} is not a JSON object");
        }
        else root = [];

        var hooks = root["hooks"] as JsonObject ?? (JsonObject)(root["hooks"] = new JsonObject());
        var submit = hooks["UserPromptSubmit"] as JsonArray ?? (JsonArray)(hooks["UserPromptSubmit"] = new JsonArray());

        var ours = new JsonObject
        {
            ["type"] = "command",
            ["command"] = exe,
            ["args"] = new JsonArray("--project-hook"),
            ["timeout"] = 10,
        };

        var replaced = false;
        foreach (var group in submit.OfType<JsonObject>())
        {
            if (group["hooks"] is not JsonArray list) continue;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] is JsonObject h && IsEsgeeHook(h))
                {
                    list[i] = ours.DeepClone();
                    replaced = true;
                }
            }
        }
        if (!replaced) submit.Add(new JsonObject { ["hooks"] = new JsonArray(ours) });

        File.WriteAllText(file, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        EnsureLocalIgnore(project.Folder, ".claude/settings.local.json");
        Log.Info($"project {project.Name}: Claude Code hook written to {file}");
        return file;
    }

    private static bool IsEsgeeHook(JsonObject hook)
    {
        var command = hook["command"]?.GetValue<string>() ?? "";
        var args = hook["args"] as JsonArray;
        return command.EndsWith("esgee.exe", StringComparison.OrdinalIgnoreCase) &&
               (args?.Any(a => a?.GetValue<string>() == "--project-hook") == true ||
                command.Contains("--project-hook"));
    }

    // ---- agent side: MCP tools ------------------------------------------------------

    public static IEnumerable<McpTool> McpTools(ShotStore store)
    {
        yield return new McpTool("list_projects",
            "The user's esgee projects: each is a folder (often a repo) that captures are filed into, " +
            "under <folder>/.esgee/captures with a markdown sidecar per capture.",
            new JsonObject(), [],
            _ =>
            {
                var projects = store.Projects();
                if (projects.Count == 0)
                    return Task.FromResult(new JsonArray(McpServer.Text("No projects yet. The user can create one from the esgee tray menu (Project ▸ New project from folder…).")));
                var sb = new StringBuilder();
                foreach (var p in projects)
                    sb.Append($"{p.Name}: {p.Folder} ({store.MaxSeq(p.Id)} captures)\n");
                return Task.FromResult(new JsonArray(McpServer.Text(sb.ToString().TrimEnd())));
            });

        yield return new McpTool("project_captures",
            "Captures filed into a project, with notes and file paths. Defaults to the project containing " +
            "the current working directory and to only the captures you haven't seen yet.",
            new JsonObject
            {
                ["project"] = new JsonObject { ["type"] = "string", ["description"] = "Project name; default: the project containing the working directory." },
                ["only_new"] = new JsonObject { ["type"] = "boolean", ["description"] = "Only captures not yet returned to this agent (default true)." },
                ["count"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 50, ["description"] = "Max captures (default 10)." },
            },
            [],
            a =>
            {
                var name = McpServer.Str(a, "project");
                var project = name is not null ? store.ProjectByName(name) : store.ProjectForPath(Environment.CurrentDirectory);
                if (project is null)
                    throw new ArgumentException(name is null
                        ? "The working directory isn't inside an esgee project; pass project (see list_projects)."
                        : $"No project named '{name}'.");

                var count = Math.Clamp(McpServer.Int(a, "count") ?? 10, 1, 50);
                List<FiledShot> items;
                if (McpServer.Bool(a, "only_new") ?? true)
                {
                    items = Unread(store, project, "mcp", count);
                    if (items.Count > 0) store.MarkRead(project.Id, "mcp", items[^1].Seq);
                }
                else items = store.RecentProjectShots(project.Id, count);

                if (items.Count == 0)
                    return Task.FromResult(new JsonArray(McpServer.Text($"No new captures in project \"{project.Name}\".")));

                var sb = new StringBuilder($"Project \"{project.Name}\" ({project.Folder}):\n");
                foreach (var f in items)
                {
                    var file = Path.Combine(project.CapturesDir, f.Shot.FileName);
                    if (!File.Exists(file)) file = f.Shot.Path;
                    sb.Append($"#{f.Seq} [{AppIdentity.Machine}:{f.Shot.Id}] {f.Shot.TakenAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                    if (f.Shot.Origin.Length > 0) sb.Append($" from {f.Shot.Origin}");
                    if (!string.IsNullOrWhiteSpace(f.Note)) sb.Append($" — {f.Note}");
                    sb.Append($"\n  {file}\n");
                }
                sb.Append("Use get_capture with a ref to see one, or read the files directly.");
                return Task.FromResult(new JsonArray(McpServer.Text(sb.ToString())));
            });
    }
}
