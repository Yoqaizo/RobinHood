using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RobinHood.Models;

namespace RobinHood.Services;

public class PatcherService
{
    private readonly InterfaceScannerService _interfaceScanner = new();
    private readonly RollbackJournalService _journal = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>Kept for compatibility; new code goes through EngineDeploymentService.</summary>
    public async Task ApplySmartPatchAsync(
        ManagedGameEntry game,
        InstalledCoreInfo core,
        Action<string> log)
    {
        await Task.Run(() => ApplySmartPatchCore(game, core, log));
    }

    /// <summary>
    /// Deploys the Next-Gen backend synchronously. Throws on any failure; the caller
    /// (EngineDeploymentService) is responsible for rolling back a partial deployment.
    /// </summary>
    /// <param name="mode">The Next-Gen mode being deployed. Callers deploying an explicit selection (Update All
    /// re-applies the APPLIED mode) pass it here; it must never be taken from the game's desired mode.</param>
    public void ApplySmartPatchCore(ManagedGameEntry game, InstalledCoreInfo core, Action<string> log, PatchMode? mode = null)
    {
        PatchMode deployMode = mode ?? game.PatchMode;
        {
            if (string.IsNullOrWhiteSpace(game.GameDirectory) || !Directory.Exists(game.GameDirectory))
                throw new DirectoryNotFoundException("Game directory does not exist.");

            if (core.Backend != EngineBackend.NextGen)
                throw new InvalidOperationException("Refusing to deploy: the engine handed to the Next-Gen patcher is not Next-Gen.");

            if (!core.IsValid)
                throw new InvalidOperationException("Selected GBE Fork core is invalid or missing binaries.");

            // CLEAN ARCHITECTURE SWITCHING:
            // If switching between DLL-replacement mode and ColdClientLoader mode, roll back previous mode cleanly first
            // so ColdClientLoader NEVER runs against an overwritten steam_api(64).dll and vice versa!
            bool hasColdFiles = File.Exists(Path.Combine(game.GameDirectory, "ColdClientLoader.ini"));
            bool hasDllBackups = game.DetectedDlls.Any(d => (File.Exists(d.FullPath + RollbackJournalService.BackupSuffix) || File.Exists(d.FullPath + RollbackJournalService.LegacyBackupSuffix)));

            if (deployMode == PatchMode.ColdClientLoader && hasDllBackups)
            {
                log("[SWITCH] Switching from DLL mode -> ColdClientLoader: cleanly restoring original steam_api DLLs first...");
                var switchSummary = _journal.RollbackAllChangesSync(game.GameDirectory, log);
                if (switchSummary.FailedEntries.Count > 0)
                    throw new IOException($"Could not restore {switchSummary.FailedEntries.Count} file(s) before switching modes (are they in use?). Nothing new was deployed.");
            }
            else if (deployMode != PatchMode.ColdClientLoader && hasColdFiles)
            {
                log("[SWITCH] Switching from ColdClientLoader -> DLL mode: cleaning up ColdClient files first...");
                var switchSummary = _journal.RollbackAllChangesSync(game.GameDirectory, log);
                if (switchSummary.FailedEntries.Count > 0)
                    throw new IOException($"Could not restore {switchSummary.FailedEntries.Count} file(s) before switching modes (are they in use?). Nothing new was deployed.");
            }

            var manifest = _journal.LoadOrCreateManifest(game.GameDirectory);

            if (deployMode == PatchMode.ColdClientLoader)
                ApplyColdClientMode(game, core, manifest, log);
            else
                ApplyDllReplacementMode(game, core, manifest, log, deployMode);

            _journal.SaveManifest(game.GameDirectory, manifest);
            game.IsPatched = true;
            game.CoreVersionUsed = core.VersionTag;
            game.LastModified = DateTime.Now;
        }
    }

    private void WriteIniMerged(string gameDir, RollbackManifest manifest, string path, string generated, Action<string> log)
    {
        string? existing = null;
        try { if (File.Exists(path)) existing = File.ReadAllText(path); } catch { }
        string merged = IniMerge.Merge(existing, generated);
        if (existing != null && string.Equals(existing, merged, StringComparison.Ordinal))
            return; // nothing changed: avoid a needless write and journal entry
        _journal.WriteAllTextTracked(gameDir, manifest, path, merged, Utf8NoBom, log);
    }

    private void ApplyDllReplacementMode(ManagedGameEntry game, InstalledCoreInfo core, RollbackManifest manifest, Action<string> log, PatchMode mode)
    {
        if (game.DetectedDlls.Count == 0)
            throw new InvalidOperationException("No steam_api.dll or steam_api64.dll found in this game folder. Switch to ColdClientLoader Zero-Touch mode instead.");

        bool useExperimental = mode == PatchMode.ExperimentalOverlay;
        var uniqueSettingsDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dll in game.DetectedDlls)
        {
            log($"[TARGET] {dll.FileName} ({dll.Architecture}) in {dll.Directory}");

            string? sourceDll = dll.Is64Bit
                ? (useExperimental ? core.ExperimentalDll64 : core.RegularDll64)
                : (useExperimental ? core.ExperimentalDll32 : core.RegularDll32);

            if (string.IsNullOrEmpty(sourceDll) || !File.Exists(sourceDll))
                throw new FileNotFoundException($"GBE core binary for {dll.Architecture} ({EngineCatalog.ModeLabel(mode)}) not found in {core.VersionTag}.");

            string backupFile = _journal.CopyFileTracked(game.GameDirectory, manifest, sourceDll, dll.FullPath, log);
            dll.HasBackup = File.Exists(dll.FullPath + RollbackJournalService.BackupSuffix);
            dll.IsPatched = true;
            log($"  -> Deployed GBE Fork ({(useExperimental ? "Experimental + Overlay" : "Regular Stable")}) {dll.Architecture} binary.");

            // Optional Legacy Steam.dll (steam_old_lib) for old 32-bit games
            if (game.Config.DeployLegacySteamOldLib && !dll.Is64Bit &&
                !string.IsNullOrEmpty(core.SteamOldLibDll) && File.Exists(core.SteamOldLibDll))
            {
                _journal.CopyFileTracked(game.GameDirectory, manifest, core.SteamOldLibDll, Path.Combine(dll.Directory, "Steam.dll"), log);
                log("  -> Deployed Legacy Steam.dll (steam_old_lib).");
            }

            string settingsDir = Path.Combine(dll.Directory, "steam_settings");
            _journal.EnsureDirectoryTracked(game.GameDirectory, manifest, settingsDir);
            uniqueSettingsDirs.Add(settingsDir);

            string interfacesPath = Path.Combine(settingsDir, "steam_interfaces.txt");
            bool backupIsAlreadyGbe = GameScannerService.LooksLikeGbeBinary(backupFile);

            if (backupIsAlreadyGbe && File.Exists(interfacesPath))
            {
                log("  -> [WARN] Original DLL is already a GBE binary; preserving existing steam_interfaces.txt untouched.");
            }
            else if (backupIsAlreadyGbe)
            {
                log("  -> [WARN] DLL appears already patched by GBE (not genuine Steam API). Skipping interface scan.");
            }
            else
            {
                var foundInterfaces = _interfaceScanner.ScanSteamApiBinary(backupFile);
                if (foundInterfaces.Count > 0)
                {
                    _journal.WriteAllLinesTracked(game.GameDirectory, manifest, interfacesPath, foundInterfaces, Utf8NoBom, log);
                    log($"  -> Native Interface Scanner extracted {foundInterfaces.Count} Steamworks interfaces -> steam_interfaces.txt");
                }
            }
        }

        foreach (var settingsDir in uniqueSettingsDirs)
            WriteSteamSettingsSuiteInternal(game.GameDirectory, settingsDir, game, core, manifest, isColdClient: false, log);

        log("[SUCCESS] Smart Auto-Patch completed cleanly (all changes journaled for 1-click Undo)!");
    }

    private void ApplyColdClientMode(ManagedGameEntry game, InstalledCoreInfo core, RollbackManifest manifest, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(game.ExecutablePath) || !File.Exists(game.ExecutablePath))
            throw new FileNotFoundException("Game executable (.exe) must be selected for ColdClientLoader mode.");

        if (string.IsNullOrEmpty(core.SteamClient32) || !File.Exists(core.SteamClient32) ||
            string.IsNullOrEmpty(core.SteamClient64) || !File.Exists(core.SteamClient64))
        {
            throw new FileNotFoundException("ColdClientLoader strictly requires BOTH steamclient.dll and steamclient64.dll in the installed GBE core.");
        }

        bool isExe64 = GameScannerService.DetectIs64BitPe(game.ExecutablePath) ?? true;
        string deployDir = game.GameDirectory;
        log($"[COLDCLIENT] Target EXE: {Path.GetFileName(game.ExecutablePath)} ({(isExe64 ? "x64" : "x86")})");

        _journal.CopyFileTracked(deployDir, manifest, core.SteamClient32, Path.Combine(deployDir, "steamclient.dll"), log);
        _journal.CopyFileTracked(deployDir, manifest, core.SteamClient64, Path.Combine(deployDir, "steamclient64.dll"), log);

        if (!string.IsNullOrEmpty(core.OverlayRenderer32) && File.Exists(core.OverlayRenderer32))
            _journal.CopyFileTracked(deployDir, manifest, core.OverlayRenderer32, Path.Combine(deployDir, "GameOverlayRenderer.dll"), log);
        if (!string.IsNullOrEmpty(core.OverlayRenderer64) && File.Exists(core.OverlayRenderer64))
            _journal.CopyFileTracked(deployDir, manifest, core.OverlayRenderer64, Path.Combine(deployDir, "GameOverlayRenderer64.dll"), log);

        string? loaderSrc = isExe64 ? core.ColdLoader64 : core.ColdLoader32;
        if (string.IsNullOrEmpty(loaderSrc) || !File.Exists(loaderSrc))
            throw new FileNotFoundException("ColdClientLoader executable not found in the installed GBE core.");

        string loaderFileName = game.Config.ColdPersistenceMode == 2 ? "steam.exe" : Path.GetFileName(loaderSrc);
        _journal.CopyFileTracked(deployDir, manifest, loaderSrc, Path.Combine(deployDir, loaderFileName), log);
        log($"  -> Deployed {loaderFileName} + steamclient(64).dll + GameOverlayRenderer(64).dll");

        // Build extra_dlls folder if Stub DRM OR Legacy Steam.dll OR custom ExtraDlls are enabled
        var loadOrderNames = new List<string>();
        string extraDir = Path.Combine(deployDir, "extra_dlls");

        if (game.Config.ColdInjectStubDrmExtra)
        {
            string? extraDll = isExe64 ? core.ExtraDrmDll64 : core.ExtraDrmDll32;
            if (!string.IsNullOrEmpty(extraDll) && File.Exists(extraDll))
            {
                _journal.EnsureDirectoryTracked(deployDir, manifest, extraDir);
                string extraName = Path.GetFileName(extraDll);
                _journal.CopyFileTracked(deployDir, manifest, extraDll, Path.Combine(extraDir, extraName), log);
                loadOrderNames.Add(extraName);
                log($"  -> Added Stub DRM patcher to extra_dlls\\{extraName}");
            }
        }

        if (game.Config.DeployLegacySteamOldLib && !isExe64 &&
            !string.IsNullOrEmpty(core.SteamOldLibDll) && File.Exists(core.SteamOldLibDll))
        {
            _journal.EnsureDirectoryTracked(deployDir, manifest, extraDir);
            _journal.CopyFileTracked(deployDir, manifest, core.SteamOldLibDll, Path.Combine(extraDir, "Steam.dll"), log);
            loadOrderNames.Add("Steam.dll");
            log("  -> Added Legacy Steam.dll to extra_dlls");
        }

        foreach (var extra in game.Config.ExtraDlls.Where(x => x.Enabled && File.Exists(x.SourcePath)))
        {
            _journal.EnsureDirectoryTracked(deployDir, manifest, extraDir);
            string fn = Path.GetFileName(extra.SourcePath);
            _journal.CopyFileTracked(deployDir, manifest, extra.SourcePath, Path.Combine(extraDir, fn), log);
            if (!loadOrderNames.Contains(fn, StringComparer.OrdinalIgnoreCase))
                loadOrderNames.Add(fn);
            log($"  -> Added custom DLL to extra_dlls\\{fn}");
        }

        bool useExtraFolder = loadOrderNames.Count > 0;
        if (useExtraFolder)
        {
            _journal.WriteAllLinesTracked(deployDir, manifest, Path.Combine(extraDir, "load_order.txt"), loadOrderNames, Utf8NoBom, log);
            log($"  -> Wrote extra_dlls\\load_order.txt ({loadOrderNames.Count} entries)");
        }

        string relativeExe = Path.GetRelativePath(deployDir, game.ExecutablePath);
        string coldIni = BuildColdClientIni(relativeExe, game, useExtraFolder);
        _journal.WriteAllTextTracked(deployDir, manifest, Path.Combine(deployDir, "ColdClientLoader.ini"), coldIni, Utf8NoBom, log);
        log("  -> Generated ColdClientLoader.ini");

        string settingsDir = Path.Combine(deployDir, "steam_settings");
        WriteSteamSettingsSuiteInternal(deployDir, settingsDir, game, core, manifest, isColdClient: true, log);

        log(game.Config.ColdPersistenceMode == 2
            ? "[SUCCESS] ColdClient Mode 2 ready (journaled)! Run steam.exe, then launch your game EXE manually."
            : $"[SUCCESS] ColdClient Zero-Touch setup complete (journaled)! Launch via {loaderFileName}.");
    }

    public void WriteSteamSettingsSuite(string settingsDir, ManagedGameEntry game, InstalledCoreInfo? core, Action<string> log)
    {
        var manifest = _journal.LoadOrCreateManifest(game.GameDirectory);
        bool isCold = game.PatchMode == PatchMode.ColdClientLoader;
        WriteSteamSettingsSuiteInternal(game.GameDirectory, settingsDir, game, core, manifest, isCold, log);

        // Keep ColdClientLoader.ini synced when applying config changes (including AppId & extra args)
        if (isCold && !string.IsNullOrWhiteSpace(game.ExecutablePath) && File.Exists(Path.Combine(game.GameDirectory, "ColdClientLoader.ini")))
        {
            string relativeExe = Path.GetRelativePath(game.GameDirectory, game.ExecutablePath);
            bool useExtra = game.Config.ColdInjectStubDrmExtra || game.Config.DeployLegacySteamOldLib || game.Config.ExtraDlls.Any(x => x.Enabled);
            string coldIni = BuildColdClientIni(relativeExe, game, useExtra);
            _journal.WriteAllTextTracked(game.GameDirectory, manifest, Path.Combine(game.GameDirectory, "ColdClientLoader.ini"), coldIni, Utf8NoBom, log);
            log("  -> Synced ColdClientLoader.ini with updated AppID & settings.");
        }

        _journal.SaveManifest(game.GameDirectory, manifest);
    }

    private void WriteSteamSettingsSuiteInternal(
        string gameDir,
        string settingsDir,
        ManagedGameEntry game,
        InstalledCoreInfo? core,
        RollbackManifest manifest,
        bool isColdClient,
        Action<string> log)
    {
        _journal.EnsureDirectoryTracked(gameDir, manifest, settingsDir);
        var cfg = game.Config;

        // 1. Validate & normalize Steam AppID (extracts digits from URLs, rejects invalid 0 / uint.MaxValue)
        string cleanAppId = StorageService.NormalizeSteamAppId(game.AppId);
        if (!string.IsNullOrEmpty(cleanAppId))
        {
            game.AppId = cleanAppId;
            _journal.WriteAllTextTracked(gameDir, manifest, Path.Combine(settingsDir, "steam_appid.txt"), cleanAppId, Utf8NoBom, log);
            log($"  -> Wrote steam_appid.txt ({cleanAppId})");

            // Sync any pre-existing stale steam_appid.txt beside DLL or game root so the game never reads a conflicting AppID!
            string? parentDir = Path.GetDirectoryName(settingsDir);
            var staleCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.Combine(gameDir, "steam_appid.txt")
            };
            if (!string.IsNullOrEmpty(parentDir))
                staleCandidates.Add(Path.Combine(parentDir, "steam_appid.txt"));

            foreach (var stalePath in staleCandidates)
            {
                if (File.Exists(stalePath))
                {
                    string existingVal = File.ReadAllText(stalePath).Trim();
                    if (!string.Equals(existingVal, cleanAppId, StringComparison.Ordinal))
                    {
                        _journal.WriteAllTextTracked(gameDir, manifest, stalePath, cleanAppId, Utf8NoBom, log);
                        log($"  -> Synced pre-existing {Path.GetRelativePath(gameDir, stalePath)} from '{existingVal}' -> '{cleanAppId}' (backed up).");
                    }
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(game.AppId))
        {
            log($"  -> [WARN] Ignored invalid Steam AppID '{game.AppId}'. Enter a valid numeric Steam AppID.");
        }

        // 2. Ensure unique valid SteamID64 (prevents identical SteamID64 collision across PCs in Shift+Tab / LAN!)
        if (!StorageService.IsValidSteamId64(cfg.AccountSteamId) ||
            string.Equals(cfg.AccountSteamId.Trim(), StorageService.LegacyExampleSteamId, StringComparison.Ordinal))
        {
            cfg.AccountSteamId = StorageService.GenerateRandomSteamId64();
            log($"  -> [FIX] Auto-generated unique SteamID64 ({cfg.AccountSteamId}) to prevent multiplayer ID collision.");
        }

        // 3. Parse & validate Custom Broadcast IPs + auto-unblock Radmin/Hamachi VPN IPs (26.x / 25.x) in Experimental build
        var cleanedBroadcasts = ParseCustomBroadcastEntries(cfg.CustomBroadcastIps);
        if (cleanedBroadcasts.Count > 0)
        {
            if (HasNonStandardLanTarget(cleanedBroadcasts) && !cfg.DisableLanOnly)
            {
                cfg.DisableLanOnly = true;
                log("  -> [LAN FIX] Non-RFC1918 VPN/Custom IP detected (e.g. Radmin 26.x.x.x) — automatically set disable_lan_only=1 so Experimental build won't block it.");
            }
            if (cfg.OfflineMode)
                log("  -> [WARN] Offline Mode (offline=1) is ON while Custom Broadcast IPs are set — friends may not appear until Offline Mode is disabled.");
            if (cfg.DisableNetworking)
                log("  -> [WARN] Disable All Steam Networking is ON — turn it OFF to play over LAN / Radmin VPN.");
        }

        // Deploy Custom Font if selected before writing configs.overlay.ini
        if (!string.IsNullOrWhiteSpace(cfg.FontOverrideSourcePath) && File.Exists(cfg.FontOverrideSourcePath))
        {
            string fontsDir = Path.Combine(settingsDir, "fonts");
            _journal.EnsureDirectoryTracked(gameDir, manifest, fontsDir);
            string fontName = Path.GetFileName(cfg.FontOverrideSourcePath);
            string destFont = Path.Combine(fontsDir, fontName);
            if (!Path.GetFullPath(cfg.FontOverrideSourcePath).Equals(Path.GetFullPath(destFont), StringComparison.OrdinalIgnoreCase))
                _journal.CopyFileTracked(gameDir, manifest, cfg.FontOverrideSourcePath, destFont, log);
            cfg.FontOverrideFileName = fontName;
        }

        // Deploy Custom Avatar if selected
        if (cfg.EnableAccountAvatar && !string.IsNullOrWhiteSpace(cfg.AvatarSourcePath) && File.Exists(cfg.AvatarSourcePath))
        {
            string ext = Path.GetExtension(cfg.AvatarSourcePath).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg")
            {
                string destAvatar = Path.Combine(settingsDir, "account_avatar" + ext);
                if (!Path.GetFullPath(cfg.AvatarSourcePath).Equals(Path.GetFullPath(destAvatar), StringComparison.OrdinalIgnoreCase))
                {
                    _journal.CopyFileTracked(gameDir, manifest, cfg.AvatarSourcePath, destAvatar, log);
                    log($"  -> Deployed account_avatar{ext}");
                }
            }
        }

        // Merge rather than regenerate: keys RobinHood does not manage (newer gbe_fork options, user
        // edits, comments, extra sections) are preserved verbatim.
        WriteIniMerged(gameDir, manifest, Path.Combine(settingsDir, "configs.user.ini"), BuildConfigsUserIni(cfg), log);
        WriteIniMerged(gameDir, manifest, Path.Combine(settingsDir, "configs.main.ini"), BuildConfigsMainIni(cfg), log);
        WriteIniMerged(gameDir, manifest, Path.Combine(settingsDir, "configs.app.ini"), BuildConfigsAppIni(cfg), log);
        WriteIniMerged(gameDir, manifest, Path.Combine(settingsDir, "configs.overlay.ini"), BuildConfigsOverlayIni(cfg), log);

        // branches.json
        string branchesPath = Path.Combine(settingsDir, "branches.json");
        if (!File.Exists(branchesPath))
        {
            var branches = new[]
            {
                new
                {
                    name = string.IsNullOrWhiteSpace(cfg.BranchName) ? "public" : cfg.BranchName.Trim(),
                    description = "",
                    @protected = false,
                    build_id = 1000000,
                    time_updated = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                }
            };
            _journal.WriteAllTextTracked(gameDir, manifest, branchesPath, JsonSerializer.Serialize(branches, new JsonSerializerOptions { WriteIndented = true }), Utf8NoBom, log);
        }

        // supported_languages.txt
        if (cfg.SupportedLanguages.Count > 0)
        {
            var langs = cfg.SupportedLanguages.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (!langs.Contains(cfg.Language, StringComparer.OrdinalIgnoreCase))
                langs.Insert(0, cfg.Language);
            _journal.WriteAllLinesTracked(gameDir, manifest, Path.Combine(settingsDir, "supported_languages.txt"), langs, Utf8NoBom, log);
        }

        // custom_broadcasts.txt (strictly stripped, comment-free, LF-terminated so GBE's getaddrinfo never fails!)
        string broadcastsPath = Path.Combine(settingsDir, "custom_broadcasts.txt");
        if (cleanedBroadcasts.Count > 0)
        {
            string formatted = string.Join("\n", cleanedBroadcasts) + "\n";
            _journal.WriteAllTextTracked(gameDir, manifest, broadcastsPath, formatted, Utf8NoBom, log);
            log($"  -> Wrote custom_broadcasts.txt ({cleanedBroadcasts.Count} clean target(s): {string.Join(", ", cleanedBroadcasts)})");
        }
        else if (File.Exists(broadcastsPath))
        {
            _journal.DeleteFileTracked(gameDir, manifest, broadcastsPath, log);
        }

        // auto_accept_invite.txt
        string autoAcceptPath = Path.Combine(settingsDir, "auto_accept_invite.txt");
        if (cfg.AutoAcceptAnyInvite)
            _journal.WriteAllTextTracked(gameDir, manifest, autoAcceptPath, string.Empty, Utf8NoBom, log);
        else if (!string.IsNullOrWhiteSpace(cfg.AutoAcceptInviteIds))
            _journal.WriteAllTextTracked(gameDir, manifest, autoAcceptPath, cfg.AutoAcceptInviteIds.Trim() + Environment.NewLine, Utf8NoBom, log);
        else if (File.Exists(autoAcceptPath))
            _journal.DeleteFileTracked(gameDir, manifest, autoAcceptPath, log);

        // purchased_keys.txt
        string keysPath = Path.Combine(settingsDir, "purchased_keys.txt");
        if (!string.IsNullOrWhiteSpace(cfg.PurchasedKeysText))
            _journal.WriteAllTextTracked(gameDir, manifest, keysPath, cfg.PurchasedKeysText.Trim() + Environment.NewLine, Utf8NoBom, log);
        else if (File.Exists(keysPath))
            _journal.DeleteFileTracked(gameDir, manifest, keysPath, log);

        // depots.txt
        string depotsPath = Path.Combine(settingsDir, "depots.txt");
        if (!string.IsNullOrWhiteSpace(cfg.DepotsText))
            _journal.WriteAllTextTracked(gameDir, manifest, depotsPath, cfg.DepotsText.Trim() + Environment.NewLine, Utf8NoBom, log);
        else if (File.Exists(depotsPath))
            _journal.DeleteFileTracked(gameDir, manifest, depotsPath, log);

        // Custom Extra DLLs -> steam_settings\load_dlls\ (when NOT ColdClient mode)
        if (!isColdClient && cfg.ExtraDlls.Any(x => x.Enabled && File.Exists(x.SourcePath)))
        {
            string loadDllsDir = Path.Combine(settingsDir, "load_dlls");
            _journal.EnsureDirectoryTracked(gameDir, manifest, loadDllsDir);
            foreach (var extra in cfg.ExtraDlls.Where(x => x.Enabled && File.Exists(x.SourcePath)))
            {
                string dest = Path.Combine(loadDllsDir, Path.GetFileName(extra.SourcePath));
                if (!Path.GetFullPath(extra.SourcePath).Equals(Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                    _journal.CopyFileTracked(gameDir, manifest, extra.SourcePath, dest, log);
            }
            log($"  -> Deployed custom DLLs to steam_settings\\load_dlls\\");
        }

        // Overlay notification sounds (default core sounds + custom overrides)
        if (cfg.EnableExperimentalOverlay)
        {
            string targetSounds = Path.Combine(settingsDir, "sounds");
            if (core != null && !string.IsNullOrEmpty(core.ExampleSoundsDir) && Directory.Exists(core.ExampleSoundsDir) && !Directory.Exists(targetSounds))
            {
                _journal.EnsureDirectoryTracked(gameDir, manifest, targetSounds);
                foreach (var wav in Directory.GetFiles(core.ExampleSoundsDir, "*.wav"))
                    _journal.CopyFileTracked(gameDir, manifest, wav, Path.Combine(targetSounds, Path.GetFileName(wav)), log);
            }

            if (!string.IsNullOrWhiteSpace(cfg.AchievementSoundPath) && File.Exists(cfg.AchievementSoundPath))
            {
                _journal.EnsureDirectoryTracked(gameDir, manifest, targetSounds);
                string dest = Path.Combine(targetSounds, "overlay_achievement_notification.wav");
                if (!Path.GetFullPath(cfg.AchievementSoundPath).Equals(Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                    _journal.CopyFileTracked(gameDir, manifest, cfg.AchievementSoundPath, dest, log);
            }

            if (!string.IsNullOrWhiteSpace(cfg.FriendSoundPath) && File.Exists(cfg.FriendSoundPath))
            {
                _journal.EnsureDirectoryTracked(gameDir, manifest, targetSounds);
                string dest = Path.Combine(targetSounds, "overlay_friend_notification.wav");
                if (!Path.GetFullPath(cfg.FriendSoundPath).Equals(Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                    _journal.CopyFileTracked(gameDir, manifest, cfg.FriendSoundPath, dest, log);
            }
        }

        log("  -> Generated GBE Fork v2 INI suite + assets cleanly.");
    }

    public void CreateWorkshopModScaffold(ManagedGameEntry game, string modId, string modTitle, Action<string> log)
    {
        string settingsDir = GameScannerService.FindExistingSettingsDir(game.GameDirectory, game.DetectedDlls)
                             ?? Path.Combine(game.GameDirectory, "steam_settings");

        var manifest = _journal.LoadOrCreateManifest(game.GameDirectory);
        string modDir = Path.Combine(settingsDir, "mods", modId.Trim());
        string imgDir = Path.Combine(settingsDir, "mod_images", modId.Trim());
        _journal.EnsureDirectoryTracked(game.GameDirectory, manifest, modDir);
        _journal.EnsureDirectoryTracked(game.GameDirectory, manifest, imgDir);

        string modsJsonPath = Path.Combine(settingsDir, "mods.json");
        var modsDict = new Dictionary<string, object>();
        if (File.Exists(modsJsonPath))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(modsJsonPath));
                if (existing != null) modsDict = existing;
            }
            catch { }
        }

        modsDict[modId.Trim()] = new
        {
            title = string.IsNullOrWhiteSpace(modTitle) ? $"Workshop Mod {modId.Trim()}" : modTitle.Trim(),
            description = "Added via Robin Hood",
            steam_id_owner = game.Config.AccountSteamId,
            time_created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            time_updated = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            time_added = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            path = "",
            primary_filename = "",
            preview_filename = ""
        };

        _journal.WriteAllTextTracked(game.GameDirectory, manifest, modsJsonPath,
            JsonSerializer.Serialize(modsDict, new JsonSerializerOptions { WriteIndented = true }), Utf8NoBom, log);
        _journal.SaveManifest(game.GameDirectory, manifest);
        log($"[MODS] Created Workshop Mod scaffold: steam_settings\\mods\\{modId.Trim()}\\ + mods.json entry.");
    }

    public async Task<RollbackSummary> RollbackAllChangesAsync(ManagedGameEntry game, Action<string> log)
    {
        var summary = await _journal.RollbackAllChangesAsync(game.GameDirectory, log);

        foreach (var dll in game.DetectedDlls)
        {
            dll.IsPatched = false;
            dll.HasBackup = false;
        }

        game.IsPatched = false;
        game.LastModified = DateTime.Now;
        return summary;
    }

    public static string BuildCombinedPreview(GbeConfigProfile cfg, ManagedGameEntry? game)
    {
        var sb = new StringBuilder();
        sb.AppendLine("==================== configs.user.ini ====================");
        sb.AppendLine(BuildConfigsUserIni(cfg));
        sb.AppendLine("==================== configs.main.ini ====================");
        sb.AppendLine(BuildConfigsMainIni(cfg));
        sb.AppendLine("==================== configs.app.ini =====================");
        sb.AppendLine(BuildConfigsAppIni(cfg));
        sb.AppendLine("================== configs.overlay.ini ===================");
        sb.AppendLine(BuildConfigsOverlayIni(cfg));
        if (game != null && game.PatchMode == PatchMode.ColdClientLoader)
        {
            string rel = !string.IsNullOrEmpty(game.ExecutablePath)
                ? Path.GetRelativePath(game.GameDirectory, game.ExecutablePath)
                : "game.exe";
            bool hasExtra = cfg.ColdInjectStubDrmExtra || cfg.DeployLegacySteamOldLib || cfg.ExtraDlls.Any(x => x.Enabled);
            sb.AppendLine("================== ColdClientLoader.ini ==================");
            sb.AppendLine(BuildColdClientIni(rel, game, hasExtra));
        }
        return sb.ToString();
    }

    public static string BuildConfigsUserIni(GbeConfigProfile c)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Generated by Robin Hood v{App.AppVersion} (Detanup01/gbe_fork)");
        sb.AppendLine("[user::general]");
        sb.AppendLine($"account_name={c.AccountName}");
        if (!string.IsNullOrWhiteSpace(c.AccountSteamId))
            sb.AppendLine($"account_steamid={c.AccountSteamId.Trim()}");
        sb.AppendLine($"language={c.Language}");
        sb.AppendLine($"ip_country={c.IpCountry}");
        if (!string.IsNullOrWhiteSpace(c.EncryptedTicketBase64))
            sb.AppendLine($"ticket={c.EncryptedTicketBase64.Trim()}");
        sb.AppendLine();
        sb.AppendLine("[user::saves]");
        if (c.UsePortableSaves && !string.IsNullOrWhiteSpace(c.LocalSavePath))
            sb.AppendLine($"local_save_path={c.LocalSavePath.Trim()}");
        else if (!string.IsNullOrWhiteSpace(c.SavesFolderName))
            sb.AppendLine($"saves_folder_name={c.SavesFolderName.Trim()}");
        return sb.ToString();
    }

    public static string BuildConfigsMainIni(GbeConfigProfile c)
    {
        static int B(bool v) => v ? 1 : 0;
        var sb = new StringBuilder();
        sb.AppendLine($"# Generated by Robin Hood v{App.AppVersion} (Detanup01/gbe_fork)");
        sb.AppendLine("[main::general]");
        sb.AppendLine($"new_app_ticket={B(c.NewAppTicket)}");
        sb.AppendLine($"gc_token={B(c.GcToken)}");
        sb.AppendLine($"steam_hardware_type={c.SteamHardwareType}");
        sb.AppendLine($"enable_account_avatar={B(c.EnableAccountAvatar)}");
        sb.AppendLine();
        sb.AppendLine("[main::stats]");
        sb.AppendLine($"allow_unknown_stats={B(c.AllowUnknownStats)}");
        sb.AppendLine($"stat_achievement_progress_functionality={B(c.StatAchievementProgress)}");
        sb.AppendLine($"save_only_higher_stat_achievement_progress={B(c.SaveOnlyHigherStatProgress)}");
        sb.AppendLine($"record_playtime={B(c.RecordPlaytime)}");
        sb.AppendLine($"pause_total_when_unfocused={B(c.PausePlaytimeUnfocused)}");
        sb.AppendLine($"pause_session_when_unfocused={B(c.PausePlaytimeUnfocused)}");
        sb.AppendLine();
        sb.AppendLine("[main::connectivity]");
        sb.AppendLine($"disable_lan_only={B(c.DisableLanOnly)}");
        sb.AppendLine($"disable_networking={B(c.DisableNetworking)}");
        sb.AppendLine($"listen_port={c.ListenPort}");
        sb.AppendLine($"offline={B(c.OfflineMode)}");
        sb.AppendLine($"share_leaderboards_over_network={B(c.ShareLeaderboardsOverNetwork)}");
        sb.AppendLine();
        sb.AppendLine("[main::misc]");
        sb.AppendLine($"achievements_bypass={B(c.AchievementsBypass)}");
        sb.AppendLine($"force_steamhttp_success={B(c.ForceSteamHttpSuccess)}");
        sb.AppendLine($"enable_steam_preowned_ids={B(c.EnableSteamPreownedIds)}");
        return sb.ToString();
    }

    public static string BuildConfigsAppIni(GbeConfigProfile c)
    {
        static int B(bool v) => v ? 1 : 0;
        var sb = new StringBuilder();
        sb.AppendLine($"# Generated by Robin Hood v{App.AppVersion} (Detanup01/gbe_fork)");
        sb.AppendLine("[app::general]");
        sb.AppendLine($"is_beta_branch={B(c.IsBetaBranch)}");
        sb.AppendLine($"branch_name={(string.IsNullOrWhiteSpace(c.BranchName) ? "public" : c.BranchName.Trim())}");
        sb.AppendLine();
        sb.AppendLine("[app::dlcs]");
        sb.AppendLine($"unlock_all={B(c.UnlockAllDlcs)}");
        foreach (var dlc in c.Dlcs.Where(d => d.Enabled && !string.IsNullOrWhiteSpace(d.Id)))
            sb.AppendLine($"{dlc.Id.Trim()}={dlc.Name.Trim()}");
        sb.AppendLine();
        sb.AppendLine("[app::controller]");
        sb.AppendLine($"steam_input={B(c.EnableSteamInput)}");
        sb.AppendLine($"type={c.ControllerType}");
        sb.AppendLine();
        sb.AppendLine("[app::cloud_save::general]");
        sb.AppendLine($"create_default_dir={B(c.CreateDefaultCloudDir)}");
        if (!string.IsNullOrWhiteSpace(c.AppPathsText))
        {
            sb.AppendLine();
            sb.AppendLine("[app::paths]");
            foreach (var raw in c.AppPathsText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = raw.Trim();
                if (!string.IsNullOrEmpty(trimmed) && trimmed.Contains('='))
                    sb.AppendLine(trimmed);
            }
        }
        return sb.ToString();
    }

    public static string BuildConfigsOverlayIni(GbeConfigProfile c)
    {
        static int B(bool v) => v ? 1 : 0;
        static string F(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

        (double r, double g, double b) = ParseHexToFloatRgb(c.NotificationHexColor);

        var sb = new StringBuilder();
        sb.AppendLine($"# Generated by Robin Hood v{App.AppVersion} (Detanup01/gbe_fork)");
        sb.AppendLine("[overlay::general]");
        sb.AppendLine($"enable_experimental_overlay={B(c.EnableExperimentalOverlay)}");
        sb.AppendLine($"hook_delay_sec={c.HookDelaySec}");
        sb.AppendLine($"renderer_detector_timeout_sec={c.RendererDetectorTimeoutSec}");
        sb.AppendLine($"disable_achievement_notification={B(c.DisableAchievementNotification)}");
        sb.AppendLine($"disable_friend_notification={B(c.DisableFriendNotification)}");
        sb.AppendLine($"disable_achievement_progress={B(c.DisableAchievementProgress)}");
        sb.AppendLine($"disable_warning_any={B(c.DisableWarningAny)}");
        sb.AppendLine($"overlay_always_show_fps={B(c.AlwaysShowFps)}");
        sb.AppendLine($"overlay_always_show_frametime={B(c.AlwaysShowFrametime)}");
        sb.AppendLine($"overlay_always_show_playtime={B(c.AlwaysShowPlaytime)}");
        sb.AppendLine($"enable_screenshot={B(c.EnableScreenshot)}");
        sb.AppendLine();
        sb.AppendLine("[overlay::hotkeys]");
        sb.AppendLine($"key_combo={c.KeyCombo}");
        sb.AppendLine($"screenshot_combo={c.ScreenshotCombo}");
        sb.AppendLine();
        sb.AppendLine("[overlay::appearance]");
        if (!string.IsNullOrWhiteSpace(c.FontOverrideFileName))
            sb.AppendLine($"Font_Override={c.FontOverrideFileName.Trim()}");
        sb.AppendLine($"Font_Size={F(c.FontSize)}");
        sb.AppendLine($"Notification_R={F(r)}");
        sb.AppendLine($"Notification_G={F(g)}");
        sb.AppendLine($"Notification_B={F(b)}");
        sb.AppendLine("Notification_A=1.00");
        sb.AppendLine($"Notification_Rounding={F(c.NotificationRounding)}");
        sb.AppendLine($"Notification_Animation={F(c.NotificationAnimation)}");
        sb.AppendLine($"Notification_Duration_Achievement={F(c.NotificationDurationAchievement)}");
        sb.AppendLine($"Notification_Duration_Progress={F(c.NotificationDurationProgress)}");
        sb.AppendLine($"Background_A={F(c.BackgroundAlpha)}");
        sb.AppendLine($"PosAchievement={c.PosAchievement}");
        sb.AppendLine($"PosInvitation={c.PosInvitation}");
        sb.AppendLine($"Show_Playtime_In_User_Info={B(c.RecordPlaytime)}");
        return sb.ToString();
    }

    public static string BuildColdClientIni(string relativeExe, ManagedGameEntry game, bool useExtraFolder)
    {
        var c = game.Config;
        var sb = new StringBuilder();
        sb.AppendLine($"# Generated by Robin Hood v{App.AppVersion}");
        sb.AppendLine("[SteamClient]");
        sb.AppendLine($"Exe={relativeExe}");
        sb.AppendLine("ExeRunDir=");
        sb.AppendLine($"ExeCommandLine={c.ColdCommandLine}");
        sb.AppendLine($"AppId={StorageService.NormalizeSteamAppId(game.AppId)}");
        sb.AppendLine("SteamClientDll=steamclient.dll");
        sb.AppendLine("SteamClient64Dll=steamclient64.dll");
        sb.AppendLine();
        sb.AppendLine("[Injection]");
        sb.AppendLine($"ForceInjectSteamClient={(c.ColdForceInjectSteamClient ? 1 : 0)}");
        sb.AppendLine($"ForceInjectGameOverlayRenderer={(c.ColdForceInjectOverlay ? 1 : 0)}");
        sb.AppendLine($"DllsToInjectFolder={(useExtraFolder ? "extra_dlls" : "")}");
        sb.AppendLine("IgnoreInjectionError=1");
        sb.AppendLine("IgnoreLoaderArchDifference=0");
        sb.AppendLine();
        sb.AppendLine("[Persistence]");
        sb.AppendLine($"Mode={c.ColdPersistenceMode}");
        sb.AppendLine();
        sb.AppendLine("[Debug]");
        sb.AppendLine("ResumeByDebugger=0");
        return sb.ToString();
    }

    public static List<string> ParseCustomBroadcastEntries(string? raw)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#') || trimmed.StartsWith(';') || trimmed.StartsWith("//"))
                continue;

            // Strip inline comments
            int hashIdx = trimmed.IndexOf('#');
            if (hashIdx > 0) trimmed = trimmed.Substring(0, hashIdx).Trim();

            foreach (string token in trimmed.Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string clean = token.Trim();
                if (clean.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) clean = clean.Substring(7);
                if (clean.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) clean = clean.Substring(8);
                clean = clean.TrimEnd('/');

                if (!string.IsNullOrEmpty(clean) && seen.Add(clean))
                    results.Add(clean);
            }
        }
        return results;
    }

    public static bool HasNonStandardLanTarget(IEnumerable<string> entries)
    {
        foreach (var entry in entries)
        {
            string host = entry;
            int colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(':') == colon)
                host = host.Substring(0, colon);

            if (!IPAddress.TryParse(host, out var ip))
                return true; // Domain name -> non-RFC1918

            byte[] b = ip.GetAddressBytes();
            if (b.Length != 4) continue;

            // Matches dll/base.cpp is_lan_ipv4() built-in ranges (notice 26.x Radmin & 25.x Hamachi are NOT in this list!)
            bool isBuiltInLan =
                b[0] == 127 ||
                b[0] == 10 ||
                (b[0] == 192 && b[1] == 168) ||
                (b[0] == 169 && b[1] == 254 && b[2] != 0) ||
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                (b[0] == 100 && (b[1] & 0xC0) == 0x40) ||
                b[0] == 0 ||
                (b[0] == 192 && (b[1] == 18 || b[1] == 19)) ||
                b[0] >= 224;

            if (!isBuiltInLan)
                return true;
        }
        return false;
    }

    public static (double R, double G, double B) ParseHexToFloatRgb(string hex)
    {
        try
        {
            string clean = hex.Trim().TrimStart('#');
            if (clean.Length == 6)
            {
                int r = Convert.ToInt32(clean.Substring(0, 2), 16);
                int g = Convert.ToInt32(clean.Substring(2, 2), 16);
                int b = Convert.ToInt32(clean.Substring(4, 2), 16);
                return (r / 255.0, g / 255.0, b / 255.0);
            }
        }
        catch { }
        return (0.12, 0.14, 0.21);
    }
}
