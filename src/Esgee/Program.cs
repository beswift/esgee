using Velopack;

namespace Esgee;

/// <summary>
/// Explicit entry point (see StartupObject in the csproj) so Velopack's hooks
/// run before WPF spins up. On install/update/uninstall, Update.exe relaunches
/// the app with special arguments that VelopackApp handles (shortcuts, then
/// exit) — WPF must not have started by then.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build()
            // Velopack's default applies a downloaded update at EVERY launch —
            // including `esgee --archive` from the pinned shortcut and the CLI
            // verbs agents run — and applying force-stops the resident. Only
            // the resident applies, once it holds the singleton
            // (UpdateService.ApplyPendingAtStartup) or at its quiet window.
            .SetAutoApplyOnStartup(false)
            // After Update.exe swaps current\ it runs the new binary once with
            // --veloapp-updated. Use that moment to make sure a resident comes
            // back up, whichever version (and whichever bug) applied the update.
            .OnAfterUpdateFastCallback(v => UpdateService.RelaunchAfterUpdate(v.ToString()))
            // Uninstall leaves no shell entries pointing at a deleted exe.
            .OnBeforeUninstallFastCallback(_ => ShellMenu.Set(false, ""))
            .Run();

        // Messages to the resident and the headless MCP loop never need WPF.
        if (CommandCli.TryRun(args) is { } exitCode)
        {
            Environment.ExitCode = exitCode;
            return;
        }

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
