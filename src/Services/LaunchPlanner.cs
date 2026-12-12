using System.IO;
using System.Linq;
using RobinHood.Models;

namespace RobinHood.Services;

/// <summary>
/// Decides what to start when the user presses PLAY. It follows the engine that is DEPLOYED in the
/// folder, never the one merely selected: a game switched to ColdClientLoader but not re-patched yet
/// still starts the normal way, and Legacy Stable (DLL replacement) always starts the game itself.
/// </summary>
public static class LaunchPlanner
{
    public static bool UsesColdClientLoader(ManagedGameEntry game) =>
        game.IsPatched &&
        game.AppliedBackend == EngineBackend.NextGen &&
        game.AppliedPatchMode == PatchMode.ColdClientLoader;

    /// <summary>The executable to start, or the game's own exe when no loader applies.</summary>
    public static string ResolveLaunchTarget(ManagedGameEntry game)
    {
        string target = game.ExecutablePath;
        if (!UsesColdClientLoader(game) || !Directory.Exists(game.GameDirectory))
            return target;

        string steamExe = Path.Combine(game.GameDirectory, "steam.exe");
        if (game.Config.ColdPersistenceMode == 2 && GameScannerService.LooksLikeColdClientBinary(steamExe))
            return steamExe;

        string? loader = Directory.GetFiles(game.GameDirectory, "steamclient_loader*.exe").FirstOrDefault();
        return string.IsNullOrEmpty(loader) ? target : loader;
    }
}
