using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RobinHood.Helpers;

namespace RobinHood;

public partial class App : Application
{
    public static string AppVersion { get; } = ResolveAssemblyVersion();

    private static string ResolveAssemblyVersion()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVer))
            {
                int plusIdx = infoVer.IndexOf('+');
                string clean = (plusIdx > 0 ? infoVer[..plusIdx] : infoVer).Trim();
                if (!string.IsNullOrWhiteSpace(clean))
                    return clean;
            }
            var v = asm.GetName().Version;
            if (v != null)
                return v.Build > 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : $"{v.Major}.{v.Minor}";
        }
        catch { }
        return "1.0.0";
    }
    public static int StartupRefreshRateHz { get; private set; } = 60;

    private const string SingleInstanceMutexName = @"Local\RobinHood_SingleInstance_E4C8A19D";
    /// <summary>Passed by installer.iss when it relaunches Robin Hood after an in-app update.</summary>
    public const string AfterUpdateSwitch = "--after-update";
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private Mutex? _instanceMutex;
    private bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 0. Headless installation self-test (developer/QA only, no window, no user data): see SelfTestRunner.
        // MainWindow is created explicitly at the end of this method (no StartupUri), so returning early here
        // guarantees no window is built and the user's library is never loaded or saved.
        if (e.Args.Length >= 2 && string.Equals(e.Args[0], RobinHood.Services.SelfTestRunner.Switch, StringComparison.OrdinalIgnoreCase))
        {
            Shutdown(RobinHood.Services.SelfTestRunner.Run(e.Args[1]));
            return;
        }

        // 1. Single-Instance Guard: prevent two Robin Hood instances from colliding on library.json
        try
        {
            _instanceMutex = new Mutex(true, SingleInstanceMutexName, out _ownsMutex);
            // Relaunched by the installer after an in-app update: the previous instance may still be
            // finishing its exit, so wait for it instead of quitting (the update must be confirmed).
            if (!_ownsMutex && e.Args.Contains(AfterUpdateSwitch, StringComparer.OrdinalIgnoreCase))
            {
                try { _ownsMutex = _instanceMutex.WaitOne(TimeSpan.FromSeconds(30)); }
                catch (AbandonedMutexException) { _ownsMutex = true; }
            }
            if (!_ownsMutex)
            {
                // Returning before the window is created: a second MainWindow would load and save
                // library.json underneath the running instance.
                TryFocusExistingWindow();
                Shutdown(0);
                return;
            }
        }
        catch { }

        // 2. Global Unhandled Exception & Crash Logger (%LocalAppData%\RobinHood\crash.log)
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

        // 3. Hardware GPU Render & Monitor Refresh Rate Sync
        try
        {
            RenderOptions.ProcessRenderMode = RenderMode.Default;
            int hz = Math.Clamp(DisplaySyncHelper.GetPrimaryRefreshRateHz(), 60, 360);
            StartupRefreshRateHz = hz;
            Timeline.DesiredFrameRateProperty.OverrideMetadata(
                typeof(Timeline),
                new FrameworkPropertyMetadata { DefaultValue = hz });
        }
        catch { }

        base.OnStartup(e);

        // 4. Main window (created here rather than via StartupUri so the early exits above never build it).
        // If the window cannot be built, report it and exit instead of leaving a windowless process
        // that holds the single-instance mutex.
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            string log = WriteCrashLog("MainWindow startup", ex);
            MessageBox.Show($"Robin Hood could not start:\n{ex.Message}\n\nDetails: {log}", "Robin Hood", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_ownsMutex && _instanceMutex != null)
                _instanceMutex.ReleaseMutex();
            _instanceMutex?.Dispose();
            _instanceMutex = null;
        }
        catch { }

        base.OnExit(e);
    }

    private static void TryFocusExistingWindow()
    {
        try
        {
            IntPtr existing = FindWindowW(null, "Robin Hood");
            if (existing != IntPtr.Zero)
            {
                ShowWindow(existing, SW_RESTORE);
                SetForegroundWindow(existing);
            }
        }
        catch { }
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        string logPath = WriteCrashLog("UI Dispatcher Exception", e.Exception);
        try
        {
            MessageBox.Show(
                $"Robin Hood encountered an unexpected error:\n\n{e.Exception.Message}\n\nDetails were saved to:\n{logPath}",
                "Robin Hood — Unexpected Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch { }
        e.Handled = true;
    }

    private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            WriteCrashLog("AppDomain Fatal Exception", ex);
    }

    private static void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("Background Task Exception", e.Exception);
        e.SetObserved();
    }

    public static string WriteCrashLog(string source, Exception ex)
    {
        string logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RobinHood",
            "crash.log");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            var sb = new StringBuilder();
            sb.AppendLine($"================ {DateTime.Now:yyyy-MM-dd HH:mm:ss} | v{AppVersion} | {source} ================");
            sb.AppendLine(ex.ToString());
            sb.AppendLine();
            File.AppendAllText(logPath, sb.ToString(), new UTF8Encoding(false));
        }
        catch { }
        return logPath;
    }

    public static void ApplyThemePalette(string themeName, bool hasAmbientWallpaper = false, double wallpaperStrength = 0.35)
    {
        var res = Current.Resources;
        switch (themeName)
        {
            case "SteamClassicBlue":
                ApplyColors(res, hasAmbientWallpaper, wallpaperStrength,
                    accent1: "#1A9FFF", accent2: "#0E77CC",
                    play1: "#75B022", play2: "#588A1B",
                    topBar: "#171A21", header: "#171D25", bg: "#1B2838", bgBottom: "#15202E",
                    sidebar: "#1B222D", card: "#222C3B", elevated: "#2E3A4C", input: "#141A22",
                    borderSubtle: "#2C394B", borderAccent: "#3E5068");
                break;

            case "SteamOled":
                ApplyColors(res, hasAmbientWallpaper, wallpaperStrength,
                    accent1: "#1A9FFF", accent2: "#0A78D0",
                    play1: "#59BF40", play2: "#449A30",
                    topBar: "#0C0E12", header: "#0C0E12", bg: "#111419", bgBottom: "#0B0D11",
                    sidebar: "#13161C", card: "#181C23", elevated: "#232933", input: "#0E1014",
                    borderSubtle: "#232933", borderAccent: "#353E4D");
                break;

            case "RobinForest":
                ApplyColors(res, hasAmbientWallpaper, wallpaperStrength,
                    accent1: "#59BF40", accent2: "#3E942A",
                    play1: "#6EDB52", play2: "#4AA634",
                    topBar: "#121814", header: "#121814", bg: "#18201B", bgBottom: "#121814",
                    sidebar: "#161E19", card: "#1E2922", elevated: "#29382E", input: "#111713",
                    borderSubtle: "#27362C", borderAccent: "#395242");
                break;

            case "SteamSapphire":
                ApplyColors(res, hasAmbientWallpaper, wallpaperStrength,
                    accent1: "#38BDF8", accent2: "#2563EB",
                    play1: "#59BF40", play2: "#449A30",
                    topBar: "#0E1420", header: "#0E1420", bg: "#141C2D", bgBottom: "#0F1522",
                    sidebar: "#131A29", card: "#1B253A", elevated: "#263452", input: "#0E131F",
                    borderSubtle: "#253350", borderAccent: "#374D78");
                break;

            case "ObsidianViolet":
                ApplyColors(res, hasAmbientWallpaper, wallpaperStrength,
                    accent1: "#A78BFA", accent2: "#7C3AED",
                    play1: "#59BF40", play2: "#449A30",
                    topBar: "#12101A", header: "#12101A", bg: "#191624", bgBottom: "#13111C",
                    sidebar: "#171421", card: "#201C2E", elevated: "#2D2840", input: "#12101B",
                    borderSubtle: "#2F2A42", borderAccent: "#473F63");
                break;

            case "CrimsonPulse":
                ApplyColors(res, hasAmbientWallpaper, wallpaperStrength,
                    accent1: "#F43F5E", accent2: "#BE123C",
                    play1: "#59BF40", play2: "#449A30",
                    topBar: "#171014", header: "#171014", bg: "#20161B", bgBottom: "#181014",
                    sidebar: "#1C1418", card: "#271B21", elevated: "#36252E", input: "#150F12",
                    borderSubtle: "#38262F", borderAccent: "#543846");
                break;

            case "SolarAmber":
                ApplyColors(res, hasAmbientWallpaper, wallpaperStrength,
                    accent1: "#F59E0B", accent2: "#D97706",
                    play1: "#59BF40", play2: "#449A30",
                    topBar: "#17140F", header: "#17140F", bg: "#201B14", bgBottom: "#18140F",
                    sidebar: "#1C1812", card: "#272119", elevated: "#362E22", input: "#15120E",
                    borderSubtle: "#383024", borderAccent: "#544735");
                break;

            default: // SteamModern
                ApplyColors(res, hasAmbientWallpaper, wallpaperStrength,
                    accent1: "#1A9FFF", accent2: "#0A78D0",
                    play1: "#59BF40", play2: "#449A30",
                    topBar: "#171D25", header: "#171D25", bg: "#20252D", bgBottom: "#171B21",
                    sidebar: "#1D2127", card: "#252A32", elevated: "#313742", input: "#16191E",
                    borderSubtle: "#2E343E", borderAccent: "#414A58");
                break;
        }
    }

    private static void ApplyColors(
        ResourceDictionary res,
        bool translucent,
        double wallpaperStrength,
        string accent1, string accent2,
        string play1, string play2,
        string topBar, string header, string bg, string bgBottom,
        string sidebar, string card, string elevated, string input,
        string borderSubtle, string borderAccent)
    {
        var c1 = ParseColor(accent1);
        var c2 = ParseColor(accent2);
        var p1 = ParseColor(play1);
        var p2 = ParseColor(play2);
        var bgCol = ParseColor(bg);
        var bgBotCol = ParseColor(bgBottom);

        // Smoothly scale surface translucency with user's 5%-90% opacity slider so the wallpaper becomes genuinely vivid while keeping text sharp
        double t = translucent ? Math.Clamp((wallpaperStrength - 0.05) / 0.85, 0.0, 1.0) : 0.0;
        byte aTop = translucent ? LerpByte(0xDC, 0xB2, t) : (byte)0xFF;
        byte aSide = translucent ? LerpByte(0xD0, 0x9C, t) : (byte)0xFF;
        byte aCard = translucent ? LerpByte(0xCC, 0x90, t) : (byte)0xFF;
        byte aStageTop = translucent ? LerpByte(0xA4, 0x22, t) : (byte)0xFF;
        byte aStageBot = translucent ? LerpByte(0xBC, 0x3E, t) : (byte)0xFF;
        byte aInput = translucent ? LerpByte(0xDC, 0xC4, t) : (byte)0xFF;

        res["AccentPrimaryBrush"] = new SolidColorBrush(c1);
        res["AccentSecondaryBrush"] = new SolidColorBrush(c2);
        res["SurfaceTopBarBrush"] = new SolidColorBrush(WithAlpha(ParseColor(topBar), aTop));
        res["SurfaceHeaderBrush"] = new SolidColorBrush(WithAlpha(ParseColor(header), aTop));
        res["SurfaceBgBrush"] = new SolidColorBrush(bgCol);
        res["SurfaceSidebarBrush"] = new SolidColorBrush(WithAlpha(ParseColor(sidebar), aSide));
        res["SurfaceCardBrush"] = new SolidColorBrush(WithAlpha(ParseColor(card), aCard));
        res["SurfaceElevatedBrush"] = new SolidColorBrush(ParseColor(elevated));
        res["SurfaceInputBrush"] = new SolidColorBrush(WithAlpha(ParseColor(input), aInput));
        res["BorderSubtleBrush"] = new SolidColorBrush(ParseColor(borderSubtle));
        res["BorderAccentBrush"] = new SolidColorBrush(ParseColor(borderAccent));

        var baseGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        baseGrad.GradientStops.Add(new GradientStop(bgCol, 0.0));
        baseGrad.GradientStops.Add(new GradientStop(bgBotCol, 1.0));
        res["SteamBaseOpaqueBrush"] = baseGrad;

        var stageGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        stageGrad.GradientStops.Add(new GradientStop(WithAlpha(bgCol, aStageTop), 0.0));
        stageGrad.GradientStops.Add(new GradientStop(WithAlpha(bgBotCol, aStageBot), 1.0));
        res["SteamStageGradient"] = stageGrad;

        var blueGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        blueGrad.GradientStops.Add(new GradientStop(c1, 0.0));
        blueGrad.GradientStops.Add(new GradientStop(c2, 1.0));
        res["SteamBlueGradient"] = blueGrad;

        var playGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        playGrad.GradientStops.Add(new GradientStop(p1, 0.0));
        playGrad.GradientStops.Add(new GradientStop(p2, 1.0));
        res["SteamPlayGradient"] = playGrad;

        var heroFade = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        heroFade.GradientStops.Add(new GradientStop(Color.FromArgb(25, bgCol.R, bgCol.G, bgCol.B), 0.0));
        heroFade.GradientStops.Add(new GradientStop(Color.FromArgb(145, bgCol.R, bgCol.G, bgCol.B), 0.65));
        heroFade.GradientStops.Add(new GradientStop(Color.FromArgb(255, bgCol.R, bgCol.G, bgCol.B), 1.0));
        res["SteamHeroFadeBrush"] = heroFade;
    }

    private static byte LerpByte(byte from, byte to, double t) => (byte)Math.Clamp(Math.Round(from + (to - from) * t), 0, 255);
    private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
    private static Color ParseColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}
