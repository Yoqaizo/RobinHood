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

    /// <summary>
    /// SHA-256 of the content RobinHood last wrote to RelativePath. Lets Undo All tell RobinHood's
    /// own file apart from one a user or a game update changed later, which is then preserved.
    /// Absent in manifests written before 0.9.2.
    /// </summary>
    public string? WrittenSha256 { get; set; }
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

    /// <summary>Entries that could not be undone (locked file, unsafe path, ...). Kept in the manifest.</summary>
    public List<string> FailedEntries { get; } = new();

    /// <summary>Manifest entries ignored because their path pointed outside the game folder.</summary>
    public int RejectedUnsafeEntries { get; set; }

    /// <summary>Current files moved aside instead of being overwritten by a restore.</summary>
    public int PreservedUserFiles { get; set; }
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

    // Recursive search that includes hidden/system files (like SearchOption.AllDirectories) but never
    // descends through junctions or symbolic links, and skips folders it cannot read.
    private static readonly EnumerationOptions RecursiveNoReparse = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true
    };

    public bool HasManifestOrBackups(string gameDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            return false;

        if (File.Exists(GetManifestPath(gameDir)) || File.Exists(Path.Combine(gameDir, LegacyManifestFileName)))
            return true;

        try
        {
            return Directory.EnumerateFiles(gameDir, "*" + BackupSuffix, RecursiveNoReparse).Any() ||
                   Directory.EnumerateFiles(gameDir, "*" + LegacyBackupSuffix, RecursiveNoReparse).Any();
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
                stats.ReplacedCount = Directory.EnumerateFiles(gameDir, "*" + BackupSuffix, RecursiveNoReparse).Count() + Directory.EnumerateFiles(gameDir, "*" + LegacyBackupSuffix, RecursiveNoReparse).Count();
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
                {
                    // Never trust the file blindly: drop entries that are malformed or point outside
                    // the game folder (absolute paths, "..", drive letters). They are never replayed.
                    string root = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    loaded.Entries ??= new List<RollbackJournalEntry>();
                    loaded.Entries.RemoveAll(e => e == null || !Enum.IsDefined(e.Action) ||
                                                  !TryResolveInsideRoot(root, e.RelativePath, out _) ||
                                                  (!string.IsNullOrEmpty(e.BackupRelativePath) && !TryResolveInsideRoot(root, e.BackupRelativePath, out _)));
                    return loaded;
                }
            }
            catch
            {
                // Keep the unreadable journal as evidence instead of silently overwriting it later, but only
                // once per distinct content: this runs on every UI refresh while the file stays corrupt.
                try
                {
                    byte[] bad = File.ReadAllBytes(path);
                    string dir = Path.GetDirectoryName(path)!;
                    bool alreadyKept = Directory.EnumerateFiles(dir, Path.GetFileName(path) + ".corrupt-*.json")
                        .Any(f => new FileInfo(f).Length == bad.LongLength && File.ReadAllBytes(f).AsSpan().SequenceEqual(bad));
                    if (!alreadyKept)
                        File.Copy(path, path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + ".json", overwrite: false);
                }
                catch { }
            }
        }
        return new RollbackManifest();
    }

    /// <summary>
    /// Resolves a manifest-relative path inside <paramref name="fullRoot"/>. Rejects empty, rooted
    /// and drive-qualified values, any path that escapes the root, and the root itself.
    /// </summary>
    public static bool TryResolveInsideRoot(string fullRoot, string? relative, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(relative)) return false;
        if (Path.IsPathRooted(relative) || relative.Contains(':')) return false;
        try
        {
            string candidate = Path.GetFullPath(Path.Combine(fullRoot, relative));
            string rootNorm = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!IsPathInsideRoot(rootNorm, candidate) ||
                candidate.TrimEnd(Path.DirectorySeparatorChar).Equals(rootNorm, StringComparison.OrdinalIgnoreCase))
                return false;
            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when any folder between the root and the path is a junction or symlink.</summary>
    private static bool PassesThroughReparsePoint(string fullRoot, string fullPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(fullPath);
            string rootNorm = fullRoot.TrimEnd(Path.DirectorySeparatorChar);
            while (!string.IsNullOrEmpty(dir) && dir.Length > rootNorm.Length)
            {
                var di = new DirectoryInfo(dir);
                if (di.Exists && (di.Attributes & FileAttributes.ReparsePoint) != 0) return true;
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { return true; }
        return false;
    }

    private static bool SameContent(string a, string b)
    {
        try
        {
            var fa = new FileInfo(a); var fb = new FileInfo(b);
            if (!fa.Exists || !fb.Exists || fa.Length != fb.Length) return false;
            using var sa = fa.OpenRead(); using var sb = fb.OpenRead();
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] ha = sha.ComputeHash(sa);
            byte[] hb = sha.ComputeHash(sb);
            return ha.AsSpan().SequenceEqual(hb);
        }
        catch { return false; }
    }

    /// <summary>Moves a file aside with a timestamped suffix so it is never destroyed.</summary>
    private static string MoveAside(string fullPath, string tag)
    {
        string dest = $"{fullPath}.robinhood.{tag}-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        File.Move(fullPath, dest);
        return dest;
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
            // Record the directory BEFORE creating it (write-ahead), so a crash can never leave an
            // untracked folder behind.
            if (IsPathInsideRoot(fullRoot, dir) && !dir.Equals(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                string relAhead = NormalizeRelPath(Path.GetRelativePath(fullRoot, dir));
                if (!manifest.Entries.Any(e => e.Action == RollbackActionType.CreatedDirectory &&
                                               e.RelativePath.Equals(relAhead, StringComparison.OrdinalIgnoreCase)))
                {
                    manifest.Entries.Add(new RollbackJournalEntry
                    {
                        RelativePath = relAhead,
                        Action = RollbackActionType.CreatedDirectory,
                        TimestampUtc = DateTime.UtcNow
                    });
                    SaveManifest(gameDir, manifest);
                }
            }
            Directory.CreateDirectory(dir);
        }
    }

    public string PrepareFileForWrite(string gameDir, RollbackManifest manifest, string targetFilePath, Action<string>? log = null)
    {
        string fullRoot = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullTarget = Path.GetFullPath(targetFilePath);
        if (!IsPathInsideRoot(fullRoot, fullTarget))
            throw new InvalidOperationException($"Refusing to write outside the game folder: {fullTarget}");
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
            {
                existingEntry.Action = RollbackActionType.ReplacedFile;
                SaveManifest(gameDir, manifest);
            }

            if (!string.IsNullOrEmpty(existingEntry.BackupRelativePath) &&
                TryResolveInsideRoot(fullRoot, existingEntry.BackupRelativePath, out string existingBackup) &&
                File.Exists(existingBackup))
                return existingBackup;
            return fullTarget;
        }

        if (File.Exists(fullTarget))
        {
            string backupFull = fullTarget + BackupSuffix;
            string backupRel = NormalizeRelPath(Path.GetRelativePath(fullRoot, backupFull));

            if (!File.Exists(backupFull))
            {
                // Copy, not move: the original stays in place until the new content atomically
                // replaces it, so a failed write can never leave the target missing.
                File.Copy(fullTarget, backupFull);
                log?.Invoke($"  -> Backed up original: {Path.GetFileName(fullTarget)} -> {Path.GetFileName(backupFull)}");
            }
            else
            {
                // An untracked backup already exists (an earlier, unjournaled patch). Keep it as the
                // restore source, but if the current file differs (for example a game update put a
                // new genuine DLL here), move the current file aside instead of destroying it.
                if (!SameContent(fullTarget, backupFull))
                {
                    string aside = MoveAside(fullTarget, "superseded");
                    log?.Invoke($"  -> Kept the current {Path.GetFileName(fullTarget)} as {Path.GetFileName(aside)} (it differs from the existing backup).");
                }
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
        ReplaceAtomically(targetFilePath, tmp => File.Copy(sourcePath, tmp, overwrite: true));
        RecordWrittenHash(gameDir, manifest, targetFilePath);
        return backupOrTarget;
    }

    public void WriteAllTextTracked(string gameDir, RollbackManifest manifest, string targetFilePath, string content, Encoding encoding, Action<string>? log = null)
    {
        PrepareFileForWrite(gameDir, manifest, targetFilePath, log);
        ReplaceAtomically(targetFilePath, tmp => File.WriteAllText(tmp, content, encoding));
        RecordWrittenHash(gameDir, manifest, targetFilePath);
    }

    public void WriteAllLinesTracked(string gameDir, RollbackManifest manifest, string targetFilePath, IEnumerable<string> lines, Encoding encoding, Action<string>? log = null)
    {
        PrepareFileForWrite(gameDir, manifest, targetFilePath, log);
        ReplaceAtomically(targetFilePath, tmp => File.WriteAllLines(tmp, lines, encoding));
        RecordWrittenHash(gameDir, manifest, targetFilePath);
    }

    /// <summary>Writes a sibling temp file, then renames it over the target in one step.</summary>
    private static void ReplaceAtomically(string targetFilePath, Action<string> writeTemp)
    {
        string tmp = targetFilePath + "." + Guid.NewGuid().ToString("N")[..8] + ".rh.tmp";
        try
        {
            writeTemp(tmp);
            File.Move(tmp, targetFilePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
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
        {
            File.Move(fullTarget, backupFull);
        }
        else if (SameContent(fullTarget, backupFull))
        {
            File.Delete(fullTarget); // identical copy already archived
        }
        else
        {
            // A different backup already exists: keep both rather than lose the current file.
            string aside = MoveAside(fullTarget, "superseded");
            log?.Invoke($"  -> Kept {Path.GetFileName(fullTarget)} as {Path.GetFileName(aside)} (an older backup already exists).");
        }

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

    /// <summary>Records the hash of what RobinHood just wrote, so Undo All can detect later edits.</summary>
    private void RecordWrittenHash(string gameDir, RollbackManifest manifest, string targetFilePath)
    {
        try
        {
            string fullRoot = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string rel = NormalizeRelPath(Path.GetRelativePath(fullRoot, Path.GetFullPath(targetFilePath)));
            var entry = manifest.Entries.FirstOrDefault(e =>
                e.Action != RollbackActionType.CreatedDirectory &&
                e.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return;
            entry.WrittenSha256 = HashFile(targetFilePath);
            SaveManifest(gameDir, manifest);
        }
        catch { }
    }

    private static string? HashFile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var sha = System.Security.Cryptography.SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
        }
        catch { return null; }
    }

    /// <summary>
    /// True when the file on disk is (as far as we can tell) still what RobinHood wrote. Entries from
    /// before 0.9.2 have no hash and are treated as RobinHood's, preserving the old behaviour.
    /// </summary>
    private static bool IsStillRobinHoodContent(RollbackJournalEntry entry, string fullPath)
    {
        if (string.IsNullOrEmpty(entry.WrittenSha256)) return true;
        string? actual = HashFile(fullPath);
        return actual == null || string.Equals(actual, entry.WrittenSha256, StringComparison.OrdinalIgnoreCase);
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
        var failed = new List<RollbackJournalEntry>();

        log("--------------------------------------------------");
        log($"[ROLLBACK] Reverting all Robin Hood changes in: {fullRoot}");

        // Every manifest path is re-validated here even though LoadOrCreateManifest filtered them:
        // a path that escapes the game folder, or crosses a junction/symlink, is never acted on.
        bool Resolve(RollbackJournalEntry e, string? rel, out string full)
        {
            if (TryResolveInsideRoot(fullRoot, rel, out full) && !PassesThroughReparsePoint(fullRoot, full))
                return true;
            summary.RejectedUnsafeEntries++;
            log($"  [REJECTED] Unsafe journal path ignored: {rel}");
            return false;
        }

        // Step 1: Delete every file newly created by Robin Hood (preserve it if it was edited since)
        foreach (var entry in manifest.Entries.Where(e => e.Action == RollbackActionType.CreatedFile).ToList())
        {
            if (!Resolve(entry, entry.RelativePath, out string fullPath)) continue;
            try
            {
                if (!File.Exists(fullPath)) continue;
                if (IsStillRobinHoodContent(entry, fullPath))
                {
                    File.Delete(fullPath);
                    summary.DeletedCreatedFiles++;
                    log($"  [REMOVED] Added file: {entry.RelativePath}");
                }
                else
                {
                    string aside = MoveAside(fullPath, "user-modified");
                    summary.PreservedUserFiles++;
                    log($"  [KEPT] {entry.RelativePath} was edited after patching; saved as {Path.GetFileName(aside)}");
                }
            }
            catch (Exception ex)
            {
                failed.Add(entry);
                summary.FailedEntries.Add(entry.RelativePath);
                log($"  [FAILED] {entry.RelativePath}: {ex.Message}");
            }
        }

        // Step 2: Restore every replaced or deleted original file from its backup
        foreach (var entry in manifest.Entries.Where(e => e.Action == RollbackActionType.ReplacedFile || e.Action == RollbackActionType.DeletedFile).ToList())
        {
            if (!Resolve(entry, entry.RelativePath, out string targetFull)) continue;
            string backupRel = !string.IsNullOrEmpty(entry.BackupRelativePath)
                ? entry.BackupRelativePath
                : NormalizeRelPath(Path.GetRelativePath(fullRoot, targetFull + BackupSuffix));
            if (!Resolve(entry, backupRel, out string backupFull)) continue;

            // A backup is only ever restored onto the file it was taken from.
            if (!backupFull.Equals(targetFull + BackupSuffix, StringComparison.OrdinalIgnoreCase) &&
                !backupFull.Equals(targetFull + LegacyBackupSuffix, StringComparison.OrdinalIgnoreCase))
            {
                summary.RejectedUnsafeEntries++;
                log($"  [REJECTED] Backup {backupRel} does not belong to {entry.RelativePath}");
                continue;
            }

            try
            {
                if (!File.Exists(backupFull)) continue;
                string? parent = Path.GetDirectoryName(targetFull);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                if (File.Exists(targetFull) && !IsStillRobinHoodContent(entry, targetFull) && !SameContent(targetFull, backupFull))
                {
                    string aside = MoveAside(targetFull, "user-modified");
                    summary.PreservedUserFiles++;
                    log($"  [KEPT] {entry.RelativePath} changed after patching; saved as {Path.GetFileName(aside)}");
                }

                File.Move(backupFull, targetFull, overwrite: true);
                summary.RestoredFiles++;
                log($"  [RESTORED] {Path.GetFileName(backupFull)} -> {entry.RelativePath}");
            }
            catch (Exception ex)
            {
                failed.Add(entry);
                summary.FailedEntries.Add(entry.RelativePath);
                log($"  [FAILED] {entry.RelativePath}: {ex.Message}");
            }
        }

        var walk = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        // Step 3: Sweep for orphaned backups (journal lost). Never overwrite a different current file.
        foreach (string suffix in new[] { BackupSuffix, LegacyBackupSuffix })
        {
            IEnumerable<string> orphans;
            try { orphans = Directory.EnumerateFiles(fullRoot, "*" + suffix, walk).ToList(); }
            catch { continue; }
            foreach (var backupFull in orphans)
            {
                string targetFull = backupFull.Substring(0, backupFull.Length - suffix.Length);
                try
                {
                    if (File.Exists(targetFull) && !SameContent(targetFull, backupFull) &&
                        !GameScannerService.LooksLikeGbeBinary(targetFull))
                    {
                        string aside = MoveAside(targetFull, "rollback-replaced");
                        summary.PreservedUserFiles++;
                        log($"  [KEPT] Current {Path.GetFileName(targetFull)} saved as {Path.GetFileName(aside)}");
                    }
                    File.Move(backupFull, targetFull, overwrite: true);
                    summary.RestoredFiles++;
                    log($"  [RESTORED-ORPHAN] {Path.GetFileName(backupFull)} -> {Path.GetRelativePath(fullRoot, targetFull)}");
                }
                catch (Exception ex)
                {
                    summary.FailedEntries.Add(Path.GetRelativePath(fullRoot, backupFull));
                    log($"  [FAILED] {Path.GetRelativePath(fullRoot, backupFull)}: {ex.Message}");
                }
            }
        }

        // Step 4: Backward compatibility for legacy .aiongbe_backup folders
        IEnumerable<string> legacyDirs;
        try { legacyDirs = Directory.EnumerateDirectories(fullRoot, GameScannerService.BackupFolderName, walk).ToList(); }
        catch { legacyDirs = Array.Empty<string>(); }
        foreach (var legacyDir in legacyDirs)
        {
            string? parentDir = Path.GetDirectoryName(legacyDir);
            if (string.IsNullOrEmpty(parentDir)) continue;
            foreach (var backupFile in Directory.GetFiles(legacyDir))
            {
                string dest = Path.Combine(parentDir, Path.GetFileName(backupFile));
                try
                {
                    if (File.Exists(dest) && !SameContent(dest, backupFile) && !GameScannerService.LooksLikeGbeBinary(dest))
                    {
                        MoveAside(dest, "rollback-replaced");
                        summary.PreservedUserFiles++;
                    }
                    File.Move(backupFile, dest, overwrite: true);
                    summary.RestoredFiles++;
                    log($"  [RESTORED-LEGACY] {Path.GetFileName(backupFile)}");
                }
                catch (Exception ex)
                {
                    summary.FailedEntries.Add(Path.GetRelativePath(fullRoot, backupFile));
                    log($"  [FAILED] {Path.GetFileName(backupFile)}: {ex.Message}");
                }
            }
            try
            {
                if (!Directory.EnumerateFileSystemEntries(legacyDir).Any())
                {
                    Directory.Delete(legacyDir);
                    summary.RemovedDirectories++;
                }
            }
            catch { }
        }

        // Step 5: Remove empty directories created by Robin Hood (deepest first)
        foreach (var dirEntry in manifest.Entries
            .Where(e => e.Action == RollbackActionType.CreatedDirectory)
            .OrderByDescending(e => e.RelativePath.Length)
            .ToList())
        {
            if (!Resolve(dirEntry, dirEntry.RelativePath, out string fullDir)) continue;
            try
            {
                if (!Directory.Exists(fullDir)) continue;
                if ((new DirectoryInfo(fullDir).Attributes & FileAttributes.ReparsePoint) != 0) continue;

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
            catch (Exception ex)
            {
                log($"  [FAILED] {dirEntry.RelativePath}: {ex.Message}");
            }
        }

        // Step 6: Clear the journal, or keep only what still needs undoing so Undo All can retry.
        if (failed.Count > 0)
        {
            var remaining = new RollbackManifest { Entries = failed };
            remaining.Entries.AddRange(manifest.Entries.Where(e => e.Action == RollbackActionType.CreatedDirectory));
            SaveManifest(fullRoot, remaining);
            log($"[WARN] {failed.Count} change(s) could not be undone (file in use?). Close the game and run Undo All again.");
        }
        else
        {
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
        }

        if (summary.PreservedUserFiles > 0)
            log($"[INFO] {summary.PreservedUserFiles} file(s) changed after patching were kept with a .robinhood.* suffix instead of being overwritten.");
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
