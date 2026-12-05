using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using Esgee.Interop;

namespace Esgee.Capture;

/// <summary>
/// One app window, captured with no overlay and nothing moved: PrintWindow
/// with PW_RENDERFULLCONTENT has DWM render the window's own surface, so it
/// works while the window sits behind others and never steals focus. The
/// capture source agents use (take_screenshot mode=window); the result goes
/// into the same pipeline as every other capture.
/// </summary>
/// <remarks>
/// Not Windows.Graphics.Capture: that draws a yellow "being captured" border
/// unless the app holds a capability an unpackaged app can't declare, and it
/// needs a D3D device for a single frame. A minimized window has no surface
/// to render, so it is refused rather than restored — restoring would move
/// the user's windows around.
/// </remarks>
internal static class WindowCapture
{
    private static readonly string[] ExcludedClasses =
        ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow"];

    public sealed record Candidate(IntPtr Hwnd, string Title, string Process, bool Minimized);

    public sealed record Result(CapturedImage? Image, string? Title, string? Process, string? Error);

    /// <summary>Titled top-level app windows, front-most first, minimized
    /// ones included (so a miss can say why), esgee's own excluded.</summary>
    public static List<Candidate> List()
    {
        var list = new List<Candidate>();
        var names = new Dictionary<uint, string>();
        var cls = new char[64];
        var text = new char[512];
        var self = (uint)Environment.ProcessId;

        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd)) return true;
            if (Win32.DwmGetWindowAttribute(hwnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
            var ex = (long)Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE);
            if ((ex & Win32.WS_EX_TOOLWINDOW) != 0) return true;
            var c = new string(cls, 0, Win32.GetClassName(hwnd, cls, cls.Length));
            if (ExcludedClasses.Contains(c)) return true;

            Win32.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == self) return true;
            var len = Win32.GetWindowText(hwnd, text, text.Length);
            if (len == 0) return true;

            if (!names.TryGetValue(pid, out var process))
            {
                try { using var p = Process.GetProcessById((int)pid); process = p.ProcessName; }
                catch { process = ""; }
                names[pid] = process;
            }
            list.Add(new Candidate(hwnd, new string(text, 0, len), process, Win32.IsIconic(hwnd)));
            return true;
        }, IntPtr.Zero);

        return list;
    }

    /// <summary>Best match for a title-or-app query: exact app name, exact
    /// title, app substring, title substring — in that order, each preferring
    /// a window that isn't minimized and then the front-most.</summary>
    public static Candidate? Match(List<Candidate> windows, string query)
    {
        var q = query.Trim();
        if (q.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) q = q[..^4];
        if (q.Length == 0) return null;

        int Rank(Candidate w) =>
            w.Process.Equals(q, StringComparison.OrdinalIgnoreCase) ? 0
            : w.Title.Equals(q, StringComparison.OrdinalIgnoreCase) ? 1
            : w.Process.Contains(q, StringComparison.OrdinalIgnoreCase) ? 2
            : w.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ? 3
            : int.MaxValue;

        return windows
            .Select((w, z) => (w, z, rank: Rank(w)))
            .Where(x => x.rank != int.MaxValue)
            .OrderBy(x => x.rank).ThenBy(x => x.w.Minimized).ThenBy(x => x.z)
            .Select(x => x.w)
            .FirstOrDefault();
    }

    /// <summary>Finds and captures the window. Off the UI thread: a hung
    /// target can stall PrintWindow, and that must never freeze the shelf.</summary>
    public static Result Capture(string query)
    {
        var windows = List();
        var target = Match(windows, query);
        if (target is null)
        {
            var open = string.Join("; ", windows.Where(w => !w.Minimized).Take(12)
                .Select(w => $"{Clip(w.Title, 60)} ({w.Process})"));
            return new Result(null, null, null, $"no window matches '{query}'. Open windows: {open}");
        }
        if (target.Minimized)
            return new Result(null, target.Title, target.Process,
                $"'{Clip(target.Title, 80)}' ({target.Process}) is minimized — ask the user to restore it, or capture the screen");

        if (!Win32.GetWindowRect(target.Hwnd, out var outer) || outer.Width < 8 || outer.Height < 8)
            return new Result(null, target.Title, target.Process, $"'{Clip(target.Title, 80)}' has no size to capture");

        // GetWindowRect includes the invisible resize borders; the extended
        // frame bounds are what the user sees. Render the whole thing, keep
        // the visible part.
        var frame = outer;
        if (Win32.DwmGetWindowAttribute(target.Hwnd, Win32.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32.RECT bounds,
                System.Runtime.InteropServices.Marshal.SizeOf<Win32.RECT>()) == 0 && bounds.Width > 0 && bounds.Height > 0)
            frame = bounds;

        // 32bppRgb, not Argb: GDI leaves the alpha byte zero, and an ARGB
        // bitmap would save as a fully transparent PNG.
        using var full = new Bitmap(outer.Width, outer.Height, PixelFormat.Format32bppRgb);
        bool painted;
        using (var g = Graphics.FromImage(full))
        {
            var hdc = g.GetHdc();
            try { painted = Win32.PrintWindow(target.Hwnd, hdc, Win32.PW_RENDERFULLCONTENT); }
            finally { g.ReleaseHdc(hdc); }
        }
        if (!painted)
            return new Result(null, target.Title, target.Process, $"'{Clip(target.Title, 80)}' refused to render (PrintWindow failed)");

        var crop = Rectangle.Intersect(
            new Rectangle(frame.Left - outer.Left, frame.Top - outer.Top, frame.Width, frame.Height),
            new Rectangle(0, 0, full.Width, full.Height));
        var image = full.Clone(crop, PixelFormat.Format32bppRgb);

        if (IsBlank(image))
        {
            image.Dispose();
            return new Result(null, target.Title, target.Process,
                $"'{Clip(target.Title, 80)}' ({target.Process}) rendered blank (protected or GPU-only content) — capture the screen instead");
        }

        Log.Info($"window capture: \"{Clip(target.Title, 100)}\" ({target.Process}) {image.Width}x{image.Height}");
        return new Result(CapturedImage.FromBitmap(image, DateTimeOffset.Now), target.Title, target.Process, null);
    }

    /// <summary>A window that came out as one flat color (black, usually) —
    /// DRM'd video, some GPU surfaces. A 16×16 sample grid is plenty to tell.</summary>
    private static bool IsBlank(Bitmap bmp)
    {
        var first = bmp.GetPixel(0, 0).ToArgb();
        for (var y = 0; y < 16; y++)
        for (var x = 0; x < 16; x++)
        {
            var px = bmp.GetPixel(x * (bmp.Width - 1) / 15, y * (bmp.Height - 1) / 15).ToArgb();
            if (px != first) return false;
        }
        return true;
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
