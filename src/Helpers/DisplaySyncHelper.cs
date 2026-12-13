using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace RobinHood.Helpers;

public readonly record struct MonitorDisplayInfo(
    string DeviceName,
    int PhysicalWidth,
    int PhysicalHeight,
    int RefreshRateHz,
    Rect WorkAreaPx);

public static class DisplaySyncHelper
{
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int WM_GETMINMAXINFO = 0x0024;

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    public static int GetPrimaryRefreshRateHz()
    {
        try
        {
            var dm = new DEVMODEW { dmSize = (short)Marshal.SizeOf<DEVMODEW>() };
            if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) && dm.dmDisplayFrequency >= 30 && dm.dmDisplayFrequency <= 500)
                return dm.dmDisplayFrequency;
        }
        catch { }
        return 60;
    }

    public static void AttachBorderlessMaximizeHook(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var src = HwndSource.FromHwnd(hwnd);
            src?.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == WM_GETMINMAXINFO)
                {
                    // Handling this message replaces WPF's own handler, which is what normally enforces
                    // MinWidth/MinHeight; so the minimum track size must be supplied here as well.
                    ApplyMonitorMaxBounds(h, lParam, window);
                    handled = true;
                }
                return IntPtr.Zero;
            });
        }
        catch { }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private static void ApplyMonitorMaxBounds(IntPtr hwnd, IntPtr lParam, Window window)
    {
        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero) return;

        var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
        if (!GetMonitorInfoW(monitor, ref mi)) return;

        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        mmi.ptMaxPosition.X = Math.Abs(mi.rcWork.Left - mi.rcMonitor.Left);
        mmi.ptMaxPosition.Y = Math.Abs(mi.rcWork.Top - mi.rcMonitor.Top);
        mmi.ptMaxSize.X = Math.Abs(mi.rcWork.Right - mi.rcWork.Left);
        mmi.ptMaxSize.Y = Math.Abs(mi.rcWork.Bottom - mi.rcWork.Top);

        // Minimum size in physical pixels at the window's current DPI (per-monitor aware), never larger than
        // the monitor's work area so the whole window stays reachable on small screens.
        double scale = 1.0;
        try { uint dpi = GetDpiForWindow(hwnd); if (dpi > 0) scale = dpi / 96.0; } catch { }
        int minW = (int)Math.Ceiling((double.IsFinite(window.MinWidth) ? window.MinWidth : 0) * scale);
        int minH = (int)Math.Ceiling((double.IsFinite(window.MinHeight) ? window.MinHeight : 0) * scale);
        mmi.ptMinTrackSize.X = Math.Min(Math.Max(mmi.ptMinTrackSize.X, minW), mmi.ptMaxSize.X);
        mmi.ptMinTrackSize.Y = Math.Min(Math.Max(mmi.ptMinTrackSize.Y, minH), mmi.ptMaxSize.Y);
        Marshal.StructureToPtr(mmi, lParam, true);
    }

    public static MonitorDisplayInfo GetMonitorInfoForWindow(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
            {
                IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (hMon != IntPtr.Zero)
                {
                    var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
                    if (GetMonitorInfoW(hMon, ref mi))
                    {
                        var dm = new DEVMODEW { dmSize = (short)Marshal.SizeOf<DEVMODEW>() };
                        int w = mi.rcMonitor.Right - mi.rcMonitor.Left;
                        int h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                        int hz = 60;

                        if (EnumDisplaySettingsW(mi.szDevice, ENUM_CURRENT_SETTINGS, ref dm))
                        {
                            if (dm.dmPelsWidth > 0) w = dm.dmPelsWidth;
                            if (dm.dmPelsHeight > 0) h = dm.dmPelsHeight;
                            if (dm.dmDisplayFrequency >= 30 && dm.dmDisplayFrequency <= 500)
                                hz = dm.dmDisplayFrequency;
                        }

                        var workPx = new Rect(
                            mi.rcWork.Left,
                            mi.rcWork.Top,
                            Math.Max(1, mi.rcWork.Right - mi.rcWork.Left),
                            Math.Max(1, mi.rcWork.Bottom - mi.rcWork.Top));

                        return new MonitorDisplayInfo(mi.szDevice ?? "DISPLAY", w, h, hz, workPx);
                    }
                }
            }
        }
        catch { }

        int primaryHz = GetPrimaryRefreshRateHz();
        var dpi = VisualTreeHelper.GetDpi(window);
        var waDip = SystemParameters.WorkArea;
        var waPx = new Rect(
            waDip.Left * dpi.DpiScaleX,
            waDip.Top * dpi.DpiScaleY,
            waDip.Width * dpi.DpiScaleX,
            waDip.Height * dpi.DpiScaleY);
        return new MonitorDisplayInfo(
            "PRIMARY",
            (int)Math.Round(SystemParameters.PrimaryScreenWidth * dpi.DpiScaleX),
            (int)Math.Round(SystemParameters.PrimaryScreenHeight * dpi.DpiScaleY),
            primaryHz,
            waPx);
    }
}
