using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RobinHood.Models;

namespace RobinHood.Services;

/// <summary>Outcome of one deployment attempt.</summary>
public sealed class DeploymentResult
{
    public bool Success { get; init; }
    public EngineSelection Selection { get; init; }
    public bool RolledBackPrevious { get; init; }
    public string Summary { get; init; } = string.Empty;
}

/// <summary>
/// The single entry point that patches a game folder with the game's DESIRED engine selection
/// (<see cref="ManagedGameEntry.Backend"/> + <see cref="ManagedGameEntry.PatchMode"/>).
///
/// Order of operations, so a failure never leaves a half-patched game:
///  1. Validate the selection and its capability requirements (no file is touched yet).
///  2. Prepare and integrity-check the engine.
///  3. If a different backend is deployed, undo it through the journal and verify the undo.
///  4. Deploy. On any exception, roll the folder back to its original files.
///  5. Only after success, record the applied backend, mode, fingerprint, architecture and time.
/// </summary>
public class EngineDeploymentService
{
    private readonly BuiltInEngineService _nextGenEngine;
    private readonly LegacyEngineService _legacyEngine;
    private readonly PatcherService _nextGenPatcher;
    private readonly LegacyPatcherService _legacyPatcher;
    private readonly RollbackJournalService _journal;
    private readonly SemaphoreSlim _gate;

    public EngineDeploymentService(
        BuiltInEngineService nextGenEngine,
        LegacyEngineService legacyEngine,
        PatcherService nextGenPatcher,
        RollbackJournalService journal,
        SemaphoreSlim? gate = null)
    {
        _nextGenEngine = nextGenEngine;
        _legacyEngine = legacyEngine;
        _nextGenPatcher = nextGenPatcher;
        _journal = journal;
        _legacyPatcher = new LegacyPatcherService(journal);
        _gate = gate ?? new SemaphoreSlim(1, 1);
    }

    public LegacyPatcherService LegacyPatcher => _legacyPatcher;

    /// <summary>True when the backend's payload is part of this build.</summary>
    public bool IsAvailable(EngineBackend backend) =>
        backend == EngineBackend.NextGen || _legacyEngine.IsBundled;

    /// <summary>Unpacks and verifies the engine for a backend (no game files involved).</summary>
    public Task<InstalledCoreInfo> PrepareEngineAsync(EngineBackend backend, Action<string>? log, CancellationToken ct = default) =>
        backend == EngineBackend.LegacyStable
            ? _legacyEngine.EnsureEngineReadyAsync(log, ct)
            : _nextGenEngine.EnsureEngineReadyAsync(log, ct);

    /// <summary>Returns the already-unpacked engine for a backend, never extracting.</summary>
    public InstalledCoreInfo? PeekEngine(EngineBackend backend) =>
        backend == EngineBackend.LegacyStable ? _legacyEngine.TryPeekReadyEngine() : _nextGenEngine.TryPeekReadyEngine();

    public string VersionTag(EngineBackend backend) =>
        backend == EngineBackend.LegacyStable ? _legacyEngine.VersionTag : _nextGenEngine.VersionTag;

    /// <summary>
    /// Why this selection cannot be deployed to this game, or null if it can. Pure: no I/O besides
    /// existence checks, never modifies anything.
    /// </summary>
    public string? Validate(ManagedGameEntry game, EngineSelection selection)
    {
        if (!selection.IsValid)
            return "Choose Legacy Stable, or Next-Gen together with one of its modes.";
        if (string.IsNullOrWhiteSpace(game.GameDirectory) || !Directory.Exists(game.GameDirectory))
            return "The game folder no longer exists.";
        if (!IsAvailable(selection.Backend))
            return "This RobinHood build is damaged: the Legacy Stable engine payload is missing. Reinstall RobinHood.";

        bool needsDlls = EngineCatalog.Supports(selection, EngineCapability.DllReplacement);
        if (needsDlls && game.DetectedDlls.Count == 0)
            return selection.Backend == EngineBackend.LegacyStable
                ? "Legacy Stable replaces steam_api.dll / steam_api64.dll, and none were found in this folder."
                : "No steam_api.dll or steam_api64.dll was found. Use the Next-Gen ColdClientLoader mode for this game.";

        if (EngineCatalog.Supports(selection, EngineCapability.ColdClientLoader) &&
            (string.IsNullOrWhiteSpace(game.ExecutablePath) || !File.Exists(game.ExecutablePath)))
            return "ColdClientLoader needs the game's main .exe. Pick it with the EXE button first.";

        return null;
    }

    /// <summary>
    /// Deploys the game's desired selection, or <paramref name="selection"/> when given (Update All
    /// uses the currently applied one so it never switches a game's backend behind the user's back).
    /// Throws with a readable message on failure.
    /// </summary>
    public async Task<DeploymentResult> DeployAsync(ManagedGameEntry game, Action<string> log, EngineSelection? selection = null, CancellationToken ct = default)
    {
        var sel = selection ?? game.DesiredSelection;
        return await DeployCoreAsync(game, sel, log, ct).ConfigureAwait(false);
    }

    private async Task<DeploymentResult> DeployCoreAsync(ManagedGameEntry game, EngineSelection selection, Action<string> log, CancellationToken ct)
    {
        string? problem = Validate(game, selection);
        if (problem != null)
            throw new InvalidOperationException(problem);

        // Prepare first: a failed extraction or integrity check must not touch the game folder.
        var engine = await PrepareEngineAsync(selection.Backend, log, ct).ConfigureAwait(false);
        if (engine.Backend != selection.Backend)
            throw new InvalidOperationException("Internal error: prepared engine does not match the selected backend.");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => DeployCore(game, selection, engine, log), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private DeploymentResult DeployCore(ManagedGameEntry game, EngineSelection selection, InstalledCoreInfo engine, Action<string> log)
    {
        string dir = game.GameDirectory;
        log("--------------------------------------------------");
        log($"[ENGINE] Deploying {selection.Label} ({engine.VersionTag}) to {game.Name}");

        // 3. Backend transition: never layer one backend over another.
        bool rolledBack = false;
        var currentBackend = DetectAppliedBackend(game);
        if (currentBackend.HasValue && currentBackend.Value != selection.Backend)
        {
            log($"[SWITCH] {EngineCatalog.DisplayName(currentBackend.Value)} is deployed; restoring the original files before switching to {EngineCatalog.DisplayName(selection.Backend)}...");
            var summary = _journal.RollbackAllChangesSync(dir, log);
            if (summary.FailedEntries.Count > 0 || _journal.HasManifestOrBackups(dir))
                throw new InvalidOperationException(
                    "The previous engine could not be fully removed, so the switch was cancelled to avoid mixing " +
                    "Legacy Stable and Next-Gen files. Close the game and anything using its folder, then try again.");
            MarkNotApplied(game);
            rolledBack = true;
        }

        // 4. Deploy, all-or-nothing.
        try
        {
            if (selection.Backend == EngineBackend.LegacyStable)
            {
                var manifest = _journal.LoadOrCreateManifest(dir);
                _legacyPatcher.Apply(game, engine, manifest, log);
                _journal.SaveManifest(dir, manifest);
            }
            else
            {
                _nextGenPatcher.ApplySmartPatchCore(game, engine, log, selection.NextGenMode);
            }
        }
        catch (Exception ex)
        {
            log($"[ROLLBACK] Deployment failed ({ex.Message}); restoring the original files so the game is never left half-patched...");
            try
            {
                var undo = _journal.RollbackAllChangesSync(dir, log);
                if (undo.FailedEntries.Count > 0)
                    log($"[WARN] {undo.FailedEntries.Count} file(s) could not be restored yet; Undo All can finish the job later.");
            }
            catch (Exception rbEx)
            {
                log($"[WARN] Automatic restore also failed: {rbEx.Message}. Use Undo All once the folder is not in use.");
            }
            MarkNotApplied(game);
            game.IsPatched = _journal.HasManifestOrBackups(dir);
            game.DeploymentState = DeploymentState.Failed;
            throw;
        }

        // 5. Record what is actually deployed.
        game.IsPatched = true;
        game.AppliedBackend = selection.Backend;
        game.AppliedPatchMode = selection.NextGenMode;
        game.CoreVersionUsed = engine.VersionTag;
        game.AppliedEngineFingerprint = engine.Fingerprint;
        game.AppliedArchitecture = DescribeArchitecture(game, selection);
        game.AppliedAt = DateTime.Now;
        game.DeploymentState = DeploymentState.Deployed;
        game.LastModified = DateTime.Now;

        return new DeploymentResult
        {
            Success = true,
            Selection = selection,
            RolledBackPrevious = rolledBack,
            Summary = $"{selection.Label} deployed to {game.Name}."
        };
    }

    /// <summary>
    /// The backend currently deployed. Uses the recorded value; a patched game without one predates
    /// 0.9.2 and therefore carries Next-Gen.
    /// </summary>
    public EngineBackend? DetectAppliedBackend(ManagedGameEntry game)
    {
        if (game.AppliedBackend.HasValue) return game.AppliedBackend;
        if (game.IsPatched || _journal.HasManifestOrBackups(game.GameDirectory)) return EngineBackend.NextGen;
        return null;
    }

    /// <summary>Clears the applied-engine record, e.g. after Undo All.</summary>
    public static void MarkNotApplied(ManagedGameEntry game)
    {
        game.AppliedBackend = null;
        game.AppliedPatchMode = null;
        game.AppliedEngineFingerprint = string.Empty;
        game.AppliedArchitecture = string.Empty;
        game.AppliedAt = null;
        game.DeploymentState = DeploymentState.None;
    }

    private static string DescribeArchitecture(ManagedGameEntry game, EngineSelection selection)
    {
        if (selection.NextGenMode == PatchMode.ColdClientLoader)
            return (GameScannerService.DetectIs64BitPe(game.ExecutablePath) ?? true) ? "x64" : "x86";
        var archs = game.DetectedDlls.Select(d => d.Architecture).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(a => a).ToList();
        return archs.Count == 0 ? string.Empty : string.Join("+", archs.OrderBy(a => a == "x86" ? 0 : 1));
    }
}
