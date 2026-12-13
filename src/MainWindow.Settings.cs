using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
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
    #region Client Themes, System Tray & Steam Web API
    private void SelectTheme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string theme)
        {
            _prefs.ActiveTheme = theme;
            bool hasBg = !string.Equals(_prefs.ActiveBackground, "none", StringComparison.OrdinalIgnoreCase);
            App.ApplyThemePalette(theme, hasBg, _prefs.BackgroundOpacity);
            HighlightActiveWallpaperCard(_prefs.ActiveBackground);
            HighlightActiveAppIconCard(_prefs.ActiveAppIcon);
            UpdateChromeActiveIndicators(_activePage);
            if (CommitSettingsAutoSave())
                SetFooter($"Theme applied: {theme}");
        }
    }

    private void AppSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        _prefs.MinimizeToTray = AppMinimizeToTrayCheck.IsChecked == true;
        CommitSettingsAutoSave();
    }

    private void SteamApiKeyBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        _apiKeySaveTimer.Stop();
        _apiKeySaveTimer.Start();
    }

    private bool CommitApiKeyAutoSave(bool showBadge = true)
    {
        try
        {
            _prefs.SteamWebApiKey = SteamApiKeyBox.Text.Trim();
            _storageService.SavePreferences(_prefs);
            if (showBadge)
            {
                FlashAutoSaveBadge(SettingsAutoSaveBadge);
                SetFooter("Steam Web API key auto-saved.");
            }
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] API key auto-save failed: {ex.Message}");
            SetFooter($"Save failed: {ex.Message}");
            return false;
        }
    }
    #endregion

    #region Ambient Transparent Wallpapers & Discord-Nitro App Icon Switcher
    private void SelectBackground_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string bgKey) return;

        if (bgKey == "custom")
        {
            var dlg = new OpenFileDialog
            {
                Title = "Choose Custom Ambient Background Image",
                Filter = "Image Files (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp"
            };
            if (dlg.ShowDialog() != true) return;
            _prefs.CustomBackgroundPath = dlg.FileName;
        }

        _prefs.ActiveBackground = bgKey;
        ApplyAmbientBackground(animate: true);
        if (CommitSettingsAutoSave())
            SetFooter("Ambient background updated.");
    }

    private void BgOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        double val = Math.Clamp(BgOpacitySlider.Value / 100.0, 0.05, 0.90);
        _prefs.BackgroundOpacity = val;
        if (BgOpacityValueText != null)
            BgOpacityValueText.Text = $"{(int)Math.Round(val * 100)}%";

        bool hasBg = !string.Equals(_prefs.ActiveBackground, "none", StringComparison.OrdinalIgnoreCase);
        if (hasBg)
        {
            AppAmbientBgImage.BeginAnimation(OpacityProperty, null);
            AppAmbientBgImage.Opacity = val;
            App.ApplyThemePalette(_prefs.ActiveTheme, true, val);
            HighlightActiveWallpaperCard(_prefs.ActiveBackground);
            HighlightActiveAppIconCard(_prefs.ActiveAppIcon);
            UpdateChromeActiveIndicators(_activePage);
        }
        else
        {
            AppAmbientBgImage.Opacity = 0.0;
        }

        _bgOpacitySaveTimer.Stop();
        _bgOpacitySaveTimer.Start();
    }

    private void ApplyAmbientBackground(bool animate)
    {
        string key = _prefs.ActiveBackground ?? "bg_ruined_castle";
        bool hasBg = !string.Equals(key, "none", StringComparison.OrdinalIgnoreCase);

        ImageSource? imgSrc = null;
        if (hasBg)
        {
            try
            {
                if (key == "custom")
                {
                    if (!string.IsNullOrWhiteSpace(_prefs.CustomBackgroundPath) && File.Exists(_prefs.CustomBackgroundPath))
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.UriSource = new Uri(_prefs.CustomBackgroundPath, UriKind.Absolute);
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.EndInit();
                        imgSrc = bmp;
                    }
                    else
                    {
                        hasBg = false;
                    }
                }
                else
                {
                    string packUri = $"pack://application:,,,/Assets/Backgrounds/{key}.jpg";
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.UriSource = new Uri(packUri, UriKind.Absolute);
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.EndInit();
                    imgSrc = bmp;
                }
            }
            catch
            {
                hasBg = false;
            }
        }

        App.ApplyThemePalette(_prefs.ActiveTheme, hasBg, _prefs.BackgroundOpacity);
        AppAmbientBgImage.Source = imgSrc;

        double targetOpacity = hasBg ? Math.Clamp(_prefs.BackgroundOpacity, 0.05, 0.90) : 0.0;
        if (animate && IsLoaded)
        {
            var anim = new DoubleAnimation(hasBg ? 0.0 : AppAmbientBgImage.Opacity, targetOpacity, TimeSpan.FromMilliseconds(280))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            AppAmbientBgImage.BeginAnimation(OpacityProperty, anim);
        }
        else
        {
            AppAmbientBgImage.BeginAnimation(OpacityProperty, null);
            AppAmbientBgImage.Opacity = targetOpacity;
        }

        HighlightActiveWallpaperCard(hasBg ? key : "none");
        UpdateChromeActiveIndicators(_activePage);
    }

    private void HighlightActiveWallpaperCard(string activeKey)
    {
        var accent = (Brush)Application.Current.Resources["AccentPrimaryBrush"];
        var subtle = (Brush)Application.Current.Resources["BorderSubtleBrush"];

        Button[] bgButtons = { BgBtnNone, BgBtnCastle, BgBtnFortress, BgBtnBanner, BgBtnCrest, BgBtnCustom };
        foreach (var b in bgButtons)
        {
            if (b == null) continue;
            bool isMatch = string.Equals(b.Tag?.ToString(), activeKey, StringComparison.OrdinalIgnoreCase);
            b.BorderBrush = isMatch ? accent : subtle;
        }
    }

    private void SelectAppIcon_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string rawKey) return;

        string iconKey = AppIconManager.NormalizeIconKey(rawKey);
        _prefs.ActiveAppIcon = iconKey;
        AppIconManager.ApplyCompleteAppIcon(this, _trayIcon, iconKey, updateSystemTouchpoints: true);
        HighlightActiveAppIconCard(iconKey);
        CommitSettingsAutoSave();

        string label = iconKey switch
        {
            AppIconManager.IconDark => LocalizationService.T(_prefs.UiLanguage, "IconDarkTitle"),
            AppIconManager.IconRed => LocalizationService.T(_prefs.UiLanguage, "IconRedTitle"),
            _ => LocalizationService.T(_prefs.UiLanguage, "IconGreenTitle")
        };
        SetFooter($"App icon updated: {label}");
    }

    private void HighlightActiveAppIconCard(string activeKey)
    {
        if (AppIconBtnGreen == null || AppIconBtnDark == null || AppIconBtnRed == null) return;

        string key = AppIconManager.NormalizeIconKey(activeKey);
        var accent = (Brush)Application.Current.Resources["AccentPrimaryBrush"];
        var subtle = (Brush)Application.Current.Resources["BorderSubtleBrush"];

        bool isGreen = key == AppIconManager.IconGreen;
        bool isDark = key == AppIconManager.IconDark;
        bool isRed = key == AppIconManager.IconRed;

        AppIconBtnGreen.BorderBrush = isGreen ? accent : subtle;
        AppIconBtnDark.BorderBrush = isDark ? accent : subtle;
        AppIconBtnRed.BorderBrush = isRed ? accent : subtle;

        AppIconCheckGreen.Visibility = isGreen ? Visibility.Visible : Visibility.Collapsed;
        AppIconCheckDark.Visibility = isDark ? Visibility.Visible : Visibility.Collapsed;
        AppIconCheckRed.Visibility = isRed ? Visibility.Visible : Visibility.Collapsed;
    }

    #endregion


    private void OpenYoqaizoGithub_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://github.com/Yoqaizo",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppendLog($"[WARN] Could not open GitHub link: {ex.Message}");
        }
    }

    #region In-App SHA-256 Self-Updater & Export/Import Config Backup

    // ---- Self-updater -------------------------------------------------------------------------------
    // One update interface: the SETTINGS -> Updates card (reused and extended). The title-bar "Update" pill
    // only appears for a verified newer stable release and opens that card. All network and file work runs
    // off the UI thread; the UI only receives throttled, real progress values.

    private CancellationTokenSource? _appUpdateCts;
    private bool _appUpdateBusy;

    /// <summary>Started once from Loaded: verify a just-finished update, then the bounded startup check.</summary>
    private async Task RunStartupUpdateFlowAsync()
    {
        try
        {
            var (outcome, pending) = await Task.Run(() => _appUpdateService.ResolvePendingUpdate());
            if (outcome == PendingUpdateOutcome.Completed && pending != null)
            {
                AppendLog($"[UPDATE] Robin Hood was updated from v{pending.FromVersion} to v{App.AppVersion} and verified.");
                ShowUpdateCardState($"Robin Hood v{App.AppVersion}", null, $"Updated successfully from v{pending.FromVersion}. Your library, settings and engines were kept.");
                SetFooter($"Updated to Robin Hood v{App.AppVersion}.");
                MessageBox.Show(this, $"Robin Hood was updated to v{App.AppVersion}.\n\nYour library, game settings and engines were kept.", "Robin Hood Update", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else if (outcome == PendingUpdateOutcome.NotApplied && pending != null)
            {
                AppendLog($"[UPDATE] The update to v{pending.ToVersion} was not installed (cancelled or failed); v{App.AppVersion} is unchanged.");
                MessageBox.Show(this, $"The update to v{pending.ToVersion} was not completed.\n\nRobin Hood v{App.AppVersion} is unchanged and works as before. You can try again from the Update button.",
                    "Robin Hood Update", MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            var info = await _appUpdateService.CheckOnStartupAsync(msg => Dispatcher.BeginInvoke(() => AppendLog(msg)));
            if (info != null && !_appUpdateBusy) ApplyUpdateCheckResult(info, fromStartup: true);
        }
        catch (Exception ex)
        {
            AppendLog($"[UPDATE] Startup update check skipped: {ex.Message}");
        }
    }

    /// <summary>Shows a check result. The title-bar button appears ONLY for a verified newer stable release.</summary>
    private void ApplyUpdateCheckResult(AppUpdateCheckResult info, bool fromStartup)
    {
        if (_appUpdateBusy) return;   // a running download/installation owns the card
        _pendingAppUpdate = info;
        bool available = AppUpdateService.ShouldOfferUpdate(info);
        SetTopUpdateButtonVisible(available);
        InstallAppUpdateBtn.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        AppUpdateRetryBtn.Visibility = Visibility.Collapsed;

        if (available)
        {
            ShowUpdateCardState($"Update available: Robin Hood v{info.LatestVersion}",
                $"Current v{App.AppVersion}  →  New v{info.LatestVersion}   ({FormatBytes(info.InstallerSizeBytes)})",
                $"Ready to download {info.InstallerFileName}. It is installed only if its SHA-256 matches the published checksum.");
            AppendLog($"[UPDATE] Robin Hood v{info.LatestVersion} is available — use the Update button.");
            SetFooter($"Update available: Robin Hood v{info.LatestVersion}");
        }
        else if (info.Status == UpdateCheckStatus.InvalidMetadata)
        {
            AppendLog($"[UPDATE] The latest release cannot be offered: {info.StatusDetail}");
            if (!fromStartup)
                ShowUpdateCardState($"Robin Hood v{App.AppVersion}", null, $"No installable update: {info.StatusDetail}");
        }
        else if (!fromStartup)
        {
            ShowUpdateCardState($"Robin Hood v{App.AppVersion}", null,
                info.Status == UpdateCheckStatus.NoReleases ? "No release has been published yet." : "You are running the latest version of Robin Hood.");
            SetFooter("Robin Hood is up to date.");
        }
    }

    private void ShowUpdateCardState(string title, string? versions, string status)
    {
        AppUpdateTitleText.Text = title;
        AppUpdateVersionsText.Text = versions ?? string.Empty;
        AppUpdateVersionsText.Visibility = versions == null ? Visibility.Collapsed : Visibility.Visible;
        AppUpdateStatusText.Text = status;
    }

    private void SetTopUpdateButtonVisible(bool visible)
    {
        if (visible && _pendingAppUpdate != null)
            TopUpdateBtn.ToolTip = $"Robin Hood v{_pendingAppUpdate.LatestVersion} is available";
        if (visible == (TopUpdateBtn.Visibility == Visibility.Visible)) return;
        TopUpdateBtn.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)   // one short fade-in; no looping animation
            TopUpdateBtn.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
    }

    private void TopUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        NavSettings.IsChecked = true;
        SetTabUpdates.IsChecked = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => AppUpdateCard.BringIntoView());
    }

    private async void CheckAppUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_appUpdateBusy) return;
        CheckAppUpdateBtn.IsEnabled = false;
        AppUpdateStatusText.Text = $"Checking GitHub Releases for {AppUpdateService.RepoOwner}/{AppUpdateService.PrimaryRepoName}...";
        try
        {
            ApplyUpdateCheckResult(await _appUpdateService.CheckForUpdateAsync(), fromStartup: false);
        }
        catch (UpdateNetworkException ex)
        {
            // A failed check is not "no update": say so plainly, keep any earlier result.
            AppUpdateStatusText.Text = $"Could not reach the release server ({ex.Message}). Check your connection and try again.";
            SetFooter("Update check failed.");
        }
        catch (Exception ex)
        {
            AppUpdateStatusText.Text = $"Update check failed: {ex.Message}";
            SetFooter("Update check failed.");
        }
        finally
        {
            CheckAppUpdateBtn.IsEnabled = !_appUpdateBusy;
        }
    }

    private void AppUpdateRetryBtn_Click(object sender, RoutedEventArgs e) => InstallAppUpdateBtn_Click(sender, e);

    private void AppUpdateCancelBtn_Click(object sender, RoutedEventArgs e)
    {
        AppUpdateCancelBtn.IsEnabled = false;
        AppUpdateStageText.Text = "Cancelling...";
        _appUpdateCts?.Cancel();
    }

    private async void InstallAppUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        var info = _pendingAppUpdate;
        if (_appUpdateBusy || info == null || !info.UpdateAvailable) return;

        _appUpdateBusy = true;
        _appUpdateCts = new CancellationTokenSource();
        SetUpdateButtonsBusy(true);
        AppUpdateProgressBar.Value = 0;
        AppUpdateProgressText.Text = string.Empty;
        AppUpdateStageText.Text = string.Empty;
        AppUpdateProgressPanel.Visibility = Visibility.Visible;
        AnimateFadeOnly(AppUpdateProgressPanel);

        bool handedOff = false;
        try
        {
            var progress = new Progress<UpdateProgress>(p =>
            {
                AppUpdateProgressBar.IsIndeterminate = p.BytesTotal <= 0;
                AppUpdateProgressBar.Value = p.Percent;
                AppUpdateStatusText.Text = p.Status;
                AppUpdateStageText.Text = p.Stage switch
                {
                    UpdateStage.Checksums => "Preparing",
                    UpdateStage.Downloading => "Downloading",
                    UpdateStage.Verifying => "Verifying",
                    _ => "Verified"
                };
                AppUpdateProgressText.Text = p.BytesTotal > 0 ? $"{FormatBytes(p.BytesDone)} of {FormatBytes(p.BytesTotal)}  ·  {p.Percent:0}%" : string.Empty;
            });

            string installer = await Task.Run(() => _appUpdateService.DownloadAndVerifyInstallerAsync(info, progress, _appUpdateCts.Token));

            // Verified. From here on the update cannot be cancelled half-way: hide Cancel.
            AppUpdateCancelBtn.Visibility = Visibility.Collapsed;

            // Save everything BEFORE handing over: if saving fails, do not update (no data at risk).
            FlushPendingAutoSaves(showBadges: false);
            _storageService.SaveLibrary(_library);
            _storageService.SavePreferences(_prefs);

            // Hand off to the verified installer. It replaces the files after Robin Hood exits, restores the
            // previous files itself if that fails, and relaunches Robin Hood after a successful update.
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "RobinHood.exe");
            string logPath = Path.Combine(_appUpdateService.StagingDirectoryFor(info.LatestVersion), "install.log");
            var plan = await Task.Run(() => AppUpdateService.PlanInstall(installer, logPath, exePath, AppUpdateService.FindRegisteredInstallations()));

            AppUpdateProgressBar.IsIndeterminate = false;
            AppUpdateProgressBar.Value = 100;
            AppUpdateStageText.Text = "Installing";
            AppUpdateStatusText.Text = plan.Silent
                ? "Verified. Installing — Robin Hood closes now, the installer shows its progress and restarts Robin Hood when it is done."
                : "Verified. This copy of Robin Hood is not installed, so the setup wizard opens to install the update.";

            // Only an in-place (silent) update is verified by the next launch; a portable copy whose wizard
            // may install elsewhere gets no record, so it never reports a false failure.
            if (plan.Silent)
            {
                var pending = new PendingUpdate
                {
                    FromVersion = App.AppVersion, ToVersion = info.LatestVersion, InstallerPath = installer,
                    InstallerSha256 = info.VerifiedSha256, Scope = plan.Scope, StartedUtc = DateTime.UtcNow
                };
                await Task.Run(() => _appUpdateService.WritePendingUpdate(pending));
            }

            string verified = info.VerifiedSha256;
            bool started = await Task.Run(() => AppUpdateService.LaunchInstaller(plan, verified, msg => Dispatcher.BeginInvoke(() => AppendLog(msg))));
            if (!started)
            {
                if (plan.Silent) await Task.Run(() => _appUpdateService.ResolvePendingUpdate());   // nothing started: clear the record
                throw new InvalidOperationException("The installer was not started (it changed after verification, Windows blocked it, or the permission prompt was declined). Nothing was changed.");
            }

            handedOff = true;
            AppendLog($"[UPDATE] Verified installer for v{info.LatestVersion} started ({plan.Scope}). Closing Robin Hood so it can replace the files.");
            try { Close(); }
            catch { Application.Current.Shutdown(); }   // the installer is running: never report a failure now
        }
        catch (OperationCanceledException)
        {
            AppUpdateStageText.Text = "Cancelled";
            AppUpdateStatusText.Text = "Download cancelled. Nothing was installed; the downloaded part is kept and Retry continues from there.";
            AppUpdateRetryBtn.Visibility = Visibility.Visible;
            SetFooter("Update cancelled.");
        }
        catch (Exception ex)
        {
            AppUpdateStageText.Text = "Not installed";
            AppUpdateStatusText.Text = $"Update not installed: {ex.Message}";
            AppUpdateRetryBtn.Visibility = Visibility.Visible;
            AppendLog($"[UPDATE] Update to v{info.LatestVersion} failed before installation: {ex.Message}");
            SetFooter("Update failed — Robin Hood is unchanged.");
        }
        finally
        {
            _appUpdateCts?.Dispose();
            _appUpdateCts = null;
            _appUpdateBusy = false;
            if (!handedOff) SetUpdateButtonsBusy(false);
        }
    }

    private void SetUpdateButtonsBusy(bool busy)
    {
        CheckAppUpdateBtn.IsEnabled = !busy;
        InstallAppUpdateBtn.Visibility = busy ? Visibility.Collapsed : (_pendingAppUpdate?.UpdateAvailable == true && AppUpdateRetryBtn.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed);
        if (busy) AppUpdateRetryBtn.Visibility = Visibility.Collapsed;
        AppUpdateCancelBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        AppUpdateCancelBtn.IsEnabled = busy;
        TopUpdateBtn.IsEnabled = true;
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1048576.0:0.0} MB" : bytes >= 1024 ? $"{bytes / 1024.0:0} KB" : $"{bytes} B";

    private void ExportAppBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        FlushPendingAutoSaves(showBadges: false);

        var dlg = new SaveFileDialog
        {
            Title = "Export Robin Hood Backup",
            Filter = "ZIP Archive (*.zip)|*.zip",
            FileName = $"RobinHood-Backup-{DateTime.Now:yyyyMMdd}.zip"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            string outZip = _storageService.ExportAppConfigBackup(dlg.FileName);
            FlashAutoSaveBadge(SettingsAutoSaveBadge);
            AppendLog($"[BACKUP] Exported app settings & library to {outZip}");
            SetFooter("App backup exported.");
            MessageBox.Show($"Backup saved cleanly to:\n{outZip}", "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Export failed:\n{ex.Message}", "Backup Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ImportAppBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Robin Hood Backup",
            Filter = "ZIP Archive (*.zip)|*.zip"
        };
        if (dlg.ShowDialog() != true) return;

        var confirm = MessageBox.Show(
            "Import this backup and replace your current Robin Hood settings and game library list?\n\nGame files on disk will NOT be modified.",
            "Confirm Backup Restore",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            FlushPendingAutoSaves(showBadges: false);
            var (prefsOk, gamesCount) = _storageService.ImportAppConfigBackup(dlg.FileName);

            // Reload preferences & library cleanly into live UI
            _prefs = _storageService.LoadPreferences();
            _prefs.ActiveAppIcon = AppIconManager.NormalizeIconKey(_prefs.ActiveAppIcon);

            _library.Clear();
            foreach (var g in _storageService.LoadLibrary())
                _library.Add(g);

            _uiSyncDepth++;
            try
            {
                AppMinimizeToTrayCheck.IsChecked = _prefs.MinimizeToTray;
                SteamApiKeyBox.Text = _prefs.SteamWebApiKey;
                SelectComboByTag(UiLanguageCombo, _prefs.UiLanguage);
                int bgPct = (int)Math.Round(Math.Clamp(_prefs.BackgroundOpacity, 0.05, 0.90) * 100.0);
                BgOpacitySlider.Value = Math.Clamp(bgPct, 5, 90);
                BgOpacityValueText.Text = $"{(int)BgOpacitySlider.Value}%";
            }
            finally
            {
                _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
            }

            ApplyUiLanguage(_prefs.UiLanguage);
            ApplyAmbientBackground(animate: true);
            ApplyConsoleVisibility(_prefs.HideActivityConsole, animate: false);
            AppIconManager.ApplyCompleteAppIcon(this, _trayIcon, _prefs.ActiveAppIcon, updateSystemTouchpoints: true);
            HighlightActiveAppIconCard(_prefs.ActiveAppIcon);
            LoadProfileToUi(_prefs.DefaultProfile);
            LoadLanToUi(_prefs.DefaultProfile);
            LoadAdvancedToUi(_prefs.DefaultProfile);
            ApplyLibraryFilter();
            ShowLibraryHomeShelf(animate: false);
            UpdateHomeTelemetryCards();
            _ = HydrateAllLibraryCoversOnStartupAsync();

            FlashAutoSaveBadge(SettingsAutoSaveBadge);
            AppendLog($"[BACKUP] Imported backup cleanly (Preferences: {(prefsOk ? "Yes" : "No")}, Games: {gamesCount}).");
            SetFooter($"Restored backup ({gamesCount} games).");
            MessageBox.Show($"Backup restored cleanly!\n\n- Preferences restored: {(prefsOk ? "Yes" : "No")}\n- Games loaded: {gamesCount}", "Restore Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Import failed:\n{ex.Message}", "Restore Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    #endregion
}
