using System.Diagnostics;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using Esgee.Capture;
using Esgee.Ocr;
using Esgee.Peers;
using Esgee.Projects;
using Esgee.Shares;
using Esgee.Store;
using Esgee.Ui;
using Forms = System.Windows.Forms;

namespace Esgee;

public partial class App : Application
{
    private static Mutex? _single;

    private Settings _settings = null!;
    private ShotStore _store = null!;
    private ShelfWindow _shelf = null!;
    private ClipboardWatcher _watcher = null!;
    private Interop.ClipboardService _clipboard = null!;
    private OcrIndexer? _ocr;
    private HotkeyManager? _hotkey;
    private CommandChannel.Server? _commands;
    private HotCorner? _hotCorner;
    private Interop.WindowContext.Snapshot _pendingContext;
    // Who started the capture in flight (paired with the saved shot in
    // OnCaptured), and who started the recording that's running.
    private string? _pendingTrigger;
    private DateTime _pendingTriggerAt;
    private string? _recordTrigger;
    private Mesh? _mesh;
    private CaptureController? _capture;
    private RecordController? _record;
    private ArchiveWindow? _archive;
    private Forms.NotifyIcon _tray = null!;
    private Icon? _trayIcon;
    private Icon? _trayIconWarning;
    private Forms.ToolStripMenuItem? _hotkeyWarning;
    private Forms.ToolStripSeparator? _hotkeyWarningSeparator;
    private readonly HashSet<string> _hotkeyNoticeShown = new(StringComparer.OrdinalIgnoreCase);
    private PeerServer? _peerServer;
    private Task<PeerServer?>? _serverTask;
    private SyncQueue? _sync;
    private PairingWindow? _pairingWindow;
    private PairingEnterWindow? _pairingEnter;
    private SharePusher? _sharePush;
    private ShareJoinWindow? _shareJoin;
    private int _lastPeerCount = -1;
    private DateTime _lastPeerCountAt = DateTime.MinValue;
    private readonly UpdateService _update = new();
    private Forms.ToolStripMenuItem? _agentsStatus;
    private IReadOnlyList<Agents.AgentReport>? _agentReports;
    private bool _agentsBusy;
    private DateTime _agentsCheckedAt = DateTime.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _settings = Settings.Load();

        // Hidden global override for test harnesses and side-by-side archives:
        // `--archive-root <path>` points ANY mode (search, serve, resident) at a
        // different archive than settings.json names.
        var args = e.Args.ToList();
        if (TakeOption(args, "archive-root") is { } rootOverride)
        {
            _settings.ArchiveRoot = rootOverride;
            Log.Info($"archive root overridden by CLI: {rootOverride}");
        }

        // Query mode runs against the same archive and exits without a tray icon,
        // so it must be handled before the singleton check. Portable verbs live
        // in Core's Cli; the clipboard-bound check verbs in CliChecks.
        if (Cli.TryRun([.. args], _settings) || CliChecks.TryRun([.. args], _settings))
        {
            Shutdown();
            return;
        }

        // `esgee --serve`: headless peer server only — no tray, watcher, or
        // hotkeys, and exempt from the singleton. Exists for testing the peer
        // layer (serve a second archive root on another port) but is a real
        // server: same code path the resident app runs.
        if (args.Any(a => a.TrimStart('-').Equals("serve", StringComparison.OrdinalIgnoreCase)))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var port = int.TryParse(TakeOption(args, "port"), out var p) ? p : _settings.PeerPort;
            var token = TakeOption(args, "token") ?? _settings.PeerToken;
            _store = new ShotStore(_settings.ArchiveRoot);
            _peerServer = PeerServer.TryStart(_store, token, port, new Interop.WpfThumbEncoder());
            if (_peerServer is null)
            {
                Log.Error("serve mode: server failed to start; exiting");
                Shutdown();
            }
            else
            {
                _peerServer.HostKind = "serve";
                Log.Info($"serve mode: archive {_store.Root} on {_peerServer.BoundAddress}; " +
                         "kill the process to stop");
            }
            return;
        }

        // `esgee --archive`: just the browser window, no tray/watcher/hotkeys.
        // Deliberately exempt from the singleton — WAL mode lets it read the
        // index alongside the resident instance.
        if (args.Any(a => a.TrimStart('-').Equals("archive", StringComparison.OrdinalIgnoreCase)))
        {
            // Inside another app's container a window here would read (and
            // could save) shadowed settings; the resident opens it instead.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ESGEE_INSTANCE"))
                && Interop.Win32.ForeignPackage() is { } archiveHost)
            {
                Log.Warn($"started inside package {archiveHost}; asking the resident to open the archive");
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Task.Run(() => CommandChannel.SendEnsuringResidentAsync("archive", TimeSpan.FromSeconds(5)))
                    .ContinueWith(_ => Dispatcher.Invoke(Shutdown));
                return;
            }
            ShutdownMode = ShutdownMode.OnLastWindowClose;
            _store = new ShotStore(_settings.ArchiveRoot);
            _clipboard = new Interop.ClipboardService(Dispatcher);
            new ArchiveWindow(_store, _clipboard, _settings).Show();
            return;
        }

        // One resident instance, or two watchers would each save every capture.
        // ESGEE_INSTANCE names a side-by-side test install (the update harness
        // runs a throwaway Velopack install next to the real one).
        var instance = Environment.GetEnvironmentVariable("ESGEE_INSTANCE");

        // Never become the resident inside another app's MSIX container (an
        // agent's `esgee mcp` from the Claude desktop app, or a post-update
        // relaunch that ran in one): everything under %LOCALAPPDATA% is a
        // stale shadow in there. Hand off to the shell, which starts esgee
        // outside it — or reaches the singleton if one is already up. Named
        // test instances are exempt: harnesses run them from such shells.
        if (string.IsNullOrEmpty(instance) && Interop.Win32.ForeignPackage() is { } residentHost)
        {
            Log.Warn($"started inside package {residentHost}; handing the resident off to the shell");
            CommandChannel.StartResidentDetached();
            Shutdown();
            return;
        }

        var singleton = string.IsNullOrEmpty(instance) ? "esgee.singleton" : $"esgee.singleton.{instance}";
        _single = new Mutex(initiallyOwned: true, singleton, out var isFirst);
        if (!isFirst)
        {
            Log.Info("another instance is already running; exiting");
            Shutdown();
            return;
        }

        // Stale private copies of our folder inside other apps' containers are
        // what agents launched from those apps run against; retire them.
        if (string.IsNullOrEmpty(instance)) _ = Task.Run(ContainerShadows.Heal);

        // A release the previous run downloaded but never restarted into
        // (crash, logoff, power) is finished first — we come back as it.
        if (_update.ApplyPendingAtStartup())
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error($"unhandled (dispatcher): {args.Exception}");
            args.Handled = true; // a tray app should survive a bad capture
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error($"unhandled (appdomain, terminating={args.IsTerminating}): {args.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error($"unhandled (task): {args.Exception}");
            args.SetObserved();
        };
        Dispatcher.ShutdownStarted += (_, _) => Log.Warn("dispatcher shutdown STARTED — who asked?");
        Exit += (_, _) => Log.Info("app Exit event");
        // A Windows restart (Update's 3 a.m. reboots included) ends the process
        // before OnExit runs, so without this line a reboot and a crash leave
        // the same silent gap in the log.
        Microsoft.Win32.SystemEvents.SessionEnding += (_, args) =>
            Log.Info($"windows session ending ({args.Reason}); esgee goes down with it");

        _store = new ShotStore(_settings.ArchiveRoot);
        _watcher = new ClipboardWatcher();
        _clipboard = new Interop.ClipboardService(
            Dispatcher, _watcher.IgnoreNextChange, _watcher.NoteKnownContent);

        // Seed with recent shots: the clipboard survives a restart, so an image
        // a previous esgee instance wrote can come back (via a dictation tool's
        // clipboard save/restore) after the in-memory hash set is gone.
        // Recent() is newest-first; reversed so eviction discards oldest first.
        foreach (var recent in Enumerable.Reverse(_store.Recent(limit: 16)))
        {
            if (recent.IsVideo) continue;
            var file = new System.IO.FileInfo(recent.Path);
            _watcher.NoteKnownContent(recent.Sha256, file.Exists ? file.Length : 0);
        }
        _sharePush = new SharePusher(_store, _settings);
        _shelf = new ShelfWindow(_clipboard)
        {
            Linger = TimeSpan.FromSeconds(_settings.LingerSeconds),
            MaxCards = _settings.MaxCards,
            SharePush = _sharePush,
        };
        _watcher.Captured += img => OnCaptured(img, toClipboard: false);

        // Our own capture paths: hotkey → same pipeline. Unlike watcher captures
        // (already on the clipboard by definition), these also need to be PUT
        // there, so Ctrl+V muscle memory keeps working.
        _capture = new CaptureController(_shelf, _settings);
        _capture.Captured += img => OnCaptured(img, toClipboard: true);

        // Screen recording: same toggle chord to start and stop, recordings land
        // in the same pipeline as screenshots (minus OCR).
        _record = new RecordController(_settings, _store.Root);
        _record.Completed += OnRecorded;

        // Extra region chords ride along: Win+Shift+S usually loses to the
        // shell's own snip hotkey (harmless — those captures arrive via the
        // clipboard watcher), and PrintScreen only fires after the next
        // sign-out. Ctrl+Shift+S is the always-alive one.
        _hotkey = new HotkeyManager(
        [
            (_settings.RegionHotkey, "region", false),
            ("Ctrl+Shift+S", "region", true),
            ("PrintScreen", "region", true),
            (_settings.FullscreenHotkey, "screen", false),
            (_settings.LastRegionHotkey, "last", false),
            (_settings.TimerHotkey, "timer", false),
            (_settings.RecordHotkey, "record", false),
        ]);
        _hotkey.Pressed += (action, chord) => RunAction(action, $"hotkey {chord}");

        // Same verbs, triggered by the mouse: works when Remote Desktop has the
        // keyboard — and, by default, armed only then (HotCornerMode).
        _hotCorner = new HotCorner(a => RunAction(a, "hot corner"), a => _hotkey?.ChordFor(a))
        {
            Dwell = TimeSpan.FromMilliseconds(Math.Clamp(_settings.HotCornerDwellMs, 100, 3000)),
            Mode = _settings.HotCornerMode,
            ExtraApps = _settings.HotCornerApps,
        };
        _hotCorner.Enabled = _settings.HotCornerEnabled;

        if (_settings.OcrEnabled)
        {
            _ocr = new OcrIndexer(_store);
            _ocr.EnqueueBacklog();
        }

        StartPeers();

        BuildTray();
        UpdateHotkeyWarning();
        _hotkey.Changed += UpdateHotkeyWarning;
        _commands = new CommandChannel.Server(HandleCommandAsync);
        // Managed installs autostart by default — a resident that went away
        // with the session (logoff before its quiet window) has to come back at
        // the next logon, and a machine without the Run entry stayed dark
        // instead. Once only: the tray toggle owns the setting afterward.
        if (_update.IsInstalled && !_settings.AutostartConfigured)
        {
            if (!Autostart.IsEnabled) Autostart.Set(true);
            _settings.AutostartConfigured = true;
            _settings.Save();
        }
        // Right-click menu + Start actions: on by default for managed installs
        // (once), and re-pointed at this exe if they name a different one.
        if (_update.IsInstalled && Environment.ProcessPath is { } exe)
        {
            if (!_settings.ShellMenuConfigured)
            {
                ShellMenu.Set(true, exe);
                _settings.ShellMenuConfigured = true;
                _settings.Save();
            }
            else if (ShellMenu.IsEnabled && ShellMenu.NeedsRefresh(exe))
            {
                // Another exe, or entries from before they named themselves
                // ("--via menu"), which would log as plain "command (cli)".
                ShellMenu.Set(true, exe);
            }
        }

        // "Connect my agents": on by default for managed installs, once — the
        // machines nobody can reach to click anything (HQ, SwiftHub) get it
        // with the update. The tray toggle owns it afterward, so off sticks.
        // Test instances never take the default; they can opt in via settings.
        var agentsDefaulted = false;
        if (_update.IsInstalled && string.IsNullOrEmpty(instance) && !_settings.AgentsConfigured)
        {
            _settings.AgentsConnected = true;
            _settings.AgentsConfigured = true;
            _settings.Save();
            agentsDefaulted = true;
            Log.Info("agents: Connect my agents on by default for this install (the tray toggle owns it from now on)");
        }

        // A promise kept at every start: whatever an update, a reinstall, or
        // another tool knocked out is put back quietly. A healthy setup costs
        // three file reads; the claude CLI only runs to repair. Delayed so it
        // never competes with startup. Safe in a test instance too:
        // AgentLink.Target names the real install whenever one exists, so a
        // throwaway install can never become what agents launch. The first
        // defaulted run says what it did (once), if it did anything.
        if (_settings.AgentsConnected)
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(20));
                await RunAgentSetup(connect: true,
                    announce: agentsDefaulted ? Announce.IfChanged : Announce.Never);
            });

        _update.StartBackgroundChecks(quietForRestart: () =>
        {
            // Cheap global check first; the UI-state checks need the dispatcher.
            if (Interop.Win32.InputIdleTime() < UpdateService.QuietIdle) return false;
            return Dispatcher.Invoke(() =>
                _shelf.CardCount == 0 &&          // never drops a pinned card
                _capture is { Busy: false } &&    // no overlay or armed timer
                _record is not { IsRecording: true });
        });
        Log.Info($"esgee v{UpdateService.CurrentVersion} up; watching clipboard, archiving to {_store.Root}");
    }

    /// <summary>Peer layer, entirely opt-in. With PeersEnabled=false and no
    /// SyncTargetPeer this opens zero sockets and starts zero threads — the
    /// default configuration behaves exactly like pre-peers builds.</summary>
    private void StartPeers()
    {
        if (_settings.PeersEnabled && string.IsNullOrEmpty(_settings.PeerToken))
        {
            // First enable: mint the shared secret the user copies to the other
            // machines' settings.json.
            _settings.PeerToken = Convert.ToHexString(
                System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
            _settings.Save();
            Log.Info("peers: generated PeerToken (copy it into settings.json on your other machines)");
        }

        if (_settings.PeersEnabled)
        {
            // Off the startup path: resolving the tailscale IP shells out.
            _ = EnsureServerAsync();
        }

        if (_settings.SyncTargetPeer.Length > 0)
        {
            if (string.IsNullOrEmpty(_settings.PeerToken))
            {
                Log.Warn("sync: SyncTargetPeer set but no PeerToken; sync disabled");
                return;
            }
            _sync = new SyncQueue(_store, _settings);
            _ = Task.Run(_sync.EnqueueBacklog);
            Log.Info($"sync: pushing new captures to {_settings.SyncTargetPeer}");
        }
    }

    /// <summary>Starts the peer server exactly once, off the UI thread (TryStart
    /// shells out for the tailscale IP). UI-thread callers only, so the
    /// task/field handoff is race-free. A failed start (tailscale down, port
    /// taken) clears the task so a later call — e.g. the user clicking "Pair a
    /// new machine…" after starting Tailscale — retries cleanly.</summary>
    private async Task<PeerServer?> EnsureServerAsync()
    {
        if (_peerServer is not null) return _peerServer;
        if (_serverTask is null)
        {
            var token = _settings.PeerToken;
            var port = _settings.PeerPort;
            _serverTask = Task.Run(() =>
                PeerServer.TryStart(_store, token, port, new Interop.WpfThumbEncoder()));
        }

        var server = await _serverTask;
        if (server is null) _serverTask = null; // allow retry
        else
        {
            server.HostKind = "app";
            server.AppHealth = CollectAppHealthAsync;
            _peerServer ??= server;
            _peerServer.Desk ??= new PeerDesk(this); // agents elsewhere: shelf hand-offs, gated capture
        }
        return _peerServer;
    }

    /// <summary>/health's resident-only half, read on the UI thread (the
    /// hotkey and hot-corner objects live there). PeerServer gives this three
    /// seconds; a dispatcher that can't answer in that time is reported as
    /// such — a wedged UI thread explains both dead hotkeys and dead drags.</summary>
    private Task<Diagnostics.AppHealth?> CollectAppHealthAsync()
        => Dispatcher.InvokeAsync(() => (Diagnostics.AppHealth?)new Diagnostics.AppHealth(
            _hotkey?.Statuses ?? [],
            _settings.HotCornerEnabled,
            _settings.HotCornerMode,
            _hotCorner?.ArmedBy(),
            Interop.WindowProbe.SelfElevated,
            Interop.WindowProbe.RemoteSession,
            _shelf.CardCount,
            _capture?.Busy == true)).Task;

    /// <summary>Tears the peer server down (pairing window included). The token
    /// always survives a disable so re-enabling doesn't force a re-pair.</summary>
    private void StopServer()
    {
        _pairingWindow?.Close();
        _peerServer?.Dispose();
        _peerServer = null;
        _serverTask = null;
    }

    /// <summary>Removes "--name value" from the list and returns the value.</summary>
    private static string? TakeOption(List<string> args, string name)
    {
        var idx = args.FindIndex(a => a.TrimStart('-').Equals(name, StringComparison.OrdinalIgnoreCase));
        if (idx < 0 || idx + 1 >= args.Count) return null;
        var value = args[idx + 1];
        args.RemoveRange(idx, 2);
        return value;
    }

    private async void OnCaptured(CapturedImage capture, bool toClipboard)
    {
        // Reserve before encoding/storage so a slow older capture can never
        // overwrite a newer user clipboard intent after completing late.
        var clipboardIntent = toClipboard ? _clipboard.ReserveIntent() : default;
        // Our own captures use the window that was in front when the hotkey
        // fired (the overlay owns the foreground by now); watcher captures
        // (Win+Shift+S, other tools) use whatever is in front as they land.
        var context = toClipboard && _pendingContext.FreshWithin(TimeSpan.FromMinutes(5))
            ? _pendingContext : Interop.WindowContext.Foreground();
        // Same pairing for the trigger: the clipboard watcher stamps its own,
        // esgee's paths left theirs in _pendingTrigger when they started.
        var trigger = capture.Trigger ??
                      (toClipboard && _pendingTrigger is not null &&
                       DateTime.UtcNow - _pendingTriggerAt < TimeSpan.FromMinutes(5)
                          ? _pendingTrigger : toClipboard ? "unknown" : null);
        if (toClipboard)
        {
            _pendingContext = default;
            _pendingTrigger = null;
        }
        try
        {
            // Encoding and hashing an ultrawide grab is tens of milliseconds;
            // off the UI thread so the shelf animation never stutters.
            var (shot, isNew) = await Task.Run(() =>
            {
                var png = capture.ToPng();
                var saved = _store.Add(png, capture.Width, capture.Height, capture.TakenAt);
                // A dedupe returns the earlier shot (its own timestamp): no
                // context overwrite, no second filing.
                var fresh = saved.TakenAt == capture.TakenAt;
                if (fresh)
                {
                    try { _store.SetContext(saved.Id, context.Title, context.Process, trigger); }
                    catch (Exception ex) { Log.Warn($"capture context not stored: {ex.Message}"); }
                }
                return (saved, fresh);
            });

            _shelf.Push(shot);
            if (toClipboard) ShotSaved?.Invoke(shot); // our own capture paths only, not the watcher
            _ocr?.Enqueue(shot);
            _sync?.Enqueue(shot.Id); // non-blocking channel write — never delays capture

            if (toClipboard)
            {
                // The full multi-format object, so a paste target gets its pick
                // of file / PNG / bitmap — same payload as a drag.
                await _clipboard.CopyShotAsync(shot, "capture", clipboardIntent);
            }

            Log.Info($"captured {shot.Width}x{shot.Height} -> {shot.Path} (id {shot.Id}, via {trigger ?? "?"})");

            // Strictly after save → shelf → clipboard: projects never delay or
            // break the capture itself.
            if (isNew) FileIntoActiveProject(shot);
        }
        catch (Exception ex)
        {
            Log.Error($"capture pipeline failed: {ex}");
        }
        finally
        {
            capture.Dispose();
        }
    }

    /// <summary>Recording twin of OnCaptured: the files are already on disk, so
    /// this just records, shelves, and puts CF_HDROP on the clipboard. No OCR —
    /// there's no still text to read.</summary>
    private async void OnRecorded(RecordingResult rec)
    {
        var clipboardIntent = _clipboard.ReserveIntent();
        var trigger = _recordTrigger;
        _recordTrigger = null;
        try
        {
            var shot = await Task.Run(() =>
            {
                var added = _store.AddFile(
                    rec.Mp4Path, rec.Width, rec.Height, rec.StartedAt, "video", rec.DurationMs);
                try { _store.SetContext(added.Id, null, null, trigger ?? "unknown"); }
                catch (Exception ex) { Log.Warn($"recording context not stored: {ex.Message}"); }
                return added;
            });

            _shelf.Push(shot);
            _sync?.Enqueue(shot.Id);

            // CF_HDROP with the GIF when there is one (the paste-anywhere pick),
            // else the MP4 — same choice DragSource makes for drag-out.
            await _clipboard.CopyShotAsync(shot, "recording", clipboardIntent);

            Log.Info($"recorded {shot.Width}x{shot.Height} {shot.DurationText} -> {shot.Path} (id {shot.Id})");
            FileIntoActiveProject(shot);
        }
        catch (Exception ex)
        {
            Log.Error($"recording pipeline failed: {ex}");
        }
    }

    /// <summary>How long an agent's hand-off stays on the shelf: the user didn't
    /// trigger it, so they may not be looking when it lands.</summary>
    private static readonly TimeSpan AgentLinger = TimeSpan.FromSeconds(45);

    /// <summary>
    /// The agent capture source (MCP show_on_shelf): an image an agent handed
    /// to the user, already saved into this archive — by the local MCP process
    /// (`show &lt;id&gt;` on the command channel) or by /ingest from another
    /// machine — carried through the rest of the pipeline: shelf → clipboard →
    /// index (+ sync). Never filed into the active project: the project hook
    /// would announce the agent's own output back to it as a new capture.
    /// </summary>
    private async void OnAgentShot(Shot shot, string? note, string? from = null)
    {
        var clipboardIntent = _clipboard.ReserveIntent();
        try
        {
            // The sender, not the row: a repeat hand-off dedupes onto an older row.
            from ??= shot.Origin;
            var by = from.StartsWith("agent@", StringComparison.Ordinal) ? from[6..] : AppIdentity.Machine;
            _shelf.Push(shot, AgentLinger);
            _shelf.MarkFromAgent(shot.Id, by, note);
            _sync?.Enqueue(shot.Id);
            if (_ocr is { } ocr)
                _ = Task.Run(() => { if (!_store.GetOcr(shot.Id).Done) ocr.Enqueue(shot); });

            await _clipboard.CopyShotAsync(shot, "agent", clipboardIntent);
            Log.Info($"agent: {from} handed over {shot.Width}x{shot.Height} -> {shot.Path} (id {shot.Id})" +
                     (note is null ? "" : $" \"{note}\""));
        }
        catch (Exception ex)
        {
            Log.Error($"agent hand-off pipeline failed: {ex}");
        }
    }

    /// <summary>What the resident lends the peer API: its screen (gated by the
    /// "Let agents capture this screen" switch) and its shelf.</summary>
    private sealed class PeerDesk(App app) : IPeerDesk
    {
        public bool RemoteCaptureAllowed => app._settings.AgentRemoteCapture;

        public async Task<string> CaptureAsync(string mode, string? window, string requestedBy)
        {
            Log.Info($"agent capture: {mode}{(window is null ? "" : $" \"{window}\"")} requested by {requestedBy}");
            // Remote: never anything that waits on a person at this screen.
            if (mode is not ("screen" or "last" or "window")) return "error only screen, last, or window can be captured remotely";
            if (mode == "last" && app._settings.LastRegion is not { Length: 4 })
                return "error no last region on this machine yet; use screen or window";
            return await app.Dispatcher.InvokeAsync(() =>
                app.CaptureForCommandAsync(mode, wait: true, $"remote agent ({requestedBy})", window, remote: true)).Task.Unwrap();
        }

        public void ShowOnShelf(Shot shot, string? note, string from)
            => app.Dispatcher.BeginInvoke(() => app.OnAgentShot(shot, note, from));
    }

    /// <summary>
    /// One dispatch for every trigger — hotkeys, tray, hot corner, command
    /// channel — by action name. <paramref name="trigger"/> says who asked
    /// ("hotkey Ctrl+Shift+S", "tray", "hot corner", "command (mcp)"), and
    /// lands in exactly one log line per capture plus the shot's context row,
    /// so a capture nobody remembers taking explains itself (2026-12: 207 of
    /// alphalfa's 609 region captures had no trigger in the log).
    /// <paramref name="interactiveLast"/> false = "last" never stops to ask a
    /// person (a remote agent's request: nobody may be at this screen).
    /// </summary>
    private void RunAction(string action, string trigger, bool interactiveLast = true)
    {
        var context = Interop.WindowContext.Foreground(); // before the overlay takes focus
        if (action != "record" && _capture is { Busy: true })
        {
            // Mid-selection: the request is dropped, and the capture in flight
            // keeps its own context and trigger.
            Log.Info($"capture: {action} via {trigger} ignored (busy)");
            return;
        }

        Log.Info($"capture: {action} via {trigger}; foreground {Interop.WindowContext.Describe(context)}");
        if (action == "record")
        {
            if (_record is { IsRecording: false }) _recordTrigger = trigger;
            _record?.Toggle();
            return;
        }

        _pendingContext = context;
        _pendingTrigger = trigger;
        _pendingTriggerAt = DateTime.UtcNow;
        switch (action)
        {
            case "region": _capture?.Begin(); break;
            case "screen": _capture?.BeginFullscreen(); break;
            case "last": _capture?.BeginLastRegion(interactive: interactiveLast); break;
            case "timer": _capture?.BeginTimed(); break;
        }
    }

    /// <summary>The trigger a command-channel client named with a trailing
    /// "via:&lt;caller&gt;" word (archive, mcp, cli, menu, start). Callers from
    /// before 0.3.7 send none and read as plain "command".</summary>
    private static string CommandTrigger(IEnumerable<string> words)
    {
        var via = words.FirstOrDefault(w => w.StartsWith("via:", StringComparison.OrdinalIgnoreCase))?[4..];
        via = new string((via ?? "").ToLowerInvariant()
            .Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').Take(24).ToArray());
        return via switch
        {
            "" => "command",
            "archive" => "archive window",
            _ => $"command ({via})",
        };
    }

    // ---- projects (docs/PROJECTS.md) -----------------------------------------

    /// <summary>Files a just-saved shot into the active project, entirely off
    /// the capture path: local projects get a hard link + sidecar + inbox line;
    /// a "name@MACHINE" project is pushed to that machine and filed there.
    /// The card shows where it went and offers a note.</summary>
    private void FileIntoActiveProject(Shot shot)
    {
        var active = _settings.ActiveProject;
        if (string.IsNullOrWhiteSpace(active)) return;

        try
        {
            var at = active.LastIndexOf('@');
            if (at > 0)
            {
                // Remote: everything (OCR wait, discovery — which shells out to
                // tailscale — and the upload) runs on the pool, never the UI thread.
                var (name, machine) = (active[..at], active[(at + 1)..]);
                _shelf.MarkFiled(shot.Id, $"{name} · {machine}",
                    note => _ = Task.Run(() => PushToRemoteProjectAsync(shot, name, machine, note)));
                _ = Task.Run(() => PushToRemoteProjectAsync(shot, name, machine, null));
                return;
            }

            // Local: label the card now (no I/O), look the project up and file off-thread.
            _shelf.MarkFiled(shot.Id, active, note => Task.Run(() =>
            {
                try
                {
                    if (_store.ProjectByName(active) is { } p) ProjectHub.SetNote(_store, p, shot, note, AppIdentity.Machine);
                }
                catch (Exception ex) { Log.Error($"project {active}: note failed: {ex.Message}"); }
            }));
            _ = Task.Run(async () =>
            {
                try
                {
                    if (_store.ProjectByName(active) is not { } project)
                    {
                        Log.Warn($"project: active project '{active}' no longer exists; not filing shot {shot.Id}");
                        return;
                    }
                    await ProjectHub.FileAsync(_store, project, shot, null, AppIdentity.Machine);
                }
                catch (Exception ex) { Log.Error($"project {active}: filing shot {shot.Id} failed: {ex.Message}"); }
            });
        }
        catch (Exception ex)
        {
            Log.Error($"project: couldn't file shot {shot.Id}: {ex.Message}");
        }
    }

    /// <summary>Push to a project that lives on another machine: wait briefly
    /// for local OCR so the far sidecar gets screen text, then /ingest with the
    /// project named. Re-sent with the note when one is added (the receiver
    /// dedupes by sha256 and just updates the note).</summary>
    private async Task PushToRemoteProjectAsync(Shot shot, string project, string machine, string? note)
    {
        try
        {
            if (!shot.IsVideo)
            {
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
                while (!_store.GetOcr(shot.Id).Done && DateTime.UtcNow < deadline) await Task.Delay(300);
            }

            _mesh ??= new Mesh(_store, _settings);
            var peer = (await _mesh.PeersAsync()).FirstOrDefault(p =>
                p.Ping.Machine.Equals(machine, StringComparison.OrdinalIgnoreCase) ||
                p.Info.Name.Equals(machine, StringComparison.OrdinalIgnoreCase));
            if (peer.Info is null) peer = (await _mesh.PeersAsync(refresh: true)).FirstOrDefault(p =>
                p.Ping.Machine.Equals(machine, StringComparison.OrdinalIgnoreCase));
            if (peer.Info is null)
            {
                Log.Warn($"project {project}@{machine}: {machine} unreachable; shot {shot.Id} stays local");
                return;
            }

            var (ocrDone, ocrText, engine) = _store.GetOcr(shot.Id);
            var (window, app) = _store.GetContext(shot.Id);
            var meta = new IngestMeta(
                shot.Sha256, shot.TakenAt.ToString("o"), shot.Width, shot.Height, shot.Kind, shot.DurationMs,
                ocrDone ? ocrText ?? "" : null, engine.Length > 0 ? engine : null,
                shot.Origin.Length > 0 ? shot.Origin : AppIdentity.Machine, shot.FileName,
                Project: project, Note: note, WindowTitle: window, ProcessName: app);

            using var client = new PeerClient(peer.Info, _settings.PeerToken);
            var result = await client.IngestAsync(meta, shot.Path, shot.GifPath,
                shot.IsVideo && File.Exists(shot.ThumbPath) ? shot.ThumbPath : null);
            Log.Info($"project {project}@{machine}: pushed shot {shot.Id} (remote id {result.Id}" +
                     $"{(result.Duplicate ? ", already there" : "")}{(note is null ? "" : ", with note")})");
        }
        catch (Exception ex)
        {
            Log.Error($"project {project}@{machine}: push of shot {shot.Id} failed: {ex.Message}");
        }
    }

    /// <summary>Makes a project active ("" = none). Local names, or
    /// "name@MACHINE" for a project another machine owns.</summary>
    private string SetActiveProject(string name)
    {
        name = name.Trim();
        if (name.Equals("none", StringComparison.OrdinalIgnoreCase)) name = "";
        if (name.Length > 0 && !name.Contains('@'))
        {
            if (_store.ProjectByName(name) is not { } p) return $"error no project named '{name}'";
            name = p.Name;
        }

        _settings.ActiveProject = name;
        _settings.Save();
        _tray.Text = TrayText();
        Log.Info(name.Length == 0 ? "project: none active" : $"project: '{name}' active");
        return name.Length == 0 ? "ok no project" : $"ok {name}";
    }

    /// <summary>Projects on other machines, fetched in the background when the
    /// tray menu opens (throttled) so opening it never waits on the network.</summary>
    private List<(string Machine, ProjectDto Project)> _remoteProjects = [];
    private DateTime _remoteProjectsAt = DateTime.MinValue;

    private void RefreshRemoteProjects()
    {
        if (string.IsNullOrEmpty(_settings.PeerToken) ||
            DateTime.UtcNow - _remoteProjectsAt < TimeSpan.FromSeconds(30)) return;
        _remoteProjectsAt = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                _mesh ??= new Mesh(_store, _settings);
                var peers = await _mesh.PeersAsync();
                var lists = await Task.WhenAll(peers
                    .Where(p => p.Ping.EffectiveCapabilities.Contains("projects"))
                    .Select(async p =>
                    {
                        try
                        {
                            using var client = new PeerClient(p.Info, _settings.PeerToken);
                            var projects = await client.ProjectsAsync().WaitAsync(TimeSpan.FromSeconds(4));
                            return projects.Select(dto => (p.Ping.Machine, dto)).ToList();
                        }
                        catch { return []; }
                    }));
                _remoteProjects = [.. lists.SelectMany(l => l)];
            }
            catch (Exception ex) { Log.Warn($"project: remote list failed: {ex.Message}"); }
        });
    }

    private Forms.ToolStripMenuItem BuildProjectMenu(Forms.ContextMenuStrip menu)
    {
        var root = new Forms.ToolStripMenuItem("Project");

        void Rebuild()
        {
            RefreshRemoteProjects();
            var active = _settings.ActiveProject;
            root.Text = active.Length == 0 ? "Project: none" : $"Project: {active.Replace("@", " · ")}";
            root.DropDownItems.Clear();

            Forms.ToolStripMenuItem Pick(string label, string value) =>
                new(label, null, (_, _) => SetActiveProject(value))
                {
                    Checked = string.Equals(active, value, StringComparison.OrdinalIgnoreCase),
                };

            root.DropDownItems.Add(Pick("None", ""));
            var local = _store.Projects();
            if (local.Count > 0 || _remoteProjects.Count > 0) root.DropDownItems.Add(new Forms.ToolStripSeparator());
            foreach (var p in local) root.DropDownItems.Add(Pick(p.Name, p.Name));
            foreach (var (machine, p) in _remoteProjects.OrderBy(r => r.Project.Name))
                root.DropDownItems.Add(Pick($"{p.Name}  ·  {machine}", $"{p.Name}@{machine}"));

            root.DropDownItems.Add(new Forms.ToolStripSeparator());
            root.DropDownItems.Add(new Forms.ToolStripMenuItem("New project from folder…", null, (_, _) => NewProjectFromFolder()));

            if (active.Length > 0 && !active.Contains('@') && _store.ProjectByName(active) is { } current)
            {
                root.DropDownItems.Add(new Forms.ToolStripMenuItem("Open project captures", null, (_, _) =>
                {
                    Directory.CreateDirectory(current.CapturesDir);
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{current.CapturesDir}\"") { UseShellExecute = true });
                }));
                root.DropDownItems.Add(new Forms.ToolStripMenuItem("Connect to Claude Code", null, (_, _) =>
                {
                    try
                    {
                        var file = ProjectHub.ConnectClaudeCode(current, Environment.ProcessPath!);
                        _tray.ShowBalloonTip(6000, $"{current.Name} is connected to Claude Code",
                            "New captures will be announced to Claude in this repo on your next message.",
                            Forms.ToolTipIcon.Info);
                        Log.Info($"project {current.Name}: connected ({file})");
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show($"Couldn't write the Claude Code hook:\n{ex.Message}", "esgee");
                    }
                })
                { ToolTipText = "Adds a prompt hook to .claude/settings.local.json in the project folder (local only, not committed)." });
            }
            root.DropDownItems.Add(new Forms.ToolStripMenuItem("Copy agent setup (MCP)", null, (_, _) => CopyAgentSetup())
            {
                ToolTipText = "Copies the commands that give Claude Code and Codex esgee's tools: latest capture from any machine, screen-text search, take a screenshot.",
            });
        }

        Rebuild();
        menu.Opening += (_, _) => Rebuild();
        return root;
    }

    private void NewProjectFromFolder()
    {
        using var dialog = new Forms.FolderBrowserDialog
        {
            Description = "Pick the project folder (usually a repo). Captures go to <folder>\\.esgee\\captures.",
            UseDescriptionForTitle = true,
        };
        if (dialog.ShowDialog() != Forms.DialogResult.OK) return;

        var folder = Path.GetFullPath(dialog.SelectedPath);
        // Name after the folder — but never silently re-point a different project
        // that happens to share it (a worktree named like its main repo, say).
        var baseName = Path.GetFileName(folder.TrimEnd('\\'));
        var name = baseName;
        for (var n = 2;
             _store.ProjectByName(name) is { } clash &&
             !string.Equals(clash.Folder.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
             n++)
            name = $"{baseName} {n}";
        var project = _store.SaveProject(name, folder);
        SetActiveProject(project.Name);
        _tray.ShowBalloonTip(6000, $"Project: {project.Name}",
            $"New captures are also filed into {project.CapturesDir}.", Forms.ToolTipIcon.Info);
    }

    /// <summary>For agents "Connect my agents" doesn't cover (or a machine
    /// where it can't run): the same registration as text to paste.</summary>
    private void CopyAgentSetup()
    {
        var target = AgentLink.Target();
        var text =
            "# Claude Code (all projects):\n" +
            // Bare `mcp`, no `--`: Windows PowerShell strips `--` (even quoted)
            // before claude sees it, so the dashed form fails there with
            // "unknown option '--mcp'". This form works in pwsh, cmd and bash.
            $"claude mcp add --scope user --transport stdio esgee \"{target.Exe}\" mcp\n\n" +
            "# Codex: add to ~/.codex/config.toml\n" +
            Agents.AgentSetup.CodexBlock(target);
        try
        {
            System.Windows.Clipboard.SetText(text);
            _tray.ShowBalloonTip(6000, "Agent setup copied",
                "Paste into a terminal (Claude Code) or ~/.codex/config.toml (Codex).", Forms.ToolTipIcon.Info);
        }
        catch (Exception ex) { Log.Warn($"copy agent setup failed: {ex.Message}"); }
    }

    private enum Announce { Never, Always, IfChanged }

    /// <summary>Connect (or disconnect) Claude Code + Codex on a pool thread —
    /// it may spawn the claude CLI — then update the tray line. A click
    /// announces how it went (Always); the startup repair is silent (Never) —
    /// the log and the tray line carry it — except the install's first,
    /// defaulted run, which says once what it did, if it did anything.</summary>
    private Task<IReadOnlyList<Agents.AgentReport>> RunAgentSetup(bool connect, Announce announce)
    {
        var target = AgentLink.Target();
        Dispatcher.BeginInvoke(() => { _agentsBusy = true; UpdateAgentsStatus(); });
        return Task.Run(() =>
        {
            IReadOnlyList<Agents.AgentReport> reports;
            try
            {
                reports = connect ? Agents.AgentSetup.Connect(target) : Agents.AgentSetup.Disconnect(target);
            }
            catch (Exception ex)
            {
                Log.Error($"agents: setup crashed: {ex}");
                reports = [new(Agents.AgentSetup.ClaudeCode, Agents.AgentState.Failed, ex.Message)];
            }
            foreach (var r in reports) Log.Info($"agents: {r}");
            if (connect && reports.All(r => r.Ok && !r.Changed)) Log.Info("agents: all connected, nothing to repair");

            Dispatcher.BeginInvoke(() =>
            {
                _agentsBusy = false;
                _agentReports = reports;
                _agentsCheckedAt = DateTime.UtcNow;
                UpdateAgentsStatus();
                Log.Info($"agents: tray shows \"{_agentsStatus?.Text?.Trim()}\"");
                if (announce == Announce.Never) return;
                if (announce == Announce.IfChanged && !reports.Any(r => r.Changed)) return;
                var failed = reports.Where(r => !r.Ok && r.State != Agents.AgentState.Off).ToList();
                if (connect)
                {
                    var on = reports.Where(r => r.State == Agents.AgentState.Connected && r.Agent != Agents.AgentSetup.Skill)
                        .Select(r => r.Agent).ToList();
                    var offHint = announce == Announce.IfChanged ? " Tray: Connect my agents turns it off." : "";
                    _tray.ShowBalloonTip(8000,
                        failed.Count > 0 ? $"esgee couldn't connect {failed[0].Agent}"
                            : on.Count > 0 ? $"{string.Join(" and ", on)} can use esgee"
                            : "No Claude Code or Codex found",
                        Truncate(failed.Count > 0 ? failed[0].Detail
                            : on.Count > 0 ? "New sessions get your latest captures from every machine, screen-text search, and screenshots on request." + offHint
                            : "Install either one, then turn this on again (esgee also re-checks at every start).", 255),
                        failed.Count > 0 ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
                }
                else
                {
                    _tray.ShowBalloonTip(6000,
                        failed.Count > 0 ? $"esgee couldn't disconnect {failed[0].Agent}" : "Agents disconnected",
                        Truncate(failed.Count > 0 ? failed[0].Detail : "esgee's MCP server and skill are removed from Claude Code and Codex.", 255),
                        failed.Count > 0 ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
                }
            });
            return reports;
        });
    }

    /// <summary>The toggle, from the tray or the command channel (`esgee
    /// --agents connect|disconnect`): flips the setting the startup repair
    /// honors, then does the work.</summary>
    private Task<IReadOnlyList<Agents.AgentReport>> SetAgentsConnected(bool on)
    {
        _settings.AgentsConnected = on;
        _settings.AgentsConfigured = true; // the user's choice now; no default ever overrides it
        _settings.Save();
        Log.Info($"agents: toggle {(on ? "on" : "off")}");
        return RunAgentSetup(connect: on, Announce.Always);
    }

    /// <summary>The status line under the toggle; refreshes itself in the
    /// background (read-only, throttled) when the menu opens.</summary>
    private void UpdateAgentsStatus(bool refresh = false)
    {
        if (_agentsStatus is null) return;
        _agentsStatus.Visible = _settings.AgentsConnected || _agentsBusy;
        if (_agentsBusy)
        {
            _agentsStatus.Text = "    working…";
            return;
        }
        if (_agentReports is { } reports)
        {
            _agentsStatus.Text = "    " + AgentLink.Summary(reports);
            _agentsStatus.ToolTipText = string.Join("\n", reports.Select(r => $"{r.Agent}: {r.Detail}"));
        }
        else _agentsStatus.Text = "    checking…";

        if (!refresh || !_settings.AgentsConnected || DateTime.UtcNow - _agentsCheckedAt < TimeSpan.FromSeconds(15)) return;
        _agentsCheckedAt = DateTime.UtcNow;
        var target = AgentLink.Target();
        _ = Task.Run(() =>
        {
            var fresh = Agents.AgentSetup.Status(target);
            Dispatcher.BeginInvoke(() =>
            {
                if (_agentsBusy) return; // a connect/disconnect result is on its way
                _agentReports = fresh;
                UpdateAgentsStatus();
            });
        });
    }

    /// <summary>Raised on the UI thread when one of esgee's own capture paths
    /// (not the clipboard watcher) has saved a shot — how a command-channel
    /// "capture … wait" learns which shot it produced.</summary>
    private event Action<Shot>? ShotSaved;

    /// <summary>Command-channel verbs (grammar in CommandChannel). Called on a
    /// pipe thread; anything touching UI hops to the dispatcher.</summary>
    private async Task<string> HandleCommandAsync(string line)
    {
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        switch (words[0].ToLowerInvariant())
        {
            case "ping":
                return $"ok esgee {UpdateService.CurrentVersion}";

            case "capture":
            {
                var mode = NormalizeCaptureMode(words.ElementAtOrDefault(1) ?? "region");
                if (mode is null) return "error unknown capture mode (region|screen|last|timer|window)";
                var rest = words.Skip(2).ToList();
                var trigger = CommandTrigger(rest);
                var wait = rest.RemoveAll(w => w.Equals("wait", StringComparison.OrdinalIgnoreCase)) > 0;
                // An escaped window target can't start with "via:" (':' escapes to %3A).
                rest.RemoveAll(w => w.StartsWith("via:", StringComparison.OrdinalIgnoreCase));
                string? window = null;
                if (mode == "window")
                {
                    // The target is URL-escaped by clients so it stays one word.
                    window = Uri.UnescapeDataString(string.Join(' ', rest)).Trim();
                    if (window.Length == 0) return "error usage: capture window [wait] [via:<caller>] <title or app>";
                }
                return await Dispatcher.InvokeAsync(() => CaptureForCommandAsync(mode, wait, trigger, window)).Task.Unwrap();
            }

            case "show":
            {
                // An agent's hand-off, already saved into the archive by the
                // MCP process (Mesh.SaveAgentImage): the rest of the pipeline.
                if (!long.TryParse(words.ElementAtOrDefault(1), out var showId)) return "error usage: show <id> [note]";
                var note = Uri.UnescapeDataString(string.Join(' ', words.Skip(2))).Trim();
                var shot = await Task.Run(() => _store.GetById(showId));
                if (shot is null) return $"error no capture {showId}";
                await Dispatcher.InvokeAsync(() => OnAgentShot(shot, note.Length == 0 ? null : note));
                return $"ok {shot.Id} {shot.Path}";
            }

            case "record":
                var recordTrigger = CommandTrigger(words.Skip(1));
                return await Dispatcher.InvokeAsync(() =>
                {
                    if (_record is null) return "error recording unavailable";
                    var wasRecording = _record.IsRecording;
                    RunAction("record", recordTrigger);
                    return wasRecording ? "ok stopping"
                        : _record.IsRecording ? "ok started" : "error recording did not start (see esgee.log)";
                });

            case "archive":
                await Dispatcher.InvokeAsync(OpenArchiveWindow);
                return "ok";

            case "agents":
            {
                bool? on = words.ElementAtOrDefault(1)?.ToLowerInvariant() switch
                {
                    "on" or "connect" => true,
                    "off" or "disconnect" => false,
                    _ => null,
                };
                if (on is null) return "error usage: agents connect|disconnect";
                var reports = await await Dispatcher.InvokeAsync(() => SetAgentsConnected(on.Value));
                var ok = on.Value
                    ? reports.All(r => r.Ok)
                    : reports.All(r => r.State is Agents.AgentState.Off or Agents.AgentState.NotInstalled);
                return $"{(ok ? "ok" : "error")} {string.Join(" | ", reports)}";
            }

            case "project":
                switch (words.ElementAtOrDefault(1)?.ToLowerInvariant())
                {
                    case "use":
                        var name = string.Join(' ', words.Skip(2));
                        return await Dispatcher.InvokeAsync(() => SetActiveProject(name.Length == 0 ? "none" : name));
                    case "active" or null:
                        return $"ok {(_settings.ActiveProject.Length == 0 ? "none" : _settings.ActiveProject)}";
                    default:
                        return "error usage: project use <name|none> | project active";
                }

            default:
                return $"error unknown command '{words[0]}'";
        }
    }

    internal static string? NormalizeCaptureMode(string word) => word.ToLowerInvariant() switch
    {
        "region" or "area" or "select" => "region",
        "screen" or "full" or "fullscreen" => "screen",
        "last" or "repeat" => "last",
        "timer" or "timed" or "delay" => "timer",
        "window" or "win" or "app" => "window",
        _ => null,
    };

    /// <summary>Starts a capture for a command-channel client. With
    /// <paramref name="wait"/>, answers once the pipeline has saved the shot
    /// ("ok &lt;id&gt; &lt;path&gt;") or the flow went idle without one ("cancelled" —
    /// Esc in the overlay). Instant modes never set Busy, so idle is measured
    /// generously enough to cover an ultrawide encode on a loaded machine.</summary>
    private async Task<string> CaptureForCommandAsync(string mode, bool wait, string trigger,
        string? window = null, bool remote = false)
    {
        if (_capture is null) return "error capture unavailable";
        // Busy only covers the overlay; instant modes never set it, and region
        // sets it after the frame grab. The flag closes that gap for concurrent
        // commands (two agent requests, a double-clicked menu entry).
        if (_capture.Busy || _commandCaptureInFlight)
        {
            Log.Info($"capture: {mode} via {trigger} ignored (busy)");
            return "busy";
        }
        _commandCaptureInFlight = true;

        // A window capture is its own source (WindowCapture: PrintWindow, no
        // overlay, nothing moved). Grabbed off the UI thread — a hung target
        // can stall PrintWindow — then handed to the pipeline like any other.
        WindowCapture.Result? grabbed = null;
        if (mode == "window")
        {
            try
            {
                grabbed = await Task.Run(() => WindowCapture.Capture(window!)).WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (TimeoutException)
            {
                _commandCaptureInFlight = false;
                return "error the window didn't paint within 15 s (is it hung?)";
            }
            catch (Exception ex)
            {
                _commandCaptureInFlight = false;
                Log.Error($"window capture '{window}' failed: {ex}");
                return "error window capture failed: " + ex.Message.ReplaceLineEndings(" ");
            }
            if (grabbed.Error is not null)
            {
                _commandCaptureInFlight = false;
                // The agent gets the open-window list; the log keeps only the verdict
                // (titles can carry mail subjects, document names).
                Log.Info($"window capture '{window}': {grabbed.Error.Split(". Open windows")[0]}");
                return "error " + grabbed.Error;
            }
        }

        var saved = new TaskCompletionSource<Shot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSaved(Shot shot) => saved.TrySetResult(shot);
        ShotSaved += OnSaved;
        try
        {
            if (grabbed is not null)
            {
                // Same one-line-per-capture contract as RunAction, but the
                // context is the window that was grabbed, not whatever is in front.
                var context = new Interop.WindowContext.Snapshot(grabbed.Title, grabbed.Process, DateTime.UtcNow);
                Log.Info($"capture: window via {trigger}; window {Interop.WindowContext.Describe(context)}");
                _pendingContext = context;
                _pendingTrigger = trigger;
                _pendingTriggerAt = DateTime.UtcNow;
                OnCaptured(grabbed.Image!, toClipboard: true);
            }
            else
            {
                RunAction(mode, trigger, interactiveLast: !remote);
            }
        }
        catch
        {
            ShotSaved -= OnSaved;
            _commandCaptureInFlight = false;
            throw;
        }

        // Tracking always runs (it owns the in-flight flag); "wait" only
        // decides whether the client hears the outcome or an immediate "ok".
        async Task<string> Track()
        {
            try
            {
                var limit = DateTime.UtcNow + (mode is "region" or "timer" ? TimeSpan.FromMinutes(3) : TimeSpan.FromSeconds(20));
                var idle = TimeSpan.Zero;
                while (DateTime.UtcNow < limit)
                {
                    if (await Task.WhenAny(saved.Task, Task.Delay(100)) == saved.Task) break;
                    idle = _capture.Busy ? TimeSpan.Zero : idle + TimeSpan.FromMilliseconds(100);
                    if (idle > TimeSpan.FromSeconds(4)) break;
                }
                return saved.Task.IsCompletedSuccessfully
                    ? $"ok {saved.Task.Result.Id} {saved.Task.Result.Path}"
                    : "cancelled";
            }
            finally
            {
                ShotSaved -= OnSaved;
                _commandCaptureInFlight = false;
            }
        }

        if (wait) return await Track();
        _ = Track();
        return "ok";
    }

    private bool _commandCaptureInFlight;

    private void OpenArchiveWindow()
    {
        if (_archive is { IsLoaded: true })
        {
            _archive.Activate();
            return;
        }

        _archive = new ArchiveWindow(_store, _clipboard, _settings);
        _archive.Show();
    }

    private void BuildTray()
    {
        var menu = new Forms.ContextMenuStrip();

        string Item(string label, string action) =>
            _hotkey?.ChordFor(action) is { } c ? $"{label}  ({c})" : label;

        // Only visible while a configured chord is held by another app (see
        // UpdateHotkeyWarning); clicking retries immediately.
        _hotkeyWarning = new Forms.ToolStripMenuItem { Visible = false };
        _hotkeyWarning.Click += (_, _) => _hotkey?.RetryNow();
        _hotkeyWarningSeparator = new Forms.ToolStripSeparator { Visible = false };
        menu.Items.Add(_hotkeyWarning);
        menu.Items.Add(_hotkeyWarningSeparator);

        // Chord labels are recomputed on every open: a recovered chord
        // replaces the backup the label showed while it was missing.
        var labelled = new List<(Forms.ToolStripItem Item, Func<string> Text)>();
        void Labelled(Forms.ToolStripItem item, Func<string> text)
        {
            item.Text = text();
            labelled.Add((item, text));
            menu.Items.Add(item);
        }

        Labelled(new Forms.ToolStripMenuItem(null, null, (_, _) => RunAction("region", "tray")),
            () => Item("Capture region", "region"));
        Labelled(new Forms.ToolStripMenuItem(null, null, (_, _) => RunAction("screen", "tray")),
            () => Item("Capture screen", "screen"));
        Labelled(new Forms.ToolStripMenuItem(null, null, (_, _) => RunAction("last", "tray")),
            () => Item("Repeat last region", "last"));
        Labelled(new Forms.ToolStripMenuItem(null, null, (_, _) => RunAction("timer", "tray")),
            () => Item($"Timed capture ({Math.Clamp(_settings.TimerSeconds, 1, 60)}s)", "timer"));

        var record = new Forms.ToolStripMenuItem(null, null, (_, _) => RunAction("record", "tray"));
        string RecordText() => _record is { IsRecording: true }
            ? Item("Stop recording", "record")
            : Item("Record region / screen", "record");
        Labelled(record, RecordText);
        if (_record is not null)
            _record.StateChanged += _ => record.Text = RecordText();
        menu.Opening += (_, _) =>
        {
            foreach (var (item, text) in labelled) item.Text = text();
        };

        menu.Items.Add("Search archive…", null, (_, _) => OpenArchiveWindow());
        menu.Items.Add("Open archive folder", null, (_, _) => OpenArchive());
        menu.Items.Add(BuildProjectMenu(menu));
        menu.Items.Add(BuildPeersMenu(menu));
        menu.Items.Add(BuildSharesMenu(menu));
        menu.Items.Add("Clear shelf", null, (_, _) => _shelf.ClearAll());
        menu.Items.Add(new Forms.ToolStripSeparator());

        var linger = new Forms.ToolStripMenuItem("Cards linger for");
        foreach (var seconds in new[] { 4, 8, 15, 30 })
        {
            var choice = seconds;
            var item = new Forms.ToolStripMenuItem($"{choice}s")
            {
                Checked = choice == _settings.LingerSeconds,
                CheckOnClick = true
            };
            item.Click += (_, _) =>
            {
                _shelf.Linger = TimeSpan.FromSeconds(choice);
                _settings.LingerSeconds = choice;
                _settings.Save();
                foreach (Forms.ToolStripMenuItem sibling in linger.DropDownItems)
                    sibling.Checked = ReferenceEquals(sibling, item);
            };
            linger.DropDownItems.Add(item);
        }
        menu.Items.Add(linger);

        var startup = new Forms.ToolStripMenuItem("Start with Windows")
        {
            Checked = Autostart.IsEnabled,
            CheckOnClick = true
        };
        startup.Click += (_, _) => Autostart.Set(startup.Checked);
        menu.Items.Add(startup);

        var shellMenu = new Forms.ToolStripMenuItem("Right-click menu && Start actions")
        {
            CheckOnClick = true,
            ToolTipText = "esgee ▸ Capture region / screen / record on the desktop and folder " +
                          "right-click menu (Windows 11: under \"Show more options\"), plus " +
                          "Start-menu actions you can search for or bind to a mouse button.",
        };
        menu.Opening += (_, _) => shellMenu.Checked = ShellMenu.IsEnabled;
        shellMenu.Click += (_, _) =>
        {
            if (Environment.ProcessPath is { } exe) ShellMenu.Set(shellMenu.Checked, exe);
            _settings.ShellMenuConfigured = true;
            _settings.Save();
        };
        menu.Items.Add(shellMenu);

        var hotCorner = new Forms.ToolStripMenuItem("Hot corner (bottom-right)")
        {
            CheckOnClick = true,
            Checked = _settings.HotCornerEnabled,
            ToolTipText = _settings.HotCornerMode == "always"
                ? "Rest the mouse in the bottom-right corner for a capture strip — " +
                  "works even when Remote Desktop has the keyboard."
                : "Rest the mouse in the bottom-right corner for a capture strip while a " +
                  "Remote Desktop or streaming window is in front (the keyboard belongs to it " +
                  "then). Set HotCornerMode to \"always\" in settings to arm it everywhere.",
        };
        hotCorner.Click += (_, _) =>
        {
            _settings.HotCornerEnabled = hotCorner.Checked;
            _settings.Save();
            if (_hotCorner is not null) _hotCorner.Enabled = hotCorner.Checked;
        };
        menu.Items.Add(hotCorner);

        var agents = new Forms.ToolStripMenuItem("Connect my agents (Claude Code + Codex)")
        {
            CheckOnClick = true,
            Checked = _settings.AgentsConnected,
            ToolTipText = "Gives Claude Code and Codex on this PC esgee's tools — your latest capture from " +
                          "any machine, screen-text search, take a screenshot — plus a skill telling them " +
                          "to use those instead of asking you to paste. Re-checked every time esgee starts.",
        };
        agents.Click += (_, _) => _ = SetAgentsConnected(agents.Checked);
        _agentsStatus = new Forms.ToolStripMenuItem { Enabled = false, Visible = false };
        menu.Opening += (_, _) =>
        {
            agents.Checked = _settings.AgentsConnected;
            UpdateAgentsStatus(refresh: true);
        };
        menu.Items.Add(agents);
        menu.Items.Add(_agentsStatus);

        menu.Items.Add("Edit settings", null, (_, _) => OpenSettings());
        menu.Items.Add($"Check for updates  (v{UpdateService.CurrentVersion})",
            null, async (_, _) => await CheckForUpdatesInteractive());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Quit());

        _trayIcon = LoadTrayIcon();
        _tray = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = TrayText(),
            Visible = true,
            ContextMenuStrip = menu
        };
        _tray.DoubleClick += (_, _) => OpenArchiveWindow();
    }

    private string TrayText()
    {
        var project = _settings.ActiveProject.Length > 0 ? $" → {_settings.ActiveProject.Replace("@", " · ")}" : "";
        return _hotkey?.ChordFor("region") is { } main
            ? Truncate($"esgee — {main} to capture{project}", 63)
            : Truncate($"esgee — screenshots land here{project}", 63);
    }

    /// <summary>Puts chords another app holds in front of the user: a badge on
    /// the tray icon, the tooltip, a menu line (click = retry now), and one
    /// notification per chord per run naming what still works. A lost chord
    /// otherwise looks exactly like esgee not running. Clears itself when
    /// HotkeyManager takes the chord back.</summary>
    private void UpdateHotkeyWarning()
    {
        if (_hotkey is null || _hotkeyWarning is null || _hotkeyWarningSeparator is null) return;

        var missing = _hotkey.Unavailable;
        if (missing.Count == 0)
        {
            _tray.Icon = _trayIcon;
            _tray.Text = TrayText();
            _hotkeyWarning.Visible = _hotkeyWarningSeparator.Visible = false;
            return;
        }

        var lost = missing.Count == 1
            ? $"{missing[0].Chord} is in use by another app"
            : $"{missing.Count} hotkeys are in use by other apps";
        _tray.Icon = _trayIconWarning ??= MakeWarningIcon(_trayIcon!);
        _tray.Text = Truncate($"esgee — {lost}", 63);
        _hotkeyWarning.Text = $"⚠ {lost} — retry now";
        _hotkeyWarning.ToolTipText = string.Join("\n", missing.Select(m => $"{m.Chord} → {ActionName(m.Action)}"));
        _hotkeyWarning.Visible = _hotkeyWarningSeparator.Visible = true;

        var fresh = missing.Where(m => _hotkeyNoticeShown.Add(m.Chord)).ToList();
        if (fresh.Count == 0) return;

        // Say what still works: a backup chord where the action has one, the
        // tray menu otherwise.
        var lines = fresh
            .Select(m => _hotkey.ChordFor(m.Action) is { } alt
                ? $"{ActionName(m.Action)} still works with {alt}." : null)
            .OfType<string>().ToList();
        var stranded = fresh.Where(m => _hotkey.ChordFor(m.Action) is null).ToList();
        if (stranded.Count > 0)
            lines.Add(stranded.Count == 1 ? $"{ActionName(stranded[0].Action)} is in the tray menu meanwhile."
                : lines.Count == 0 ? "Those captures are in the tray menu meanwhile."
                : "The rest are in the tray menu meanwhile.");
        lines.Add(fresh.Count == 1 ? $"esgee takes {fresh[0].Chord} back as soon as it's free."
            : "esgee takes them back as soon as they're free.");

        _tray.ShowBalloonTip(10_000,
            Truncate(fresh.Count == 1 ? $"{fresh[0].Chord} is in use by another app"
                : $"{fresh.Count} esgee hotkeys are in use by other apps", 63),
            Truncate(string.Join(" ", lines), 255),
            Forms.ToolTipIcon.Warning);
        Log.Info($"tray: hotkey warning shown for {string.Join(", ", fresh.Select(m => m.Chord))}");
    }

    private static string ActionName(string action) => action switch
    {
        "region" => "Region capture",
        "screen" => "Full-screen capture",
        "last" => "Repeat last region",
        "timer" => "Timed capture",
        "record" => "Recording",
        _ => action,
    };

    /// <summary>The Peers submenu: live on/off state, the two halves of PIN
    /// pairing, and the off switch. State text refreshes each time the tray
    /// menu opens; the machine count comes from a throttled background
    /// discovery so opening the menu never blocks on the network.</summary>
    private Forms.ToolStripMenuItem BuildPeersMenu(Forms.ContextMenuStrip menu)
    {
        var root = new Forms.ToolStripMenuItem("Peers");
        var state = new Forms.ToolStripMenuItem("Peers: off") { Enabled = false };
        var detail = new Forms.ToolStripMenuItem { Enabled = false, Visible = false };
        var pairHost = new Forms.ToolStripMenuItem("Pair a new machine…");
        var pairJoin = new Forms.ToolStripMenuItem("Pair with another machine…");
        var disable = new Forms.ToolStripMenuItem("Disable peers");
        var agentCapture = new Forms.ToolStripMenuItem("Let agents capture this screen")
        {
            CheckOnClick = true,
            Checked = _settings.AgentRemoteCapture,
            ToolTipText = "Agents on your other machines may take a screenshot of this one — the whole " +
                          "screen or one window, never a region you'd have to drag. Each capture lands on " +
                          "this shelf. Agents running on this machine don't need this.",
        };

        pairHost.Click += async (_, _) => await OpenPairNewMachineAsync();
        pairJoin.Click += (_, _) => OpenPairWithMachine();
        disable.Click += (_, _) => DisablePeers();
        agentCapture.Click += (_, _) =>
        {
            _settings.AgentRemoteCapture = agentCapture.Checked;
            _settings.Save();
            Log.Info($"peers: agent capture from other machines {(agentCapture.Checked ? "allowed" : "off")} (tray)");
        };

        root.DropDownItems.Add(state);
        root.DropDownItems.Add(detail);
        root.DropDownItems.Add(new Forms.ToolStripSeparator());
        root.DropDownItems.Add(pairHost);
        root.DropDownItems.Add(pairJoin);
        root.DropDownItems.Add(new Forms.ToolStripSeparator());
        root.DropDownItems.Add(agentCapture);
        root.DropDownItems.Add(new Forms.ToolStripSeparator());
        root.DropDownItems.Add(disable);

        void SetStateText()
        {
            state.Text = !_settings.PeersEnabled ? "Peers: off"
                : _lastPeerCount switch
                {
                    < 0 => "Peers: on",
                    1 => "Peers: on (1 machine)",
                    var n => $"Peers: on ({n} machines)",
                };
        }

        void RefreshStatus()
        {
            SetStateText();
            disable.Enabled = _settings.PeersEnabled;
            agentCapture.Checked = _settings.AgentRemoteCapture;

            var serving = _peerServer is not null ? $"serving on {_peerServer.BoundAddress}" : null;
            var syncing = _sync is not null
                ? $"sync to {_sync.Target}: " + (_sync.Offline
                    ? $"offline, {_sync.Pending} queued"
                    : _sync.Pending > 0 ? $"{_sync.Pending} pending" : "up to date")
                : null;
            var text = string.Join("  ·  ", new[] { serving, syncing }.Where(s => s is not null));
            detail.Text = Truncate(text, 100);
            detail.Visible = text.Length > 0;

            // Count reachable archives in the background (throttled — discovery
            // probes the tailnet). The label updates in place when it lands.
            if (_settings.PeersEnabled && _settings.PeerToken.Length > 0 &&
                DateTime.UtcNow - _lastPeerCountAt > TimeSpan.FromSeconds(20))
            {
                _lastPeerCountAt = DateTime.UtcNow;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var found = await PeerClient.DiscoverAsync(_settings);
                        _lastPeerCount = found.Count;
                        await Dispatcher.BeginInvoke(SetStateText);
                    }
                    catch { /* count stays stale — harmless */ }
                });
            }
        }

        RefreshStatus();
        menu.Opening += (_, _) => RefreshStatus();
        return root;
    }

    /// <summary>The Team shares submenu: join, and one entry per joined share
    /// with a remove option. Rebuilt each open so joins/removals show without
    /// a restart. Shares are a different noun from peers (docs/SHARES.md), so
    /// they get their own menu rather than a corner of Peers.</summary>
    private Forms.ToolStripMenuItem BuildSharesMenu(Forms.ContextMenuStrip menu)
    {
        var root = new Forms.ToolStripMenuItem("Team shares");

        void Rebuild()
        {
            root.DropDownItems.Clear();
            root.DropDownItems.Add(new Forms.ToolStripMenuItem(
                "Join a team share…", null, (_, _) => OpenShareJoin()));

            if (_settings.Shares.Length == 0) return;
            root.DropDownItems.Add(new Forms.ToolStripSeparator());
            foreach (var share in _settings.Shares)
            {
                var entry = share;
                var item = new Forms.ToolStripMenuItem(entry.Name);
                item.DropDownItems.Add(new Forms.ToolStripMenuItem(
                    "Remove from this PC", null, (_, _) => RemoveShare(entry)));
                root.DropDownItems.Add(item);
            }
        }

        Rebuild();
        menu.Opening += (_, _) => Rebuild();
        return root;
    }

    private void OpenShareJoin()
    {
        if (_shareJoin is { IsLoaded: true })
        {
            _shareJoin.Activate();
            return;
        }
        _shareJoin = new ShareJoinWindow(SaveJoinedShare);
        _shareJoin.Show();
        _shareJoin.Activate();
    }

    /// <summary>A join succeeded: persist the membership. Same BaseUrl = a
    /// re-join, and the newly minted token replaces the old entry; a name
    /// collision with a DIFFERENT share gets a numeric suffix — names key
    /// DefaultShare and the share cache directory, so they stay unique.</summary>
    private void SaveJoinedShare(ShareEntry entry)
    {
        bool SameEndpoint(ShareEntry s) => string.Equals(s.BaseUrl.TrimEnd('/'),
            entry.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

        var existing = _settings.Shares.ToList();
        var replaced = existing.FirstOrDefault(SameEndpoint);
        existing.RemoveAll(s => SameEndpoint(s));

        var name = entry.Name;
        for (var n = 2; existing.Any(s =>
                 string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)); n++)
            name = $"{entry.Name} ({n})";
        entry.Name = name;

        existing.Add(entry);
        _settings.Shares = [.. existing];

        // A first share becomes the default; a re-join keeps default status
        // under the share's CURRENT name — the share may have renamed itself,
        // and a DefaultShare left naming the replaced entry would just be
        // cleared as dangling below, silently dropping last-used ordering.
        if (_settings.DefaultShare.Length == 0 ||
            (replaced is not null && _settings.DefaultShare.Equals(
                replaced.Name, StringComparison.OrdinalIgnoreCase)))
            _settings.DefaultShare = entry.Name;

        _settings.EnforceInvariants(); // rejects a SyncTargetPeer naming this share
        _settings.Save();
        StopSyncIfCleared();
        Log.Info($"shares: joined '{entry.Name}' at {entry.BaseUrl} as {entry.MemberId}");

        // The join dialog just told the user the share is in the archive's
        // machine list — make that true for a window that is already open.
        _archive?.RefreshMachineSwitcher();
    }

    /// <summary>Forgets the membership on THIS PC only — the share, its items,
    /// and the member row live on until the operator revokes them.</summary>
    private void RemoveShare(ShareEntry share)
    {
        _settings.Shares = _settings.Shares.Where(s => !ReferenceEquals(s, share)).ToArray();
        _settings.EnforceInvariants(); // also clears a DefaultShare left dangling
        _settings.Save();
        Log.Info($"shares: removed '{share.Name}' from this PC (membership still " +
                 "exists on the share until the operator revokes it)");
        _archive?.RefreshMachineSwitcher(); // an open switcher must drop the entry
    }

    /// <summary>EnforceInvariants clears a SyncTargetPeer that resolves to a
    /// share — but only the setting. The running queue captured its Target at
    /// construction and would keep shipping every new capture's bytes at the
    /// share node (and backing off on its 401s) until restart; retire it the
    /// moment the setting goes.</summary>
    private void StopSyncIfCleared()
    {
        if (_sync is null || _settings.SyncTargetPeer.Length > 0) return;
        var sync = _sync;
        _sync = null;
        Log.Info($"sync: stopping push to '{sync.Target}' — SyncTargetPeer now names a share");
        _ = sync.DisposeAsync().AsTask();
    }

    /// <summary>"Pair a new machine…": this machine shows the PIN. First use is
    /// the enable switch — it mints the token, flips PeersEnabled, and brings
    /// the server up, all without touching settings.json by hand.</summary>
    private async Task OpenPairNewMachineAsync()
    {
        try
        {
            if (_pairingWindow is { IsLoaded: true })
            {
                _pairingWindow.Activate();
                return;
            }

            if (string.IsNullOrEmpty(_settings.PeerToken))
            {
                _settings.PeerToken = Convert.ToHexString(
                    System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
                Log.Info("peers: generated PeerToken (first pairing)");
            }
            if (!_settings.PeersEnabled)
            {
                _settings.PeersEnabled = true;
                Log.Info("peers: enabled (first pairing)");
            }
            _settings.Save();

            var server = await EnsureServerAsync();
            if (server is null)
            {
                MessageBox.Show(
                    "Pairing needs Tailscale running on this machine — the peer API " +
                    "binds only to the Tailscale address.\n\nStart Tailscale and try " +
                    "again; esgee.log has details.",
                    "esgee — pairing", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _pairingWindow = new PairingWindow(new PairingSession(), server);
            _pairingWindow.Show();
            _pairingWindow.Activate();
        }
        catch (Exception ex)
        {
            Log.Error($"peers: pairing window failed: {ex}");
        }
    }

    /// <summary>"Pair with another machine…": this machine types the PIN.</summary>
    private void OpenPairWithMachine()
    {
        if (_pairingEnter is { IsLoaded: true })
        {
            _pairingEnter.Activate();
            return;
        }
        _pairingEnter = new PairingEnterWindow(_settings, ApplyPairedToken);
        _pairingEnter.Show();
        _pairingEnter.Activate();
    }

    /// <summary>A pairing succeeded: persist the received token, flip peers on,
    /// and bring the server up (or bounce it onto the new token) in-process —
    /// the running app is fully paired with no restart.</summary>
    private void ApplyPairedToken(PairResult pair)
    {
        var tokenChanged = !string.Equals(_settings.PeerToken, pair.Token, StringComparison.Ordinal);
        _settings.PeerToken = pair.Token;
        _settings.PeersEnabled = true;
        _settings.Save();
        Log.Info($"peers: paired with '{pair.Machine}' — peers enabled, token " +
                 (tokenChanged ? "adopted" : "unchanged") + ", settings saved");

        if (tokenChanged && (_peerServer is not null || _serverTask is not null))
            StopServer(); // old token is dead; restart on the adopted one
        _ = EnsureServerAsync();
        _lastPeerCountAt = DateTime.MinValue; // next menu open recounts
        _archive?.RefreshMachineSwitcher(); // an open window gains the switcher now
    }

    /// <summary>Peers off: server (and any open pairing window) down, zero
    /// sockets again. The token is kept so pairing again is instant.</summary>
    private void DisablePeers()
    {
        _settings.PeersEnabled = false;
        _settings.Save();
        StopServer();
        _lastPeerCount = -1;
        Log.Info("peers: disabled from tray (token kept; pair again any time)");
    }

    /// <summary>Tray-menu update check: reports "up to date", or offers to
    /// restart into the new version now (declining leaves it staged for the
    /// quiet window — the background download already happened).</summary>
    private async Task CheckForUpdatesInteractive()
    {
        try
        {
            if (!_update.IsInstalled)
            {
                MessageBox.Show(
                    $"This copy (v{UpdateService.CurrentVersion}) was built from source, so it doesn't self-update.\n" +
                    $"Installs from {UpdateService.RepoUrl}/releases do.",
                    "esgee", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var target = await _update.CheckAndStageAsync();
            if (target is null)
            {
                MessageBox.Show($"esgee v{UpdateService.CurrentVersion} is up to date.",
                    "esgee", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var pick = MessageBox.Show(
                $"esgee v{target} is downloaded (you're running v{UpdateService.CurrentVersion}).\n\n" +
                "Restart now to finish updating? Choosing No applies it the first time you're away from the machine.",
                "esgee — update ready", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (pick == MessageBoxResult.Yes) await _update.UpdateNowAsync();
        }
        catch (Exception ex)
        {
            Log.Error($"interactive update check failed: {ex.Message}");
            MessageBox.Show("Update check failed — see esgee.log for details.",
                "esgee", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenSettings()
    {
        try
        {
            // Notepad, deliberately: the shell association hands .json to the
            // user's IDE, whose cold start is slow enough that the click reads
            // as "nothing happened" — and then an IDE window ambushes them ten
            // seconds later during something unrelated.
            Process.Start("notepad.exe", $"\"{Settings.Path}\"");
        }
        catch (Exception ex)
        {
            Log.Error($"open settings failed: {ex.Message}");
        }
    }

    private void OpenArchive()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_store.Root) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"open archive failed: {ex.Message}");
        }
    }

    /// <summary>The shipped glass .ico (same art as the exe/shortcuts), with the
    /// drawn glyph as fallback so a missing file never blanks the tray.</summary>
    private static Icon LoadTrayIcon()
    {
        try
        {
            var ico = System.IO.Path.Combine(AppContext.BaseDirectory, "esgee.ico");
            if (System.IO.File.Exists(ico)) return new Icon(ico, 32, 32);
        }
        catch (Exception ex)
        {
            Log.Warn($"tray icon load failed, using drawn fallback: {ex.Message}");
        }
        return MakeIcon();
    }

    /// <summary>Drawn fallback for when the .ico beside the exe is missing.</summary>
    private static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using var body = new SolidBrush(Color.FromArgb(0x5B, 0x8C, 0xFF));
            using var path = new GraphicsPath();
            const int r = 8;
            path.AddArc(2, 2, r, r, 180, 90);
            path.AddArc(30 - r, 2, r, r, 270, 90);
            path.AddArc(30 - r, 30 - r, r, r, 0, 90);
            path.AddArc(2, 30 - r, r, r, 90, 90);
            path.CloseFigure();
            g.FillPath(body, path);

            // A crop-mark aperture: two corner brackets.
            using var pen = new Pen(Color.White, 2.4f);
            g.DrawLines(pen, [new PointF(10, 13), new PointF(10, 10), new PointF(13, 10)]);
            g.DrawLines(pen, [new PointF(19, 22), new PointF(22, 22), new PointF(22, 19)]);
        }

        var hicon = bmp.GetHicon();
        using var tmp = Icon.FromHandle(hicon);
        return (Icon)tmp.Clone(); // clone so the HICON can be released with the bitmap
    }

    /// <summary>The tray icon with an amber dot bottom-right: "something needs
    /// a look". Drawn from whatever icon is live, so it matches the glass art.</summary>
    private static Icon MakeWarningIcon(Icon source)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawIcon(source, new Rectangle(0, 0, 32, 32));
            using var rim = new SolidBrush(Color.FromArgb(0x1E, 0x1E, 0x24));
            using var dot = new SolidBrush(Color.FromArgb(0xFF, 0xB3, 0x2E));
            g.FillEllipse(rim, 16, 16, 16, 16);
            g.FillEllipse(dot, 18.5f, 18.5f, 11, 11);
        }

        var hicon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hicon);
            return (Icon)tmp.Clone(); // Clone copies the image into a handle it owns
        }
        finally
        {
            Interop.Win32.DestroyIcon(hicon);
        }
    }

    /// <summary>NotifyIcon.Text throws over 63 chars.</summary>
    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..(max - 1)] + "…";

    private void Quit()
    {
        _tray.Visible = false;
        _shelf.AllowClose = true;
        _shelf.Close();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _commands?.Dispose();
        _hotCorner?.Dispose();
        _record?.Dispose(); // finalizes any in-flight ffmpeg so the MP4 survives
        _peerServer?.Dispose();
        _sync?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        _ocr?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        _hotkey?.Dispose();
        _watcher?.Dispose();
        _store?.Dispose();
        _tray?.Dispose();
        _single?.Dispose();
        // Deliberately nothing update-related here. A staged release is applied
        // only by a restart the app performs itself (UpdateService); handing
        // it to Update.exe on the way out raced session end, and the next
        // resident start finishes it anyway (ApplyPendingAtStartup).
        Log.Info("esgee down");
        base.OnExit(e);
    }
}
