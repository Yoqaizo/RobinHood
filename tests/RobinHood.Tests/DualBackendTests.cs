using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RobinHood.Models;
using RobinHood.Services;
using Xunit;

namespace RobinHood.Tests;

/// <summary>
/// Tests for the 0.9.2 dual-backend work: migration, engine selection rules, payload integrity,
/// Legacy Stable configuration and deployment, backend transitions, rollback safety, INI merging
/// and update verification. Everything runs in temporary folders; no real game is touched.
///
/// NOTE on Legacy fixtures: these tests build a small SYNTHETIC Legacy payload in memory (fake PE
/// headers) to exercise extraction, hashing and deployment logic. It is a test fixture only and is
/// never shipped; the real Legacy payload is built from third_party\goldberg_emulator.
/// </summary>
public class DualBackendTests : IDisposable
{
    private readonly string _root;

    public DualBackendTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "RobinHood_Dual_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Minimal valid PE header for the given architecture, padded with a marker.</summary>
    private static byte[] FakePe(bool x64, string marker, int size = 4096)
    {
        var b = new byte[size];
        b[0] = (byte)'M'; b[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(b, 0x3C);
        b[0x80] = (byte)'P'; b[0x81] = (byte)'E';
        BitConverter.GetBytes((ushort)(x64 ? 0x8664 : 0x014c)).CopyTo(b, 0x84);
        var m = Encoding.ASCII.GetBytes(marker);
        m.CopyTo(b, 0x200);
        return b;
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>Builds a payload ZIP plus a matching manifest, like tools\engine-manifest.ps1 does.</summary>
    private static (byte[] Zip, byte[] Manifest) BuildPayload(string engineId, Dictionary<string, byte[]> files)
    {
        byte[] zip;
        using (var ms = new MemoryStream())
        {
            using (var za = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (path, data) in files)
                {
                    using var s = za.CreateEntry(path).Open();
                    s.Write(data);
                }
            }
            zip = ms.ToArray();
        }

        var manifest = new
        {
            schemaVersion = 1,
            engine = engineId,
            displayName = engineId,
            payloadSha256 = Sha(zip),
            files = files.Select(f => new { path = f.Key, size = (long)f.Value.Length, sha256 = Sha(f.Value), arch = "x" }).ToList()
        };
        return (zip, JsonSerializer.SerializeToUtf8Bytes(manifest));
    }

    private static EnginePayload PayloadFrom(string engineId, byte[] zip, byte[] manifest) =>
        new(engineId, () => new MemoryStream(zip), () => new MemoryStream(manifest));

    private static readonly byte[] LegacyX86 = FakePe(false, "LEGACY-GOLDBERG-X86");
    private static readonly byte[] LegacyX64 = FakePe(true, "LEGACY-GOLDBERG-X64");

    private LegacyEngineService FixtureLegacyEngine(string name = "Legacy")
    {
        var (zip, manifest) = BuildPayload("legacy-stable", new Dictionary<string, byte[]>
        {
            ["x86/steam_api.dll"] = LegacyX86,
            ["x64/steam_api64.dll"] = LegacyX64
        });
        return new LegacyEngineService(Path.Combine(_root, name), PayloadFrom("legacy-stable", zip, manifest));
    }

    /// <summary>A fake game with a genuine-looking 64-bit steam_api64.dll and an exe.</summary>
    private ManagedGameEntry FakeGame(string name)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "steam_api64.dll"), FakePe(true, "GENUINE-VALVE-STEAM-API SteamUser021 SteamFriends017"));
        File.WriteAllBytes(Path.Combine(dir, "Game.exe"), FakePe(true, "GAME-EXE"));
        var game = new GameScannerService().ScanGameFolder(dir, new GbeConfigProfile());
        game.AppId = "480";
        return game;
    }

    // ------------------------------------------------------------------ migration & persistence

    [Fact]
    public void Migration_OldLibraryRecords_KeepPatchModeIntsAndBecomeNextGen()
    {
        string dir = Path.Combine(_root, "Store");
        Directory.CreateDirectory(dir);
        // Exactly what 0.9.1 wrote: integer PatchMode, no backend fields at all.
        File.WriteAllText(Path.Combine(dir, "library.json"), """
        [
          { "Name": "Exp", "GameDirectory": "C:\\G1", "PatchMode": 0, "IsPatched": true,  "CoreVersionUsed": "builtin-a316d668" },
          { "Name": "Reg", "GameDirectory": "C:\\G2", "PatchMode": 1, "IsPatched": true,  "CoreVersionUsed": "builtin-a316d668" },
          { "Name": "Cold", "GameDirectory": "C:\\G3", "PatchMode": 2, "IsPatched": false }
        ]
        """);

        var games = new StorageService(dir).LoadLibrary();

        Assert.Equal(3, games.Count);
        Assert.All(games, g => Assert.Equal(EngineBackend.NextGen, g.Backend));
        Assert.Equal(PatchMode.ExperimentalOverlay, games[0].PatchMode);
        Assert.Equal(PatchMode.RegularStable, games[1].PatchMode);
        Assert.Equal(PatchMode.ColdClientLoader, games[2].PatchMode);

        Assert.Equal(EngineBackend.NextGen, games[0].AppliedBackend);
        Assert.Equal(PatchMode.ExperimentalOverlay, games[0].AppliedPatchMode);
        Assert.Equal(DeploymentState.Unknown, games[0].DeploymentState);
        Assert.Equal("a316d668", games[0].AppliedEngineFingerprint);
        Assert.Equal(PatchMode.RegularStable, games[1].AppliedPatchMode);

        Assert.Null(games[2].AppliedBackend);           // never patched: nothing applied
        Assert.DoesNotContain(games, g => g.Backend == EngineBackend.LegacyStable); // never auto-migrated to Legacy
    }

    [Fact]
    public void Persistence_BackendAndAppliedState_SurviveSaveAndReload()
    {
        string dir = Path.Combine(_root, "Store2");
        var store = new StorageService(dir);
        var g = new ManagedGameEntry
        {
            Name = "Persist", PatchMode = PatchMode.ColdClientLoader, Backend = EngineBackend.LegacyStable,
            IsPatched = true, AppliedBackend = EngineBackend.LegacyStable, AppliedEngineFingerprint = "deadbeef",
            AppliedArchitecture = "x86+x64", DeploymentState = DeploymentState.Deployed, AppliedAt = new DateTime(2026, 12, 1)
        };
        store.SaveLibrary(new[] { g });

        var back = new StorageService(dir).LoadLibrary().Single();
        Assert.Equal(EngineBackend.LegacyStable, back.Backend);
        Assert.Equal(PatchMode.ColdClientLoader, back.PatchMode); // desired Next-Gen mode is kept for later
        Assert.Equal(EngineBackend.LegacyStable, back.AppliedBackend);
        Assert.Null(back.AppliedPatchMode);
        Assert.Equal("x86+x64", back.AppliedArchitecture);
        Assert.Equal(DeploymentState.Deployed, back.DeploymentState);
        Assert.False(back.RequiresPatchTransition);

        back.Backend = EngineBackend.NextGen; // selector change only
        Assert.True(back.RequiresPatchTransition);
        Assert.Equal(EngineBackend.LegacyStable, back.AppliedBackend); // applied state is untouched
    }

    [Fact]
    public void Storage_UnreadableLibrary_IsPreservedNotLost()
    {
        string dir = Path.Combine(_root, "Store3");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "library.json"), "{ this is not json");
        var store = new StorageService(dir);

        var games = store.LoadLibrary();

        Assert.Empty(games);
        Assert.True(store.LastLibraryLoadFailed);
        Assert.NotNull(store.LastLibraryBackupPath);
        Assert.Equal("{ this is not json", File.ReadAllText(store.LastLibraryBackupPath!));
    }

    // ------------------------------------------------------------------ selection rules

    [Fact]
    public void SelectionState_NoDefault_LegacyClearsMode_NextGenNeedsMode_ResolvesOnce()
    {
        var st = new EngineSelectionState(legacyAvailable: true);
        Assert.Null(st.Backend);
        Assert.False(st.CanConfirm);                       // nothing pre-selected

        Assert.True(st.SelectNextGen());
        Assert.True(st.ShowNextGenModes);
        Assert.False(st.CanConfirm);                       // Next-Gen needs a mode

        Assert.True(st.SelectMode(PatchMode.ColdClientLoader));
        Assert.True(st.CanConfirm);

        Assert.True(st.SelectLegacy());
        Assert.Null(st.NextGenMode);                       // Legacy clears the sub-selection
        Assert.False(st.ShowNextGenModes);
        Assert.True(st.CanConfirm);

        Assert.True(st.TryConfirm(out var sel));
        Assert.Equal(EngineSelection.Legacy, sel);
        Assert.False(st.TryConfirm(out _));                // duplicate submission ignored
        Assert.False(st.Cancel());                         // already resolved
        Assert.False(st.SelectMode(PatchMode.RegularStable));
    }

    [Fact]
    public void SelectionState_CancelAndUnavailableLegacy()
    {
        var st = new EngineSelectionState(legacyAvailable: false);
        Assert.False(st.SelectLegacy());                   // cannot pick an engine that is not bundled
        Assert.Null(st.Backend);
        Assert.True(st.Cancel());
        Assert.True(st.WasCancelled);
        Assert.False(st.TryConfirm(out _));
    }

    [Fact]
    public void Capabilities_MatchWhatEachSelectionReallySupports()
    {
        var legacy = EngineSelection.Legacy;
        Assert.True(EngineCatalog.Supports(legacy, EngineCapability.DllReplacement | EngineCapability.TextConfiguration));
        Assert.False(EngineCatalog.Supports(legacy, EngineCapability.Overlay));
        Assert.False(EngineCatalog.Supports(legacy, EngineCapability.ColdClientLoader));
        Assert.False(EngineCatalog.Supports(legacy, EngineCapability.IniConfiguration));

        Assert.False(EngineCatalog.Supports(EngineSelection.NextGen(PatchMode.RegularStable), EngineCapability.Overlay));
        Assert.True(EngineCatalog.Supports(EngineSelection.NextGen(PatchMode.ExperimentalOverlay), EngineCapability.Overlay));
        Assert.True(EngineCatalog.Supports(EngineSelection.NextGen(PatchMode.ColdClientLoader), EngineCapability.ColdClientLoader));
        Assert.False(EngineCatalog.Supports(EngineSelection.NextGen(PatchMode.ColdClientLoader), EngineCapability.DllReplacement));
        Assert.False(new EngineSelection(EngineBackend.LegacyStable, PatchMode.RegularStable).IsValid);
    }

    // ------------------------------------------------------------------ path validation

    [Fact]
    public void PathValidator_AcceptsFoldersAndExes_RejectsEverythingElse()
    {
        string game = Path.Combine(_root, "Valid Game With Spaces");
        Directory.CreateDirectory(game);
        string exe = Path.Combine(game, "Game.exe");
        File.WriteAllBytes(exe, FakePe(true, "x"));
        string txt = Path.Combine(game, "readme.txt");
        File.WriteAllText(txt, "hi");

        Assert.True(GamePathValidator.Check(game).IsValid);
        var viaExe = GamePathValidator.Check(exe);
        Assert.True(viaExe.IsValid);
        Assert.Equal(exe, viaExe.ExecutablePath);
        Assert.Equal(game, viaExe.GameDirectory);

        Assert.False(GamePathValidator.Check(txt).IsValid);
        Assert.False(GamePathValidator.Check(Path.Combine(_root, "missing")).IsValid);
        Assert.False(GamePathValidator.Check("").IsValid);
        Assert.False(GamePathValidator.Check(Path.GetPathRoot(_root)).IsValid);
        Assert.False(GamePathValidator.Check(Environment.GetFolderPath(Environment.SpecialFolder.Windows)).IsValid);
        Assert.False(GamePathValidator.Check(Environment.GetFolderPath(Environment.SpecialFolder.System)).IsValid);

        var (valid, invalid) = GamePathValidator.CheckMany(new[] { game, exe, txt, "" });
        Assert.Single(valid);                              // folder and its exe are the same game
        Assert.Equal(2, invalid.Count);
    }

    // ------------------------------------------------------------------ payload integrity

    [Fact]
    public void NextGenManifest_DescribesTheEmbeddedPayload()
    {
        var engine = new BuiltInEngineService(Path.Combine(_root, "NG"));
        var manifest = engine.Payload.Manifest; // throws if missing, mismatched or malformed
        Assert.Equal("next-gen", manifest.Engine);
        foreach (var rel in BuiltInEngineService.RequiredFiles)
            Assert.NotNull(manifest.Find(rel));
    }

    [Fact]
    public void NextGen_SameSizeTamperedBinary_IsDetectedAndHealed()
    {
        var engine = new BuiltInEngineService(Path.Combine(_root, "NG2"));
        var first = engine.EnsureEngineReady();
        string target = first.RegularDll64!;
        byte[] original = File.ReadAllBytes(target);

        var tampered = (byte[])original.Clone();
        tampered[^1] ^= 0xFF;                              // same size, different content
        File.WriteAllBytes(target, tampered);

        // Fresh service = fresh process view; size-only validation would have missed this.
        var again = new BuiltInEngineService(Path.Combine(_root, "NG2"));
        Assert.Contains("regular/x64/steam_api64.dll", again.GetMissingFiles(again.EngineDirectory));
        again.EnsureEngineReady();
        Assert.Equal(original, File.ReadAllBytes(target));
    }

    [Fact]
    public void Payload_WithMismatchedManifest_IsRefused()
    {
        var (zip, _) = BuildPayload("legacy-stable", new() { ["x86/steam_api.dll"] = LegacyX86, ["x64/steam_api64.dll"] = LegacyX64 });
        var (_, otherManifest) = BuildPayload("legacy-stable", new() { ["x86/steam_api.dll"] = LegacyX64, ["x64/steam_api64.dll"] = LegacyX86 });
        var service = new LegacyEngineService(Path.Combine(_root, "Bad"), PayloadFrom("legacy-stable", zip, otherManifest));
        Assert.Throws<InvalidDataException>(() => service.EnsureEngineReady());
        Assert.False(Directory.Exists(Path.Combine(service.EngineDirectory, "x64")));
    }

    [Fact]
    public void Payload_UnsafePathsAreRejected()
    {
        Assert.False(EnginePayload.IsSafeRelativePath("../evil.dll"));
        Assert.False(EnginePayload.IsSafeRelativePath("C:/Windows/evil.dll"));
        Assert.False(EnginePayload.IsSafeRelativePath("/abs.dll"));
        Assert.False(EnginePayload.IsSafeRelativePath("a/../../b.dll"));
        Assert.True(EnginePayload.IsSafeRelativePath("x64/steam_api64.dll"));
    }

    [Fact]
    public void EpicFix_PinnedHash_MatchesEmbeddedPayload()
    {
        var asm = typeof(TroubleshooterService).Assembly;
        using var gz = asm.GetManifestResourceStream("RobinHood.Assets.EpicFix.dll.gz");
        Assert.NotNull(gz);
        using var dec = new GZipStream(gz!, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        dec.CopyTo(ms);
        Assert.Equal(TroubleshooterService.EpicFixDllSize, ms.Length);
        Assert.Equal(TroubleshooterService.EpicFixDllSha256, Sha(ms.ToArray()));
    }

    // ------------------------------------------------------------------ Legacy engine

    [Fact]
    public void LegacyEngine_IsEmbeddedInEveryBuild_AndADamagedPayloadFailsClosed()
    {
        // Legacy Stable is a required part of every build (the csproj embeds it unconditionally).
        var real = new LegacyEngineService(Path.Combine(_root, "RealLegacy"));
        Assert.True(real.IsBundled);
        var manifest = real.Payload.Manifest;                    // validates engine id, payload hash, entries
        Assert.Equal("legacy-stable", manifest.Engine);
        Assert.False(string.IsNullOrWhiteSpace(manifest.BuildInputsSha256));
        Assert.False(string.IsNullOrWhiteSpace(manifest.Toolchain));
        Assert.Equal("x86", manifest.Find("x86/steam_api.dll")!.Arch);
        Assert.Equal("x64", manifest.Find("x64/steam_api64.dll")!.Arch);

        // A payload whose bytes no longer match the trusted manifest must be refused, never used.
        var asm = typeof(LegacyEngineService).Assembly;
        byte[] zip;
        using (var s = asm.GetManifestResourceStream(LegacyEngineService.EmbeddedPayloadResourceName)!)
        using (var ms = new MemoryStream()) { s.CopyTo(ms); zip = ms.ToArray(); }
        byte[] manifestBytes;
        using (var s = asm.GetManifestResourceStream(LegacyEngineService.EmbeddedManifestResourceName)!)
        using (var ms = new MemoryStream()) { s.CopyTo(ms); manifestBytes = ms.ToArray(); }
        zip[zip.Length / 2] ^= 0xFF;
        var damaged = new LegacyEngineService(Path.Combine(_root, "Damaged"), PayloadFrom("legacy-stable", zip, manifestBytes));
        Assert.ThrowsAny<Exception>(() => damaged.EnsureEngineReady());
        Assert.Null(damaged.TryPeekReadyEngine());
        Assert.False(Directory.Exists(Path.Combine(_root, "Damaged")) &&
                     Directory.EnumerateFiles(Path.Combine(_root, "Damaged"), "*.dll", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public void LegacyEngine_ExtractsLazily_ToItsOwnRoot_AndNeverTouchesNextGenCache()
    {
        string builtIn = Path.Combine(_root, "BuiltIn");
        string nextGenStale = Path.Combine(builtIn, "Engine", "0123abcd");
        Directory.CreateDirectory(nextGenStale);
        File.WriteAllText(Path.Combine(nextGenStale, "keep.txt"), "next-gen cache");

        var legacy = FixtureLegacyEngine(Path.Combine("BuiltIn", "Legacy"));
        Assert.Null(legacy.TryPeekReadyEngine());          // nothing unpacked yet

        var core = legacy.EnsureEngineReady();
        Assert.Equal(EngineBackend.LegacyStable, core.Backend);
        Assert.StartsWith(Path.Combine(builtIn, "Legacy"), core.InstallDirectory);
        Assert.Equal(LegacyX86, File.ReadAllBytes(core.RegularDll32!));
        Assert.Equal(LegacyX64, File.ReadAllBytes(core.RegularDll64!));
        Assert.Null(core.ExperimentalDll64);                // Legacy has no Next-Gen variants
        Assert.Null(core.SteamClient64);
        Assert.True(File.Exists(Path.Combine(nextGenStale, "keep.txt"))); // independent caches
    }

    [Fact]
    public void LegacyConfig_UsesOriginalTextFiles_AndNeverIni()
    {
        var c = new GbeConfigProfile
        {
            AccountName = "Robin", AccountSteamId = "76561198123456789", Language = "german",
            ListenPort = 48000, OfflineMode = true, UnlockAllDlcs = false,
            CustomBroadcastIps = "26.10.0.5\n192.168.1.20",
            Dlcs = new List<DlcEntry> { new() { Id = "111", Name = "Pack A", Enabled = true }, new() { Id = "222", Name = "Pack B", Enabled = false } }
        };
        var files = LegacyConfigAdapter.BuildSteamSettings(c, "480");

        Assert.Equal("480", files["steam_appid.txt"]);
        Assert.Equal("Robin", files["force_account_name.txt"]);
        Assert.Equal("76561198123456789", files["force_steamid.txt"]);
        Assert.Equal("german", files["force_language.txt"]);
        Assert.Equal("48000", files["force_listen_port.txt"]);
        Assert.NotNull(files["offline.txt"]);
        Assert.Null(files["disable_networking.txt"]);
        Assert.Contains("26.10.0.5", files["custom_broadcasts.txt"]);
        Assert.Contains("111=Pack A", files["DLC.txt"]);
        Assert.DoesNotContain("222", files["DLC.txt"]);
        Assert.DoesNotContain(files.Keys, k => k.EndsWith(".ini", StringComparison.OrdinalIgnoreCase));

        c.UnlockAllDlcs = true;
        Assert.Null(LegacyConfigAdapter.BuildSteamSettings(c, "480")["DLC.txt"]); // absent = all unlocked
        c.ListenPort = LegacyConfigAdapter.DefaultListenPort;
        Assert.Null(LegacyConfigAdapter.BuildSteamSettings(c, "480")["force_listen_port.txt"]);
    }

    // ------------------------------------------------------------------ deployment & transitions

    private EngineDeploymentService Deployer(LegacyEngineService legacy, string ngRoot) =>
        new(new BuiltInEngineService(Path.Combine(_root, ngRoot)), legacy, new PatcherService(), new RollbackJournalService());

    [Fact]
    public async Task Deploy_Legacy_WritesOnlyLegacyFiles_AndRecordsAppliedState()
    {
        var game = FakeGame("LegacyGame");
        byte[] genuine = File.ReadAllBytes(Path.Combine(game.GameDirectory, "steam_api64.dll"));
        game.Backend = EngineBackend.LegacyStable;
        var svc = Deployer(FixtureLegacyEngine(), "NG-A");

        var result = await svc.DeployAsync(game, _ => { });

        Assert.True(result.Success);
        string dll = Path.Combine(game.GameDirectory, "steam_api64.dll");
        Assert.Equal(LegacyX64, File.ReadAllBytes(dll));
        Assert.Equal(genuine, File.ReadAllBytes(dll + RollbackJournalService.BackupSuffix));
        string settings = Path.Combine(game.GameDirectory, "steam_settings");
        Assert.True(File.Exists(Path.Combine(settings, "steam_appid.txt")));
        Assert.Empty(Directory.GetFiles(settings, "configs.*.ini"));
        Assert.Equal(EngineBackend.LegacyStable, game.AppliedBackend);
        Assert.Null(game.AppliedPatchMode);
        Assert.Equal(DeploymentState.Deployed, game.DeploymentState);
        Assert.Equal("x64", game.AppliedArchitecture);
        Assert.True(game.IsPatched);
    }

    [Fact]
    public async Task Deploy_SwitchLegacyToNextGen_RemovesLegacyFirst_NoMixedFiles()
    {
        var game = FakeGame("SwitchGame");
        var svc = Deployer(FixtureLegacyEngine(), "NG-B");
        game.Backend = EngineBackend.LegacyStable;
        await svc.DeployAsync(game, _ => { });
        Assert.True(File.Exists(Path.Combine(game.GameDirectory, "steam_settings", "force_account_name.txt")) ||
                    File.Exists(Path.Combine(game.GameDirectory, "steam_settings", "steam_appid.txt")));

        game.Backend = EngineBackend.NextGen;
        game.PatchMode = PatchMode.RegularStable;
        var log = new List<string>();
        var result = await svc.DeployAsync(game, log.Add);

        Assert.True(result.RolledBackPrevious);
        string settings = Path.Combine(game.GameDirectory, "steam_settings");
        Assert.True(File.Exists(Path.Combine(settings, "configs.main.ini")));       // Next-Gen config present
        Assert.False(File.Exists(Path.Combine(settings, "force_steamid.txt")));     // Legacy config gone
        Assert.False(File.Exists(Path.Combine(settings, "force_account_name.txt")));
        Assert.NotEqual(LegacyX64, File.ReadAllBytes(Path.Combine(game.GameDirectory, "steam_api64.dll")));
        Assert.Equal(EngineBackend.NextGen, game.AppliedBackend);
        Assert.Equal(PatchMode.RegularStable, game.AppliedPatchMode);

        // Undo All still restores the genuine DLL after the switch.
        new RollbackJournalService().RollbackAllChangesSync(game.GameDirectory, _ => { });
        Assert.Contains("GENUINE-VALVE", Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(game.GameDirectory, "steam_api64.dll"))));
    }

    [Fact]
    public async Task Deploy_InvalidSelection_TouchesNothing()
    {
        var game = FakeGame("NoExeCold");
        File.Delete(Path.Combine(game.GameDirectory, "Game.exe"));
        game.ExecutablePath = string.Empty;
        game.Backend = EngineBackend.NextGen;
        game.PatchMode = PatchMode.ColdClientLoader;
        var before = Directory.GetFileSystemEntries(game.GameDirectory, "*", SearchOption.AllDirectories).OrderBy(x => x).ToList();
        var svc = Deployer(FixtureLegacyEngine(), "NG-C");

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.DeployAsync(game, _ => { }));

        var after = Directory.GetFileSystemEntries(game.GameDirectory, "*", SearchOption.AllDirectories).OrderBy(x => x).ToList();
        Assert.Equal(before, after);
        Assert.Null(game.AppliedBackend);
    }

    [Fact]
    public async Task Deploy_LegacyPayloadMissing_DamagedBuild_IsRefusedBeforeAnyChange()
    {
        var game = FakeGame("NotBundled");
        game.Backend = EngineBackend.LegacyStable;
        var noLegacy = new LegacyEngineService(Path.Combine(_root, "none"), new EnginePayload("legacy-stable", () => null, () => null));
        var svc = Deployer(noLegacy, "NG-D");

        Assert.False(svc.IsAvailable(EngineBackend.LegacyStable));
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.DeployAsync(game, _ => { }));
        Assert.False(File.Exists(Path.Combine(game.GameDirectory, "steam_api64.dll" + RollbackJournalService.BackupSuffix)));
    }

    // ------------------------------------------------------------------ rollback safety

    [Fact]
    public void Rollback_RejectsTraversalAndAbsolutePaths_InTamperedManifest()
    {
        string game = Path.Combine(_root, "Victim", "Game");
        Directory.CreateDirectory(game);
        string outside = Path.Combine(_root, "Victim", "outside.txt");
        File.WriteAllText(outside, "must survive");
        string absolute = Path.Combine(_root, "absolute.txt");
        File.WriteAllText(absolute, "must survive too");

        var manifest = new RollbackManifest();
        manifest.Entries.Add(new RollbackJournalEntry { RelativePath = "..\\outside.txt", Action = RollbackActionType.CreatedFile });
        manifest.Entries.Add(new RollbackJournalEntry { RelativePath = absolute, Action = RollbackActionType.CreatedFile });
        manifest.Entries.Add(new RollbackJournalEntry { RelativePath = "x.dll", BackupRelativePath = "..\\outside.txt", Action = RollbackActionType.ReplacedFile });
        File.WriteAllText(Path.Combine(game, RollbackJournalService.ManifestFileName), JsonSerializer.Serialize(manifest));

        new RollbackJournalService().RollbackAllChangesSync(game, _ => { });

        Assert.Equal("must survive", File.ReadAllText(outside));
        Assert.Equal("must survive too", File.ReadAllText(absolute));
        Assert.False(File.Exists(Path.Combine(game, "x.dll")));
    }

    [Fact]
    public void Rollback_PreservesCreatedFileEditedByUser()
    {
        string game = Path.Combine(_root, "Edited");
        Directory.CreateDirectory(game);
        var journal = new RollbackJournalService();
        var manifest = journal.LoadOrCreateManifest(game);
        string cfg = Path.Combine(game, "steam_settings", "configs.user.ini");
        journal.WriteAllTextTracked(game, manifest, cfg, "[user::general]\naccount_name=Robin\n", new UTF8Encoding(false));
        journal.SaveManifest(game, manifest);

        File.WriteAllText(cfg, "[user::general]\naccount_name=MyOwnEdit\n"); // user edits it later

        var summary = journal.RollbackAllChangesSync(game, _ => { });

        Assert.False(File.Exists(cfg));
        Assert.Equal(1, summary.PreservedUserFiles);
        var kept = Directory.GetFiles(Path.Combine(game, "steam_settings"), "configs.user.ini.robinhood.user-modified-*");
        Assert.Single(kept);
        Assert.Contains("MyOwnEdit", File.ReadAllText(kept[0]));
    }

    [Fact]
    public void Journal_RefusesToWriteOutsideTheGameFolder()
    {
        string game = Path.Combine(_root, "Contained");
        Directory.CreateDirectory(game);
        var journal = new RollbackJournalService();
        var manifest = journal.LoadOrCreateManifest(game);
        Assert.Throws<InvalidOperationException>(() =>
            journal.WriteAllTextTracked(game, manifest, Path.Combine(_root, "escape.txt"), "x", Encoding.UTF8));
        Assert.False(File.Exists(Path.Combine(_root, "escape.txt")));
    }

    [Fact]
    public void Journal_CorruptManifest_IsKeptAsEvidence()
    {
        string game = Path.Combine(_root, "Corrupt");
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game, RollbackJournalService.ManifestFileName), "{ broken");
        var m = new RollbackJournalService().LoadOrCreateManifest(game);
        Assert.Empty(m.Entries);
        Assert.Single(Directory.GetFiles(game, RollbackJournalService.ManifestFileName + ".corrupt-*"));
    }

    // ------------------------------------------------------------------ INI merge

    [Fact]
    public void IniMerge_PreservesUnknownKeysSectionsAndComments()
    {
        string existing = "# my notes\n[user::general]\naccount_name=Old\nmy_custom_key=42\n\n[future::section]\nnew_option=1\n";
        string generated = "[user::general]\naccount_name=Robin\nlanguage=english\n[user::saves]\nlocal_save_path=./saves\n";

        string merged = IniMerge.Merge(existing, generated);

        Assert.Contains("# my notes", merged);
        Assert.Contains("account_name=Robin", merged);
        Assert.DoesNotContain("account_name=Old", merged);
        Assert.Contains("my_custom_key=42", merged);
        Assert.Contains("[future::section]", merged);
        Assert.Contains("new_option=1", merged);
        Assert.Contains("language=english", merged);
        Assert.Contains("[user::saves]", merged);
        Assert.True(merged.IndexOf("language=english", StringComparison.Ordinal) < merged.IndexOf("[future::section]", StringComparison.Ordinal));
        Assert.Equal(generated, IniMerge.Merge(null, generated));
        Assert.Equal(merged, IniMerge.Merge(merged, generated)); // idempotent
    }

    // ------------------------------------------------------------------ update verification

    [Fact]
    public void Update_ChecksumParsing_IsStrictAndHandlesBinaryMode()
    {
        string digest = new string('a', 64);
        string sums = $"{digest} *RobinHood-Setup-v1.0.0.exe\n{new string('b', 64)}  RobinHood Portable v1.zip\n";
        Assert.Equal(digest, AppUpdateService.ParseExpectedSha256(sums, "RobinHood-Setup-v1.0.0.exe"));
        Assert.Equal(new string('b', 64), AppUpdateService.ParseExpectedSha256(sums, "RobinHood Portable v1.zip"));
        Assert.True(AppUpdateService.IsSha256Hex(digest));
        Assert.False(AppUpdateService.IsSha256Hex("abcdef1234567890"));
        Assert.False(AppUpdateService.IsSha256Hex(null));
        Assert.False(AppUpdateService.IsSha256Hex(new string('g', 64)));
    }

    [Fact]
    public async Task Update_WithoutChecksums_FailsClosedBeforeDownloading()
    {
        var info = new AppUpdateCheckResult
        {
            InstallerFileName = "RobinHood-Setup-v9.9.9.exe",
            InstallerDownloadUrl = "https://example.invalid/never-downloaded.exe",
            ChecksumsDownloadUrl = string.Empty
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => new AppUpdateService().DownloadAndVerifyInstallerAsync(info));

        // Not an .exe: refused before any network access (directory parts are stripped, never used).
        info.ChecksumsDownloadUrl = "https://example.invalid/SHA256SUMS.txt";
        info.InstallerFileName = "RobinHood-Setup.msi";
        await Assert.ThrowsAsync<InvalidDataException>(() => new AppUpdateService().DownloadAndVerifyInstallerAsync(info));
    }
}
