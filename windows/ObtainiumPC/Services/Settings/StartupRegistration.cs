using Microsoft.Win32;

namespace ObtainiumPC.Services.Settings;

/// <summary>
/// Phase 4.9: the Windows sign-in entry for "start with Windows, minimized to the tray".
/// The entry is HKCU\...\Run, so it is per user and needs no elevation.
/// </summary>
public static class StartupRegistration
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "ObtainiumPC";
    public const string MinimizedArgument = "--minimized";

    /// <summary>The command line written to the Run key.</summary>
    public static string BuildCommand(string executablePath)
        => "\"" + executablePath + "\" " + MinimizedArgument;

    /// <summary>True when the current launch came from the sign-in entry.</summary>
    public static bool StartedMinimized(IEnumerable<string> arguments)
        => arguments.Any(a => string.Equals(a, MinimizedArgument, StringComparison.OrdinalIgnoreCase));

    public static string? CurrentValue()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(ValueName) as string;
        }
        catch (Exception ex)
        {
            Logging.AppLogger.Warn("Could not read the startup entry", ex);
            return null;
        }
    }

    public static bool IsEnabled() => !string.IsNullOrWhiteSpace(CurrentValue());

    public static bool Enable(string executablePath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            key?.SetValue(ValueName, BuildCommand(executablePath), RegistryValueKind.String);
            Logging.AppLogger.Info("Start with Windows enabled: " + BuildCommand(executablePath));
            return true;
        }
        catch (Exception ex)
        {
            Logging.AppLogger.Warn("Could not enable start with Windows", ex);
            return false;
        }
    }

    public static void Disable()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key?.GetValue(ValueName) != null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                Logging.AppLogger.Info("Start with Windows disabled");
            }
        }
        catch (Exception ex)
        {
            Logging.AppLogger.Warn("Could not disable start with Windows", ex);
        }
    }

    /// <summary>The executable the Run entry should point at (the app itself).</summary>
    public static string ExecutablePath()
    {
        var path = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(path)) return path;
        return Path.Combine(AppContext.BaseDirectory, "ObtainiumPC.exe");
    }
}
