using System.Text;

namespace ObtainiumPC.Services.Download;

/// <summary>What the user asked for on a portable app: a Start Menu shortcut and/or CLI shims.</summary>
public sealed record PortableIntegrationOptions(bool StartMenuShortcut, bool PathShims);

/// <summary>
/// Phase 4.5: Windows integration for a portable app that was extracted to a folder. Creating the
/// shortcut, the shims and the PATH entry are Windows-only; each is behind a seam so the decisions
/// and the file layout stay testable, and so nothing runs on a machine that cannot do it.
/// </summary>
public static class PortableIntegrationService
{
    /// <summary>Test seam for writing a .lnk (the real writer uses WScript.Shell through COM).</summary>
    internal static Func<string, string, bool>? ShortcutWriter;

    /// <summary>Test seam for adding one directory to the user's PATH.</summary>
    internal static Func<string, bool>? UserPathEditor;

    /// Per-app opt-ins, stored in the app's additional settings like every other per-app option.
    public const string StartMenuShortcutKey = "portableStartMenuShortcut";
    public const string ShimsKey = "portableCliShims";

    public static string StartMenuFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "Windows", "Start Menu", "Programs", "Obtainium-PC");

    public static string ShimsFolder(string obtainiumRoot) => Path.Combine(obtainiumRoot, "shims");

    /// <summary>Obtainium root the extracted apps live in (C:\Obtainium by default).</summary>
    public static string RootFor(string extractedFolder)
    {
        try
        {
            var parent = Directory.GetParent(extractedFolder);
            return parent?.FullName ?? extractedFolder;
        }
        catch { return extractedFolder; }
    }

    public static string ShortcutPath(string displayName)
        => Path.Combine(StartMenuFolder, SafeName(displayName) + ".lnk");

    /// <summary>A file name Windows accepts, so a display name like "Tool: Pro" cannot break the path.</summary>
    public static string SafeName(string name)
    {
        var safe = new StringBuilder();
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var c in (name ?? string.Empty).Trim())
            safe.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        var value = safe.ToString().TrimEnd('.', ' ');
        return value.Length == 0 ? "app" : value;
    }

    /// <summary>The program a shortcut or shim should point at: the only exe, else the one named like the app.</summary>
    public static string? PrimaryExecutable(string folder, string? displayName)
    {
        try
        {
            if (!Directory.Exists(folder)) return null;
            var exes = Directory.GetFiles(folder, "*.exe", SearchOption.TopDirectoryOnly);
            if (exes.Length == 0)
                exes = Directory.GetFiles(folder, "*.exe", SearchOption.AllDirectories);
            if (exes.Length == 0) return null;
            if (exes.Length == 1) return exes[0];
            if (!string.IsNullOrWhiteSpace(displayName))
            {
                var wanted = SafeName(displayName);
                var named = exes.FirstOrDefault(e =>
                    string.Equals(Path.GetFileNameWithoutExtension(e), wanted, StringComparison.OrdinalIgnoreCase));
                if (named != null) return named;
            }
            // Otherwise the shallowest one: a launcher at the top of the folder beats a helper deep inside.
            // Ties are broken by name so the same folder always yields the same program.
            return exes
                .OrderBy(e => e.Count(c => c == Path.DirectorySeparatorChar))
                .ThenBy(e => e, StringComparer.OrdinalIgnoreCase)
                .First();
        }
        catch { return null; }
    }

    /// <summary>The command-line tools of the app: every exe except the primary one.</summary>
    public static IReadOnlyList<string> CliExecutables(string folder, string? primaryExecutable)
    {
        try
        {
            if (!Directory.Exists(folder)) return Array.Empty<string>();
            return Directory.GetFiles(folder, "*.exe", SearchOption.AllDirectories)
                .Where(e => primaryExecutable == null || !string.Equals(e, primaryExecutable, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch { return Array.Empty<string>(); }
    }

    public static bool CreateStartMenuShortcut(string displayName, string executable)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var link = ShortcutPath(displayName);
            Directory.CreateDirectory(StartMenuFolder);
            var written = ShortcutWriter != null
                ? ShortcutWriter(link, executable)
                : WriteShortcutWithShell(link, executable);
            if (written) Logging.AppLogger.Info($"Start Menu shortcut created for {displayName}: {link}");
            return written;
        }
        catch (Exception ex)
        {
            Logging.AppLogger.Warn("Could not create the Start Menu shortcut", ex);
            return false;
        }
    }

    public static void RemoveStartMenuShortcut(string displayName)
    {
        try
        {
            var link = ShortcutPath(displayName);
            if (File.Exists(link)) File.Delete(link);
        }
        catch (Exception ex) { Logging.AppLogger.Warn("Could not remove the Start Menu shortcut", ex); }
    }

    /// <summary>Writes .cmd shims for the app's command-line tools; returns the shim paths written.</summary>
    public static IReadOnlyList<string> CreateShims(string shimsFolder, string executableFolder, IEnumerable<string> executables)
    {
        var written = new List<string>();
        if (!OperatingSystem.IsWindows()) return written;
        try
        {
            Directory.CreateDirectory(shimsFolder);
            foreach (var exe in executables)
            {
                var name = Path.GetFileNameWithoutExtension(exe);
                if (string.IsNullOrWhiteSpace(name)) continue;
                var shim = Path.Combine(shimsFolder, name + ".cmd");
                var target = Path.Combine(executableFolder, Path.GetFileName(exe));
                File.WriteAllText(shim, "@echo off\r\n\"" + target + "\" %*\r\n");
                written.Add(shim);
            }
        }
        catch (Exception ex) { Logging.AppLogger.Warn("Could not write CLI shims", ex); }
        return written;
    }

    public static bool AddToUserPath(string folder)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            if (UserPathEditor != null) return UserPathEditor(folder);
            return WindowsUserPath.Add(folder);
        }
        catch (Exception ex)
        {
            Logging.AppLogger.Warn("Could not add the shims folder to PATH", ex);
            return false;
        }
    }

    public static void RemoveFromUserPath(string folder)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { WindowsUserPath.Remove(folder); }
        catch (Exception ex) { Logging.AppLogger.Warn("Could not remove the shims folder from PATH", ex); }
    }

    /// <summary>
    /// Removes everything this app added to Windows: its Start Menu shortcut, its shims and, when
    /// no other app uses it, the shims folder entry in PATH. The extracted files are left to the caller.
    /// </summary>
    public static void RemoveIntegration(string displayName, string extractedFolder)
    {
        RemoveStartMenuShortcut(displayName);
        try
        {
            var shims = ShimsFolder(RootFor(extractedFolder));
            if (Directory.Exists(shims))
            {
                var remaining = Directory.GetFiles(shims, "*.cmd");
                if (remaining.Length == 0)
                {
                    Directory.Delete(shims, true);
                    RemoveFromUserPath(shims);
                }
            }
        }
        catch (Exception ex) { Logging.AppLogger.Warn("Could not remove the CLI shims", ex); }
    }

    private static bool WriteShortcutWithShell(string linkPath, string executable)
    {
        // WScript.Shell is the only shortcut writer available without extra packages.
        var type = Type.GetTypeFromProgID("WScript.Shell");
        if (type == null) return false;
        dynamic? shell = null;
        try
        {
            shell = Activator.CreateInstance(type);
            if (shell == null) return false;
            var shortcut = shell.CreateShortcut(linkPath);
            shortcut.TargetPath = executable;
            shortcut.WorkingDirectory = Path.GetDirectoryName(executable) ?? string.Empty;
            shortcut.IconLocation = executable + ",0";
            shortcut.Save();
            return File.Exists(linkPath);
        }
        finally
        {
            if (shell != null && System.Runtime.InteropServices.Marshal.IsComObject(shell))
                System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
        }
    }
}

/// <summary>The user's PATH (HKCU\Environment), read and written as a semicolon list.</summary>
internal static class WindowsUserPath
{
    private const string KeyPath = @"Environment";
    private const string ValueName = "Path";

    public static bool Add(string folder)
    {
        var current = Read();
        if (Contains(current, folder)) return true;
        Write(string.IsNullOrEmpty(current) ? folder : current.TrimEnd(';') + ";" + folder);
        return true;
    }

    public static void Remove(string folder)
    {
        var current = Read();
        if (!Contains(current, folder)) return;
        var kept = current.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !string.Equals(p.Trim(), folder.Trim(), StringComparison.OrdinalIgnoreCase));
        Write(string.Join(";", kept));
    }

    public static bool Contains(string pathValue, string folder)
        => pathValue.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Any(p => string.Equals(p.Trim(), folder.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string Read()
    {
        if (!OperatingSystem.IsWindows()) return string.Empty;
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue(ValueName) as string ?? string.Empty;
    }

    private static void Write(string value)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(KeyPath);
        key?.SetValue(ValueName, value, Microsoft.Win32.RegistryValueKind.ExpandString);
        // Let running shells pick the change up (best effort).
        try { Native.EnvironmentBroadcast.Win32Broadcast(); } catch { }
    }
}
