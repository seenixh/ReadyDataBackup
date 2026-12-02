using System.Runtime.InteropServices;

namespace ReadyDataBackup.Companion;

/// <summary>
/// The identity package that puts "Back up with Ready Data Backup" in Windows 11's short right-click menu
/// (src\ReadyDataBackup.ShellMenu; registered by the installer). Without it the entry is only in the classic menu.
/// </summary>
public static class MenuPackage
{
    /// <summary>Package name + hash of its (unsigned) publisher, as Windows reports it.</summary>
    public const string FamilyName = "ReadyDataBackup.Companion_jcgv6x16tv5nc";

    public static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>True when the package is registered for the signed-in user.</summary>
    public static bool IsRegistered()
    {
        try
        {
            uint count = 0, bufferLength = 0;
            var result = GetPackagesByPackageFamily(FamilyName, ref count, IntPtr.Zero, ref bufferLength, IntPtr.Zero);
            return (result == 0 || result == ErrorInsufficientBuffer) && count > 0;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    /// <summary>The classic entries the installer adds (HKLM). The drive entry stays: the package can't cover drives.</summary>
    private static readonly string[] ClassicVerbs =
    [
        @"Software\Classes\*\shell\ReadyDataBackupCompanion",
        @"Software\Classes\Directory\shell\ReadyDataBackupCompanion",
        @"Software\Classes\Directory\Background\shell\ReadyDataBackupCompanion",
    ];

    /// <summary>
    /// With the package registered, Windows also lists its entry under "Show more options", next to the classic one.
    /// Hides the classic one for this user (LegacyDisable in HKCU, which covers the installer's HKLM entry) and
    /// shows it again when the package isn't registered for this user. Run at every start.
    /// </summary>
    public static void SyncClassicMenu()
    {
        try
        {
            if (IsWindows11 && IsRegistered()) HideClassicMenu();
            else RestoreClassicMenu();
        }
        catch (Exception ex)
        {
            Log.Write("Right-click menu: " + ex.Message);
        }
    }

    private static void HideClassicMenu()
    {
        foreach (var path in ClassicVerbs)
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(path);
            if (key.GetValue("LegacyDisable") == null) key.SetValue("LegacyDisable", "");
        }
    }

    /// <summary>Removes this user's LegacyDisable overrides (and the keys, when nothing else is in them).</summary>
    public static void RestoreClassicMenu()
    {
        foreach (var path in ClassicVerbs)
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path, writable: true))
            {
                if (key == null) continue;
                key.DeleteValue("LegacyDisable", throwOnMissingValue: false);
                if (key.ValueCount > 0 || key.SubKeyCount > 0) continue;
            }
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
        }
    }

    private const int ErrorInsufficientBuffer = 122;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackagesByPackageFamily(string packageFamilyName, ref uint count, IntPtr packageFullNames, ref uint bufferLength, IntPtr buffer);
}
