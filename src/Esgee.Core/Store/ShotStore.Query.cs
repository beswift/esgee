using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Esgee.Store;

/// <summary>
/// A filtered archive query: any mix of screen text, the app and window that
/// were in front at capture time, and a time range. Every field is optional;
/// an empty query is just "newest first". The same shape is what the peer
/// /search route accepts, so a filter means the same thing on every machine.
/// </summary>
public sealed record ShotQuery
{
    /// <summary>Words that were on screen (OCR full text; quoted per FtsQuery).</summary>
    public string? Text { get; init; }

    /// <summary>Process-name substring, case-insensitive ("chrome", "Code").
    /// A trailing ".exe" is ignored — process names are stored without it.</summary>
    public string? App { get; init; }

    /// <summary>Window-title substring, case-insensitive.</summary>
    public string? Window { get; init; }

    public DateTimeOffset? Since { get; init; }
    public DateTimeOffset? Until { get; init; }

    /// <summary>Only rows newer than this id (the wait-for-capture cursor).</summary>
    public long? AfterId { get; init; }

    /// <summary>Leave out files agents handed to the user (origin "agent…").</summary>
    public bool ExcludeAgent { get; init; }

    public bool HasContextFilter => !string.IsNullOrWhiteSpace(App) || !string.IsNullOrWhiteSpace(Window);

    public bool IsEmpty => string.IsNullOrWhiteSpace(Text) && !HasContextFilter &&
                           Since is null && Until is null && AfterId is null;

    public string? NormalizedApp
    {
        get
        {
            var app = App?.Trim();
            if (string.IsNullOrEmpty(app)) return null;
            return app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? app[..^4] : app;
        }
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(Text)) parts.Add($"\"{Text}\"");
        if (NormalizedApp is { } a) parts.Add($"app={a}");
        if (!string.IsNullOrWhiteSpace(Window)) parts.Add($"window={Window}");
        if (Since is { } s) parts.Add($"since={s:o}");
        if (Until is { } u) parts.Add($"until={u:o}");
        if (AfterId is { } id) parts.Add($"after={id}");
        return parts.Count == 0 ? "(all)" : string.Join(' ', parts);
    }
}

/// <summary>Who handed a file to the user. Agent hand-offs (show_on_shelf)
/// are stored with origin "agent@MACHINE" — the machine the agent ran on — so
/// the archive can tell them apart from captures the user took.</summary>
public static class ShotOrigin
{
    public const string AgentPrefix = "agent";

    public static string Agent(string machine) => $"{AgentPrefix}@{machine}";

    public static bool IsAgent(string? origin) =>
        origin is not null && (origin == AgentPrefix ||
                               origin.StartsWith(AgentPrefix + "@", StringComparison.Ordinal));
}

/// <summary>Reads the times agents and people write: ISO 8601, "today",
/// "yesterday", or a duration back from now ("30m", "2h", "3 days ago").</summary>
public static partial class When
{
    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*(s|secs?|seconds?|m|mins?|minutes?|h|hrs?|hours?|d|days?|w|wks?|weeks?)(\s+ago)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Relative();

    public static DateTimeOffset? Parse(string? text, DateTimeOffset now)
    {
        var t = text?.Trim();
        if (string.IsNullOrEmpty(t)) return null;

        var local = now.ToLocalTime();
        var midnight = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, local.Offset);
        switch (t.ToLowerInvariant())
        {
            case "now": return now;
            case "today": return midnight;
            case "yesterday": return midnight.AddDays(-1);
        }

        if (Relative().Match(t) is { Success: true } m)
        {
            var amount = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var span = char.ToLowerInvariant(m.Groups[2].Value[0]) switch
            {
                's' => TimeSpan.FromSeconds(amount),
                'm' => TimeSpan.FromMinutes(amount),
                'h' => TimeSpan.FromHours(amount),
                'd' => TimeSpan.FromDays(amount),
                _ => TimeSpan.FromDays(7 * amount),
            };
            return now - span;
        }

        if (DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var abs))
            return abs;

        throw new ArgumentException(
            $"couldn't read the time '{t}' — use ISO 8601 (2026-12-05T14:00), today, yesterday, or a duration like 30m, 2h, 3d");
    }
}

public sealed partial class ShotStore
{
    // taken_at is stored as round-trip text WITH the capturing machine's
    // offset, so plain string order is local-clock order. Range filters do a
    // coarse string bound (wide enough for any UTC offset, so the taken_at
    // index still prunes) and then the exact instant check via julianday(),
    // which honors the offset.
    private static readonly TimeSpan OffsetSlack = TimeSpan.FromHours(14) + TimeSpan.FromMinutes(1);

    /// <summary>Newest first (FTS rank first when there is screen text).</summary>
    public List<Shot> Query(ShotQuery q, int limit)
    {
        var sql = new StringBuilder(
            "SELECT s.id, s.path, s.taken_at, s.width, s.height, s.sha256, s.kind, s.duration_ms, s.origin FROM shots s ");
        var where = new List<string>();
        var text = string.IsNullOrWhiteSpace(q.Text) ? null : FtsQuery(q.Text);
        var app = q.NormalizedApp;
        var window = string.IsNullOrWhiteSpace(q.Window) ? null : q.Window.Trim();

        if (text is not null)
        {
            sql.Append("JOIN shots_fts f ON f.rowid = s.id ");
            where.Add("shots_fts MATCH $q");
        }
        if (app is not null || window is not null)
            sql.Append("JOIN shot_context c ON c.shot_id = s.id ");
        if (app is not null) where.Add(@"c.process_name LIKE $app ESCAPE '\'");
        if (window is not null) where.Add(@"c.window_title LIKE $win ESCAPE '\'");
        if (q.Since is not null)
        {
            where.Add("s.taken_at >= $sinceLoose");
            where.Add("julianday(s.taken_at) >= julianday($since)");
        }
        if (q.Until is not null)
        {
            where.Add("s.taken_at <= $untilLoose");
            where.Add("julianday(s.taken_at) <= julianday($until)");
        }
        if (q.AfterId is not null) where.Add("s.id > $after");
        if (q.ExcludeAgent) where.Add("s.origin <> 'agent' AND s.origin NOT LIKE 'agent@%'");

        if (where.Count > 0) sql.Append("WHERE ").Append(string.Join(" AND ", where)).Append(' ');
        sql.Append(text is not null ? "ORDER BY f.rank " : "ORDER BY s.id DESC ");
        sql.Append("LIMIT $n;");

        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql.ToString();
            if (text is not null) cmd.Parameters.AddWithValue("$q", text);
            if (app is not null) cmd.Parameters.AddWithValue("$app", Like(app));
            if (window is not null) cmd.Parameters.AddWithValue("$win", Like(window));
            if (q.Since is { } since)
            {
                cmd.Parameters.AddWithValue("$since", since.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$sinceLoose", (since.UtcDateTime - OffsetSlack).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
            }
            if (q.Until is { } until)
            {
                cmd.Parameters.AddWithValue("$until", until.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$untilLoose", (until.UtcDateTime + OffsetSlack).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
            }
            if (q.AfterId is { } after) cmd.Parameters.AddWithValue("$after", after);
            cmd.Parameters.AddWithValue("$n", limit);
            return ReadShots(cmd);
        }
    }

    /// <summary>Rows newer than <paramref name="afterId"/>, oldest first — the
    /// order a waiter wants ("the NEXT capture").</summary>
    public List<Shot> After(long afterId, int limit)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT id, path, taken_at, width, height, sha256, kind, duration_ms, origin
                FROM shots WHERE id > $id ORDER BY id LIMIT $n;
                """;
            cmd.Parameters.AddWithValue("$id", afterId);
            cmd.Parameters.AddWithValue("$n", limit);
            return ReadShots(cmd);
        }
    }

    /// <summary>The newest row id (0 for an empty archive) — a cursor that
    /// costs one b-tree seek, cheap enough to poll.</summary>
    public long MaxId()
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(MAX(id), 0) FROM shots;";
            return (long)(cmd.ExecuteScalar() ?? 0L);
        }
    }

    /// <summary>Window context for many shots in one query (listings).</summary>
    public Dictionary<long, (string? WindowTitle, string? ProcessName)> GetContexts(IReadOnlyCollection<long> shotIds)
    {
        var result = new Dictionary<long, (string?, string?)>();
        if (shotIds.Count == 0) return result;
        lock (_gate)
        {
            // Chunked: SQLite caps bound parameters per statement.
            foreach (var chunk in shotIds.Chunk(500))
            {
                using var cmd = _db.CreateCommand();
                var names = new List<string>();
                for (var i = 0; i < chunk.Length; i++)
                {
                    names.Add($"$i{i}");
                    cmd.Parameters.AddWithValue($"$i{i}", chunk[i]);
                }
                cmd.CommandText = $"SELECT shot_id, window_title, process_name FROM shot_context WHERE shot_id IN ({string.Join(',', names)})";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    result[r.GetInt64(0)] = (r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2));
            }
        }
        return result;
    }

    private static string Like(string value)
        => "%" + value.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%";
}
