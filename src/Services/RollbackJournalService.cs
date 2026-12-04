using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace RobinHood.Services;

public enum RollbackActionType
{
    ReplacedFile = 0,
    CreatedFile = 1,
    CreatedDirectory = 2,
    DeletedFile = 3
}

public class RollbackJournalEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public string BackupRelativePath { get; set; } = string.Empty;
    public RollbackActionType Action { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
}

public class RollbackManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string AppVersion { get; set; } = App.AppVersion;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public List<RollbackJournalEntry> Entries { get; set; } = new();
}

public class RollbackSummary
{
    public int RestoredFiles { get; set; }
    public int DeletedCreatedFiles { get; set; }
    public int RemovedDirectories { get; set; }
    public int SkippedNonEmptyDirectories { get; set; }
    public int TotalActions => RestoredFiles + DeletedCreatedFiles + RemovedDirectories;
}

public class JournalStats
{
    public int ReplacedCount { get; set; }
    public int CreatedFilesCount { get; set; }
    public int CreatedDirsCount { get; set; }
    public bool HasAnyChanges => ReplacedCount > 0 || CreatedFilesCount > 0 || CreatedDirsCount > 0;
}

public class RollbackJournalService
{
    public const string BackupSuffix = ".robinhood.backup";
    public const string LegacyBackupSuffix = ".aiongbe.backup";
    public const string ManifestFileName = ".robinhood_manifest.json";
    public const string LegacyManifestFileName = ".aiongbe_manifest.json";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public string GetManifestPath(string gameDir) => Path.Combine(gameDir, ManifestFileName);

    public bool HasManifestOrBackups(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return false;

        if (File.Exists(GetManifestPath(gameDir)) || File.Exists(Path.Combine(gameDir, LegacyManifestFileName)))
            return true;

        try
        {
            return Directory.EnumerateFiles(gameDir, "*" + BackupSuffix, SearchOption.AllDirectories).Any() ||
                   Directory.EnumerateFiles(gameDir, "*" + LegacyBackupSuffix, SearchOption.AllDirectories).Any();
        }
        catch { return false; }
    }

    public JournalStats GetStats(string gameDir)
    {
        var stats = new JournalStats();
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return stats;

        var manifest = LoadOrCreateManifest(gameDir);
        foreach (var e in manifest.Entries)
        {
            if (e.Action == RollbackActionType.ReplacedFile || e.Action == RollbackActionType.DeletedFile)
                stats.ReplacedCount++;
            else if (e.Action == RollbackActionType.CreatedFile)
                stats.CreatedFilesCount++;
            else if (e.Action == RollbackActionType.CreatedDirectory)
                stats.CreatedDirsCount++;
        }

        if (!stats.HasAnyChanges)
        {
            try
            {
                stats.ReplacedCount = Directory.EnumerateFiles(gameDir, "*" + BackupSuffix, SearchOption.AllDirectories).Count() + Directory.EnumerateFiles(gameDir, "*" + LegacyBackupSuffix, SearchOption.AllDirectories).Count();
            }
            catch { }
        }

        return stats;
    }

    public RollbackManifest LoadOrCreateManifest(string gameDir)
    {
        string path = GetManifestPath(gameDir);
        if (!File.Exists(path))
        {
            string legacyPath = Path.Combine(gameDir, LegacyManifestFileName);
            if (File.Exists(legacyPath)) path = legacyPath;
        }
        if (File.Exists(path))
        {
            try
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<RollbackManifest>(json);
                if (loaded != null)
                    return loaded;
            }
            catch { }
        }
        return new RollbackManifest();
    }

    public void SaveManifest(string gameDir, RollbackManifest manifest)
    {
        manifest.UpdatedUtc = DateTime.UtcNow;
        string path = GetManifestPath(gameDir);
        string tmpPath = path + ".tmp";
        File.WriteAllText(tmpPath, JsonSerializer.Serialize(manifest, JsonOpts), new UTF8Encoding(false));
        File.Move(tmpPath, path, overwrite: true);
    }

    public void EnsureDirectoryTracked(string gameDir, RollbackManifest manifest, string targetDir)
    {
        string fullRoot = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullTarget = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (Directory.Exists(fullTarget))
            return;

        var toCreate = new Stack<string>();
        string? cursor = fullTarget;
        while (!string.IsNullOrEmpty(cursor) && !Directory.Exists(cursor))
        {
            toCreate.Push(cursor);
            if (cursor.Equals(fullRoot, StringComparison.OrdinalIgnoreCase))
                break;
            cursor = Path.GetDirectoryName(cursor);
        }

        while (toCreate.Count > 0)
        {
            string dir = toCreate.Pop();
            Directory.CreateDirectory(dir);

            if (IsPathInsideRoot(fullRoot, dir) && !dir.Equals(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                string rel = NormalizeRelPath(Path.GetRelativePath(fullRoot, dir));
                if (!manifest.Entries.Any(e => e.Action == RollbackActionType.CreatedDirectory &&
                                               e.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase)))
                {
                    manifest.Entries.Add(new RollbackJournalEntry
                    {
                        RelativePath = rel,
                        Action = RollbackActionType.CreatedDirectory,
                        TimestampUtc = DateTime.UtcNow
                    });
                }
            }
        }
    }

    public string PrepareFileForWrite(string gameDir, RollbackManifest manifest, string targetFilePath, Action<string>? log = null)
    {
        string fullRoot = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullTarget = Path.GetFullPath(targetFilePath);
        string? parentDir = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(parentDir))
            EnsureDirectoryTracked(gameDir, manifest, parentDir);

        string rel = NormalizeRelPath(Path.GetRelativePath(fullRoot, fullTarget));
        var existingEntry = manifest.Entries.FirstOrDefault(e =>
            e.Action != RollbackActionType.CreatedDirectory &&
            e.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase));

        if (existingEntry != null)
        {
            if (existingEntry.Action == RollbackActionType.DeletedFile)
                existingEntry.Action = RollbackActionType.ReplacedFile;

            if (!string.IsNullOrEmpty(existingEntry.BackupRelativePath))
            {
                string existingBackup = Path.Combine(fullRoot, existingEntry.BackupRelativePath);
                if (File.Exists(existingBackup))
                    return existingBackup;
            }
            return fullTarget;
        }

        if (File.Exists(fullTarget))
        {
            string backupFull = fullTarget + BackupSuffix;
            string backupRel = NormalizeRelPath(Path.GetRelativePath(fullRoot, backupFull));

            if (!File.Exists(backupFull))
            {
                File.Move(fullTarget, backupFull);
                log?.Invoke($"  -> Backed up original: {Path.GetFileName(fullTarget)} -> {Path.GetFileName(backupFull)}");
            }
            else
            {
                log?.Invoke($"  -> Preserved existing backup: {Path.GetFileName(backupFull)}");
            }

            manifest.Entries.Add(new RollbackJournalEntry
            {
                RelativePath = rel,
                BackupRelativePath = backupRel,
                Action = RollbackActionType.ReplacedFile,
                TimestampUtc = DateTime.UtcNow
            });
            SaveManifest(gameDir, manifest);
            return backupFull;
        }

        manifest.Entries.Add(new RollbackJournalEntry
        {
            RelativePath = rel,
            Action = RollbackActionType.CreatedFile,
            TimestampUtc = DateTime.UtcNow
        });
        SaveManifest(gameDir, manifest);
        return fullTarget;
    }

    public string CopyFileTracked(string gameDir, RollbackManifest manifest, string sourcePath, string targetFilePath, Action<string>? log = null)
    {
        string backupOrTarget = PrepareFileForWrite(gameDir, manifest, targetFilePath, log);
        File.Copy(sourcePath, targetFilePath, overwrite: true);
        return backupOrTarget;
    }

    public void WriteAllTextTracked(string gameDir, RollbackManifest manifest, string targetFilePath, string content, Encoding encoding, Action<string>? log = null)
    {
        PrepareFileForWrite(gameDir, manifest, targetFilePath, log);
        File.WriteAllText(targetFilePath, content, encoding);
    }

    public void WriteAllLinesTracked(string gameDir, RollbackManifest manifest, string targetFilePath, IEnumerable<string> lines, Encoding encoding, Action<string>? log = null)
    {
        PrepareFileForWrite(gameDir, manifest, targetFilePath, log);
        File.WriteAllLines(targetFilePath, lines, encoding);
    }

    public void DeleteFileTracked(string gameDir, RollbackManifest manifest, string targetFilePath, Action<string>? log = null)
    {
        string fullRoot = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullTarget = Path.GetFullPath(targetFilePath);
        if (!File.Exists(fullTarget))
            return;

        string rel = NormalizeRelPath(Path.GetRelativePath(fullRoot, fullTarget));
        var existingEntry = manifest.Entries.FirstOrDefault(e =>
            e.Action != RollbackActionType.CreatedDirectory &&
            e.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase));

        if (existingEntry != null)
        {
            if (existingEntry.Action == RollbackActionType.CreatedFile)
            {
                File.Delete(fullTarget);
                manifest.Entries.Remove(existingEntry);
                SaveManifest(gameDir, manifest);
                return;
            }
            if (existingEntry.Action == RollbackActionType.ReplacedFile)
            {
                File.Delete(fullTarget);
                existingEntry.Action = RollbackActionType.DeletedFile;
                SaveManifest(gameDir, manifest);
                return;
            }
        }

        string backupFull = fullTarget + BackupSuffix;
        string backupRel = NormalizeRelPath(Path.GetRelativePath(fullRoot, backupFull));
        if (!File.Exists(backupFull))
            File.Move(fullTarget, backupFull);
        else
            File.Delete(fullTarget);

        manifest.Entries.Add(new RollbackJournalEntry
        {
            RelativePath = rel,
            BackupRelativePath = backupRel,
            Action = RollbackActionType.DeletedFile,
            TimestampUtc = DateTime.UtcNow
        });
        SaveManifest(gameDir, manifest);
        log?.Invoke($"  -> Safely archived removed file: {Path.GetFileName(fullTarget)} -> {Path.GetFileName(backupFull)}");
    }

    public RollbackSummary RollbackAllChangesSync(string gameDir, Action<string> log)
    {
        var summary = new RollbackSummary();
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return summary;

        string fullRoot = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string manifestPath = GetManifestPath(fullRoot);
        bool hadManifest = File.Exists(manifestPath);
        var manifest = LoadOrCreateManifest(fullRoot);

        log("--------------------------------------------------");
        log($"[ROLLBACK] Reverting all Robin Hood changes in: {fullRoot}");

        // Step 1: Delete every file newly created by Robin Hood
        foreach (var entry in manifest.Entries.Where(e => e.Action == RollbackActionType.CreatedFile).ToList())
        {
            string fullPath = Path.Combine(fullRoot, entry.RelativePath);
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
                summary.DeletedCreatedFiles++;
                log($"  [REMOVED] Added file: {entry.RelativePath}");
            }
        }

        // Step 2: Restore every replaced or deleted original file from *.aiongbe.backup
        foreach (var entry in manifest.Entries.Where(e => e.Action == RollbackActionType.ReplacedFile || e.Action == RollbackActionType.DeletedFile).ToList())
        {
            string targetFull = Path.Combine(fullRoot, entry.RelativePath);
            string backupFull = !string.IsNullOrEmpty(entry.BackupRelativePath)
                ? Path.Combine(fullRoot, entry.BackupRelativePath)
                : targetFull + BackupSuffix;

            if (File.Exists(backupFull))
            {
                string? parent = Path.GetDirectoryName(targetFull);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                File.Move(backupFull, targetFull, overwrite: true);
                summary.RestoredFiles++;
                log($"  [RESTORED] {Path.GetFileName(backupFull)} -> {entry.RelativePath}");
            }
        }

        // Step 3: Sweep for any orphaned *.aiongbe.backup files
        try
        {
            foreach (string suffix in new[] { BackupSuffix, LegacyBackupSuffix })
            {
                foreach (var backupFull in Directory.GetFiles(fullRoot, "*" + suffix, SearchOption.AllDirectories))
                {
                    string targetFull = backupFull.Substring(0, backupFull.Length - suffix.Length);
                    File.Move(backupFull, targetFull, overwrite: true);
                    summary.RestoredFiles++;
                    log($"  [RESTORED-ORPHAN] {Path.GetFileName(backupFull)} -> {Path.GetRelativePath(fullRoot, targetFull)}");
                }
            }
        }
        catch { }

        // Step 4: Backward compatibility for legacy .aiongbe_backup folders
        try
        {
            foreach (var legacyDir in Directory.GetDirectories(fullRoot, GameScannerService.BackupFolderName, SearchOption.AllDirectories))
            {
                string? parentDir = Path.GetDirectoryName(legacyDir);
                if (string.IsNullOrEmpty(parentDir)) continue;

                foreach (var backupFile in Directory.GetFiles(legacyDir))
                {
                    string dest = Path.Combine(parentDir, Path.GetFileName(backupFile));
                    File.Move(backupFile, dest, overwrite: true);
                    summary.RestoredFiles++;
                    log($"  [RESTORED-LEGACY] {Path.GetFileName(backupFile)}");
                }

                if (!Directory.EnumerateFileSystemEntries(legacyDir).Any())
                {
                    Directory.Delete(legacyDir);
                    summary.RemovedDirectories++;
                }
            }
        }
        catch { }

        // Step 5: Remove empty directories created by Robin Hood (deepest first)
        foreach (var dirEntry in manifest.Entries
            .Where(e => e.Action == RollbackActionType.CreatedDirectory)
            .OrderByDescending(e => e.RelativePath.Length)
            .ToList())
        {
            string fullDir = Path.Combine(fullRoot, dirEntry.RelativePath);
            if (!Directory.Exists(fullDir))
                continue;

            if (!Directory.EnumerateFileSystemEntries(fullDir).Any())
            {
                Directory.Delete(fullDir);
                summary.RemovedDirectories++;
                log($"  [REMOVED DIR] {dirEntry.RelativePath}");
            }
            else
            {
                summary.SkippedNonEmptyDirectories++;
                log($"  [KEPT DIR] {dirEntry.RelativePath} (contains user files)");
            }
        }

        // Step 6: Remove manifest file
        if (hadManifest && File.Exists(manifestPath))
        {
            File.Delete(manifestPath);
            log($"  [CLEAN] Removed {ManifestFileName}");
        }
        string legacyManifestPath = Path.Combine(fullRoot, LegacyManifestFileName);
        if (File.Exists(legacyManifestPath))
        {
            File.Delete(legacyManifestPath);
            log($"  [CLEAN] Removed {LegacyManifestFileName}");
        }

        log(summary.TotalActions > 0
            ? $"[SUCCESS] Rollback complete! Restored: {summary.RestoredFiles}, Removed files: {summary.DeletedCreatedFiles}, Removed folders: {summary.RemovedDirectories}."
            : "[INFO] No tracked changes or .aiongbe.backup files were found.");

        return summary;
    }

    public Task<RollbackSummary> RollbackAllChangesAsync(string gameDir, Action<string> log)
    {
        return Task.Run(() => RollbackAllChangesSync(gameDir, log));
    }

    private static bool IsPathInsideRoot(string fullRoot, string candidatePath)
    {
        string normalizedRoot = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string normalizedCand = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return normalizedCand.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeRelPath(string rel)
    {
        return rel.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
    }
}
