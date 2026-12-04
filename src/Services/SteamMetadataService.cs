using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RobinHood.Models;

namespace RobinHood.Services;

public class SteamMetadataService
{
    private readonly HttpClient _http;
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    private static readonly Dictionary<string, string> SteamLangMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["English"] = "english",
        ["Arabic"] = "arabic",
        ["Bulgarian"] = "bulgarian",
        ["Simplified Chinese"] = "schinese",
        ["Traditional Chinese"] = "tchinese",
        ["Czech"] = "czech",
        ["Danish"] = "danish",
        ["Dutch"] = "dutch",
        ["Finnish"] = "finnish",
        ["French"] = "french",
        ["German"] = "german",
        ["Greek"] = "greek",
        ["Hungarian"] = "hungarian",
        ["Italian"] = "italian",
        ["Japanese"] = "japanese",
        ["Korean"] = "koreana",
        ["Norwegian"] = "norwegian",
        ["Polish"] = "polish",
        ["Portuguese - Portugal"] = "portuguese",
        ["Portuguese - Brazil"] = "brazilian",
        ["Romanian"] = "romanian",
        ["Russian"] = "russian",
        ["Spanish - Spain"] = "spanish",
        ["Spanish - Latin America"] = "latam",
        ["Swedish"] = "swedish",
        ["Thai"] = "thai",
        ["Turkish"] = "turkish",
        ["Ukrainian"] = "ukrainian",
        ["Vietnamese"] = "vietnamese"
    };

    public SteamMetadataService()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseProxy = true,
            MaxConnectionsPerServer = 8
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) RobinHood/1.7");
    }

    public static string CleanGameQueryName(string rawFolderName)
    {
        string s = rawFolderName;
        s = Regex.Replace(s, @"\[[^\]]*\]|\([^\)]*\)", " ");
        s = Regex.Replace(s, @"\b(v?\d+\.\d+[\.\d]*|build\s*\d+|repack|portable|goty|fitgirl|dodi|elamigos|codex|rune|tenoke|flt|goldberg|gse|x64|x86|win64|win32|pc|crack)\b", " ", RegexOptions.IgnoreCase);
        s = s.Replace('_', ' ').Replace('.', ' ').Replace('-', ' ');
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    public async Task<SteamGameMetadata?> SearchByNameAsync(string query, CancellationToken ct = default)
    {
        string clean = CleanGameQueryName(query);
        if (string.IsNullOrWhiteSpace(clean))
            return null;

        string url = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(clean)}&l=english&cc=US";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        if (!doc.RootElement.TryGetProperty("items", out var items) || items.GetArrayLength() == 0)
            return null;

        var first = items[0];
        string appId = first.TryGetProperty("id", out var idEl) ? idEl.GetInt64().ToString() : "";
        if (string.IsNullOrEmpty(appId))
            return null;

        var detailed = await FetchByAppIdAsync(appId, ct);
        if (detailed != null)
            return detailed;

        string tinyImg = first.TryGetProperty("tiny_image", out var ti) ? ti.GetString() ?? "" : "";
        return new SteamGameMetadata
        {
            AppId = appId,
            Name = first.TryGetProperty("name", out var n) ? n.GetString() ?? clean : clean,
            HeaderImageUrl = !string.IsNullOrWhiteSpace(tinyImg)
                ? tinyImg
                : $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg"
        };
    }

    public async Task<SteamGameMetadata?> FetchByAppIdAsync(string appId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(appId) || !long.TryParse(appId.Trim(), out _))
            return null;

        string url = $"https://store.steampowered.com/api/appdetails?appids={appId.Trim()}&l=english";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        if (!doc.RootElement.TryGetProperty(appId.Trim(), out var appRoot))
            return null;
        if (!appRoot.TryGetProperty("success", out var ok) || !ok.GetBoolean())
            return null;
        if (!appRoot.TryGetProperty("data", out var data))
            return null;

        var meta = new SteamGameMetadata
        {
            AppId = appId.Trim(),
            Name = data.TryGetProperty("name", out var n) ? n.GetString() ?? $"App {appId}" : $"App {appId}",
            HeaderImageUrl = data.TryGetProperty("header_image", out var img)
                ? img.GetString() ?? $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg"
                : $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg"
        };

        if (data.TryGetProperty("supported_languages", out var langEl))
        {
            string rawLangs = langEl.GetString() ?? string.Empty;
            string stripped = Regex.Replace(rawLangs, @"<.*?>|\*", "");
            foreach (var kv in SteamLangMap)
            {
                if (stripped.Contains(kv.Key, StringComparison.OrdinalIgnoreCase) &&
                    !meta.SupportedLanguages.Contains(kv.Value))
                {
                    meta.SupportedLanguages.Add(kv.Value);
                }
            }
        }
        if (meta.SupportedLanguages.Count == 0)
            meta.SupportedLanguages.Add("english");

        if (data.TryGetProperty("dlc", out var dlcArr) && dlcArr.ValueKind == JsonValueKind.Array)
        {
            int count = 0;
            foreach (var d in dlcArr.EnumerateArray())
            {
                if (count >= 80) break;
                string dlcId = d.GetInt64().ToString();
                meta.Dlcs.Add(new DlcEntry { Id = dlcId, Name = $"DLC_{dlcId}", Enabled = true });
                count++;
            }
        }

        return meta;
    }

    public async Task<int> ResolveRealDlcNamesAsync(
        IList<DlcEntry> dlcs,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        int resolved = 0;
        var targets = dlcs.Where(d => !string.IsNullOrWhiteSpace(d.Id) &&
                                      (string.IsNullOrWhiteSpace(d.Name) || d.Name.StartsWith("DLC_", StringComparison.OrdinalIgnoreCase)))
                          .Take(35)
                          .ToList();

        using var sem = new SemaphoreSlim(4);
        var tasks = targets.Select(async dlc =>
        {
            await sem.WaitAsync(ct);
            try
            {
                string url = $"https://store.steampowered.com/api/appdetails?appids={dlc.Id.Trim()}&filters=basic&l=english";
                using var resp = await _http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) return;

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                if (doc.RootElement.TryGetProperty(dlc.Id.Trim(), out var root) &&
                    root.TryGetProperty("success", out var ok) && ok.GetBoolean() &&
                    root.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("name", out var nameEl))
                {
                    string? realName = nameEl.GetString();
                    if (!string.IsNullOrWhiteSpace(realName))
                    {
                        dlc.Name = realName.Trim();
                        Interlocked.Increment(ref resolved);
                    }
                }
            }
            catch { }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks);
        log?.Invoke($"[STEAM] Resolved real names for {resolved}/{targets.Count} DLCs.");
        return resolved;
    }

    public async Task<List<AchievementPreviewItem>> FetchGlobalAchievementPercentagesAsync(string appId, CancellationToken ct = default)
    {
        var list = new List<AchievementPreviewItem>();
        if (string.IsNullOrWhiteSpace(appId) || !long.TryParse(appId.Trim(), out _))
            return list;

        string url = $"https://api.steampowered.com/ISteamUserStats/GetGlobalAchievementPercentagesForApp/v2/?gameid={appId.Trim()}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return list;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        if (doc.RootElement.TryGetProperty("achievementpercentages", out var root) &&
            root.TryGetProperty("achievements", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                string apiName = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                double pct = 0;
                if (el.TryGetProperty("percent", out var p))
                {
                    if (p.ValueKind == JsonValueKind.Number) pct = p.GetDouble();
                    else if (p.ValueKind == JsonValueKind.String) double.TryParse(p.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out pct);
                }

                if (!string.IsNullOrWhiteSpace(apiName))
                {
                    list.Add(new AchievementPreviewItem
                    {
                        ApiName = apiName,
                        DisplayName = apiName,
                        Description = "Fetched via public Steam Global Percentages API",
                        GlobalPercent = Math.Round(pct, 1)
                    });
                }
            }
        }

        return list.OrderByDescending(a => a.GlobalPercent).ToList();
    }

    public async Task<(int AchievementsCount, int StatsCount, List<AchievementPreviewItem> Items)> GenerateAchievementsAndStatsFilesAsync(
        string gameDir,
        string settingsDir,
        string appId,
        string? steamWebApiKey,
        RollbackJournalService journal,
        Action<string> log,
        CancellationToken ct = default)
    {
        var manifest = journal.LoadOrCreateManifest(gameDir);
        journal.EnsureDirectoryTracked(gameDir, manifest, settingsDir);
        var utf8 = new UTF8Encoding(false);

        var globalPercents = await FetchGlobalAchievementPercentagesAsync(appId, ct);
        var pctMap = globalPercents.ToDictionary(x => x.ApiName, x => x.GlobalPercent, StringComparer.OrdinalIgnoreCase);

        // If user provided a Steam Web API key, fetch full schema (displayName, description, hidden, icons, stats)
        if (!string.IsNullOrWhiteSpace(steamWebApiKey))
        {
            string schemaUrl = $"https://api.steampowered.com/ISteamUserStats/GetSchemaForGame/v2/?key={Uri.EscapeDataString(steamWebApiKey.Trim())}&appid={appId.Trim()}&l=english";
            using var resp = await _http.GetAsync(schemaUrl, ct);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

                if (doc.RootElement.TryGetProperty("game", out var gameEl) &&
                    gameEl.TryGetProperty("availableGameStats", out var statsRoot))
                {
                    var achJsonList = new List<Dictionary<string, object>>();
                    var previewItems = new List<AchievementPreviewItem>();
                    string imgDir = Path.Combine(settingsDir, "achievement_images");

                    if (statsRoot.TryGetProperty("achievements", out var achArr) && achArr.ValueKind == JsonValueKind.Array)
                    {
                        journal.EnsureDirectoryTracked(gameDir, manifest, imgDir);
                        foreach (var a in achArr.EnumerateArray())
                        {
                            string apiName = a.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
                            string disp = a.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? apiName : apiName;
                            string desc = a.TryGetProperty("description", out var ds) ? ds.GetString() ?? "" : "";
                            int hidden = a.TryGetProperty("hidden", out var hd) ? hd.GetInt32() : 0;
                            string iconUrl = a.TryGetProperty("icon", out var ic) ? ic.GetString() ?? "" : "";
                            string iconGrayUrl = a.TryGetProperty("icongray", out var ig) ? ig.GetString() ?? "" : "";

                            string iconRel = "";
                            string grayRel = "";
                            if (!string.IsNullOrWhiteSpace(iconUrl))
                            {
                                string fn = Path.GetFileName(new Uri(iconUrl).AbsolutePath);
                                iconRel = $"achievement_images/{fn}";
                                await TryDownloadIconTrackedAsync(iconUrl, Path.Combine(imgDir, fn), gameDir, manifest, journal, ct);
                            }
                            if (!string.IsNullOrWhiteSpace(iconGrayUrl))
                            {
                                string fn = Path.GetFileName(new Uri(iconGrayUrl).AbsolutePath);
                                grayRel = $"achievement_images/{fn}";
                                await TryDownloadIconTrackedAsync(iconGrayUrl, Path.Combine(imgDir, fn), gameDir, manifest, journal, ct);
                            }

                            pctMap.TryGetValue(apiName, out double pct);
                            achJsonList.Add(new Dictionary<string, object>
                            {
                                ["name"] = apiName,
                                ["displayName"] = disp,
                                ["description"] = desc,
                                ["hidden"] = hidden,
                                ["icon"] = iconRel,
                                ["icongray"] = grayRel,
                                ["unlock_percentage"] = Math.Round(pct, 1)
                            });

                            previewItems.Add(new AchievementPreviewItem
                            {
                                ApiName = apiName,
                                DisplayName = disp,
                                Description = desc,
                                GlobalPercent = Math.Round(pct, 1)
                            });
                        }

                        journal.WriteAllTextTracked(gameDir, manifest, Path.Combine(settingsDir, "achievements.json"),
                            JsonSerializer.Serialize(achJsonList, PrettyJson), utf8, log);
                        log($"[ACHIEVEMENTS] Generated full achievements.json ({achJsonList.Count} items + icons) via Steam Web API.");
                    }

                    int statsCount = 0;
                    if (statsRoot.TryGetProperty("stats", out var stArr) && stArr.ValueKind == JsonValueKind.Array)
                    {
                        var statsJsonList = new List<Dictionary<string, object>>();
                        foreach (var s in stArr.EnumerateArray())
                        {
                            string sName = s.TryGetProperty("name", out var sn) ? sn.GetString() ?? "" : "";
                            string defVal = s.TryGetProperty("defaultvalue", out var dv) ? dv.ToString() : "0";
                            if (!string.IsNullOrWhiteSpace(sName))
                            {
                                statsJsonList.Add(new Dictionary<string, object>
                                {
                                    ["name"] = sName,
                                    ["type"] = "int",
                                    ["default"] = defVal,
                                    ["global"] = "0"
                                });
                            }
                        }

                        if (statsJsonList.Count > 0)
                        {
                            journal.WriteAllTextTracked(gameDir, manifest, Path.Combine(settingsDir, "stats.json"),
                                JsonSerializer.Serialize(statsJsonList, PrettyJson), utf8, log);
                            statsCount = statsJsonList.Count;
                            log($"[STATS] Generated stats.json ({statsCount} stats).");
                        }
                    }

                    journal.SaveManifest(gameDir, manifest);
                    return (achJsonList.Count, statsCount, previewItems);
                }
            }
        }

        // Public no-key fallback: build valid GBE Fork achievements.json using Global Percentages API!
        if (globalPercents.Count > 0)
        {
            var fallbackList = globalPercents.Select(a => new Dictionary<string, object>
            {
                ["name"] = a.ApiName,
                ["displayName"] = a.DisplayName,
                ["description"] = "",
                ["hidden"] = 0,
                ["unlock_percentage"] = a.GlobalPercent
            }).ToList();

            journal.WriteAllTextTracked(gameDir, manifest, Path.Combine(settingsDir, "achievements.json"),
                JsonSerializer.Serialize(fallbackList, PrettyJson), utf8, log);
            journal.SaveManifest(gameDir, manifest);
            log($"[ACHIEVEMENTS] Generated achievements.json ({fallbackList.Count} entries with unlock_percentage) via public API (no key needed).");
        }
        else
        {
            log("[ACHIEVEMENTS] No achievements returned by Steam for this AppID.");
        }

        return (globalPercents.Count, 0, globalPercents);
    }

    private async Task TryDownloadIconTrackedAsync(string url, string destPath, string gameDir, RollbackManifest manifest, RollbackJournalService journal, CancellationToken ct)
    {
        try
        {
            if (File.Exists(destPath)) return;
            byte[] bytes = await _http.GetByteArrayAsync(url, ct);
            journal.PrepareFileForWrite(gameDir, manifest, destPath);
            await File.WriteAllBytesAsync(destPath, bytes, ct);
        }
        catch { }
    }
}
