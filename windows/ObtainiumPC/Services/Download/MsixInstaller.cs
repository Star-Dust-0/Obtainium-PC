namespace ObtainiumPC.Services.Download;

/// <summary>
/// Silent MSIX/AppX install through the package manager, so the package does not open the
/// App Installer UI. Only reached when the user opted into silent installs for this app.
/// </summary>
public static class MsixInstaller
{
    /// <summary>Test seam: replaces the package-manager call.</summary>
    internal static Func<string, Task<bool>>? InstallOverride;

    public static async Task<bool> InstallAsync(string path)
    {
        if (InstallOverride != null) return await InstallOverride(path).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var packageUri = new Uri(Path.GetFullPath(path));
            var manager = new Windows.Management.Deployment.PackageManager();
            var operation = manager.AddPackageAsync(packageUri, null, Windows.Management.Deployment.DeploymentOptions.None);
            operation.Progress = (_, progress) =>
                Logging.AppLogger.Info($"MSIX install {Path.GetFileName(path)}: {progress.percentage}%");
            var result = await operation;
            Logging.AppLogger.Info($"MSIX install {Path.GetFileName(path)} finished: {result.ExtendedErrorCode?.Message ?? "ok"}");
            return true;
        }
        catch (Exception ex)
        {
            Logging.AppLogger.Warn("MSIX silent install failed; the package can still be opened by hand", ex);
            return false;
        }
    }
}
