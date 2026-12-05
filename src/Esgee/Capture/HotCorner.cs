using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Esgee.Interop;
using Forms = System.Windows.Forms;

namespace Esgee.Capture;

/// <summary>
/// The capture trigger that works when the keyboard belongs to someone else
/// (docs/CAPTURE-ANYWHERE.md, option 1). Full-screen Remote Desktop forwards
/// every chord to the remote machine, but the cursor position never stops being
/// local: dwell in the bottom-right corner of the primary screen and a small
/// glass strip slides up — Region · Screen · Last · Timer · Record. It's
/// NoActivate, so clicking it never steals focus from the remote session.
/// </summary>
/// <remarks>
/// Detection is a cursor-position poll (~12 Hz on the dispatcher, two cheap
/// Win32 reads per tick) rather than a WH_MOUSE_LL hook: it can't stall input
/// and doesn't look like a hook to antivirus. Hover never acts — the dwell
/// filters a cursor merely passing through, and the strip needs a click.
///
/// Armed only when it's needed (Mode "remote", the default): a remote-desktop
/// or streaming client in front, or this session itself remote. Everywhere
/// else the bottom-right corner is the clock and Show Desktop, and the strip
/// just got in the way — alphalfa, Nov 2026: shown 13 times, used 0.
/// </remarks>
public sealed class HotCorner : IDisposable
{
    // Adaptive poll: 4 Hz while the cursor is nowhere near the corner (almost
    // always), ~16 Hz only when it's close, dwelling, or the strip is up.
    private static readonly TimeSpan SlowPoll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan FastPoll = TimeSpan.FromMilliseconds(60);
    private const int NearPx = 320;
    private static readonly TimeSpan HideAfter = TimeSpan.FromMilliseconds(450);
    private const int CornerSlop = 3; // px from the true corner that still count

    // Primary-screen bounds, cached: Screen.PrimaryScreen enumerates monitors
    // on every call, which dominated the idle cost when read per tick.
    private System.Drawing.Rectangle _screen = Forms.Screen.PrimaryScreen!.Bounds;

    private readonly DispatcherTimer _timer;
    private readonly Action<string> _run;
    private readonly Func<string, string?> _chordFor;
    private DateTime? _inCornerSince;
    private DateTime _lastInside;
    private Window? _strip;

    public TimeSpan Dwell { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <summary>"remote" (armed only for remote/streaming clients) or "always".</summary>
    public string Mode { get; set; } = "remote";

    /// <summary>Process names beyond <see cref="RemoteClients"/> that arm it.</summary>
    public string[] ExtraApps { get; set; } = [];

    /// <summary>Clients that own the keyboard while in front (process names,
    /// no .exe): Remote Desktop (classic + the Windows App / AVD client),
    /// Hyper-V, Moonlight, Parsec, and the common remote-control tools.</summary>
    public static readonly string[] RemoteClients =
    [
        "mstsc", "msrdc", "Windows365", "vmconnect",
        "Moonlight", "parsecd", "RustDesk", "AnyDesk", "TeamViewer",
        "vncviewer", "tvnviewer", "vmware-view", "wfica32", "CDViewer",
    ];

    // Foreground → arming verdict, cached per window handle so the process
    // lookup runs once per foreground change, and only while the cursor is
    // in the corner.
    private IntPtr _armHwnd;
    private string? _armReason;
    private bool _ignoredLogged;

    /// <param name="run">Runs an action by HotkeyManager name (region, screen, last, timer, record).</param>
    /// <param name="chordFor">The chord bound to an action, for tooltips.</param>
    public HotCorner(Action<string> run, Func<string, string?> chordFor)
    {
        _run = run;
        _chordFor = chordFor;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = SlowPoll };
        _timer.Tick += (_, _) => Tick();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
    }

    private void OnDisplayChanged(object? sender, EventArgs e) =>
        _timer.Dispatcher.BeginInvoke(() => _screen = Forms.Screen.PrimaryScreen!.Bounds);

    private void SetPace(TimeSpan interval)
    {
        if (_timer.Interval != interval) _timer.Interval = interval;
    }

    public bool Enabled
    {
        get => _timer.IsEnabled;
        set
        {
            _timer.IsEnabled = value;
            if (!value) HideStrip();
            Log.Info($"hot corner: {(value ? $"on (bottom-right, {Mode} mode)" : "off")}");
        }
    }

    private void Tick()
    {
        var pos = Forms.Cursor.Position; // physical pixels (the app is PerMonitorV2)
        var screen = _screen;
        var inCorner = pos.X >= screen.Right - CornerSlop && pos.X < screen.Right &&
                       pos.Y >= screen.Bottom - CornerSlop && pos.Y < screen.Bottom;
        var now = DateTime.UtcNow;

        if (_strip is { IsVisible: true })
        {
            SetPace(FastPoll);
            if (inCorner || OverStrip(pos)) _lastInside = now;
            else if (now - _lastInside > HideAfter) HideStrip();
            return;
        }

        if (!inCorner)
        {
            _inCornerSince = null;
            _ignoredLogged = false;
            var near = screen.Right - pos.X < NearPx && screen.Bottom - pos.Y < NearPx;
            SetPace(near ? FastPoll : SlowPoll);
            return;
        }
        SetPace(FastPoll);
        _inCornerSince ??= now;
        if (now - _inCornerSince >= Dwell)
        {
            _inCornerSince = null;
            if (ArmedBy() is not { } reason)
            {
                // One line per visit, so /health can show how often the
                // filter spared the user a strip they didn't want.
                if (!_ignoredLogged)
                {
                    var (_, pid) = WindowProbe.Foreground();
                    Log.Info($"hot corner: dwell ignored (not armed; foreground {WindowProbe.ProcessName(pid) ?? "none"})");
                    _ignoredLogged = true;
                }
                return;
            }
            _lastInside = now;
            ShowStrip(reason);
        }
    }

    /// <summary>Why the corner is armed right now ("always", "remote
    /// session", or the remote client in front), or null when it isn't.</summary>
    public string? ArmedBy()
    {
        if (Mode == "always") return "always";
        if (WindowProbe.RemoteSession) return "remote session";

        var (hwnd, pid) = WindowProbe.Foreground();
        if (hwnd == _armHwnd && hwnd != IntPtr.Zero) return _armReason;
        _armHwnd = hwnd;
        var name = WindowProbe.ProcessName(pid);
        _armReason = name is not null &&
                     (RemoteClients.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                      ExtraApps.Contains(name, StringComparer.OrdinalIgnoreCase))
            ? name : null;
        return _armReason;
    }

    private bool OverStrip(System.Drawing.Point pos)
    {
        if (_strip is null) return false;
        var hwnd = new WindowInteropHelper(_strip).Handle;
        return Win32.GetWindowRect(hwnd, out var r) &&
               pos.X >= r.Left - 8 && pos.X <= r.Right + 8 && pos.Y >= r.Top - 8 && pos.Y <= r.Bottom + 8;
    }

    private void ShowStrip(string armedBy)
    {
        _strip ??= BuildStrip();
        var wa = SystemParameters.WorkArea; // DIPs, same anchor as the shelf
        _strip.Left = wa.Right - _strip.Width - 18;
        _strip.Top = wa.Bottom - _strip.Height - 18;
        _strip.Opacity = 0;
        _strip.Show();
        // Re-raise within the topmost band: a full-screen RDP window is itself
        // topmost, and the most recently raised topmost window wins.
        _strip.Topmost = false;
        _strip.Topmost = true;
        _strip.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
        Log.Info($"hot corner: strip shown (armed: {armedBy})");
    }

    private void HideStrip()
    {
        if (_strip is not { IsVisible: true }) return;
        _strip.BeginAnimation(UIElement.OpacityProperty, null);
        _strip.Hide();
    }

    private Window BuildStrip()
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        void Add(string glyph, string label, string action)
        {
            var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            content.Children.Add(new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 17,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            content.Children.Add(new TextBlock
            {
                Text = label, FontSize = 10, Margin = new Thickness(0, 3, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)Application.Current.FindResource("InkMuted"),
            });

            var button = new Button
            {
                Style = (Style)Application.Current.FindResource("IconButton"),
                Width = 56, Height = 50, Content = content,
                ToolTip = _chordFor(action) is { } chord ? $"{label} ({chord})" : label,
            };
            button.Click += async (_, _) =>
            {
                HideStrip();
                await Task.Delay(120); // let the compositor drop the strip before any frame grab
                Log.Info($"hot corner: {action}");
                _run(action);
            };
            buttons.Children.Add(button);
        }

        Add("", "Region", "region");
        Add("", "Screen", "screen");
        Add("", "Last", "last");
        Add("", "Timer", "timer");
        Add("", "Record", "record");

        var body = new Border
        {
            Margin = new Thickness(10), // room for the shadow
            Padding = new Thickness(7),
            CornerRadius = new CornerRadius(12),
            Background = (Brush)Application.Current.FindResource("Surface"),
            BorderBrush = (Brush)Application.Current.FindResource("Hairline"),
            BorderThickness = new Thickness(1),
            Effect = (System.Windows.Media.Effects.Effect)Application.Current.FindResource("CardLift"),
            Child = buttons,
        };
        System.Windows.Documents.TextElement.SetForeground(body, (Brush)Application.Current.FindResource("Ink"));

        var window = new Window
        {
            Title = "esgee capture",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = null,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            Width = 5 * 56 + 2 * 7 + 2 + 20,
            Height = 50 + 2 * 7 + 2 + 20,
            Content = body,
        };
        window.SourceInitialized += (_, _) => Win32.MakeNoActivate(new WindowInteropHelper(window).Handle);
        return window;
    }

    public void Dispose()
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        _timer.Stop();
        _strip?.Close();
    }
}
