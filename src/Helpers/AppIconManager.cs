using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace RobinHood.Helpers;

public static class AppIconManager
{
    public const string IconGreen = "green";
    public const string IconDark = "dark";
    public const string IconRed = "red";

    private const string UninstallSubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{E4C8A19D-72F3-4B61-9A25-3F8B6D10C472}_is1";

    private const int SHCNE_UPDATEITEM = 0x00002000;
    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const uint SHCNF_IDLIST = 0x0000;
    private const uint SHCNF_PATHW = 0x0005;

    [DllImport("shell32.dll", EntryPoint = "SHChangeNotify", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotifyPath(int wEventId, uint uFlags, string? dwItem1, IntPtr dwItem2);

    [DllImport("shell32.dll", EntryPoint = "SHChangeNotify")]
    private static extern void SHChangeNotifyGlobal(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    public static string NormalizeIconKey(string? raw)
    {
        if (string.Equals(raw?.Trim(), IconDark, StringComparison.OrdinalIgnoreCase))
            return IconDark;
        if (string.Equals(raw?.Trim(), IconRed, StringComparison.OrdinalIgnoreCase))
            return IconRed;
        return IconGreen;
    }

    public static string GetPackPngUri(string iconKey) => NormalizeIconKey(iconKey) switch
    {
        IconDark => "pack://application:,,,/Assets/RobinHoodDark.png",
        IconRed => "pack://application:,,,/Assets/RobinHoodRed.png",
        _ => "pack://application:,,,/Assets/RobinHood.png"
    };

    public static string GetPackIcoUri(string iconKey) => NormalizeIconKey(iconKey) switch
    {
        IconDark => "pack://application:,,,/Assets/RobinHoodDark.ico",
        IconRed => "pack://application:,,,/Assets/RobinHoodRed.ico",
        _ => "pack://application:,,,/Assets/RobinHood.ico"
    };

    public static void ApplyInAppLogoResource(string iconKey)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(GetPackPngUri(iconKey), UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();

            Application.Current.Resources["AppLogoImageSource"] = bmp;
        }
        catch { }
    }

    public static string? EnsureCachedIcoFile(string iconKey)
    {
        try
        {
            string normalized = NormalizeIconKey(iconKey);
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string iconsDir = Path.Combine(localApp, "RobinHood", "Icons");
            Directory.CreateDirectory(iconsDir);

            // Clean up legacy versioned icon cache files if present
            try
            {
                foreach (string oldFile in Directory.GetFiles(iconsDir, "robinhood_*_v1*.ico"))
                {
                    try { File.Delete(oldFile); } catch { }
                }
            }
            catch { }

            string fileName = normalized switch
            {
                IconDark => "robinhood_dark.ico",
                IconRed => "robinhood_red.ico",
                _ => "robinhood_green.ico"
            };
            string destPath = Path.Combine(iconsDir, fileName);

            var streamInfo = Application.GetResourceStream(new Uri(GetPackIcoUri(normalized), UriKind.Absolute));
            if (streamInfo == null) return File.Exists(destPath) ? destPath : null;

            using var src = streamInfo.Stream;
            if (!File.Exists(destPath) || new FileInfo(destPath).Length != src.Length)
            {
                string tmp = destPath + ".tmp";
                using (var fs = File.Create(tmp))
                    src.CopyTo(fs);
                File.Move(tmp, destPath, overwrite: true);
            }
            return destPath;
        }
        catch
        {
            return null;
        }
    }

    public static void ApplyCompleteAppIcon(Window window, TrayIconHelper? trayIcon, string iconKey, bool updateSystemTouchpoints)
    {
        string normalized = NormalizeIconKey(iconKey);

        // 1. Update in-app DynamicResource logos everywhere (Title bar, Home hero, Library fallbacks)
        ApplyInAppLogoResource(normalized);

        // 2. Update WPF Window.Icon
        try
        {
            window.Icon = BitmapFrame.Create(new Uri(GetPackIcoUri(normalized), UriKind.Absolute));
        }
        catch { }

        // 3. Extract native .ico to %LocalAppData%\RobinHood\Icons and update Win32 Taskbar, Alt+Tab & System Tray
        string? cachedIco = EnsureCachedIcoFile(normalized);
        if (!string.IsNullOrEmpty(cachedIco))
        {
            trayIcon?.ApplyIconFromFile(cachedIco);

            // 4. Sync ALL Windows user-facing shortcuts (Desktop, Start Menu, Pinned Taskbar) + Installed Apps DisplayIcon on STA thread
            if (updateSystemTouchpoints)
            {
                string currentExe = Environment.ProcessPath ?? string.Empty;
                var staThread = new Thread(() => SyncAllWindowsTouchpoints(cachedIco, currentExe))
                {
                    IsBackground = true
                };
                staThread.SetApartmentState(ApartmentState.STA);
                staThread.Start();
            }
        }
    }

    private static void SyncAllWindowsTouchpoints(string icoPath, string currentExePath)
    {
        bool updatedAny = false;

        // A. Update Windows Installed Apps (Apps & Features / Control Panel) DisplayIcon
        updatedAny |= TryUpdateInstalledAppsDisplayIcon(icoPath);

        // B. Discover and update ALL .lnk shortcuts pointing to RobinHood.exe across Desktop, Start Menu, and Pinned Taskbar
        try
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string commonDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            string startPrograms = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            string pinnedTaskbar = Path.Combine(roaming, @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
            string implicitPinned = Path.Combine(roaming, @"Microsoft\Internet Explorer\Quick Launch\User Pinned\ImplicitAppShortcuts");

            var scanRoots = new (string Dir, bool Recursive)[]
            {
                (desktop, false),
                (commonDesktop, false),
                (startPrograms, true),
                (pinnedTaskbar, false),
                (implicitPinned, true)
            };

            var seenLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (dir, recursive) in scanRoots)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

                foreach (string lnkPath in SafeEnumerateLinks(dir, recursive))
                {
                    if (!seenLinks.Add(lnkPath)) continue;
                    if (TryUpdateMatchingShortcut(lnkPath, icoPath, currentExePath))
                    {
                        updatedAny = true;
                        try { SHChangeNotifyPath(SHCNE_UPDATEITEM, SHCNF_PATHW, lnkPath, IntPtr.Zero); } catch { }
                    }
                }
            }
        }
        catch { }

        if (updatedAny)
        {
            try { SHChangeNotifyGlobal(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero); } catch { }
        }
    }

    private static bool TryUpdateMatchingShortcut(string lnkPath, string icoPath, string currentExePath)
    {
        try
        {
            var shellLink = (IShellLinkW)new ShellLink();
            var persist = (IPersistFile)shellLink;
            persist.Load(lnkPath, 2); // STGM_READWRITE

            var targetBuf = new StringBuilder(1024);
            shellLink.GetPath(targetBuf, targetBuf.Capacity, IntPtr.Zero, 0);
            string targetPath = targetBuf.ToString().Trim();

            string linkFileName = Path.GetFileNameWithoutExtension(lnkPath);
            string targetExeName = string.IsNullOrWhiteSpace(targetPath) ? string.Empty : Path.GetFileName(targetPath);

            bool matches =
                targetExeName.Equals("RobinHood.exe", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(currentExePath) && targetPath.Equals(currentExePath, StringComparison.OrdinalIgnoreCase)) ||
                linkFileName.Equals("Robin Hood", StringComparison.OrdinalIgnoreCase);

            if (!matches) return false;

            shellLink.SetIconLocation(icoPath, 0);
            persist.Save(lnkPath, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryUpdateInstalledAppsDisplayIcon(string icoPath)
    {
        bool updated = false;
        foreach (RegistryKey hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey(UninstallSubKey, writable: true);
                if (key != null)
                {
                    key.SetValue("DisplayIcon", icoPath, RegistryValueKind.String);
                    updated = true;
                }
            }
            catch { }
        }
        return updated;
    }

    private static IEnumerable<string> SafeEnumerateLinks(string root, bool recursive)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            string[] files = Array.Empty<string>();
            try { files = Directory.GetFiles(current, "*.lnk"); } catch { }
            foreach (var f in files) yield return f;

            if (!recursive) continue;
            string[] dirs = Array.Empty<string>();
            try { dirs = Directory.GetDirectories(current); } catch { }
            foreach (var d in dirs) stack.Push(d);
        }
    }
}
