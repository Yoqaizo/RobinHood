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
    #region Library Home Shelf, Game Detail View, Drag & Drop & Scanning

    private void SidebarAllGamesBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowLibraryHomeShelf(animate: true);
    }

    private void ShowLibraryHomeShelf(bool animate)
    {
        _currentGame = null;
        _uiSyncDepth++;
        try
        {
            SidebarGamesList.SelectedItem = null;
            LibGameDetail.Visibility = Visibility.Collapsed;
            LibHomeShelf.Visibility = Visibility.Visible;
            UpdateShelfEmptyState();
            HighlightActiveAppIconCard(_prefs.ActiveAppIcon);
            UpdateChromeActiveIndicators(_activePage);
            RefreshFixesViewState();
        }
        finally
        {
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }

        if (animate && IsLoaded)
            AnimateSubViewIn(LibHomeShelf, LibHomeShelfTransform);
    }

    private void UpdateShelfEmptyState()
    {
        bool hasGames = _filteredLibrary.Count > 0;
        EmptyLibraryDropBanner.Visibility = hasGames ? Visibility.Collapsed : Visibility.Visible;
        ShelfScrollViewer.Visibility = hasGames ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SidebarGamesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        if (SidebarGamesList.SelectedItem is ManagedGameEntry game && !ReferenceEquals(game, _currentGame))
            SelectGame(game, animate: true);
    }

    private void LibrarySelectGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is ManagedGameEntry game)
            SelectGame(game, animate: true);
    }

    private void LibraryRemoveGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is ManagedGameEntry game)
        {
            _library.Remove(game);
            ApplyLibraryFilter();
            if (_currentGame == game)
                ShowLibraryHomeShelf(animate: true);
            _storageService.SaveLibrary(_library);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0)
            return;

        string first = dropped[0];

        if (_activePage == "Home")
        {
            await RunHomeQuickAutoPatchAsync(first);
            return;
        }
        SwitchFullPage("Library", recordHistory: true);
        await LoadAndAnalyzeGameAsync(first);
    }

    private async void BrowseGameFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select a Steam Game Folder" };
        if (dlg.ShowDialog() == true)
        {
            SwitchFullPage("Library", recordHistory: true);
            await LoadAndAnalyzeGameAsync(dlg.FolderName);
        }
    }

    private void PickExeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGame == null) return;

        var dlg = new OpenFileDialog
        {
            Title = "Select Game Main Executable (.exe)",
            Filter = "Executable Files (*.exe)|*.exe",
            InitialDirectory = Directory.Exists(_currentGame.GameDirectory) ? _currentGame.GameDirectory : ""
        };

        if (dlg.ShowDialog() == true)
        {
            _currentGame.ExecutablePath = dlg.FileName;
            UpdateGameBadges(_currentGame);
            _storageService.SaveLibrary(_library);
            AppendLog($"[TARGET] Manual EXE selected: {Path.GetFileName(dlg.FileName)}");
        }
    }

    private void PatchModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSyncingUi || _currentGame == null || PatchModeCombo.SelectedIndex < 0) return;

        _currentGame.PatchMode = (PatchMode)PatchModeCombo.SelectedIndex;
        if (_currentGame.PatchMode == PatchMode.ExperimentalOverlay)
            _currentGame.Config.EnableExperimentalOverlay = true;
        else if (_currentGame.PatchMode == PatchMode.RegularStable)
            _currentGame.Config.EnableExperimentalOverlay = false;

        _storageService.SaveLibrary(_library);
    }

    private async Task LoadAndAnalyzeGameAsync(string path)
    {
        try
        {
            SetFooter("Scanning game directory...");
            AppendLog($"[SCAN] Analyzing target: {path}");

            var scanned = await Task.Run(() => _scannerService.ScanGameFolder(path, _prefs.DefaultProfile));

            var existing = _library.FirstOrDefault(g =>
                g.GameDirectory.Equals(scanned.GameDirectory, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                existing.DetectedDlls = scanned.DetectedDlls;
                existing.IsPatched = scanned.IsPatched;
                if (string.IsNullOrWhiteSpace(existing.ExecutablePath))
                    existing.ExecutablePath = scanned.ExecutablePath;
                if (string.IsNullOrWhiteSpace(existing.AppId))
                    existing.AppId = scanned.AppId;
                if (scanned.IsPatched)
                    existing.Config = scanned.Config;
                scanned = existing;
            }
            else
            {
                _library.Insert(0, scanned);
            }

            ApplyLibraryFilter();
            _ = _coverCache.HydrateGameCoverAsync(scanned);
            SelectGame(scanned, animate: true);
            AppendLog($"[SCAN] Detected {scanned.DetectedDlls.Count} steam_api binary(s), EXE: {Path.GetFileName(scanned.ExecutablePath)}");

            if (string.IsNullOrWhiteSpace(scanned.AppId) || string.IsNullOrWhiteSpace(scanned.CoverImageUrl))
                await AutoIdentifyCurrentGameAsync();

            _storageService.SaveLibrary(_library);
            SetFooter($"Loaded: {scanned.Name}");
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Scan failed: {ex.Message}");
            SetFooter("Scan failed.");
        }
    }

    private void SelectGame(ManagedGameEntry game, bool animate)
    {
        _currentGame = game;
        _uiSyncDepth++;
        try
        {
            SidebarGamesList.SelectedItem = game;
            LibHomeShelf.Visibility = Visibility.Collapsed;
            LibGameDetail.Visibility = Visibility.Visible;

            SelectedGameTitleText.Text = string.IsNullOrWhiteSpace(game.Name) ? "Unnamed Game" : game.Name;
            SelectedGamePathText.Text = game.GameDirectory;
            AppIdTextBox.Text = game.AppId;
            PatchModeCombo.SelectedIndex = (int)game.PatchMode;
            GameLaunchArgsBox.Text = game.LaunchArguments ?? string.Empty;
            GameRunAsAdminCheck.IsChecked = game.RunAsAdmin;

            UpdateGameBadges(game);
            LoadCoverImageForGame(game);
            LoadLanToUi(game.Config);
            LoadAdvancedToUi(game.Config);
            LoadExistingAchievementsPreview(game);
            UpdateChromeActiveIndicators(_activePage);
            RefreshFixesViewState();
        }
        finally
        {
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }

        if (animate && IsLoaded)
            AnimateSubViewIn(LibGameDetail, LibGameDetailTransform);
    }

    private void UpdateGameBadges(ManagedGameEntry game)
    {
        if (game.IsPatched)
        {
            PatchStatusBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#213D1C"));
            PatchStatusText.Text = "PATCHED";
            PatchStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#59BF40"));
        }
        else
        {
            PatchStatusBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2B313B"));
            PatchStatusText.Text = "ORIGINAL";
            PatchStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8B929A"));
        }

        string dllSummary = game.DetectedDlls.Count == 0
            ? "DLLs: None"
            : $"DLLs: {string.Join(", ", game.DetectedDlls.Select(d => $"{d.FileName} {d.Architecture}"))}";

        DetectedDllsSummaryText.Text = dllSummary;
        DetectedExeText.Text = string.IsNullOrEmpty(game.ExecutablePath)
            ? "EXE: Not found"
            : $"EXE: {Path.GetFileName(game.ExecutablePath)}";
        DetectedDlcCountText.Text = game.Config.Dlcs.Count.ToString();

        string pt = _storageService.ReadPlaytimeText(game);
        HeroPlaytimeText.Text = pt.StartsWith("No playtime", StringComparison.OrdinalIgnoreCase) ? "0m" : pt;

        var jStats = _journalService.GetStats(game.GameDirectory);
        if (jStats.HasAnyChanges)
        {
            JournalSummaryText.Text = $"{jStats.ReplacedCount} bak • {jStats.CreatedFilesCount} new";
            JournalSummaryText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E5A93C"));
            RestoreOriginalBtn.IsEnabled = true;
        }
        else
        {
            JournalSummaryText.Text = "Clean";
            JournalSummaryText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8B929A"));
            RestoreOriginalBtn.IsEnabled = game.IsPatched;
        }
    }

    private void LoadCoverImageForGame(ManagedGameEntry game)
    {
        if (game.CoverBitmap != null)
        {
            GameCoverImage.Source = game.CoverBitmap;
            if (IsLoaded)
            {
                GameCoverImage.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.0, 0.90, TimeSpan.FromMilliseconds(220))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
            }
            return;
        }

        GameCoverImage.Source = null;
        _ = LoadCoverImageAsync(game);
    }

    private async Task LoadCoverImageAsync(ManagedGameEntry game)
    {
        try
        {
            await _coverCache.HydrateGameCoverAsync(game);
            if (ReferenceEquals(_currentGame, game) && game.CoverBitmap != null)
            {
                GameCoverImage.Source = game.CoverBitmap;
                if (IsLoaded)
                {
                    GameCoverImage.BeginAnimation(OpacityProperty,
                        new DoubleAnimation(0.0, 0.90, TimeSpan.FromMilliseconds(240))
                        {
                            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                        });
                }
            }
        }
        catch { }
    }

    private async Task HydrateAllLibraryCoversOnStartupAsync()
    {
        try
        {
            var snapshot = _library.ToList();
            if (snapshot.Count == 0) return;

            // Step 1: Hydrate all games that already have AppId or CoverImageUrl (disk cache = instant, multi-CDN for uncached)
            await _coverCache.HydrateLibraryCoversAsync(snapshot);

            // Step 2: For any saved game STILL missing a cover (e.g. empty AppId or broken old URL), resolve via Steam Store API & cache!
            var needMetadata = snapshot.Where(g => g.CoverBitmap == null && (string.IsNullOrWhiteSpace(g.AppId) || string.IsNullOrWhiteSpace(g.CoverImageUrl))).ToList();
            if (needMetadata.Count > 0)
            {
                bool changed = false;
                foreach (var g in needMetadata)
                {
                    await EnrichMetadataSilentlyAsync(g);
                    await _coverCache.HydrateGameCoverAsync(g);
                    if (!string.IsNullOrWhiteSpace(g.CoverImageUrl) || !string.IsNullOrWhiteSpace(g.AppId))
                        changed = true;
                }
                if (changed)
                    _storageService.SaveLibrary(_library);
            }
        }
        catch { }
    }

    #endregion

    #region Steam Metadata, DLC Resolver & Achievements Studio

    private async void AutoIdentifyBtn_Click(object sender, RoutedEventArgs e)
    {
        await AutoIdentifyCurrentGameAsync();
    }

    private async Task AutoIdentifyCurrentGameAsync()
    {
        if (_currentGame == null) return;

        AutoIdentifyBtn.IsEnabled = false;
        try
        {
            SetFooter("Querying Steam Store API...");
            SteamGameMetadata? meta = null;

            string normalizedInputId = StorageService.NormalizeSteamAppId(AppIdTextBox.Text);
            if (!string.IsNullOrEmpty(normalizedInputId))
            {
                AppIdTextBox.Text = normalizedInputId;
                AppendLog($"[STEAM] Fetching metadata for AppID {normalizedInputId}...");
                meta = await _steamService.FetchByAppIdAsync(normalizedInputId);
            }

            if (meta == null)
            {
                string query = !string.IsNullOrWhiteSpace(_currentGame.Name)
                    ? _currentGame.Name
                    : Path.GetFileNameWithoutExtension(_currentGame.ExecutablePath);
                AppendLog($"[STEAM] Searching Steam Store for '{SteamMetadataService.CleanGameQueryName(query)}'...");
                meta = await _steamService.SearchByNameAsync(query);
            }

            if (meta != null)
            {
                _currentGame.AppId = meta.AppId;
                _currentGame.Name = meta.Name;
                _currentGame.CoverImageUrl = meta.HeaderImageUrl;
                _currentGame.Config.SupportedLanguages = meta.SupportedLanguages;

                if (meta.Dlcs.Count > 0 && _currentGame.Config.Dlcs.Count == 0)
                {
                    _currentGame.Config.Dlcs = meta.Dlcs;
                    if (meta.Dlcs.Count <= 15)
                        await _steamService.ResolveRealDlcNamesAsync(_currentGame.Config.Dlcs, msg => Dispatcher.Invoke(() => AppendLog(msg)));
                }

                await _coverCache.HydrateGameCoverAsync(_currentGame, forceRefresh: false);
                SelectGame(_currentGame, animate: false);
                ApplyLibraryFilter();
                _storageService.SaveLibrary(_library);
                AppendLog($"[STEAM] Matched '{meta.Name}' (AppID: {meta.AppId}, DLCs: {meta.Dlcs.Count}).");
                SetFooter($"Identified: {meta.Name}");
            }
            else
            {
                AppendLog("[WARN] Could not auto-match game on Steam Store. Enter AppID manually and click Fetch.");
                SetFooter("No Steam match found.");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[WARN] Steam API error: {ex.Message}");
        }
        finally
        {
            AutoIdentifyBtn.IsEnabled = true;
        }
    }

    private async void ResolveDlcNamesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentDlcs.Count == 0) return;

        ResolveDlcNamesBtn.IsEnabled = false;
        try
        {
            SetFooter("Resolving real DLC titles...");
            int count = await _steamService.ResolveRealDlcNamesAsync(_currentDlcs, msg => Dispatcher.Invoke(() => AppendLog(msg)));
            if (count > 0) CommitAdvancedAutoSave();
            SetFooter($"Resolved {count} DLC titles.");
        }
        finally
        {
            ResolveDlcNamesBtn.IsEnabled = true;
        }
    }

    private async void FetchAchievementsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGame == null || string.IsNullOrWhiteSpace(_currentGame.AppId))
        {
            MessageBox.Show("Select a game with a valid Steam AppID in LIBRARY first.", "Achievements", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        FetchAchievementsBtn.IsEnabled = false;
        try
        {
            SetFooter($"Fetching achievements for {_currentGame.AppId}...");
            string settingsDir = GameScannerService.FindExistingSettingsDir(_currentGame.GameDirectory, _currentGame.DetectedDlls)
                                 ?? (_currentGame.DetectedDlls.Count > 0 && _currentGame.PatchMode != PatchMode.ColdClientLoader
                                     ? Path.Combine(_currentGame.DetectedDlls[0].Directory, "steam_settings")
                                     : Path.Combine(_currentGame.GameDirectory, "steam_settings"));

            var (achCount, statsCount, items) = await _steamService.GenerateAchievementsAndStatsFilesAsync(
                _currentGame.GameDirectory,
                settingsDir,
                _currentGame.AppId,
                _prefs.SteamWebApiKey,
                _journalService,
                msg => Dispatcher.Invoke(() => AppendLog(msg)));

            var (_, _, unlockedSet) = _storageService.ReadAchievementProgress(_currentGame);
            _currentAchievements.Clear();
            foreach (var it in items)
            {
                it.Unlocked = unlockedSet.Contains(it.ApiName);
                _currentAchievements.Add(it);
            }

            UpdateGameBadges(_currentGame);
            SetFooter($"Generated achievements.json — {achCount} items, {statsCount} stats.");
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Achievements fetch failed: {ex.Message}");
        }
        finally
        {
            FetchAchievementsBtn.IsEnabled = true;
        }
    }

    private void ImportAchievementsJsonBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGame == null)
        {
            MessageBox.Show("Select a game in LIBRARY first.", "Import JSON", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Import achievements.json or stats.json",
            Filter = "JSON Files (*.json)|*.json"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            string fn = Path.GetFileName(dlg.FileName).ToLowerInvariant();
            string targetName = fn.Contains("stat") ? "stats.json" : "achievements.json";
            string settingsDir = GameScannerService.FindExistingSettingsDir(_currentGame.GameDirectory, _currentGame.DetectedDlls)
                                 ?? Path.Combine(_currentGame.GameDirectory, "steam_settings");

            var manifest = _journalService.LoadOrCreateManifest(_currentGame.GameDirectory);
            _journalService.CopyFileTracked(_currentGame.GameDirectory, manifest, dlg.FileName, Path.Combine(settingsDir, targetName), AppendLog);
            _journalService.SaveManifest(_currentGame.GameDirectory, manifest);

            LoadExistingAchievementsPreview(_currentGame);
            UpdateGameBadges(_currentGame);
            AppendLog($"[IMPORT] Imported {targetName} into steam_settings.");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Import failed:\n{ex.Message}", "Import Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LoadExistingAchievementsPreview(ManagedGameEntry game)
    {
        _currentAchievements.Clear();
        try
        {
            string? settingsDir = GameScannerService.FindExistingSettingsDir(game.GameDirectory, game.DetectedDlls);
            if (string.IsNullOrEmpty(settingsDir)) return;
            string schemaPath = Path.Combine(settingsDir, "achievements.json");
            if (!File.Exists(schemaPath)) return;

            var (_, _, unlockedSet) = _storageService.ReadAchievementProgress(game);
            using var doc = JsonDocument.Parse(File.ReadAllText(schemaPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                string api = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                string disp = el.TryGetProperty("displayName", out var d) ? d.GetString() ?? api : api;
                string desc = el.TryGetProperty("description", out var ds) ? ds.GetString() ?? "" : "";
                double pct = el.TryGetProperty("unlock_percentage", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0;

                _currentAchievements.Add(new AchievementPreviewItem
                {
                    ApiName = api,
                    DisplayName = disp,
                    Description = desc,
                    GlobalPercent = pct,
                    Unlocked = unlockedSet.Contains(api)
                });
            }
        }
        catch { }
    }

    private async Task EnrichMetadataSilentlyAsync(ManagedGameEntry game)
    {
        try
        {
            SteamGameMetadata? meta = !string.IsNullOrWhiteSpace(game.AppId)
                ? await _steamService.FetchByAppIdAsync(game.AppId)
                : await _steamService.SearchByNameAsync(game.Name);

            if (meta != null)
            {
                game.AppId = meta.AppId;
                game.Name = meta.Name;
                game.CoverImageUrl = meta.HeaderImageUrl;
                game.Config.SupportedLanguages = meta.SupportedLanguages;
                if (meta.Dlcs.Count > 0 && game.Config.Dlcs.Count == 0)
                    game.Config.Dlcs = meta.Dlcs;
            }
            else if (!string.IsNullOrWhiteSpace(game.AppId) && string.IsNullOrWhiteSpace(game.CoverImageUrl))
            {
                string cleanId = StorageService.NormalizeSteamAppId(game.AppId);
                if (!string.IsNullOrEmpty(cleanId))
                    game.CoverImageUrl = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{cleanId}/header.jpg";
            }

            await _coverCache.HydrateGameCoverAsync(game);
        }
        catch
        {
            try { await _coverCache.HydrateGameCoverAsync(game); } catch { }
        }
    }

    #endregion

    #region Smart Auto-Patch, Full Rollback, Launch & Lobby Connect

    private async void SmartPatchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGame == null) return;

        CopyProfileFields(_prefs.DefaultProfile, _currentGame.Config);
        SyncLanFromUi(_currentGame.Config);
        SyncAdvancedFromUi(_currentGame.Config);

        string cleanAppId = StorageService.NormalizeSteamAppId(AppIdTextBox.Text);
        if (!string.IsNullOrEmpty(cleanAppId))
        {
            _currentGame.AppId = cleanAppId;
            _uiSyncDepth++;
            AppIdTextBox.Text = cleanAppId;
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }
        else
        {
            _currentGame.AppId = string.Empty;
        }

        if (string.IsNullOrWhiteSpace(_currentGame.AppId))
        {
            var res = MessageBox.Show(
                "Steam AppID is empty. Most games require a valid steam_appid.txt to launch properly.\n\nContinue anyway?",
                "Missing AppID",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes) return;
        }

        SmartPatchBtn.IsEnabled = false;
        try
        {
            SetFooter($"Patching {_currentGame.Name}...");
            AppendLog("--------------------------------------------------");
            var engine = await GetReadyEngineAsync();
            AppendLog($"[ENGINE] Starting Smart Auto-Patch for '{_currentGame.Name}' with the built-in engine {engine.VersionTag}...");

            await _patcherService.ApplySmartPatchAsync(_currentGame, engine, msg =>
                Dispatcher.Invoke(() => AppendLog(msg)));

            LoadLanToUi(_currentGame.Config);
            LoadAdvancedToUi(_currentGame.Config);
            UpdateGameBadges(_currentGame);
            ApplyLibraryFilter();
            _storageService.SaveLibrary(_library);
            SetFooter($"Patched: {_currentGame.Name}");
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Patch failed: {ex.Message}");
            MessageBox.Show($"Patch failed:\n{ex.Message}", "Patch Error", MessageBoxButton.OK, MessageBoxImage.Error);
            SetFooter("Patch failed.");
        }
        finally
        {
            SmartPatchBtn.IsEnabled = true;
        }
    }

    private async void RestoreOriginalBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGame == null) return;
        await ExecuteFullRollbackForGameAsync(_currentGame);
    }

    private async Task ExecuteFullRollbackForGameAsync(ManagedGameEntry game)
    {
        var stats = _journalService.GetStats(game.GameDirectory);
        string details = stats.HasAnyChanges
            ? $"- Restore {stats.ReplacedCount} original file(s) from *.robinhood.backup\n- Delete {stats.CreatedFilesCount} file(s) added by Robin Hood\n- Clean up {stats.CreatedDirsCount} empty folder(s) created by Robin Hood"
            : "- Sweep and restore any *.robinhood.backup or legacy backup files in this game folder";

        var res = MessageBox.Show(
            $"Undo ALL changes made by Robin Hood for '{game.Name}'?\n\n{details}\n\nAny pre-existing user files will be safely preserved. Continue?",
            "Full Rollback — Undo All Changes",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (res != MessageBoxResult.Yes) return;

        RestoreOriginalBtn.IsEnabled = false;
        try
        {
            SetFooter($"Rolling back {game.Name}...");
            var summary = await _patcherService.RollbackAllChangesAsync(game, msg =>
                Dispatcher.Invoke(() => AppendLog(msg)));

            var refreshed = await Task.Run(() => _scannerService.ScanGameFolder(game.GameDirectory, _prefs.DefaultProfile));
            game.DetectedDlls = refreshed.DetectedDlls;
            game.IsPatched = refreshed.IsPatched;
            game.Config = refreshed.Config;

            if (_currentGame == game)
                SelectGame(game, animate: false);

            ApplyLibraryFilter();
            _storageService.SaveLibrary(_library);
            SetFooter($"Rollback complete: {summary.RestoredFiles} restored, {summary.DeletedCreatedFiles} removed.");

            MessageBox.Show(
                $"Full rollback completed for '{game.Name}':\n\n- Original files restored: {summary.RestoredFiles}\n- Added files removed: {summary.DeletedCreatedFiles}\n- Created folders removed: {summary.RemovedDirectories}" +
                (summary.SkippedNonEmptyDirectories > 0 ? $"\n- Non-empty folders kept safely: {summary.SkippedNonEmptyDirectories}" : ""),
                "Rollback Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Rollback failed: {ex.Message}");
            MessageBox.Show($"Rollback failed:\n{ex.Message}", "Rollback Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (_currentGame != null)
                UpdateGameBadges(_currentGame);
        }
    }

    private void LaunchGameBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGame == null) return;
        try
        {
            string targetToRun = _currentGame.ExecutablePath;

            if (_currentGame.PatchMode == PatchMode.ColdClientLoader && Directory.Exists(_currentGame.GameDirectory))
            {
                string steamExe = Path.Combine(_currentGame.GameDirectory, "steam.exe");
                if (_currentGame.Config.ColdPersistenceMode == 2 && GameScannerService.LooksLikeColdClientBinary(steamExe))
                {
                    targetToRun = steamExe;
                }
                else
                {
                    string? coldLoader = Directory.GetFiles(_currentGame.GameDirectory, "steamclient_loader*.exe").FirstOrDefault();
                    if (!string.IsNullOrEmpty(coldLoader))
                        targetToRun = coldLoader;
                }
            }

            if (string.IsNullOrWhiteSpace(targetToRun) || !File.Exists(targetToRun))
            {
                MessageBox.Show("Executable not found. Click 'EXE' to select the game executable manually.", "Launch Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var psi = new ProcessStartInfo
            {
                FileName = targetToRun,
                WorkingDirectory = Path.GetDirectoryName(targetToRun) ?? _currentGame.GameDirectory,
                Arguments = _currentGame.LaunchArguments?.Trim() ?? string.Empty,
                UseShellExecute = true
            };
            if (_currentGame.RunAsAdmin)
                psi.Verb = "runas";

            Process.Start(psi);
            string adminTag = _currentGame.RunAsAdmin ? " [Admin]" : "";
            AppendLog($"[LAUNCH] Started {Path.GetFileName(targetToRun)}{adminTag}");
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Launch failed: {ex.Message}");
        }
    }

    private async void JoinLobbyBtn_Click(object sender, RoutedEventArgs e)
    {
        JoinLobbyBtn.IsEnabled = false;
        try
        {
            var engine = await GetReadyEngineAsync();

            bool prefer64 = _currentGame == null ||
                            string.IsNullOrEmpty(_currentGame.ExecutablePath) ||
                            (GameScannerService.DetectIs64BitPe(_currentGame.ExecutablePath) ?? true);

            string? lobbyExe = prefer64
                ? (engine.LobbyConnect64 ?? engine.LobbyConnect32)
                : (engine.LobbyConnect32 ?? engine.LobbyConnect64);

            if (string.IsNullOrEmpty(lobbyExe) || !File.Exists(lobbyExe))
            {
                AppendLog("[ERROR] The built-in lobby_connect tool is unavailable on disk.");
                MessageBox.Show("The built-in lobby_connect tool is unavailable right now.", "Lobby Connect", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = lobbyExe,
                WorkingDirectory = _currentGame != null && Directory.Exists(_currentGame.GameDirectory)
                    ? _currentGame.GameDirectory
                    : Path.GetDirectoryName(lobbyExe) ?? AppContext.BaseDirectory,
                UseShellExecute = true
            });
            AppendLog($"[LAN] Launched {Path.GetFileName(lobbyExe)} for LAN lobby discovery.");
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Could not start lobby_connect: {ex.Message}");
            MessageBox.Show($"Lobby Connect failed:\n{ex.Message}", "Lobby Connect", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            JoinLobbyBtn.IsEnabled = true;
        }
    }

    private void OpenGameDirBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGame != null && Directory.Exists(_currentGame.GameDirectory))
            Process.Start(new ProcessStartInfo { FileName = _currentGame.GameDirectory, UseShellExecute = true });
    }

    private void AppIdTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsSyncingUi || _currentGame == null) return;
        _currentGame.AppId = AppIdTextBox.Text.Trim();
        _appIdSaveTimer.Stop();
        _appIdSaveTimer.Start();
    }

    private bool CommitAppIdAutoSave()
    {
        if (_currentGame == null) return true;
        try
        {
            string clean = StorageService.NormalizeSteamAppId(_currentGame.AppId);
            if (!string.IsNullOrEmpty(clean))
                _currentGame.AppId = clean;
            _storageService.SaveLibrary(_library);
            _ = SyncPatchedGameSettingsToDiskAsync(_currentGame);
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] AppID auto-save failed: {ex.Message}");
            return false;
        }
    }

    private void GameLaunchOption_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsSyncingUi || _currentGame == null) return;
        _currentGame.LaunchArguments = GameLaunchArgsBox.Text.Trim();
        _launchOptSaveTimer.Stop();
        _launchOptSaveTimer.Start();
    }

    private void GameLaunchOption_ImmediateChanged(object sender, RoutedEventArgs e)
    {
        if (IsSyncingUi || _currentGame == null) return;
        _currentGame.RunAsAdmin = GameRunAsAdminCheck.IsChecked == true;
        _launchOptSaveTimer.Stop();
        CommitLaunchOptionsAutoSave();
    }

    private bool CommitLaunchOptionsAutoSave()
    {
        if (_currentGame == null) return true;
        try
        {
            _currentGame.LaunchArguments = GameLaunchArgsBox.Text.Trim();
            _currentGame.RunAsAdmin = GameRunAsAdminCheck.IsChecked == true;
            _storageService.SaveLibrary(_library);
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Launch options auto-save failed: {ex.Message}");
            return false;
        }
    }

    #endregion

    #region Unified Library Filter, Root Folder Scan & Batch Update

    private void SidebarSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyLibraryFilter();
    }

    private void SidebarFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyLibraryFilter();
    }

    private void ApplyLibraryFilter()
    {
        string q = SidebarSearchBox?.Text?.Trim() ?? string.Empty;
        bool onlyPatched = SideFilterPatched?.IsChecked == true;
        bool onlyOriginal = SideFilterOriginal?.IsChecked == true;

        _uiSyncDepth++;
        try
        {
            _filteredLibrary.Clear();
            foreach (var g in _library)
            {
                if (onlyPatched && !g.IsPatched) continue;
                if (onlyOriginal && g.IsPatched) continue;
                if (!string.IsNullOrEmpty(q) &&
                    !g.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !g.AppId.Contains(q, StringComparison.OrdinalIgnoreCase))
                    continue;

                _filteredLibrary.Add(g);
            }

            if (SidebarGamesCountText != null)
                SidebarGamesCountText.Text = _filteredLibrary.Count.ToString();
            UpdateHomeTelemetryCards();

            UpdateShelfEmptyState();

            if (_currentGame != null && _filteredLibrary.Contains(_currentGame))
                SidebarGamesList.SelectedItem = _currentGame;
        }
        finally
        {
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }
    }

    private async void ScanLibraryFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = @"Select Your Games Root Folder (e.g. D:\Games or steamapps\common)"
        };

        if (dlg.ShowDialog() != true) return;

        SetFooter($"Scanning {dlg.FolderName}...");
        AppendLog($"[SCAN] Scanning library directory: {dlg.FolderName}");

        var found = await Task.Run(() => _scannerService.ScanLibraryRoot(dlg.FolderName, _prefs.DefaultProfile));
        int added = 0;

        foreach (var game in found)
        {
            if (!_library.Any(existing => existing.GameDirectory.Equals(game.GameDirectory, StringComparison.OrdinalIgnoreCase)))
            {
                _library.Add(game);
                added++;
            }
        }

        ApplyLibraryFilter();
        _storageService.SaveLibrary(_library);
        AppendLog($"[SCAN] Found {found.Count} Steam games ({added} newly added).");
        SetFooter($"Scan complete: {found.Count} games.");

        // First immediately hydrate covers for every game that already has an AppID locally (parallel multi-CDN)
        await _coverCache.HydrateLibraryCoversAsync(found);

        // Then enrich metadata & covers for ALL scanned games without the old 12-game cap
        using (var gate = new SemaphoreSlim(4, 4))
        {
            var enrichTasks = found.Select(async game =>
            {
                await gate.WaitAsync();
                try
                {
                    await EnrichMetadataSilentlyAsync(game);
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(enrichTasks);
        }

        ApplyLibraryFilter();
        _storageService.SaveLibrary(_library);
    }

    private async void UpdateAllPatchedGames_Click(object sender, RoutedEventArgs e)
    {
        var patchedGames = _library.Where(g => g.IsPatched && Directory.Exists(g.GameDirectory)).ToList();
        if (patchedGames.Count == 0)
        {
            MessageBox.Show("No patched games found in your library.", "Batch Engine Update", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            $"Re-apply the built-in engine to {patchedGames.Count} patched game(s)?\n\nEach game's configs and genuine *.robinhood.backup files will be safely preserved.",
            "Batch Update All Patched Games",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        UpdateAllEnginesBtn.IsEnabled = false;
        int ok = 0;
        int failed = 0;
        try
        {
            var engine = await GetReadyEngineAsync();

            foreach (var g in patchedGames)
            {
                try
                {
                    SetFooter($"Updating {ok + failed + 1} of {patchedGames.Count}: {g.Name}...");
                    await _patcherService.ApplySmartPatchAsync(g, engine, msg => Dispatcher.Invoke(() => AppendLog(msg)));
                    ok++;
                }
                catch (Exception ex)
                {
                    failed++;
                    AppendLog($"[ERROR] Batch update failed for {g.Name}: {ex.Message}");
                }
            }

            _storageService.SaveLibrary(_library);
            if (_currentGame != null) UpdateGameBadges(_currentGame);
            SetFooter($"Batch update finished: {ok} updated, {failed} failed.");
            MessageBox.Show($"Batch update complete!\n\n- Updated: {ok}\n- Failed: {failed}", "Batch Engine Update", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            UpdateAllEnginesBtn.IsEnabled = true;
        }
    }

    #endregion
}
