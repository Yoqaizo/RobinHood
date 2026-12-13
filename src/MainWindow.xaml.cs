using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Net.Sockets;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RobinHood.Helpers;
using RobinHood.Models;
using RobinHood.Services;
using Microsoft.Win32;

namespace RobinHood;

public partial class MainWindow : Window
{
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundW(string? pszSound, IntPtr hmod, uint fdwSound);
    private const uint SND_FILENAME = 0x00020000;
    private const uint SND_ASYNC = 0x00000001;

    private readonly BuiltInEngineService _engineService = new();
    private readonly SteamMetadataService _steamService = new();
    private readonly GameScannerService _scannerService = new();
    private readonly PatcherService _patcherService = new();
    private readonly StorageService _storageService = new();
    private readonly RollbackJournalService _journalService = new();
    private readonly TroubleshooterService _troubleshooter = new();
    private readonly CoverImageCacheService _coverCache = new();
    private readonly AppUpdateService _appUpdateService = new();
    private readonly SemaphoreSlim _diskSyncGate = new(1, 1);

    private readonly ObservableCollection<ManagedGameEntry> _library = new();
    private readonly ObservableCollection<ManagedGameEntry> _filteredLibrary = new();
    private readonly ObservableCollection<DlcEntry> _currentDlcs = new();
    private readonly ObservableCollection<ExtraDllEntry> _currentExtraDlls = new();
    private readonly ObservableCollection<AchievementPreviewItem> _currentAchievements = new();
    private readonly ObservableCollection<LanPeerEntry> _lanPeers = new();
    private List<LanAdapterInfo> _detectedAdapters = new();

    private readonly List<string> _navHistory = new() { "Home" };
    private int _navHistoryIndex = 0;
    private string _activePage = "Home";
    private bool _isSwitchingPage;

    private TrayIconHelper? _trayIcon;
    private AppPreferences _prefs = new();
    private ManagedGameEntry? _currentGame;
    private InstalledCoreInfo? _builtInEngine;
    private int _uiSyncDepth;
    private bool IsSyncingUi => _uiSyncDepth > 0;
    private readonly DispatcherTimer _profileSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(420) };
    private readonly DispatcherTimer _apiKeySaveTimer = new() { Interval = TimeSpan.FromMilliseconds(420) };
    private readonly DispatcherTimer _bgOpacitySaveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _advSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(420) };
    private readonly DispatcherTimer _lanSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(420) };
    private readonly DispatcherTimer _appIdSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly DispatcherTimer _launchOptSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(420) };
    private readonly DispatcherTimer _lanPeerPingTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private bool _isPingingLanPeers;
    private AppUpdateCheckResult? _pendingAppUpdate;
    private readonly DispatcherTimer _pingTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _isPinging;
    private TaskCompletionSource<(bool Cancelled, string AppId)>? _appIdPromptTcs;
    private string _lastMonitorDevice = string.Empty;

    private static readonly string[] ValidSteamLanguages =
    {
        "english", "arabic", "brazilian", "bulgarian", "czech", "danish", "dutch",
        "finnish", "french", "german", "greek", "hungarian", "italian", "japanese",
        "koreana", "latam", "norwegian", "polish", "portuguese", "romanian", "russian",
        "schinese", "spanish", "swedish", "tchinese", "thai", "turkish", "ukrainian", "vietnamese"
    };

    public MainWindow()
    {
        InitializeComponent();
        _profileSaveTimer.Tick += (_, _) => { _profileSaveTimer.Stop(); CommitProfileAutoSave(); };
        _apiKeySaveTimer.Tick += (_, _) => { _apiKeySaveTimer.Stop(); CommitApiKeyAutoSave(); };
        _bgOpacitySaveTimer.Tick += (_, _) => { _bgOpacitySaveTimer.Stop(); CommitSettingsAutoSave(); };
        _advSaveTimer.Tick += (_, _) => { _advSaveTimer.Stop(); CommitAdvancedAutoSave(); };
        _lanSaveTimer.Tick += (_, _) => { _lanSaveTimer.Stop(); CommitLanAutoSave(); };
        _appIdSaveTimer.Tick += (_, _) => { _appIdSaveTimer.Stop(); CommitAppIdAutoSave(); };
        _launchOptSaveTimer.Tick += (_, _) => { _launchOptSaveTimer.Stop(); CommitLaunchOptionsAutoSave(); };
        _lanPeerPingTimer.Tick += async (_, _) => await PingAllLanPeersAsync();
        _pingTimer.Tick += async (_, _) => await RefreshLivePingAsync();
        InitializeEngines();
        InitializeStudio();
        Loaded += MainWindow_Loaded;
    }

    private void InitializeStudio()
    {
        _prefs = _storageService.LoadPreferences();
        if (string.IsNullOrWhiteSpace(_prefs.UiLanguage))
            _prefs.UiLanguage = "en";

        string[] validThemes =
        {
            "SteamModern", "SteamClassicBlue", "SteamOled", "RobinForest",
            "SteamSapphire", "ObsidianViolet", "CrimsonPulse", "SolarAmber"
        };
        if (string.IsNullOrWhiteSpace(_prefs.ActiveTheme) || !validThemes.Contains(_prefs.ActiveTheme, StringComparer.OrdinalIgnoreCase))
            _prefs.ActiveTheme = "SteamModern";

        _prefs.ActiveAppIcon = AppIconManager.NormalizeIconKey(_prefs.ActiveAppIcon);
        AppIconManager.ApplyInAppLogoResource(_prefs.ActiveAppIcon);

        if (string.IsNullOrWhiteSpace(_prefs.ActiveBackground))
            _prefs.ActiveBackground = "bg_ruined_castle";
        _prefs.BackgroundOpacity = Math.Clamp(_prefs.BackgroundOpacity, 0.05, 0.90);
        bool hasBg = !string.Equals(_prefs.ActiveBackground, "none", StringComparison.OrdinalIgnoreCase);
        App.ApplyThemePalette(_prefs.ActiveTheme, hasBg, _prefs.BackgroundOpacity);

        CfgLanguage.ItemsSource = ValidSteamLanguages;
        LibraryItemsControl.ItemsSource = _filteredLibrary;
        SidebarGamesList.ItemsSource = _filteredLibrary;
        InitializeLibraryContextMenus();
        DlcDataGrid.ItemsSource = _currentDlcs;
        ExtraDllsListBox.ItemsSource = _currentExtraDlls;
        AchievementsDataGrid.ItemsSource = _currentAchievements;
        LanPeersListBox.ItemsSource = _lanPeers;

        bool migratedLibrary = false;
        var loadedGames = _storageService.LoadLibrary();
        ReportUnreadableDataFiles();
        foreach (var g in loadedGames)
        {
            if (!StorageService.IsValidSteamId64(g.Config.AccountSteamId) ||
                string.Equals(g.Config.AccountSteamId.Trim(), StorageService.LegacyExampleSteamId, StringComparison.Ordinal))
            {
                g.Config.AccountSteamId = _prefs.DefaultProfile.AccountSteamId;
                migratedLibrary = true;
            }
            if (!StorageService.IsValidEpicId(g.Config.EpicId))
            {
                g.Config.EpicId = _prefs.DefaultProfile.EpicId;
                migratedLibrary = true;
            }
            if (string.IsNullOrWhiteSpace(g.Config.AccountName))
            {
                g.Config.AccountName = _prefs.DefaultProfile.AccountName;
                migratedLibrary = true;
            }
            _library.Add(g);
        }
        if (migratedLibrary)
            _storageService.SaveLibrary(_library);
        ApplyLibraryFilter();

        RefreshFixesViewState();
        RefreshLanAdapters();
        UpdateNavHistoryButtons();

        _uiSyncDepth++;
        try
        {
            AppMinimizeToTrayCheck.IsChecked = _prefs.MinimizeToTray;
            SteamApiKeyBox.Text = _prefs.SteamWebApiKey;
            SelectComboByTag(UiLanguageCombo, _prefs.UiLanguage);
            int bgPct = (int)Math.Round(_prefs.BackgroundOpacity * 100.0);
            BgOpacitySlider.Value = Math.Clamp(bgPct, 5, 90);
            BgOpacityValueText.Text = $"{(int)BgOpacitySlider.Value}%";
        }
        finally
        {
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }

        ApplyUiLanguage(_prefs.UiLanguage);
        LoadProfileToUi(_prefs.DefaultProfile);
        LoadLanToUi(_prefs.DefaultProfile);
        LoadAdvancedToUi(_prefs.DefaultProfile);
        ApplyAmbientBackground(animate: false);
        ApplyConsoleVisibility(_prefs.HideActivityConsole, animate: false);
        HighlightActiveAppIconCard(_prefs.ActiveAppIcon);
        ShowLibraryHomeShelf(animate: false);
        UpdateHomeTelemetryCards();
        UpdateChromeActiveIndicators("Home");

        FooterVersionText.Text = $"v{App.AppVersion}";
        CreditsVersionText.Text = $"v{App.AppVersion}";
        AppUpdateTitleText.Text = $"Robin Hood v{App.AppVersion}";

        AppendLog($"Robin Hood v{App.AppVersion} initialized — Auto-synced to {App.StartupRefreshRateHz}Hz display.");
        // The engine version tags are SHA-256 fingerprints of the embedded payloads (about 50 MB). Compute
        // them off the UI thread so they never delay the first frame; this also warms the hash for the
        // first PATCH. A damaged payload is reported here instead of failing window construction.
        _ = Task.Run(() =>
        {
            string line;
            try
            {
                line = $"Built-in engines bundled and ready — nothing to install: Next-Gen {_engineService.VersionTag}, Legacy Stable {_legacyEngineService.VersionTag}.";
            }
            catch (Exception ex)
            {
                line = $"[ERROR] Built-in engine check failed: {ex.Message}";
            }
            Dispatcher.BeginInvoke(() => AppendLog(line));
        });
    }

    /// <summary>
    /// library.json / preferences.json that could not be read were copied aside by StorageService before
    /// anything replaced them. Tell the user where, once the window is visible.
    /// </summary>
    private void ReportUnreadableDataFiles()
    {
        var notes = new List<string>();
        if (_storageService.LastLibraryLoadFailed)
            notes.Add("Your game library could not be read, so Robin Hood started with an empty library." +
                      (_storageService.LastLibraryBackupPath != null ? $"\nAn exact copy of the unreadable file was kept at:\n{_storageService.LastLibraryBackupPath}" : ""));
        if (_storageService.LastPreferencesBackupPath != null)
            notes.Add($"Your settings could not be read and were reset to defaults.\nAn exact copy of the unreadable file was kept at:\n{_storageService.LastPreferencesBackupPath}");
        if (notes.Count == 0) return;
        foreach (var n in notes) AppendLog("[WARN] " + n.Replace("\n", " "));
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            MessageBox.Show(this, string.Join("\n\n", notes), "Robin Hood", MessageBoxButton.OK, MessageBoxImage.Warning));
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        DisplaySyncHelper.AttachBorderlessMaximizeHook(this);
        AttachSnapLayoutHook();
        _trayIcon = new TrayIconHelper(this, $"Robin Hood v{App.AppVersion}", RestoreFromTray);
        AppIconManager.ApplyCompleteAppIcon(this, _trayIcon, _prefs.ActiveAppIcon, updateSystemTouchpoints: false);
        SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;

        AutoFitWindowToActiveMonitor(recenter: true);
        _pingTimer.Start();
        _ = RefreshLivePingAsync();
        _ = HydrateAllLibraryCoversOnStartupAsync();
        // Starts right away in the background (bounded: 2 attempts); never blocks the window.
        _ = RunStartupUpdateFlowAsync();
    }

    #region Automatic Background Display Fit & Taskbar-Safe Fullscreen Maximize

    private void SystemEvents_DisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            if (WindowState == WindowState.Normal)
                AutoFitWindowToActiveMonitor(recenter: false);
        });
    }

    private void Window_DpiChanged(object sender, DpiChangedEventArgs e)
    {
        if (WindowState == WindowState.Normal)
            AutoFitWindowToActiveMonitor(recenter: false);
    }

    private void Window_LocationChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded || WindowState != WindowState.Normal) return;
        try
        {
            var info = DisplaySyncHelper.GetMonitorInfoForWindow(this);
            if (!string.Equals(info.DeviceName, _lastMonitorDevice, StringComparison.OrdinalIgnoreCase))
            {
                _lastMonitorDevice = info.DeviceName;
                ClampWindowWithinMonitor(info);
            }
        }
        catch { }
    }

    private void AutoFitWindowToActiveMonitor(bool recenter)
    {
        try
        {
            var mon = DisplaySyncHelper.GetMonitorInfoForWindow(this);
            _lastMonitorDevice = mon.DeviceName;

            var dpi = VisualTreeHelper.GetDpi(this);
            double dpiX = Math.Max(0.5, dpi.DpiScaleX);
            double dpiY = Math.Max(0.5, dpi.DpiScaleY);

            double workLeft = mon.WorkAreaPx.Left / dpiX;
            double workTop = mon.WorkAreaPx.Top / dpiY;
            double workW = mon.WorkAreaPx.Width / dpiX;
            double workH = mon.WorkAreaPx.Height / dpiY;

            // Automatically adapt startup window size cleanly to any monitor resolution & DPI
            if (recenter)
            {
                double idealW = Math.Round(Math.Clamp(workW * 0.78, MinWidth, Math.Min(1260, workW - 24)));
                double idealH = Math.Round(Math.Clamp(workH * 0.80, MinHeight, Math.Min(790, workH - 24)));
                Width = idealW;
                Height = idealH;
                Left = workLeft + Math.Max(0, (workW - Width) / 2.0);
                Top = workTop + Math.Max(0, (workH - Height) / 2.0);
            }
            else
            {
                ClampWindowWithinMonitor(mon);
            }
        }
        catch { }
    }

    private void ClampWindowWithinMonitor(MonitorDisplayInfo mon)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double dpiX = Math.Max(0.5, dpi.DpiScaleX);
            double dpiY = Math.Max(0.5, dpi.DpiScaleY);

            double workLeft = mon.WorkAreaPx.Left / dpiX;
            double workTop = mon.WorkAreaPx.Top / dpiY;
            double workW = mon.WorkAreaPx.Width / dpiX;
            double workH = mon.WorkAreaPx.Height / dpiY;

            if (Width > workW) Width = Math.Max(MinWidth, workW - 16);
            if (Height > workH) Height = Math.Max(MinHeight, workH - 16);

            if (Left + Width > workLeft + workW) Left = Math.Max(workLeft, workLeft + workW - Width);
            if (Top + Height > workTop + workH) Top = Math.Max(workTop, workTop + workH - Height);
            if (Left < workLeft) Left = workLeft;
            if (Top < workTop) Top = workTop;
        }
        catch { }
    }

    #endregion

    #region Smooth Steam Shade + Fade Full-Page Animations & Navigation

    private void SwitchFullPage(string pageTag, bool recordHistory = true, bool reverseSlide = false)
    {
        if (_isSwitchingPage) return;

        // Flush any pending debounced auto-saves cleanly before switching pages
        FlushPendingAutoSaves(showBadges: false);

        bool alreadyOnPage = string.Equals(_activePage, pageTag, StringComparison.OrdinalIgnoreCase);

        if (recordHistory && !alreadyOnPage)
        {
            if (_navHistoryIndex < _navHistory.Count - 1)
                _navHistory.RemoveRange(_navHistoryIndex + 1, _navHistory.Count - _navHistoryIndex - 1);
            _navHistory.Add(pageTag);
            _navHistoryIndex = _navHistory.Count - 1;
        }

        _activePage = pageTag;
        UpdateNavHistoryButtons();
        UpdateChromeActiveIndicators(pageTag);

        PageHome.Visibility = pageTag == "Home" ? Visibility.Visible : Visibility.Collapsed;
        PageLibrary.Visibility = pageTag == "Library" ? Visibility.Visible : Visibility.Collapsed;
        PageLan.Visibility = pageTag == "Lan" ? Visibility.Visible : Visibility.Collapsed;
        PageAdvanced.Visibility = pageTag == "Advanced" ? Visibility.Visible : Visibility.Collapsed;
        PageSupport.Visibility = pageTag == "Support" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = pageTag == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        PageProfile.Visibility = pageTag == "Profile" ? Visibility.Visible : Visibility.Collapsed;
        PageGuide.Visibility = pageTag == "Guide" ? Visibility.Visible : Visibility.Collapsed;
        if (pageTag != "Lan" && _lanPeerPingTimer.IsEnabled) _lanPeerPingTimer.Stop();

        if (pageTag == "Home")
        {
            UpdateHomeTelemetryCards();
            if (!_pingTimer.IsEnabled) _pingTimer.Start();
            _ = RefreshLivePingAsync();
        }
        else if (pageTag == "Lan")
        {
            RefreshLanPageContext();
            if (!_lanPeerPingTimer.IsEnabled) _lanPeerPingTimer.Start();
            _ = PingAllLanPeersAsync();
        }
        else if (pageTag == "Advanced")
            RefreshAdvancedPageContext();
        else if (pageTag == "Support")
            RefreshFixesViewState();
        else if (pageTag == "Profile")
            LoadProfileToUi(_currentGame?.Config ?? _prefs.DefaultProfile);
        else if (pageTag == "Guide")
            RefreshGuideContent();
        else if (pageTag == "Library")
            ApplyLibraryFilter();

        if (!alreadyOnPage && IsLoaded)
        {
            var (el, tr) = pageTag switch
            {
                "Lan" => ((UIElement)PageLan, PageLanTransform),
                "Advanced" => ((UIElement)PageAdvanced, PageAdvancedTransform),
                "Support" => ((UIElement)PageSupport, PageSupportTransform),
                "Settings" => ((UIElement)PageSettings, PageSettingsTransform),
                "Profile" => ((UIElement)PageProfile, PageProfileTransform),
                "Library" => ((UIElement)PageLibrary, PageLibraryTransform),
                "Guide" => ((UIElement)PageGuide, PageGuideTransform),
                _ => ((UIElement)PageHome, PageHomeTransform)
            };
            AnimateFullPageWithShade(el, tr, reverseSlide);
        }
    }

    private void AnimateFullPageWithShade(UIElement element, TranslateTransform transform, bool reverseSlide)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        double startX = reverseSlide ? -22.0 : 22.0;

        // Subtle dark shade veil fading out while incoming page smoothly glides & fades in
        var veilAnim = new DoubleAnimation(0.55, 0.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };
        PageShadeVeil.BeginAnimation(OpacityProperty, veilAnim);

        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
        var slide = new DoubleAnimation(startX, 0.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease };

        element.BeginAnimation(OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private static void AnimateSubViewIn(UIElement element, TranslateTransform transform)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease };
        var slide = new DoubleAnimation(12.0, 0.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease };

        element.BeginAnimation(OpacityProperty, fade);
        transform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private static void AnimateFadeOnly(UIElement element)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
    }

    private void UpdateChromeActiveIndicators(string pageTag)
    {
        _isSwitchingPage = true;
        try
        {
            NavHome.IsChecked = pageTag == "Home";
            NavLibrary.IsChecked = pageTag == "Library";
            NavLan.IsChecked = pageTag == "Lan";
            NavAdvanced.IsChecked = pageTag == "Advanced";
            NavSupport.IsChecked = pageTag == "Support";
            NavSettings.IsChecked = pageTag == "Settings";

            var accent = (Brush)Application.Current.Resources["AccentPrimaryBrush"];
            var transparent = Brushes.Transparent;

            TopHelpBtn.BorderBrush = pageTag == "Guide" ? accent : transparent;
            TopProfilePillBtn.BorderBrush = pageTag == "Profile" ? accent : transparent;

            ActivePageSubtitleText.Text = pageTag switch
            {
                "Lan" => _currentGame != null ? $"{_currentGame.Name} — {LocalizationService.T(_prefs.UiLanguage, "LanTitle")}" : LocalizationService.T(_prefs.UiLanguage, "LanTitle"),
                "Advanced" => _currentGame != null ? $"{_currentGame.Name} — {LocalizationService.T(_prefs.UiLanguage, "AdvTitle")}" : LocalizationService.T(_prefs.UiLanguage, "AdvTitle"),
                "Support" => LocalizationService.T(_prefs.UiLanguage, "FixesTitle"),
                "Settings" => LocalizationService.T(_prefs.UiLanguage, "ThemesTitle"),
                "Profile" => LocalizationService.T(_prefs.UiLanguage, "ProfileTitle"),
                "Guide" => LocalizationService.T(_prefs.UiLanguage, "GuideTitle"),
                "Home" => LocalizationService.T(_prefs.UiLanguage, "NavHome"),
                _ => _currentGame != null ? _currentGame.Name : LocalizationService.T(_prefs.UiLanguage, "ShelfTitle")
            };
        }
        finally
        {
            _isSwitchingPage = false;
        }
    }

    private void TopNav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isSwitchingPage || sender is not RadioButton rb || rb.Tag is not string tag)
            return;
        SwitchFullPage(tag, recordHistory: true);
    }

    private void OpenProfile_Click(object sender, RoutedEventArgs e) => SwitchFullPage("Profile", recordHistory: true);


    private void NavBackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_navHistoryIndex <= 0) return;
        _navHistoryIndex--;
        SwitchFullPage(_navHistory[_navHistoryIndex], recordHistory: false, reverseSlide: true);
    }

    private void NavForwardBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_navHistoryIndex >= _navHistory.Count - 1) return;
        _navHistoryIndex++;
        SwitchFullPage(_navHistory[_navHistoryIndex], recordHistory: false, reverseSlide: false);
    }

    private void UpdateNavHistoryButtons()
    {
        NavBackBtn.Opacity = _navHistoryIndex > 0 ? 1.0 : 0.35;
        NavForwardBtn.Opacity = _navHistoryIndex < _navHistory.Count - 1 ? 1.0 : 0.35;
    }

    private void AdvCategory_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb || rb.Tag is not string cat)
            return;

        AdvPanelCore.Visibility = cat == "Core" ? Visibility.Visible : Visibility.Collapsed;
        AdvPanelDlc.Visibility = cat == "Dlc" ? Visibility.Visible : Visibility.Collapsed;
        AdvPanelAch.Visibility = cat == "Ach" ? Visibility.Visible : Visibility.Collapsed;
        AdvPanelCold.Visibility = cat == "Cold" ? Visibility.Visible : Visibility.Collapsed;
        AdvPanelOverlay.Visibility = cat == "Overlay" ? Visibility.Visible : Visibility.Collapsed;
        AdvPanelSaves.Visibility = cat == "Saves" ? Visibility.Visible : Visibility.Collapsed;
        AdvPanelIni.Visibility = cat == "Ini" ? Visibility.Visible : Visibility.Collapsed;

        UIElement active = cat switch
        {
            "Dlc" => AdvPanelDlc,
            "Ach" => AdvPanelAch,
            "Cold" => AdvPanelCold,
            "Overlay" => AdvPanelOverlay,
            "Saves" => AdvPanelSaves,
            "Ini" => AdvPanelIni,
            _ => AdvPanelCore
        };
        AnimateFadeOnly(active);

        if (cat == "Overlay")
            UpdateLiveToastPreview();
        else if (cat == "Saves")
            RefreshSavesView();
        else if (cat == "Ini")
            UpdateLiveIniPreview();
    }

    private void SettingsCategory_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb || rb.Tag is not string cat)
            return;

        SetPanelInterface.Visibility = cat == "Interface" ? Visibility.Visible : Visibility.Collapsed;
        SetPanelThemes.Visibility = cat == "Themes" ? Visibility.Visible : Visibility.Collapsed;
        SetPanelAppIcon.Visibility = cat == "AppIcon" ? Visibility.Visible : Visibility.Collapsed;
        SetPanelApi.Visibility = cat == "Api" ? Visibility.Visible : Visibility.Collapsed;
        SetPanelUpdates.Visibility = cat == "Updates" ? Visibility.Visible : Visibility.Collapsed;
        SetPanelCredits.Visibility = cat == "Credits" ? Visibility.Visible : Visibility.Collapsed;

        UIElement active = cat switch
        {
            "Themes" => SetPanelThemes,
            "AppIcon" => SetPanelAppIcon,
            "Api" => SetPanelApi,
            "Updates" => SetPanelUpdates,
            "Credits" => SetPanelCredits,
            _ => SetPanelInterface
        };
        AnimateFadeOnly(active);
    }

    #endregion

    #region Window Chrome, Fullscreen Maximize, System Tray & 5-Language Localization

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            RootWindowBorder.CornerRadius = new CornerRadius(0);
            RootWindowBorder.BorderThickness = new Thickness(0);
            TopTitleBarBorder.CornerRadius = new CornerRadius(0);
            FooterBorder.CornerRadius = new CornerRadius(0);
            MaxRestoreBtn.Content = "\uE923";   // restore symbol
            return;
        }

        RootWindowBorder.CornerRadius = new CornerRadius(6);
        RootWindowBorder.BorderThickness = new Thickness(1);
        TopTitleBarBorder.CornerRadius = new CornerRadius(6, 6, 0, 0);
        FooterBorder.CornerRadius = new CornerRadius(0, 0, 6, 6);
        MaxRestoreBtn.Content = "\uE922";       // maximize symbol

        if (WindowState == WindowState.Minimized && _prefs.MinimizeToTray)
        {
            Hide();
            _trayIcon?.Show();
        }
    }

    private void RestoreFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            _trayIcon?.Hide();
            Show();
            WindowState = WindowState.Normal;
            Activate();
        });
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        _appUpdateCts?.Cancel();   // a running update download stops cleanly (its partial file is kept)
        FlushPendingAutoSaves(showBadges: false);
        _pingTimer.Stop();
        _lanPeerPingTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
        _trayIcon?.Dispose();
        _storageService.SaveLibrary(_library);
        _storageService.SavePreferences(_prefs);
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            if (WindowState == WindowState.Maximized)
            {
                var pt = PointToScreen(e.GetPosition(this));
                double pctX = e.GetPosition(this).X / Math.Max(1, ActualWidth);
                WindowState = WindowState.Normal;
                var dpi = VisualTreeHelper.GetDpi(this);
                Left = (pt.X / dpi.DpiScaleX) - (Width * pctX);
                Top = (pt.Y / dpi.DpiScaleY) - 18;
            }
            DragMove();
        }
    }

    // ---- Green caption button = native maximize button (Windows 11 Snap Layouts) ----------------------
    // Windows shows the Snap Layouts flyout only for a window that reports HTMAXBUTTON for the cursor
    // position. The green button's area is reported as such; its press/hover then arrive as non-client
    // messages, so they are handled here (the button's own Click is still used by keyboard/automation).
    private const int WM_NCHITTEST = 0x0084, WM_NCMOUSEMOVE = 0x00A0, WM_NCLBUTTONDOWN = 0x00A1, WM_NCLBUTTONUP = 0x00A2,
                      WM_NCLBUTTONDBLCLK = 0x00A3, WM_NCMOUSELEAVE = 0x02A2, HTMAXBUTTON = 9;
    private bool _maxButtonNcPressed;

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT { public int cbSize; public uint dwFlags; public IntPtr hwndTrack; public uint dwHoverTime; }
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);

    private void AttachSnapLayoutHook()
    {
        try { System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle)?.AddHook(CaptionHook); }
        catch { }
    }

    private bool IsOverMaxButton(IntPtr lParam)
    {
        if (!MaxRestoreBtn.IsVisible) return false;
        try
        {
            long lp = lParam.ToInt64();
            int x = (short)(lp & 0xFFFF), y = (short)((lp >> 16) & 0xFFFF);
            var tl = MaxRestoreBtn.PointToScreen(new Point(0, 0));
            var br = MaxRestoreBtn.PointToScreen(new Point(MaxRestoreBtn.ActualWidth, MaxRestoreBtn.ActualHeight));
            return x >= tl.X && x < br.X && y >= tl.Y && y < br.Y;
        }
        catch { return false; }
    }

    private IntPtr CaptionHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                if (IsOverMaxButton(lParam)) { handled = true; return (IntPtr)HTMAXBUTTON; }
                if (MaxRestoreBtn.Tag != null && !_maxButtonNcPressed) MaxRestoreBtn.Tag = null;
                break;
            case WM_NCMOUSEMOVE:
                if (wParam.ToInt32() == HTMAXBUTTON)
                {
                    if (!_maxButtonNcPressed) MaxRestoreBtn.Tag = "hover";
                    var tme = new TRACKMOUSEEVENT { cbSize = Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = 0x00000002 | 0x00000010, hwndTrack = hwnd };   // TME_LEAVE | TME_NONCLIENT
                    TrackMouseEvent(ref tme);
                }
                break;   // not handled: Windows uses it for the Snap Layouts hover
            case WM_NCLBUTTONDOWN:
            case WM_NCLBUTTONDBLCLK:
                if (wParam.ToInt32() == HTMAXBUTTON) { _maxButtonNcPressed = true; MaxRestoreBtn.Tag = "pressed"; handled = true; }
                break;
            case WM_NCLBUTTONUP:
                if (wParam.ToInt32() == HTMAXBUTTON && _maxButtonNcPressed)
                {
                    _maxButtonNcPressed = false;
                    MaxRestoreBtn.Tag = "hover";
                    ToggleMaximizeRestore();
                    handled = true;
                }
                _maxButtonNcPressed = false;
                break;
            case WM_NCMOUSELEAVE:
                _maxButtonNcPressed = false;
                MaxRestoreBtn.Tag = null;
                break;
        }
        return IntPtr.Zero;
    }

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeRestoreBtn_Click(object sender, RoutedEventArgs e) => ToggleMaximizeRestore();

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private void UiLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        string code = (UiLanguageCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "en";
        _prefs.UiLanguage = code;
        ApplyUiLanguage(code);
        CommitSettingsAutoSave();
    }

    private void ApplyUiLanguage(string lang)
    {
        FlowDirection = FlowDirection.LeftToRight;
        string T(string key) => LocalizationService.T(lang, key);

        NavHome.Content = T("NavHome");
        NavLibrary.Content = T("NavLibrary");
        NavLan.Content = T("NavLan");
        NavAdvanced.Content = T("NavAdvanced");
        NavSupport.Content = T("NavSupport");
        NavSettings.Content = T("NavSettings");

        SidebarAllGamesBtn.Content = T("SidebarAllGames");
        FooterAddGameBtn.Content = T("FooterAddGame");

        DropHeroTitle.Text = T("DropTitle");
        DropHeroSub.Text = T("DropSub");
        ShelfHeaderTitle.Text = T("ShelfTitle");
        UpdateAllEnginesBtn.Content = T("UpdateAllBtn");

        LblAppId.Text = T("LblAppId");
        LblPatchMode.Text = T("LblPatchMode");
        LblLaunchArgs.Text = T("LblLaunchArgs");
        GameRunAsAdminCheck.Content = T("RunAsAdminLbl");
        AutoIdentifyBtn.Content = T("AutoFetch");
        PickExeBtn.Content = T("PickExe");
        SmartPatchBtn.Content = T("SmartPatch");
        LaunchGameBtn.Content = T("LaunchGame");
        ConsoleHeaderText.Text = T("ConsoleHeader");
        ClearLogBtn.Content = T("ClearLog");

        SideFilterAll.Content = T("FilterAll");
        SideFilterPatched.Content = T("FilterPatched");
        SideFilterOriginal.Content = T("FilterOriginal");

        LanHeaderTitle.Text = T("LanTitle");
        LanRefreshBtn.Content = T("LanRefreshBtn");
        LanCopyIpBtn.Content = T("LanCopyIpBtn");
        LanAddPeerBtn.Content = T("LanAddPeerBtn");
        JoinLobbyBtn.Content = T("LanLaunchLobbyBtn");
        LanPeersHeaderText.Text = T("LanPeersHdr");
        LanRulesHeaderText.Text = T("LanRulesHdr");

        AdvHeaderTitle.Text = T("AdvTitle");
        AdvTabCore.Content = T("AdvTabCore");
        AdvTabDlc.Content = T("AdvTabDlc");
        AdvTabAch.Content = T("AdvTabAch");
        AdvTabCold.Content = T("AdvTabCold");
        AdvTabOverlay.Content = T("AdvTabOverlay");
        AdvTabSaves.Content = T("AdvTabSaves");
        AdvTabIni.Content = T("AdvTabIni");

        ProfileHeaderTitle.Text = T("ProfileTitle");
        string autoSavedText = T("AutoSavedBadge");
        ProfileAutoSaveBadge.Text = autoSavedText;
        SettingsAutoSaveBadge.Text = autoSavedText;
        AdvAutoSaveBadge.Text = autoSavedText;
        LanAutoSaveBadge.Text = autoSavedText;

        OpenGameSaveBtn.Content = T("OpenGameSave");
        BackupZipBtn.Content = T("BackupZip");
        OpenGlobalSaveBtn.Content = T("OpenGlobalSave");
        RefreshSavesBtn.Content = T("Refresh");

        FixesHeaderTitle.Text = T("FixesTitle");
        Fix1DescText.Text = T("Fix1Desc");
        Fix2DescText.Text = T("Fix2Desc");
        Fix3DescText.Text = T("Fix3Desc");
        Fix4DescText.Text = T("Fix4Desc");
        Fix5DescText.Text = T("Fix5Desc");
        string fixLabel = T("FixBtnText");
        Fix1Btn.Content = fixLabel;
        Fix2Btn.Content = fixLabel;
        Fix3Btn.Content = fixLabel;
        Fix4Btn.Content = fixLabel;
        Fix5Btn.Content = fixLabel;

        ThemesHeaderTitle.Text = T("ThemesTitle");
        SetTabInterface.Content = T("SetTabInterface");
        SetTabThemes.Content = T("SetTabThemes");
        SetTabAppIcon.Content = T("SetTabAppIcon");
        SetTabApi.Content = T("SetTabApi");
        SetTabUpdates.Content = T("SetTabUpdates");
        UpdatesSectionHeader.Text = T("UpdatesSection");
        CheckAppUpdateBtn.Content = T("CheckAppUpdateBtn");
        InstallAppUpdateBtn.Content = T("InstallAppUpdateBtn");
        TopUpdateBtn.Content = T("TopUpdateBtn");
        AppUpdateRetryBtn.Content = T("AppUpdateRetryBtn");
        AppUpdateCancelBtn.Content = T("AppUpdateCancelBtn");
        BackupSectionHeader.Text = T("BackupSection");
        BackupDescText.Text = T("BackupDescText");
        ExportBackupBtn.Content = T("ExportBackupBtn");
        ImportBackupBtn.Content = T("ImportBackupBtn");
        SetTabCredits.Content = T("SetTabCredits");
        CreditsTeamHeader.Text = T("CreditsTeamHdr");
        CreditsRoleCreatorText.Text = T("CreditsRoleCreator");
        CreditsRoleDesignerText.Text = T("CreditsRoleDesigner");
        CreditsThanksHeader.Text = T("CreditsThanksHdr");
        CreditsEnginesHeader.Text = T("CreditsEnginesHdr");
        CreditsRoleGbeForkText.Text = T("CreditsRoleGbeFork");
        CreditsRoleMainEngineText.Text = T("CreditsRoleMainEngine");
        AppIconSectionHeader.Text = T("AppIconSection");
        AppIconSubText.Text = T("AppIconSub");
        IconGreenTitleText.Text = T("IconGreenTitle");
        IconGreenBadgeText.Text = T("IconGreenBadge");
        IconDarkTitleText.Text = T("IconDarkTitle");
        IconDarkBadgeText.Text = T("IconDarkBadge");
        IconRedTitleText.Text = T("IconRedTitle");
        IconRedBadgeText.Text = T("IconRedBadge");
        LangSectionHeader.Text = T("LangSection");
        ThemeSectionHeader.Text = T("ThemeSection");
        BgOpacityLabel.Text = T("BgOpacityLbl");
        BgNoneLabel.Text = T("BgNone");
        BgCastleLabel.Text = T("BgCastle");
        BgFortressLabel.Text = T("BgFortress");
        BgBannerLabel.Text = T("BgBanner");
        BgCrestLabel.Text = T("BgCrest");
        BgCustomLabel.Text = T("BgCustom");

        HomeWelcomeTitleText.Text = T("HomeWelcomeTitle");
        HomeWelcomeSubText.Text = T("HomeWelcomeSub");
        HomeChooseFolderBtn.Content = T("HomeChooseFolderBtn");
        HomeCardPingHeader.Text = T("HomeCardPingHdr");
        HomeCardLanHeader.Text = T("HomeCardLanHdr");
        HomeCardLibraryHeader.Text = T("HomeCardLibraryHdr");

        AppIdModalTitleText.Text = T("AppIdModalTitle");
        AppIdModalSubText.Text = T("AppIdModalSub");
        AppIdModalConfirmBtn.Content = T("AppIdModalConfirm");
        AppIdModalSkipBtn.Content = T("AppIdModalSkip");

        LblEngineBackend.Text = T("LblEngineBackend");
        EngineModalTitleText.Text = T("EngineModalTitle");
        EngineModalSubText.Text = T("EngineModalSub");
        EngineLegacyDescText.Text = T("EngineLegacyDesc");
        EngineNextGenDescText.Text = T("EngineNextGenDesc");
        EngineModesHeaderText.Text = T("EngineModesHdr");
        EngineModeRegularDesc.Text = T("EngineModeRegularDesc");
        EngineModeExperimentalDesc.Text = T("EngineModeExperimentalDesc");
        EngineModeColdDesc.Text = T("EngineModeColdDesc");
        EngineModalConfirmBtn.Content = T("EngineModalConfirm");
        EngineModalCancelBtn.Content = T("EngineModalCancel");
        if (_currentGame != null) RefreshEngineStatus(_currentGame);

        GuideHeaderTitle.Text = T("GuideTitle");
        GuideHeaderSub.Text = T("GuideSub");
        GuideTabHome.Content = T("GuideTabHome");
        GuideTabLibrary.Content = T("GuideTabLibrary");
        GuideTabLan.Content = T("GuideTabLan");
        GuideTabAdvanced.Content = T("GuideTabAdvanced");
        GuideTabSupport.Content = T("GuideTabSupport");
        GuideTabSettings.Content = T("GuideTabSettings");
        GuideSearchLabel.Text = T("GuideSearchLbl");
        RefreshGuideContent();
        AppSectionHeader.Text = T("AppSection");
        AppMinimizeToTrayCheck.Content = T("MinimizeTray");

        UpdateChromeActiveIndicators(_activePage);
    }

    #endregion

    #region Logging Helpers

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        ConsoleLogBox.AppendText(line);
        ConsoleLogBox.ScrollToEnd();
    }

    private void ClearLogBtn_Click(object sender, RoutedEventArgs e) => ConsoleLogBox.Clear();

    private void ToggleConsoleBtn_Click(object sender, RoutedEventArgs e)
    {
        _prefs.HideActivityConsole = !_prefs.HideActivityConsole;
        _storageService.SavePreferences(_prefs);
        ApplyConsoleVisibility(_prefs.HideActivityConsole, animate: true);
    }

    private void ApplyConsoleVisibility(bool hide, bool animate)
    {
        if (ConsoleLogBox == null || EyeSlashPath == null) return;

        if (!animate || !IsLoaded)
        {
            ConsoleLogBox.BeginAnimation(OpacityProperty, null);
            ConsoleBoxTransform.BeginAnimation(TranslateTransform.YProperty, null);
            ConsoleLogBox.Opacity = hide ? 0.0 : 1.0;
            ConsoleBoxTransform.Y = 0;
            ConsoleLogBox.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
            ClearLogBtn.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;

            EyeSlashPath.BeginAnimation(OpacityProperty, null);
            EyeSlashScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            EyeSlashScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            EyeSlashPath.Opacity = hide ? 1.0 : 0.0;
            EyeSlashScale.ScaleX = hide ? 1.0 : 0.0;
            EyeSlashScale.ScaleY = hide ? 1.0 : 0.0;
            EyePupilDot.Opacity = hide ? 0.25 : 1.0;
            EyeOutlinePath.Opacity = hide ? 0.55 : 1.0;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        // Subtle animated eye blink pulse on every toggle
        var blink = new DoubleAnimationUsingKeyFrames();
        blink.KeyFrames.Add(new EasingDoubleKeyFrame(0.22, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(85)), ease));
        blink.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(210)), ease));
        EyeIconScale.BeginAnimation(ScaleTransform.ScaleYProperty, blink);

        // Animate slash & pupil state
        EyeSlashPath.BeginAnimation(OpacityProperty, new DoubleAnimation(hide ? 1.0 : 0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        EyeSlashScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(hide ? 1.0 : 0.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
        EyeSlashScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(hide ? 1.0 : 0.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
        EyePupilDot.BeginAnimation(OpacityProperty, new DoubleAnimation(hide ? 0.25 : 1.0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
        EyeOutlinePath.BeginAnimation(OpacityProperty, new DoubleAnimation(hide ? 0.55 : 1.0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });

        if (hide)
        {
            ClearLogBtn.Visibility = Visibility.Collapsed;
            var fadeOut = new DoubleAnimation(ConsoleLogBox.Opacity, 0.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
            var slideUp = new DoubleAnimation(0.0, -8.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
            fadeOut.Completed += (_, _) =>
            {
                if (_prefs.HideActivityConsole)
                    ConsoleLogBox.Visibility = Visibility.Collapsed;
            };
            ConsoleLogBox.BeginAnimation(OpacityProperty, fadeOut);
            ConsoleBoxTransform.BeginAnimation(TranslateTransform.YProperty, slideUp);
        }
        else
        {
            ConsoleLogBox.Visibility = Visibility.Visible;
            ClearLogBtn.Visibility = Visibility.Visible;
            ConsoleLogBox.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
            ConsoleBoxTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8.0, 0.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        }
    }

    private void SetFooter(string status) { }

    #endregion
}
