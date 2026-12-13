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
            ConfirmRemoveGameFromLibrary(game);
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

        // Every dropped item is handled; none is silently ignored.
        if (_activePage == "Home")
        {
            await RunHomeQuickPatchBatchAsync(dropped);
            return;
        }

        // On other pages a drop only adds games to the Library (no patching).
        var (valid, invalid) = GamePathValidator.CheckMany(dropped);
        foreach (var bad in invalid)
            AppendLog($"[LIBRARY] Skipped '{bad.InputPath}': {bad.Error}");
        if (valid.Count == 0) return;
        SwitchFullPage("Library", recordHistory: true);
        foreach (var item in valid)
            await LoadAndAnalyzeGameAsync(item.ExecutablePath ?? item.GameDirectory);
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

        // Keep the Advanced overlay checkbox in step. Before, it kept its old value and the next
        // PATCH (which reads the checkbox back) silently undid this coupling.
        _uiSyncDepth++;
        try { CfgEnableOverlay.IsChecked = _currentGame.Config.EnableExperimentalOverlay; }
        finally { _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1); }

        _storageService.SaveLibrary(_library);
        RefreshEngineStatus(_currentGame);
    }

    private async Task LoadAndAnalyzeGameAsync(string path)
    {
        try
        {
            SetFooter("Scanning game directory...");
            AppendLog($"[SCAN] Analyzing target: {path}");

            // A folder that holds other games (not a game itself) goes through discovery + preview instead
            // of being added as one "game". A folder with no recognisable game keeps the old behaviour.
            if (Directory.Exists(path))
            {
                var discovery = await Task.Run(() => _scannerService.DiscoverGames(path, _prefs.DefaultProfile));
                string norm = NormalizeGamePath(path);
                if (discovery.Games.Count > 0 && !(discovery.Games.Count == 1 && NormalizeGamePath(discovery.Games[0].GameDirectory) == norm))
                {
                    var added = ImportDiscoveredGames(discovery);
                    if (added != null)
                    {
                        await _coverCache.HydrateLibraryCoversAsync(added);
                        foreach (var g in added) await EnrichMetadataSilentlyAsync(g);
                        ApplyLibraryFilter();
                        _storageService.SaveLibrary(_library);
                    }
                    SetFooter(added == null ? "Nothing added." : $"Added {added.Count} game(s) to the Library.");
                    return;
                }
            }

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
                // Settings read back from disk are Next-Gen INI files. A Legacy Stable folder has none,
                // so importing would replace the saved profile with defaults: keep the saved one.
                if (scanned.IsPatched && existing.AppliedBackend != EngineBackend.LegacyStable && scanned.AppliedBackend != EngineBackend.LegacyStable)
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
        // Debounced per-game edits (AppID, launch options) belong to the game being left: commit them
        // before the selection changes, or they would be applied to the new game. The commit refreshes
        // the library list, so it runs under the UI-sync guard to avoid re-entering SelectGame.
        if (_currentGame != null && !ReferenceEquals(_currentGame, game) && (_appIdSaveTimer.IsEnabled || _launchOptSaveTimer.IsEnabled))
        {
            _uiSyncDepth++;
            try
            {
                if (_appIdSaveTimer.IsEnabled) { _appIdSaveTimer.Stop(); CommitAppIdAutoSave(); }
                if (_launchOptSaveTimer.IsEnabled) { _launchOptSaveTimer.Stop(); CommitLaunchOptionsAutoSave(); }
            }
            finally { _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1); }
        }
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
            SyncEngineSelectorsToGame(game);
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
        // Capture the game: the selection can change during the network awaits below, and the
        // metadata must land on the game it was looked up for.
        var game = _currentGame;
        if (game == null) return;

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
                string query = !string.IsNullOrWhiteSpace(game.Name)
                    ? game.Name
                    : Path.GetFileNameWithoutExtension(game.ExecutablePath);
                AppendLog($"[STEAM] Searching Steam Store for '{SteamMetadataService.CleanGameQueryName(query)}'...");
                meta = await _steamService.SearchByNameAsync(query);
            }

            if (meta != null)
            {
                game.AppId = meta.AppId;
                game.Name = meta.Name;
                game.CoverImageUrl = meta.HeaderImageUrl;
                game.Config.SupportedLanguages = meta.SupportedLanguages;

                if (meta.Dlcs.Count > 0 && game.Config.Dlcs.Count == 0)
                {
                    game.Config.Dlcs = meta.Dlcs;
                    if (meta.Dlcs.Count <= 15)
                        await _steamService.ResolveRealDlcNamesAsync(game.Config.Dlcs, msg => Dispatcher.Invoke(() => AppendLog(msg)));
                }

                await _coverCache.HydrateGameCoverAsync(game, forceRefresh: false);
                if (_currentGame == game) SelectGame(game, animate: false);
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
        var game = _currentGame;   // the selection can change while the download runs
        if (game == null || string.IsNullOrWhiteSpace(game.AppId))
        {
            MessageBox.Show("Select a game with a valid Steam AppID in LIBRARY first.", "Achievements", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        FetchAchievementsBtn.IsEnabled = false;
        try
        {
            SetFooter($"Fetching achievements for {game.AppId}...");
            string settingsDir = GameScannerService.FindExistingSettingsDir(game.GameDirectory, game.DetectedDlls)
                                 ?? (game.DetectedDlls.Count > 0 && game.PatchMode != PatchMode.ColdClientLoader
                                     ? Path.Combine(game.DetectedDlls[0].Directory, "steam_settings")
                                     : Path.Combine(game.GameDirectory, "steam_settings"));

            // Writes into the game folder and its rollback journal: same gate as patching and Undo All.
            await _diskSyncGate.WaitAsync();
            (int AchievementsCount, int StatsCount, List<AchievementPreviewItem> Items) generated;
            try
            {
                generated = await _steamService.GenerateAchievementsAndStatsFilesAsync(
                game.GameDirectory,
                settingsDir,
                game.AppId,
                _prefs.SteamWebApiKey,
                _journalService,
                msg => Dispatcher.Invoke(() => AppendLog(msg)));
            }
            finally
            {
                _diskSyncGate.Release();
            }
            var (achCount, statsCount, items) = generated;

            var (_, _, unlockedSet) = _storageService.ReadAchievementProgress(game);
            if (_currentGame == game)
            {
                _currentAchievements.Clear();
                foreach (var it in items)
                {
                    it.Unlocked = unlockedSet.Contains(it.ApiName);
                    _currentAchievements.Add(it);
                }
                UpdateGameBadges(game);
            }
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
        FlushPendingAutoSaves(showBadges: false);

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

        // Capture the game: _currentGame can change while the deployment is awaited.
        var game = _currentGame;
        SmartPatchBtn.IsEnabled = false;
        try
        {
            SetFooter($"Patching {game.Name}...");
            AppendLog($"[ENGINE] Smart Patch for '{game.Name}' with {game.DesiredSelectionLabel}...");

            // EngineDeploymentService picks the backend, switches safely, and rolls back on failure.
            bool ok = await DeployGameAsync(game, "Patch Error");

            if (ReferenceEquals(game, _currentGame))
            {
                LoadLanToUi(game.Config);
                LoadAdvancedToUi(game.Config);
                UpdateGameBadges(game);
            }
            ApplyLibraryFilter();
            SetFooter(ok ? $"Patched: {game.Name}" : "Patch failed.");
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
            RollbackSummary summary;
            // Same gate as patching and background settings sync: Undo All must never interleave with a
            // deployment or a queued sync on the same folder (that could rewrite files or the journal).
            await _diskSyncGate.WaitAsync();
            try
            {
                summary = await _patcherService.RollbackAllChangesAsync(game, msg =>
                    Dispatcher.Invoke(() => AppendLog(msg)));

                var refreshed = await Task.Run(() => _scannerService.ScanGameFolder(game.GameDirectory, _prefs.DefaultProfile));
                game.DetectedDlls = refreshed.DetectedDlls;
                game.IsPatched = refreshed.IsPatched;
                // Keep the game's saved configuration (DLCs, profile, LAN, advanced settings). Undo All
                // restores the game's files; it must not erase the user's settings, so a later PATCH
                // brings everything back. (Before 0.9.2 this was replaced by defaults.)
                if (summary.FailedEntries.Count == 0)
                    EngineDeploymentService.MarkNotApplied(game);
            }
            finally
            {
                _diskSyncGate.Release();
            }
            if (summary.FailedEntries.Count > 0)
                MessageBox.Show($"{summary.FailedEntries.Count} file(s) could not be restored because they are in use. Close the game and run Undo All again.",
                    "Undo All", MessageBoxButton.OK, MessageBoxImage.Warning);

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
            // Launch according to what is DEPLOYED, not what is selected (see LaunchPlanner).
            string targetToRun = LaunchPlanner.ResolveLaunchTarget(_currentGame);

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
            // Pinned games first (any number of them), each group keeping the Library's own order.
            foreach (var g in _library.Where(x => x.IsPinned).Concat(_library.Where(x => !x.IsPinned)))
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

    private bool _libraryScanBusy;

    private async void ScanLibraryFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_libraryScanBusy) return;   // one scan at a time (each one enriches games over the network)

        var dlg = new OpenFolderDialog
        {
            Title = @"Select Your Games Root Folder (e.g. D:\Games or steamapps\common)"
        };

        if (dlg.ShowDialog() != true) return;

        _libraryScanBusy = true;
        try
        {
            SetFooter($"Scanning {dlg.FolderName}...");
            AppendLog($"[SCAN] Scanning library directory: {dlg.FolderName}");

            var discovery = await Task.Run(() => _scannerService.DiscoverGames(dlg.FolderName, _prefs.DefaultProfile));
            AppendLog($"[SCAN] Found {discovery.Games.Count} game folder(s); {discovery.Skipped.Count} folder(s) skipped as unconfirmed{(discovery.Truncated ? "; very large folder, scan stopped at its limit" : "")}.");
            var addedGames = ImportDiscoveredGames(discovery);
            if (addedGames == null) { SetFooter("Scan finished: nothing added."); return; }
            SetFooter($"Added {addedGames.Count} game(s) to the Library.");

            // Covers and metadata only for games that were actually added (the others are already in
            // the library with their own data; enriching the scanned copies was wasted network work).
            await _coverCache.HydrateLibraryCoversAsync(addedGames);

            using (var gate = new SemaphoreSlim(4, 4))
            {
                var enrichTasks = addedGames.Select(async game =>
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
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Library scan failed: {ex.Message}");
            SetFooter("Library scan failed.");
            MessageBox.Show($"Library scan failed:\n{ex.Message}", "Scan Library", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _libraryScanBusy = false;
        }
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
            foreach (var g in patchedGames)
            {
                SetFooter($"Updating {ok + failed + 1} of {patchedGames.Count}: {g.Name}...");
                // Refresh the engine that is already deployed in each game; never switch backends here.
                // Without a record of what is deployed there is nothing safe to refresh: skip it.
                if (g.AppliedSelection is not EngineSelection applied)
                {
                    AppendLog($"[UPDATE] Skipped {g.Name}: the deployed engine is unknown. Patch it once from LIBRARY.");
                    failed++;
                    continue;
                }
                if (await DeployGameAsync(g, "Batch Engine Update", applied, showErrors: false)) ok++;
                else failed++;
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

    #region Library context menu, pinning and discovered-game import

    private void InitializeLibraryContextMenus()
    {
        foreach (FrameworkElement host in new FrameworkElement[] { SidebarGamesList, LibraryItemsControl })
        {
            host.ContextMenu = new ContextMenu { Style = (Style)FindResource("SteamContextMenu") };
            host.ContextMenuOpening += GameList_ContextMenuOpening;
        }
    }

    /// <summary>Right-click (or Shift+F10 / Menu key) on a game in the sidebar or the shelf.</summary>
    private void GameList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;   // the menu is opened here, for the game under the cursor only
        if (sender is not FrameworkElement host || host.ContextMenu is not ContextMenu menu) return;
        var source = e.OriginalSource as DependencyObject;
        var game = FindGameFromElement(source, host);
        if (game == null) return;

        BuildGameContextMenu(menu, game);
        bool fromKeyboard = e.CursorLeft < 0 && e.CursorTop < 0;
        menu.PlacementTarget = fromKeyboard && source is UIElement item ? item : host;
        menu.Placement = fromKeyboard ? System.Windows.Controls.Primitives.PlacementMode.Bottom : System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;     // WPF keeps the popup on screen; Escape / clicking outside closes it
    }

    private static ManagedGameEntry? FindGameFromElement(DependencyObject? d, DependencyObject stopAt)
    {
        while (d != null && d != stopAt)
        {
            if (d is FrameworkElement fe && fe.DataContext is ManagedGameEntry g) return g;
            d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private void BuildGameContextMenu(ContextMenu menu, ManagedGameEntry game)
    {
        var itemStyle = (Style)FindResource("SteamContextMenuItem");
        MenuItem Item(string text, string glyph, Action action)
        {
            var mi = new MenuItem
            {
                Header = text,
                Style = itemStyle,
                Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center }
            };
            mi.Click += (_, _) => action();
            return mi;
        }

        menu.Items.Clear();
        menu.Items.Add(Item(L("CtxBrowseFiles"), "\uE838", () => BrowseLocalFiles(game)));
        menu.Items.Add(Item(game.IsPinned ? L("CtxUnpin") : L("CtxPin"), game.IsPinned ? "\uE77A" : "\uE718", () => TogglePin(game)));
        menu.Items.Add(new Separator { Style = (Style)FindResource("SteamContextMenuSeparator") });
        menu.Items.Add(Item(L("CtxRemoveFromLibrary"), "\uE74D", () => ConfirmRemoveGameFromLibrary(game)));
    }

    /// <summary>Opens the game's stored installation folder in Explorer (read only).</summary>
    private void BrowseLocalFiles(ManagedGameEntry game)
    {
        string dir = game.GameDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            MessageBox.Show(this, string.Format(L("CtxFolderMissing"), dir), game.Name, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"[LIBRARY] Could not open {dir}: {ex.Message}");
        }
    }

    private void TogglePin(ManagedGameEntry game)
    {
        game.IsPinned = !game.IsPinned;
        ApplyLibraryFilter();
        _storageService.SaveLibrary(_library);
    }

    /// <summary>Removes only the Library entry after confirmation. Nothing on disk is touched.</summary>
    private void ConfirmRemoveGameFromLibrary(ManagedGameEntry game)
    {
        var answer = MessageBox.Show(this, string.Format(L("CtxRemoveConfirm"), game.Name), L("CtxRemoveFromLibrary"),
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        _library.Remove(game);
        ApplyLibraryFilter();
        if (_currentGame == game)
            ShowLibraryHomeShelf(animate: true);
        _storageService.SaveLibrary(_library);
        AppendLog($"[LIBRARY] Removed '{game.Name}' from the Library (files on disk untouched).");
    }

    private static string NormalizeGamePath(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\', '/').ToUpperInvariant(); }
        catch { return path.TrimEnd('\\', '/').ToUpperInvariant(); }
    }

    /// <summary>
    /// Shows the discovered games for confirmation and adds the chosen ones. Games already in the Library
    /// (same installation folder or same AppID) are listed but cannot be added again. Returns the added
    /// games, or null when nothing was added.
    /// </summary>
    private List<ManagedGameEntry>? ImportDiscoveredGames(GameScannerService.GameDiscoveryResult discovery)
    {
        if (discovery.Games.Count == 0)
        {
            string msg = L("ScanPreviewNone") + (discovery.Skipped.Count > 0 ? "\n\n" + string.Format(L("ScanPreviewSkipped"), discovery.Skipped.Count) : "");
            MessageBox.Show(this, msg, L("ScanPreviewTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }

        var knownPaths = new HashSet<string>(_library.Select(g => NormalizeGamePath(g.GameDirectory)));
        var knownIds = new HashSet<string>(_library.Select(g => StorageService.NormalizeSteamAppId(g.AppId)).Where(id => id.Length > 0));
        var rows = new List<(ManagedGameEntry Game, CheckBox Box)>();

        var list = new StackPanel();
        var seenIds = new HashSet<string>();
        foreach (var g in discovery.Games)
        {
            string id = StorageService.NormalizeSteamAppId(g.AppId);
            bool existing = knownPaths.Contains(NormalizeGamePath(g.GameDirectory)) || (id.Length > 0 && (knownIds.Contains(id) || !seenIds.Add(id)));
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = g.Name, FontWeight = FontWeights.SemiBold, FontSize = 12.5, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock { Text = existing ? L("ScanPreviewInLibrary") + "  ·  " + g.GameDirectory : g.GameDirectory, FontSize = 10.5, Foreground = (Brush)FindResource("TextSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
            var box = new CheckBox { Content = text, IsChecked = !existing, IsEnabled = !existing, Margin = new Thickness(0, 0, 0, 8), Foreground = Brushes.White, VerticalContentAlignment = VerticalAlignment.Center };
            list.Children.Add(box);
            if (!existing) rows.Add((g, box));
        }

        var addBtn = new Button { Content = L("ScanPreviewAdd"), Style = (Style)FindResource("SteamPlayButton"), Height = 30, MinHeight = 30, Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(8, 0, 0, 0), IsDefault = true };
        var cancelBtn = new Button { Content = L("ScanPreviewCancel"), Style = (Style)FindResource("SteamGhostButton"), IsCancel = true };
        void Refresh() => addBtn.IsEnabled = rows.Any(r => r.Box.IsChecked == true);
        foreach (var r in rows) { r.Box.Checked += (_, _) => Refresh(); r.Box.Unchecked += (_, _) => Refresh(); }
        Refresh();

        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        body.Children.Add(new TextBlock { Text = L("ScanPreviewTitle"), FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
        body.Children.Add(new TextBlock { Text = string.Format(L("ScanPreviewSub"), discovery.Games.Count), FontSize = 11.5, Foreground = (Brush)FindResource("TextSecondaryBrush"), Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        if (discovery.Skipped.Count > 0)
            body.Children.Add(new TextBlock { Text = string.Format(L("ScanPreviewSkipped"), discovery.Skipped.Count), FontSize = 11, Foreground = (Brush)FindResource("TextMutedBrush"), Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new Border
        {
            Margin = new Thickness(0, 12, 0, 12), Padding = new Thickness(12, 10, 12, 2), CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x20, 0x29)), BorderBrush = (Brush)FindResource("BorderSubtleBrush"), BorderThickness = new Thickness(1),
            Child = new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(addBtn);
        body.Children.Add(buttons);

        var win = new Window
        {
            Owner = this, Title = L("ScanPreviewTitle"), Width = 580, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            WindowStyle = WindowStyle.None, Background = (Brush)FindResource("SurfaceBgBrush"),
            BorderBrush = (Brush)FindResource("BorderSubtleBrush"), BorderThickness = new Thickness(1), Content = body
        };
        addBtn.Click += (_, _) => win.DialogResult = true;
        if (win.ShowDialog() != true) return null;

        var chosen = rows.Where(r => r.Box.IsChecked == true).Select(r => r.Game).ToList();
        if (chosen.Count == 0) return null;
        foreach (var g in chosen) _library.Add(g);
        ApplyLibraryFilter();
        _storageService.SaveLibrary(_library);
        foreach (var g in chosen) AppendLog($"[SCAN] Added '{g.Name}' ({g.GameDirectory}).");
        return chosen;
    }

    #endregion
}
