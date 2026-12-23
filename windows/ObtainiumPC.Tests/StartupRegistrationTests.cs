using ObtainiumPC.Services.Settings;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 4.9: the sign-in entry is a Run value pointing at the app with --minimized.
/// Only the pure parts are pinned here; the registry write itself is Windows-only.
public class StartupRegistrationTests
{
    [Fact]
    public void The_command_quotes_the_exe_and_asks_for_minimized()
    {
        Assert.Equal("\"C:\\Program Files\\ObtainiumPC\\ObtainiumPC.exe\" --minimized",
            StartupRegistration.BuildCommand(@"C:\Program Files\ObtainiumPC\ObtainiumPC.exe"));
    }

    [Theory]
    [InlineData(new[] { "ObtainiumPC.exe", "--minimized" }, true)]
    [InlineData(new[] { "ObtainiumPC.exe", "--MINIMIZED" }, true)]
    [InlineData(new[] { "ObtainiumPC.exe" }, false)]
    [InlineData(new[] { "obtainium://add/https://example.com/app" }, false)]
    public void Only_the_switch_means_started_minimized(string[] arguments, bool expected)
        => Assert.Equal(expected, StartupRegistration.StartedMinimized(arguments));

    [Fact]
    public void The_run_key_is_the_per_user_one()
        => Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Run", StartupRegistration.RunKeyPath);

    [Fact]
    public void Nothing_is_registered_or_thrown_off_windows()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Null(StartupRegistration.CurrentValue());
        Assert.False(StartupRegistration.IsEnabled());
        Assert.False(StartupRegistration.Enable(@"C:\x\ObtainiumPC.exe"));
        StartupRegistration.Disable();
        Assert.False(StartupRegistration.IsEnabled());
    }
}
