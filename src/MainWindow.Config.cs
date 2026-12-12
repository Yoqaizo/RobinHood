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
    #region Player Profile + Advanced Config Sync

    private void RefreshAdvancedPageContext()
    {
        var targetCfg = _currentGame?.Config ?? _prefs.DefaultProfile;
        LoadAdvancedToUi(targetCfg);
        AdvTargetHintText.Text = _currentGame != null
            ? $"Game: {_currentGame.Name} • AppID: {(string.IsNullOrEmpty(_currentGame.AppId) ? "None" : _currentGame.AppId)}"
            : "Global Default Profile — edits auto-save for future games";

        if (_currentGame != null)
            LoadExistingAchievementsPreview(_currentGame);
        else
            _currentAchievements.Clear();

        RefreshSavesView();
        UpdateLiveToastPreview();
        if (AdvTabIni.IsChecked == true)
            UpdateLiveIniPreview();
    }

    private void LoadProfileToUi(GbeConfigProfile c)
    {
        _uiSyncDepth++;
        try
        {
            CfgAccountName.Text = c.AccountName;
            TopPlayerNameText.Text = string.IsNullOrWhiteSpace(c.AccountName) ? "Player" : c.AccountName;
            CfgSteamId.Text = c.AccountSteamId;
            CfgLanguage.SelectedItem = ValidSteamLanguages.Contains(c.Language) ? c.Language : "english";
            CfgIpCountry.Text = c.IpCountry;
            CfgEnableAvatar.IsChecked = c.EnableAccountAvatar;
            CfgPortableSaves.IsChecked = c.UsePortableSaves;
            CfgLocalSavePath.Text = c.LocalSavePath;
            CfgSavesFolderName.Text = c.SavesFolderName;
            CfgEncryptedTicket.Text = c.EncryptedTicketBase64;
            LoadAvatarPreview(c.AvatarSourcePath);
        }
        finally
        {
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }
    }

    private void SyncProfileFromUi(GbeConfigProfile c)
    {
        c.AccountName = string.IsNullOrWhiteSpace(CfgAccountName.Text)
            ? (string.IsNullOrWhiteSpace(Environment.UserName) ? "Player" : Environment.UserName)
            : CfgAccountName.Text.Trim();
        TopPlayerNameText.Text = c.AccountName;
        c.AccountSteamId = CfgSteamId.Text.Trim();
        c.Language = CfgLanguage.SelectedItem?.ToString() ?? "english";
        c.IpCountry = string.IsNullOrWhiteSpace(CfgIpCountry.Text) ? "US" : CfgIpCountry.Text.Trim().ToUpperInvariant();
        c.EnableAccountAvatar = CfgEnableAvatar.IsChecked == true;
        c.UsePortableSaves = CfgPortableSaves.IsChecked == true;
        c.LocalSavePath = CfgLocalSavePath.Text.Trim();
        c.SavesFolderName = CfgSavesFolderName.Text.Trim();
        c.EncryptedTicketBase64 = CfgEncryptedTicket.Text.Trim();
    }

    private static void CopyProfileFields(GbeConfigProfile src, GbeConfigProfile dst)
    {
        dst.AccountName = src.AccountName;
        dst.AccountSteamId = src.AccountSteamId;
        dst.Language = src.Language;
        dst.IpCountry = src.IpCountry;
        dst.EnableAccountAvatar = src.EnableAccountAvatar;
        dst.AvatarSourcePath = src.AvatarSourcePath;
        dst.UsePortableSaves = src.UsePortableSaves;
        dst.LocalSavePath = src.LocalSavePath;
        dst.SavesFolderName = src.SavesFolderName;
        dst.EncryptedTicketBase64 = src.EncryptedTicketBase64;
    }

    private void ProfileField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        // Live-update header username immediately as you type
        if (ReferenceEquals(sender, CfgAccountName))
            TopPlayerNameText.Text = string.IsNullOrWhiteSpace(CfgAccountName.Text) ? "Player" : CfgAccountName.Text.Trim();

        _profileSaveTimer.Stop();
        _profileSaveTimer.Start();
    }

    private void ProfileField_ImmediateChanged(object sender, RoutedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        _profileSaveTimer.Stop();
        CommitProfileAutoSave();
    }

    private void FlushPendingAutoSaves(bool showBadges)
    {
        if (_profileSaveTimer.IsEnabled) { _profileSaveTimer.Stop(); CommitProfileAutoSave(showBadges); }
        if (_lanSaveTimer.IsEnabled) { _lanSaveTimer.Stop(); CommitLanAutoSave(showBadges); }
        if (_advSaveTimer.IsEnabled) { _advSaveTimer.Stop(); CommitAdvancedAutoSave(showBadges); }
        if (_apiKeySaveTimer.IsEnabled) { _apiKeySaveTimer.Stop(); CommitApiKeyAutoSave(showBadges); }
        if (_bgOpacitySaveTimer.IsEnabled) { _bgOpacitySaveTimer.Stop(); CommitSettingsAutoSave(showBadges); }
        if (_appIdSaveTimer.IsEnabled) { _appIdSaveTimer.Stop(); CommitAppIdAutoSave(); }
        if (_launchOptSaveTimer.IsEnabled) { _launchOptSaveTimer.Stop(); CommitLaunchOptionsAutoSave(); }
    }

    private async Task SyncPatchedGameSettingsToDiskAsync(ManagedGameEntry game)
    {
        if (!game.IsPatched || string.IsNullOrWhiteSpace(game.GameDirectory) || !Directory.Exists(game.GameDirectory))
            return;

        // Fix an invalid SteamID on the live entry BEFORE snapshotting. Previously the fix happened on
        // the throw-away snapshot, so every auto-save wrote a new random SteamID to disk.
        if (!StorageService.IsValidSteamId64(game.Config.AccountSteamId) ||
            string.Equals(game.Config.AccountSteamId.Trim(), StorageService.LegacyExampleSteamId, StringComparison.Ordinal))
        {
            game.Config.AccountSteamId = StorageService.GenerateRandomSteamId64();
            _storageService.SaveLibrary(_library);
        }

        // Everything below runs under the same gate as patching / Undo All, and the deployed state is read
        // only AFTER acquiring it: a sync queued behind an engine switch must see the NEW engine (or a
        // folder that was just restored by Undo All) and never write the previous engine's format.
        await _diskSyncGate.WaitAsync();
        try
        {
            if (!game.IsPatched || string.IsNullOrWhiteSpace(game.GameDirectory) || !Directory.Exists(game.GameDirectory))
                return;

            // Settings are written in the format of the engine that is DEPLOYED in the folder, which can
            // differ from the one selected until the user presses PATCH.
            var appliedBackend = game.AppliedBackend ?? EngineBackend.NextGen;
            var appliedMode = game.AppliedPatchMode ?? game.PatchMode;

            // Capture a thread-safe snapshot on the UI thread before writing on a background thread
            var snapshot = new ManagedGameEntry
            {
                Name = game.Name,
                AppId = game.AppId,
                GameDirectory = game.GameDirectory,
                ExecutablePath = game.ExecutablePath,
                PatchMode = appliedMode,
                IsPatched = game.IsPatched,
                DetectedDlls = game.DetectedDlls.ToList(),
                Config = game.Config.Clone()
            };
            var legacyPatcher = _deploymentService.LegacyPatcher;

            await Task.Run(() =>
            {
                if (appliedBackend == EngineBackend.LegacyStable)
                {
                    // Legacy Stable reads plain-text files only; never write configs.*.ini here.
                    var manifest = _journalService.LoadOrCreateManifest(snapshot.GameDirectory);
                    foreach (var dllDir in snapshot.DetectedDlls.Select(d => d.Directory).Distinct(StringComparer.OrdinalIgnoreCase))
                        legacyPatcher.WriteSettings(snapshot.GameDirectory, manifest, Path.Combine(dllDir, "steam_settings"), snapshot, _ => { });
                    _journalService.SaveManifest(snapshot.GameDirectory, manifest);
                    return;
                }

                // Engine lookup verifies files (hashing), so it runs here rather than on the UI thread.
                var coreSnap = PeekReadyEngine();
                var targetDirs = snapshot.DetectedDlls.Count > 0 && snapshot.PatchMode != PatchMode.ColdClientLoader
                    ? snapshot.DetectedDlls.Select(d => Path.Combine(d.Directory, "steam_settings")).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                    : new List<string> { Path.Combine(snapshot.GameDirectory, "steam_settings") };

                foreach (var dir in targetDirs)
                    _patcherService.WriteSteamSettingsSuite(dir, snapshot, coreSnap, _ => { });
            });
        }
        catch (Exception ex)
        {
            _ = Dispatcher.BeginInvoke(() => AppendLog($"[WARN] Background config sync skipped: {ex.Message}"));
        }
        finally
        {
            _diskSyncGate.Release();
        }
    }

    private bool CommitSettingsAutoSave(bool showBadge = true)
    {
        try
        {
            _storageService.SavePreferences(_prefs);
            if (showBadge)
                FlashAutoSaveBadge(SettingsAutoSaveBadge);
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Settings auto-save failed: {ex.Message}");
            SetFooter($"Save failed: {ex.Message}");
            return false;
        }
    }

    private bool CommitProfileAutoSave(bool showBadge = true)
    {
        try
        {
            SyncProfileFromUi(_prefs.DefaultProfile);
            _storageService.SavePreferences(_prefs);

            if (_currentGame != null)
            {
                CopyProfileFields(_prefs.DefaultProfile, _currentGame.Config);
                _storageService.SaveLibrary(_library);
                _ = SyncPatchedGameSettingsToDiskAsync(_currentGame);
            }

            if (showBadge)
            {
                FlashAutoSaveBadge(ProfileAutoSaveBadge);
                SetFooter($"Profile auto-saved ({_prefs.DefaultProfile.AccountName}).");
            }
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Profile auto-save failed: {ex.Message}");
            SetFooter($"Save failed: {ex.Message}");
            return false;
        }
    }

    private static void FlashAutoSaveBadge(TextBlock badge)
    {
        var sb = new Storyboard();
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1500))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2000)), new CubicEase { EasingMode = EasingMode.EaseIn }));
        Storyboard.SetTarget(anim, badge);
        Storyboard.SetTargetProperty(anim, new PropertyPath(OpacityProperty));
        sb.Children.Add(anim);
        sb.Begin();
    }

    private void LoadAdvancedToUi(GbeConfigProfile c)
    {
        _uiSyncDepth++;
        try
        {
            CfgNewAppTicket.IsChecked = c.NewAppTicket;
            CfgGcToken.IsChecked = c.GcToken;
            CfgRecordPlaytime.IsChecked = c.RecordPlaytime;
            CfgPauseUnfocused.IsChecked = c.PausePlaytimeUnfocused;
            CfgAllowUnknownStats.IsChecked = c.AllowUnknownStats;
            CfgSaveOnlyHigherStat.IsChecked = c.SaveOnlyHigherStatProgress;
            CfgPreownedIds.IsChecked = c.EnableSteamPreownedIds;
            CfgAchBypass.IsChecked = c.AchievementsBypass;
            CfgForceHttpSuccess.IsChecked = c.ForceSteamHttpSuccess;
            CfgHardwareType.SelectedIndex = Math.Clamp(c.SteamHardwareType, 0, 3);

            CfgBranchName.Text = c.BranchName;
            CfgIsBetaBranch.IsChecked = c.IsBetaBranch;
            CfgUnlockAllDlcs.IsChecked = c.UnlockAllDlcs;
            CfgEnableSteamInput.IsChecked = c.EnableSteamInput;
            CfgCreateCloudDir.IsChecked = c.CreateDefaultCloudDir;
            SelectComboByContent(CfgControllerType, c.ControllerType);

            _currentDlcs.Clear();
            foreach (var d in c.Dlcs)
                _currentDlcs.Add(d);

            CfgPurchasedKeys.Text = c.PurchasedKeysText;
            CfgDepots.Text = c.DepotsText;
            CfgAppPaths.Text = c.AppPathsText;
            CfgColdForceClient.IsChecked = c.ColdForceInjectSteamClient;
            CfgColdForceOverlay.IsChecked = c.ColdForceInjectOverlay;
            CfgColdInjectStubDrm.IsChecked = c.ColdInjectStubDrmExtra;
            CfgDeployLegacySteamDll.IsChecked = c.DeployLegacySteamOldLib;
            CfgColdPersistence.SelectedIndex = Math.Clamp(c.ColdPersistenceMode, 0, 2);
            CfgColdArgs.Text = c.ColdCommandLine;

            _currentExtraDlls.Clear();
            foreach (var x in c.ExtraDlls)
                _currentExtraDlls.Add(x);

            CfgEnableOverlay.IsChecked = c.EnableExperimentalOverlay;
            CfgAlwaysShowFps.IsChecked = c.AlwaysShowFps;
            CfgAlwaysShowFrametime.IsChecked = c.AlwaysShowFrametime;
            CfgAlwaysShowPlaytime.IsChecked = c.AlwaysShowPlaytime;
            CfgEnableScreenshot.IsChecked = c.EnableScreenshot;
            CfgDisableWarnings.IsChecked = c.DisableWarningAny;
            CfgDisableAchProgress.IsChecked = c.DisableAchievementProgress;
            CfgOverlayHotkey.Text = c.KeyCombo;
            CfgHookDelay.Text = c.HookDelaySec.ToString();
            SelectComboByContent(CfgPosAchievement, c.PosAchievement);
            CfgNotifHexColor.Text = c.NotificationHexColor;
            CfgFontSizeSlider.Value = Math.Clamp(c.FontSize, 14, 32);
            CfgRoundingSlider.Value = Math.Clamp(c.NotificationRounding, 0, 24);
            CfgDurationSlider.Value = Math.Clamp(c.NotificationDurationAchievement, 2, 15);
            CfgFontOverrideBox.Text = !string.IsNullOrWhiteSpace(c.FontOverrideFileName) ? c.FontOverrideFileName : "Built-in Default";
            CfgAchSoundBox.Text = !string.IsNullOrWhiteSpace(c.AchievementSoundPath) ? Path.GetFileName(c.AchievementSoundPath) : "Default Achievement WAV";
            CfgFriendSoundBox.Text = !string.IsNullOrWhiteSpace(c.FriendSoundPath) ? Path.GetFileName(c.FriendSoundPath) : "Default Friend WAV";
            UpdateLiveToastPreview();
        }
        finally
        {
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }
    }

    private void SyncAdvancedFromUi(GbeConfigProfile c)
    {
        c.NewAppTicket = CfgNewAppTicket.IsChecked == true;
        c.GcToken = CfgGcToken.IsChecked == true;
        c.RecordPlaytime = CfgRecordPlaytime.IsChecked == true;
        c.PausePlaytimeUnfocused = CfgPauseUnfocused.IsChecked == true;
        c.AllowUnknownStats = CfgAllowUnknownStats.IsChecked == true;
        c.SaveOnlyHigherStatProgress = CfgSaveOnlyHigherStat.IsChecked == true;
        c.EnableSteamPreownedIds = CfgPreownedIds.IsChecked == true;
        c.AchievementsBypass = CfgAchBypass.IsChecked == true;
        c.ForceSteamHttpSuccess = CfgForceHttpSuccess.IsChecked == true;
        c.SteamHardwareType = Math.Max(0, CfgHardwareType.SelectedIndex);

        c.BranchName = string.IsNullOrWhiteSpace(CfgBranchName.Text) ? "public" : CfgBranchName.Text.Trim();
        c.IsBetaBranch = CfgIsBetaBranch.IsChecked == true;
        c.UnlockAllDlcs = CfgUnlockAllDlcs.IsChecked == true;
        c.EnableSteamInput = CfgEnableSteamInput.IsChecked == true;
        c.CreateDefaultCloudDir = CfgCreateCloudDir.IsChecked == true;
        c.ControllerType = (CfgControllerType.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "XBOX360";
        c.Dlcs = _currentDlcs.ToList();

        c.PurchasedKeysText = CfgPurchasedKeys.Text;
        c.DepotsText = CfgDepots.Text;
        c.AppPathsText = CfgAppPaths.Text;
        c.ColdForceInjectSteamClient = CfgColdForceClient.IsChecked == true;
        c.ColdForceInjectOverlay = CfgColdForceOverlay.IsChecked == true;
        c.ColdInjectStubDrmExtra = CfgColdInjectStubDrm.IsChecked == true;
        c.DeployLegacySteamOldLib = CfgDeployLegacySteamDll.IsChecked == true;
        c.ColdPersistenceMode = Math.Max(0, CfgColdPersistence.SelectedIndex);
        c.ColdCommandLine = CfgColdArgs.Text.Trim();
        c.ExtraDlls = _currentExtraDlls.ToList();

        c.EnableExperimentalOverlay = CfgEnableOverlay.IsChecked == true;
        c.AlwaysShowFps = CfgAlwaysShowFps.IsChecked == true;
        c.AlwaysShowFrametime = CfgAlwaysShowFrametime.IsChecked == true;
        c.AlwaysShowPlaytime = CfgAlwaysShowPlaytime.IsChecked == true;
        c.EnableScreenshot = CfgEnableScreenshot.IsChecked == true;
        c.DisableWarningAny = CfgDisableWarnings.IsChecked == true;
        c.DisableAchievementProgress = CfgDisableAchProgress.IsChecked == true;
        c.KeyCombo = string.IsNullOrWhiteSpace(CfgOverlayHotkey.Text) ? "shift + tab" : CfgOverlayHotkey.Text.Trim();
        if (int.TryParse(CfgHookDelay.Text.Trim(), out int delay) && delay >= 0)
            c.HookDelaySec = delay;
        c.PosAchievement = (CfgPosAchievement.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "bot_right";
        c.NotificationHexColor = CfgNotifHexColor.Text.Trim();
        c.FontSize = CfgFontSizeSlider.Value;
        c.NotificationRounding = CfgRoundingSlider.Value;
        c.NotificationDurationAchievement = CfgDurationSlider.Value;
    }

    private void PickAvatarBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose Player Avatar Image",
            Filter = "Image Files (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg"
        };
        if (dlg.ShowDialog() != true) return;

        _prefs.DefaultProfile.AvatarSourcePath = dlg.FileName;
        if (_currentGame != null) _currentGame.Config.AvatarSourcePath = dlg.FileName;
        CfgEnableAvatar.IsChecked = true;
        LoadAvatarPreview(dlg.FileName);
        CommitProfileAutoSave();
    }

    private void ClearAvatarBtn_Click(object sender, RoutedEventArgs e)
    {
        _prefs.DefaultProfile.AvatarSourcePath = string.Empty;
        if (_currentGame != null) _currentGame.Config.AvatarSourcePath = string.Empty;
        LoadAvatarPreview(string.Empty);
        CommitProfileAutoSave();
    }

    private void LoadAvatarPreview(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            AvatarPreviewImage.Source = null;
            TopMiniAvatarImage.Source = null;
            AvatarPlaceholderText.Visibility = Visibility.Visible;
            AvatarFileNameText.Text = "No avatar selected";
            return;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            AvatarPreviewImage.Source = bmp;
            TopMiniAvatarImage.Source = bmp;
            AvatarPlaceholderText.Visibility = Visibility.Collapsed;
            AvatarFileNameText.Text = Path.GetFileName(path);
        }
        catch
        {
            AvatarPreviewImage.Source = null;
            TopMiniAvatarImage.Source = null;
            AvatarPlaceholderText.Visibility = Visibility.Visible;
        }
    }

    private void PickFontBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Custom Overlay Font (.ttf / .otf)",
            Filter = "Font Files (*.ttf;*.otf)|*.ttf;*.otf"
        };
        if (dlg.ShowDialog() != true) return;

        var target = _currentGame?.Config ?? _prefs.DefaultProfile;
        target.FontOverrideSourcePath = dlg.FileName;
        target.FontOverrideFileName = Path.GetFileName(dlg.FileName);
        CfgFontOverrideBox.Text = target.FontOverrideFileName;
        CommitAdvancedAutoSave();
    }

    private void PickAchSoundBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Select Achievement Notification Sound (.wav)", Filter = "WAV Audio (*.wav)|*.wav" };
        if (dlg.ShowDialog() != true) return;

        var target = _currentGame?.Config ?? _prefs.DefaultProfile;
        target.AchievementSoundPath = dlg.FileName;
        CfgAchSoundBox.Text = Path.GetFileName(dlg.FileName);
        CommitAdvancedAutoSave();
    }

    private void PickFriendSoundBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Select Friend Invite Notification Sound (.wav)", Filter = "WAV Audio (*.wav)|*.wav" };
        if (dlg.ShowDialog() != true) return;

        var target = _currentGame?.Config ?? _prefs.DefaultProfile;
        target.FriendSoundPath = dlg.FileName;
        CfgFriendSoundBox.Text = Path.GetFileName(dlg.FileName);
        CommitAdvancedAutoSave();
    }

    private async void TestAchSoundBtn_Click(object sender, RoutedEventArgs e)
    {
        var target = _currentGame?.Config ?? _prefs.DefaultProfile;
        TryPlayWav(await ResolvePreviewSoundAsync(target.AchievementSoundPath, "overlay_achievement_notification.wav"));
    }

    private async void TestFriendSoundBtn_Click(object sender, RoutedEventArgs e)
    {
        var target = _currentGame?.Config ?? _prefs.DefaultProfile;
        TryPlayWav(await ResolvePreviewSoundAsync(target.FriendSoundPath, "overlay_friend_notification.wav"));
    }

    /// <summary>
    /// Resolves a custom override first, then falls back to the matching default notification sound
    /// that ships inside the built-in engine.
    /// </summary>
    private async Task<string?> ResolvePreviewSoundAsync(string? customPath, string defaultFileName)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
            return customPath;

        try
        {
            var engine = await GetReadyEngineAsync();
            return string.IsNullOrEmpty(engine.ExampleSoundsDir)
                ? null
                : Path.Combine(engine.ExampleSoundsDir, defaultFileName);
        }
        catch (Exception ex)
        {
            AppendLog($"[AUDIO] Built-in notification sounds are unavailable: {ex.Message}");
            return null;
        }
    }

    private void TryPlayWav(string? wavPath)
    {
        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
        {
            AppendLog("[AUDIO] No .wav file found yet. Pick a custom .wav to preview it.");
            return;
        }
        try { PlaySoundW(wavPath, IntPtr.Zero, SND_FILENAME | SND_ASYNC); } catch { }
    }

    private void AddExtraDllBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Select Extra DLL to Inject / Load", Filter = "DLL Files (*.dll)|*.dll", Multiselect = true };
        if (dlg.ShowDialog() != true) return;

        bool added = false;
        foreach (var file in dlg.FileNames)
        {
            if (!_currentExtraDlls.Any(x => x.SourcePath.Equals(file, StringComparison.OrdinalIgnoreCase)))
            {
                _currentExtraDlls.Add(new ExtraDllEntry { SourcePath = file, FileName = Path.GetFileName(file), Enabled = true });
                added = true;
            }
        }
        if (added) CommitAdvancedAutoSave();
    }

    private void RemoveExtraDllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ExtraDllsListBox.SelectedItem is ExtraDllEntry sel)
        {
            _currentExtraDlls.Remove(sel);
            CommitAdvancedAutoSave();
        }
    }

    private void CreateModScaffoldBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentGame == null)
        {
            MessageBox.Show("Select a game in LIBRARY first.", "Workshop Mods", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string modId = ModIdInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(modId) || !ulong.TryParse(modId, out _))
        {
            MessageBox.Show("Enter a numeric Steam Workshop Mod ID (e.g. 123456789).", "Invalid Mod ID", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _patcherService.CreateWorkshopModScaffold(_currentGame, modId, ModTitleInputBox.Text.Trim(), AppendLog);
        UpdateGameBadges(_currentGame);
        ModIdInputBox.Clear();
        ModTitleInputBox.Clear();
        MessageBox.Show($"Created Workshop Mod folder & mods.json entry for Mod ID {modId}!", "Mod Scaffold Ready", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void RefreshIniPreviewBtn_Click(object sender, RoutedEventArgs e) => UpdateLiveIniPreview();

    private void UpdateLiveIniPreview()
    {
        var tempProfile = (_currentGame?.Config ?? _prefs.DefaultProfile).Clone();
        CopyProfileFields(_prefs.DefaultProfile, tempProfile);
        SyncLanFromUi(tempProfile);
        SyncAdvancedFromUi(tempProfile);
        LiveIniPreviewBox.Text = PatcherService.BuildCombinedPreview(tempProfile, _currentGame);
    }

    private void AdvField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        ScheduleAdvancedAutoSave();
    }

    private void AdvField_ImmediateChanged(object sender, RoutedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        _advSaveTimer.Stop();
        CommitAdvancedAutoSave();
    }

    private void DlcDataGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        Dispatcher.BeginInvoke(() => ScheduleAdvancedAutoSave(), DispatcherPriority.Background);
    }

    private void ScheduleAdvancedAutoSave()
    {
        _advSaveTimer.Stop();
        _advSaveTimer.Start();
    }

    private bool CommitAdvancedAutoSave(bool showBadge = true)
    {
        try
        {
            if (_currentGame != null)
            {
                CopyProfileFields(_prefs.DefaultProfile, _currentGame.Config);
                SyncAdvancedFromUi(_currentGame.Config);
                _storageService.SaveLibrary(_library);
                _ = SyncPatchedGameSettingsToDiskAsync(_currentGame);
                UpdateGameBadges(_currentGame);
            }
            else
            {
                SyncAdvancedFromUi(_prefs.DefaultProfile);
                _storageService.SavePreferences(_prefs);
            }

            if (AdvTabIni.IsChecked == true)
                UpdateLiveIniPreview();

            if (showBadge)
            {
                FlashAutoSaveBadge(AdvAutoSaveBadge);
                SetFooter(_currentGame != null
                    ? $"Config auto-saved for {_currentGame.Name}."
                    : "Default config auto-saved.");
            }
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Config auto-save failed: {ex.Message}");
            SetFooter($"Save failed: {ex.Message}");
            return false;
        }
    }

    private void GenerateSteamId_Click(object sender, RoutedEventArgs e)
    {
        CfgSteamId.Text = StorageService.GenerateRandomSteamId64();
        _profileSaveTimer.Stop();
        CommitProfileAutoSave();
    }

    private void AddDlcRow_Click(object sender, RoutedEventArgs e)
    {
        _currentDlcs.Add(new DlcEntry { Id = "000000", Name = "New DLC", Enabled = true });
        CommitAdvancedAutoSave();
    }

    private void RemoveDlcRow_Click(object sender, RoutedEventArgs e)
    {
        if (DlcDataGrid.SelectedItem is DlcEntry sel)
        {
            _currentDlcs.Remove(sel);
            CommitAdvancedAutoSave();
        }
    }

    private void ClearDlcsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentDlcs.Count == 0) return;
        if (MessageBox.Show("Clear all DLC entries from this table?", "Clear DLCs", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            _currentDlcs.Clear();
            CommitAdvancedAutoSave();
        }
    }

    private void CfgSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        UpdateLiveToastPreview();
        if (!IsSyncingUi)
            ScheduleAdvancedAutoSave();
    }

    private void CfgNotifHexColor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateLiveToastPreview();
        if (!IsSyncingUi)
            ScheduleAdvancedAutoSave();
    }

    private void UpdateLiveToastPreview()
    {
        if (FontSizeLabel != null)
            FontSizeLabel.Text = $"Font Size: {CfgFontSizeSlider.Value:0} px";
        if (RoundingLabel != null)
            RoundingLabel.Text = $"Corner Rounding: {CfgRoundingSlider.Value:0} px";
        if (DurationLabel != null)
            DurationLabel.Text = $"Popup Duration: {CfgDurationSlider.Value:0.0} s";

        if (LiveToastPreviewCard != null)
        {
            LiveToastPreviewCard.CornerRadius = new CornerRadius(CfgRoundingSlider.Value);
            LiveToastTitle.FontSize = Math.Clamp(CfgFontSizeSlider.Value * 0.72, 11, 19);
            LiveToastDesc.FontSize = Math.Clamp(CfgFontSizeSlider.Value * 0.54, 9.5, 13.5);
            try
            {
                var col = (Color)ColorConverter.ConvertFromString(CfgNotifHexColor.Text.Trim());
                var brush = new SolidColorBrush(col);
                NotifColorPreview.Background = brush;
                LiveToastPreviewCard.Background = brush;
            }
            catch { }
        }
    }

    private static void SelectComboByContent(ComboBox cb, string value)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                return;
            }
        }
        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    private static void SelectComboByTag(ComboBox cb, string tagValue)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tagValue, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                return;
            }
        }
        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    #endregion
}
