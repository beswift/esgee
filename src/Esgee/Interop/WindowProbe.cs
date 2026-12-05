using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Esgee.Interop;

/// <summary>
/// "Who is that window?" for the diagnostic log lines: the window under the
/// cursor when a drag ends (and whether it runs elevated — UIPI silently
/// refuses drops from a normal process onto an elevated one), the app that
/// put an image on the clipboard, and the foreground app for the hot corner.
/// Every call is a handful of cheap Win32 reads and never throws.
/// </summary>
internal static partial class WindowProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT point);

    [LibraryImport("user32.dll")]
    private static partial IntPtr WindowFromPoint(POINT point);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetWindowText(IntPtr hwnd, [Out] char[] text, int maxCount);

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetClassName(IntPtr hwnd, [Out] char[] name, int maxCount);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetClipboardOwner();

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returned);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    private const uint GA_ROOT = 2;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenElevation = 20;
    private const int SM_REMOTESESSION = 0x1000;
    private const int ERROR_ACCESS_DENIED = 5;

    /// <summary>esgee's own elevation. A drag between integrity levels fails in
    /// either direction, so a drag line names a mismatch either way.</summary>
    public static bool SelfElevated { get; } = Elevation((uint)Environment.ProcessId) == "elevated";

    /// <summary>This Windows session is itself a Remote Desktop session.</summary>
    public static bool RemoteSession => GetSystemMetrics(SM_REMOTESESSION) != 0;

    public readonly record struct Target(IntPtr Hwnd, uint Pid, string? Process, string? Title, string? Class, string Elevation, int X, int Y);

    /// <summary>The top-level window under the cursor right now.</summary>
    public static Target UnderCursor()
    {
        try
        {
            if (!GetCursorPos(out var p)) return new Target(IntPtr.Zero, 0, null, null, null, "unknown", 0, 0);
            var hwnd = WindowFromPoint(p);
            var root = hwnd == IntPtr.Zero ? IntPtr.Zero : GetAncestor(hwnd, GA_ROOT);
            if (root == IntPtr.Zero) root = hwnd;
            return Describe(root, p.X, p.Y);
        }
        catch
        {
            return new Target(IntPtr.Zero, 0, null, null, null, "unknown", 0, 0);
        }
    }

    /// <summary>The process that last took clipboard ownership — for a
    /// clipboard capture, the app that put the image there.</summary>
    public static string? ClipboardOwnerProcess()
    {
        try
        {
            var owner = GetClipboardOwner();
            if (owner == IntPtr.Zero) return null;
            GetWindowThreadProcessId(owner, out var pid);
            return ProcessName(pid);
        }
        catch { return null; }
    }

    /// <summary>Foreground window's process id (0 if none).</summary>
    public static (IntPtr Hwnd, uint Pid) Foreground()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return (IntPtr.Zero, 0);
        GetWindowThreadProcessId(hwnd, out var pid);
        return (hwnd, pid);
    }

    public static string? ProcessOfWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        GetWindowThreadProcessId(hwnd, out var pid);
        return ProcessName(pid);
    }

    public static string? ProcessName(uint pid)
    {
        if (pid == 0) return null;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch { return null; }
    }

    /// <summary>"elevated", "not elevated", "elevated?" (token unreadable from
    /// here — itself the signature of a higher integrity level), or "unknown".</summary>
    public static string Elevation(uint pid)
    {
        if (pid == 0) return "unknown";
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero)
            return Marshal.GetLastPInvokeError() == ERROR_ACCESS_DENIED ? "elevated?" : "unknown";
        try
        {
            if (!OpenProcessToken(process, TOKEN_QUERY, out var token))
                return Marshal.GetLastPInvokeError() == ERROR_ACCESS_DENIED ? "elevated?" : "unknown";
            try
            {
                return GetTokenInformation(token, TokenElevation, out var elevated, sizeof(int), out _)
                    ? elevated != 0 ? "elevated" : "not elevated"
                    : "unknown";
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    private static Target Describe(IntPtr hwnd, int x, int y)
    {
        if (hwnd == IntPtr.Zero) return new Target(IntPtr.Zero, 0, null, null, null, "unknown", x, y);
        GetWindowThreadProcessId(hwnd, out var pid);

        var buffer = new char[256];
        var len = GetWindowText(hwnd, buffer, buffer.Length);
        var title = len > 0 ? new string(buffer, 0, len) : null;
        len = GetClassName(hwnd, buffer, buffer.Length);
        var cls = len > 0 ? new string(buffer, 0, len) : null;

        var elevation = pid == (uint)Environment.ProcessId ? (SelfElevated ? "elevated" : "not elevated") : Elevation(pid);
        return new Target(hwnd, pid, ProcessName(pid), title, cls, elevation, x, y);
    }

    /// <summary>The drop-target fragment of a drag log line:
    /// <c>explorer "Downloads" (CabinetWClass) at 812,455</c>, plus an
    /// integrity-level note when source and target differ.</summary>
    public static string Format(Target t)
    {
        if (t.Hwnd == IntPtr.Zero) return $"nothing at {t.X},{t.Y}";
        var text = $"{t.Process ?? $"pid {t.Pid}"} \"{Clip(t.Title, 60)}\" ({t.Class ?? "?"}) at {t.X},{t.Y}";
        if (!SelfElevated && t.Elevation is "elevated" or "elevated?")
            text += t.Elevation == "elevated" ? " [target elevated]" : " [target elevated? token unreadable]";
        else if (SelfElevated && t.Elevation == "not elevated")
            text += " [esgee elevated, target not]";
        return text;
    }

    /// <summary>Source and target at different integrity levels — OLE
    /// drag-and-drop between them fails in either direction.</summary>
    public static bool IntegrityMismatch(Target t)
        => SelfElevated ? t.Elevation == "not elevated" : t.Elevation is "elevated" or "elevated?";

    public static string Clip(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace('"', '\'');
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
