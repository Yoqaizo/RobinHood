using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using RobinHood.Models;

namespace RobinHood.Services;

public class GameScannerService
{
    public const string BackupFolderName = ".aiongbe_backup";
    private readonly ConfigReaderService _configReader = new();
    private readonly RollbackJournalService _rollbackService = new();

    public ManagedGameEntry ScanGameFolder(string path, GbeConfigProfile defaultProfile)
    {
        string gameDir = File.Exists(path) ? Path.GetDirectoryName(path) ?? path : path;
        string explicitExe = File.Exists(path) && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? path
            : string.Empty;

        var entry = new ManagedGameEntry
        {
            Name = Path.GetFileName(gameDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            GameDirectory = gameDir,
            Config = defaultProfile.Clone()
        };

        var dllFiles = SafeEnumerateFiles(gameDir, "steam_api*.dll")
            .Where(f => !f.Contains(BackupFolderName, StringComparison.OrdinalIgnoreCase))
            .Where(f =>
            {
                string fn = Path.GetFileName(f).ToLowerInvariant();
                return fn == "steam_api.dll" || fn == "steam_api64.dll";
            })
            .ToList();

        foreach (var dll in dllFiles)
        {
            string dir = Path.GetDirectoryName(dll) ?? gameDir;
            string fn = Path.GetFileName(dll);
            bool is64 = DetectIs64BitPe(dll) ?? fn.Contains("64", StringComparison.OrdinalIgnoreCase);

            bool hasNewBackup = File.Exists(dll + RollbackJournalService.BackupSuffix) || File.Exists(dll + RollbackJournalService.LegacyBackupSuffix);
            bool hasLegacyBackup = File.Exists(Path.Combine(dir, BackupFolderName, fn));
            bool hasBackup = hasNewBackup || hasLegacyBackup;
            bool hasSettings = Directory.Exists(Path.Combine(dir, "steam_settings"));

            entry.DetectedDlls.Add(new DetectedDllInfo
            {
                FullPath = dll,
                FileName = fn,
                Directory = dir,
                Is64Bit = is64,
                HasBackup = hasBackup,
                IsPatched = hasBackup || (hasSettings && LooksLikeGbeBinary(dll))
            });
        }

        string steamExeInRoot = Path.Combine(gameDir, "steam.exe");
        bool hasColdClient = File.Exists(Path.Combine(gameDir, "ColdClientLoader.ini")) &&
                             (Directory.GetFiles(gameDir, "steamclient_loader*.exe").Length > 0 ||
                              (File.Exists(steamExeInRoot) && LooksLikeColdClientBinary(steamExeInRoot)));

        bool hasJournal = _rollbackService.HasManifestOrBackups(gameDir);

        if (hasColdClient)
        {
            entry.IsPatched = true;
            entry.PatchMode = PatchMode.ColdClientLoader;
        }
        else if (entry.DetectedDlls.Any(d => d.IsPatched) || hasJournal)
        {
            entry.IsPatched = true;
        }

        entry.ExecutablePath = !string.IsNullOrEmpty(explicitExe)
            ? explicitExe
            : DetectMainExecutable(gameDir);

        entry.AppId = TryReadExistingAppId(gameDir, entry.DetectedDlls);

        string? existingSettingsDir = FindExistingSettingsDir(gameDir, entry.DetectedDlls);
        if (!string.IsNullOrEmpty(existingSettingsDir) || hasColdClient)
        {
            _configReader.TryLoadFromSteamSettings(existingSettingsDir ?? Path.Combine(gameDir, "steam_settings"), entry.Config, gameDir);
        }

        // Record which engine is on disk for a folder that is already patched, so Launch, Update All and
        // the settings sync follow the real deployment from the first moment (not only after a restart).
        if (entry.IsPatched && !hasColdClient && LooksLikeLegacyDeployment(entry.DetectedDlls))
        {
            entry.Backend = EngineBackend.LegacyStable;
            entry.AppliedBackend = EngineBackend.LegacyStable;
            entry.AppliedPatchMode = null;
            entry.DeploymentState = DeploymentState.Unknown;
        }
        LibraryMigration.Apply(new[] { entry });   // Next-Gen inference for any other patched folder

        return entry;
    }

    /// <summary>
    /// A folder patched by RobinHood's Legacy Stable has the original-Goldberg text settings it writes
    /// (force_account_name.txt) next to a steam_api DLL and none of Next-Gen's configs.*.ini files.
    /// </summary>
    private static bool LooksLikeLegacyDeployment(IEnumerable<DetectedDllInfo> dlls)
    {
        bool legacy = false;
        foreach (var dir in dlls.Select(d => Path.Combine(d.Directory, "steam_settings")).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir)) continue;
            if (File.Exists(Path.Combine(dir, "configs.user.ini")) || File.Exists(Path.Combine(dir, "configs.main.ini")))
                return false;
            if (File.Exists(Path.Combine(dir, "force_account_name.txt")))
                legacy = true;
        }
        return legacy;
    }

    public List<ManagedGameEntry> ScanLibraryRoot(string libraryRoot, GbeConfigProfile defaultProfile)
    {
        var results = new List<ManagedGameEntry>();
        if (!Directory.Exists(libraryRoot))
            return results;

        foreach (var subDir in Directory.GetDirectories(libraryRoot))
        {
            try
            {
                var found = ScanGameFolder(subDir, defaultProfile);
                if (found.DetectedDlls.Count > 0 || !string.IsNullOrEmpty(found.AppId))
                    results.Add(found);
            }
            catch { }
        }

        return results;
    }

    public static bool? DetectIs64BitPe(string binaryPath)
    {
        try
        {
            using var fs = File.OpenRead(binaryPath);
            using var br = new BinaryReader(fs);
            if (fs.Length < 0x40) return null;
            if (br.ReadUInt16() != 0x5A4D) return null;
            fs.Seek(0x3C, SeekOrigin.Begin);
            int peOffset = br.ReadInt32();
            if (peOffset < 0 || peOffset + 6 >= fs.Length) return null;
            fs.Seek(peOffset, SeekOrigin.Begin);
            if (br.ReadUInt32() != 0x00004550) return null;
            ushort machine = br.ReadUInt16();
            return machine == 0x8664 || machine == 0xAA64;
        }
        catch { return null; }
    }

    public static bool LooksLikeGbeBinary(string dllPath)
    {
        try
        {
            if (!File.Exists(dllPath)) return false;
            byte[] bytes = File.ReadAllBytes(dllPath);
            string text = Encoding.Latin1.GetString(bytes);
            return text.Contains("GSE Saves", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("configs.main.ini", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Goldberg", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static bool LooksLikeColdClientBinary(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return false;
            byte[] bytes = File.ReadAllBytes(exePath);
            string text = Encoding.Latin1.GetString(bytes);
            return text.Contains("ColdClientLoader", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static string? FindExistingSettingsDir(string gameDir, List<DetectedDllInfo> dlls)
    {
        foreach (var d in dlls)
        {
            string s = Path.Combine(d.Directory, "steam_settings");
            if (Directory.Exists(s)) return s;
        }
        string rootSettings = Path.Combine(gameDir, "steam_settings");
        return Directory.Exists(rootSettings) ? rootSettings : null;
    }

    private static string DetectMainExecutable(string gameDir)
    {
        var ignoredTerms = new[]
        {
            "unins", "crash", "redist", "vcredist", "dxsetup", "unitycrashhandler",
            "steamclient_loader", "generate_interfaces", "lobby_connect", "ue4prereq", "ueprereq", "setup", "dotnet"
        };

        var candidates = SafeEnumerateFiles(gameDir, "*.exe")
            .Where(f =>
            {
                string fn = Path.GetFileName(f).ToLowerInvariant();
                if (fn == "steam.exe" && LooksLikeColdClientBinary(f)) return false;
                return !ignoredTerms.Any(term => fn.Contains(term));
            })
            .Select(f => new FileInfo(f))
            .OrderBy(fi => fi.DirectoryName?.Equals(gameDir, StringComparison.OrdinalIgnoreCase) == true ? 0 : 1)
            .ThenByDescending(fi => fi.Length)
            .ToList();

        return candidates.FirstOrDefault()?.FullName ?? string.Empty;
    }

    private static string TryReadExistingAppId(string gameDir, List<DetectedDllInfo> dlls)
    {
        var searchDirs = new List<string> { gameDir };
        foreach (var d in dlls)
            searchDirs.Add(d.Directory);
        var distinctDirs = searchDirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // 1. Check steam_appid.txt (steam_settings & direct folders)
        foreach (var dir in distinctDirs)
        {
            foreach (var p in new[] { Path.Combine(dir, "steam_settings", "steam_appid.txt"), Path.Combine(dir, "steam_appid.txt") })
            {
                if (!File.Exists(p)) continue;
                try
                {
                    string normalized = StorageService.NormalizeSteamAppId(File.ReadAllText(p));
                    if (!string.IsNullOrEmpty(normalized) && normalized != "480")
                        return normalized;
                }
                catch { }
            }
        }

        // 2. Check common emulator / crack INI files (ColdClientLoader, steam_emu, tenoke, rune, codex, flt, valve, OnlineFix, etc.)
        string[] candidateInis =
        {
            "ColdClientLoader.ini", "steam_emu.ini", "steam_api.ini", "tenoke.ini",
            "rune.ini", "codex.ini", "flt.ini", "valve.ini", "smartsteamemu.ini", "OnlineFix.ini"
        };
        var rxAppId = new Regex(@"(?:^|\n)\s*(?:RealAppId|AppId|AppID)\s*=\s*(\d{2,10})\b", RegexOptions.IgnoreCase);

        foreach (var dir in distinctDirs)
        {
            foreach (var iniName in candidateInis)
            {
                string iniPath = Path.Combine(dir, iniName);
                if (!File.Exists(iniPath)) continue;
                try
                {
                    string content = File.ReadAllText(iniPath);
                    foreach (Match m in rxAppId.Matches(content))
                    {
                        string val = StorageService.NormalizeSteamAppId(m.Groups[1].Value);
                        if (!string.IsNullOrEmpty(val) && val != "480")
                            return val;
                    }
                }
                catch { }
            }
        }

        return string.Empty;
    }

    private static readonly EnumerationOptions NoReparseDirs = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false
    };

    /// <summary>
    /// Recursive file search that never follows junctions or symbolic links: a link inside a game
    /// folder could point outside it (patch, fix and cleanup code must not act there) or form a loop.
    /// Unreadable folders are skipped. Also used by TroubleshooterService.
    /// </summary>
    internal static IEnumerable<string> SafeEnumerateFiles(string root, string pattern)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            string[] files = Array.Empty<string>();
            try { files = Directory.GetFiles(current, pattern); } catch { }
            foreach (var f in files) yield return f;

            string[] dirs = Array.Empty<string>();
            try { dirs = Directory.GetDirectories(current, "*", NoReparseDirs); } catch { }
            foreach (var d in dirs)
            {
                if (!Path.GetFileName(d).Equals(BackupFolderName, StringComparison.OrdinalIgnoreCase))
                    stack.Push(d);
            }
        }
    }
}
