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

    /// <summary>Result of scanning a folder that may contain one or many games.</summary>
    public sealed class GameDiscoveryResult
    {
        /// <summary>Confirmed games (each at its real installation root), ready for a preview.</summary>
        public List<ManagedGameEntry> Games { get; } = new();
        /// <summary>Folders that looked like games but had no Steam API DLL or AppID (not imported).</summary>
        public List<string> Skipped { get; } = new();
        /// <summary>True when the scan stopped at its folder budget (very large trees).</summary>
        public bool Truncated { get; set; }
    }

    /// <summary>Kept for compatibility: the confirmed games of <see cref="DiscoverGames"/>.</summary>
    public List<ManagedGameEntry> ScanLibraryRoot(string libraryRoot, GbeConfigProfile defaultProfile) =>
        DiscoverGames(libraryRoot, defaultProfile).Games;

    // Folders that never contain a standalone game (support content, system locations, tool output).
    private static readonly HashSet<string> NonGameDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "_CommonRedist", "CommonRedist", "Redist", "Redistributable", "Redistributables", "vcredist", "VCRedist",
        "DirectX", "DXSETUP", "PhysX", "DotNet", "dotNetFx", "Prerequisites", "Prereqs", "__Installer", "Installer",
        "Installers", "Support", "Soundtrack", "OST", "Manuals", "Docs", "Documentation", "Artbook",
        "$RECYCLE.BIN", "System Volume Information", "Windows", "Recovery", "PerfLogs", "ProgramData", "AppData",
        "node_modules", ".git", "steam_settings", "shadercache", "compatdata", "downloading", "temp", "workshop",
        "__pycache__", BackupFolderName
    };

    // Folders that hold a game's executables below its real installation root.
    private static readonly HashSet<string> BinaryDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "bin32", "bin64", "binaries", "win64", "win32", "x64", "x86", "x86_64", "amd64"
    };

    // Executables that are not the game itself.
    private static readonly string[] NonGameExeTerms =
    {
        "unins", "uninst", "setup", "install", "crash", "report", "redist", "vcredist", "dxsetup", "dxwebsetup",
        "directx", "dotnet", "prereq", "ue4prereq", "ueprereq", "updater", "patcher", "dedicated", "server",
        "benchmark", "editor", "sdk", "steamclient_loader", "generate_interfaces", "lobby_connect", "cefprocess",
        "webhelper", "easyanticheat", "battleye", "be_service", "activation", "register", "oalinst", "physx",
        "touchup", "cleanup", "quicksfv", "7z", "unitycrashhandler", "notification_helper", "vc_redist"
    };

    private static readonly EnumerationOptions TopLevel = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
    };

    private const int MaxDiscoveryDepth = 6;
    private const int MaxDiscoveryFolders = 20000;

    /// <summary>
    /// Finds the actual game installation roots under <paramref name="selectedRoot"/> (the folder itself,
    /// its children or nested containers). A folder counts as a game root by its own structure: a Unity
    /// player (X.exe + X_Data), an Unreal package (Engine + project Binaries), steam_appid.txt, or a real game
    /// executable with steam_api(64).dll next to it or in its bin/Win64-style folders. The walk never enters
    /// a found game, support folders (redistributables, installers), system folders or junctions/symlinks.
    /// Every root is then read by <see cref="ScanGameFolder"/> and kept only if it has a Steam API DLL or an
    /// AppID (the import rule RobinHood always used); Steam library manifests supply the display name.
    /// </summary>
    public GameDiscoveryResult DiscoverGames(string selectedRoot, GbeConfigProfile defaultProfile, CancellationToken ct = default)
    {
        var result = new GameDiscoveryResult();
        string root;
        try { root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedRoot)); } catch { return result; }   // keeps the drive root intact
        if (!Directory.Exists(root)) return result;
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        if (root.Equals(windowsDir, StringComparison.OrdinalIgnoreCase) || root.StartsWith(windowsDir + "\\", StringComparison.OrdinalIgnoreCase))
            return result;

        var steamManifests = new Dictionary<string, (string Name, string AppId)>(StringComparer.OrdinalIgnoreCase);
        ReadSteamManifests(Path.GetDirectoryName(root), steamManifests);        // e.g. steamapps\common selected
        ReadSteamManifests(Path.GetDirectoryName(Path.GetDirectoryName(root) ?? ""), steamManifests);

        var roots = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        int visited = 0;
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, depth) = queue.Dequeue();
            if (++visited > MaxDiscoveryFolders) { result.Truncated = true; break; }

            if (Path.GetFileName(dir).Equals("steamapps", StringComparison.OrdinalIgnoreCase))
                ReadSteamManifests(dir, steamManifests);

            if (IsGameRoot(dir))
            {
                roots.Add(ClimbToInstallRoot(dir, root));
                continue;                       // never scan inside a game
            }
            if (depth >= MaxDiscoveryDepth) continue;

            string[] children;
            try { children = Directory.GetDirectories(dir, "*", TopLevel); } catch { continue; }
            foreach (var child in children)
            {
                string name = Path.GetFileName(child);
                if (NonGameDirNames.Contains(name) || name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)) continue;
                queue.Enqueue((child, depth + 1));
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gameRoot in roots.Select(Path.TrimEndingDirectorySeparator).Where(r => seen.Add(r)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var entry = ScanGameFolder(gameRoot, defaultProfile);
                if (entry.DetectedDlls.Count == 0 && string.IsNullOrEmpty(entry.AppId))
                {
                    result.Skipped.Add(gameRoot);   // not provably a Steam game: never imported silently
                    continue;
                }
                if (steamManifests.TryGetValue(gameRoot, out var manifest))
                {
                    if (!string.IsNullOrWhiteSpace(manifest.Name)) entry.Name = manifest.Name;
                    if (string.IsNullOrEmpty(entry.AppId) && manifest.AppId != "480") entry.AppId = manifest.AppId;
                }
                result.Games.Add(entry);
            }
            catch
            {
                result.Skipped.Add(gameRoot);
            }
        }
        return result;
    }

    /// <summary>Cheap, structure-only test of one folder (its own files and a few known sub-folders).</summary>
    private static bool IsGameRoot(string dir)
    {
        List<FileInfo> files;
        List<string> dirs;
        try
        {
            var di = new DirectoryInfo(dir);
            files = di.EnumerateFiles("*", TopLevel).ToList();
            dirs = di.EnumerateDirectories("*", TopLevel).Select(d => d.Name).ToList();
        }
        catch { return false; }

        var gameExes = files.Where(IsLikelyGameExe).ToList();
        bool steamApiHere = files.Any(f => IsSteamApiName(f.Name));
        bool appIdHere = files.Any(f => f.Name.Equals("steam_appid.txt", StringComparison.OrdinalIgnoreCase));
        var dirSet = new HashSet<string>(dirs, StringComparer.OrdinalIgnoreCase);

        // Unity player: Game.exe next to Game_Data.
        if (gameExes.Any(e => dirSet.Contains(Path.GetFileNameWithoutExtension(e.Name) + "_Data")))
            return true;
        // Unreal package: Engine + <Project>\Binaries.
        if (dirSet.Contains("Engine") && dirs.Any(d => !d.Equals("Engine", StringComparison.OrdinalIgnoreCase) &&
                                                     Directory.Exists(Path.Combine(dir, d, "Binaries"))))
            return true;
        if (gameExes.Count == 0) return false;
        if (steamApiHere || appIdHere) return true;
        // Executable here, Steam API DLL in this game's own binary folders (bin\x64, Binaries\Win64, ...).
        foreach (var d in dirs.Where(BinaryDirNames.Contains))
        {
            string sub = Path.Combine(dir, d);
            if (HasSteamApi(sub)) return true;
            try
            {
                foreach (var d2 in Directory.EnumerateDirectories(sub, "*", TopLevel))
                    if (BinaryDirNames.Contains(Path.GetFileName(d2)) && HasSteamApi(d2)) return true;
            }
            catch { }
        }
        return false;
    }

    private static bool HasSteamApi(string dir)
    {
        try { return Directory.EnumerateFiles(dir, "steam_api*.dll", TopLevel).Any(f => IsSteamApiName(Path.GetFileName(f))); }
        catch { return false; }
    }

    private static bool IsSteamApiName(string name) =>
        name.Equals("steam_api.dll", StringComparison.OrdinalIgnoreCase) || name.Equals("steam_api64.dll", StringComparison.OrdinalIgnoreCase);

    private static bool IsLikelyGameExe(FileInfo f)
    {
        if (!f.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) || f.Length < 64 * 1024) return false;
        string n = f.Name.ToLowerInvariant();
        if (n == "steam.exe") return false;
        return !NonGameExeTerms.Any(n.Contains);
    }

    /// <summary>A root found in bin\Win64-style folders belongs to the folder above them (not above the scan root).</summary>
    private static string ClimbToInstallRoot(string dir, string scanRoot)
    {
        string current = dir;
        while (BinaryDirNames.Contains(Path.GetFileName(current)) &&
               !current.Equals(scanRoot, StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent.Length < scanRoot.Length) break;
            current = parent;
        }
        return current;
    }

    /// <summary>Reads Steam appmanifest_*.acf files: common\&lt;installdir&gt; -> (name, appid).</summary>
    private static void ReadSteamManifests(string? steamappsDir, Dictionary<string, (string Name, string AppId)> into)
    {
        if (string.IsNullOrEmpty(steamappsDir) || !Directory.Exists(steamappsDir)) return;
        try
        {
            foreach (var acf in Directory.EnumerateFiles(steamappsDir, "appmanifest_*.acf", TopLevel))
            {
                string text = File.ReadAllText(acf);
                string name = Regex.Match(text, "\"name\"\\s+\"([^\"]*)\"").Groups[1].Value;
                string install = Regex.Match(text, "\"installdir\"\\s+\"([^\"]*)\"").Groups[1].Value;
                string appId = Regex.Match(text, "\"appid\"\\s+\"(\\d+)\"").Groups[1].Value;
                if (install.Length > 0)
                    into[Path.Combine(steamappsDir, "common", install)] = (name, appId);
            }
        }
        catch { }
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
