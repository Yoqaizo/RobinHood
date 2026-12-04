using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RobinHood.Models;

namespace RobinHood.Services;

public class CoverImageCacheService
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private readonly HttpClient _http;
    private readonly string _cacheDir;
    private readonly SemaphoreSlim _downloadGate = new(6, 6);
    private readonly ConcurrentDictionary<string, (ImageSource Cover, ImageSource Thumb)> _memoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<(ImageSource? Cover, ImageSource? Thumb)>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public CoverImageCacheService()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            UseProxy = true,
            MaxConnectionsPerServer = 12
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) RobinHood/1.7");
        _http.DefaultRequestHeaders.Accept.ParseAdd("image/jpeg,image/png,image/webp,image/*,*/*;q=0.8");

        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _cacheDir = Path.Combine(localApp, "RobinHood", "CoverCache");
        Directory.CreateDirectory(_cacheDir);
    }

    public async Task HydrateGameCoverAsync(ManagedGameEntry game, bool forceRefresh = false, CancellationToken ct = default)
    {
        string cleanAppId = StorageService.NormalizeSteamAppId(game.AppId);
        string url = game.CoverImageUrl?.Trim() ?? string.Empty;

        // If we have an AppId but empty CoverImageUrl, populate a valid default URL immediately
        if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrEmpty(cleanAppId))
            url = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{cleanAppId}/header.jpg";

        string cacheKey = BuildCacheKey(cleanAppId, url);
        if (string.IsNullOrEmpty(cacheKey))
        {
            // No Steam AppId and no URL — try local executable icon fallback for thumbnail
            TryAssignExeIconFallback(game);
            return;
        }

        if (!forceRefresh && _memoryCache.TryGetValue(cacheKey, out var cachedPair))
        {
            ApplyBitmapsToGame(game, cachedPair.Cover, cachedPair.Thumb);
            return;
        }

        // Deduplicate concurrent loads for the same game/AppID
        var task = _inFlight.GetOrAdd(cacheKey, _ => LoadOrDownloadInternalAsync(cacheKey, cleanAppId, url, forceRefresh, ct));
        try
        {
            var (cover, thumb) = await task;
            if (cover != null)
            {
                ApplyBitmapsToGame(game, cover, thumb ?? cover);
            }
            else
            {
                TryAssignExeIconFallback(game);
            }
        }
        finally
        {
            _inFlight.TryRemove(cacheKey, out _);
        }
    }

    public async Task HydrateLibraryCoversAsync(IEnumerable<ManagedGameEntry> games, CancellationToken ct = default)
    {
        var list = games.ToList();
        if (list.Count == 0) return;

        // Pass 1: Instant disk/memory hydration (loads all already-cached covers in milliseconds!)
        var missing = new List<ManagedGameEntry>();
        foreach (var g in list)
        {
            if (ct.IsCancellationRequested) return;
            if (!TryLoadFromMemoryOrDiskFast(g))
                missing.Add(g);
        }

        // Pass 2: Parallel multi-CDN download for any uncached covers
        if (missing.Count > 0)
        {
            var tasks = missing.Select(g => HydrateGameCoverAsync(g, forceRefresh: false, ct));
            await Task.WhenAll(tasks);
        }
    }

    private bool TryLoadFromMemoryOrDiskFast(ManagedGameEntry game)
    {
        string cleanAppId = StorageService.NormalizeSteamAppId(game.AppId);
        string url = game.CoverImageUrl?.Trim() ?? string.Empty;
        string cacheKey = BuildCacheKey(cleanAppId, url);
        if (string.IsNullOrEmpty(cacheKey))
        {
            TryAssignExeIconFallback(game);
            return true;
        }

        if (_memoryCache.TryGetValue(cacheKey, out var pair))
        {
            ApplyBitmapsToGame(game, pair.Cover, pair.Thumb);
            return true;
        }

        string diskPath = GetDiskCachePath(cacheKey);
        if (File.Exists(diskPath))
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(diskPath);
                if (IsValidImageBytes(bytes))
                {
                    var decoded = DecodeFrozenPair(bytes);
                    if (decoded.Cover != null)
                    {
                        var finalThumb = decoded.Thumb ?? decoded.Cover;
                        _memoryCache[cacheKey] = (decoded.Cover, finalThumb);
                        ApplyBitmapsToGame(game, decoded.Cover, finalThumb);
                        return true;
                    }
                }
                else
                {
                    try { File.Delete(diskPath); } catch { }
                }
            }
            catch { }
        }

        return false;
    }

    private async Task<(ImageSource? Cover, ImageSource? Thumb)> LoadOrDownloadInternalAsync(
        string cacheKey,
        string appId,
        string primaryUrl,
        bool forceRefresh,
        CancellationToken ct)
    {
        string diskPath = GetDiskCachePath(cacheKey);

        // 1. Check disk cache first (off UI thread)
        if (!forceRefresh && File.Exists(diskPath))
        {
            try
            {
                byte[] diskBytes = await File.ReadAllBytesAsync(diskPath, ct);
                if (IsValidImageBytes(diskBytes))
                {
                    var decoded = DecodeFrozenPair(diskBytes);
                    if (decoded.Cover != null)
                    {
                        var thumb = decoded.Thumb ?? decoded.Cover;
                        _memoryCache[cacheKey] = (decoded.Cover, thumb);
                        return (decoded.Cover, thumb);
                    }
                }
                else
                {
                    try { File.Delete(diskPath); } catch { }
                }
            }
            catch { }
        }

        // 2. Build prioritized multi-CDN mirror list
        var candidates = BuildCandidateUrls(appId, primaryUrl);
        if (candidates.Count == 0)
            return (null, null);

        await _downloadGate.WaitAsync(ct);
        try
        {
            foreach (string candidateUrl in candidates)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attemptCts.CancelAfter(TimeSpan.FromSeconds(6));

                    using var resp = await _http.GetAsync(candidateUrl, HttpCompletionOption.ResponseContentRead, attemptCts.Token);
                    if (!resp.IsSuccessStatusCode) continue;

                    byte[] data = await resp.Content.ReadAsByteArrayAsync(attemptCts.Token);
                    if (!IsValidImageBytes(data)) continue;

                    var decoded = DecodeFrozenPair(data);
                    if (decoded.Cover == null) continue;

                    var thumb = decoded.Thumb ?? decoded.Cover;
                    _memoryCache[cacheKey] = (decoded.Cover, thumb);

                    // Save to persistent disk cache atomically
                    try
                    {
                        Directory.CreateDirectory(_cacheDir);
                        string tmp = diskPath + ".tmp";
                        await File.WriteAllBytesAsync(tmp, data, CancellationToken.None);
                        File.Move(tmp, diskPath, overwrite: true);
                    }
                    catch { }

                    return (decoded.Cover, thumb);
                }
                catch
                {
                    // Try next CDN mirror
                }
            }
        }
        finally
        {
            _downloadGate.Release();
        }

        return (null, null);
    }

    private static List<string> BuildCandidateUrls(string appId, string primaryUrl)
    {
        var urls = new List<string>();

        if (!string.IsNullOrWhiteSpace(primaryUrl) &&
            (primaryUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
             primaryUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
        {
            urls.Add(primaryUrl);

            // Mirror hashed Steam CDN URLs across Fastly <-> Akamai <-> Cloudflare
            if (primaryUrl.Contains("shared.akamai.steamstatic.com", StringComparison.OrdinalIgnoreCase))
            {
                urls.Add(primaryUrl.Replace("shared.akamai.steamstatic.com", "shared.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase));
            }
            else if (primaryUrl.Contains("shared.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase))
            {
                urls.Add(primaryUrl.Replace("shared.fastly.steamstatic.com", "shared.akamai.steamstatic.com", StringComparison.OrdinalIgnoreCase));
            }
        }

        if (!string.IsNullOrEmpty(appId))
        {
            urls.Add($"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg");
            urls.Add($"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg");
            urls.Add($"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}/header.jpg");
            urls.Add($"https://steamcdn-a.akamaihd.net/steam/apps/{appId}/header.jpg");
            urls.Add($"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/capsule_616x353.jpg");
            urls.Add($"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/capsule_616x353.jpg");
            urls.Add($"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900.jpg");
        }

        return urls.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsValidImageBytes(byte[] data)
    {
        if (data == null || data.Length < 256) return false;
        // JPEG (FF D8 FF), PNG (89 50 4E 47), WEBP (RIFF....WEBP), GIF (47 49 46)
        bool isJpeg = data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
        bool isPng = data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47;
        bool isWebp = data.Length > 12 && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
                      && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P';
        bool isGif = data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F';
        return isJpeg || isPng || isWebp || isGif;
    }

    private static (ImageSource? Cover, ImageSource? Thumb) DecodeFrozenPair(byte[] bytes)
    {
        try
        {
            var cover = new BitmapImage();
            using (var ms = new MemoryStream(bytes, writable: false))
            {
                cover.BeginInit();
                cover.CacheOption = BitmapCacheOption.OnLoad;
                cover.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                cover.StreamSource = ms;
                cover.EndInit();
            }
            cover.Freeze();

            var thumb = new BitmapImage();
            using (var ms2 = new MemoryStream(bytes, writable: false))
            {
                thumb.BeginInit();
                thumb.CacheOption = BitmapCacheOption.OnLoad;
                thumb.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                thumb.DecodePixelWidth = 48;
                thumb.StreamSource = ms2;
                thumb.EndInit();
            }
            thumb.Freeze();

            return (cover, thumb);
        }
        catch
        {
            return (null, null);
        }
    }

    private static void TryAssignExeIconFallback(ManagedGameEntry game)
    {
        if (game.ThumbnailBitmap != null) return;
        if (string.IsNullOrWhiteSpace(game.ExecutablePath) || !File.Exists(game.ExecutablePath)) return;

        try
        {
            if (ExtractIconExW(game.ExecutablePath, 0, out IntPtr hLarge, out IntPtr hSmall, 1) > 0)
            {
                IntPtr hUse = hLarge != IntPtr.Zero ? hLarge : hSmall;
                if (hUse != IntPtr.Zero)
                {
                    var iconBmp = Imaging.CreateBitmapSourceFromHIcon(hUse, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    iconBmp.Freeze();
                    ApplyBitmapsToGame(game, game.CoverBitmap, iconBmp);
                }
                if (hLarge != IntPtr.Zero) DestroyIcon(hLarge);
                if (hSmall != IntPtr.Zero) DestroyIcon(hSmall);
            }
        }
        catch { }
    }

    private static void ApplyBitmapsToGame(ManagedGameEntry game, ImageSource? cover, ImageSource? thumb)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp == null || disp.CheckAccess())
        {
            if (cover != null) game.CoverBitmap = cover;
            if (thumb != null) game.ThumbnailBitmap = thumb;
        }
        else
        {
            disp.BeginInvoke(() =>
            {
                if (cover != null) game.CoverBitmap = cover;
                if (thumb != null) game.ThumbnailBitmap = thumb;
            });
        }
    }

    private static string BuildCacheKey(string appId, string url)
    {
        if (!string.IsNullOrEmpty(appId))
            return $"app_{appId}";
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return "url_" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private string GetDiskCachePath(string cacheKey) => Path.Combine(_cacheDir, cacheKey + ".img");
}
