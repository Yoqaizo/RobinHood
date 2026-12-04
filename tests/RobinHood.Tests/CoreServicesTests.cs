using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using RobinHood.Models;
using RobinHood.Services;
using Xunit;

namespace RobinHood.Tests;

public class CoreServicesTests : IDisposable
{
    private readonly string _tempRoot;

    public CoreServicesTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "RobinHood_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void StorageService_NormalizeSteamAppId_ExtractsNumericIdsCleanly()
    {
        Assert.Equal("1245620", StorageService.NormalizeSteamAppId("1245620"));
        Assert.Equal("730", StorageService.NormalizeSteamAppId("https://store.steampowered.com/app/730/CounterStrike_2/"));
        Assert.Equal(string.Empty, StorageService.NormalizeSteamAppId("0"));
        Assert.Equal(string.Empty, StorageService.NormalizeSteamAppId("not-an-id"));
    }

    [Fact]
    public void StorageService_AtomicSaveAndBackupRoundtrip_WorksCleanly()
    {
        string dirA = Path.Combine(_tempRoot, "StoreA");
        string dirB = Path.Combine(_tempRoot, "StoreB");
        var storageA = new StorageService(dirA);

        var prefs = new AppPreferences
        {
            ActiveTheme = "RobinForest",
            ActiveAppIcon = "red",
            UiLanguage = "fa",
            MinimizeToTray = true,
            HideActivityConsole = true
        };
        storageA.SavePreferences(prefs);

        var games = new List<ManagedGameEntry>
        {
            new() { Name = "Elden Ring", AppId = "1245620", LaunchArguments = "-dx11", RunAsAdmin = true }
        };
        storageA.SaveLibrary(games);

        string zipPath = Path.Combine(_tempRoot, "backup.zip");
        storageA.ExportAppConfigBackup(zipPath);
        Assert.True(File.Exists(zipPath));

        var storageB = new StorageService(dirB);
        var (prefsRestored, gamesRestored) = storageB.ImportAppConfigBackup(zipPath);
        Assert.True(prefsRestored);
        Assert.Equal(1, gamesRestored);

        var loadedPrefs = storageB.LoadPreferences();
        var loadedGames = storageB.LoadLibrary();
        Assert.Equal("RobinForest", loadedPrefs.ActiveTheme);
        Assert.Equal("red", loadedPrefs.ActiveAppIcon);
        Assert.True(loadedPrefs.HideActivityConsole);
        Assert.Single(loadedGames);
        Assert.Equal("-dx11", loadedGames[0].LaunchArguments);
        Assert.True(loadedGames[0].RunAsAdmin);
    }

    [Fact]
    public void RollbackJournalService_FullRollback_RestoresOriginalAndRemovesCreatedFiles()
    {
        string gameDir = Path.Combine(_tempRoot, "SampleGame");
        Directory.CreateDirectory(gameDir);

        string origDll = Path.Combine(gameDir, "steam_api64.dll");
        File.WriteAllText(origDll, "ORIGINAL_STEAM_DLL_BYTES");

        string fakeGbeDll = Path.Combine(_tempRoot, "gbe_steam_api64.dll");
        File.WriteAllText(fakeGbeDll, "GBE_FORK_DLL_BYTES");

        var journal = new RollbackJournalService();
        var manifest = journal.LoadOrCreateManifest(gameDir);

        journal.CopyFileTracked(gameDir, manifest, fakeGbeDll, origDll, _ => { });
        string settingsDir = Path.Combine(gameDir, "steam_settings");
        journal.EnsureDirectoryTracked(gameDir, manifest, settingsDir);
        string appIdFile = Path.Combine(settingsDir, "steam_appid.txt");
        journal.WriteAllTextTracked(gameDir, manifest, appIdFile, "1245620", new UTF8Encoding(false), _ => { });
        journal.SaveManifest(gameDir, manifest);

        Assert.Equal("GBE_FORK_DLL_BYTES", File.ReadAllText(origDll));
        Assert.True(File.Exists(origDll + RollbackJournalService.BackupSuffix));
        Assert.True(File.Exists(appIdFile));

        var summary = journal.RollbackAllChangesSync(gameDir, _ => { });
        Assert.Equal(1, summary.RestoredFiles);
        Assert.Equal(1, summary.DeletedCreatedFiles);
        Assert.Equal("ORIGINAL_STEAM_DLL_BYTES", File.ReadAllText(origDll));
        Assert.False(File.Exists(appIdFile));
        Assert.False(Directory.Exists(settingsDir));
        Assert.False(File.Exists(origDll + RollbackJournalService.BackupSuffix));
    }

    [Fact]
    public void GameScannerService_ReadsLocalAppIdAndSkipsSpacewar480()
    {
        string gameDir = Path.Combine(_tempRoot, "MyGame");
        Directory.CreateDirectory(gameDir);

        // Write dummy 480 in root steam_appid.txt, and real AppID in steam_emu.ini
        File.WriteAllText(Path.Combine(gameDir, "steam_appid.txt"), "480");
        File.WriteAllText(Path.Combine(gameDir, "steam_emu.ini"), "[Settings]\nAppId=2358720\n");

        var scanner = new GameScannerService();
        var entry = scanner.ScanGameFolder(gameDir, new GbeConfigProfile());
        Assert.Equal("2358720", entry.AppId);
    }

    [Fact]
    public void PatcherAndConfigReader_IniRoundtrip_PreservesSettings()
    {
        string settingsDir = Path.Combine(_tempRoot, "steam_settings");
        Directory.CreateDirectory(settingsDir);

        var original = new GbeConfigProfile
        {
            AccountName = "Yoqaizo",
            AccountSteamId = "76561198123456789",
            Language = "english",
            ListenPort = 48123,
            DisableLanOnly = true,
            EnableExperimentalOverlay = true,
            UnlockAllDlcs = true
        };

        File.WriteAllText(Path.Combine(settingsDir, "configs.user.ini"), PatcherService.BuildConfigsUserIni(original));
        File.WriteAllText(Path.Combine(settingsDir, "configs.main.ini"), PatcherService.BuildConfigsMainIni(original));
        File.WriteAllText(Path.Combine(settingsDir, "configs.app.ini"), PatcherService.BuildConfigsAppIni(original));
        File.WriteAllText(Path.Combine(settingsDir, "configs.overlay.ini"), PatcherService.BuildConfigsOverlayIni(original));

        var loaded = new GbeConfigProfile();
        var reader = new ConfigReaderService();
        bool ok = reader.TryLoadFromSteamSettings(settingsDir, loaded, _tempRoot);

        Assert.True(ok);
        Assert.Equal("Yoqaizo", loaded.AccountName);
        Assert.Equal("76561198123456789", loaded.AccountSteamId);
        Assert.Equal(48123, loaded.ListenPort);
        Assert.True(loaded.DisableLanOnly);
        Assert.True(loaded.EnableExperimentalOverlay);
    }

    [Fact]
    public void AppUpdateService_VersionComparisonAndSha256Parsing_WorksCleanly()
    {
        Assert.True(AppUpdateService.IsNewerVersion("1.0", "0.9"));
        Assert.True(AppUpdateService.IsNewerVersion("v0.9.1", "0.9"));
        Assert.False(AppUpdateService.IsNewerVersion("0.9.0", "0.9"));
        Assert.False(AppUpdateService.IsNewerVersion("0.9", "0.9"));
        Assert.False(AppUpdateService.IsNewerVersion("0.8.5", "0.9"));

        string sampleSums = "abcdef1234567890  RobinHood-Setup-v2.0.0.exe\n999999  RobinHood-Portable-v2.0.0-win-x64.zip\n";
        Assert.Equal("abcdef1234567890", AppUpdateService.ParseExpectedSha256(sampleSums, "RobinHood-Setup-v2.0.0.exe"));
        Assert.Null(AppUpdateService.ParseExpectedSha256(sampleSums, "nonexistent.exe"));
    }

    [Fact]
    public void LanNetworkService_ClassifiesVpnAndLanIpsAccurately()
    {
        Assert.Equal("Radmin VPN", LanNetworkService.ClassifyPeerAddress("26.142.10.5"));
        Assert.Equal("Hamachi", LanNetworkService.ClassifyPeerAddress("25.88.12.4"));
        Assert.Equal("Tailscale / VPN", LanNetworkService.ClassifyPeerAddress("100.64.0.9"));
        Assert.Equal("Local LAN", LanNetworkService.ClassifyPeerAddress("192.168.1.42"));
    }

    [Fact]
    public void GuideContentService_ReturnsLocalizedItemsAndSupportsSearch()
    {
        var enHome = GuideContentService.GetItems("en", "Home");
        var faHome = GuideContentService.GetItems("fa", "Home");
        Assert.NotEmpty(enHome);
        Assert.NotEmpty(faHome);

        var radminHits = GuideContentService.GetItems("en", "Home", "Radmin");
        Assert.NotEmpty(radminHits);
    }

    [Fact]
    public void BuiltInEngineService_FingerprintsEmbeddedPayloadAndUnpacksLazily()
    {
        string root = Path.Combine(_tempRoot, "EngineRootA");
        var service = new BuiltInEngineService(root);

        // The embedded payload must resolve and produce a stable 8-char SHA-256 fingerprint.
        Assert.Equal(8, service.Fingerprint.Length);
        Assert.Matches("^[0-9a-f]{8}$", service.Fingerprint);
        Assert.Equal($"builtin-{service.Fingerprint}", service.VersionTag);
        Assert.Equal(Path.Combine(root, service.Fingerprint), service.EngineDirectory);

        // Nothing is unpacked until the engine is actually requested.
        Assert.False(Directory.Exists(service.EngineDirectory));
        Assert.Null(service.TryPeekReadyEngine());

        var engine = service.EnsureEngineReady();

        Assert.True(Directory.Exists(service.EngineDirectory));
        Assert.Empty(service.GetMissingFiles(service.EngineDirectory));
        Assert.True(engine.IsValid);
        Assert.Equal(service.VersionTag, engine.VersionTag);
        Assert.Equal(service.EngineDirectory, engine.InstallDirectory);
        Assert.NotNull(service.TryPeekReadyEngine());
    }

    [Fact]
    public void BuiltInEngineService_PopulatesEveryRequiredBinaryPath()
    {
        var service = new BuiltInEngineService(Path.Combine(_tempRoot, "EngineRootB"));
        var engine = service.EnsureEngineReady();

        var required = new (string Name, string? Path)[]
        {
            (nameof(engine.ExperimentalDll64), engine.ExperimentalDll64),
            (nameof(engine.ExperimentalDll32), engine.ExperimentalDll32),
            (nameof(engine.ExperimentalStubClient64), engine.ExperimentalStubClient64),
            (nameof(engine.ExperimentalStubClient32), engine.ExperimentalStubClient32),
            (nameof(engine.RegularDll64), engine.RegularDll64),
            (nameof(engine.RegularDll32), engine.RegularDll32),
            (nameof(engine.SteamClient64), engine.SteamClient64),
            (nameof(engine.SteamClient32), engine.SteamClient32),
            (nameof(engine.OverlayRenderer64), engine.OverlayRenderer64),
            (nameof(engine.OverlayRenderer32), engine.OverlayRenderer32),
            (nameof(engine.ColdLoader64), engine.ColdLoader64),
            (nameof(engine.ColdLoader32), engine.ColdLoader32),
            (nameof(engine.ExtraDrmDll64), engine.ExtraDrmDll64),
            (nameof(engine.ExtraDrmDll32), engine.ExtraDrmDll32),
            (nameof(engine.SteamOldLibDll), engine.SteamOldLibDll),
            (nameof(engine.LobbyConnect64), engine.LobbyConnect64),
            (nameof(engine.LobbyConnect32), engine.LobbyConnect32)
        };

        foreach (var (name, path) in required)
        {
            Assert.False(string.IsNullOrEmpty(path), $"{name} was not populated by the built-in engine.");
            Assert.True(File.Exists(path), $"{name} points at a missing file: {path}");
            Assert.True(new FileInfo(path!).Length > 0, $"{name} is empty on disk: {path}");
        }

        // Experimental and regular steam_api DLLs must stay distinct real binaries, never aliases.
        Assert.NotEqual(engine.ExperimentalDll64, engine.RegularDll64);
        Assert.NotEqual(engine.ExperimentalDll32, engine.RegularDll32);

        // Default overlay notification sounds ship with the engine.
        Assert.False(string.IsNullOrEmpty(engine.ExampleSoundsDir));
        Assert.True(Directory.Exists(engine.ExampleSoundsDir));
        Assert.True(File.Exists(Path.Combine(engine.ExampleSoundsDir!, "overlay_achievement_notification.wav")));
        Assert.True(File.Exists(Path.Combine(engine.ExampleSoundsDir!, "overlay_friend_notification.wav")));
    }

    [Fact]
    public void BuiltInEngineService_SelfHealsDeletedBinariesAndPrunesStaleBuilds()
    {
        string root = Path.Combine(_tempRoot, "EngineRootC");
        var service = new BuiltInEngineService(root);

        // A stale engine build from a previous payload must be pruned on the next prepare.
        string staleDir = Path.Combine(root, "deadbeef");
        Directory.CreateDirectory(staleDir);
        File.WriteAllText(Path.Combine(staleDir, "old_steam_api64.dll"), "STALE");

        var first = service.EnsureEngineReady();
        Assert.False(Directory.Exists(staleDir));

        // Delete a binary and truncate another, exactly like an antivirus quarantine would.
        string deleted = first.LobbyConnect64!;
        string truncated = first.OverlayRenderer64!;
        long originalLength = new FileInfo(truncated).Length;

        File.Delete(deleted);
        File.WriteAllBytes(truncated, Array.Empty<byte>());

        var missing = service.GetMissingFiles(service.EngineDirectory);
        Assert.Equal(2, missing.Count);
        Assert.Null(service.TryPeekReadyEngine());

        // The next request transparently re-extracts only what went missing.
        var healed = service.EnsureEngineReady();

        Assert.Empty(service.GetMissingFiles(service.EngineDirectory));
        Assert.True(healed.IsValid);
        Assert.True(File.Exists(deleted));
        Assert.Equal(originalLength, new FileInfo(truncated).Length);
        Assert.Equal(first.VersionTag, healed.VersionTag);
    }
}
