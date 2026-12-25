using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace YomicDesktop.Interop;

internal static class NativeMethods
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_ROUND = 2;

    private const int SW_RESTORE = 9;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsIconic(IntPtr hWnd);

    public static void ActivateExistingWindow(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return;
        if (IsIconic(hWnd))
        {
            _ = ShowWindow(hWnd, SW_RESTORE);
        }
        _ = SetForegroundWindow(hWnd);
    }

    public static void ApplyWindowFrameTheme(Window window, bool useDarkMode)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        int darkValue = useDarkMode ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkValue, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref darkValue, sizeof(int));

        int cornerPreference = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPreference, sizeof(int));

        // COLORREF format is 0x00BBGGRR:
        // Light Ocean Border (#DFECF6 -> R=0xDF, G=0xEC, B=0xF6 -> 0x00F6ECDF)
        // Antigravity Dark Border (#222222 -> R=0x22, G=0x22, B=0x22 -> 0x00222222)
        int borderColorRef = useDarkMode ? 0x00222222 : 0x00F6ECDF;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColorRef, sizeof(int));
    }

    public static void AttachMinMaxInfoHook(Window window, Func<bool> isFullscreenProvider)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        HwndSource? source = HwndSource.FromHwnd(hwnd);
        if (source == null) return;

        source.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == WM_GETMINMAXINFO && lParam != IntPtr.Zero)
            {
                IntPtr monitor = MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST);
                if (monitor != IntPtr.Zero)
                {
                    var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    if (GetMonitorInfo(monitor, ref monitorInfo))
                    {
                        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                        RECT rcMonitor = monitorInfo.rcMonitor;
                        RECT target = isFullscreenProvider() ? rcMonitor : monitorInfo.rcWork;
                        mmi.ptMaxPosition.X = Math.Abs(target.Left - rcMonitor.Left);
                        mmi.ptMaxPosition.Y = Math.Abs(target.Top - rcMonitor.Top);
                        mmi.ptMaxSize.X = Math.Abs(target.Right - target.Left);
                        mmi.ptMaxSize.Y = Math.Abs(target.Bottom - target.Top);
                        Marshal.StructureToPtr(mmi, lParam, true);
                        handled = true;
                    }
                }
            }
            return IntPtr.Zero;
        });
    }
}
