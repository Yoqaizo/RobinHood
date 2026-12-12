using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using RobinHood.Models;

namespace RobinHood.Services;

/// <summary>
/// Headless installation self-test: <c>RobinHood.exe --self-test "&lt;work folder&gt;"</c>.
///
/// Lets an installed copy prove that BOTH embedded engines work, without opening a window and without
/// reading or writing the user's library, preferences or engine cache: everything (engine extraction
/// included) happens inside the given work folder. It reads <c>selftest.json</c> from that folder, deploys
/// each listed game folder with the requested engine through the same <see cref="EngineDeploymentService"/>
/// the UI uses (entries for the same folder run in order, so engine switches are exercised too), and writes
/// <c>selftest-result.json</c>. Exit code 0 = everything passed, 1 = a check failed, 2 = bad arguments.
/// It is a developer/QA tool and is not shown anywhere in the UI.
/// </summary>
public static class SelfTestRunner
{
    public const string Switch = "--self-test";

    public sealed class Spec
    {
        [JsonPropertyName("games")] public List<GameSpec> Games { get; set; } = new();
    }

    public sealed class GameSpec
    {
        [JsonPropertyName("folder")] public string Folder { get; set; } = "";
        [JsonPropertyName("exe")] public string Exe { get; set; } = "";
        [JsonPropertyName("appId")] public string AppId { get; set; } = "480";
        [JsonPropertyName("backend")] public EngineBackend Backend { get; set; }
        [JsonPropertyName("mode")] public PatchMode Mode { get; set; } = PatchMode.RegularStable;
        [JsonPropertyName("accountName")] public string AccountName { get; set; } = "RHSelfTest";
        [JsonPropertyName("steamId")] public string SteamId { get; set; } = "";
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static int Run(string? workDir)
    {
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir)) return 2;
        workDir = Path.GetFullPath(workDir);
        var log = new List<string>();
        var result = new Dictionary<string, object?>();
        bool allOk = true;
        try
        {
            var nextGen = new BuiltInEngineService(Path.Combine(workDir, "engines", "Engine"));
            var legacy = new LegacyEngineService(Path.Combine(workDir, "engines", "Legacy"));
            result["engines"] = new[] { Describe("next-gen", nextGen.Payload, BuiltInEngineService.RequiredFiles, () => nextGen.EnsureEngineReady()),
                                        Describe("legacy-stable", legacy.Payload, LegacyEngineService.RequiredFiles, () => legacy.EnsureEngineReady()) };

            string specPath = Path.Combine(workDir, "selftest.json");
            var spec = File.Exists(specPath)
                ? JsonSerializer.Deserialize<Spec>(File.ReadAllText(specPath), Json) ?? new Spec()
                : new Spec();

            var deployer = new EngineDeploymentService(nextGen, legacy, new PatcherService(), new RollbackJournalService());
            var games = new Dictionary<string, ManagedGameEntry>(StringComparer.OrdinalIgnoreCase);
            var runs = new List<Dictionary<string, object?>>();
            foreach (var g in spec.Games)
            {
                var run = new Dictionary<string, object?> { ["folder"] = g.Folder, ["backend"] = g.Backend.ToString(), ["mode"] = g.Mode.ToString() };
                try
                {
                    string dir = Path.GetFullPath(Path.Combine(workDir, g.Folder));
                    if (!dir.StartsWith(workDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Game folder must be inside the work folder.");
                    if (!games.TryGetValue(dir, out var game))
                    {
                        game = new GameScannerService().ScanGameFolder(dir, new GbeConfigProfile());
                        games[dir] = game;
                    }
                    if (!string.IsNullOrWhiteSpace(g.Exe)) game.ExecutablePath = Path.Combine(dir, g.Exe);
                    game.AppId = g.AppId;
                    game.Config.AccountName = g.AccountName;
                    if (!string.IsNullOrWhiteSpace(g.SteamId)) game.Config.AccountSteamId = g.SteamId;
                    game.Config.DisableNetworking = true;
                    game.Config.UsePortableSaves = true;
                    game.Config.LocalSavePath = "./rh_saves";
                    game.Backend = g.Backend;
                    game.PatchMode = g.Mode;
                    game.Config.EnableExperimentalOverlay = g.Backend == EngineBackend.NextGen && g.Mode == PatchMode.ExperimentalOverlay;

                    var r = deployer.DeployAsync(game, m => log.Add($"[{g.Folder}] {m}")).GetAwaiter().GetResult();
                    run["ok"] = true;
                    run["rolledBackPrevious"] = r.RolledBackPrevious;
                    run["appliedBackend"] = game.AppliedBackend?.ToString();
                    run["appliedMode"] = game.AppliedPatchMode?.ToString();
                    run["appliedArchitecture"] = game.AppliedArchitecture;
                    run["appliedFingerprint"] = game.AppliedEngineFingerprint;
                    run["launchTarget"] = LaunchPlanner.ResolveLaunchTarget(game);
                }
                catch (Exception ex)
                {
                    allOk = false;
                    run["ok"] = false;
                    run["error"] = ex.Message;
                }
                runs.Add(run);
            }
            result["games"] = runs;
        }
        catch (Exception ex)
        {
            allOk = false;
            result["fatal"] = ex.ToString();
        }

        result["passed"] = allOk;
        result["appVersion"] = App.AppVersion;
        try
        {
            File.WriteAllText(Path.Combine(workDir, "selftest-result.json"), JsonSerializer.Serialize(result, Json));
            File.WriteAllLines(Path.Combine(workDir, "selftest.log"), log);
        }
        catch { return 1; }
        return allOk ? 0 : 1;
    }

    private static Dictionary<string, object?> Describe(string id, EnginePayload payload, IReadOnlyList<string> required, Func<InstalledCoreInfo> extract)
    {
        var d = new Dictionary<string, object?> { ["engine"] = id, ["bundled"] = payload.IsBundled };
        var manifest = payload.Manifest;                 // throws if the payload does not match its manifest
        d["payloadSha256"] = payload.PayloadSha256;
        d["files"] = manifest.Files.Count;
        d["toolchain"] = manifest.Toolchain;
        var core = extract();                            // verified extraction (every file SHA-256 checked)
        d["installDirectory"] = core.InstallDirectory;
        d["dll32"] = core.RegularDll32 != null && File.Exists(core.RegularDll32);
        d["dll64"] = core.RegularDll64 != null && File.Exists(core.RegularDll64);
        d["requiredFiles"] = required.Count;
        d["invalidFiles"] = payload.FindInvalidFiles(core.InstallDirectory, required).Count;      // each one SHA-256 checked
        return d;
    }
}
