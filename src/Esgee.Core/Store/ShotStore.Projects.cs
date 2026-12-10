using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Esgee.Store;

/// <summary>A project: a name and a folder. Captures filed into it are linked
/// under <see cref="CapturesDir"/> with a markdown sidecar each, and announced
/// in <see cref="InboxPath"/> (docs/PROJECTS.md).</summary>
public sealed record Project(long Id, string Name, string Folder)
{
    public string EsgeeDir => System.IO.Path.Combine(Folder, ".esgee");
    public string CapturesDir => System.IO.Path.Combine(EsgeeDir, "captures");
    public string InboxPath => System.IO.Path.Combine(EsgeeDir, "inbox.jsonl");
}

/// <summary>One capture as filed into a project: its per-project sequence
/// number (what "new since last read" counts) and the optional note.</summary>
public sealed record FiledShot(Shot Shot, long Seq, string? Note, DateTimeOffset FiledAt, string? File = null);

public sealed partial class ShotStore
{
    private void MigrateProjects()
    {
        // All additive tables: older app versions never read them.
        TryExec("""
            CREATE TABLE IF NOT EXISTS projects (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                name        TEXT NOT NULL UNIQUE COLLATE NOCASE,
                folder      TEXT NOT NULL,
                created_at  TEXT NOT NULL,
                archived_at TEXT
            )
            """);
        TryExec("""
            CREATE TABLE IF NOT EXISTS project_shots (
                project_id INTEGER NOT NULL,
                shot_id    INTEGER NOT NULL,
                seq        INTEGER NOT NULL,
                note       TEXT,
                file       TEXT,
                filed_at   TEXT NOT NULL,
                PRIMARY KEY (project_id, shot_id)
            )
            """);
        TryExec("ALTER TABLE project_shots ADD COLUMN file TEXT"); // pre-release dev databases
        TryExec("""
            CREATE TABLE IF NOT EXISTS project_reads (
                project_id INTEGER NOT NULL,
                consumer   TEXT NOT NULL,
                last_seq   INTEGER NOT NULL,
                PRIMARY KEY (project_id, consumer)
            )
            """);
        // What was in front of the user at capture time. Feeds sidecars, the
        // app/window search filters and, later, auto-routing. Travels only
        // within your own machines (peer listings, project pushes) — never
        // to shares.
        TryExec("""
            CREATE TABLE IF NOT EXISTS shot_context (
                shot_id      INTEGER PRIMARY KEY,
                window_title TEXT,
                process_name TEXT
            )
            """);
        // What started the capture ("hotkey Ctrl+Shift+S", "tray", "clipboard
        // (SnippingTool)", …) — the question every "random capture" report
        // asks first. Local only, like the rest of the row.
        TryExec("ALTER TABLE shot_context ADD COLUMN trigger TEXT");
    }

    public List<Project> Projects()
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT id, name, folder FROM projects WHERE archived_at IS NULL ORDER BY name COLLATE NOCASE";
            return ReadProjects(cmd);
        }
    }

    public Project? ProjectByName(string name)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT id, name, folder FROM projects WHERE name = $n AND archived_at IS NULL";
            cmd.Parameters.AddWithValue("$n", name);
            return ReadProjects(cmd).FirstOrDefault();
        }
    }

    /// <summary>Creates the project, or re-points an existing one with the same
    /// name (case-insensitive) at <paramref name="folder"/>.</summary>
    public Project SaveProject(string name, string folder)
    {
        lock (_gate)
        {
            using (var upsert = _db.CreateCommand())
            {
                upsert.CommandText = """
                    INSERT INTO projects (name, folder, created_at) VALUES ($n, $f, $t)
                    ON CONFLICT(name) DO UPDATE SET folder = excluded.folder, archived_at = NULL;
                    """;
                upsert.Parameters.AddWithValue("$n", name.Trim());
                upsert.Parameters.AddWithValue("$f", System.IO.Path.GetFullPath(folder));
                upsert.Parameters.AddWithValue("$t", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
                upsert.ExecuteNonQuery();
            }

            using var select = _db.CreateCommand();
            select.CommandText = "SELECT id, name, folder FROM projects WHERE name = $n";
            select.Parameters.AddWithValue("$n", name.Trim());
            return ReadProjects(select).Single();
        }
    }

    public void ArchiveProject(long projectId)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "UPDATE projects SET archived_at = $t WHERE id = $id";
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$id", projectId);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>The project whose folder contains <paramref name="path"/> —
    /// the deepest one when folders nest. How a Claude Code hook running in a
    /// repo finds "its" project from the hook's cwd.</summary>
    public Project? ProjectForPath(string path)
    {
        var full = System.IO.Path.GetFullPath(path).TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
        return Projects()
            .Where(p => full.StartsWith(p.Folder.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            .MaxBy(p => p.Folder.Length);
    }

    /// <summary>
    /// Files a shot into a project (or completes a row a note created first).
    /// Idempotent: the sequence number is assigned once. <paramref name="note"/>
    /// null keeps any existing note; <paramref name="file"/> records the link
    /// actually written. Returns whether the shot was already filed.
    /// </summary>
    public (long Seq, bool Existed) FileShot(long projectId, long shotId, string? note, string? file = null)
    {
        lock (_gate)
        {
            var existed = SeqOf(projectId, shotId) is not null;
            using (var insert = _db.CreateCommand())
            {
                insert.CommandText = """
                    INSERT INTO project_shots (project_id, shot_id, seq, note, file, filed_at)
                    VALUES ($p, $s, (SELECT COALESCE(MAX(seq), 0) + 1 FROM project_shots WHERE project_id = $p), $note, $file, $t)
                    ON CONFLICT(project_id, shot_id) DO UPDATE SET
                        note = COALESCE(excluded.note, note),
                        file = COALESCE(excluded.file, file);
                    """;
                insert.Parameters.AddWithValue("$p", projectId);
                insert.Parameters.AddWithValue("$s", shotId);
                insert.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
                insert.Parameters.AddWithValue("$file", (object?)file ?? DBNull.Value);
                insert.Parameters.AddWithValue("$t", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
                insert.ExecuteNonQuery();
            }
            return (SeqOf(projectId, shotId)!.Value, existed);
        }
    }

    /// <summary>Sets (or clears, with null/blank) a capture's note — creating the
    /// project row when the note arrives before filing has finished, so the
    /// note is never lost to that race.</summary>
    public void SetNote(long projectId, long shotId, string? note)
    {
        var value = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        lock (_gate)
        {
            if (SeqOf(projectId, shotId) is null)
            {
                FileShot(projectId, shotId, value); // reentrant: Lock allows the same thread
                return;
            }
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "UPDATE project_shots SET note = $note WHERE project_id = $p AND shot_id = $s";
            cmd.Parameters.AddWithValue("$p", projectId);
            cmd.Parameters.AddWithValue("$s", shotId);
            cmd.Parameters.AddWithValue("$note", (object?)value ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Caller holds the gate.</summary>
    private long? SeqOf(long projectId, long shotId)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT seq FROM project_shots WHERE project_id = $p AND shot_id = $s";
        cmd.Parameters.AddWithValue("$p", projectId);
        cmd.Parameters.AddWithValue("$s", shotId);
        return cmd.ExecuteScalar() is long seq ? seq : null;
    }

    public FiledShot? GetFiled(long projectId, long shotId) =>
        QueryFiled("ps.project_id = $p AND ps.shot_id = $s", "ps.seq", 1,
            ("$p", projectId), ("$s", shotId)).FirstOrDefault();

    /// <summary>The newest <paramref name="limit"/> captures filed after
    /// <paramref name="afterSeq"/>, returned oldest first — so a consumer far
    /// behind sees the latest, not a stale backlog page.</summary>
    public List<FiledShot> ProjectShotsNewest(long projectId, long afterSeq, int limit)
    {
        var list = QueryFiled("ps.project_id = $p AND ps.seq > $after", "ps.seq DESC", limit,
            ("$p", projectId), ("$after", afterSeq));
        list.Reverse();
        return list;
    }

    /// <summary>Most recent filed captures (newest first) — for "what's in this project".</summary>
    public List<FiledShot> RecentProjectShots(long projectId, int limit)
    {
        var list = ProjectShotsNewest(projectId, 0, limit);
        list.Reverse();
        return list;
    }

    private List<FiledShot> QueryFiled(string where, string orderBy, int limit, params (string Name, long Value)[] args)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"""
                SELECT s.id, s.path, s.taken_at, s.width, s.height, s.sha256, s.kind, s.duration_ms, s.origin,
                       ps.seq, ps.note, ps.filed_at, ps.file
                FROM project_shots ps JOIN shots s ON s.id = ps.shot_id
                WHERE {where}
                ORDER BY {orderBy} LIMIT $n;
                """;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
            cmd.Parameters.AddWithValue("$n", limit);
            using var r = cmd.ExecuteReader();
            var list = new List<FiledShot>();
            while (r.Read())
            {
                var shot = new Shot(r.GetInt64(0), r.GetString(1),
                    DateTimeOffset.Parse(r.GetString(2), CultureInfo.InvariantCulture),
                    r.GetInt32(3), r.GetInt32(4), r.GetString(5), r.GetString(6), r.GetInt64(7), r.GetString(8));
                list.Add(new FiledShot(shot, r.GetInt64(9), r.IsDBNull(10) ? null : r.GetString(10),
                    DateTimeOffset.Parse(r.GetString(11), CultureInfo.InvariantCulture),
                    r.IsDBNull(12) ? null : r.GetString(12)));
            }
            return list;
        }
    }

    public long LastRead(long projectId, string consumer)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT last_seq FROM project_reads WHERE project_id = $p AND consumer = $c";
            cmd.Parameters.AddWithValue("$p", projectId);
            cmd.Parameters.AddWithValue("$c", consumer);
            return cmd.ExecuteScalar() is long seq ? seq : -1; // -1 = never read
        }
    }

    public void MarkRead(long projectId, string consumer, long seq)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO project_reads (project_id, consumer, last_seq) VALUES ($p, $c, $s)
                ON CONFLICT(project_id, consumer) DO UPDATE SET last_seq = MAX(last_seq, excluded.last_seq);
                """;
            cmd.Parameters.AddWithValue("$p", projectId);
            cmd.Parameters.AddWithValue("$c", consumer);
            cmd.Parameters.AddWithValue("$s", seq);
            cmd.ExecuteNonQuery();
        }
    }

    public long MaxSeq(long projectId)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM project_shots WHERE project_id = $p";
            cmd.Parameters.AddWithValue("$p", projectId);
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public void SetContext(long shotId, string? windowTitle, string? processName, string? trigger = null)
    {
        if (windowTitle is null && processName is null && trigger is null) return;
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO shot_context (shot_id, window_title, process_name, trigger) VALUES ($s, $w, $p, $t)
                ON CONFLICT(shot_id) DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("$s", shotId);
            cmd.Parameters.AddWithValue("$w", (object?)windowTitle ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$p", (object?)processName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$t", (object?)trigger ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public string? GetTrigger(long shotId)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT trigger FROM shot_context WHERE shot_id = $s";
            cmd.Parameters.AddWithValue("$s", shotId);
            return cmd.ExecuteScalar() as string;
        }
    }

    /// <summary>This machine's own captures saved since
    /// <paramref name="since"/>, counted by what triggered them; rows from
    /// before triggers were recorded read "untracked". Copies that arrived
    /// from other machines are left out — they were counted where they were
    /// taken, and a backlog sync would otherwise interleave old timestamps
    /// with new ids. taken_at is round-trip text with an offset, so the window
    /// is applied in C# rather than by string comparison in SQL.</summary>
    public Dictionary<string, int> TriggerCounts(DateTimeOffset since)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            // Newest first by id, stopping once well past the window — the
            // query never walks a large archive's whole history.
            cmd.CommandText = """
                SELECT s.taken_at, c.trigger
                FROM shots s LEFT JOIN shot_context c ON c.shot_id = s.id
                WHERE s.origin = ''
                ORDER BY s.id DESC
                LIMIT 50000
                """;
            using var r = cmd.ExecuteReader();
            var older = 0;
            while (r.Read())
            {
                if (!DateTimeOffset.TryParse(r.GetString(0), out var at)) continue;
                if (at < since)
                {
                    // A clock correction can reorder a few rows; only a run
                    // of old ones means the window is behind us.
                    if (++older > 50) break;
                    continue;
                }
                older = 0;
                var key = r.IsDBNull(1) ? "untracked" : r.GetString(1);
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }
        return counts;
    }

    public (string? WindowTitle, string? ProcessName) GetContext(long shotId)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT window_title, process_name FROM shot_context WHERE shot_id = $s";
            cmd.Parameters.AddWithValue("$s", shotId);
            using var r = cmd.ExecuteReader();
            return r.Read()
                ? (r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1))
                : (null, null);
        }
    }

    private static List<Project> ReadProjects(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        var list = new List<Project>();
        while (r.Read()) list.Add(new Project(r.GetInt64(0), r.GetString(1), r.GetString(2)));
        return list;
    }
}
