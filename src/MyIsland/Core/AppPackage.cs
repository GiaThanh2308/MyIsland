using System.Runtime.InteropServices;

namespace MyIsland.Core;

/// <summary>
/// Packaged build support when MyIsland.exe runs with MSIX package identity (src/MyIsland/Packaging).
/// </summary>
public static class AppPackage
{
    /// <summary>Must match the windows.startupTask TaskId in Packaging/AppxManifest.xml.</summary>
    public const string StartupTaskId = "MyIslandStartup";

    public static readonly bool IsPackaged = Detect();

    /// <summary>
    /// The path other programs use to run MyIsland (agent hooks). Inside a package that is the myisland.exe execution alias.
    /// </summary>
    public static string CommandPath => IsPackaged
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "myisland.exe")
        : Environment.ProcessPath!;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetCurrentPackageFullName(ref int length, char[]? name);

    static bool Detect()
    {
        try
        {
            var length = 0;
            // ERROR_INSUFFICIENT_BUFFER (122): there is a package name to return. APPMODEL_ERROR_NO_PACKAGE (15700): unpackaged.
            return GetCurrentPackageFullName(ref length, null) == 122;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return false; }
    }
}
