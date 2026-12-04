using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using RobinHood.Models;

namespace RobinHood.Services;

/// <summary>
/// Zero-config built-in Detanup01/gbe_fork engine.
/// The complete trimmed Windows runtime ships embedded inside RobinHood.exe as
/// "RobinHood.Assets.BuiltInEngine.zip" — exactly like the built-in EpicFix payload — so the app is
/// 100% offline-ready with nothing to download, import or manage.
/// The payload is fingerprinted with SHA-256 and lazily unpacked to
/// %LocalAppData%\RobinHood\BuiltIn\Engine\&lt;hash8&gt;\ on first real use, then verified and
/// transparently self-healed on every subsequent request.
/// </summary>
public class BuiltInEngineService
{
    public const string EmbeddedEngineResourceName = "RobinHood.Assets.BuiltInEngine.zip";

    /// <summary>Every file the trimmed payload is expected to place on disk, in payload-relative form.</summary>
    public static readonly string[] RequiredFiles =
    {
        "experimental/x64/steam_api64.dll",
        "experimental/x64/steamclient64.dll",
        "experimental/x86/steam_api.dll",
        "experimental/x86/steamclient.dll",
        "regular/x64/steam_api64.dll",
        "regular/x86/steam_api.dll",
        "steamclient/steamclient64.dll",
        "steamclient/steamclient.dll",
        "steamclient/GameOverlayRenderer64.dll",
        "steamclient/GameOverlayRenderer.dll",
        "steamclient/steamclient_loader_x64.exe",
        "steamclient/steamclient_loader_x32.exe",
        "steamclient/extra_dlls/steamclient_extra_x64.dll",
        "steamclient/extra_dlls/steamclient_extra_x86.dll",
        "steam_old_lib/Steam.dll",
        "tools/lobby_connect/lobby_connect_x64.exe",
        "tools/lobby_connect/lobby_connect_x86.exe",
        "sounds/overlay_achievement_notification.wav",
        "sounds/overlay_friend_notification.wav"
    };

    /// <summary>The steam_api binaries the patcher can never work without.</summary>
    private static readonly string[] CriticalFiles =
    {
        "experimental/x64/steam_api64.dll",
        "experimental/x86/steam_api.dll",
        "regular/x64/steam_api64.dll",
        "regular/x86/steam_api.dll"
    };

    private readonly SemaphoreSlim _prepareGate = new(1, 1);
    private readonly object _fingerprintLock = new();
    private string? _fingerprint;
    private InstalledCoreInfo? _ready;

    /// <summary>%LocalAppData%\RobinHood\BuiltIn\Engine — parent of every fingerprinted engine folder.</summary>
    public string EngineRootDirectory { get; }

    public BuiltInEngineService()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RobinHood", "BuiltIn", "Engine"))
    {
    }

    public BuiltInEngineService(string engineRootDirectory)
    {
        EngineRootDirectory = engineRootDirectory;
    }

    /// <summary>Short SHA-256 fingerprint of the embedded payload — the engine folder name.</summary>
    public string Fingerprint
    {
        get
        {
            lock (_fingerprintLock)
                return _fingerprint ??= ComputeEmbeddedFingerprint();
        }
    }

    /// <summary>Stable version tag persisted into library.json as ManagedGameEntry.CoreVersionUsed.</summary>
    public string VersionTag => $"builtin-{Fingerprint}";

    /// <summary>Absolute folder the current embedded payload unpacks to.</summary>
    public string EngineDirectory => Path.Combine(EngineRootDirectory, Fingerprint);

    /// <summary>
    /// Returns the engine already present on disk without ever unpacking anything.
    /// Used by cheap background paths that must stay free of a first-run extraction cost.
    /// </summary>
    public InstalledCoreInfo? TryPeekReadyEngine()
    {
        var cached = _ready;
        if (cached != null && GetMissingFiles(cached.InstallDirectory).Count == 0)
            return cached;

        try
        {
            string dir = EngineDirectory;
            if (!Directory.Exists(dir) || GetMissingFiles(dir).Count > 0)
                return null;

            var indexed = IndexEngineDirectory(dir, VersionTag);
            if (!indexed.IsValid)
                return null;

            _ready = indexed;
            return indexed;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Guarantees a ready-to-use engine on disk and returns it, unpacking lazily on first use and
    /// transparently self-healing any missing or truncated binary afterwards.
    /// </summary>
    public async Task<InstalledCoreInfo> EnsureEngineReadyAsync(Action<string>? log = null, CancellationToken ct = default)
    {
        await _prepareGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => PrepareEngineCore(log, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _prepareGate.Release();
        }
    }

    /// <summary>Synchronous counterpart of <see cref="EnsureEngineReadyAsync"/> for off-thread callers.</summary>
    public InstalledCoreInfo EnsureEngineReady(Action<string>? log = null, CancellationToken ct = default)
    {
        _prepareGate.Wait(ct);
        try
        {
            return PrepareEngineCore(log, ct);
        }
        finally
        {
            _prepareGate.Release();
        }
    }

    private InstalledCoreInfo PrepareEngineCore(Action<string>? log, CancellationToken ct)
    {
        string dir = EngineDirectory;

        var cached = _ready;
        if (cached != null &&
            string.Equals(cached.InstallDirectory, dir, StringComparison.OrdinalIgnoreCase) &&
            GetMissingFiles(dir).Count == 0)
        {
            return cached;
        }

        Directory.CreateDirectory(dir);

        var missing = GetMissingFiles(dir);
        bool firstRun = missing.Count == RequiredFiles.Length;

        if (missing.Count > 0)
        {
            log?.Invoke(firstRun
                ? "[ENGINE] Preparing the built-in GBE Fork engine for first use..."
                : $"[ENGINE] Restoring {missing.Count} missing built-in engine file(s)...");

            ExtractEmbeddedPayload(dir, ct, log);
            CleanupStaleEngineFolders(log);

            missing = GetMissingFiles(dir);
            if (missing.Count > 0)
            {
                // Second pass: a transient antivirus scan or file lock can swallow a single write.
                ExtractEmbeddedPayload(dir, ct, log);
                missing = GetMissingFiles(dir);
            }
        }

        if (missing.Count > 0)
            ReportBlockedFiles(dir, missing, log);

        if (CriticalFiles.Any(f => missing.Contains(f, StringComparer.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "The built-in engine binaries could not be written to disk. Windows Defender or another " +
                "antivirus is most likely locking or quarantining them." +
                Environment.NewLine + Environment.NewLine +
                "Engine folder:" + Environment.NewLine + dir);
        }

        var info = IndexEngineDirectory(dir, VersionTag);
        if (!info.IsValid)
        {
            throw new InvalidOperationException(
                "The built-in engine unpacked without usable steam_api binaries." +
                Environment.NewLine + Environment.NewLine +
                "Engine folder:" + Environment.NewLine + dir);
        }

        if (_ready == null || !string.Equals(_ready.InstallDirectory, dir, StringComparison.OrdinalIgnoreCase))
            log?.Invoke($"[ENGINE] Built-in GBE Fork engine ready: {VersionTag}");

        _ready = info;
        return info;
    }

    /// <summary>Payload-relative paths that are absent or empty inside the given engine folder.</summary>
    public List<string> GetMissingFiles(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return RequiredFiles.ToList();

        var missing = new List<string>();
        foreach (var rel in RequiredFiles)
        {
            try
            {
                var fi = new FileInfo(Path.Combine(directory, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!fi.Exists || fi.Length == 0)
                    missing.Add(rel);
            }
            catch
            {
                missing.Add(rel);
            }
        }

        return missing;
    }

    private void ExtractEmbeddedPayload(string targetDir, CancellationToken ct, Action<string>? log)
    {
        using var payload = OpenEmbeddedPayload();
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read);

        string fullRoot = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            // Explicit Zip-Slip / path traversal protection
            string candidate = Path.GetFullPath(Path.Combine(
                targetDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                continue;

            var existing = new FileInfo(candidate);
            if (existing.Exists && existing.Length == entry.Length)
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(candidate)!);

            string tmp = candidate + ".tmp";
            try
            {
                using (var src = entry.Open())
                using (var dst = File.Create(tmp))
                {
                    src.CopyTo(dst);
                }
                File.Move(tmp, candidate, overwrite: true);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[ENGINE] Could not write {entry.FullName}: {ex.Message}");
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private static void ReportBlockedFiles(string directory, List<string> missing, Action<string>? log)
    {
        if (log == null) return;

        log($"[ENGINE] {missing.Count} built-in engine file(s) are still missing after unpacking — antivirus interference is the likely cause.");
        foreach (var rel in missing.Take(6))
            log($"[ENGINE]   missing: {rel}");
        if (missing.Count > 6)
            log($"[ENGINE]   ... and {missing.Count - 6} more.");
        log($"[ENGINE] Engine folder: {directory}");
    }

    /// <summary>Removes engine folders left behind by an older embedded payload.</summary>
    private void CleanupStaleEngineFolders(Action<string>? log)
    {
        try
        {
            if (!Directory.Exists(EngineRootDirectory))
                return;

            string keep = Fingerprint;
            foreach (var dir in Directory.GetDirectories(EngineRootDirectory))
            {
                if (string.Equals(Path.GetFileName(dir), keep, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    Directory.Delete(dir, recursive: true);
                    log?.Invoke($"[ENGINE] Cleaned up stale engine build {Path.GetFileName(dir)}.");
                }
                catch { }
            }
        }
        catch { }
    }

    private static Stream OpenEmbeddedPayload()
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedEngineResourceName);
        if (stream == null)
        {
            throw new InvalidOperationException(
                $"Built-in engine payload {EmbeddedEngineResourceName} is missing from assembly resources.");
        }
        return stream;
    }

    private static string ComputeEmbeddedFingerprint()
    {
        using var payload = OpenEmbeddedPayload();
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(payload);
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    /// <summary>
    /// Maps the fixed built-in payload layout onto <see cref="InstalledCoreInfo"/>.
    /// The layout is authored by the build, so every path is resolved explicitly with zero guessing.
    /// </summary>
    public static InstalledCoreInfo IndexEngineDirectory(string directory, string versionTag)
    {
        string Abs(string rel) => Path.Combine(directory, rel.Replace('/', Path.DirectorySeparatorChar));
        string? Pick(string rel)
        {
            string p = Abs(rel);
            return File.Exists(p) ? p : null;
        }

        var info = new InstalledCoreInfo
        {
            VersionTag = versionTag,
            InstallDirectory = directory,
            InstalledAt = Directory.Exists(directory) ? Directory.GetCreationTime(directory) : DateTime.Now,

            ExperimentalDll64 = Pick("experimental/x64/steam_api64.dll"),
            ExperimentalDll32 = Pick("experimental/x86/steam_api.dll"),
            ExperimentalStubClient64 = Pick("experimental/x64/steamclient64.dll"),
            ExperimentalStubClient32 = Pick("experimental/x86/steamclient.dll"),

            RegularDll64 = Pick("regular/x64/steam_api64.dll"),
            RegularDll32 = Pick("regular/x86/steam_api.dll"),

            SteamClient64 = Pick("steamclient/steamclient64.dll"),
            SteamClient32 = Pick("steamclient/steamclient.dll"),
            OverlayRenderer64 = Pick("steamclient/GameOverlayRenderer64.dll"),
            OverlayRenderer32 = Pick("steamclient/GameOverlayRenderer.dll"),
            ColdLoader64 = Pick("steamclient/steamclient_loader_x64.exe"),
            ColdLoader32 = Pick("steamclient/steamclient_loader_x32.exe"),
            ExtraDrmDll64 = Pick("steamclient/extra_dlls/steamclient_extra_x64.dll"),
            ExtraDrmDll32 = Pick("steamclient/extra_dlls/steamclient_extra_x86.dll"),

            SteamOldLibDll = Pick("steam_old_lib/Steam.dll"),

            LobbyConnect64 = Pick("tools/lobby_connect/lobby_connect_x64.exe"),
            LobbyConnect32 = Pick("tools/lobby_connect/lobby_connect_x86.exe")
        };

        // Keep every patch mode usable even if one variant was quarantined.
        info.RegularDll64 ??= info.ExperimentalDll64;
        info.RegularDll32 ??= info.ExperimentalDll32;
        info.ExperimentalDll64 ??= info.RegularDll64;
        info.ExperimentalDll32 ??= info.RegularDll32;

        string soundsDir = Abs("sounds");
        info.ExampleSoundsDir = Directory.Exists(soundsDir) ? soundsDir : null;

        return info;
    }
}
