using Velopack;
using Velopack.Sources;

namespace Esgee;

/// <summary>
/// Self-update via GitHub Releases (Velopack). The resident instance checks
/// shortly after startup and then every 12 hours; a found update is downloaded
/// quietly and staged to apply when the process next exits, so machines stay
/// current without ever interrupting a capture. The tray's "Check for updates"
/// item drives the same manager interactively.
/// </summary>
internal sealed class UpdateService
{
    public const string RepoUrl = "https://github.com/beswift/esgee";

    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromHours(12);
    private static readonly TimeSpan QuietPollInterval = TimeSpan.FromMinutes(5);

    private readonly UpdateManager _mgr = new(new GithubSource(RepoUrl, accessToken: null, prerelease: false));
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

    /// <summary>Fire-and-forget background loop for the resident instance.
    /// <paramref name="quietForRestart"/>, when supplied, is polled once an
    /// update is staged; the first time it returns true the process restarts
    /// itself into the new version. Without it a staged update waits for the
    /// next launch — which on a machine that never rebooted meant "forever",
    /// and on one without autostart meant the app stayed gone after applying.</summary>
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

        // Stage only — do NOT hand off to Update.exe here. `apply --wait`
        // waits at most 60 s for its parent (Velopack operation_wait), then
        // force-stops every process under the install dir and applies anyway;
        // with restart:false the resident was killed ~1 min after every
        // download and never came back (2026-09-01, alphalfa). The hand-off
        // happens in ApplyStagedOnExit(), when we really are exiting.
        _staged = info;
        Log.Info($"update v{target} downloaded; applies at the next quiet window or exit");
        return target;
    }

    /// <summary>Call from the app's exit path. If an update is staged,
    /// Update.exe swaps current/ once this process is gone; the next launch
    /// (autostart, the pinned shortcut) is the new version. Safe to call
    /// with nothing staged.</summary>
    public void ApplyStagedOnExit()
    {
        if (_staged is null) return;
        try
        {
            _mgr.WaitExitThenApplyUpdates(_staged, silent: true, restart: false);
            Log.Info($"exiting: update v{_staged.TargetFullRelease.Version} applies now");
        }
        catch (Exception ex)
        {
            Log.Warn($"update hand-off on exit failed: {ex.Message}");
        }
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
}
