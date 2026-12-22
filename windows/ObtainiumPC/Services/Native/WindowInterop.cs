using System;
using System.Runtime.InteropServices;

namespace ObtainiumPC.Services.Native;

/// <summary>
/// 32-bit-safe window style accessors. user32.dll exports GetWindowLongPtrW/SetWindowLongPtrW only
/// in its 64-bit build; on win-x86 those entry points do not exist and a direct P/Invoke throws
/// EntryPointNotFoundException. Every caller that only needs the extended style goes through here,
/// so the same binary works on x86, x64 and arm64.
/// </summary>
internal static class WindowInterop
{
    private const int GWL_EXSTYLE = -20;

    /// True on the 64-bit entry points (x64/arm64); false on win-x86.
    public static bool UsesWideEntryPoints => IntPtr.Size == 8;

    public static IntPtr GetWindowLongPtr(IntPtr hwnd, int index) =>
        UsesWideEntryPoints ? GetWindowLongPtrW(hwnd, index) : new IntPtr(GetWindowLongW(hwnd, index));

    public static IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value) =>
        UsesWideEntryPoints
            ? SetWindowLongPtrW(hwnd, index, value)
            : new IntPtr(SetWindowLongW(hwnd, index, value.ToInt32()));

    public static long GetExtendedStyle(IntPtr hwnd) => GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();

    /// Adds style bits, keeping the ones already set.
    public static void AddExtendedStyle(IntPtr hwnd, long flags) =>
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(GetExtendedStyle(hwnd) | flags));

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);
}
