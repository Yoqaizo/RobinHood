using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RobinHood.Models;

namespace RobinHood.Services;

/// <summary>
/// Translates a <see cref="GbeConfigProfile"/> into the plain-text steam_settings files that the
/// ORIGINAL Goldberg emulator reads. Every file name below is taken from the pinned source
/// (dll\settings_parser.cpp and dll\base.cpp, commit 475342f0). Nothing here writes configs.*.ini:
/// the original never reads them.
///
/// Settings the original cannot express (overlay, tickets, ColdClient, avatars, sounds, ...) are
/// simply not emitted. They stay untouched in the game's profile, so switching back to Next-Gen
/// restores them exactly.
/// </summary>
public static class LegacyConfigAdapter
{
    public const int DefaultListenPort = 47584;

    /// <summary>Presence-only flag files: the content is ignored by the emulator.</summary>
    public static readonly string[] FlagFiles = { "offline.txt", "disable_networking.txt", "disable_lan_only.txt" };

    /// <summary>
    /// Every steam_settings file this adapter manages. A null value means "must not exist":
    /// the file is removed if RobinHood created it earlier, otherwise left alone.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> BuildSteamSettings(GbeConfigProfile c, string? appId)
    {
        var files = new SortedDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        string cleanAppId = StorageService.NormalizeSteamAppId(appId ?? string.Empty);
        files["steam_appid.txt"] = string.IsNullOrEmpty(cleanAppId) ? null : cleanAppId;

        // Per-game identity via the force_*.txt overrides. The global files in
        // %AppData%\Goldberg SteamEmu Saves\settings are shared by every Goldberg game, so they are
        // deliberately never written.
        string name = (c.AccountName ?? string.Empty).Trim();
        files["force_account_name.txt"] = name.Length == 0 ? null : Truncate(name, 31);
        files["force_steamid.txt"] = StorageService.IsValidSteamId64(c.AccountSteamId) ? c.AccountSteamId.Trim() : null;
        string lang = (c.Language ?? string.Empty).Trim();
        files["force_language.txt"] = lang.Length == 0 ? null : Truncate(lang, 31);
        files["force_listen_port.txt"] = c.ListenPort > 0 && c.ListenPort <= 65535 && c.ListenPort != DefaultListenPort
            ? c.ListenPort.ToString(CultureInfo.InvariantCulture)
            : null;

        var broadcasts = PatcherService.ParseCustomBroadcastEntries(c.CustomBroadcastIps);
        files["custom_broadcasts.txt"] = broadcasts.Count == 0 ? null : string.Join("\n", broadcasts) + "\n";

        files["offline.txt"] = c.OfflineMode ? string.Empty : null;
        files["disable_networking.txt"] = c.DisableNetworking ? string.Empty : null;
        files["disable_lan_only.txt"] = c.DisableLanOnly ? string.Empty : null;

        // DLC.txt: absent = every DLC unlocked; present = only the listed DLCs are owned.
        if (c.UnlockAllDlcs)
        {
            files["DLC.txt"] = null;
        }
        else
        {
            var lines = new List<string> { "# Written by RobinHood (Legacy Stable). Only these DLCs are owned." };
            foreach (var d in c.Dlcs.Where(d => d.Enabled && uint.TryParse(d.Id?.Trim(), out var id) && id != 0))
                lines.Add($"{d.Id.Trim()}={SanitizeLine(d.Name)}");
            files["DLC.txt"] = string.Join("\n", lines) + "\n";
        }

        var languages = c.SupportedLanguages.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).Distinct().ToList();
        files["supported_languages.txt"] = languages.Count == 0 ? null : string.Join("\n", languages) + "\n";

        var depots = SplitLines(c.DepotsText).Where(l => uint.TryParse(l, out _)).ToList();
        files["depots.txt"] = depots.Count == 0 ? null : string.Join("\n", depots) + "\n";

        var appPaths = SplitLines(c.AppPathsText).Where(l => l.IndexOf('=') > 0).ToList();
        files["app_paths.txt"] = appPaths.Count == 0 ? null : string.Join("\n", appPaths) + "\n";

        return files;
    }

    /// <summary>
    /// Content of local_save.txt, which the original reads from the DLL's own folder (not from
    /// steam_settings). Null when saves should stay in the global Goldberg folder.
    /// </summary>
    public static string? BuildLocalSaveFile(GbeConfigProfile c)
    {
        if (!c.UsePortableSaves) return null;
        // Relative to the DLL folder; "." and ".." segments are dropped so saves never leave the game.
        string folder = string.Join('/', (c.LocalSavePath ?? string.Empty).Trim()
            .Split('/', '\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(seg => seg != "." && seg != ".." && seg.IndexOf(':') < 0));
        if (folder.Length == 0) folder = "GSE_Saves";
        // The emulator reads at most 32 bytes and appends the text to the DLL folder path.
        return Truncate(folder.Replace('\\', '/'), 32);
    }

    /// <summary>Next-Gen-only settings that have no Legacy Stable equivalent (for UI hints).</summary>
    public static IReadOnlyList<string> UnsupportedSettings(GbeConfigProfile c)
    {
        var list = new List<string>();
        if (c.EnableExperimentalOverlay) list.Add("Overlay");
        if (c.IsBetaBranch) list.Add("Beta branch");
        if (c.EnableSteamInput) list.Add("Steam Input");
        if (!string.IsNullOrWhiteSpace(c.EncryptedTicketBase64)) list.Add("Encrypted app ticket");
        if (!string.IsNullOrWhiteSpace(c.AvatarSourcePath)) list.Add("Custom avatar");
        if (c.ExtraDlls.Any(d => d.Enabled)) list.Add("Extra DLLs");
        if (!string.IsNullOrWhiteSpace(c.PurchasedKeysText)) list.Add("Purchased keys");
        if (c.AutoAcceptAnyInvite || !string.IsNullOrWhiteSpace(c.AutoAcceptInviteIds)) list.Add("Auto-accept invites");
        return list;
    }

    private static IEnumerable<string> SplitLines(string? text) =>
        (text ?? string.Empty).Split('\n').Select(l => l.Trim().TrimEnd('\r')).Where(l => l.Length > 0 && !l.StartsWith('#'));

    private static string SanitizeLine(string? s) =>
        (s ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
