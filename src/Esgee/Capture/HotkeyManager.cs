using System.Windows.Interop;
using System.Windows.Threading;
using Esgee.Interop;

namespace Esgee.Capture;

/// <summary>
/// One global hotkey, registered with a fallback chain. Owning our own hotkey is
/// the point: Win+Shift+S dies whenever the Snipping Tool background process
/// wedges (which it did, on this machine, within a week).
/// </summary>
/// <remarks>
/// A chord another app already holds is not given up on: startup order decides
/// who wins a contested chord, so a primary chord lost at one logon is retried
/// in the background and taken back the moment it frees. Callers learn about
/// both directions through <see cref="Changed"/> — a silently dead hotkey reads
/// to the user as "esgee isn't running" (alphalfa, Oct 2026: Win+Shift+C lost
/// at boot for days, only a log line said so).
/// </remarks>
public sealed class HotkeyManager : IDisposable
{
    private const int BaseId = 0xE5E0;

    /// <summary>How often unregistered chords are retried. RegisterHotKey is
    /// cheap; the timer only runs while something is missing.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);

    private sealed class Binding(string chord, string action, bool backup, uint mods, uint vk, int id)
    {
        public string Chord { get; } = chord;
        public string Action { get; } = action;
        public bool Backup { get; } = backup;
        public uint Mods { get; } = mods;
        public uint Vk { get; } = vk;
        public int Id { get; } = id;
        public bool Registered { get; set; }
    }

    private readonly HwndSource _sink;
    private readonly List<Binding> _bindings = [];
    private readonly DispatcherTimer _retry;

    /// <summary>Fires with the action name and the chord that was pressed —
    /// "which chord fired" is the first question about an unexpected capture.</summary>
    public event Action<string, string>? Pressed;

    /// <summary>Fires when a chord that was unavailable gets registered.</summary>
    public event Action? Changed;

    /// <summary>
    /// Registers every parseable chord; duplicates keep the first binding.
    /// Backup chords are extra routes to an action (Ctrl+Shift+S, PrintScreen):
    /// they are retried like the rest but never reported as missing.
    /// Registration success is NOT proof a chord fires: PrintScreen registers
    /// fine while the shell still swallows it until the next sign-out
    /// (PrintScreenKeyForSnippingEnabled is read at logon) — which is why the
    /// same action can be bound to more than one chord.
    /// </summary>
    public HotkeyManager(IEnumerable<(string Chord, string Action, bool Backup)> bindings)
    {
        _sink = new HwndSource(new HwndSourceParameters("esgee.hotkey")
        {
            ParentWindow = (IntPtr)(-3), // HWND_MESSAGE
            Width = 0,
            Height = 0,
        });
        _sink.AddHook(WndProc);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (chord, action, backup) in bindings)
        {
            if (string.IsNullOrWhiteSpace(chord) || !seen.Add(chord)) continue;
            if (!TryParse(chord, out var mods, out var vk))
            {
                Log.Warn($"hotkey '{chord}' does not parse; skipping");
                continue;
            }

            var binding = new Binding(chord, action, backup, mods, vk, BaseId + _bindings.Count);
            _bindings.Add(binding);
            if (TryRegister(binding))
                Log.Info($"hotkey registered: {chord} -> {action}");
            else
                Log.Warn($"hotkey {chord} unavailable (likely claimed by another app); retrying every {RetryInterval.TotalSeconds:0}s");
        }

        if (!_bindings.Any(b => b.Registered))
            Log.Error("no capture hotkey could be registered; capture only reachable from tray");

        // RegisterHotKey must run on the thread that owns the sink window, so
        // the retry is a dispatcher timer, not a thread-pool one.
        _retry = new DispatcherTimer(DispatcherPriority.Background) { Interval = RetryInterval };
        _retry.Tick += (_, _) => RetryNow();
        UpdateRetryTimer();
    }

    /// <summary>Registered chords, in declaration order.</summary>
    public IReadOnlyList<(string Action, string Chord)> Bound =>
        [.. _bindings.Where(b => b.Registered).Select(b => (b.Action, b.Chord))];

    /// <summary>Every parsed chord with its registration state, backups
    /// included — what /health reports per machine.</summary>
    public IReadOnlyList<Diagnostics.HotkeyStatus> Statuses =>
        [.. _bindings.Select(b => new Diagnostics.HotkeyStatus(b.Chord, b.Action, b.Backup, b.Registered))];

    /// <summary>Non-backup chords another app currently holds.</summary>
    public IReadOnlyList<(string Action, string Chord)> Unavailable =>
        [.. _bindings.Where(b => !b.Registered && !b.Backup).Select(b => (b.Action, b.Chord))];

    /// <summary>The chord to show for an action: the first registered one in
    /// declaration order, so a recovered primary displaces its backup.</summary>
    public string? ChordFor(string action) =>
        _bindings.FirstOrDefault(b => b.Registered && b.Action == action)?.Chord;

    /// <summary>Tries every unregistered chord once. Returns true if any came
    /// back (and raises <see cref="Changed"/>).</summary>
    public bool RetryNow()
    {
        var recovered = false;
        foreach (var binding in _bindings.Where(b => !b.Registered))
        {
            if (!TryRegister(binding)) continue;
            Log.Info($"hotkey recovered: {binding.Chord} -> {binding.Action}");
            recovered = true;
        }

        UpdateRetryTimer();
        if (recovered) Changed?.Invoke();
        return recovered;
    }

    private bool TryRegister(Binding binding)
    {
        binding.Registered = Win32.RegisterHotKey(_sink.Handle, binding.Id, binding.Mods | Win32.MOD_NOREPEAT, binding.Vk);
        return binding.Registered;
    }

    private void UpdateRetryTimer() => _retry.IsEnabled = _bindings.Any(b => !b.Registered);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == Win32.WM_HOTKEY &&
            _bindings.FirstOrDefault(b => b.Id == (int)w && b.Registered) is { } binding)
        {
            handled = true;
            Log.Info($"hotkey pressed: {binding.Chord} -> {binding.Action}");
            Pressed?.Invoke(binding.Action, binding.Chord);
        }
        return IntPtr.Zero;
    }

    /// <summary>Parses "Ctrl+Shift+S" / "PrintScreen" / "Win+F9" style chords.</summary>
    private static bool TryParse(string chord, out uint mods, out uint vk)
    {
        mods = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(chord)) return false;

        var parts = chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= Win32.MOD_CONTROL; break;
                case "shift": mods |= Win32.MOD_SHIFT; break;
                case "alt": mods |= Win32.MOD_ALT; break;
                case "win": mods |= Win32.MOD_WIN; break;
                default: return false;
            }
        }

        var key = parts[^1].ToLowerInvariant();
        vk = key switch
        {
            "printscreen" or "prtscn" => 0x2C,
            "pause" => 0x13,
            "insert" => 0x2D,
            _ when key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]) => char.ToUpperInvariant(key[0]),
            _ when key.StartsWith('f') && int.TryParse(key.AsSpan(1), out var f) && f is >= 1 and <= 24
                => (uint)(0x70 + f - 1),
            _ => 0
        };
        return vk != 0;
    }

    public void Dispose()
    {
        _retry.Stop();
        foreach (var binding in _bindings.Where(b => b.Registered))
            Win32.UnregisterHotKey(_sink.Handle, binding.Id);
        _sink.Dispose();
    }
}
