using System.IO;
using Microsoft.Win32;

namespace Esgee;

/// <summary>
/// esgee in the Windows shell: an "esgee ▸" submenu on the desktop and folder
/// backgrounds (Capture region / screen / last / timed, Record, Open archive),
/// plus Start-menu action shortcuts — "Capture region" is then a Start search
/// away, and a mouse-software button (Logi Options+ "open application") can
/// launch one even when Remote Desktop owns the keyboard. Every entry runs
/// `esgee --capture …`, a one-line message to the resident.
/// </summary>
/// <remarks>
/// Per-user (HKCU\Software\Classes), no admin. On Windows 11 the entries live
/// under "Show more options" (Shift+F10 / Shift+right-click): the new top-level
/// menu requires package identity, i.e. a signed sparse package, and esgee's
/// binaries are unsigned (NOTES.md "Known gaps").
/// </remarks>
public static class ShellMenu
{
    private static readonly string[] Roots =
    [
        @"Software\Classes\DesktopBackground\Shell\esgee",
        @"Software\Classes\Directory\Background\shell\esgee",
    ];

    // "--via menu" / "--via start" name the caller in the capture's trigger
    // line ("capture: region via command (menu)"), so a right-click or a
    // mouse-button binding is told apart from a script running --capture.
    private static readonly (string Key, string Label, string Args, bool SeparatorBefore)[] Verbs =
    [
        ("01region", "Capture region", "--capture region", false),
        ("02screen", "Capture screen", "--capture screen", false),
        ("03last", "Repeat last region", "--capture last", false),
        ("04timer", "Timed capture", "--capture timer", false),
        ("05record", "Record / stop recording", "--record", true),
        ("06archive", "Open archive", "--archive", true),
    ];

    private static string MenuArgs(string args) => args == "--archive" ? args : $"{args} --via menu";
    private static string StartArgs(string args) => $"{args} --via start";

    /// <summary>True when the registered entries point at another exe or
    /// predate the caller tag — re-registering is idempotent.</summary>
    public static bool NeedsRefresh(string exe)
    {
        using var key = Registry.CurrentUser.OpenSubKey($@"{Roots[0]}\shell\{Verbs[0].Key}\command");
        return key?.GetValue(null) as string != $"\"{exe}\" {MenuArgs(Verbs[0].Args)}";
    }

    private static string ShortcutDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), "esgee");

    /// <summary>True when the menu is registered (for the tray checkmark).</summary>
    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Roots[0]);
            return key is not null;
        }
    }

    /// <summary>The exe the registered entries point at, or null.</summary>
    public static string? RegisteredExe
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{Roots[0]}\shell\{Verbs[0].Key}\command");
            var cmd = key?.GetValue(null) as string;
            if (cmd is null || !cmd.StartsWith('"')) return null;
            var end = cmd.IndexOf('"', 1);
            return end > 1 ? cmd[1..end] : null;
        }
    }

    public static void Set(bool enabled, string exe)
    {
        try
        {
            if (enabled) Register(exe);
            else Remove();
        }
        catch (Exception ex)
        {
            Log.Error($"shell menu: {(enabled ? "register" : "remove")} failed: {ex.Message}");
        }
    }

    private static void Register(string exe)
    {
        foreach (var root in Roots)
        {
            Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
            using var menu = Registry.CurrentUser.CreateSubKey(root);
            menu.SetValue("MUIVerb", "esgee");
            menu.SetValue("Icon", $"\"{exe}\",0");
            menu.SetValue("SubCommands", ""); // cascading submenu from the shell\ subkey below

            foreach (var (key, label, args, separatorBefore) in Verbs)
            {
                using var verb = menu.CreateSubKey($@"shell\{key}");
                verb.SetValue("MUIVerb", label);
                if (separatorBefore) verb.SetValue("CommandFlags", 0x20, RegistryValueKind.DWord); // ECF_SEPARATORBEFORE
                using var command = verb.CreateSubKey("command");
                command.SetValue(null, $"\"{exe}\" {MenuArgs(args)}");
            }
        }

        WriteShortcuts(exe);
        Log.Info($"shell menu: registered for {exe}");
    }

    private static void Remove()
    {
        foreach (var root in Roots)
            Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
        if (Directory.Exists(ShortcutDir)) Directory.Delete(ShortcutDir, recursive: true);
        Log.Info("shell menu: removed");
    }

    /// <summary>Start-menu actions: searchable ("capture region" ↵), pinnable,
    /// and launchable by mouse software that can open an app but can't pass
    /// arguments.</summary>
    private static void WriteShortcuts(string exe)
    {
        Directory.CreateDirectory(ShortcutDir);
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
                        ?? throw new InvalidOperationException("WScript.Shell unavailable");
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            foreach (var (_, label, args, _) in Verbs.Where(v => v.Args.StartsWith("--capture") || v.Args == "--record"))
            {
                var name = label.Replace(" / stop recording", "");
                dynamic link = shell.CreateShortcut(Path.Combine(ShortcutDir, $"esgee {name}.lnk"));
                link.TargetPath = exe;
                link.Arguments = StartArgs(args);
                link.IconLocation = $"{exe},0";
                link.Description = $"esgee: {label}";
                link.Save();
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }
}
