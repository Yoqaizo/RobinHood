using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RobinHood.Models;

namespace RobinHood.Services;

/// <summary>
/// Deploys the Legacy Stable backend (original Goldberg regular build). It only replaces
/// steam_api(64).dll and writes the original plain-text steam_settings files. Every change goes
/// through <see cref="RollbackJournalService"/>, so Undo All works exactly as it does for Next-Gen.
/// </summary>
public class LegacyPatcherService
{
    private readonly RollbackJournalService _journal;
    private readonly InterfaceScannerService _interfaceScanner = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public LegacyPatcherService(RollbackJournalService journal)
    {
        _journal = journal;
    }

    /// <summary>Deploys Legacy Stable. Runs synchronously; call it off the UI thread.</summary>
    public void Apply(ManagedGameEntry game, InstalledCoreInfo core, RollbackManifest manifest, Action<string> log)
    {
        if (core.Backend != EngineBackend.LegacyStable)
            throw new InvalidOperationException("Refusing to deploy: the engine handed to the Legacy Stable patcher is not Legacy Stable.");
        if (game.DetectedDlls.Count == 0)
            throw new InvalidOperationException("Legacy Stable replaces steam_api.dll / steam_api64.dll, and this game folder has neither. Use Next-Gen ColdClientLoader for games without them.");

        var settingsDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dll in game.DetectedDlls)
        {
            log($"[LEGACY] {dll.FileName} ({dll.Architecture}) in {dll.Directory}");
            string? source = dll.Is64Bit ? core.RegularDll64 : core.RegularDll32;
            if (string.IsNullOrEmpty(source) || !File.Exists(source))
                throw new FileNotFoundException($"Legacy Stable has no {dll.Architecture} steam_api binary.");

            string backupFile = _journal.CopyFileTracked(game.GameDirectory, manifest, source, dll.FullPath, log);
            dll.HasBackup = File.Exists(dll.FullPath + RollbackJournalService.BackupSuffix);
            dll.IsPatched = true;
            log($"  -> Deployed original Goldberg {dll.Architecture} binary.");

            string settingsDir = Path.Combine(dll.Directory, "steam_settings");
            _journal.EnsureDirectoryTracked(game.GameDirectory, manifest, settingsDir);

            // The original reads steam_interfaces.txt beside steam_settings content; generate it from
            // the genuine DLL exactly as the Next-Gen flow does.
            string interfacesPath = Path.Combine(settingsDir, "steam_interfaces.txt");
            if (!GameScannerService.LooksLikeGbeBinary(backupFile))
            {
                var found = _interfaceScanner.ScanSteamApiBinary(backupFile);
                if (found.Count > 0)
                {
                    _journal.WriteAllLinesTracked(game.GameDirectory, manifest, interfacesPath, found, Utf8NoBom, log);
                    log($"  -> Wrote steam_interfaces.txt ({found.Count} interfaces).");
                }
            }
            else if (!File.Exists(interfacesPath))
            {
                log("  -> [WARN] The original DLL is already an emulator build; skipped the interface scan.");
            }

            settingsDirs.Add(settingsDir);
            WriteLocalSaveFile(game, manifest, dll.Directory, log);
        }

        foreach (var dir in settingsDirs)
            WriteSettings(game.GameDirectory, manifest, dir, game, log);

        log("[SUCCESS] Legacy Stable deployed (original Goldberg, every change journaled for Undo All).");
    }

    /// <summary>
    /// Writes (or removes) the Legacy text settings in one steam_settings folder. Files RobinHood did
    /// not create are never deleted: the journal archives them instead.
    /// </summary>
    public void WriteSettings(string gameDir, RollbackManifest manifest, string settingsDir, ManagedGameEntry game, Action<string> log)
    {
        _journal.EnsureDirectoryTracked(gameDir, manifest, settingsDir);
        foreach (var (fileName, content) in LegacyConfigAdapter.BuildSteamSettings(game.Config, game.AppId))
        {
            string path = Path.Combine(settingsDir, fileName);
            if (content == null)
            {
                if (File.Exists(path))
                    _journal.DeleteFileTracked(gameDir, manifest, path, log);
                continue;
            }

            if (File.Exists(path))
            {
                try
                {
                    if (string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal))
                        continue;
                }
                catch { }
            }
            _journal.WriteAllTextTracked(gameDir, manifest, path, content, Utf8NoBom, log);
        }
        log($"  -> Wrote Legacy steam_settings in {Path.GetFileName(Path.GetDirectoryName(settingsDir) ?? settingsDir)}\\steam_settings");
    }

    private void WriteLocalSaveFile(ManagedGameEntry game, RollbackManifest manifest, string dllDir, Action<string> log)
    {
        string path = Path.Combine(dllDir, "local_save.txt");
        string? content = LegacyConfigAdapter.BuildLocalSaveFile(game.Config);
        if (content == null)
        {
            if (File.Exists(path)) _journal.DeleteFileTracked(game.GameDirectory, manifest, path, log);
            return;
        }
        _journal.WriteAllTextTracked(game.GameDirectory, manifest, path, content, Utf8NoBom, log);
    }
}
