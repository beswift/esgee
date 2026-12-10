using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Esgee.Interop;

/// <summary>
/// What was in front of the user: the foreground window's title and process
/// name. Read at hotkey time — before the overlay takes focus — so a capture's
/// sidecar can say "Chrome · Portal — Settings". Two Win32 calls plus a process
/// name lookup: well under a millisecond, safe to do on the hotkey path.
/// </summary>
internal static partial class WindowContext
{
    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetWindowText(IntPtr hwnd, [Out] char[] text, int maxCount);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    public readonly record struct Snapshot(string? Title, string? Process, DateTime TakenUtc)
    {
        public bool IsEmpty => Title is null && Process is null;
        public bool FreshWithin(TimeSpan age) => !IsEmpty && DateTime.UtcNow - TakenUtc < age;
    }

    /// <summary>The "foreground …" part of a capture trigger log line:
    /// <c>Code "App.xaml.cs - esgee"</c>; "(esgee)" when esgee's own window
    /// (overlay, archive, shelf) was in front, which Foreground() reports as empty.</summary>
    public static string Describe(Snapshot s)
        => s.IsEmpty ? "(esgee or none)" : $"{s.Process ?? "?"} \"{WindowProbe.Clip(s.Title, 80)}\"";

    public static Snapshot Foreground()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return default;

            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == Environment.ProcessId) return default; // our own overlay/shelf/archive says nothing

            var buffer = new char[512];
            var len = GetWindowText(hwnd, buffer, buffer.Length);
            var title = len > 0 ? new string(buffer, 0, len) : null;

            string? process = null;
            try
            {
                using var p = Process.GetProcessById((int)pid);
                process = p.ProcessName;
            }
            catch { /* exited or protected */ }

            return new Snapshot(title, process, DateTime.UtcNow);
        }
        catch
        {
            return default;
        }
    }
}
