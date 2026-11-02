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
    public static string Machine { get; } =
        Environment.GetEnvironmentVariable("ESGEE_MACHINE") is { Length: > 0 } overridden
            ? overridden
            : Environment.MachineName;
}
