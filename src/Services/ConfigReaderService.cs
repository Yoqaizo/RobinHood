using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using RobinHood.Models;

namespace RobinHood.Services;

public class ConfigReaderService
{
    public bool TryLoadFromSteamSettings(string settingsDir, GbeConfigProfile target, string? gameRootForColdClient = null)
    {
        bool anyLoaded = false;

        if (Directory.Exists(settingsDir))
        {
            var merged = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            string[] iniFiles =
            {
                "configs.user.ini",
                "configs.main.ini",
                "configs.app.ini",
                "configs.overlay.ini"
            };

            foreach (string fileName in iniFiles)
            {
                string path = Path.Combine(settingsDir, fileName);
                if (!File.Exists(path)) continue;
                ParseIniInto(path, merged);
                anyLoaded = true;
            }

            if (anyLoaded)
                ApplyIniToProfile(merged, target);

            // Detect existing account_avatar.*
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg" })
            {
                string av = Path.Combine(settingsDir, "account_avatar" + ext);
                if (File.Exists(av))
                {
                    target.AvatarSourcePath = av;
                    anyLoaded = true;
                    break;
                }
            }

            // Detect custom overlay sounds
            string achWav = Path.Combine(settingsDir, "sounds", "overlay_achievement_notification.wav");
            if (File.Exists(achWav)) target.AchievementSoundPath = achWav;
            string frWav = Path.Combine(settingsDir, "sounds", "overlay_friend_notification.wav");
            if (File.Exists(frWav)) target.FriendSoundPath = frWav;

            // supported_languages.txt
            string langsPath = Path.Combine(settingsDir, "supported_languages.txt");
            if (File.Exists(langsPath))
            {
                var langs = ReadCleanLines(langsPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (langs.Count > 0)
                {
                    target.SupportedLanguages = langs;
                    anyLoaded = true;
                }
            }

            // custom_broadcasts.txt
            string broadcastsPath = Path.Combine(settingsDir, "custom_broadcasts.txt");
            if (File.Exists(broadcastsPath))
            {
                target.CustomBroadcastIps = string.Join(Environment.NewLine, ReadCleanLines(broadcastsPath));
                anyLoaded = true;
            }

            // purchased_keys.txt
            string keysPath = Path.Combine(settingsDir, "purchased_keys.txt");
            if (File.Exists(keysPath))
            {
                target.PurchasedKeysText = string.Join(Environment.NewLine, ReadCleanLines(keysPath));
                anyLoaded = true;
            }

            // depots.txt
            string depotsPath = Path.Combine(settingsDir, "depots.txt");
            if (File.Exists(depotsPath))
            {
                target.DepotsText = string.Join(Environment.NewLine, ReadCleanLines(depotsPath));
                anyLoaded = true;
            }

            // auto_accept_invite.txt
            string autoAcceptPath = Path.Combine(settingsDir, "auto_accept_invite.txt");
            if (File.Exists(autoAcceptPath))
            {
                var ids = ReadCleanLines(autoAcceptPath);
                if (ids.Count == 0)
                {
                    target.AutoAcceptAnyInvite = true;
                    target.AutoAcceptInviteIds = string.Empty;
                }
                else
                {
                    target.AutoAcceptAnyInvite = false;
                    target.AutoAcceptInviteIds = string.Join(Environment.NewLine, ids);
                }
                anyLoaded = true;
            }

            // load_dlls folder
            string loadDllsDir = Path.Combine(settingsDir, "load_dlls");
            if (Directory.Exists(loadDllsDir))
            {
                var dlls = Directory.GetFiles(loadDllsDir, "*.dll")
                    .Select(f => new ExtraDllEntry { SourcePath = f, FileName = Path.GetFileName(f), Enabled = true })
                    .ToList();
                if (dlls.Count > 0)
                    target.ExtraDlls = dlls;
            }
        }

        if (!string.IsNullOrWhiteSpace(gameRootForColdClient))
        {
            string coldIniPath = Path.Combine(gameRootForColdClient, "ColdClientLoader.ini");
            if (File.Exists(coldIniPath))
            {
                var cold = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                ParseIniInto(coldIniPath, cold);
                ApplyColdIniToProfile(cold, target);
                anyLoaded = true;
            }
        }

        return anyLoaded;
    }

    private static List<string> ReadCleanLines(string path)
    {
        return File.ReadAllLines(path)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith('#') && !l.StartsWith(';'))
            .ToList();
    }

    private static void ParseIniInto(string filePath, Dictionary<string, Dictionary<string, string>> store)
    {
        try
        {
            string currentSection = string.Empty;
            foreach (string rawLine in File.ReadAllLines(filePath))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith(';'))
                    continue;

                if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
                {
                    currentSection = line.Substring(1, line.Length - 2).Trim();
                    if (!store.ContainsKey(currentSection))
                        store[currentSection] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();

                if (!store.TryGetValue(currentSection, out var secDict))
                {
                    secDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    store[currentSection] = secDict;
                }
                secDict[key] = value;
            }
        }
        catch { }
    }

    private static void ApplyIniToProfile(Dictionary<string, Dictionary<string, string>> ini, GbeConfigProfile c)
    {
        if (TryGet(ini, "user::general", "account_name", out var v) && !string.IsNullOrEmpty(v)) c.AccountName = v;
        if (TryGet(ini, "user::general", "account_steamid", out v) &&
            StorageService.IsValidSteamId64(v) &&
            !string.Equals(v.Trim(), StorageService.LegacyExampleSteamId, StringComparison.Ordinal))
            c.AccountSteamId = v.Trim();
        if (TryGet(ini, "user::general", "language", out v) && !string.IsNullOrEmpty(v)) c.Language = v;
        if (TryGet(ini, "user::general", "ip_country", out v) && !string.IsNullOrEmpty(v)) c.IpCountry = v;
        if (TryGet(ini, "user::general", "ticket", out v)) c.EncryptedTicketBase64 = v;

        if (TryGet(ini, "user::saves", "local_save_path", out v) && !string.IsNullOrEmpty(v))
        {
            c.UsePortableSaves = true;
            c.LocalSavePath = v;
        }
        if (TryGet(ini, "user::saves", "saves_folder_name", out v) && !string.IsNullOrEmpty(v))
            c.SavesFolderName = v;

        if (TryGetBool(ini, "main::general", "new_app_ticket", out var b)) c.NewAppTicket = b;
        if (TryGetBool(ini, "main::general", "gc_token", out b)) c.GcToken = b;
        if (TryGetInt(ini, "main::general", "steam_hardware_type", out var n)) c.SteamHardwareType = Math.Clamp(n, 0, 3);
        else if (TryGetBool(ini, "main::general", "steam_deck", out b) && b) c.SteamHardwareType = 1;
        if (TryGetBool(ini, "main::general", "enable_account_avatar", out b)) c.EnableAccountAvatar = b;

        if (TryGetBool(ini, "main::stats", "allow_unknown_stats", out b)) c.AllowUnknownStats = b;
        if (TryGetBool(ini, "main::stats", "stat_achievement_progress_functionality", out b)) c.StatAchievementProgress = b;
        if (TryGetBool(ini, "main::stats", "save_only_higher_stat_achievement_progress", out b)) c.SaveOnlyHigherStatProgress = b;
        if (TryGetBool(ini, "main::stats", "record_playtime", out b)) c.RecordPlaytime = b;
        if (TryGetBool(ini, "main::stats", "pause_total_when_unfocused", out b)) c.PausePlaytimeUnfocused = b;

        if (TryGetBool(ini, "main::connectivity", "disable_lan_only", out b)) c.DisableLanOnly = b;
        if (TryGetBool(ini, "main::connectivity", "disable_networking", out b)) c.DisableNetworking = b;
        if (TryGetInt(ini, "main::connectivity", "listen_port", out n) && n > 1024 && n <= 65535) c.ListenPort = n;
        if (TryGetBool(ini, "main::connectivity", "offline", out b)) c.OfflineMode = b;
        if (TryGetBool(ini, "main::connectivity", "share_leaderboards_over_network", out b)) c.ShareLeaderboardsOverNetwork = b;

        if (TryGetBool(ini, "main::misc", "achievements_bypass", out b)) c.AchievementsBypass = b;
        if (TryGetBool(ini, "main::misc", "force_steamhttp_success", out b)) c.ForceSteamHttpSuccess = b;
        if (TryGetBool(ini, "main::misc", "enable_steam_preowned_ids", out b)) c.EnableSteamPreownedIds = b;

        if (TryGetBool(ini, "app::general", "is_beta_branch", out b)) c.IsBetaBranch = b;
        if (TryGet(ini, "app::general", "branch_name", out v) && !string.IsNullOrEmpty(v)) c.BranchName = v;

        if (TryGetBool(ini, "app::dlcs", "unlock_all", out b)) c.UnlockAllDlcs = b;
        if (ini.TryGetValue("app::dlcs", out var dlcSection))
        {
            var parsedDlcs = new List<DlcEntry>();
            foreach (var kv in dlcSection)
            {
                if (kv.Key.Equals("unlock_all", StringComparison.OrdinalIgnoreCase)) continue;
                if (uint.TryParse(kv.Key, out uint dlcId) && dlcId > 0)
                    parsedDlcs.Add(new DlcEntry { Id = kv.Key, Name = kv.Value, Enabled = true });
            }
            if (parsedDlcs.Count > 0)
                c.Dlcs = parsedDlcs;
        }

        if (ini.TryGetValue("app::paths", out var pathsSection) && pathsSection.Count > 0)
        {
            c.AppPathsText = string.Join(Environment.NewLine, pathsSection.Select(kv => $"{kv.Key}={kv.Value}"));
        }

        if (TryGetBool(ini, "app::controller", "steam_input", out b)) c.EnableSteamInput = b;
        if (TryGet(ini, "app::controller", "type", out v) && !string.IsNullOrEmpty(v)) c.ControllerType = v.ToUpperInvariant();
        if (TryGetBool(ini, "app::cloud_save::general", "create_default_dir", out b)) c.CreateDefaultCloudDir = b;

        if (TryGetBool(ini, "overlay::general", "enable_experimental_overlay", out b)) c.EnableExperimentalOverlay = b;
        if (TryGetInt(ini, "overlay::general", "hook_delay_sec", out n) && n >= 0) c.HookDelaySec = n;
        if (TryGetInt(ini, "overlay::general", "renderer_detector_timeout_sec", out n) && n > 0) c.RendererDetectorTimeoutSec = n;
        if (TryGetBool(ini, "overlay::general", "disable_achievement_notification", out b)) c.DisableAchievementNotification = b;
        if (TryGetBool(ini, "overlay::general", "disable_friend_notification", out b)) c.DisableFriendNotification = b;
        if (TryGetBool(ini, "overlay::general", "disable_achievement_progress", out b)) c.DisableAchievementProgress = b;
        if (TryGetBool(ini, "overlay::general", "disable_warning_any", out b)) c.DisableWarningAny = b;
        if (TryGetBool(ini, "overlay::general", "overlay_always_show_fps", out b)) c.AlwaysShowFps = b;
        if (TryGetBool(ini, "overlay::general", "overlay_always_show_frametime", out b)) c.AlwaysShowFrametime = b;
        if (TryGetBool(ini, "overlay::general", "overlay_always_show_playtime", out b)) c.AlwaysShowPlaytime = b;
        if (TryGetBool(ini, "overlay::general", "enable_screenshot", out b)) c.EnableScreenshot = b;

        if (TryGet(ini, "overlay::hotkeys", "key_combo", out v) && !string.IsNullOrEmpty(v)) c.KeyCombo = v;
        if (TryGet(ini, "overlay::hotkeys", "screenshot_combo", out v) && !string.IsNullOrEmpty(v)) c.ScreenshotCombo = v;

        if (TryGet(ini, "overlay::appearance", "Font_Override", out v) && !string.IsNullOrEmpty(v)) c.FontOverrideFileName = v;
        if (TryGetDouble(ini, "overlay::appearance", "Font_Size", out var d) && d > 0) c.FontSize = d;
        if (TryGetDouble(ini, "overlay::appearance", "Notification_Rounding", out d) && d >= 0) c.NotificationRounding = d;
        if (TryGetDouble(ini, "overlay::appearance", "Notification_Animation", out d) && d >= 0) c.NotificationAnimation = d;
        if (TryGetDouble(ini, "overlay::appearance", "Notification_Duration_Achievement", out d) && d > 0) c.NotificationDurationAchievement = d;
        if (TryGetDouble(ini, "overlay::appearance", "Notification_Duration_Progress", out d) && d > 0) c.NotificationDurationProgress = d;
        if (TryGetDouble(ini, "overlay::appearance", "Background_A", out d) && d >= 0 && d <= 1.0) c.BackgroundAlpha = d;
        if (TryGet(ini, "overlay::appearance", "PosAchievement", out v) && !string.IsNullOrEmpty(v)) c.PosAchievement = v;
        if (TryGet(ini, "overlay::appearance", "PosInvitation", out v) && !string.IsNullOrEmpty(v)) c.PosInvitation = v;

        if (TryGetDouble(ini, "overlay::appearance", "Notification_R", out var nr) &&
            TryGetDouble(ini, "overlay::appearance", "Notification_G", out var ng) &&
            TryGetDouble(ini, "overlay::appearance", "Notification_B", out var nb))
        {
            int ri = Math.Clamp((int)Math.Round(nr * 255.0), 0, 255);
            int gi = Math.Clamp((int)Math.Round(ng * 255.0), 0, 255);
            int bi = Math.Clamp((int)Math.Round(nb * 255.0), 0, 255);
            c.NotificationHexColor = $"#{ri:X2}{gi:X2}{bi:X2}";
        }
    }

    private static void ApplyColdIniToProfile(Dictionary<string, Dictionary<string, string>> cold, GbeConfigProfile c)
    {
        if (TryGet(cold, "SteamClient", "ExeCommandLine", out var cmd)) c.ColdCommandLine = cmd;
        if (TryGetBool(cold, "Injection", "ForceInjectSteamClient", out var b)) c.ColdForceInjectSteamClient = b;
        if (TryGetBool(cold, "Injection", "ForceInjectGameOverlayRenderer", out b)) c.ColdForceInjectOverlay = b;
        if (TryGet(cold, "Injection", "DllsToInjectFolder", out var dir) && !string.IsNullOrWhiteSpace(dir))
            c.ColdInjectStubDrmExtra = true;
        if (TryGetInt(cold, "Persistence", "Mode", out var mode))
            c.ColdPersistenceMode = Math.Clamp(mode, 0, 2);
    }

    private static bool TryGet(Dictionary<string, Dictionary<string, string>> ini, string section, string key, out string val)
    {
        val = string.Empty;
        return ini.TryGetValue(section, out var sec) && sec.TryGetValue(key, out val!);
    }

    private static bool TryGetBool(Dictionary<string, Dictionary<string, string>> ini, string section, string key, out bool val)
    {
        val = false;
        if (!TryGet(ini, section, key, out var raw)) return false;
        string s = raw.Trim().ToLowerInvariant();
        if (s is "1" or "true" or "y" or "yes" or "on") { val = true; return true; }
        if (s is "0" or "false" or "n" or "no" or "off") { val = false; return true; }
        return false;
    }

    private static bool TryGetInt(Dictionary<string, Dictionary<string, string>> ini, string section, string key, out int val)
    {
        val = 0;
        return TryGet(ini, section, key, out var raw) && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
    }

    private static bool TryGetDouble(Dictionary<string, Dictionary<string, string>> ini, string section, string key, out double val)
    {
        val = 0;
        return TryGet(ini, section, key, out var raw) && double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out val);
    }
}
