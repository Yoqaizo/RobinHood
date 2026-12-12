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
    #region Home Hub, Quick Auto-Patch Wizard, AppID Modal & Live 8.8.8.8 Ping

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HandleEngineSelectKey(e.Key))
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && AppIdPromptOverlay.Visibility == Visibility.Visible)
        {
            ResolveAppIdPrompt(cancelled: true, appId: string.Empty);
            e.Handled = true;
        }
    }

    private async Task RefreshLivePingAsync()
    {
        if (_isPinging || WindowState == WindowState.Minimized) return;
        _isPinging = true;
        try
        {
            var result = await Task.Run(async () =>
            {
                const string targetIpStr = "8.8.8.8";
                var targetIp = IPAddress.Parse(targetIpStr);

                // 1. Direct ICMP ping to 8.8.8.8 (zero DNS overhead)
                try
                {
                    using var ping = new Ping();
                    var reply = await ping.SendPingAsync(targetIp, 2000);
                    if (reply.Status == IPStatus.Success)
                        return (Ms: (long?)Math.Max(1, reply.RoundtripTime), Mode: "ICMP");
                }
                catch { }

                // 2. Fallback: TCP connect latency to 8.8.8.8:443 or 8.8.8.8:53 if ICMP is blocked
                foreach (int port in new[] { 443, 53 })
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(2000);
                        using var tcp = new TcpClient();
                        var sw = Stopwatch.StartNew();
                        await tcp.ConnectAsync(targetIp, port, cts.Token);
                        sw.Stop();
                        if (tcp.Connected)
                            return (Ms: (long?)Math.Max(1, sw.ElapsedMilliseconds), Mode: "TCP");
                    }
                    catch { }
                }

                return (Ms: (long?)null, Mode: string.Empty);
            });

            if (result.Ms.HasValue)
            {
                long ms = result.Ms.Value;
                HomePingValueText.Text = $"{ms} ms";
                string colorHex = ms < 85 ? "#59BF40" : (ms < 170 ? "#E5A93C" : "#E05252");
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorHex));
                HomePingDot.Fill = brush;
                HomePingValueText.Foreground = brush;
                HomePingSubText.Text = $"8.8.8.8 • Online • {result.Mode}";
            }
            else
            {
                HomePingValueText.Text = "Offline";
                var red = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E05252"));
                HomePingDot.Fill = red;
                HomePingValueText.Foreground = red;
                HomePingSubText.Text = "8.8.8.8 • Unreachable";
            }
        }
        finally
        {
            _isPinging = false;
        }
    }

    private void UpdateHomeTelemetryCards()
    {
        if (HomeLibCountText == null || HomeLanIpText == null) return;

        // Card 2: Active LAN / VPN
        if (_detectedAdapters.Count > 0)
        {
            var ad = (LanAdapterCombo?.SelectedItem as ComboBoxItem)?.Tag as LanAdapterInfo ?? _detectedAdapters[0];
            HomeLanIpText.Text = ad.IpAddress;
            HomeLanKindText.Text = $"{ad.NetworkKind} • {ad.AdapterName}";
            HomeLanDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(ad.BadgeColorHex));
        }
        else
        {
            HomeLanIpText.Text = "Offline";
            HomeLanKindText.Text = "No active network adapter";
            HomeLanDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E5A93C"));
        }

        // Card 3: Library
        int total = _library.Count;
        int patched = _library.Count(g => g.IsPatched);
        HomeLibCountText.Text = total == 1 ? $"1 Game • {patched} Patched" : $"{total} Games • {patched} Patched";

        if (total == 0)
        {
            HomeLibStatusText.Text = "Ready";
            HomeLibDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#66C0F4"));
        }
        else if (patched == total)
        {
            HomeLibStatusText.Text = "Patched";
            HomeLibDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#59BF40"));
        }
        else
        {
            HomeLibStatusText.Text = patched == 0 ? "Ready" : $"Patched {patched} of {total}";
            HomeLibDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#66C0F4"));
        }
    }

    private bool _homeQuickPatchBusy;

    private async void HomeChooseFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose Game Folder to Patch" };
        if (dlg.ShowDialog() != true) return;
        await RunHomeQuickPatchBatchAsync(new[] { dlg.FolderName });
    }

    /// <summary>
    /// The one Home workflow, shared by the folder picker and drag-and-drop. Every item is validated,
    /// then handled one at a time, each with its own engine choice. Invalid items are reported, not
    /// silently dropped. A second run is refused while one is in progress.
    /// </summary>
    private async Task RunHomeQuickPatchBatchAsync(IReadOnlyList<string> paths)
    {
        if (_homeQuickPatchBusy)
        {
            AppendLog("[HOME] A quick patch is already in progress; finish or cancel it first.");
            return;
        }

        var (valid, invalid) = GamePathValidator.CheckMany(paths);
        foreach (var bad in invalid)
            AppendLog($"[HOME] Skipped '{bad.InputPath}': {bad.Error}");
        if (valid.Count == 0)
        {
            if (invalid.Count > 0)
                MessageBox.Show(string.Join("\n", invalid.Select(i => $"• {Path.GetFileName(i.InputPath.TrimEnd('\\'))}: {i.Error}")),
                    "Not a game folder", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _homeQuickPatchBusy = true;
        HomeChooseFolderBtn.IsEnabled = false;
        int patched = 0, skipped = 0, failed = 0;
        try
        {
            for (int i = 0; i < valid.Count; i++)
            {
                string? note = valid.Count > 1 ? $"{i + 1} / {valid.Count}" : null;
                switch (await RunHomeQuickAutoPatchAsync(valid[i], note))
                {
                    case true: patched++; break;
                    case false: failed++; break;
                    default: skipped++; break;
                }
            }
            if (valid.Count > 1 || invalid.Count > 0)
                AppendLog($"[HOME] Batch finished: {patched} patched, {skipped} cancelled, {failed} failed, {invalid.Count} invalid.");
        }
        finally
        {
            _homeQuickPatchBusy = false;
            HomeChooseFolderBtn.IsEnabled = true;
        }
    }

    /// <summary>
    /// Handles one game. Returns true when patched, false on failure, null when the user cancelled
    /// (in which case neither the game folder nor the library was changed).
    /// </summary>
    private async Task<bool?> RunHomeQuickAutoPatchAsync(GamePathCheck target, string? progressNote)
    {
        HomeQuickStatusPanel.Visibility = Visibility.Visible;
        try
        {
            // Step 1: Scan game folder locally (checks steam_appid.txt & emulator INIs). Read-only.
            HomeQuickStatusText.Text = "Scanning game folder & checking local AppID...";
            SetFooter("Scanning game folder...");
            string targetPath = target.ExecutablePath ?? target.GameDirectory;
            AppendLog($"[HOME] Quick patch started for: {targetPath}");

            var scanned = await Task.Run(() => _scannerService.ScanGameFolder(targetPath, _prefs.DefaultProfile));
            if (scanned.DetectedDlls.Count == 0 && string.IsNullOrWhiteSpace(scanned.ExecutablePath))
            {
                AppendLog($"[HOME] {target.GameDirectory} has no steam_api DLL and no .exe; it does not look like a game.");
                MessageBox.Show($"{target.GameDirectory}\n\nNo steam_api.dll / steam_api64.dll and no game .exe were found here, so nothing was changed.",
                    "Not a game folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            var existing = _library.FirstOrDefault(g =>
                g.GameDirectory.Equals(scanned.GameDirectory, StringComparison.OrdinalIgnoreCase));

            // Step 2: Ask which engine to use. Nothing has been written yet; cancelling here leaves
            // the game folder AND the library exactly as they were.
            HomeQuickStatusText.Text = "Waiting for engine selection...";
            string displayName = existing?.Name ?? scanned.Name;
            var selection = await ShowEngineSelectModalAsync(displayName, progressNote);
            if (selection is not EngineSelection chosen)
            {
                AppendLog($"[HOME] Engine selection cancelled for {displayName}; nothing was changed.");
                SetFooter("Quick patch cancelled.");
                return null;
            }

            // Step 3: Confirmed. Merge into the library and record the chosen engine (desired state).
            ManagedGameEntry game;
            // What a Cancel in the AppID prompt must restore (the engine modal is the only commit point
            // for the selection; the AppID prompt can still back out of the whole quick patch).
            bool insertedNew = existing == null;
            var revertBackend = existing?.Backend;
            var revertMode = existing?.PatchMode;
            var revertConfig = existing?.Config.Clone();
            if (existing != null)
            {
                existing.DetectedDlls = scanned.DetectedDlls;
                existing.IsPatched = scanned.IsPatched;
                if (string.IsNullOrWhiteSpace(existing.ExecutablePath))
                    existing.ExecutablePath = scanned.ExecutablePath;
                if (string.IsNullOrWhiteSpace(existing.AppId) && !string.IsNullOrWhiteSpace(scanned.AppId))
                    existing.AppId = scanned.AppId;
                game = existing;
            }
            else
            {
                _library.Insert(0, scanned);
                game = scanned;
            }

            ApplySelectionToGame(game, chosen);
            CopyProfileFields(_prefs.DefaultProfile, game.Config);
            AppendLog($"[HOME] Engine for {game.Name}: {chosen.Label}");

            // Fail early on a capability problem (e.g. ColdClient without an .exe) before any prompts.
            string? problem = _deploymentService.Validate(game, chosen);
            if (problem != null)
            {
                ApplyLibraryFilter();
                _storageService.SaveLibrary(_library);
                AppendLog($"[HOME] Cannot patch {game.Name}: {problem}");
                MessageBox.Show(problem, "Quick Patch", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            // Step 4: Resolve AppID — local file first, then auto-fetch from Steam Store
            string localAppId = StorageService.NormalizeSteamAppId(game.AppId);
            if (!string.IsNullOrEmpty(localAppId))
            {
                game.AppId = localAppId;
                AppendLog($"[HOME] Found local Steam AppID inside game files: {localAppId}");
                HomeQuickStatusText.Text = $"Found local AppID {localAppId} — fetching Steam cover...";
                try
                {
                    var meta = await _steamService.FetchByAppIdAsync(localAppId);
                    if (meta != null)
                    {
                        game.Name = meta.Name;
                        game.CoverImageUrl = meta.HeaderImageUrl;
                        game.Config.SupportedLanguages = meta.SupportedLanguages;
                        if (meta.Dlcs.Count > 0 && game.Config.Dlcs.Count == 0)
                            game.Config.Dlcs = meta.Dlcs;
                    }
                }
                catch { }
            }
            else
            {
                HomeQuickStatusText.Text = "No local AppID — auto-fetching from Steam Store...";
                try
                {
                    string query = !string.IsNullOrWhiteSpace(game.Name)
                        ? game.Name
                        : Path.GetFileNameWithoutExtension(game.ExecutablePath);
                    var meta = await _steamService.SearchByNameAsync(query);
                    if (meta != null && !string.IsNullOrWhiteSpace(meta.AppId))
                    {
                        game.AppId = meta.AppId;
                        game.Name = meta.Name;
                        game.CoverImageUrl = meta.HeaderImageUrl;
                        game.Config.SupportedLanguages = meta.SupportedLanguages;
                        if (meta.Dlcs.Count > 0 && game.Config.Dlcs.Count == 0)
                            game.Config.Dlcs = meta.Dlcs;
                        AppendLog($"[HOME] Auto-fetched AppID {meta.AppId} ({meta.Name}) from Steam Store.");
                    }
                }
                catch (Exception ex)
                {
                    AppendLog($"[HOME] Steam auto-fetch unavailable: {ex.Message}");
                }
            }

            // Step 5: If AppID is STILL not found -> show sleek animated graphical modal with Enter AppID / Skip!
            if (string.IsNullOrWhiteSpace(StorageService.NormalizeSteamAppId(game.AppId)))
            {
                HomeQuickStatusText.Text = "Waiting for Steam AppID input or Skip...";
                var (cancelled, manualAppId) = await ShowAppIdPromptModalAsync(game.Name);
                if (cancelled)
                {
                    // Undo what this quick patch staged: the new entry, or the engine choice and the
                    // profile copied onto an existing game. Nothing was written to the game folder.
                    if (insertedNew)
                        _library.Remove(game);
                    else
                    {
                        game.Backend = revertBackend!.Value;
                        game.PatchMode = revertMode!.Value;
                        game.Config = revertConfig!;
                    }
                    ApplyLibraryFilter();
                    _storageService.SaveLibrary(_library);
                    SetFooter("Quick patch cancelled.");
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(manualAppId))
                {
                    game.AppId = manualAppId;
                    HomeQuickStatusText.Text = $"Fetching cover for AppID {manualAppId}...";
                    try
                    {
                        var meta = await _steamService.FetchByAppIdAsync(manualAppId);
                        if (meta != null)
                        {
                            game.Name = meta.Name;
                            game.CoverImageUrl = meta.HeaderImageUrl;
                            game.Config.SupportedLanguages = meta.SupportedLanguages;
                            if (meta.Dlcs.Count > 0 && game.Config.Dlcs.Count == 0)
                                game.Config.Dlcs = meta.Dlcs;
                        }
                    }
                    catch { }
                }
                else
                {
                    // Skipping the AppID never chooses or changes the engine.
                    AppendLog($"[HOME] User skipped Steam AppID — patching with {chosen.Label}.");
                }
            }

            // Step 6: Prepare the selected engine and patch, all-or-nothing.
            HomeQuickStatusText.Text = $"Patching '{game.Name}' with {chosen.Label}...";
            SetFooter($"Patching {game.Name}...");
            bool ok = await DeployGameAsync(game, "Quick Patch Error");

            ApplyLibraryFilter();
            _storageService.SaveLibrary(_library);
            UpdateHomeTelemetryCards();
            if (!ok)
            {
                SetFooter("Quick patch failed.");
                return false;
            }

            // Step 7: Ensure cover is cached & ready, then open LIBRARY and show the patched game!
            if (string.IsNullOrWhiteSpace(game.CoverImageUrl) && !string.IsNullOrWhiteSpace(game.AppId))
                game.CoverImageUrl = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{game.AppId}/header.jpg";
            await _coverCache.HydrateGameCoverAsync(game);
            _storageService.SaveLibrary(_library);

            SwitchFullPage("Library", recordHistory: true);
            SelectGame(game, animate: true);
            SetFooter($"Patched & opened in Library: {game.Name}");
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] Quick patch failed: {ex.Message}");
            MessageBox.Show($"Quick patch failed:\n{ex.Message}", "Quick Patch Error", MessageBoxButton.OK, MessageBoxImage.Error);
            SetFooter("Quick patch failed.");
            return false;
        }
        finally
        {
            HomeQuickStatusPanel.Visibility = Visibility.Collapsed;
        }
    }

    private Task<(bool Cancelled, string AppId)> ShowAppIdPromptModalAsync(string gameName)
    {
        _appIdPromptTcs = new TaskCompletionSource<(bool Cancelled, string AppId)>();

        AppIdPromptGameNameText.Text = string.IsNullOrWhiteSpace(gameName) ? "Unknown Game" : gameName;
        AppIdPromptInputBox.Text = string.Empty;
        AppIdPromptErrorText.Visibility = Visibility.Collapsed;
        AppIdPromptOverlay.Visibility = Visibility.Visible;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        AppIdPromptOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        AppIdPromptScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        AppIdPromptScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });

        Dispatcher.BeginInvoke(() => AppIdPromptInputBox.Focus(), DispatcherPriority.Input);
        return _appIdPromptTcs.Task;
    }

    private void ResolveAppIdPrompt(bool cancelled, string appId)
    {
        AppIdPromptOverlay.Visibility = Visibility.Collapsed;
        var tcs = _appIdPromptTcs;
        _appIdPromptTcs = null;
        tcs?.TrySetResult((cancelled, appId));
    }

    private void AppIdPromptConfirmBtn_Click(object sender, RoutedEventArgs e)
    {
        string normalized = StorageService.NormalizeSteamAppId(AppIdPromptInputBox.Text);
        if (string.IsNullOrEmpty(normalized))
        {
            AppIdPromptErrorText.Text = "Enter a valid numeric Steam AppID, or click Skip.";
            AppIdPromptErrorText.Visibility = Visibility.Visible;
            AppIdPromptInputBox.Focus();
            return;
        }
        ResolveAppIdPrompt(cancelled: false, appId: normalized);
    }

    private void AppIdPromptSkipBtn_Click(object sender, RoutedEventArgs e) => ResolveAppIdPrompt(cancelled: false, appId: string.Empty);

    private void AppIdPromptCancelBtn_Click(object sender, RoutedEventArgs e) => ResolveAppIdPrompt(cancelled: true, appId: string.Empty);

    private void AppIdPromptCancel_MouseDown(object sender, MouseButtonEventArgs e) => ResolveAppIdPrompt(cancelled: true, appId: string.Empty);

    private void AppIdPromptInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AppIdPromptConfirmBtn_Click(sender, e);
            e.Handled = true;
        }
    }
    #endregion
}
