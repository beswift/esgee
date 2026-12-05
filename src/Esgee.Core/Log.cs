using System.IO;

namespace Esgee;

/// <summary>Deliberately tiny. A tray app with no window needs a paper trail.</summary>
public static class Log
{
    // ESGEE_LOG points a test instance at its own file (same idea as
    // ESGEE_SETTINGS / ESGEE_INSTANCE): a side-by-side test run otherwise
    // mixes its lines into the real resident's log, and /health counts
    // captures and drags from that log.
    private static readonly string Path =
        Environment.GetEnvironmentVariable("ESGEE_LOG") is { Length: > 0 } overridden
            ? System.IO.Path.GetFullPath(overridden)
            : System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "esgee", "esgee.log");

    /// <summary>The file this process logs to (what --doctor and /health read).</summary>
    public static string FilePath => Path;

    private static readonly Lock Gate = new();

    static Log()
    {
        // Guarded for the same reason Write() is: logging must never take the
        // app down. Unguarded, a failure here (a hardened systemd unit —
        // DynamicUser, ProtectHome, ProtectSystem=strict — leaves the resolved
        // home unwritable) becomes a TypeInitializationException at the FIRST
        // Log call, killing esgee-node during startup. If the directory can't
        // exist, the process runs with logging disabled instead of not at all.
        try { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!); }
        catch { /* Write() swallows the per-line failures that follow */ }
    }

    // Control characters plus the Unicode line/paragraph separators - the
    // full set a log viewer might treat as "this line ended".
    private static bool IsLineBreaker(char c)
        => char.IsControl(c) || c == (char)0x2028 || c == (char)0x2029;

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg) => Write("ERR ", msg);

    private static void Write(string level, string msg)
    {
        try
        {
            // Client-supplied text (display names, search queries) rides
            // inside messages, and this file is what operators and agents
            // reconstruct history from - an embedded newline would forge
            // whole audit lines, so one event is always exactly one line
            // (and control characters can't play terminal tricks either).
            if (msg.Any(IsLineBreaker))
                msg = string.Concat(msg.Select(c => IsLineBreaker(c) ? ' ' : c));
            lock (Gate)
                File.AppendAllText(Path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {msg}{Environment.NewLine}");
        }
        catch { /* logging must never take the app down */ }
    }
}
