using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RobinHood.Models;

namespace RobinHood.Services;

public class StorageService
{
    public string AppDataDir { get; }
    public string LibraryFilePath { get; }
    public string PreferencesFilePath { get; }
    public string GlobalGseSavesDir { get; }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public StorageService(string? customAppDataDir = null)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        AppDataDir = string.IsNullOrWhiteSpace(customAppDataDir)
            ? Path.Combine(local, "RobinHood")
            : customAppDataDir;
        Directory.CreateDirectory(AppDataDir);

        LibraryFilePath = Path.Combine(AppDataDir, "library.json");
        PreferencesFilePath = Path.Combine(AppDataDir, "preferences.json");

        // Seamless one-time migration from previous folder if present
        string legacyDir = Path.Combine(local, "AionGBEStudio");
        if (string.IsNullOrWhiteSpace(customAppDataDir) && Directory.Exists(legacyDir))
        {
            try
            {
                string legacyLib = Path.Combine(legacyDir, "library.json");
                string legacyPrefs = Path.Combine(legacyDir, "preferences.json");
                if (!File.Exists(LibraryFilePath) && File.Exists(legacyLib))
                    File.Copy(legacyLib, LibraryFilePath, overwrite: false);
                if (!File.Exists(PreferencesFilePath) && File.Exists(legacyPrefs))
                    File.Copy(legacyPrefs, PreferencesFilePath, overwrite: false);
            }
            catch { }
        }
        GlobalGseSavesDir = Path.Combine(roaming, "GSE Saves");
    }

    /// <summary>True when the last <see cref="LoadLibrary"/> could not parse library.json.</summary>
    public bool LastLibraryLoadFailed { get; private set; }

    /// <summary>Where the unreadable library.json was preserved, if a load failed.</summary>
    public string? LastLibraryBackupPath { get; private set; }

    /// <summary>Exact copy of a preferences.json that could not be read (it is then replaced by defaults).</summary>
    public string? LastPreferencesBackupPath { get; private set; }

    public List<ManagedGameEntry> LoadLibrary()
    {
        LastLibraryLoadFailed = false;
        LastLibraryBackupPath = null;
        try
        {
            if (File.Exists(LibraryFilePath))
            {
                string json = File.ReadAllText(LibraryFilePath);
                var games = JsonSerializer.Deserialize<List<ManagedGameEntry>>(json) ?? new();
                games.RemoveAll(g => g == null);
                LibraryMigration.Apply(games);
                return games;
            }
        }
        catch
        {
            // Previously the empty list returned here was saved over library.json on exit, losing the
            // whole library. Keep an exact copy of the unreadable file first.
            LastLibraryLoadFailed = true;
            try
            {
                string backup = Path.Combine(AppDataDir, $"library.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                File.Copy(LibraryFilePath, backup, overwrite: false);
                LastLibraryBackupPath = backup;
            }
            catch { }
        }
        return new();
    }

    public void SaveLibrary(IEnumerable<ManagedGameEntry> games)
    {
        WriteTextAtomic(LibraryFilePath, JsonSerializer.Serialize(games.ToList(), JsonOpts));
    }

    private static void WriteTextAtomic(string targetPath, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        string tmpPath = targetPath + ".tmp";
        File.WriteAllText(tmpPath, content, new UTF8Encoding(false));
        File.Move(tmpPath, targetPath, overwrite: true);
    }

    public const string LegacyExampleSteamId = "76561197960287930";

    public AppPreferences LoadPreferences()
    {
        AppPreferences prefs = new();
        bool existed = false;
        try
        {
            if (File.Exists(PreferencesFilePath))
            {
                string json = File.ReadAllText(PreferencesFilePath);
                prefs = JsonSerializer.Deserialize<AppPreferences>(json) ?? new AppPreferences();
                existed = true;
            }
        }
        catch
        {
            // The defaults below are saved over the file, so keep an exact copy of the unreadable one first.
            prefs = new AppPreferences();
            try
            {
                string backup = Path.Combine(AppDataDir, $"preferences.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                File.Copy(PreferencesFilePath, backup, overwrite: false);
                LastPreferencesBackupPath = backup;
            }
            catch { }
        }

        bool needsSave = !existed;

        // Fix critical LAN multiplayer bug: ensure every PC gets a unique valid SteamID64 (never the hardcoded example ID!)
        if (!IsValidSteamId64(prefs.DefaultProfile.AccountSteamId) ||
            string.Equals(prefs.DefaultProfile.AccountSteamId.Trim(), LegacyExampleSteamId, StringComparison.Ordinal))
        {
            prefs.DefaultProfile.AccountSteamId = GenerateRandomSteamId64();
            needsSave = true;
        }

        if (!IsValidEpicId(prefs.DefaultProfile.EpicId))
        {
            prefs.DefaultProfile.EpicId = GenerateRandomEpicIdHex();
            needsSave = true;
        }

        if (string.IsNullOrWhiteSpace(prefs.DefaultProfile.AccountName))
        {
            string sysUser = SanitizeAccountName(Environment.UserName);
            prefs.DefaultProfile.AccountName = string.IsNullOrWhiteSpace(sysUser) ? "Player" : sysUser;
            needsSave = true;
        }

        if (needsSave)
        {
            try { SavePreferences(prefs); } catch { }
        }

        return prefs;
    }

    public static bool IsValidSteamId64(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!ulong.TryParse(raw.Trim(), out ulong val)) return false;
        return val >= 76561197960265728UL && val <= 76561202255233023UL;
    }

    public static string NormalizeSteamAppId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim();

        // Support pasting full Steam Store or SteamDB URLs (e.g. https://store.steampowered.com/app/730/...)
        var urlMatch = Regex.Match(s, @"(?:store\.steampowered\.com|steamdb\.info)/app/(\d+)", RegexOptions.IgnoreCase);
        if (urlMatch.Success)
            s = urlMatch.Groups[1].Value;

        if (uint.TryParse(s, out uint appId) && appId > 0 && appId != uint.MaxValue)
            return appId.ToString();

        // Fallback: extract first clean digit sequence if user pasted extra text
        var digitMatch = Regex.Match(s, @"\b(\d{2,9})\b");
        if (digitMatch.Success && uint.TryParse(digitMatch.Groups[1].Value, out uint extracted) && extracted > 0 && extracted != uint.MaxValue)
            return extracted.ToString();

        return string.Empty;
    }

    private static string SanitizeAccountName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        string clean = Regex.Replace(name.Trim(), @"[\r\n\t]+", " ");
        return clean.Length > 32 ? clean.Substring(0, 32) : clean;
    }

    public void SavePreferences(AppPreferences prefs)
    {
        WriteTextAtomic(PreferencesFilePath, JsonSerializer.Serialize(prefs, JsonOpts));
    }

    public string GetGameSaveDirectory(ManagedGameEntry game)
    {
        string appFolder = string.IsNullOrWhiteSpace(game.AppId) ? "" : game.AppId.Trim();

        // Legacy Stable (original Goldberg) keeps its own layout: %AppData%\Goldberg SteamEmu Saves\<appid>,
        // or <dll folder>\<local_save.txt>\<appid> for portable saves (see upstream settings_parser.cpp).
        if (game.AppliedBackend == EngineBackend.LegacyStable)
        {
            string? local = LegacyConfigAdapter.BuildLocalSaveFile(game.Config);
            string legacyRoot = local != null && game.DetectedDlls.Count > 0
                ? Path.GetFullPath(Path.Combine(game.DetectedDlls[0].Directory, local))
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Goldberg SteamEmu Saves");
            return string.IsNullOrEmpty(appFolder) ? legacyRoot : Path.Combine(legacyRoot, appFolder);
        }

        if (game.Config.UsePortableSaves)
        {
            string baseDir = game.PatchMode == PatchMode.ColdClientLoader || game.DetectedDlls.Count == 0
                ? game.GameDirectory
                : game.DetectedDlls[0].Directory;

            string relOrAbs = string.IsNullOrWhiteSpace(game.Config.LocalSavePath)
                ? "./GSE_Saves"
                : game.Config.LocalSavePath.Trim();

            string portableRoot = Path.GetFullPath(Path.Combine(baseDir, relOrAbs));
            return string.IsNullOrEmpty(appFolder)
                ? portableRoot
                : Path.Combine(portableRoot, appFolder);
        }

        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string baseFolder = string.IsNullOrWhiteSpace(game.Config.SavesFolderName) ? "GSE Saves" : game.Config.SavesFolderName.Trim();
        return string.IsNullOrEmpty(appFolder)
            ? Path.Combine(roaming, baseFolder)
            : Path.Combine(roaming, baseFolder, appFolder);
    }

    public string ReadPlaytimeText(ManagedGameEntry game)
    {
        string saveDir = GetGameSaveDirectory(game);
        string[] candidates =
        {
            Path.Combine(saveDir, "playtime.txt"),
            Path.Combine(Directory.GetParent(saveDir)?.FullName ?? saveDir, "playtime.txt")
        };

        string? playtimeFile = candidates.FirstOrDefault(File.Exists);
        if (string.IsNullOrEmpty(playtimeFile))
            return "No playtime recorded yet";

        try
        {
            string raw = File.ReadAllText(playtimeFile).Trim();
            if (ulong.TryParse(raw, out ulong seconds))
            {
                var ts = TimeSpan.FromSeconds(seconds);
                return $"{(int)ts.TotalHours}h {ts.Minutes}m {ts.Seconds}s";
            }
            return raw;
        }
        catch { return "Unable to read playtime"; }
    }

    public (int Unlocked, int Total, HashSet<string> UnlockedNames) ReadAchievementProgress(ManagedGameEntry game)
    {
        var unlockedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int total = 0;

        try
        {
            string? settingsDir = GameScannerService.FindExistingSettingsDir(game.GameDirectory, game.DetectedDlls);
            if (!string.IsNullOrEmpty(settingsDir))
            {
                string schemaPath = Path.Combine(settingsDir, "achievements.json");
                if (File.Exists(schemaPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(schemaPath));
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        total = doc.RootElement.GetArrayLength();
                }
            }

            string saveAchPath = Path.Combine(GetGameSaveDirectory(game), "achievements.json");
            if (File.Exists(saveAchPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(saveAchPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Object &&
                            prop.Value.TryGetProperty("earned", out var earnedEl) &&
                            earnedEl.ValueKind == JsonValueKind.True)
                        {
                            unlockedSet.Add(prop.Name);
                        }
                    }
                }
            }
        }
        catch { }

        if (total < unlockedSet.Count) total = unlockedSet.Count;
        return (unlockedSet.Count, total, unlockedSet);
    }

    public string BackupGameSavesToZip(ManagedGameEntry game, string destinationZipPath)
    {
        string saveDir = GetGameSaveDirectory(game);
        if (!Directory.Exists(saveDir))
            throw new DirectoryNotFoundException($"Save directory not found: {saveDir}");

        if (File.Exists(destinationZipPath))
            File.Delete(destinationZipPath);

        ZipFile.CreateFromDirectory(saveDir, destinationZipPath, CompressionLevel.Optimal, includeBaseDirectory: true);
        return destinationZipPath;
    }

    public static bool IsValidEpicId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.Length != 32) return false;
        foreach (char c in s)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    public static string GenerateRandomEpicIdHex()
    {
        byte[] buf = new byte[16];
        Random.Shared.NextBytes(buf);
        return Convert.ToHexString(buf).ToLowerInvariant();
    }

    public static string GenerateRandomSteamId64()
    {
        const long baseSteamId = 76561197960265728L;
        long randomAccountId = Random.Shared.Next(10000000, 999999999);
        return (baseSteamId + randomAccountId).ToString();
    }

    public string ExportAppConfigBackup(string destinationZipPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationZipPath)!);
        string tmpZip = destinationZipPath + ".tmp";
        if (File.Exists(tmpZip))
            File.Delete(tmpZip);

        using (var archive = ZipFile.Open(tmpZip, ZipArchiveMode.Create))
        {
            if (File.Exists(PreferencesFilePath))
                archive.CreateEntryFromFile(PreferencesFilePath, "preferences.json", CompressionLevel.Optimal);
            if (File.Exists(LibraryFilePath))
                archive.CreateEntryFromFile(LibraryFilePath, "library.json", CompressionLevel.Optimal);
        }

        File.Move(tmpZip, destinationZipPath, overwrite: true);
        return destinationZipPath;
    }

    public (bool PreferencesRestored, int GamesRestored) ImportAppConfigBackup(string sourceZipPath)
    {
        if (!File.Exists(sourceZipPath))
            throw new FileNotFoundException("Backup archive not found.", sourceZipPath);

        bool prefsOk = false;
        int gamesCount = 0;

        using var archive = ZipFile.OpenRead(sourceZipPath);
        var prefsEntry = archive.GetEntry("preferences.json");
        var libEntry = archive.GetEntry("library.json");

        if (prefsEntry == null && libEntry == null)
            throw new InvalidDataException("Archive does not contain Robin Hood preferences.json or library.json.");

        if (prefsEntry != null)
        {
            using var sr = new StreamReader(prefsEntry.Open(), Encoding.UTF8);
            string json = sr.ReadToEnd();
            var parsed = JsonSerializer.Deserialize<AppPreferences>(json)
                         ?? throw new InvalidDataException("preferences.json is invalid.");
            SavePreferences(parsed);
            prefsOk = true;
        }

        if (libEntry != null)
        {
            using var sr = new StreamReader(libEntry.Open(), Encoding.UTF8);
            string json = sr.ReadToEnd();
            var parsed = JsonSerializer.Deserialize<List<ManagedGameEntry>>(json)
                         ?? throw new InvalidDataException("library.json is invalid.");
            SaveLibrary(parsed);
            gamesCount = parsed.Count;
        }

        return (prefsOk, gamesCount);
    }
}
