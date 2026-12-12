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

    private async Task CheckForAppUpdateSilentlyOnStartupAsync()
    {
        try
        {
            await Task.Delay(2500);
            var info = await _appUpdateService.CheckForUpdateAsync();
            _pendingAppUpdate = info;
            if (info.UpdateAvailable)
            {
                AppUpdateTitleText.Text = $"Update Available: v{info.LatestVersion} (Current: v{App.AppVersion})";
                // Same rule as the manual check: offer Install only when the update can pass verification.
                bool verifiable = !string.IsNullOrWhiteSpace(info.InstallerDownloadUrl) && !string.IsNullOrWhiteSpace(info.ChecksumsDownloadUrl);
                AppUpdateStatusText.Text = verifiable
                    ? $"A verified update is ready to download from GitHub Releases ({info.TagName})."
                    : $"Version v{info.LatestVersion} is available on GitHub ({info.TagName}).";
                InstallAppUpdateBtn.Visibility = verifiable ? Visibility.Visible : Visibility.Collapsed;
                AppendLog($"[UPDATE] Robin Hood v{info.LatestVersion} is available in SETTINGS -> Updates & Backup.");
                SetFooter($"Update available: Robin Hood v{info.LatestVersion}");
            }
        }
        catch { }
    }

    private async void CheckAppUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        CheckAppUpdateBtn.IsEnabled = false;
        AppUpdateStatusText.Text = $"Checking GitHub Releases for {AppUpdateService.RepoOwner}/{AppUpdateService.PrimaryRepoName}...";
        try
        {
            var info = await _appUpdateService.CheckForUpdateAsync();
            _pendingAppUpdate = info;

            if (info.UpdateAvailable)
            {
                AppUpdateTitleText.Text = $"Update Available: v{info.LatestVersion} (Current: v{App.AppVersion})";
                bool hasInstaller = !string.IsNullOrWhiteSpace(info.InstallerDownloadUrl);
                bool verifiable = hasInstaller && !string.IsNullOrWhiteSpace(info.ChecksumsDownloadUrl);
                AppUpdateStatusText.Text = !hasInstaller
                    ? $"Version v{info.LatestVersion} is available on GitHub."
                    : verifiable
                        ? $"Ready to download {info.InstallerFileName}. It is installed only if its SHA-256 matches the published checksum."
                        : $"Version v{info.LatestVersion} has no published SHA-256 checksum, so it cannot be verified. Download it from the GitHub release page instead.";
                // Only offer the button when the update can actually pass verification.
                InstallAppUpdateBtn.Visibility = verifiable ? Visibility.Visible : Visibility.Collapsed;
                SetFooter($"Update available: v{info.LatestVersion}");
            }
            else
            {
                AppUpdateTitleText.Text = $"Robin Hood v{App.AppVersion}";
                AppUpdateStatusText.Text = "You are running the latest version of Robin Hood.";
                InstallAppUpdateBtn.Visibility = Visibility.Collapsed;
                SetFooter("Robin Hood is up to date.");
            }
        }
        catch (Exception ex)
        {
            AppUpdateStatusText.Text = $"Update check failed: {ex.Message}";
            SetFooter("Update check failed.");
        }
        finally
        {
            CheckAppUpdateBtn.IsEnabled = true;
        }
    }

    private async void InstallAppUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingAppUpdate == null || string.IsNullOrWhiteSpace(_pendingAppUpdate.InstallerDownloadUrl))
            return;

        CheckAppUpdateBtn.IsEnabled = false;
        InstallAppUpdateBtn.IsEnabled = false;
        AppUpdateProgressBar.Visibility = Visibility.Visible;
        AppUpdateProgressBar.Value = 0;

        try
        {
            var progress = new Progress<(double Percent, string Status)>(p =>
            {
                AppUpdateProgressBar.Value = p.Percent;
                AppUpdateStatusText.Text = p.Status;
                SetFooter(p.Status);
            });

            string verifiedSetupExe = await _appUpdateService.DownloadAndVerifyInstallerAsync(_pendingAppUpdate, progress);
            AppUpdateService.LaunchInstaller(verifiedSetupExe);
            Close();
        }
        catch (Exception ex)
        {
            AppUpdateStatusText.Text = $"Update failed: {ex.Message}";
            MessageBox.Show($"Could not install update:\n\n{ex.Message}", "Robin Hood Updater", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            CheckAppUpdateBtn.IsEnabled = true;
            InstallAppUpdateBtn.IsEnabled = true;
        }
    }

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
