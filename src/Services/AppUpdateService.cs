﻿using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace RobinHood.Services;

/// <summary>Outcome of one release check.</summary>
public enum UpdateCheckStatus
{
    /// <summary>The latest stable release is not newer than this version.</summary>
    UpToDate,
    /// <summary>A newer stable release exists and carries a verifiable installer.</summary>
    UpdateAvailable,
    /// <summary>The repository has no published release.</summary>
    NoReleases,
    /// <summary>The release metadata could not be used (malformed, pre-release, missing installer/checksums).</summary>
    InvalidMetadata
}

public class AppUpdateCheckResult
{
    public UpdateCheckStatus Status { get; set; } = UpdateCheckStatus.UpToDate;
    /// <summary>Why the release cannot be offered (InvalidMetadata) — for logs, not for dialogs.</summary>
    public string StatusDetail { get; set; } = string.Empty;
    /// <summary>True only for a newer, stable, verifiable release. This is what shows the Update button.</summary>
    public bool UpdateAvailable { get; set; }
    public string CurrentVersion { get; set; } = string.Empty;
    public string LatestVersion { get; set; } = string.Empty;
    public string TagName { get; set; } = string.Empty;
    public string ReleaseNotes { get; set; } = string.Empty;
    public string ReleasePageUrl { get; set; } = string.Empty;
    public string InstallerDownloadUrl { get; set; } = string.Empty;
    public string InstallerFileName { get; set; } = string.Empty;
    public long InstallerSizeBytes { get; set; }
    public string ChecksumsDownloadUrl { get; set; } = string.Empty;
    /// <summary>SHA-256 of the installer once it has been verified (set by DownloadAndVerifyInstallerAsync).</summary>
    public string VerifiedSha256 { get; set; } = string.Empty;
}

/// <summary>A local file problem while staging the update (disk full, access denied). Not retried as a network error.</summary>
public sealed class UpdateLocalFileException : Exception
{
    public UpdateLocalFileException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>A network-level failure of an update request (offline, DNS, timeout, refused, 5xx, rate limit).</summary>
public sealed class UpdateNetworkException : Exception
{
    public UpdateNetworkException(string message, Exception? inner = null) : base(message, inner) { }
}

public enum UpdateStage { Checksums, Downloading, Verifying, Ready }

/// <summary>Real progress of the update download/verification (never simulated).</summary>
public readonly record struct UpdateProgress(UpdateStage Stage, long BytesDone, long BytesTotal, string Status)
{
    public double Percent => BytesTotal > 0 ? Math.Clamp(BytesDone * 100.0 / BytesTotal, 0, 100) : 0;
}

/// <summary>How the verified installer is handed the job of replacing the application.</summary>
public sealed class UpdateInstallPlan
{
    public string InstallerPath { get; init; } = string.Empty;
    public string Arguments { get; init; } = string.Empty;
    /// <summary>"PerUser", "Machine" or "Portable".</summary>
    public string Scope { get; init; } = "Portable";
    public string? InstallDirectory { get; init; }
    /// <summary>True when Windows must elevate the installer (UAC) because the install folder is not writable.</summary>
    public bool Elevate { get; init; }
    /// <summary>Silent installs replace the existing installation and relaunch RobinHood automatically.</summary>
    public bool Silent { get; init; }
}

/// <summary>Written just before the installer takes over; read by the next launch to verify the result.</summary>
public sealed class PendingUpdate
{
    public string FromVersion { get; set; } = string.Empty;
    public string ToVersion { get; set; } = string.Empty;
    public string InstallerPath { get; set; } = string.Empty;
    public string InstallerSha256 { get; set; } = string.Empty;
    public string Scope { get; set; } = string.Empty;
    public DateTime StartedUtc { get; set; }
}

public enum PendingUpdateOutcome
{
    None,
    /// <summary>This process runs the version the update installed.</summary>
    Completed,
    /// <summary>The installer did not finish (cancelled, failed and rolled back, or never started): the previous version is intact.</summary>
    NotApplied
}

/// <summary>
/// RobinHood's own self-updater (unrelated to the game engines).
///
/// Check: GitHub "releases/latest" (stable only), one bounded request. Startup uses exactly two attempts.
/// Download: into a per-version staging folder, resumable with HTTP Range + If-Range (ETag / Last-Modified),
/// bounded retries with backoff, cancellable. Nothing outside the staging folder is touched.
/// Validation (fail closed): SHA-256 from the release's SHA256SUMS.txt, exact size, Windows executable,
/// installer version info naming Robin Hood and the expected version. This detects corruption and tampering
/// in transit; it is NOT publisher authentication (releases are not code-signed and no signing key exists).
/// Install: the verified Inno Setup installer replaces the application after RobinHood exits; Inno aborts
/// and restores the previous files if replacing fails. The installer relaunches RobinHood, which then
/// verifies its own version against the pending-update record.
/// </summary>
public class AppUpdateService
{
    public const string RepoOwner = "Yoqaizo";
    public const string PrimaryRepoName = "RobinHood";
    public const string ChecksumsAssetName = "SHA256SUMS.txt";
    public const string PendingUpdateFileName = "pending-update.json";
    /// <summary>Marks a folder created by this updater; cleanup deletes nothing else.</summary>
    public const string StagingMarkerName = ".robinhood-update-staging";

    /// <summary>Developer/QA overrides (isolated update tests against a local feed and staging folder).</summary>
    public const string FeedOverrideVariable = "ROBINHOOD_UPDATE_FEED";
    public const string StagingOverrideVariable = "ROBINHOOD_UPDATE_DIR";

    private readonly HttpClient _http;
    private readonly string _apiBase;

    public string CurrentVersion { get; }
    public string UpdatesRoot { get; }

    /// <summary>Per-request limit for the small metadata requests (release info, checksums).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>A download attempt is abandoned (and resumed) when no data arrives for this long.</summary>
    public TimeSpan DownloadStallTimeout { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Wait between the first and the second (last) startup check.</summary>
    public TimeSpan StartupRetryDelay { get; set; } = TimeSpan.FromSeconds(8);
    /// <summary>Download attempts per Download action (each one resumes when possible).</summary>
    public int MaxDownloadAttempts { get; set; } = 5;
    /// <summary>Backoff before download attempt n+1 is BaseBackoff * 2^(n-1), capped at 16 s.</summary>
    public TimeSpan BaseBackoff { get; set; } = TimeSpan.FromSeconds(1);
    /// <summary>Waits used for retries/backoff (replaceable in tests).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (t, ct) => Task.Delay(t, ct);

    public AppUpdateService()
        : this(CreateDefaultHandler(), App.AppVersion,
               Environment.GetEnvironmentVariable(StagingOverrideVariable) is { Length: > 0 } dir ? dir
                   : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RobinHood", "Updates"),
               LoopbackFeedOverride() ?? "https://api.github.com")
    {
    }

    /// <summary>
    /// The QA feed override is honoured only for a local (loopback) test server, so a stray environment
    /// variable can never point real users at a remote update source.
    /// </summary>
    private static string? LoopbackFeedOverride() => AcceptFeedOverride(Environment.GetEnvironmentVariable(FeedOverrideVariable));

    /// <summary>Returns the override only when it is an http(s) URL on this machine (loopback).</summary>
    public static string? AcceptFeedOverride(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Uri.TryCreate(value, UriKind.Absolute, out var u) && u.IsLoopback &&
        (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps) ? value : null;

    /// <summary>Testable constructor: custom HTTP handler, current version, staging folder and API base URL.</summary>
    public AppUpdateService(HttpMessageHandler handler, string currentVersion, string updatesRoot, string apiBase = "https://api.github.com")
    {
        CurrentVersion = currentVersion;
        UpdatesRoot = updatesRoot;
        _apiBase = apiBase.TrimEnd('/');
        // No HttpClient-wide timeout: metadata requests get RequestTimeout, downloads use a stall timeout.
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RobinHood", string.IsNullOrWhiteSpace(currentVersion) ? "0" : currentVersion));
    }

    // No automatic decompression: byte ranges, Content-Length and the SHA-256 must all refer to the exact
    // bytes of the release asset (a compressed transfer would make resume offsets meaningless).
    private static HttpMessageHandler CreateDefaultHandler() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        UseProxy = true
    };

    // =====================================================================================================
    //  Release check
    // =====================================================================================================

    /// <summary>
    /// One bounded check of the latest stable release. Network problems (offline, DNS, timeout, refused,
    /// HTTP 5xx, 403/429 rate limits) throw <see cref="UpdateNetworkException"/>: a failed check is never
    /// reported as "no update". Unusable metadata returns <see cref="UpdateCheckStatus.InvalidMetadata"/>.
    /// </summary>
    public async Task<AppUpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        var res = new AppUpdateCheckResult { CurrentVersion = CurrentVersion, LatestVersion = CurrentVersion };
        string url = $"{_apiBase}/repos/{RepoOwner}/{PrimaryRepoName}/releases/latest";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        string json;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                res.Status = UpdateCheckStatus.NoReleases;
                res.StatusDetail = "No GitHub release is published yet.";
                return res;
            }
            if (!resp.IsSuccessStatusCode)
                throw new UpdateNetworkException($"The release server answered HTTP {(int)resp.StatusCode}.");
            json = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UpdateNetworkException($"The update check timed out after {RequestTimeout.TotalSeconds:0} s.");
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateNetworkException(DescribeNetworkError(ex), ex);
        }
        catch (IOException ex)
        {
            throw new UpdateNetworkException("The connection was interrupted during the update check.", ex);
        }

        return ParseReleaseJson(json, CurrentVersion);
    }

    /// <summary>Interprets GitHub "latest release" JSON. Pure: no I/O.</summary>
    public static AppUpdateCheckResult ParseReleaseJson(string json, string currentVersion)
    {
        var res = new AppUpdateCheckResult { CurrentVersion = currentVersion, LatestVersion = currentVersion };
        AppUpdateCheckResult Invalid(string why) { res.Status = UpdateCheckStatus.InvalidMetadata; res.StatusDetail = why; res.UpdateAvailable = false; return res; }

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return Invalid("The release metadata is not valid JSON."); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Invalid("The release metadata has an unexpected shape.");
            if (Bool(root, "draft") || Bool(root, "prerelease")) return Invalid("The latest release is a draft or pre-release.");

            string tag = Str(root, "tag_name").Trim();
            res.TagName = tag;
            res.ReleaseNotes = Str(root, "body");
            res.ReleasePageUrl = Str(root, "html_url");
            if (!ReleaseVersion.TryParse(tag, out var latest)) return Invalid($"The release tag '{tag}' is not a version number.");
            if (!latest.IsStable) return Invalid($"The release tag '{tag}' is a pre-release.");
            res.LatestVersion = latest.ToString();

            if (!ReleaseVersion.TryParse(currentVersion, out var current) || latest.CompareTo(current) <= 0)
            {
                res.Status = UpdateCheckStatus.UpToDate;
                return res;
            }

            // Prefer the exact asset the release script publishes; accept the 0.9.x naming as a fallback.
            string tagName = $"RobinHood-Setup-{(tag.StartsWith('v') || tag.StartsWith('V') ? "v" + tag[1..] : "v" + tag)}.exe";
            string exactName = $"RobinHood-Setup-v{res.LatestVersion}.exe";
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                JsonElement? installer = null, fallback = null;
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = Str(asset, "name");
                    if (name.Equals(ChecksumsAssetName, StringComparison.OrdinalIgnoreCase))
                        res.ChecksumsDownloadUrl = Str(asset, "browser_download_url");
                    else if (name.Equals(tagName, StringComparison.OrdinalIgnoreCase) || name.Equals(exactName, StringComparison.OrdinalIgnoreCase))
                        installer = asset;
                    else if (fallback == null && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                        fallback = asset;
                }
                if ((installer ?? fallback) is JsonElement chosen)
                {
                    res.InstallerFileName = Str(chosen, "name");
                    res.InstallerDownloadUrl = Str(chosen, "browser_download_url");
                    res.InstallerSizeBytes = chosen.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetInt64(out long n) ? n : 0;
                }
            }

            if (!IsHttpsUrl(res.InstallerDownloadUrl) || string.IsNullOrWhiteSpace(res.InstallerFileName))
                return Invalid($"Release {tag} has no Windows installer.");
            if (!IsHttpsUrl(res.ChecksumsDownloadUrl))
                return Invalid($"Release {tag} has no {ChecksumsAssetName}, so its installer cannot be verified.");
            if (res.InstallerSizeBytes <= 0)
                return Invalid($"Release {tag} does not state the installer size.");

            res.Status = UpdateCheckStatus.UpdateAvailable;
            res.UpdateAvailable = true;
            return res;
        }

        static string Str(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static bool Bool(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.True;
    }

    private static bool IsHttpsUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback));

    /// <summary>
    /// The startup check: exactly two attempts (one retry after <see cref="StartupRetryDelay"/>) for network
    /// failures, then nothing more this session. Returns null when both attempts failed (unknown, NOT
    /// "no update"). Never throws except for cancellation.
    /// </summary>
    public async Task<AppUpdateCheckResult?> CheckOnStartupAsync(Action<string>? log = null, CancellationToken ct = default)
    {
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                return await CheckForUpdateAsync(ct).ConfigureAwait(false);
            }
            catch (UpdateNetworkException ex)
            {
                log?.Invoke($"[UPDATE] Startup check attempt {attempt} of 2 failed: {ex.Message}");
                if (attempt == 2) break;
                await Delay(StartupRetryDelay, ct).ConfigureAwait(false);
            }
        }
        log?.Invoke("[UPDATE] Update check skipped for this session (no connection to the release server).");
        return null;
    }

    private static string DescribeNetworkError(HttpRequestException ex)
    {
        if (ex.InnerException is SocketException se)
        {
            return se.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "The release server name could not be resolved (DNS / offline).",
                SocketError.TimedOut => "The connection to the release server timed out.",
                SocketError.ConnectionRefused => "The release server refused the connection.",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown => "No network connection.",
                _ => $"Network error ({se.SocketErrorCode})."
            };
        }
        return ex.StatusCode is HttpStatusCode code ? $"The release server answered HTTP {(int)code}." : "Network error while contacting the release server.";
    }

    // =====================================================================================================
    //  Download + validation
    // =====================================================================================================

    /// <summary>Folder that holds the staged download for one target version.</summary>
    public string StagingDirectoryFor(string version) => Path.Combine(UpdatesRoot, SafeSegment(version));

    /// <summary>
    /// Downloads the installer into the staging folder (resuming a partial download when the server allows
    /// it), then validates it. Returns the path of the verified installer. Never touches the installed
    /// application. Cancellation keeps the partial file so the next attempt resumes.
    /// </summary>
    public async Task<string> DownloadAndVerifyInstallerAsync(AppUpdateCheckResult info, IProgress<UpdateProgress>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.InstallerDownloadUrl))
            throw new InvalidOperationException("No Windows Setup installer asset found in this GitHub release.");

        // FAIL CLOSED: everything that can be checked without downloading is checked first.
        string safeName = Path.GetFileName(info.InstallerFileName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(safeName) || safeName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !safeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The release lists an installer with an invalid file name; refusing to download it.");
        if (string.IsNullOrWhiteSpace(info.ChecksumsDownloadUrl))
            throw new InvalidDataException($"This release has no {ChecksumsAssetName}, so the installer cannot be verified. The update was not downloaded.");
        if (info.InstallerSizeBytes <= 0)
            throw new InvalidDataException("The release does not state the installer size, so the download cannot be checked. The update was not downloaded.");

        progress?.Report(new UpdateProgress(UpdateStage.Checksums, 0, 0, "Fetching the published SHA-256 checksums..."));
        string sumsText = await GetSmallTextWithRetryAsync(info.ChecksumsDownloadUrl, ct).ConfigureAwait(false);
        string? expectedHash = ParseExpectedSha256(sumsText, safeName);
        if (!IsSha256Hex(expectedHash))
            throw new InvalidDataException($"{ChecksumsAssetName} has no valid SHA-256 entry for {safeName}. The update was not downloaded.");

        string stagingDir = StagingDirectoryFor(info.LatestVersion);
        try
        {
            Directory.CreateDirectory(stagingDir);
            File.WriteAllText(Path.Combine(stagingDir, StagingMarkerName), "Robin Hood update staging folder");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateLocalFileException($"The update cannot be stored in {stagingDir}: {ex.Message}", ex);
        }
        string finalPath = Path.Combine(stagingDir, safeName);
        string partialPath = finalPath + ".partial";
        string metaPath = partialPath + ".json";

        // An installer verified earlier (e.g. a cancelled or failed install) is reused as-is.
        if (File.Exists(finalPath))
        {
            if (await VerifyPackageAsync(finalPath, expectedHash!, info, progress, ct).ConfigureAwait(false) is null)
            {
                info.VerifiedSha256 = expectedHash!;
                return finalPath;
            }
            TryDelete(finalPath);
        }

        await DownloadWithResumeAsync(info, partialPath, metaPath, expectedHash!, progress, ct).ConfigureAwait(false);

        string? problem = await VerifyPackageAsync(partialPath, expectedHash!, info, progress, ct).ConfigureAwait(false);
        if (problem != null)
        {
            // A complete file that fails validation is never resumed from: start clean next time.
            TryDelete(partialPath); TryDelete(metaPath);
            throw new InvalidDataException(problem + " The downloaded file was discarded; nothing was installed.");
        }

        File.Move(partialPath, finalPath, overwrite: true);
        TryDelete(metaPath);
        info.VerifiedSha256 = expectedHash!;
        progress?.Report(new UpdateProgress(UpdateStage.Ready, info.InstallerSizeBytes, info.InstallerSizeBytes, "Download verified."));
        return finalPath;
    }

    private sealed class PartialState
    {
        public string Url { get; set; } = string.Empty;
        public string ExpectedSha256 { get; set; } = string.Empty;
        public long ExpectedSize { get; set; }
        public string? ETag { get; set; }
        public string? LastModified { get; set; }
    }

    private async Task DownloadWithResumeAsync(AppUpdateCheckResult info, string partialPath, string metaPath, string expectedHash, IProgress<UpdateProgress>? progress, CancellationToken ct)
    {
        long total = info.InstallerSizeBytes;
        PartialState? state = null;
        try { if (File.Exists(metaPath)) state = JsonSerializer.Deserialize<PartialState>(File.ReadAllText(metaPath)); } catch { state = null; }
        // A partial file is only resumable for the same URL, the same expected content and the same size.
        if (state == null || state.Url != info.InstallerDownloadUrl || !string.Equals(state.ExpectedSha256, expectedHash, StringComparison.OrdinalIgnoreCase) || state.ExpectedSize != total)
        {
            TryDelete(partialPath);
            state = new PartialState { Url = info.InstallerDownloadUrl, ExpectedSha256 = expectedHash, ExpectedSize = total };
        }

        Exception? last = null;
        for (int attempt = 1; attempt <= MaxDownloadAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await DownloadAttemptAsync(info, partialPath, metaPath, state, progress, ct).ConfigureAwait(false);
                long have = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
                if (have == total) return;
                last = new IOException($"The download ended early ({have:N0} of {total:N0} bytes).");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (UpdateLocalFileException) { throw; }
            catch (TransientDownloadException ex) { last = ex; }
            catch (HttpRequestException ex) { last = new IOException(DescribeNetworkError(ex), ex); }
            catch (IOException ex) { last = ex; }   // InvalidDataException (not an IOException) stays fatal
            catch (OperationCanceledException ex) { last = new IOException("The download stalled (no data received).", ex); }

            if (attempt < MaxDownloadAttempts)
            {
                var wait = TimeSpan.FromTicks(Math.Min(BaseBackoff.Ticks * (1L << (attempt - 1)), TimeSpan.FromSeconds(16).Ticks));
                long have = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
                progress?.Report(new UpdateProgress(UpdateStage.Downloading, have, total, $"Connection problem — retrying in {wait.TotalSeconds:0} s (attempt {attempt + 1} of {MaxDownloadAttempts})..."));
                await Delay(wait, ct).ConfigureAwait(false);
            }
        }
        throw new IOException($"The download could not be completed after {MaxDownloadAttempts} attempts: {last?.Message} The partial download was kept and will resume on Retry.", last);
    }

    private sealed class TransientDownloadException : IOException
    {
        public TransientDownloadException(string message) : base(message) { }
    }

    private async Task DownloadAttemptAsync(AppUpdateCheckResult info, string partialPath, string metaPath, PartialState state, IProgress<UpdateProgress>? progress, CancellationToken ct)
    {
        long total = info.InstallerSizeBytes;
        long have = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
        if (have > total) { TryDelete(partialPath); have = 0; }
        if (have == total) return;

        using var req = new HttpRequestMessage(HttpMethod.Get, info.InstallerDownloadUrl);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        bool askedRange = false;
        if (have > 0)
        {
            // Resume only if the server copy is provably the same one: If-Range with a strong ETag, or
            // Last-Modified. Otherwise the server sends the whole file (200) and we start clean.
            if (!string.IsNullOrEmpty(state.ETag) && !state.ETag.StartsWith("W/", StringComparison.Ordinal) &&
                EntityTagHeaderValue.TryParse(state.ETag, out var etag))
            {
                req.Headers.IfRange = new RangeConditionHeaderValue(etag);
                askedRange = true;
            }
            else if (!string.IsNullOrEmpty(state.LastModified) &&
                     DateTimeOffset.TryParse(state.LastModified, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lm))
            {
                req.Headers.IfRange = new RangeConditionHeaderValue(lm);
                askedRange = true;
            }
            if (askedRange) req.Headers.Range = new RangeHeaderValue(have, null);
            else { TryDelete(partialPath); have = 0; }
        }

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(DownloadStallTimeout);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            TryDelete(partialPath); TryDelete(metaPath);
            throw new TransientDownloadException("The server rejected the resume request; restarting the download.");
        }
        int code = (int)resp.StatusCode;
        if (code == 408 || code == 429 || code >= 500)
            throw new TransientDownloadException($"The download server answered HTTP {code}.");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidDataException($"The download server answered HTTP {code}; the update cannot be downloaded right now.");

        bool append = false;
        if (resp.StatusCode == HttpStatusCode.PartialContent && askedRange)
        {
            var cr = resp.Content.Headers.ContentRange;
            if (cr?.From != have || (cr.Length.HasValue && cr.Length.Value != total))
            {
                TryDelete(partialPath); TryDelete(metaPath);
                throw new TransientDownloadException("The server returned an unexpected byte range; restarting the download.");
            }
            // The resumed bytes must come from the same copy: a different strong ETag means the file changed.
            string? newTag = resp.Headers.ETag?.ToString();
            if (!string.IsNullOrEmpty(state.ETag) && !string.IsNullOrEmpty(newTag) && !newTag.StartsWith("W/", StringComparison.Ordinal) && newTag != state.ETag)
            {
                TryDelete(partialPath); TryDelete(metaPath);
                throw new TransientDownloadException("The file on the server changed; restarting the download.");
            }
            append = true;
        }
        else if (resp.StatusCode == HttpStatusCode.PartialContent)
        {
            throw new TransientDownloadException("The server returned a partial response that was not requested.");
        }
        else
        {
            have = 0;   // 200: full content (no resume support, or the file changed) — start clean
            long? len = resp.Content.Headers.ContentLength;
            if (len.HasValue && len.Value != total)
                throw new InvalidDataException($"The server reports {len.Value:N0} bytes but the release lists {total:N0}; refusing the download.");
        }

        // Remember the validators of THIS copy before writing any byte of it. A resumed (206) answer
        // that omits them keeps the ones of the copy the partial file came from.
        string? etagNow = resp.Headers.ETag?.ToString();
        string? lmNow = resp.Content.Headers.LastModified?.ToString("R");
        state.ETag = append ? etagNow ?? state.ETag : etagNow;
        state.LastModified = append ? lmNow ?? state.LastModified : lmNow;
        FileStream dst;
        try
        {
            File.WriteAllText(metaPath, JsonSerializer.Serialize(state));
            dst = new FileStream(partialPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateLocalFileException($"The update cannot be written to {Path.GetDirectoryName(partialPath)}: {ex.Message}", ex);
        }

        await using var src = await resp.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        await using var dstOwner = dst;
        byte[] buffer = new byte[1 << 16];
        var tick = Stopwatch.StartNew();
        progress?.Report(new UpdateProgress(UpdateStage.Downloading, have, total, "Downloading..."));
        while (true)
        {
            stall.CancelAfter(DownloadStallTimeout);   // reset: only a real stall aborts the attempt
            int read = await src.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
            if (read == 0) break;
            if (have + read > total)
                throw new InvalidDataException("The server sent more data than the release lists; refusing the download.");
            try { await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false); }
            catch (IOException ex) { throw new UpdateLocalFileException($"Writing the update to disk failed: {ex.Message}", ex); }
            have += read;
            if (tick.ElapsedMilliseconds >= 100 || have == total)   // bounded UI update rate
            {
                tick.Restart();
                progress?.Report(new UpdateProgress(UpdateStage.Downloading, have, total, "Downloading..."));
            }
        }
        await dst.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Returns null when the file is the expected installer, otherwise the reason it is not.</summary>
    private async Task<string?> VerifyPackageAsync(string path, string expectedHash, AppUpdateCheckResult info, IProgress<UpdateProgress>? progress, CancellationToken ct)
    {
        long size = new FileInfo(path).Length;
        if (info.InstallerSizeBytes > 0 && size != info.InstallerSizeBytes)
            return $"Download size mismatch: expected {info.InstallerSizeBytes:N0} bytes, received {size:N0}.";
        if (!HasPeHeader(path))
            return "The downloaded file is not a Windows executable.";

        string actual = await ComputeSha256WithProgressAsync(path, size, progress, ct).ConfigureAwait(false);
        if (!actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            return $"SHA-256 verification failed (expected {expectedHash}, got {actual}).";

        // Structure: the version resource of a RobinHood installer names the product and the version.
        var vi = FileVersionInfo.GetVersionInfo(path);
        if (string.IsNullOrEmpty(vi.ProductName) || !vi.ProductName.Contains("Robin Hood", StringComparison.OrdinalIgnoreCase))
            return "The downloaded file is not a Robin Hood installer.";
        if (!ReleaseVersion.TryParse(vi.ProductVersion ?? "", out var pv) || !ReleaseVersion.TryParse(info.LatestVersion, out var want) || pv.CompareTo(want) != 0)
            return $"The installer is for version {vi.ProductVersion}, not {info.LatestVersion}.";
        return null;
    }

    private static async Task<string> ComputeSha256WithProgressAsync(string path, long size, IProgress<UpdateProgress>? progress, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        byte[] buffer = new byte[1 << 16];
        long done = 0; var tick = Stopwatch.StartNew();
        int read;
        while ((read = await fs.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            done += read;
            if (tick.ElapsedMilliseconds >= 100 || done == size)
            {
                tick.Restart();
                progress?.Report(new UpdateProgress(UpdateStage.Verifying, done, size, "Verifying SHA-256..."));
            }
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private async Task<string> GetSmallTextWithRetryAsync(string url, CancellationToken ct)
    {
        Exception? last = null;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                using var resp = await _http.GetAsync(url, timeout.Token).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                if (resp.IsSuccessStatusCode) return await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (code != 408 && code != 429 && code < 500)
                    throw new InvalidDataException($"{ChecksumsAssetName} could not be downloaded (HTTP {code}).");
                last = new IOException($"HTTP {code}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException ex) { last = ex; }
            catch (HttpRequestException ex) { last = ex; }
            if (attempt < 3) await Delay(TimeSpan.FromTicks(BaseBackoff.Ticks * attempt), ct).ConfigureAwait(false);
        }
        throw new IOException($"{ChecksumsAssetName} could not be downloaded: {last?.Message}", last);
    }

    // =====================================================================================================
    //  Install handoff
    // =====================================================================================================

    /// <summary>An Inno Setup uninstall entry for a Robin Hood installation.</summary>
    public readonly record struct InstalledLocation(string Scope, string InstallLocation);

    /// <summary>All Robin Hood installations registered on this machine (per-user and machine-wide).</summary>
    public static IReadOnlyList<InstalledLocation> FindRegisteredInstallations()
    {
        var list = new List<InstalledLocation>();
        void Scan(RegistryHive hive, RegistryView view, string scope)
        {
            try
            {
                using var bk = RegistryKey.OpenBaseKey(hive, view);
                using var un = bk.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                if (un == null) return;
                foreach (string name in un.GetSubKeyNames().Where(n => n.EndsWith("_is1", StringComparison.OrdinalIgnoreCase)))
                {
                    using var k = un.OpenSubKey(name);
                    string display = k?.GetValue("DisplayName") as string ?? "";
                    string loc = k?.GetValue("InstallLocation") as string ?? "";
                    if (display.StartsWith("Robin Hood", StringComparison.OrdinalIgnoreCase) && loc.Length > 0)
                        list.Add(new InstalledLocation(scope, loc));
                }
            }
            catch { }
        }
        Scan(RegistryHive.CurrentUser, RegistryView.Default, "PerUser");
        Scan(RegistryHive.LocalMachine, RegistryView.Registry64, "Machine");
        Scan(RegistryHive.LocalMachine, RegistryView.Registry32, "Machine");
        return list;
    }

    /// <summary>
    /// Decides how the verified installer replaces this copy of RobinHood. Installed copies are updated
    /// silently in place (same folder, same scope) and relaunched by the installer; a machine-wide copy and
    /// a folder this user cannot write get a UAC prompt; a portable copy gets the normal setup wizard.
    /// </summary>
    public static UpdateInstallPlan PlanInstall(string installerPath, string logPath, string runningExePath,
        IEnumerable<InstalledLocation> installations, Func<string, bool>? canWrite = null)
    {
        canWrite ??= CanWriteToDirectory;
        string exeDir = NormalizeDir(Path.GetDirectoryName(runningExePath) ?? "");
        var match = installations.FirstOrDefault(i => NormalizeDir(i.InstallLocation).Equals(exeDir, StringComparison.OrdinalIgnoreCase));
        string logArg = $"/LOG=\"{logPath}\"";

        bool driveRoot = exeDir.Length > 0 && string.Equals(Path.GetPathRoot(exeDir + "\\")?.TrimEnd('\\'), exeDir, StringComparison.OrdinalIgnoreCase);
        if (match.InstallLocation == null || driveRoot)
        {
            return new UpdateInstallPlan
            {
                // Not an installed copy: show the normal setup wizard and let the user choose; its own
                // "Launch Robin Hood" checkbox starts the installed copy afterwards.
                InstallerPath = installerPath, Scope = "Portable", Silent = false,
                Arguments = logArg
            };
        }

        // Same folder as the running copy; the installer's own install mode and previous-install detection
        // (same AppId) keep the scope. Only a machine-wide copy or an unwritable folder needs UAC.
        bool elevate = match.Scope == "Machine" || !canWrite(exeDir);
        return new UpdateInstallPlan
        {
            InstallerPath = installerPath, Scope = match.Scope, InstallDirectory = exeDir, Elevate = elevate, Silent = true,
            Arguments = $"/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /DIR=\"{exeDir}\" /RHUPDATE=1 {logArg}"
        };
    }

    private static string NormalizeDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return string.Empty;
        try { return Path.GetFullPath(dir).TrimEnd('\\', '/'); } catch { return dir.TrimEnd('\\', '/'); }
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, ".rh-write-probe-" + Guid.NewGuid().ToString("N")[..8]);
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch { return false; }
    }

    /// <summary>Records the update about to be installed, so the next launch can verify (or report) it.</summary>
    public void WritePendingUpdate(PendingUpdate pending)
    {
        Directory.CreateDirectory(UpdatesRoot);
        string path = Path.Combine(UpdatesRoot, PendingUpdateFileName);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(pending, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Starts the verified installer. The file is opened without write/delete sharing and hashed again
    /// right before starting, so it cannot be swapped between verification and launch. Returns false when
    /// it was not started (hash changed, Windows blocked it, or the permission prompt was declined).
    /// </summary>
    public static bool LaunchInstaller(UpdateInstallPlan plan, string expectedSha256, Action<string>? log = null)
    {
        try
        {
            using var guard = new FileStream(plan.InstallerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            string now = Convert.ToHexString(SHA256.HashData(guard)).ToLowerInvariant();
            if (!IsSha256Hex(expectedSha256) || !now.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                log?.Invoke("[UPDATE] The staged installer changed after it was verified; it was not started.");
                return false;
            }
            var psi = new ProcessStartInfo
            {
                FileName = plan.InstallerPath,
                Arguments = plan.Arguments,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(plan.InstallerPath) ?? string.Empty
            };
            if (plan.Elevate) psi.Verb = "runas";
            using var p = Process.Start(psi);
            return p != null;
        }
        catch (Exception ex)
        {
            log?.Invoke($"[UPDATE] The installer could not be started: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Called once at startup. Compares this process's version with a pending update record: Completed when
    /// the update installed (its staging files are removed), NotApplied when the previous version is still
    /// running (the verified installer is kept for Retry). Also removes staging folders of versions that are
    /// not newer than this one. Only files inside <see cref="UpdatesRoot"/> are ever touched.
    /// </summary>
    public (PendingUpdateOutcome Outcome, PendingUpdate? Pending) ResolvePendingUpdate()
    {
        string path = Path.Combine(UpdatesRoot, PendingUpdateFileName);
        PendingUpdate? pending = null;
        try { if (File.Exists(path)) pending = JsonSerializer.Deserialize<PendingUpdate>(File.ReadAllText(path)); } catch { pending = null; }

        var outcome = PendingUpdateOutcome.None;
        if (pending != null && ReleaseVersion.TryParse(CurrentVersion, out var cur) && ReleaseVersion.TryParse(pending.ToVersion, out var to))
            outcome = cur.CompareTo(to) >= 0 ? PendingUpdateOutcome.Completed : PendingUpdateOutcome.NotApplied;
        if (File.Exists(path)) TryDelete(path);

        CleanupStaging();
        return (outcome, pending);
    }

    /// <summary>Deletes staging folders for versions that are not newer than the running one.</summary>
    public void CleanupStaging()
    {
        if (!Directory.Exists(UpdatesRoot) || !ReleaseVersion.TryParse(CurrentVersion, out var cur)) return;
        foreach (var dir in Directory.EnumerateDirectories(UpdatesRoot))
        {
            var di = new DirectoryInfo(dir);
            if (di.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (!ReleaseVersion.TryParse(di.Name, out var v) || v.CompareTo(cur) > 0) continue;
            string marker = Path.Combine(di.FullName, StagingMarkerName);
            if (!File.Exists(marker)) continue;   // not created by this updater: never deleted
            try
            {
                foreach (var f in di.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    if (!f.FullName.Equals(marker, StringComparison.OrdinalIgnoreCase)) f.Delete();
                File.Delete(marker);
                di.Delete(recursive: true);
            }
            catch { }   // e.g. the installer still holds its log; retried on the next start
        }
    }

    // =====================================================================================================
    //  Helpers (kept public for tests and compatibility)
    // =====================================================================================================

    /// <summary>True for exactly 64 hexadecimal characters.</summary>
    public static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static bool HasPeHeader(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
        }
        catch { return false; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string SafeSegment(string version)
    {
        string s = new string((version ?? "").Where(c => char.IsLetterOrDigit(c) || c is '.' or '-').ToArray());
        return s.Length == 0 ? "unknown" : s;
    }

    public static string? ParseExpectedSha256(string shaSumsContent, string fileName)
    {
        foreach (var rawLine in shaSumsContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Trim().Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            // sha256sum format: "<digest>  <name>" (text) or "<digest> *<name>" (binary mode);
            // the name may contain spaces.
            string name = parts[1].Trim();
            if (name.StartsWith('*')) name = name[1..];
            if (name.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                return parts[0].Trim().ToLowerInvariant();
        }
        return null;
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Whether the UI may offer this result (title-bar Update button, Download &amp; Install).</summary>
    public static bool ShouldOfferUpdate(AppUpdateCheckResult? result) =>
        result is { UpdateAvailable: true, Status: UpdateCheckStatus.UpdateAvailable } &&
        !string.IsNullOrWhiteSpace(result.InstallerDownloadUrl) && !string.IsNullOrWhiteSpace(result.ChecksumsDownloadUrl) &&
        result.InstallerSizeBytes > 0;

    /// <summary>True when <paramref name="latest"/> is a STABLE version greater than <paramref name="current"/>.</summary>
    public static bool IsNewerVersion(string latest, string current) =>
        ReleaseVersion.TryParse(latest, out var l) && l.IsStable &&
        ReleaseVersion.TryParse(current, out var c) && l.CompareTo(c) > 0;
}

/// <summary>
/// Semantic version (1 to 4 numeric parts, optional "-prerelease", optional "+build", optional leading v).
/// Missing parts are 0 (1.0 == 1.0.0). A pre-release sorts before its release; build metadata is ignored.
/// </summary>
public readonly struct ReleaseVersion : IComparable<ReleaseVersion>
{
    private readonly int[] _parts;
    public string PreRelease { get; }
    public bool IsStable => string.IsNullOrEmpty(PreRelease);

    private ReleaseVersion(int[] parts, string pre) { _parts = parts; PreRelease = pre; }

    public static bool TryParse(string? raw, out ReleaseVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        string pre = "";
        int dash = s.IndexOf('-');
        if (dash >= 0) { pre = s[(dash + 1)..]; s = s[..dash]; if (pre.Length == 0) return false; }
        string[] bits = s.Split('.');
        if (bits.Length is < 1 or > 4) return false;
        var parts = new int[4];
        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i].Length == 0 || bits[i].Length > 9 || !bits[i].All(char.IsAsciiDigit)) return false;
            parts[i] = int.Parse(bits[i], CultureInfo.InvariantCulture);
        }
        version = new ReleaseVersion(parts, pre);
        return true;
    }

    public int CompareTo(ReleaseVersion other)
    {
        for (int i = 0; i < 4; i++)
        {
            int c = (_parts?[i] ?? 0).CompareTo(other._parts?[i] ?? 0);
            if (c != 0) return c;
        }
        if (IsStable && other.IsStable) return 0;
        if (IsStable) return 1;           // 1.0.0 > 1.0.0-rc1
        if (other.IsStable) return -1;
        return string.CompareOrdinal(PreRelease, other.PreRelease);
    }

    public override string ToString()
    {
        var p = _parts ?? new int[4];
        string core = p[3] != 0 ? $"{p[0]}.{p[1]}.{p[2]}.{p[3]}" : $"{p[0]}.{p[1]}.{p[2]}";
        return IsStable ? core : $"{core}-{PreRelease}";
    }
}
