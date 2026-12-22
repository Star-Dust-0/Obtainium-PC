using System.Runtime.InteropServices;

namespace ObtainiumPC.Services.Native;

/// <summary>Tells Explorer that the environment block changed, so a new shell sees the new PATH.</summary>
internal static class EnvironmentBroadcast
{
    private static readonly IntPtr HwndBroadcast = new(0xffff);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

    public static void Win32Broadcast()
    {
        if (!OperatingSystem.IsWindows()) return;
        const uint WmSettingChange = 0x001A;
        const uint SmtoAbortIfHung = 0x0002;
        SendMessageTimeout(HwndBroadcast, WmSettingChange, IntPtr.Zero, "Environment", SmtoAbortIfHung, 1000, out _);
    }
}
