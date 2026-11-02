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
    /// capture pushed from another machine). Idempotent: re-filing (a dedupe, a
    /// re-push carrying a note) reuses the link and only rewrites the sidecar.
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
        KeepOutOfGit(project);

        // Reuse the link a previous filing made; otherwise pick a free name.
        var target = store.GetFiled(project.Id, shot.Id)?.File is { } known && File.Exists(known)
            ? known
            : FreeTarget(project, shot);
        LinkOrCopy(shot.Path, target);
        if (shot.IsVideo)
        {
            if (shot.GifPath is { } gif) LinkOrCopy(gif, Path.ChangeExtension(target, ".gif"));
            if (File.Exists(shot.ThumbPath)) LinkOrCopy(shot.ThumbPath, target + ".png");
        }

        var (seq, existed) = store.FileShot(project.Id, shot.Id, note, target);

        // The note comes from the index, not the parameter: a ✎ note saved while
        // filing waited on OCR is already there. Re-checked after writing, in
        // case one lands in between.
        var filedNote = store.GetFiled(project.Id, shot.Id)?.Note;
        var sidecar = WriteSidecar(store, project, shot, target, seq, filedNote, machine);
        var latest = store.GetFiled(project.Id, shot.Id)?.Note;
        if (latest != filedNote) WriteSidecar(store, project, shot, target, seq, latest, machine);

        if (!existed || note is not null)
        {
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
                ["note"] = latest,
                ["window"] = window,
                ["app"] = app,
                ["update"] = existed ? true : null,
            };
            // Burst captures file concurrently; appends to one inbox must not collide.
            await InboxGate.WaitAsync();
            try { await File.AppendAllTextAsync(project.InboxPath, line.ToJsonString() + "\n"); }
            finally { InboxGate.Release(); }
        }
        Log.Info($"project {project.Name}: {(existed ? "re-filed" : "filed")} shot {shot.Id} as #{seq} -> {target}");
        return seq;
    }

    /// <summary>Sets (or clears) a capture's note from the card's ✎. Works even
    /// before filing finished: the note goes into the index first, and filing
    /// writes the sidecar from there.</summary>
    public static void SetNote(ShotStore store, Project project, Shot shot, string? note, string machine)
    {
        store.SetNote(project.Id, shot.Id, note);
        if (store.GetFiled(project.Id, shot.Id) is { File: { } file } filed && File.Exists(file))
            WriteSidecar(store, project, shot, file, filed.Seq, filed.Note, machine);
    }

    private static string FreeTarget(Project project, Shot shot)
    {
        var target = Path.Combine(project.CapturesDir, shot.FileName);
        return File.Exists(target) ? Path.Combine(project.CapturesDir, $"{shot.Id}_{shot.FileName}") : target;
    }

    private static string WriteSidecar(ShotStore store, Project project, Shot shot, string target, long seq,
        string? note, string machine)
    {
        var (window, app) = store.GetContext(shot.Id);
        var ocr = store.GetOcr(shot.Id).Text;
        var title = note?.Split('\n', 2)[0].Trim() is { Length: > 0 } first
            ? first
            : $"{(shot.IsVideo ? "Recording" : "Capture")} {shot.TakenAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";

        // Every free-text value is JSON-quoted: machine/app/window can arrive from
        // another machine, and a stray newline must not forge front-matter keys.
        static string Q(string s) => JsonSerializer.Serialize(s);
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append($"captured: {shot.TakenAt:O}\n");
        sb.Append($"machine: {Q(machine)}\n");
        if (window is not null) sb.Append($"window: {Q(window)}\n");
        if (app is not null) sb.Append($"app: {Q(app)}\n");
        sb.Append($"shot: {Q($"{AppIdentity.Machine}:{shot.Id}")}\n");
        sb.Append($"project: {Q(project.Name)}\n");
        sb.Append($"seq: {seq}\n");
        sb.Append($"size: {shot.Width}x{shot.Height}\n");
        if (shot.IsVideo) sb.Append($"duration: {Q(shot.DurationText)}\n");
        sb.Append($"file: {Q(Path.GetFileName(target))}\n");
        sb.Append("---\n\n");
        sb.Append($"# {Flat(title)}\n\n");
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

    /// <summary>
    /// Captures must never ride into a commit. `.esgee/.gitignore` containing
    /// "*" covers every layout (repo root, subfolder, worktree, submodule);
    /// the info/exclude line is belt and braces for tools that skip nested
    /// ignores.
    /// </summary>
    private static void KeepOutOfGit(Project project)
    {
        try
        {
            var ignore = Path.Combine(project.EsgeeDir, ".gitignore");
            if (!File.Exists(ignore))
                File.WriteAllText(ignore, "# esgee project captures: local only, never committed\n*\n");
        }
        catch (Exception ex)
        {
            Log.Warn($"project {project.Name}: couldn't write .esgee/.gitignore: {ex.Message}");
        }
        ExcludeFromGit(project.Folder, ".esgee/");
    }

    /// <summary>
    /// Adds a path under <paramref name="folder"/> to the repo's local exclude
    /// file (never committed). Finds the repo by walking up, so a project that
    /// is a subfolder of a repo works; a worktree's ".git" file is followed to
    /// its common git dir.
    /// </summary>
    public static void ExcludeFromGit(string folder, string relativePath)
    {
        try
        {
            string? root = null, gitDir = null;
            for (var dir = new DirectoryInfo(Path.GetFullPath(folder)); dir is not null; dir = dir.Parent)
            {
                var dotGit = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(dotGit)) { root = dir.FullName; gitDir = dotGit; break; }
                if (File.Exists(dotGit))
                {
                    var line = File.ReadLines(dotGit).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.Ordinal));
                    if (line is null) return;
                    var path = line["gitdir:".Length..].Trim();
                    var worktreeGit = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(dir.FullName, path));
                    var common = Path.Combine(worktreeGit, "commondir");
                    gitDir = File.Exists(common)
                        ? Path.GetFullPath(Path.Combine(worktreeGit, File.ReadAllText(common).Trim()))
                        : worktreeGit;
                    root = dir.FullName;
                    break;
                }
            }
            if (root is null || gitDir is null) return; // not in a repo: nothing to protect

            var full = Path.Combine(folder, relativePath.TrimEnd('/', '\\'));
            var pattern = "/" + Path.GetRelativePath(root, full).Replace('\\', '/') +
                          (relativePath.EndsWith('/') ? "/" : "");
            var exclude = Path.Combine(gitDir, "info", "exclude");
            Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
            var existing = File.Exists(exclude) ? File.ReadAllLines(exclude) : [];
            if (existing.Any(l => l.Trim() == pattern)) return;
            File.AppendAllText(exclude, (existing.Length > 0 && existing[^1].Length > 0 ? "\n" : "") +
                                        $"# esgee (local only)\n{pattern}\n");
        }
        catch (Exception ex)
        {
            Log.Warn($"project: couldn't update the git exclude for {folder}: {ex.Message}");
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
            cwd = input?["cwd"] is JsonValue c && c.TryGetValue<string>(out var cs) ? cs : null;
            session = input?["session_id"] is JsonValue s && s.TryGetValue<string>(out var ss) ? ss : null;
        }
        catch (JsonException) { }
        cwd ??= Environment.CurrentDirectory;

        var project = store.ProjectForPath(cwd);
        if (project is null) return null;

        var consumer = "claude:" + (session ?? "default");
        var (shown, total, maxSeq) = Unread(store, project, consumer, HookMaxItems);
        store.MarkRead(project.Id, consumer, maxSeq); // also starts a fresh session's cursor
        if (shown.Count == 0) return null;

        var sb = new StringBuilder();
        sb.Append($"esgee: {total} new capture{(total == 1 ? "" : "s")} in project \"{Flat(project.Name)}\" ")
          .Append("since your last message (oldest first). The user took these to show you; view them with the Read tool.\n");
        if (total > shown.Count)
            sb.Append($"({total - shown.Count} older ones omitted — see {project.InboxPath})\n");
        foreach (var f in shown)
        {
            var (window, app) = store.GetContext(f.Shot.Id);
            var file = f.File is { } linked && File.Exists(linked) ? linked : f.Shot.Path;
            sb.Append($"- #{f.Seq} {f.Shot.TakenAt.ToLocalTime():HH:mm:ss}");
            if (f.Shot.Origin.Length > 0) sb.Append($" from {Clip(f.Shot.Origin, 40)}");
            if (f.Shot.IsVideo) sb.Append($" · recording {f.Shot.DurationText}");
            if (app is not null || window is not null)
                sb.Append($" · {Clip(app ?? "", 40)}{(window is not null ? $" \"{Clip(window, 80)}\"" : "")}");
            if (!string.IsNullOrWhiteSpace(f.Note)) sb.Append($" — note: {Clip(f.Note, 300)}");
            sb.Append($"\n  {file}\n");
            if (sb.Length > HookMaxChars) break;
        }
        return sb.Length > HookMaxChars ? sb.ToString()[..HookMaxChars] : sb.ToString();
    }

    /// <summary>
    /// What a consumer hasn't seen: the newest <paramref name="limit"/> unread
    /// captures (oldest first), how many are unread in total, and the cursor to
    /// mark read. A consumer that has never read sees only what was filed in
    /// the last couple of hours — never the project's whole history — and a
    /// consumer far behind sees the latest, with the rest summarized.
    /// </summary>
    public static (List<FiledShot> Items, long Total, long MaxSeq) Unread(
        ShotStore store, Project project, string consumer, int limit)
    {
        var last = store.LastRead(project.Id, consumer);
        var max = store.MaxSeq(project.Id);
        if (last < 0)
        {
            var cutoff = DateTimeOffset.Now - FirstReadWindow;
            var recent = store.ProjectShotsNewest(project.Id, 0, limit).Where(f => f.FiledAt >= cutoff).ToList();
            return (recent, recent.Count, max);
        }
        var items = store.ProjectShotsNewest(project.Id, last, limit);
        return (items, Math.Max(items.Count, max - last), max);
    }

    /// <summary>One line, no control characters (text may come from another machine).</summary>
    private static string Flat(string s) =>
        new(s.ReplaceLineEndings(" ").Where(c => !char.IsControl(c)).ToArray());

    private static string Clip(string s, int max)
    {
        var flat = Flat(s).Trim();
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
        ExcludeFromGit(project.Folder, ".claude/settings.local.json");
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

    /// <param name="consumer">Read-cursor identity for "only new" — one per MCP
    /// server process, i.e. per agent session, so two agents never consume
    /// each other's captures.</param>
    public static IEnumerable<McpTool> McpTools(ShotStore store, string consumer)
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
                long total;
                if (McpServer.Bool(a, "only_new") ?? true)
                {
                    (items, total, var maxSeq) = Unread(store, project, consumer, count);
                    store.MarkRead(project.Id, consumer, maxSeq);
                }
                else
                {
                    items = store.RecentProjectShots(project.Id, count);
                    items.Reverse(); // oldest first, like the unread listing
                    total = items.Count;
                }

                if (items.Count == 0)
                    return Task.FromResult(new JsonArray(McpServer.Text($"No new captures in project \"{project.Name}\".")));

                var sb = new StringBuilder($"Project \"{project.Name}\" ({project.Folder}):\n");
                if (total > items.Count) sb.Append($"({total - items.Count} older ones omitted — see {project.InboxPath})\n");
                foreach (var f in items)
                {
                    var file = f.File is { } linked && File.Exists(linked) ? linked : f.Shot.Path;
                    sb.Append($"#{f.Seq} [{AppIdentity.Machine}:{f.Shot.Id}] {f.Shot.TakenAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                    if (f.Shot.Origin.Length > 0) sb.Append($" from {Clip(f.Shot.Origin, 40)}");
                    if (!string.IsNullOrWhiteSpace(f.Note)) sb.Append($" — {Clip(f.Note, 300)}");
                    sb.Append($"\n  {file}\n");
                }
                sb.Append("Use get_capture with a ref to see one, or read the files directly.");
                return Task.FromResult(new JsonArray(McpServer.Text(sb.ToString())));
            });
    }
}
