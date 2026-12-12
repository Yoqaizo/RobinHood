using System;
using System.Collections.Generic;

namespace RobinHood.Models;

/// <summary>
/// Which emulator backend a game uses. Stored as an integer in library.json.
/// NextGen MUST stay 0: records written before backends existed have no value and
/// deserialize to NextGen, which is exactly the migration the app promises.
/// </summary>
public enum EngineBackend
{
    NextGen = 0,
    LegacyStable = 1
}

/// <summary>What RobinHood last did to a game folder. Stored as an integer.</summary>
public enum DeploymentState
{
    /// <summary>Nothing deployed by RobinHood, or everything was undone.</summary>
    None = 0,
    /// <summary>The last deployment finished and was recorded.</summary>
    Deployed = 1,
    /// <summary>The last deployment failed; RobinHood rolled the folder back.</summary>
    Failed = 2,
    /// <summary>Patched before RobinHood tracked deployments; details were inferred on migration.</summary>
    Unknown = 3
}

/// <summary>Features an engine selection really supports. Used to gate UI and fixes.</summary>
[Flags]
public enum EngineCapability
{
    None = 0,
    /// <summary>Replaces the game's steam_api(64).dll.</summary>
    DllReplacement = 1 << 0,
    /// <summary>Starts the game through steamclient_loader without touching game DLLs.</summary>
    ColdClientLoader = 1 << 1,
    /// <summary>In-game Shift+Tab overlay.</summary>
    Overlay = 1 << 2,
    /// <summary>configs.user/main/app/overlay.ini (gbe_fork).</summary>
    IniConfiguration = 1 << 3,
    /// <summary>Original Goldberg plain-text steam_settings files.</summary>
    TextConfiguration = 1 << 4,
    /// <summary>steam_interfaces.txt generated from the original DLL.</summary>
    SteamInterfacesFile = 1 << 5,
    /// <summary>lobby_connect tool for LAN lobby discovery.</summary>
    LobbyConnect = 1 << 6,
    /// <summary>Stub DRM extra DLL injection.</summary>
    StubDrmExtras = 1 << 7,
    /// <summary>Lightweight steamclient(64).dll stubs used by the troubleshooter.</summary>
    SteamClientStubs = 1 << 8
}

/// <summary>A backend plus, for Next-Gen, its mode. Legacy Stable has no modes.</summary>
public readonly record struct EngineSelection(EngineBackend Backend, PatchMode? NextGenMode)
{
    public static EngineSelection Legacy => new(EngineBackend.LegacyStable, null);
    public static EngineSelection NextGen(PatchMode mode) => new(EngineBackend.NextGen, mode);

    public bool IsValid => Backend == EngineBackend.LegacyStable
        ? NextGenMode == null
        : NextGenMode is PatchMode m && Enum.IsDefined(m);

    /// <summary>Plain-language label for logs and status lines.</summary>
    public string Label => Backend == EngineBackend.LegacyStable
        ? EngineCatalog.LegacyDisplayName
        : $"{EngineCatalog.NextGenDisplayName} · {EngineCatalog.ModeLabel(NextGenMode ?? PatchMode.RegularStable)}";
}

/// <summary>Static facts about the backends: names, modes and verified capabilities.</summary>
public static class EngineCatalog
{
    public const string LegacyDisplayName = "Legacy Stable";
    public const string NextGenDisplayName = "Next-Gen";
    public const string LegacyUpstream = "Original Goldberg Emulator";
    public const string NextGenUpstream = "Detanup01 GBE Fork";

    public static readonly IReadOnlyList<PatchMode> NextGenModes = new[]
    {
        PatchMode.RegularStable,
        PatchMode.ExperimentalOverlay,
        PatchMode.ColdClientLoader
    };

    public static string DisplayName(EngineBackend backend) =>
        backend == EngineBackend.LegacyStable ? LegacyDisplayName : NextGenDisplayName;

    public static string ModeLabel(PatchMode mode) => mode switch
    {
        PatchMode.RegularStable => "Regular Stable",
        PatchMode.ExperimentalOverlay => "Experimental Overlay",
        PatchMode.ColdClientLoader => "ColdClientLoader",
        _ => "Unknown"
    };

    /// <summary>
    /// Capabilities that are actually implemented for a selection. Legacy Stable is the original
    /// regular Goldberg build: no overlay, no ColdClient, no INI files.
    /// </summary>
    public static EngineCapability Capabilities(EngineSelection selection)
    {
        if (selection.Backend == EngineBackend.LegacyStable)
            return EngineCapability.DllReplacement | EngineCapability.TextConfiguration | EngineCapability.SteamInterfacesFile;

        var common = EngineCapability.IniConfiguration | EngineCapability.LobbyConnect | EngineCapability.SteamClientStubs;
        return selection.NextGenMode switch
        {
            PatchMode.ExperimentalOverlay => common | EngineCapability.DllReplacement | EngineCapability.SteamInterfacesFile | EngineCapability.Overlay,
            PatchMode.ColdClientLoader => common | EngineCapability.ColdClientLoader | EngineCapability.Overlay | EngineCapability.StubDrmExtras,
            _ => common | EngineCapability.DllReplacement | EngineCapability.SteamInterfacesFile
        };
    }

    public static bool Supports(EngineSelection selection, EngineCapability capability) =>
        (Capabilities(selection) & capability) == capability;
}
