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
    #region User-Friendly LAN & Radmin VPN Hub

    private void RefreshLanAdapters()
    {
        _detectedAdapters = LanNetworkService.DetectActiveAdapters();
        _uiSyncDepth++;
        try
        {
            LanAdapterCombo.Items.Clear();
            foreach (var ad in _detectedAdapters)
                LanAdapterCombo.Items.Add(new ComboBoxItem { Content = $"{ad.NetworkKind} — {ad.AdapterName}", Tag = ad });

            if (_detectedAdapters.Count > 0)
            {
                LanAdapterCombo.SelectedIndex = 0;
                ApplySelectedLanAdapter(_detectedAdapters[0]);
            }
            else
            {
                LanPrimaryIpText.Text = "Offline";
                LanNetworkKindText.Text = "NO ADAPTER";
                LanStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E5A93C"));
                FooterLanDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E5A93C"));
                FooterLanIpText.Text = "Offline";
            }
        }
        finally
        {
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }
    }

    private void ApplySelectedLanAdapter(LanAdapterInfo ad)
    {
        LanPrimaryIpText.Text = ad.IpAddress;
        LanNetworkKindText.Text = ad.NetworkKind.ToUpperInvariant();
        var col = (Color)ColorConverter.ConvertFromString(ad.BadgeColorHex);
        var brush = new SolidColorBrush(col);
        LanStatusDot.Fill = brush;
        LanNetworkKindText.Foreground = brush;
        FooterLanDot.Fill = brush;
        FooterLanIpText.Text = $"{ad.NetworkKind}: {ad.IpAddress}";
        UpdateHomeTelemetryCards();
    }

    private void LanAdapterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        if (LanAdapterCombo.SelectedItem is ComboBoxItem item && item.Tag is LanAdapterInfo ad)
            ApplySelectedLanAdapter(ad);
    }

    private void LanRefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshLanAdapters();
        _ = PingAllLanPeersAsync();
        SetFooter("Network adapters, VPN IP & friend pings refreshed.");
    }

    private void LanCopyIpBtn_Click(object sender, RoutedEventArgs e)
    {
        string ip = LanPrimaryIpText.Text.Trim();
        if (!string.IsNullOrWhiteSpace(ip) && ip != "Offline" && ip != "0.0.0.0")
        {
            Clipboard.SetText(ip);
            SetFooter($"Copied IP to clipboard: {ip}");
        }
    }

    private void RefreshLanPageContext()
    {
        var targetCfg = _currentGame?.Config ?? _prefs.DefaultProfile;
        LoadLanToUi(targetCfg);
        LanTargetHintText.Text = _currentGame != null
            ? $"Game: {_currentGame.Name} • AppID: {(string.IsNullOrEmpty(_currentGame.AppId) ? "None" : _currentGame.AppId)}"
            : "Global Default Profile — edits auto-save automatically";
    }

    private void LoadLanToUi(GbeConfigProfile c)
    {
        _uiSyncDepth++;
        try
        {
            CfgDisableLanOnly.IsChecked = c.DisableLanOnly;
            CfgAutoAcceptAnyInvite.IsChecked = c.AutoAcceptAnyInvite;
            CfgShareLeaderboards.IsChecked = c.ShareLeaderboardsOverNetwork;
            CfgOfflineMode.IsChecked = c.OfflineMode;
            CfgDisableNetworking.IsChecked = c.DisableNetworking;
            CfgListenPort.Text = c.ListenPort.ToString();
            CfgAutoAcceptIds.Text = c.AutoAcceptInviteIds;

            _lanPeers.Clear();
            foreach (var raw in (c.CustomBroadcastIps ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string ip = raw.Trim();
                if (string.IsNullOrWhiteSpace(ip) || ip.StartsWith("#")) continue;
                _lanPeers.Add(new LanPeerEntry
                {
                    Address = ip,
                    KindLabel = LanNetworkService.ClassifyPeerAddress(ip)
                });
            }
        }
        finally
        {
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }
    }

    private void SyncLanFromUi(GbeConfigProfile c)
    {
        c.DisableLanOnly = CfgDisableLanOnly.IsChecked == true;
        c.AutoAcceptAnyInvite = CfgAutoAcceptAnyInvite.IsChecked == true;
        c.ShareLeaderboardsOverNetwork = CfgShareLeaderboards.IsChecked == true;
        c.OfflineMode = CfgOfflineMode.IsChecked == true;
        c.DisableNetworking = CfgDisableNetworking.IsChecked == true;
        if (int.TryParse(CfgListenPort.Text.Trim(), out int port) && port > 1024 && port <= 65535)
            c.ListenPort = port;
        c.AutoAcceptInviteIds = CfgAutoAcceptIds.Text;
        c.CustomBroadcastIps = string.Join(Environment.NewLine, _lanPeers.Select(p => p.Address));
    }

    private static void CopyLanFields(GbeConfigProfile src, GbeConfigProfile dst)
    {
        dst.DisableLanOnly = src.DisableLanOnly;
        dst.AutoAcceptAnyInvite = src.AutoAcceptAnyInvite;
        dst.ShareLeaderboardsOverNetwork = src.ShareLeaderboardsOverNetwork;
        dst.OfflineMode = src.OfflineMode;
        dst.DisableNetworking = src.DisableNetworking;
        dst.ListenPort = src.ListenPort;
        dst.AutoAcceptInviteIds = src.AutoAcceptInviteIds;
        dst.CustomBroadcastIps = src.CustomBroadcastIps;
    }

    private void LanNewPeerBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddLanPeerFromInput();
            e.Handled = true;
        }
    }

    private void LanAddPeerBtn_Click(object sender, RoutedEventArgs e) => AddLanPeerFromInput();

    private void AddLanPeerFromInput()
    {
        string addr = LanNewPeerBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(addr)) return;

        if (!_lanPeers.Any(p => p.Address.Equals(addr, StringComparison.OrdinalIgnoreCase)))
        {
            string kind = LanNetworkService.ClassifyPeerAddress(addr);
            _lanPeers.Add(new LanPeerEntry { Address = addr, KindLabel = kind });

            // Automatically enable VPN/external subnet support when adding Radmin / Hamachi / external peer
            if (kind.Contains("VPN", StringComparison.OrdinalIgnoreCase) || kind.Contains("Hamachi", StringComparison.OrdinalIgnoreCase) || kind == "Direct IP" || kind == "Hostname")
            {
                _uiSyncDepth++;
                CfgDisableLanOnly.IsChecked = true;
                _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
            }
            LanNewPeerBox.Clear();
            _lanSaveTimer.Stop();
            CommitLanAutoSave();
            _ = PingAllLanPeersAsync();
        }
        else
        {
            LanNewPeerBox.Clear();
        }
    }

    private void LanRemovePeerBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is LanPeerEntry peer)
        {
            _lanPeers.Remove(peer);
            _lanSaveTimer.Stop();
            CommitLanAutoSave();
        }
    }

    private void LanField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        _lanSaveTimer.Stop();
        _lanSaveTimer.Start();
    }

    private void LanField_ImmediateChanged(object sender, RoutedEventArgs e)
    {
        if (IsSyncingUi || !IsLoaded) return;
        _lanSaveTimer.Stop();
        CommitLanAutoSave();
    }

    private bool CommitLanAutoSave(bool showBadge = true)
    {
        try
        {
            SyncLanFromUi(_prefs.DefaultProfile);
            _storageService.SavePreferences(_prefs);

            if (_currentGame != null)
            {
                CopyLanFields(_prefs.DefaultProfile, _currentGame.Config);
                _storageService.SaveLibrary(_library);
                _ = SyncPatchedGameSettingsToDiskAsync(_currentGame);
            }

            if (showBadge)
            {
                FlashAutoSaveBadge(LanAutoSaveBadge);
                SetFooter(_currentGame != null
                    ? $"LAN auto-saved for {_currentGame.Name}."
                    : "LAN settings auto-saved.");
            }
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] LAN auto-save failed: {ex.Message}");
            SetFooter($"Save failed: {ex.Message}");
            return false;
        }
    }

    private async Task PingAllLanPeersAsync()
    {
        if (_isPingingLanPeers || _lanPeers.Count == 0 || WindowState == WindowState.Minimized)
            return;

        _isPingingLanPeers = true;
        try
        {
            var snapshot = _lanPeers.ToList();
            var tasks = snapshot.Select(async peer =>
            {
                var (text, colorHex) = await LanNetworkService.PingPeerAsync(peer.Address);
                await Dispatcher.InvokeAsync(() =>
                {
                    peer.PingText = text;
                    peer.PingColorHex = colorHex;
                });
            });
            await Task.WhenAll(tasks);
        }
        catch { }
        finally
        {
            _isPingingLanPeers = false;
        }
    }

    #endregion
}
