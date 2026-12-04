using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RobinHood.Helpers;

public sealed class TrayIconHelper : IDisposable
{
    private const int WM_USER = 0x0400;
    private const int WM_TRAYICON = WM_USER + 101;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_SETICON = 0x0080;

    private const int ICON_SMALL = 0;
    private const int ICON_BIG = 1;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private readonly Window _window;
    private readonly Action _onRestore;
    private readonly IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private NOTIFYICONDATA _nid;
    private IntPtr _smallIconHandle = IntPtr.Zero;
    private IntPtr _largeIconHandle = IntPtr.Zero;
    private bool _isAdded;

    public TrayIconHelper(Window window, string tooltip, Action onRestore)
    {
        _window = window;
        _onRestore = onRestore;

        var helper = new WindowInteropHelper(_window);
        _hwnd = helper.Handle;
        if (_hwnd == IntPtr.Zero)
            _hwnd = helper.EnsureHandle();

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        LoadExeIcons();
        BindHandlesToWindow();

        IntPtr trayIcon = _smallIconHandle != IntPtr.Zero
            ? _smallIconHandle
            : (_largeIconHandle != IntPtr.Zero ? _largeIconHandle : LoadIconW(IntPtr.Zero, new IntPtr(32512)));

        _nid = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = trayIcon,
            szTip = tooltip.Length > 127 ? tooltip.Substring(0, 127) : tooltip
        };
    }

    public void ApplyIconFromFile(string icoFilePath)
    {
        if (string.IsNullOrWhiteSpace(icoFilePath) || !File.Exists(icoFilePath))
            return;

        try
        {
            IntPtr newSmall = LoadImageW(IntPtr.Zero, icoFilePath, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
            IntPtr newLarge = LoadImageW(IntPtr.Zero, icoFilePath, IMAGE_ICON, 48, 48, LR_LOADFROMFILE);

            if (newSmall == IntPtr.Zero && newLarge == IntPtr.Zero)
                return;

            IntPtr oldSmall = _smallIconHandle;
            IntPtr oldLarge = _largeIconHandle;

            _smallIconHandle = newSmall != IntPtr.Zero ? newSmall : newLarge;
            _largeIconHandle = newLarge != IntPtr.Zero ? newLarge : newSmall;

            BindHandlesToWindow();

            _nid.hIcon = _smallIconHandle != IntPtr.Zero
                ? _smallIconHandle
                : LoadIconW(IntPtr.Zero, new IntPtr(32512));

            if (_isAdded)
                Shell_NotifyIconW(NIM_MODIFY, ref _nid);

            if (oldSmall != IntPtr.Zero && oldSmall != _smallIconHandle && oldSmall != _largeIconHandle)
                DestroyIcon(oldSmall);
            if (oldLarge != IntPtr.Zero && oldLarge != oldSmall && oldLarge != _smallIconHandle && oldLarge != _largeIconHandle)
                DestroyIcon(oldLarge);
        }
        catch { }
    }

    public void Show()
    {
        if (_isAdded) return;
        _isAdded = Shell_NotifyIconW(NIM_ADD, ref _nid);
    }

    public void Hide()
    {
        if (!_isAdded) return;
        Shell_NotifyIconW(NIM_DELETE, ref _nid);
        _isAdded = false;
    }

    private void BindHandlesToWindow()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (_smallIconHandle != IntPtr.Zero)
            SendMessageW(_hwnd, WM_SETICON, new IntPtr(ICON_SMALL), _smallIconHandle);
        if (_largeIconHandle != IntPtr.Zero)
            SendMessageW(_hwnd, WM_SETICON, new IntPtr(ICON_BIG), _largeIconHandle);
    }

    private void LoadExeIcons()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                uint count = ExtractIconExW(exePath, 0, out IntPtr hLarge, out IntPtr hSmall, 1);
                if (count > 0)
                {
                    _largeIconHandle = hLarge;
                    _smallIconHandle = hSmall;
                }
            }
        }
        catch { }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAYICON)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg == WM_LBUTTONDBLCLK || mouseMsg == WM_LBUTTONUP || mouseMsg == WM_RBUTTONUP)
            {
                _onRestore();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Hide();
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
        if (_smallIconHandle != IntPtr.Zero)
        {
            IntPtr s = _smallIconHandle;
            _smallIconHandle = IntPtr.Zero;
            if (s != _largeIconHandle)
                DestroyIcon(s);
        }
        if (_largeIconHandle != IntPtr.Zero)
        {
            DestroyIcon(_largeIconHandle);
            _largeIconHandle = IntPtr.Zero;
        }
    }
}
