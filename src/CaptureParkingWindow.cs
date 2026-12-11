using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SpireDuel;

internal sealed class CaptureParkingWindow : IDisposable
{
    private const uint PopupStyle = 0x80000000;
    private const uint ToolWindowAndNoActivate = 0x08000080;
    private const int VirtualScreenX = 76;
    private const int VirtualScreenY = 77;
    private const int VirtualScreenWidth = 78;
    private const int VirtualScreenHeight = 79;
    private const uint Owner = 4;
    internal IntPtr Handle { get; private set; }

    internal CaptureParkingWindow()
    {
        // Keep the AI game's startup window outside the player window from its first frame.
        int x = GetSystemMetrics(VirtualScreenX) - 64;
        int y = GetSystemMetrics(VirtualScreenY) - 64;
        Handle = CreateWindowEx(ToolWindowAndNoActivate, "STATIC", "", PopupStyle,
            x, y, 1, 1, IntPtr.Zero, IntPtr.Zero,
            GetModuleHandle(null), IntPtr.Zero);
        if (Handle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "숨김 AI 렌더링 창을 만들 수 없습니다.");
    }

    internal static bool IsVisible(IntPtr window) => IsWindowVisible(window);

    internal bool HasVisiblePopupOnDesktop()
    {
        int left = GetSystemMetrics(VirtualScreenX);
        int top = GetSystemMetrics(VirtualScreenY);
        int right = left + GetSystemMetrics(VirtualScreenWidth);
        int bottom = top + GetSystemMetrics(VirtualScreenHeight);
        bool visible = false;
        EnumWindows((window, _) =>
        {
            if (GetWindow(window, Owner) != Handle || !IsWindowVisible(window) || !GetWindowRect(window, out Rect bounds))
                return true;
            visible = bounds.Right > left && bounds.Left < right && bounds.Bottom > top && bounds.Top < bottom;
            return !visible;
        }, IntPtr.Zero);
        return visible;
    }

    public void Dispose()
    {
        if (Handle == IntPtr.Zero) return;
        DestroyWindow(Handle);
        Handle = IntPtr.Zero;
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint extendedStyle, string windowClass, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect bounds);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool WindowCallback(IntPtr window, IntPtr data);
}
