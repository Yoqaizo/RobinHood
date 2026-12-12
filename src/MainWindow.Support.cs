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
    #region Built-In Engine Access

    /// <summary>
    /// Returns the built-in Detanup01/gbe_fork engine, lazily unpacking it from inside RobinHood.exe
    /// on first use and transparently self-healing afterwards. Every patch, fix and lobby action
    /// routes through here, so the engine is always ready on the very first click.
    /// </summary>
    private async Task<InstalledCoreInfo> GetReadyEngineAsync()
    {
        _builtInEngine = await _engineService.EnsureEngineReadyAsync(
            msg => Dispatcher.Invoke(() => AppendLog(msg)));
        return _builtInEngine;
    }

    /// <summary>
    /// Returns the engine only when it is already unpacked on disk, never paying a first-run
    /// extraction cost. Used by debounced background auto-saves.
    /// </summary>
    private InstalledCoreInfo? PeekReadyEngine()
    {
        _builtInEngine ??= _engineService.TryPeekReadyEngine();
        return _builtInEngine;
    }

    #endregion

    #region Saves & Playtime Helpers

    private void RefreshSavesView()
    {
        if (_currentGame == null)
        {
            SaveDirPathText.Text = _storageService.GlobalGseSavesDir;
            PlaytimeValueText.Text = "No game selected";
            AchProgressText.Text = "0 / 0 Unlocked — 0%";
            AchProgressBar.Value = 0;
            return;
        }

        SaveDirPathText.Text = _storageService.GetGameSaveDirectory(_currentGame);
        PlaytimeValueText.Text = _storageService.ReadPlaytimeText(_currentGame);

        var (unlocked, total, _) = _storageService.ReadAchievementProgress(_currentGame);
        double pct = total > 0 ? (double)unlocked / total * 100.0 : 0.0;
        AchProgressText.Text = $"{unlocked} / {total} Unlocked — {pct:0.0}%";
        AchProgressBar.Value = pct;
    }

    private void RefreshSavesInfo_Click(object sender, RoutedEventArgs e) => RefreshSavesView();

    private void OpenGameSaves_Click(object sender, RoutedEventArgs e)
    {
        string dir = _currentGame != null
            ? _storageService.GetGameSaveDirectory(_currentGame)
            : _storageService.GlobalGseSavesDir;

        if (!Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
    }

    private void OpenGlobalGseSaves_Click(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(_storageService.GlobalGseSavesDir))
            Directory.CreateDirectory(_storageService.GlobalGseSavesDir);

        Process.Start(new ProcessStartInfo { FileName = _storageService.GlobalGseSavesDir, UseShellExecute = true });
    }

    private void BackupSavesZip_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGame == null)
        {
            MessageBox.Show("Select a game in LIBRARY first.", "Backup Saves", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Save Backup Archive",
            Filter = "ZIP Archive (*.zip)|*.zip",
            FileName = $"{_currentGame.Name}_Saves_{DateTime.Now:yyyyMMdd}.zip"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            string zip = _storageService.BackupGameSavesToZip(_currentGame, dlg.FileName);
            AppendLog($"[SAVES] Backed up saves to {zip}");
            MessageBox.Show($"Saves backed up cleanly to:\n{zip}", "Backup Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Backup failed:\n{ex.Message}", "Backup Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    #endregion

    #region Support Auto-Fixes & Live Health Diagnostics
    private void RefreshFixesViewState()
    {
        string? gameDir = _currentGame?.GameDirectory;
        FixesTargetGameText.Text = _currentGame != null
            ? $"{_currentGame.Name} — {_currentGame.GameDirectory}"
            : "Select game folder on Fix";

        _ = RefreshSupportHealthBadgesAsync(gameDir);
    }

    private async Task RefreshSupportHealthBadgesAsync(string? gameDir)
    {
        try
        {
            var report = await Task.Run(() => _troubleshooter.InspectGameHealth(gameDir));
            if (!string.Equals(_currentGame?.GameDirectory, gameDir, StringComparison.OrdinalIgnoreCase))
                return;

            static SolidColorBrush MakeBrush(string hex) => new((Color)ColorConverter.ConvertFromString(hex));

            SupportHealthText.Text = report.OverallLabel;
            var overallBrush = MakeBrush(report.OverallColorHex);
            SupportHealthText.Foreground = overallBrush;
            SupportHealthDot.Fill = overallBrush;

            Fix1StatusText.Text = report.OverlayStatus;
            Fix1StatusText.Foreground = MakeBrush(report.OverlayColorHex);

            Fix2StatusText.Text = report.RegistryStatus;
            Fix2StatusText.Foreground = MakeBrush(report.RegistryColorHex);

            Fix3StatusText.Text = report.OnlineFixStatus;
            Fix3StatusText.Foreground = MakeBrush(report.OnlineFixColorHex);

            Fix4StatusText.Text = report.EosStatus;
            Fix4StatusText.Foreground = MakeBrush(report.EosColorHex);

            Fix5StatusText.Text = report.ConflictStatus;
            Fix5StatusText.Foreground = MakeBrush(report.ConflictColorHex);
        }
        catch { }
    }

    private string? ResolveFixTargetFolder(string dialogTitle)
    {
        if (_currentGame != null && Directory.Exists(_currentGame.GameDirectory))
            return _currentGame.GameDirectory;

        var dlg = new OpenFolderDialog { Title = dialogTitle };
        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }

    /// <summary>
    /// Fixes #1 and #2 deploy Next-Gen binaries (Experimental steam_api, steamclient stubs, overlay
    /// renderers). In a folder where Legacy Stable is deployed that would mix two engines, so refuse.
    /// </summary>
    private bool RefuseNextGenFixOnLegacy(string folder)
    {
        static string? Norm(string? p)
        {
            try { return string.IsNullOrWhiteSpace(p) ? null : Path.GetFullPath(p).TrimEnd('\\') + "\\"; }
            catch { return null; }
        }
        string? target = Norm(folder);
        // The folder itself or any subfolder of a library game (e.g. bin\x64 of a Legacy game).
        var owner = target == null ? null : _library.FirstOrDefault(g =>
            Norm(g.GameDirectory) is string root && target.StartsWith(root, StringComparison.OrdinalIgnoreCase));
        if (owner?.IsPatched == true && owner.AppliedBackend == EngineBackend.LegacyStable)
        {
            AppendLog($"[FIX] Skipped: {owner.Name} uses Legacy Stable, and this fix deploys Next-Gen files.");
            MessageBox.Show(L("FixNeedsNextGen"), "Legacy Stable", MessageBoxButton.OK, MessageBoxImage.Information);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Runs a fix under the same gate as patching, Undo All and the settings sync: fixes write into
    /// the game folder and its rollback journal, so they must never interleave with those operations.
    /// </summary>
    private async Task<T> RunFixExclusiveAsync<T>(Func<Task<T>> fix)
    {
        await _diskSyncGate.WaitAsync();
        try { return await fix(); }
        finally { _diskSyncGate.Release(); }
    }

    private void ReportFixFailure(string title, Exception ex)
    {
        AppendLog($"[ERROR] {title} failed: {ex.Message}");
        SetFooter($"{title} failed.");
        MessageBox.Show($"{title} failed:\n{ex.Message}", title, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private async void FixOverlay126Btn_Click(object sender, RoutedEventArgs e)
    {
        string? folder = ResolveFixTargetFolder("Select Game Folder for Steam Overlay Error 126 Fix");
        if (string.IsNullOrEmpty(folder)) return;
        if (RefuseNextGenFixOnLegacy(folder)) return;

        Fix1Btn.IsEnabled = false;
        try
        {
            var profile = (_currentGame?.Config ?? _prefs.DefaultProfile).Clone();
            var engine = await GetReadyEngineAsync();
            var result = await RunFixExclusiveAsync(() => _troubleshooter.FixOverlayError126Async(folder, engine, profile, msg =>
                Dispatcher.Invoke(() => AppendLog(msg))));

            if (_currentGame != null && _currentGame.GameDirectory.Equals(folder, StringComparison.OrdinalIgnoreCase))
            {
                _currentGame.Config.EnableExperimentalOverlay = true;
                _currentGame.Config.HookDelaySec = profile.HookDelaySec;
                UpdateGameBadges(_currentGame);
            }

            RefreshFixesViewState();
            SetFooter(result.Summary);
            MessageBox.Show(result.Summary, "Steam Overlay Fix", MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            ReportFixFailure("Steam Overlay Fix", ex);
        }
        finally
        {
            Fix1Btn.IsEnabled = true;
        }
    }

    private async void FixRegQueryBtn_Click(object sender, RoutedEventArgs e)
    {
        string? folder = ResolveFixTargetFolder("Select Game Folder for RegQueryValueExW Fix");
        if (string.IsNullOrEmpty(folder)) return;
        if (RefuseNextGenFixOnLegacy(folder)) return;

        Fix2Btn.IsEnabled = false;
        try
        {
            var engine = await GetReadyEngineAsync();
            var result = await RunFixExclusiveAsync(() => _troubleshooter.FixRegQueryValueExWAsync(folder, engine, msg =>
                Dispatcher.Invoke(() => AppendLog(msg))));

            if (_currentGame != null && _currentGame.GameDirectory.Equals(folder, StringComparison.OrdinalIgnoreCase))
                UpdateGameBadges(_currentGame);

            RefreshFixesViewState();
            SetFooter(result.Summary);
            MessageBox.Show(result.Summary, "RegQueryValueExW Fix", MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            ReportFixFailure("RegQueryValueExW Fix", ex);
        }
        finally
        {
            Fix2Btn.IsEnabled = true;
        }
    }

    private async void FixOnlineFixInterfaceBtn_Click(object sender, RoutedEventArgs e)
    {
        string? folder = ResolveFixTargetFolder("Select Game Folder for OnlineFix Interface Fix");
        if (string.IsNullOrEmpty(folder)) return;

        Fix3Btn.IsEnabled = false;
        try
        {
            var profile = (_currentGame?.Config ?? _prefs.DefaultProfile).Clone();
            var result = await RunFixExclusiveAsync(() => _troubleshooter.FixEpicOnlineServicesAsync(folder, profile, cleanOnlineFix: true, msg =>
                Dispatcher.Invoke(() => AppendLog(msg))));

            if (_currentGame != null && _currentGame.GameDirectory.Equals(folder, StringComparison.OrdinalIgnoreCase))
                UpdateGameBadges(_currentGame);

            RefreshFixesViewState();
            SetFooter(result.Summary);
            MessageBox.Show(result.Summary, "OnlineFix Interface / EOS Fix", MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            ReportFixFailure("Epic / OnlineFix Fix", ex);
        }
        finally
        {
            Fix3Btn.IsEnabled = true;
        }
    }

    private async void FixEosConnectBtn_Click(object sender, RoutedEventArgs e)
    {
        string? folder = ResolveFixTargetFolder("Select Game Folder for EOS_Connect Fix");
        if (string.IsNullOrEmpty(folder)) return;

        Fix4Btn.IsEnabled = false;
        try
        {
            var profile = (_currentGame?.Config ?? _prefs.DefaultProfile).Clone();
            var result = await RunFixExclusiveAsync(() => _troubleshooter.FixEpicOnlineServicesAsync(folder, profile, cleanOnlineFix: false, msg =>
                Dispatcher.Invoke(() => AppendLog(msg))));

            if (_currentGame != null && _currentGame.GameDirectory.Equals(folder, StringComparison.OrdinalIgnoreCase))
                UpdateGameBadges(_currentGame);

            RefreshFixesViewState();
            SetFooter(result.Summary);
            MessageBox.Show(result.Summary, "EOS_Connect Fix", MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            ReportFixFailure("EOS Connect Fix", ex);
        }
        finally
        {
            Fix4Btn.IsEnabled = true;
        }
    }

    private async void FixUnsteamConflictBtn_Click(object sender, RoutedEventArgs e)
    {
        string? folder = ResolveFixTargetFolder("Select Game Folder to Clean Unsteam / OnlineFix Conflicts");
        if (string.IsNullOrEmpty(folder)) return;

        Fix5Btn.IsEnabled = false;
        try
        {
            var result = await RunFixExclusiveAsync(() => _troubleshooter.FixUnsteamAndOnlineFixConflictsAsync(folder, msg =>
                Dispatcher.Invoke(() => AppendLog(msg))));

            if (_currentGame != null && _currentGame.GameDirectory.Equals(folder, StringComparison.OrdinalIgnoreCase))
                UpdateGameBadges(_currentGame);

            RefreshFixesViewState();
            SetFooter(result.Summary);
            MessageBox.Show(result.Summary, "Unsteam / OnlineFix Cleaner", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ReportFixFailure("Unsteam / OnlineFix Cleaner", ex);
        }
        finally
        {
            Fix5Btn.IsEnabled = true;
        }
    }

    #endregion
}
