using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
/// End-to-end tests with the REAL engines embedded in RobinHood (no fixtures for the engines):
/// a game folder is scanned, an engine is selected and deployed through <see cref="EngineDeploymentService"/>
/// (the single patch entry point the UI uses), and the game is then LAUNCHED through
/// <see cref="LaunchPlanner"/> exactly as the PLAY button does. The game is a small real x86/x64 program
/// (Integration\TestGame\testgame.c) that, like a real game, loads steam_api(64).dll from its own folder,
/// calls SteamAPI_Init and reports the persona name, SteamID and the path of the DLL it loaded.
/// Matching values prove that the deployed engine is the one the game runs, that it matches the game's
/// architecture, and that it read the configuration RobinHood wrote in that engine's own format.
/// Networking is disabled and saves are portable, so nothing touches the network or %AppData%.
/// </summary>
public class RealEngineIntegrationTests : IDisposable
{
    private const string Persona = "RHIntegration";
    private const string SteamId = "76561198000001234";
    private readonly string _root;

    public RealEngineIntegrationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "RobinHood_Real_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    // ------------------------------------------------------------------ helpers

    private static string TestGameExe(bool x64) =>
        Path.Combine(AppContext.BaseDirectory, "TestGame", x64 ? "testgame_x64.exe" : "testgame_x86.exe");

    /// <summary>A stand-in for the game's genuine Steam DLL (a PE of the right machine type).</summary>
    private static byte[] GenuineSteamApiStandIn(bool x64)
    {
        var b = new byte[8192];
        b[0] = (byte)'M'; b[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(b, 0x3C);
        b[0x80] = (byte)'P'; b[0x81] = (byte)'E';
        BitConverter.GetBytes((ushort)(x64 ? 0x8664 : 0x014c)).CopyTo(b, 0x84);
        Encoding.ASCII.GetBytes((x64 ? "GENUINE-X64" : "GENUINE-X86") + " SteamUser021 SteamFriends017 SteamUtils010").CopyTo(b, 0x400);
        return b;
    }

    public enum Layout { X64, X86, Mixed }

    /// <summary>
    /// X64: Game.exe (64-bit) + steam_api64.dll. X86: Game.exe (32-bit) + steam_api.dll.
    /// Mixed: Game.exe (64-bit) + steam_api64.dll in the root and bin32\Game32.exe (32-bit) + bin32\steam_api.dll.
    /// </summary>
    private ManagedGameEntry SelectGame(string name, Layout layout)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        if (layout != Layout.X86)
        {
            File.Copy(TestGameExe(true), Path.Combine(dir, "Game.exe"));
            File.WriteAllBytes(Path.Combine(dir, "steam_api64.dll"), GenuineSteamApiStandIn(true));
        }
        if (layout == Layout.X86)
        {
            File.Copy(TestGameExe(false), Path.Combine(dir, "Game.exe"));
            File.WriteAllBytes(Path.Combine(dir, "steam_api.dll"), GenuineSteamApiStandIn(false));
        }
        if (layout == Layout.Mixed)
        {
            Directory.CreateDirectory(Path.Combine(dir, "bin32"));
            File.Copy(TestGameExe(false), Path.Combine(dir, "bin32", "Game32.exe"));
            File.WriteAllBytes(Path.Combine(dir, "bin32", "steam_api.dll"), GenuineSteamApiStandIn(false));
        }

        // "Select a game": the same scan the Library / Home quick-patch uses.
        var game = new GameScannerService().ScanGameFolder(dir, new GbeConfigProfile());
        game.ExecutablePath = Path.Combine(dir, "Game.exe");
        game.AppId = "480";
        game.Config.AccountName = Persona;
        game.Config.AccountSteamId = SteamId;
        game.Config.DisableNetworking = true;   // no sockets, no firewall prompts
        game.Config.UsePortableSaves = true;    // saves stay inside the temp folder
        game.Config.LocalSavePath = "./rh_saves";
        Assert.Equal(layout == Layout.Mixed ? 2 : 1, game.DetectedDlls.Count);
        return game;
    }

    private EngineDeploymentService Deployer() => new(NextGen(), Legacy(), new PatcherService(), new RollbackJournalService());
    private BuiltInEngineService NextGen() => new(Path.Combine(_root, "_engines", "Engine"));
    private LegacyEngineService Legacy() => new(Path.Combine(_root, "_engines", "Legacy"));

    private sealed record LaunchResult(int ExitCode, int Bits, bool Init, string Name, string SteamId, string Dll, string Exe);

    /// <summary>Starts an exe like the PLAY button does and reads what the game reported.</summary>
    private static LaunchResult Launch(string exe)
    {
        string dir = Path.GetDirectoryName(exe)!;
        string resultFile = Path.Combine(dir, "rh_launch_result.txt");
        if (File.Exists(resultFile)) File.Delete(resultFile);
        // The game reports through its result file; stdout is not captured, so a hung game can never
        // block the test before the timeout below kills it.
        var psi = new ProcessStartInfo(exe) { WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        if (!p.WaitForExit(60_000)) { try { p.Kill(true); } catch { } throw new TimeoutException("game did not exit: " + exe); }
        Assert.True(File.Exists(resultFile), $"game wrote no result. exit={p.ExitCode}");
        var kv = File.ReadAllText(resultFile).Trim().Split('|').Skip(1)
            .Select(x => x.Split('=', 2)).ToDictionary(x => x[0], x => x.Length > 1 ? x[1] : "");
        Assert.False(kv.ContainsKey("error"), $"game reported {kv.GetValueOrDefault("error")} (exit {p.ExitCode}) for {exe}");
        return new LaunchResult(p.ExitCode, int.Parse(kv["bits"]), kv["init"] == "1",
            kv.GetValueOrDefault("name", ""), kv.GetValueOrDefault("steamid", ""), kv.GetValueOrDefault("dll", ""), kv.GetValueOrDefault("exe", ""));
    }

    /// <summary>Launch + prove: right bitness, our config was read, and the loaded DLL is the deployed engine.</summary>
    private static void AssertGameRunsEngine(string exe, bool x64, string expectedEngineDll)
    {
        var r = Launch(exe);
        Assert.Equal(0, r.ExitCode);
        Assert.True(r.Init, "SteamAPI_Init failed");
        Assert.Equal(x64 ? 64 : 32, r.Bits);
        Assert.Equal(Persona, r.Name);
        Assert.Equal(SteamId, r.SteamId);
        string expectedPath = Path.Combine(Path.GetDirectoryName(exe)!, x64 ? "steam_api64.dll" : "steam_api.dll");
        Assert.Equal(Path.GetFullPath(expectedPath), Path.GetFullPath(r.Dll), ignoreCase: true);
        Assert.Equal(Sha(expectedEngineDll), Sha(r.Dll));
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static string[] SettingsFiles(ManagedGameEntry g) =>
        Directory.GetFiles(g.GameDirectory, "*", SearchOption.AllDirectories)
            .Where(f => f.Contains(Path.DirectorySeparatorChar + "steam_settings" + Path.DirectorySeparatorChar))
            .Select(f => Path.GetFileName(f)!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool HasNextGenConfig(ManagedGameEntry g) => SettingsFiles(g).Any(f => f.StartsWith("configs.", StringComparison.OrdinalIgnoreCase));
    private static bool HasLegacyConfig(ManagedGameEntry g) => SettingsFiles(g).Any(f => f.StartsWith("force_", StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ engines present

    [Fact]
    public void BothEnginesAreEmbedded_ForBothArchitectures_AndMatchTheirManifests()
    {
        var legacy = Legacy();
        Assert.True(legacy.IsBundled, "Legacy Stable payload must be embedded in every build");
        var lm = legacy.Payload.Manifest;
        Assert.Equal("legacy-stable", lm.Engine);
        Assert.Equal("be045ca5df9e2173b1c3bd6858e0daf565e07f41aa6c0209073a809accb8c3f0", lm.SourceArchiveSha256);
        Assert.Equal("x86", lm.Find("x86/steam_api.dll")!.Arch);
        Assert.Equal("x64", lm.Find("x64/steam_api64.dll")!.Arch);
        var core = legacy.EnsureEngineReady();
        Assert.Empty(legacy.Payload.FindInvalidFiles(core.InstallDirectory, LegacyEngineService.RequiredFiles));
        Assert.Equal(new[] { "x86/steam_api.dll", "x64/steam_api64.dll" }, LegacyEngineService.RequiredFiles);

        var nextGen = NextGen();
        Assert.Equal("next-gen", nextGen.Payload.Manifest.Engine);
        var ng = nextGen.EnsureEngineReady();
        Assert.True(File.Exists(ng.RegularDll32) && File.Exists(ng.RegularDll64));
        Assert.Empty(nextGen.Payload.FindInvalidFiles(ng.InstallDirectory, BuiltInEngineService.RequiredFiles));
    }

    // ------------------------------------------------------------------ Legacy Stable

    [Theory]
    [InlineData(Layout.X64)]
    [InlineData(Layout.X86)]
    public async Task LegacyStable_SelectPatchLaunch_GameRunsTheLegacyEngineOfItsArchitecture(Layout layout)
    {
        bool x64 = layout == Layout.X64;
        var game = SelectGame("Legacy" + layout, layout);
        game.Backend = EngineBackend.LegacyStable;               // "Select Legacy Stable"

        var result = await Deployer().DeployAsync(game, _ => { }); // "Patch"

        Assert.Equal(EngineBackend.LegacyStable, game.AppliedBackend);
        Assert.Equal(DeploymentState.Deployed, game.DeploymentState);
        Assert.Equal(x64 ? "x64" : "x86", game.AppliedArchitecture);
        Assert.False(HasNextGenConfig(game));                    // authentic upstream text config only
        Assert.Contains("force_account_name.txt", SettingsFiles(game));
        Assert.Contains("force_steamid.txt", SettingsFiles(game));
        Assert.True(File.Exists(Path.Combine(game.GameDirectory, x64 ? "steam_api64.dll" : "steam_api.dll") + RollbackJournalService.BackupSuffix));

        Assert.Equal(game.ExecutablePath, LaunchPlanner.ResolveLaunchTarget(game)); // Legacy launches the game itself
        var core = Legacy().EnsureEngineReady();
        AssertGameRunsEngine(LaunchPlanner.ResolveLaunchTarget(game), x64, x64 ? core.RegularDll64! : core.RegularDll32!);
    }

    [Fact]
    public async Task LegacyStable_MixedArchitectureGame_EachFolderGetsTheMatchingDll()
    {
        var game = SelectGame("LegacyMixed", Layout.Mixed);
        game.Backend = EngineBackend.LegacyStable;
        await Deployer().DeployAsync(game, _ => { });

        Assert.Equal("x86+x64", game.AppliedArchitecture);
        var core = Legacy().EnsureEngineReady();
        AssertGameRunsEngine(Path.Combine(game.GameDirectory, "Game.exe"), x64: true, core.RegularDll64!);
        AssertGameRunsEngine(Path.Combine(game.GameDirectory, "bin32", "Game32.exe"), x64: false, core.RegularDll32!);
    }

    // ------------------------------------------------------------------ Next-Gen

    [Theory]
    [InlineData(PatchMode.RegularStable, Layout.X64)]
    [InlineData(PatchMode.RegularStable, Layout.X86)]
    [InlineData(PatchMode.ExperimentalOverlay, Layout.X64)]
    [InlineData(PatchMode.ExperimentalOverlay, Layout.X86)]
    public async Task NextGen_DllModes_SelectPatchLaunch_GameRunsTheNextGenEngine(PatchMode mode, Layout layout)
    {
        bool x64 = layout == Layout.X64;
        var game = SelectGame("NextGen" + mode + layout, layout);
        game.Backend = EngineBackend.NextGen;
        game.PatchMode = mode;
        game.Config.EnableExperimentalOverlay = mode == PatchMode.ExperimentalOverlay;

        await Deployer().DeployAsync(game, _ => { });

        Assert.Equal(EngineBackend.NextGen, game.AppliedBackend);
        Assert.Equal(mode, game.AppliedPatchMode);
        Assert.Contains("configs.user.ini", SettingsFiles(game));
        Assert.False(HasLegacyConfig(game));
        var core = NextGen().EnsureEngineReady();
        string expected = mode == PatchMode.ExperimentalOverlay
            ? (x64 ? core.ExperimentalDll64! : core.ExperimentalDll32!)
            : (x64 ? core.RegularDll64! : core.RegularDll32!);
        Assert.Equal(game.ExecutablePath, LaunchPlanner.ResolveLaunchTarget(game));
        AssertGameRunsEngine(LaunchPlanner.ResolveLaunchTarget(game), x64, expected);
    }

    /// <summary>
    /// ColdClientLoader is deployed for real and its launch target verified, but the loader is not started
    /// here: it writes HKCU\Software\Valve\Steam\ActiveProcess, which would change the machine's real Steam
    /// registration. The deployed loader and steamclient files are checked byte-for-byte instead.
    /// </summary>
    [Fact]
    public async Task NextGen_ColdClientLoader_DeploysLoaderAndClient_GameDllsUntouched_LaunchTargetsTheLoader()
    {
        var game = SelectGame("NextGenCold", Layout.X64);
        string dll64 = Path.Combine(game.GameDirectory, "steam_api64.dll");
        string before = Sha(dll64);
        game.Backend = EngineBackend.NextGen;
        game.PatchMode = PatchMode.ColdClientLoader;

        await Deployer().DeployAsync(game, _ => { });

        Assert.Equal(before, Sha(dll64));
        string ini = Path.Combine(game.GameDirectory, "ColdClientLoader.ini");
        Assert.True(File.Exists(ini));
        Assert.Contains("Game.exe", File.ReadAllText(ini));
        var core = NextGen().EnsureEngineReady();
        Assert.Equal(Sha(core.SteamClient64!), Sha(Path.Combine(game.GameDirectory, "steamclient64.dll")));
        Assert.True(LaunchPlanner.UsesColdClientLoader(game));
        string target = LaunchPlanner.ResolveLaunchTarget(game);
        Assert.StartsWith("steamclient_loader", Path.GetFileName(target), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.GetFullPath(game.GameDirectory), Path.GetFullPath(Path.GetDirectoryName(target)!), ignoreCase: true);
    }

    // ------------------------------------------------------------------ switching & isolation

    [Fact]
    public async Task Switching_LegacyAndNextGen_NeverMixesFilesOrSettings_LaunchFollowsTheDeployedEngine()
    {
        var game = SelectGame("Switching", Layout.X64);
        string dll64 = Path.Combine(game.GameDirectory, "steam_api64.dll");
        string genuine = Sha(dll64);
        var deployer = Deployer();
        var legacyCore = Legacy().EnsureEngineReady();
        var nextGenCore = NextGen().EnsureEngineReady();
        game.Config.IpCountry = "DE";                             // a Next-Gen-only setting

        // 1. Next-Gen Regular
        game.Backend = EngineBackend.NextGen; game.PatchMode = PatchMode.RegularStable;
        await deployer.DeployAsync(game, _ => { });
        AssertGameRunsEngine(game.ExecutablePath, true, nextGenCore.RegularDll64!);
        string profileBefore = JsonSerializer.Serialize(game.Config);

        // 2. Selecting Legacy changes nothing on disk until the user patches
        game.Backend = EngineBackend.LegacyStable;
        Assert.True(game.RequiresPatchTransition);
        AssertGameRunsEngine(game.ExecutablePath, true, nextGenCore.RegularDll64!);

        // 3. Patch -> Legacy: Next-Gen removed first, only Legacy text config present
        var r1 = await deployer.DeployAsync(game, _ => { });
        Assert.True(r1.RolledBackPrevious);
        Assert.False(HasNextGenConfig(game));
        Assert.True(HasLegacyConfig(game));
        Assert.Equal(profileBefore, JsonSerializer.Serialize(game.Config)); // Next-Gen-only settings kept, not overwritten
        AssertGameRunsEngine(game.ExecutablePath, true, legacyCore.RegularDll64!);

        // 4. Back to Next-Gen Experimental: Legacy removed, Next-Gen config regenerated from the same profile
        game.Backend = EngineBackend.NextGen; game.PatchMode = PatchMode.ExperimentalOverlay;
        game.Config.EnableExperimentalOverlay = true;
        var r2 = await deployer.DeployAsync(game, _ => { });
        Assert.True(r2.RolledBackPrevious);
        Assert.False(HasLegacyConfig(game));
        Assert.Contains("ip_country=DE", File.ReadAllText(Directory.GetFiles(game.GameDirectory, "configs.user.ini", SearchOption.AllDirectories).Single()));
        AssertGameRunsEngine(game.ExecutablePath, true, nextGenCore.ExperimentalDll64!);

        // 5. Repatch / Update All with the applied selection is stable and does not switch
        var r3 = await deployer.DeployAsync(game, _ => { }, game.AppliedSelection);
        Assert.False(r3.RolledBackPrevious);
        Assert.Equal(PatchMode.ExperimentalOverlay, game.AppliedPatchMode);

        // 6. Undo All restores the original folder
        new RollbackJournalService().RollbackAllChangesSync(game.GameDirectory, _ => { });
        Assert.Equal(genuine, Sha(dll64));
        Assert.False(Directory.Exists(Path.Combine(game.GameDirectory, "steam_settings")));
    }

    [Fact]
    public async Task Switching_ToColdClientAndBack_RestoresGenuineDll_AndLaunchTargetFollowsAppliedState()
    {
        var game = SelectGame("SwitchCold", Layout.X64);
        string dll64 = Path.Combine(game.GameDirectory, "steam_api64.dll");
        string genuine = Sha(dll64);
        var deployer = Deployer();

        game.Backend = EngineBackend.LegacyStable;
        await deployer.DeployAsync(game, _ => { });
        Assert.NotEqual(genuine, Sha(dll64));

        game.Backend = EngineBackend.NextGen; game.PatchMode = PatchMode.ColdClientLoader;
        Assert.False(LaunchPlanner.UsesColdClientLoader(game));   // still Legacy on disk -> launch the game
        await deployer.DeployAsync(game, _ => { });
        Assert.Equal(genuine, Sha(dll64));                         // Legacy DLL removed, genuine restored
        Assert.False(HasLegacyConfig(game));
        Assert.True(LaunchPlanner.UsesColdClientLoader(game));

        game.Backend = EngineBackend.LegacyStable;
        await deployer.DeployAsync(game, _ => { });
        Assert.False(File.Exists(Path.Combine(game.GameDirectory, "ColdClientLoader.ini")));
        Assert.False(File.Exists(Path.Combine(game.GameDirectory, "steamclient64.dll")));
        Assert.Equal(game.ExecutablePath, LaunchPlanner.ResolveLaunchTarget(game));
        AssertGameRunsEngine(game.ExecutablePath, true, Legacy().EnsureEngineReady().RegularDll64!);
    }

    // ------------------------------------------------------------------ regressions found in the 0.9.2 review

    /// <summary>
    /// Update All re-deploys the APPLIED selection. It used to take the Next-Gen mode from the game's
    /// DESIRED mode, so a game switched to ColdClientLoader in the selector (not yet patched) got the
    /// loader deployed while Regular was recorded, and PLAY then started the game without the emulator.
    /// </summary>
    [Fact]
    public async Task UpdateAll_RedeploysTheAppliedMode_NotThePendingSelectorChoice()
    {
        var game = SelectGame("UpdateAllMode", Layout.X64);
        game.Backend = EngineBackend.NextGen; game.PatchMode = PatchMode.RegularStable;
        var deployer = Deployer();
        await deployer.DeployAsync(game, _ => { });

        game.PatchMode = PatchMode.ColdClientLoader;                       // selector only, no PATCH
        await deployer.DeployAsync(game, _ => { }, game.AppliedSelection); // what Update All does

        Assert.Equal(PatchMode.RegularStable, game.AppliedPatchMode);
        Assert.False(File.Exists(Path.Combine(game.GameDirectory, "ColdClientLoader.ini")));
        Assert.False(LaunchPlanner.UsesColdClientLoader(game));
        AssertGameRunsEngine(game.ExecutablePath, true, NextGen().EnsureEngineReady().RegularDll64!);
    }

    /// <summary>A patched folder added to the library records the engine that is really on disk.</summary>
    [Fact]
    public async Task Scanning_APatchedFolder_RecordsTheDeployedEngine()
    {
        var legacy = SelectGame("ScanLegacy", Layout.X64);
        legacy.Backend = EngineBackend.LegacyStable;
        await Deployer().DeployAsync(legacy, _ => { });
        var nextGen = SelectGame("ScanNextGen", Layout.X86);
        nextGen.Backend = EngineBackend.NextGen; nextGen.PatchMode = PatchMode.ExperimentalOverlay;
        await Deployer().DeployAsync(nextGen, _ => { });

        var rescannedLegacy = new GameScannerService().ScanGameFolder(legacy.GameDirectory, new GbeConfigProfile());
        var rescannedNextGen = new GameScannerService().ScanGameFolder(nextGen.GameDirectory, new GbeConfigProfile());

        Assert.True(rescannedLegacy.IsPatched);
        Assert.Equal(EngineBackend.LegacyStable, rescannedLegacy.AppliedBackend);
        Assert.Equal(EngineBackend.LegacyStable, rescannedLegacy.Backend);
        Assert.True(rescannedNextGen.IsPatched);
        Assert.Equal(EngineBackend.NextGen, rescannedNextGen.AppliedBackend);
        Assert.Equal(DeploymentState.Unknown, rescannedNextGen.DeploymentState);
    }

    /// <summary>Legacy Stable saves where original Goldberg really writes them, not in gbe_fork's folder.</summary>
    [Fact]
    public async Task LegacyStable_SaveDirectory_FollowsOriginalGoldbergLayout()
    {
        var game = SelectGame("LegacySaves", Layout.X64);
        game.Backend = EngineBackend.LegacyStable;
        await Deployer().DeployAsync(game, _ => { });
        var storage = new StorageService(Path.Combine(_root, "_data"));

        Assert.Equal(Path.Combine(game.GameDirectory, "rh_saves", "480"), storage.GetGameSaveDirectory(game));
        Assert.Equal("rh_saves", File.ReadAllText(Path.Combine(game.GameDirectory, "local_save.txt")).Trim());

        game.Config.UsePortableSaves = false;
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Goldberg SteamEmu Saves", "480"),
                     storage.GetGameSaveDirectory(game));
    }

    // ------------------------------------------------------------------ headless self-test (used by the installer test)

    [Fact]
    public void SelfTestRunner_DeploysBothEngines_InsideItsWorkFolderOnly()
    {
        string work = Path.Combine(_root, "selftest");
        Directory.CreateDirectory(Path.Combine(work, "g1"));
        File.Copy(TestGameExe(true), Path.Combine(work, "g1", "Game.exe"));
        File.WriteAllBytes(Path.Combine(work, "g1", "steam_api64.dll"), GenuineSteamApiStandIn(true));
        File.WriteAllText(Path.Combine(work, "selftest.json"), """
            { "games": [
              { "folder": "g1", "exe": "Game.exe", "backend": "LegacyStable", "accountName": "RHIntegration", "steamId": "76561198000001234" },
              { "folder": "g1", "exe": "Game.exe", "backend": "NextGen", "mode": "RegularStable", "accountName": "RHIntegration", "steamId": "76561198000001234" }
            ] }
            """);

        Assert.Equal(0, SelfTestRunner.Run(work));
        var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(work, "selftest-result.json"))).RootElement;
        Assert.True(doc.GetProperty("passed").GetBoolean());
        var runs = doc.GetProperty("games").EnumerateArray().ToList();
        Assert.Equal("LegacyStable", runs[0].GetProperty("appliedBackend").GetString());
        Assert.Equal("NextGen", runs[1].GetProperty("appliedBackend").GetString());
        Assert.True(runs[1].GetProperty("rolledBackPrevious").GetBoolean());
        foreach (var e in doc.GetProperty("engines").EnumerateArray())
        {
            Assert.StartsWith(work, e.GetProperty("installDirectory").GetString()!);
            Assert.Equal(0, e.GetProperty("invalidFiles").GetInt32());
        }
    }
}
