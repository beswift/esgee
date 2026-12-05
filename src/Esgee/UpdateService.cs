using System.Diagnostics;
using System.IO;
using Velopack;
using Velopack.Sources;

namespace Esgee;

/// <summary>
/// Self-update via GitHub Releases (Velopack). The resident checks shortly
/// after startup and every 12 hours; a newer release is downloaded quietly and
/// STAGED. Staged means exactly that — the swap happens only when the app
/// restarts into it itself, in one of three places:
///   * the quiet window: the resident restarts the first time the machine is
///     idle (App owns the "would this interrupt something" predicate);
///   * the tray's "Check for updates → Restart now";
///   * the next resident start, if a download was never applied because the
///     process died first (crash, logoff, power) — ApplyPendingAtStartup().
/// Never hand a staged update to Update.exe while still meaning to keep
/// running: `apply --waitPid` waits at most 60 s, then force-stops the app
/// and applies anyway, and with --norestart nothing brings it back. That was
/// every "the update killed esgee" report through v0.3.1.
/// Whatever applies an update, Update.exe then runs the NEW binary with
/// --veloapp-updated, and RelaunchAfterUpdate() makes sure a resident comes
/// back — including when an older, still-buggy version did the killing.
/// </summary>
internal sealed class UpdateService
{
    public const string RepoUrl = "https://github.com/beswift/esgee";

    /// <summary>Harness knobs, unset in real installs. ESGEE_UPDATE_TEST_SECONDS=n
    /// shortens the first check and the quiet poll to n seconds and drops the
    /// idle requirement, so a side-by-side Velopack install can be driven
    /// through a whole update in under a minute. ESGEE_UPDATE_SOURCE=dir points
    /// the manager at a `vpk pack` output directory instead of GitHub.</summary>
    private static readonly TimeSpan? TestSeconds =
        int.TryParse(Environment.GetEnvironmentVariable("ESGEE_UPDATE_TEST_SECONDS"), out var s) && s > 0
            ? TimeSpan.FromSeconds(s)
            : null;

    private static readonly TimeSpan FirstCheckDelay = TestSeconds ?? TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromHours(12);
    private static readonly TimeSpan QuietPollInterval = TestSeconds ?? TimeSpan.FromMinutes(5);

    /// <summary>How long input must have been idle before a quiet restart.</summary>
    public static TimeSpan QuietIdle => TestSeconds is null ? TimeSpan.FromMinutes(10) : TimeSpan.Zero;

    private readonly UpdateManager _mgr = new(
        Environment.GetEnvironmentVariable("ESGEE_UPDATE_SOURCE") is { Length: > 0 } dir
            ? new SimpleFileSource(new DirectoryInfo(dir))
            : new GithubSource(RepoUrl, accessToken: null, prerelease: false));
    private UpdateInfo? _staged;

    /// <summary>x.y.z from the assembly; CI stamps it from the git tag.
    /// Local (non-release) builds report 0.0.0.</summary>
    public static string CurrentVersion
    {
        get
        {
            var v = typeof(UpdateService).Assembly.GetName().Version;
            return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    /// <summary>False for dev builds run straight out of a publish folder —
    /// those have no Update.exe alongside and can't (and shouldn't) self-update.</summary>
    public bool IsInstalled => _mgr.IsInstalled;

    /// <summary>Resident startup, once the singleton is won: a release that
    /// was downloaded but never applied (the previous run died before its
    /// quiet window) is applied now, and the process comes back as that
    /// version. True means "exiting for that"; the caller should stop.</summary>
    public bool ApplyPendingAtStartup()
    {
        if (!IsInstalled) return false;
        try
        {
            var pending = _mgr.UpdatePendingRestart;
            if (pending is null) return false;
            // The package that IS the running version stays in packages\;
            // only a strictly newer one is worth a restart, or this would loop.
            if (_mgr.CurrentVersion is { } running && pending.Version <= running) return false;

            Log.Info($"update v{pending.Version} was downloaded but never applied; applying now, back in a moment");
            _mgr.ApplyUpdatesAndRestart(pending);
            return true; // not reached: ApplyUpdatesAndRestart exits the process
        }
        catch (Exception ex)
        {
            Log.Warn($"pending-update check at startup failed (ignored): {ex.Message}");
            return false;
        }
    }

    /// <summary>Fire-and-forget background loop for the resident instance.
    /// <paramref name="quietForRestart"/> is polled once an update is staged;
    /// the first time it returns true the process restarts itself into the
    /// new version. Without it a staged update waits for the next resident
    /// start (ApplyPendingAtStartup).</summary>
    public void StartBackgroundChecks(Func<bool>? quietForRestart = null)
    {
        if (!IsInstalled)
        {
            Log.Info($"update checks off: v{CurrentVersion} is not a managed install (dev build)");
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(FirstCheckDelay);
            while (true)
            {
                try
                {
                    await CheckAndStageAsync();
                }
                catch (Exception ex)
                {
                    // Offline, rate-limited, GitHub down — all fine, try later.
                    Log.Warn($"update check failed (retrying in {RecheckInterval.TotalHours}h): {ex.Message}");
                }

                // Staged + a caller who can vouch the app is quiet: poll for
                // the window and restart in it. The predicate owns every
                // "would this interrupt something" rule; a throw counts as
                // "not quiet" so a UI hiccup can never force a restart.
                while (_staged is not null && quietForRestart is not null)
                {
                    await Task.Delay(QuietPollInterval);
                    try
                    {
                        if (!quietForRestart()) continue;
                        Log.Info($"quiet window: restarting into v{_staged.TargetFullRelease.Version}");
                        _mgr.ApplyUpdatesAndRestart(_staged);
                        return; // unreachable — ApplyUpdatesAndRestart exits the process
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"quiet-restart attempt failed (retrying): {ex.Message}");
                    }
                }
                await Task.Delay(RecheckInterval);
            }
        });
    }

    /// <summary>One check: download + stage if something newer exists. Returns
    /// the new version string, or null when already current.</summary>
    public async Task<string?> CheckAndStageAsync()
    {
        if (_staged is not null) return _staged.TargetFullRelease.Version.ToString();

        var info = await _mgr.CheckForUpdatesAsync();
        if (info is null)
        {
            Log.Info($"update check: v{CurrentVersion} is current");
            return null;
        }

        var target = info.TargetFullRelease.Version.ToString();
        Log.Info($"update available: v{target} (running v{CurrentVersion}); downloading");
        await _mgr.DownloadUpdatesAsync(info);

        // Stage only. Do NOT call WaitExitThenApplyUpdates here (see the class
        // summary): through v0.3.1 that killed the resident a minute after
        // every download and nothing relaunched it (2026-09-01, alphalfa).
        _staged = info;
        Log.Info($"update v{target} downloaded; applies at the next quiet window (or the next start)");
        return target;
    }

    /// <summary>Apply a staged (or freshly found) update immediately and
    /// relaunch. Only called from the tray after the user says yes.</summary>
    public async Task UpdateNowAsync()
    {
        var info = _staged ?? await _mgr.CheckForUpdatesAsync();
        if (info is null) return;
        if (_staged is null) await _mgr.DownloadUpdatesAsync(info);
        Log.Info($"restarting into v{info.TargetFullRelease.Version}");
        _mgr.ApplyUpdatesAndRestart(info);
    }

    /// <summary>Velopack's --veloapp-updated hook (wired in Program.cs). Runs
    /// in the NEW version, launched by Update.exe right after current\ was
    /// swapped and before Update.exe is done: no WPF, a 15 s budget, then the
    /// process is killed. It schedules a detached relaunch of the stub
    /// launcher a few seconds out, by which time Update.exe has finished.
    /// When Update.exe restarts the app too (the quiet-window and tray paths
    /// ask it to), the second copy exits at the singleton — cheap. When
    /// nothing else would — an older resident force-stopped by the apply it
    /// pre-spawned with --norestart — this is what brings esgee back.</summary>
    public static void RelaunchAfterUpdate(string version)
    {
        try
        {
            // current\esgee.exe → ..\esgee.exe: the Velopack stub the Run key
            // and the shortcuts point at.
            var stub = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "esgee.exe"));
            if (!File.Exists(stub))
            {
                Log.Warn($"post-update hook v{version}: no stub at {stub}; not relaunching");
                return;
            }

            // ping as a sleep: `timeout` refuses to run without a console stdin.
            // explorer.exe, not `start`: it hands the launch to the running
            // shell, so the resident never inherits whatever context ran
            // Update.exe — on 2026-11-28 that was the Claude desktop app's
            // file-system container, and the resident came back inside it
            // (CommandChannel.StartResidentDetached does the same).
            Process.Start(new ProcessStartInfo("cmd.exe",
                $"/d /c ping -n 9 127.0.0.1 >nul & explorer.exe \"{stub}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            Log.Info($"post-update hook: v{version} in place; relaunching esgee in ~8 s");
        }
        catch (Exception ex)
        {
            Log.Warn($"post-update hook v{version}: relaunch failed: {ex.Message}");
        }
    }
}
