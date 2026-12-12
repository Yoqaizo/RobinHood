using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace RobinHood.Services;

/// <summary>One file listed in an engine manifest (tools\engine-manifest.ps1 writes these).</summary>
public sealed class EngineManifestFile
{
    [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
    [JsonPropertyName("arch")] public string Arch { get; set; } = string.Empty;
}

/// <summary>Trusted description of an embedded engine payload.</summary>
public sealed class EngineManifest
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
    [JsonPropertyName("engine")] public string Engine { get; set; } = string.Empty;
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = string.Empty;
    [JsonPropertyName("upstream")] public string? Upstream { get; set; }
    [JsonPropertyName("upstreamVersion")] public string? UpstreamVersion { get; set; }
    [JsonPropertyName("sourceArchive")] public string? SourceArchive { get; set; }
    [JsonPropertyName("sourceArchiveSha256")] public string? SourceArchiveSha256 { get; set; }
    [JsonPropertyName("notes")] public string? Notes { get; set; }
    /// <summary>Legacy only: fingerprint of the build inputs (tools\legacy-build-inputs.ps1).</summary>
    [JsonPropertyName("buildInputsSha256")] public string? BuildInputsSha256 { get; set; }
    /// <summary>Legacy only: compiler / SDK / dependency versions used for the build (provenance).</summary>
    [JsonPropertyName("toolchain")] public string? Toolchain { get; set; }
    [JsonPropertyName("payloadSha256")] public string PayloadSha256 { get; set; } = string.Empty;
    [JsonPropertyName("files")] public List<EngineManifestFile> Files { get; set; } = new();

    public EngineManifestFile? Find(string relativePath) =>
        Files.FirstOrDefault(f => string.Equals(f.Path, relativePath, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// An embedded engine payload (a ZIP) plus its trusted SHA-256 manifest.
/// Every file is hashed while it is extracted and compared with the manifest before it is moved
/// into place, and files already on disk are re-hashed once per process (cached by size and
/// timestamp). Existence and size alone are never treated as proof of integrity.
/// </summary>
public sealed class EnginePayload
{
    private readonly Func<Stream?> _openPayload;
    private readonly Func<Stream?> _openManifest;
    private readonly string _expectedEngineId;
    private readonly object _lock = new();
    private string? _payloadSha256;
    private EngineManifest? _manifest;
    private string? _manifestError;

    // Files verified in this process, keyed by full path, valued by the (length, mtime) seen then.
    private readonly ConcurrentDictionary<string, (long Length, DateTime WriteUtc)> _verified =
        new(StringComparer.OrdinalIgnoreCase);

    public EnginePayload(string expectedEngineId, Func<Stream?> openPayload, Func<Stream?> openManifest)
    {
        _expectedEngineId = expectedEngineId;
        _openPayload = openPayload;
        _openManifest = openManifest;
    }

    /// <summary>Payload and manifest read from this assembly's embedded resources.</summary>
    public static EnginePayload FromEmbeddedResources(string expectedEngineId, string payloadResource, string manifestResource)
    {
        var asm = Assembly.GetExecutingAssembly();
        return new EnginePayload(expectedEngineId,
            () => asm.GetManifestResourceStream(payloadResource),
            () => asm.GetManifestResourceStream(manifestResource));
    }

    /// <summary>True when the payload is embedded in this build.</summary>
    public bool IsBundled
    {
        get
        {
            using var s = _openPayload();
            return s != null;
        }
    }

    /// <summary>Full lowercase SHA-256 of the payload ZIP.</summary>
    public string PayloadSha256
    {
        get
        {
            lock (_lock)
            {
                if (_payloadSha256 != null) return _payloadSha256;
                using var s = _openPayload() ?? throw new InvalidOperationException($"The {_expectedEngineId} engine payload is not embedded in this build.");
                using var sha = SHA256.Create();
                _payloadSha256 = Convert.ToHexString(sha.ComputeHash(s)).ToLowerInvariant();
                return _payloadSha256;
            }
        }
    }

    /// <summary>First 8 hex characters of <see cref="PayloadSha256"/>; names the cache folder.</summary>
    public string Fingerprint => PayloadSha256[..8];

    /// <summary>
    /// The manifest, validated against the payload. Throws when it is missing, malformed, for a
    /// different engine, or describes a different payload: an untrusted manifest is never used.
    /// </summary>
    public EngineManifest Manifest
    {
        get
        {
            lock (_lock)
            {
                if (_manifest != null) return _manifest;
                if (_manifestError != null) throw new InvalidDataException(_manifestError);
            }

            string? error = null;
            EngineManifest? loaded = null;
            try
            {
                using var s = _openManifest();
                if (s == null)
                    error = $"The {_expectedEngineId} engine manifest is not embedded in this build.";
                else
                {
                    loaded = JsonSerializer.Deserialize<EngineManifest>(s);
                    if (loaded == null || loaded.SchemaVersion != 1)
                        error = $"The {_expectedEngineId} engine manifest has an unsupported format.";
                    else if (!string.Equals(loaded.Engine, _expectedEngineId, StringComparison.Ordinal))
                        error = $"The engine manifest is for '{loaded.Engine}', expected '{_expectedEngineId}'.";
                    else if (!string.Equals(loaded.PayloadSha256, PayloadSha256, StringComparison.OrdinalIgnoreCase))
                        error = $"The {_expectedEngineId} engine manifest does not describe the embedded payload (payload {PayloadSha256}, manifest {loaded.PayloadSha256}).";
                    else if (loaded.Files.Any(f => !IsSafeRelativePath(f.Path) || f.Sha256.Length != 64))
                        error = $"The {_expectedEngineId} engine manifest contains an invalid entry.";
                }
            }
            catch (JsonException ex)
            {
                error = $"The {_expectedEngineId} engine manifest is not valid JSON: {ex.Message}";
            }

            lock (_lock)
            {
                if (error != null) { _manifestError = error; throw new InvalidDataException(error); }
                _manifest = loaded!;
                return _manifest;
            }
        }
    }

    /// <summary>
    /// Payload-relative paths from <paramref name="required"/> that are missing, empty, or whose
    /// SHA-256 differs from the manifest. Each healthy file is hashed at most once per process.
    /// </summary>
    public List<string> FindInvalidFiles(string directory, IEnumerable<string> required)
    {
        var manifest = Manifest;
        var invalid = new List<string>();
        foreach (var rel in required)
        {
            string full = Path.Combine(directory, rel.Replace('/', Path.DirectorySeparatorChar));
            var expected = manifest.Find(rel);
            if (expected == null || !IsFileValid(full, expected))
                invalid.Add(rel);
        }
        return invalid;
    }

    /// <summary>True when the file exists and matches the manifest entry exactly.</summary>
    public bool IsFileValid(string fullPath, EngineManifestFile expected)
    {
        try
        {
            var fi = new FileInfo(fullPath);
            if (!fi.Exists || fi.Length != expected.Size)
            {
                _verified.TryRemove(fullPath, out _);
                return false;
            }

            if (_verified.TryGetValue(fullPath, out var seen) &&
                seen.Length == fi.Length && seen.WriteUtc == fi.LastWriteTimeUtc)
                return true;

            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using var sha = SHA256.Create();
            string actual = Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
            if (!string.Equals(actual, expected.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                _verified.TryRemove(fullPath, out _);
                return false;
            }

            _verified[fullPath] = (fi.Length, fi.LastWriteTimeUtc);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts the listed payload entries into <paramref name="targetDir"/>. Each entry is hashed
    /// while it is written to a unique temporary file and is moved into place only when it matches
    /// the manifest. Entries already valid on disk are left untouched.
    /// </summary>
    public void ExtractVerified(string targetDir, ICollection<string> onlyThese, CancellationToken ct, Action<string>? log)
    {
        var manifest = Manifest;
        using var payload = _openPayload() ?? throw new InvalidOperationException($"The {_expectedEngineId} engine payload is not embedded in this build.");
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read);
        string fullRoot = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var wanted = new HashSet<string>(onlyThese, StringComparer.OrdinalIgnoreCase);

        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name)) continue;

            string rel = entry.FullName.Replace('\\', '/');
            if (!wanted.Contains(rel)) continue;
            if (!IsSafeRelativePath(rel)) { log?.Invoke($"[ENGINE] Skipped unsafe payload entry {rel}."); continue; }

            var expected = manifest.Find(rel);
            if (expected == null) { log?.Invoke($"[ENGINE] Skipped {rel}: not listed in the trusted manifest."); continue; }

            string candidate = Path.GetFullPath(Path.Combine(targetDir, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) continue;

            Directory.CreateDirectory(Path.GetDirectoryName(candidate)!);
            string tmp = candidate + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string actual;
                using (var src = entry.Open())
                using (var dst = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                using (var sha = SHA256.Create())
                using (var hashing = new CryptoStream(dst, sha, CryptoStreamMode.Write))
                {
                    src.CopyTo(hashing);
                    hashing.FlushFinalBlock();
                    actual = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
                }

                if (!string.Equals(actual, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    log?.Invoke($"[ENGINE] {rel} failed SHA-256 verification while unpacking; it was not installed.");
                    continue;
                }

                File.Move(tmp, candidate, overwrite: true);
                var fi = new FileInfo(candidate);
                _verified[candidate] = (fi.Length, fi.LastWriteTimeUtc);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.Invoke($"[ENGINE] Could not write {rel}: {ex.Message}");
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    /// <summary>Rejects rooted paths, drive letters and any ".." segment.</summary>
    public static bool IsSafeRelativePath(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return false;
        string p = relative.Replace('\\', '/');
        if (p.StartsWith('/') || Path.IsPathRooted(p) || p.Contains(':')) return false;
        return p.Split('/').All(seg => seg.Length > 0 && seg != "." && seg != "..");
    }
}
