using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RobinHood.Models;

namespace RobinHood.Services;

/// <summary>
/// The "Legacy Stable" backend: the original Goldberg Steam Emulator (Mr_Goldberg) built from the
/// source pinned in third_party\goldberg_emulator. Its payload, manifest, cache folder, version tag
/// and cleanup are completely separate from the Next-Gen engine, so the two never share or delete
/// each other's files.
///
/// The payload is produced by tools\build-legacy-engine.ps1 and is a required embedded resource of
/// every build, exactly like the Next-Gen payload.
/// </summary>
public class LegacyEngineService
{
    public const string EmbeddedPayloadResourceName = "RobinHood.Assets.LegacyEngine.zip";
    public const string EmbeddedManifestResourceName = "RobinHood.Assets.LegacyEngine.manifest.json";

    /// <summary>The authentic regular-build runtime: one steam_api per architecture.</summary>
    public static readonly string[] RequiredFiles =
    {
        "x86/steam_api.dll",
        "x64/steam_api64.dll"
    };

    private readonly SemaphoreSlim _prepareGate = new(1, 1);
    private readonly EnginePayload _payload;
    private InstalledCoreInfo? _ready;

    /// <summary>%LocalAppData%\RobinHood\BuiltIn\Legacy — never shared with Next-Gen.</summary>
    public string EngineRootDirectory { get; }

    public LegacyEngineService()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RobinHood", "BuiltIn", "Legacy"))
    {
    }

    public LegacyEngineService(string engineRootDirectory)
        : this(engineRootDirectory, EnginePayload.FromEmbeddedResources("legacy-stable", EmbeddedPayloadResourceName, EmbeddedManifestResourceName))
    {
    }

    /// <summary>For tests: a custom payload source.</summary>
    public LegacyEngineService(string engineRootDirectory, EnginePayload payload)
    {
        EngineRootDirectory = engineRootDirectory;
        _payload = payload;
    }

    public EnginePayload Payload => _payload;

    /// <summary>True when this build embeds the Legacy Stable payload.</summary>
    public bool IsBundled => _payload.IsBundled;

    public string Fingerprint => _payload.Fingerprint;
    public string VersionTag => $"legacy-{Fingerprint}";
    public string EngineDirectory => Path.Combine(EngineRootDirectory, Fingerprint);

    /// <summary>Upstream source description from the manifest, for display.</summary>
    public string SourceDescription
    {
        get
        {
            try
            {
                var m = _payload.Manifest;
                return string.IsNullOrWhiteSpace(m.UpstreamVersion) ? (m.Upstream ?? "Goldberg") : $"{m.Upstream} {m.UpstreamVersion}";
            }
            catch { return "Goldberg Steam Emulator"; }
        }
    }

    public List<string> GetMissingFiles(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return RequiredFiles.ToList();
        return _payload.FindInvalidFiles(directory, RequiredFiles);
    }

    /// <summary>Returns the engine only if it is already unpacked and valid; never extracts.</summary>
    public InstalledCoreInfo? TryPeekReadyEngine()
    {
        try
        {
            if (!IsBundled) return null;
            var cached = _ready;
            if (cached != null && GetMissingFiles(cached.InstallDirectory).Count == 0)
                return cached;

            string dir = EngineDirectory;
            if (!Directory.Exists(dir) || GetMissingFiles(dir).Count > 0)
                return null;

            _ready = IndexEngineDirectory(dir, VersionTag);
            return _ready;
        }
        catch
        {
            return null;
        }
    }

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
        if (!IsBundled)
        {
            throw new InvalidOperationException(
                "This RobinHood build is damaged: the embedded Legacy Stable engine payload is missing. Reinstall RobinHood.");
        }

        // Throws (fail closed) if the manifest is missing or does not describe this payload.
        _ = _payload.Manifest;

        string dir = EngineDirectory;
        var cached = _ready;
        if (cached != null && string.Equals(cached.InstallDirectory, dir, StringComparison.OrdinalIgnoreCase) &&
            GetMissingFiles(dir).Count == 0)
            return cached;

        Directory.CreateDirectory(dir);
        var missing = GetMissingFiles(dir);
        if (missing.Count > 0)
        {
            log?.Invoke(missing.Count == RequiredFiles.Length
                ? "[LEGACY] Preparing the Legacy Stable engine (original Goldberg) for first use..."
                : $"[LEGACY] Restoring {missing.Count} missing or invalid Legacy Stable file(s)...");

            _payload.ExtractVerified(dir, missing, ct, log);
            missing = GetMissingFiles(dir);
            if (missing.Count > 0)
            {
                _payload.ExtractVerified(dir, missing, ct, log);
                missing = GetMissingFiles(dir);
            }
            CleanupStaleFolders(log);
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "The Legacy Stable binaries could not be written or failed SHA-256 verification (" +
                string.Join(", ", missing) + "). Windows Defender or another antivirus may be blocking them." +
                Environment.NewLine + Environment.NewLine + "Engine folder:" + Environment.NewLine + dir);
        }

        var info = IndexEngineDirectory(dir, VersionTag);
        if (_ready == null || !string.Equals(_ready.InstallDirectory, dir, StringComparison.OrdinalIgnoreCase))
            log?.Invoke($"[LEGACY] Legacy Stable engine ready: {VersionTag}");
        _ready = info;
        return info;
    }

    /// <summary>Deletes older Legacy builds only: 8-hex-char folders under the Legacy root.</summary>
    private void CleanupStaleFolders(Action<string>? log)
    {
        try
        {
            if (!Directory.Exists(EngineRootDirectory)) return;
            string keep = Fingerprint;
            foreach (var dir in Directory.GetDirectories(EngineRootDirectory))
            {
                string name = Path.GetFileName(dir);
                if (string.Equals(name, keep, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Regex.IsMatch(name, "^[0-9a-f]{8}$")) continue;
                if ((new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                try
                {
                    Directory.Delete(dir, recursive: true);
                    log?.Invoke($"[LEGACY] Cleaned up stale Legacy build {name}.");
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>Maps the Legacy payload layout onto <see cref="InstalledCoreInfo"/>.</summary>
    public static InstalledCoreInfo IndexEngineDirectory(string directory, string versionTag)
    {
        string? Pick(string rel)
        {
            string p = Path.Combine(directory, rel.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(p) ? p : null;
        }

        return new InstalledCoreInfo
        {
            Backend = EngineBackend.LegacyStable,
            Fingerprint = versionTag.StartsWith("legacy-", StringComparison.Ordinal) ? versionTag["legacy-".Length..] : string.Empty,
            VersionTag = versionTag,
            InstallDirectory = directory,
            InstalledAt = Directory.Exists(directory) ? Directory.GetCreationTime(directory) : DateTime.Now,
            // The original regular build has a single steam_api per architecture. Experimental,
            // steamclient, overlay and loader fields stay null: Legacy Stable does not provide them.
            RegularDll32 = Pick("x86/steam_api.dll"),
            RegularDll64 = Pick("x64/steam_api64.dll")
        };
    }
}
