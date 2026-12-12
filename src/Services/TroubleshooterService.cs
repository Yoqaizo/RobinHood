using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RobinHood.Models;
using Microsoft.Win32;

namespace RobinHood.Services;

public class FixResult
{
    public bool Success { get; set; }
    public string Summary { get; set; } = string.Empty;
    public int ActionsTaken { get; set; }
}


public class GameHealthReport
{
    public string OverallLabel { get; set; } = "READY";
    public string OverallColorHex { get; set; } = "#66C0F4";

    public string OverlayStatus { get; set; } = "READY";
    public string OverlayColorHex { get; set; } = "#8B929A";

    public string RegistryStatus { get; set; } = "OK";
    public string RegistryColorHex { get; set; } = "#59BF40";

    public string OnlineFixStatus { get; set; } = "CLEAN";
    public string OnlineFixColorHex { get; set; } = "#59BF40";

    public string EosStatus { get; set; } = "NOT USED";
    public string EosColorHex { get; set; } = "#8B929A";

    public string ConflictStatus { get; set; } = "CLEAN";
    public string ConflictColorHex { get; set; } = "#59BF40";
}

public class TroubleshooterService
{
    private const string EmbeddedEpicFixResourceName = "RobinHood.Assets.EpicFix.dll.gz";

    private readonly RollbackJournalService _journal = new();
    private readonly InterfaceScannerService _interfaceScanner = new();
    private readonly ConfigReaderService _configReader = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly string _cachedEpicFixDir;
    private string CachedEpicFixDllPath => Path.Combine(_cachedEpicFixDir, "EOSSDK-Win64-Shipping.dll");

    private static readonly string[] KnownOnlineFixNames =
    {
        "OnlineFix64.dll",
        "OnlineFix.dll",
        "OnlineFix.ini",
        "SteamOverlay64.dll",
        "SteamOverlay.dll",
        "dlllist.txt",
        "EOSOVH-Win64-Shipping.dll",
        "EOSOVH-Win32-Shipping.dll"
    };

    private static readonly string[] SuspectProxyDllNames =
    {
        "winmm.dll",
        "version.dll",
        "winhttp.dll",
        "dinput8.dll",
        "dxgi.dll",
        "Custom.dll",
        "unsteam.dll",
        "unsteam64.dll"
    };


    public GameHealthReport InspectGameHealth(string? gameDir)
    {
        var report = new GameHealthReport();

        // Check HKCU Steam registry health even before a game is chosen
        bool hasReg = CheckSteamRegistryPresent();
        report.RegistryStatus = hasReg ? "OK" : "MISSING";
        report.RegistryColorHex = hasReg ? "#59BF40" : "#E5A93C";

        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            report.OverallLabel = hasReg ? "SELECT GAME" : "REGISTRY MISSING";
            report.OverallColorHex = hasReg ? "#8B929A" : "#E5A93C";
            return report;
        }

        int issues = hasReg ? 0 : 1;

        // 1. Overlay DLL health
        bool hasOverlayRenderer = SafeEnumerateFiles(gameDir, "GameOverlayRenderer*.dll")
            .Any(f => !f.Contains(GameScannerService.BackupFolderName, StringComparison.OrdinalIgnoreCase));
        if (hasOverlayRenderer)
        {
            report.OverlayStatus = "ACTIVE";
            report.OverlayColorHex = "#59BF40";
        }
        else
        {
            report.OverlayStatus = "NOT APPLIED";
            report.OverlayColorHex = "#8B929A";
        }

        // 2. Conflicting OnlineFix / Unsteam files (fast filename scan)
        int conflicts = 0;
        foreach (var f in SafeEnumerateFiles(gameDir, "*"))
        {
            if (f.EndsWith(RollbackJournalService.BackupSuffix, StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(RollbackJournalService.LegacyBackupSuffix, StringComparison.OrdinalIgnoreCase) ||
                f.Contains(GameScannerService.BackupFolderName, StringComparison.OrdinalIgnoreCase))
                continue;

            string fn = Path.GetFileName(f);
            if (KnownOnlineFixNames.Any(k => k.Equals(fn, StringComparison.OrdinalIgnoreCase)) ||
                (fn.Contains("unsteam", StringComparison.OrdinalIgnoreCase) &&
                 (fn.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || fn.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))))
            {
                conflicts++;
            }
        }

        if (conflicts > 0)
        {
            issues += conflicts;
            report.OnlineFixStatus = $"{conflicts} CONFLICT";
            report.OnlineFixColorHex = "#E05252";
            report.ConflictStatus = $"{conflicts} FOUND";
            report.ConflictColorHex = "#E05252";
        }
        else
        {
            report.OnlineFixStatus = "CLEAN";
            report.OnlineFixColorHex = "#59BF40";
            report.ConflictStatus = "CLEAN";
            report.ConflictColorHex = "#59BF40";
        }

        // 3. Epic Online Services (EOSSDK) check
        var eosDlls = SafeEnumerateFiles(gameDir, "EOSSDK-Win64-Shipping.dll")
            .Where(f => !f.Contains(GameScannerService.BackupFolderName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (eosDlls.Count > 0)
        {
            bool hasNepice = eosDlls.Any(d => File.Exists(Path.Combine(Path.GetDirectoryName(d)!, "nepice_settings", "NemirtingasEpicEmu.json")));
            if (hasNepice)
            {
                report.EosStatus = "EMULATED";
                report.EosColorHex = "#59BF40";
            }
            else
            {
                report.EosStatus = "ORIGINAL EOS";
                report.EosColorHex = "#E5A93C";
            }
        }
        else
        {
            report.EosStatus = "NOT PRESENT";
            report.EosColorHex = "#8B929A";
        }

        if (issues > 0)
        {
            report.OverallLabel = $"{issues} ISSUE FOUND";
            report.OverallColorHex = "#E05252";
        }
        else
        {
            report.OverallLabel = "HEALTHY";
            report.OverallColorHex = "#59BF40";
        }

        return report;
    }

    private static bool CheckSteamRegistryPresent()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam", writable: false);
            return k != null && !string.IsNullOrWhiteSpace(k.GetValue("SteamPath") as string);
        }
        catch { return false; }
    }

    public TroubleshooterService()
    {
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _cachedEpicFixDir = Path.Combine(localApp, "RobinHood", "BuiltIn");
    }

    /// <summary>
    /// Transparently unpacks the built-in Nemirtingas Epic Emulator DLL embedded inside RobinHood.exe.
    /// Zero external files or user imports required.
    /// </summary>
    /// <summary>
    /// Trusted SHA-256 and size of EOSSDK-Win64-Shipping.dll inside Assets\EpicFix.dll.gz. A unit test
    /// fails if the embedded payload changes without these values being updated.
    /// </summary>
    public const string EpicFixDllSha256 = "69cf7268ac6991a8ceea836eef2096a360d102a402bd1fe4917ec4203e2c3622";
    public const long EpicFixDllSize = 14_115_328;

    private static readonly SemaphoreSlim EpicFixGate = new(1, 1);
    private static readonly object EpicFixVerifiedLock = new();
    private static (string Path, long Length, DateTime WriteUtc)? _epicFixVerified;

    /// <summary>
    /// Returns the built-in Nemirtingas Epic Emulator DLL, unpacking it from inside RobinHood.exe only
    /// when the cached copy is missing or does not match the trusted SHA-256 (a truncated copy, or one
    /// left by an older RobinHood). The cache is hashed once per process, not on every fix.
    /// </summary>
    private string EnsureBuiltInEpicFixDll(Action<string> log)
    {
        EpicFixGate.Wait();
        try
        {
            if (IsCachedEpicFixValid())
                return CachedEpicFixDllPath;

            Directory.CreateDirectory(_cachedEpicFixDir);
            var asm = Assembly.GetExecutingAssembly();
            using var resStream = asm.GetManifestResourceStream(EmbeddedEpicFixResourceName);
            if (resStream == null)
                throw new InvalidOperationException("Built-in Epic EOS emulator payload is missing from assembly resources.");

            string tmpPath = CachedEpicFixDllPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                string actual;
                using (var gz = new GZipStream(resStream, CompressionMode.Decompress))
                using (var outFs = File.Create(tmpPath))
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var hashing = new System.Security.Cryptography.CryptoStream(outFs, sha, System.Security.Cryptography.CryptoStreamMode.Write))
                {
                    gz.CopyTo(hashing);
                    hashing.FlushFinalBlock();
                    actual = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
                }

                if (!string.Equals(actual, EpicFixDllSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The built-in Epic EOS emulator failed SHA-256 verification; it was not used.");

                File.Move(tmpPath, CachedEpicFixDllPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }

            RememberEpicFixVerified();
            log("  -> Prepared and verified the built-in Nemirtingas Epic Emulator payload.");
            return CachedEpicFixDllPath;
        }
        finally
        {
            EpicFixGate.Release();
        }
    }

    private bool IsCachedEpicFixValid()
    {
        var fi = new FileInfo(CachedEpicFixDllPath);
        if (!fi.Exists || fi.Length != EpicFixDllSize) return false;
        lock (EpicFixVerifiedLock)
        {
            if (_epicFixVerified is { } v && v.Path == fi.FullName && v.Length == fi.Length && v.WriteUtc == fi.LastWriteTimeUtc)
                return true;
        }
        try
        {
            using var fs = fi.OpenRead();
            using var sha = System.Security.Cryptography.SHA256.Create();
            if (!string.Equals(Convert.ToHexString(sha.ComputeHash(fs)), EpicFixDllSha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        catch { return false; }
        RememberEpicFixVerified();
        return true;
    }

    private void RememberEpicFixVerified()
    {
        var fi = new FileInfo(CachedEpicFixDllPath);
        lock (EpicFixVerifiedLock)
            _epicFixVerified = (fi.FullName, fi.Length, fi.LastWriteTimeUtc);
    }

    // FIX 1: "Failed to load steam overlay dll. Error code: 126" & Shift+Tab Overlay
    public async Task<FixResult> FixOverlayError126Async(
        string gameDir,
        InstalledCoreInfo? core,
        GbeConfigProfile fallbackProfile,
        Action<string> log)
    {
        return await Task.Run(() =>
        {
            var res = new FixResult();
            if (!Directory.Exists(gameDir))
            {
                res.Summary = "Game folder does not exist.";
                return res;
            }

            var manifest = _journal.LoadOrCreateManifest(gameDir);
            log("--------------------------------------------------");
            log($"[FIX #1] Running Steam Overlay Error 126 / Shift+Tab Fix on: {gameDir}");

            int cleaned = ArchiveConflictingFiles(gameDir, manifest, includeUnsteam: true, log);
            res.ActionsTaken += cleaned;

            var apiDlls = FindSteamApiDlls(gameDir);
            var targetDirs = apiDlls.Select(f => Path.GetDirectoryName(f)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (targetDirs.Count == 0)
                targetDirs.Add(gameDir);

            if (core != null && core.IsValid)
            {
                foreach (var dllPath in apiDlls)
                {
                    bool is64 = GameScannerService.DetectIs64BitPe(dllPath) ?? dllPath.Contains("64", StringComparison.OrdinalIgnoreCase);
                    string? expSrc = is64 ? core.ExperimentalDll64 : core.ExperimentalDll32;
                    if (!string.IsNullOrEmpty(expSrc) && File.Exists(expSrc))
                    {
                        string backupFile = _journal.CopyFileTracked(gameDir, manifest, expSrc, dllPath, log);
                        res.ActionsTaken++;
                        log($"  -> Ensured Experimental {(is64 ? "x64" : "x86")} steam_api DLL: {Path.GetFileName(dllPath)}");

                        string settingsDir = Path.Combine(Path.GetDirectoryName(dllPath)!, "steam_settings");
                        _journal.EnsureDirectoryTracked(gameDir, manifest, settingsDir);
                        string interfacesPath = Path.Combine(settingsDir, "steam_interfaces.txt");
                        if (!File.Exists(interfacesPath) && !GameScannerService.LooksLikeGbeBinary(backupFile))
                        {
                            var foundIfaces = _interfaceScanner.ScanSteamApiBinary(backupFile);
                            if (foundIfaces.Count > 0)
                            {
                                _journal.WriteAllLinesTracked(gameDir, manifest, interfacesPath, foundIfaces, Utf8NoBom, log);
                                res.ActionsTaken++;
                                log($"  -> Generated missing steam_interfaces.txt ({foundIfaces.Count} interfaces).");
                            }
                        }

                        string? stubSrc = is64 ? core.ExperimentalStubClient64 : core.ExperimentalStubClient32;
                        string stubName = is64 ? "steamclient64.dll" : "steamclient.dll";
                        if (!string.IsNullOrEmpty(stubSrc) && File.Exists(stubSrc))
                        {
                            _journal.CopyFileTracked(gameDir, manifest, stubSrc, Path.Combine(Path.GetDirectoryName(dllPath)!, stubName), log);
                            res.ActionsTaken++;
                            log($"  -> Deployed lightweight {stubName} stub beside {Path.GetFileName(dllPath)}.");
                        }
                    }
                }

                foreach (var dir in targetDirs)
                {
                    if (!string.IsNullOrEmpty(core.OverlayRenderer64) && File.Exists(core.OverlayRenderer64))
                    {
                        _journal.CopyFileTracked(gameDir, manifest, core.OverlayRenderer64, Path.Combine(dir, "GameOverlayRenderer64.dll"), log);
                        res.ActionsTaken++;
                    }
                    if (!string.IsNullOrEmpty(core.OverlayRenderer32) && File.Exists(core.OverlayRenderer32))
                    {
                        _journal.CopyFileTracked(gameDir, manifest, core.OverlayRenderer32, Path.Combine(dir, "GameOverlayRenderer.dll"), log);
                        res.ActionsTaken++;
                    }
                    log($"  -> Deployed GameOverlayRenderer(64).dll into {dir}");
                }
            }
            else
            {
                log("  -> [WARN] No GBE Fork Core installed — could not deploy GameOverlayRenderer/Experimental DLLs.");
            }

            foreach (var dir in targetDirs)
            {
                string settingsDir = Path.Combine(dir, "steam_settings");
                _journal.EnsureDirectoryTracked(gameDir, manifest, settingsDir);

                var mergedProfile = fallbackProfile.Clone();
                _configReader.TryLoadFromSteamSettings(settingsDir, mergedProfile, gameDir);
                mergedProfile.EnableExperimentalOverlay = true;
                if (mergedProfile.HookDelaySec == 0)
                    mergedProfile.HookDelaySec = 2;

                _journal.WriteAllTextTracked(gameDir, manifest, Path.Combine(settingsDir, "configs.overlay.ini"),
                    PatcherService.BuildConfigsOverlayIni(mergedProfile), Utf8NoBom, log);
                res.ActionsTaken++;
            }

            _journal.SaveManifest(gameDir, manifest);
            res.Success = true;
            res.Summary = $"Overlay Error 126 / Shift+Tab fix applied ({res.ActionsTaken} action(s), {cleaned} conflicting file(s) backed up).";
            log($"[SUCCESS] {res.Summary}");
            return res;
        });
    }

    // FIX 2: "RegQueryValueExW Failed. function result: 2 error code: 0"
    public async Task<FixResult> FixRegQueryValueExWAsync(
        string gameDir,
        InstalledCoreInfo? core,
        Action<string> log)
    {
        return await Task.Run(() =>
        {
            var res = new FixResult();
            if (!Directory.Exists(gameDir))
            {
                res.Summary = "Game folder does not exist.";
                return res;
            }

            var manifest = _journal.LoadOrCreateManifest(gameDir);
            log("--------------------------------------------------");
            log($"[FIX #2] Running RegQueryValueExW (Result 2 / ERROR_FILE_NOT_FOUND) Fix on: {gameDir}");

            int cleaned = ArchiveConflictingFiles(gameDir, manifest, includeUnsteam: true, log);
            res.ActionsTaken += cleaned;

            var apiDlls = FindSteamApiDlls(gameDir);
            if (core != null && core.IsValid)
            {
                foreach (var dllPath in apiDlls)
                {
                    bool is64 = GameScannerService.DetectIs64BitPe(dllPath) ?? dllPath.Contains("64", StringComparison.OrdinalIgnoreCase);
                    string? stubSrc = is64 ? core.ExperimentalStubClient64 : core.ExperimentalStubClient32;
                    string stubName = is64 ? "steamclient64.dll" : "steamclient.dll";
                    if (!string.IsNullOrEmpty(stubSrc) && File.Exists(stubSrc))
                    {
                        _journal.CopyFileTracked(gameDir, manifest, stubSrc, Path.Combine(Path.GetDirectoryName(dllPath)!, stubName), log);
                        res.ActionsTaken++;
                        log($"  -> Deployed lightweight {stubName} stub beside {Path.GetFileName(dllPath)}.");
                    }
                }
            }

            string? permClient32 = (core != null && !string.IsNullOrEmpty(core.SteamClient32) && File.Exists(core.SteamClient32))
                ? core.SteamClient32 : null;
            string? permClient64 = (core != null && !string.IsNullOrEmpty(core.SteamClient64) && File.Exists(core.SteamClient64))
                ? core.SteamClient64 : null;

            int regFixed = EnsureMissingSteamRegistryKeys(permClient32, permClient64, log);
            res.ActionsTaken += regFixed;

            _journal.SaveManifest(gameDir, manifest);
            res.Success = true;
            res.Summary = $"RegQueryValueExW fix applied ({cleaned} conflicting file(s) archived, {regFixed} missing Steam registry value(s) initialized).";
            log($"[SUCCESS] {res.Summary}");
            return res;
        });
    }

    // FIX 3 & FIX 4: "Failed to get OnlineFix interface." AND "Eos_Connect" (Built-in Nemirtingas Epic Emulator)
    public async Task<FixResult> FixEpicOnlineServicesAsync(
        string gameDir,
        GbeConfigProfile profile,
        bool cleanOnlineFix,
        Action<string> log)
    {
        return await Task.Run(() =>
        {
            var res = new FixResult();
            if (!Directory.Exists(gameDir))
            {
                res.Summary = "Game folder does not exist.";
                return res;
            }

            string epicFixDll = EnsureBuiltInEpicFixDll(log);

            var manifest = _journal.LoadOrCreateManifest(gameDir);
            log("--------------------------------------------------");
            log(cleanOnlineFix
                ? $"[FIX #3] Running 'Failed to get OnlineFix interface' + Epic EOS Fix on: {gameDir}"
                : $"[FIX #4] Running 'EOS_Connect' (Built-in Nemirtingas Epic Emulator) Fix on: {gameDir}");

            if (cleanOnlineFix)
            {
                int cleaned = ArchiveConflictingFiles(gameDir, manifest, includeUnsteam: true, log);
                res.ActionsTaken += cleaned;
            }

            var eosDlls = SafeEnumerateFiles(gameDir, "EOSSDK-Win64-Shipping.dll")
                .Where(f => !f.Contains(GameScannerService.BackupFolderName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (eosDlls.Count == 0)
            {
                var eos32 = SafeEnumerateFiles(gameDir, "EOSSDK-Win32-Shipping.dll")
                    .Where(f => !f.Contains(GameScannerService.BackupFolderName, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (eos32.Count > 0)
                {
                    log("  -> [WARN] Found 32-bit EOSSDK-Win32-Shipping.dll, but the built-in EOS emulator is 64-bit.");
                    res.Success = false;
                    res.Summary = "This game uses 32-bit EOSSDK-Win32-Shipping.dll, whereas the built-in EOS emulator is 64-bit only.";
                    return res;
                }

                log("  -> [WARN] No EOSSDK-Win64-Shipping.dll found inside this folder.");
                if (cleanOnlineFix && res.ActionsTaken > 0)
                {
                    _journal.SaveManifest(gameDir, manifest);
                    res.Success = true;
                    res.Summary = $"Archived {res.ActionsTaken} OnlineFix conflicting file(s). No EOSSDK-Win64-Shipping.dll was present in this game.";
                    return res;
                }
                res.Success = false;
                res.Summary = "No EOSSDK-Win64-Shipping.dll found in this game folder. Make sure you selected the game's root folder.";
                return res;
            }

            string persistentEpicId = StorageService.IsValidEpicId(profile.EpicId)
                ? profile.EpicId.Trim().ToLowerInvariant()
                : StorageService.GenerateRandomEpicIdHex();

            string userName = string.IsNullOrWhiteSpace(profile.AccountName)
                ? (string.IsNullOrWhiteSpace(Environment.UserName) ? "Player" : Environment.UserName)
                : profile.AccountName.Trim();
            string lang = MapSteamLangToEpicCode(profile.Language);

            foreach (var targetEos in eosDlls)
            {
                _journal.CopyFileTracked(gameDir, manifest, epicFixDll, targetEos, log);
                res.ActionsTaken++;
                log($"  -> Replaced {Path.GetRelativePath(gameDir, targetEos)} with built-in Nemirtingas Epic Emulator (original backed up).");

                string eosDir = Path.GetDirectoryName(targetEos)!;
                string nepiceDir = Path.Combine(eosDir, "nepice_settings");
                string nepiceJsonPath = Path.Combine(nepiceDir, "NemirtingasEpicEmu.json");

                string effectiveEpicId = TryReadExistingEpicId(nepiceJsonPath) ?? persistentEpicId;

                var nepiceJson = JsonSerializer.Serialize(new
                {
                    EpicId = effectiveEpicId,
                    UserName = userName,
                    Language = lang,
                    AppId = "default",
                    SavePath = "appdata",
                    disable_online_networking = false
                }, new JsonSerializerOptions { WriteIndented = true });

                _journal.EnsureDirectoryTracked(gameDir, manifest, nepiceDir);
                _journal.WriteAllTextTracked(gameDir, manifest, nepiceJsonPath, nepiceJson, Utf8NoBom, log);
                res.ActionsTaken++;
                log($"  -> Wrote nepice_settings\\NemirtingasEpicEmu.json (User: {userName}, EpicId: {effectiveEpicId}).");
            }

            _journal.SaveManifest(gameDir, manifest);
            res.Success = true;
            res.Summary = $"Epic Online Services fix applied to {eosDlls.Count} EOSSDK binary(s) with persistent EpicId ({persistentEpicId}).";
            log($"[SUCCESS] {res.Summary}");
            return res;
        });
    }

    // FIX 5: Unsteam / OnlineFix Conflict Cleaner
    public async Task<FixResult> FixUnsteamAndOnlineFixConflictsAsync(string gameDir, Action<string> log)
    {
        return await Task.Run(() =>
        {
            var res = new FixResult();
            if (!Directory.Exists(gameDir))
            {
                res.Summary = "Game folder does not exist.";
                return res;
            }

            var manifest = _journal.LoadOrCreateManifest(gameDir);
            log("--------------------------------------------------");
            log($"[FIX #5] Scanning for conflicting Unsteam / OnlineFix proxy files in: {gameDir}");

            int cleaned = ArchiveConflictingFiles(gameDir, manifest, includeUnsteam: true, log);
            res.ActionsTaken = cleaned;

            if (cleaned > 0)
            {
                _journal.SaveManifest(gameDir, manifest);
                res.Success = true;
                res.Summary = $"Safely archived {cleaned} conflicting Unsteam/OnlineFix file(s) to *.robinhood.backup (reversible via Undo All).";
                log($"[SUCCESS] {res.Summary}");
            }
            else
            {
                res.Success = true;
                res.Summary = "No conflicting Unsteam or OnlineFix files were detected in this game folder.";
                log($"[INFO] {res.Summary}");
            }

            return res;
        });
    }

    private int ArchiveConflictingFiles(string gameDir, RollbackManifest manifest, bool includeUnsteam, Action<string> log)
    {
        int count = 0;
        foreach (var file in SafeEnumerateFiles(gameDir, "*"))
        {
            if (file.EndsWith(RollbackJournalService.BackupSuffix, StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(RollbackJournalService.LegacyBackupSuffix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (file.Contains(GameScannerService.BackupFolderName, StringComparison.OrdinalIgnoreCase))
                continue;

            string fn = Path.GetFileName(file);
            bool shouldArchive = KnownOnlineFixNames.Any(k => k.Equals(fn, StringComparison.OrdinalIgnoreCase));

            if (!shouldArchive && includeUnsteam &&
                fn.Contains("unsteam", StringComparison.OrdinalIgnoreCase) &&
                (fn.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                 fn.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) ||
                 fn.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                shouldArchive = true;
            }

            if (!shouldArchive && SuspectProxyDllNames.Any(p => p.Equals(fn, StringComparison.OrdinalIgnoreCase)))
            {
                if (LooksLikeOnlineFixOrUnsteamProxy(file))
                    shouldArchive = true;
            }

            if (shouldArchive)
            {
                _journal.DeleteFileTracked(gameDir, manifest, file, log);
                count++;
                log($"  -> Safely archived conflicting file: {Path.GetRelativePath(gameDir, file)}");
            }
        }
        return count;
    }

    private static bool LooksLikeOnlineFixOrUnsteamProxy(string dllPath)
    {
        try
        {
            var fi = new FileInfo(dllPath);
            if (fi.Length > 15 * 1024 * 1024) return false;
            byte[] bytes = File.ReadAllBytes(dllPath);

            string[] signatures =
            {
                "OnlineFix",
                "OnlineFix64",
                "SteamOverlay64",
                "emberantz",
                "unsteam",
                "dlllist.txt"
            };

            string ascii = Encoding.Latin1.GetString(bytes);
            foreach (var sig in signatures)
                if (ascii.Contains(sig, StringComparison.OrdinalIgnoreCase)) return true;

            string utf16 = Encoding.Unicode.GetString(bytes);
            foreach (var sig in signatures)
                if (utf16.Contains(sig, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }
        catch { return false; }
    }

    private static string? TryReadExistingEpicId(string jsonPath)
    {
        try
        {
            if (!File.Exists(jsonPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            if (doc.RootElement.TryGetProperty("EpicId", out var el))
            {
                string? val = el.GetString();
                if (StorageService.IsValidEpicId(val))
                    return val!.Trim().ToLowerInvariant();
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// The real Steam install folder from HKLM, or null. Only returned when steam.exe exists there.
    /// </summary>
    public static string? FindRealSteamInstall()
    {
        foreach (var path in new[] { @"SOFTWARE\WOW6432Node\Valve\Steam", @"SOFTWARE\Valve\Steam" })
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(path);
                if (k?.GetValue("InstallPath") is string dir && File.Exists(Path.Combine(dir, "steam.exe")))
                    return dir;
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// A value is "missing" when it is blank, or when an older RobinHood pointed it into its own
    /// versioned engine cache and that path no longer exists. Values that point anywhere else are
    /// never considered missing, so a real or user-chosen Steam setup is never overwritten.
    /// </summary>
    private static bool IsMissingOrStaleRobinHoodValue(object? value)
    {
        if (value is not string s || string.IsNullOrWhiteSpace(s)) return true;
        string norm = s.Replace('/', '\\');
        string ownRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RobinHood");
        if (!norm.StartsWith(ownRoot, StringComparison.OrdinalIgnoreCase)) return false;
        return !File.Exists(norm) && !Directory.Exists(norm);
    }

    /// <summary>
    /// Prepares %LocalAppData%\RobinHood\SteamShim: a stable, non-versioned folder with copies of the
    /// engine's steamclient DLLs, so registry values never point into a cache folder that a later
    /// update deletes. Returns the folder and the DLL paths inside it (null when unavailable).
    /// </summary>
    private static (string? Dir, string? Client32, string? Client64) PrepareSteamShim(string? client32, string? client64, Action<string> log)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RobinHood", "SteamShim");
            Directory.CreateDirectory(dir);
            string? Copy(string? src, string name)
            {
                if (string.IsNullOrEmpty(src) || !File.Exists(src)) return null;
                string dst = Path.Combine(dir, name);
                var a = new FileInfo(src); var b = new FileInfo(dst);
                // Same size is not same content (a new engine build can keep the size): compare hashes.
                if (!b.Exists || b.Length != a.Length || !SameFileContent(src, dst))
                {
                    string tmp = dst + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                    File.Copy(src, tmp, overwrite: true);
                    File.Move(tmp, dst, overwrite: true);
                }
                return dst;
            }
            return (dir, Copy(client32, "steamclient.dll"), Copy(client64, "steamclient64.dll"));
        }
        catch (Exception ex)
        {
            log($"  -> [WARN] Could not prepare the SteamShim folder: {ex.Message}");
            return (null, null, null);
        }
    }

    private static int EnsureMissingSteamRegistryKeys(string? engineClient32, string? engineClient64, Action<string> log)
    {
        int written = 0;
        try
        {
            string? realSteam = FindRealSteamInstall();
            var shim = PrepareSteamShim(engineClient32, engineClient64, log);

            // SteamPath must name a folder that exists: the real Steam install if there is one,
            // otherwise the stable shim. Never the game folder, never a versioned cache folder.
            string? steamPath = realSteam ?? shim.Dir;
            string? steamExe = realSteam != null ? Path.Combine(realSteam, "steam.exe") : null;

            using var steamKey = Registry.CurrentUser.CreateSubKey(@"Software\Valve\Steam", writable: true);
            if (steamKey != null)
            {
                if (steamPath != null && IsMissingOrStaleRobinHoodValue(steamKey.GetValue("SteamPath")))
                {
                    steamKey.SetValue("SteamPath", steamPath.Replace('\\', '/'), RegistryValueKind.String);
                    written++;
                }
                // Only ever point SteamExe at a steam.exe that really exists.
                if (steamExe != null && File.Exists(steamExe) && IsMissingOrStaleRobinHoodValue(steamKey.GetValue("SteamExe")))
                {
                    steamKey.SetValue("SteamExe", steamExe.Replace('\\', '/'), RegistryValueKind.String);
                    written++;
                }
                else if (steamExe == null && string.IsNullOrWhiteSpace(steamKey.GetValue("SteamExe") as string))
                {
                    log("  -> SteamExe left unset: no real Steam install was found, and RobinHood never registers a steam.exe that does not exist.");
                }
            }

            using var activeKey = Registry.CurrentUser.CreateSubKey(@"Software\Valve\Steam\ActiveProcess", writable: true);
            if (activeKey != null)
            {
                if (shim.Client32 != null && IsMissingOrStaleRobinHoodValue(activeKey.GetValue("SteamClientDll")))
                {
                    activeKey.SetValue("SteamClientDll", shim.Client32, RegistryValueKind.String);
                    written++;
                }
                if (shim.Client64 != null && IsMissingOrStaleRobinHoodValue(activeKey.GetValue("SteamClientDll64")))
                {
                    activeKey.SetValue("SteamClientDll64", shim.Client64, RegistryValueKind.String);
                    written++;
                }
                if (string.IsNullOrWhiteSpace(activeKey.GetValue("Universe") as string))
                {
                    activeKey.SetValue("Universe", "Public", RegistryValueKind.String);
                    written++;
                }
                if (activeKey.GetValue("ActiveUser") == null)
                {
                    activeKey.SetValue("ActiveUser", 1, RegistryValueKind.DWord);
                    written++;
                }
                if (activeKey.GetValue("pid") == null)
                {
                    activeKey.SetValue("pid", 0, RegistryValueKind.DWord);
                    written++;
                }
            }

            if (written > 0)
                log($"  -> Safely initialized {written} missing HKCU\\Software\\Valve\\Steam registry value(s){(realSteam != null ? " using your Steam install" : " using the RobinHood SteamShim folder")}.");
            else
                log("  -> Existing HKCU\\Software\\Valve\\Steam registry values already present (untouched).");
        }
        catch (Exception ex)
        {
            log($"  -> [WARN] Registry check note: {ex.Message}");
        }
        return written;
    }

    private static List<string> FindSteamApiDlls(string gameDir)
    {
        return SafeEnumerateFiles(gameDir, "steam_api*.dll")
            .Where(f => !f.Contains(GameScannerService.BackupFolderName, StringComparison.OrdinalIgnoreCase))
            .Where(f =>
            {
                string fn = Path.GetFileName(f).ToLowerInvariant();
                return fn == "steam_api.dll" || fn == "steam_api64.dll";
            })
            .ToList();
    }

    private static bool SameFileContent(string x, string y)
    {
        try
        {
            using var fx = File.OpenRead(x);
            using var fy = File.OpenRead(y);
            return System.Security.Cryptography.SHA256.HashData(fx).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(fy));
        }
        catch { return false; }
    }

    // Same walk as the scanner (skips the legacy backup folder, never follows junctions/symlinks).
    private static IEnumerable<string> SafeEnumerateFiles(string root, string pattern) =>
        GameScannerService.SafeEnumerateFiles(root, pattern);

    private static string MapSteamLangToEpicCode(string? steamLang)
    {
        return (steamLang ?? "english").Trim().ToLowerInvariant() switch
        {
            "russian" => "ru",
            "spanish" or "latam" => "es",
            "french" => "fr",
            "german" => "de",
            "arabic" => "ar",
            "japanese" => "ja",
            "koreana" => "ko",
            "schinese" => "zh-Hans",
            "tchinese" => "zh-Hant",
            "turkish" => "tr",
            "italian" => "it",
            "polish" => "pl",
            "brazilian" or "portuguese" => "pt-BR",
            _ => "en"
        };
    }
}
