using System.Reflection;

namespace Esgee;

/// <summary>x.y.z of whichever executable is hosting this library — the WPF
/// app and the headless node are both stamped from the git tag by CI, so
/// /ping and --doctor report the number the release actually wears. Local
/// builds report 0.0.0 (see the csproj comments) so a dev copy is never
/// mistaken for a release.</summary>
public static class AppVersion
{
    public static string Current { get; } =
        (Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly).GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}"
            : "0.0.0";
}

/// <summary>This machine's name as the mesh sees it. ESGEE_MACHINE overrides
/// it for test harnesses — a second headless instance on the same PC can then
/// play "another machine" (project routing, mesh queries) instead of being
/// collapsed as self.</summary>
public static class AppIdentity
{
    public static string Machine { get; private set; } =
        Overridden ? Environment.GetEnvironmentVariable("ESGEE_MACHINE")! : DefaultName();

    /// <summary>ESGEE_MACHINE is set: the name is the harness's, and nothing
    /// may <see cref="Adopt"/> another.</summary>
    public static bool Overridden =>
        Environment.GetEnvironmentVariable("ESGEE_MACHINE") is { Length: > 0 };

    /// <summary>Take the name this machine's own esgee peer server answers
    /// to. On a Mac the resident is the Swift app, which names itself from
    /// NSProcessInfo.hostName ("blackbook"); .NET's MachineName there is
    /// gethostname(), which is whatever DHCP handed out ("Mac.attlocal.net"
    /// → "Mac"). The node's MCP server must call this machine what the rest
    /// of the mesh calls it, or refs and machine filters don't line up.</summary>
    public static void Adopt(string name)
    {
        if (!Overridden && !string.IsNullOrWhiteSpace(name)) Machine = name.Trim();
    }

    /// <summary>Environment.MachineName, except on macOS: there it is the
    /// DHCP-assigned hostname, while the Swift app's name comes from the
    /// Bonjour LocalHostName ("BlackBook" → hostName "blackbook.local" →
    /// "blackbook"). Used only until <see cref="Adopt"/> hears the resident
    /// itself; this is the best guess for when the app isn't running.</summary>
    private static string DefaultName()
    {
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                using var p = System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo("/usr/sbin/scutil", "--get LocalHostName")
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                    });
                var name = p?.StandardOutput.ReadToEnd().Trim();
                if (p is not null && p.WaitForExit(2000) && p.ExitCode == 0 && !string.IsNullOrEmpty(name))
                    return name.ToLowerInvariant();
            }
            catch { /* fall through to gethostname */ }
        }
        return Environment.MachineName;
    }
}
