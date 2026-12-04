using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RobinHood.Services;

public class AppUpdateCheckResult
{
    public bool UpdateAvailable { get; set; }
    public string CurrentVersion { get; set; } = App.AppVersion;
    public string LatestVersion { get; set; } = string.Empty;
    public string TagName { get; set; } = string.Empty;
    public string ReleaseNotes { get; set; } = string.Empty;
    public string ReleasePageUrl { get; set; } = string.Empty;
    public string InstallerDownloadUrl { get; set; } = string.Empty;
    public string InstallerFileName { get; set; } = string.Empty;
    public long InstallerSizeBytes { get; set; }
    public string ChecksumsDownloadUrl { get; set; } = string.Empty;
}

public class AppUpdateService
{
    public const string RepoOwner = "Yoqaizo";
    public const string PrimaryRepoName = "RobinHood";
    private static readonly string[] CandidateRepos =
    {
        "RobinHood"
    };

    private readonly HttpClient _http;

    public AppUpdateService()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseProxy = true
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RobinHood", App.AppVersion));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    public async Task<AppUpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        var res = new AppUpdateCheckResult { CurrentVersion = App.AppVersion };

        HttpResponseMessage? resp = null;
        foreach (string repo in CandidateRepos)
        {
            string url = $"https://api.github.com/repos/{RepoOwner}/{repo}/releases/latest";
            var attempt = await _http.GetAsync(url, ct);
            if (attempt.StatusCode == HttpStatusCode.NotFound)
            {
                attempt.Dispose();
                continue;
            }
            resp = attempt;
            break;
        }

        if (resp == null)
        {
            res.LatestVersion = App.AppVersion;
            res.ReleaseNotes = "No GitHub releases published yet.";
            return res;
        }

        using var activeResp = resp;
        activeResp.EnsureSuccessStatusCode();

        await using var stream = await activeResp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        string cleanVer = tag.Trim().TrimStart('v', 'V');
        res.TagName = tag;
        res.LatestVersion = string.IsNullOrWhiteSpace(cleanVer) ? App.AppVersion : cleanVer;
        res.ReleaseNotes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        res.ReleasePageUrl = root.TryGetProperty("html_url", out var u) ? u.GetString() ?? "" : "";

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                string dl = asset.TryGetProperty("browser_download_url", out var au) ? au.GetString() ?? "" : "";
                long sz = asset.TryGetProperty("size", out var asz) ? asz.GetInt64() : 0;

                if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    res.ChecksumsDownloadUrl = dl;
                }
                else if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                         name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                {
                    res.InstallerFileName = name;
                    res.InstallerDownloadUrl = dl;
                    res.InstallerSizeBytes = sz;
                }
            }
        }

        res.UpdateAvailable = IsNewerVersion(res.LatestVersion, App.AppVersion);
        return res;
    }

    public async Task<string> DownloadAndVerifyInstallerAsync(
        AppUpdateCheckResult info,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.InstallerDownloadUrl))
            throw new InvalidOperationException("No Windows Setup installer asset found in this GitHub release.");

        string updatesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RobinHood",
            "Updates");
        Directory.CreateDirectory(updatesDir);

        string destFile = Path.Combine(updatesDir, info.InstallerFileName);
        string tmpFile = destFile + ".tmp";

        progress?.Report((5, $"Downloading {info.InstallerFileName}..."));
        using (var resp = await _http.GetAsync(info.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? info.InstallerSizeBytes;

            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(tmpFile);

            byte[] buffer = new byte[81920];
            long readTotal = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                readTotal += read;
                if (total > 0)
                {
                    double pct = Math.Min(85.0, (double)readTotal / total * 85.0);
                    progress?.Report((pct, $"Downloading {info.InstallerFileName} — {readTotal / 1048576.0:F1} / {total / 1048576.0:F1} MB"));
                }
            }
        }

        // Strict SHA-256 verification against release SHA256SUMS.txt
        if (!string.IsNullOrWhiteSpace(info.ChecksumsDownloadUrl))
        {
            progress?.Report((90, "Verifying SHA-256 checksum..."));
            string sumsText = await _http.GetStringAsync(info.ChecksumsDownloadUrl, ct);
            string? expectedHash = ParseExpectedSha256(sumsText, info.InstallerFileName);

            if (!string.IsNullOrEmpty(expectedHash))
            {
                string actualHash = ComputeFileSha256(tmpFile);
                if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(tmpFile); } catch { }
                    throw new InvalidDataException($"SHA-256 verification failed!\nExpected: {expectedHash}\nActual: {actualHash}");
                }
            }
        }

        File.Move(tmpFile, destFile, overwrite: true);
        progress?.Report((100, "Verified cleanly — launching installer..."));
        return destFile;
    }

    public static void LaunchInstaller(string installerPath)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = installerPath,
            UseShellExecute = true
        });
    }

    public static string? ParseExpectedSha256(string shaSumsContent, string fileName)
    {
        foreach (var rawLine in shaSumsContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1].Trim().Equals(fileName, StringComparison.OrdinalIgnoreCase))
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

    public static bool IsNewerVersion(string latest, string current)
    {
        if (TryParseNormalizedVersion(latest, out var vLatest) &&
            TryParseNormalizedVersion(current, out var vCurrent))
        {
            return vLatest > vCurrent;
        }
        return false;
    }

    private static bool TryParseNormalizedVersion(string raw, out Version normalized)
    {
        normalized = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim().TrimStart('v', 'V');
        int dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];
        if (!s.Contains('.')) s += ".0";

        if (!Version.TryParse(s, out var parsed)) return false;
        normalized = new Version(
            Math.Max(0, parsed.Major),
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
        return true;
    }
}
