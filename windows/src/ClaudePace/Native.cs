using System.Runtime.InteropServices;

namespace ClaudePace;

/// <summary>The few Win32 calls WPF doesn't cover.</summary>
internal static class Native
{
    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_TRANSPARENT = 0x20;        // clicks pass through (on a layered window)
    public const long WS_EX_TOOLWINDOW = 0x80;         // keep out of Alt+Tab
    public const long WS_EX_NOACTIVATE = 0x08000000;   // don't steal focus from what you're typing in

    public const int VK_MENU = 0x12;                   // Alt
    public const int ATTACH_PARENT_PROCESS = -1;

    public const uint MONITOR_DEFAULTTONULL = 0;
    public const uint MONITOR_DEFAULTTONEAREST = 2;

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("kernel32.dll")]
    public static extern bool AttachConsole(int dwProcessId);

    public static bool AltDown() => (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;

    public static void AddExStyle(IntPtr hwnd, long flags) =>
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() | flags));

    public static void RemoveExStyle(IntPtr hwnd, long flags) =>
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & ~flags));

    /// <summary>Work area (screen minus taskbar), in pixels, of the monitor showing a window or the cursor.</summary>
    public static RECT WorkArea(IntPtr preferWindow)
    {
        var monitor = IntPtr.Zero;
        if (preferWindow != IntPtr.Zero) monitor = MonitorFromWindow(preferWindow, MONITOR_DEFAULTTONULL);
        if (monitor == IntPtr.Zero && GetCursorPos(out var cursor)) monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(monitor, ref info);
        return info.rcWork;
    }

    public static bool IsOnAnyMonitor(int x, int y) =>
        MonitorFromPoint(new POINT { X = x + 40, Y = y + 30 }, MONITOR_DEFAULTTONULL) != IntPtr.Zero;
}
