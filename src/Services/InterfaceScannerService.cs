using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RobinHood.Services;

public class InterfaceScannerService
{
    // Exact 36 interface regex patterns ported from Detanup01/gbe_fork tools/generate_interfaces/generate_interfaces.cpp
    private static readonly string[] InterfacePatterns =
    {
        @"STEAMAPPS_INTERFACE_VERSION\d+",
        @"SteamApps\d+",
        @"STEAMAPPLIST_INTERFACE_VERSION\d+",
        @"STEAMAPPTICKET_INTERFACE_VERSION\d+",
        @"SteamClient\d+",

        @"STEAMCONTROLLER_INTERFACE_VERSION",
        @"SteamController\d+",

        @"SteamFriends\d+",

        @"SteamGameServerStats\d+",
        @"SteamGameCoordinator\d+",
        @"SteamGameServer\d+",

        @"STEAMHTMLSURFACE_INTERFACE_VERSION_\d+",
        @"STEAMHTTP_INTERFACE_VERSION\d+",

        @"SteamInput\d+",
        @"STEAMINVENTORY_INTERFACE_V\d+",

        @"SteamMatchMakingServers\d+",
        @"SteamMatchMaking\d+",
        @"SteamMatchGameSearch\d+",

        @"SteamParties\d+",

        @"STEAMMUSIC_INTERFACE_VERSION\d+",
        @"STEAMMUSICREMOTE_INTERFACE_VERSION\d+",

        @"SteamNetworkingMessages\d+",
        @"SteamNetworkingSockets\d+",
        @"SteamNetworkingUtils\d+",
        @"SteamNetworking\d+",

        @"STEAMPARENTALSETTINGS_INTERFACE_VERSION\d+",
        @"STEAMREMOTEPLAY_INTERFACE_VERSION\d+",
        @"STEAMREMOTESTORAGE_INTERFACE_VERSION\d+",
        @"STEAMSCREENSHOTS_INTERFACE_VERSION\d+",

        @"STEAMTIMELINE_INTERFACE_V\d+",
        @"STEAMUGC_INTERFACE_VERSION\d+",

        @"SteamUser\d+",
        @"STEAMUSERSTATS_INTERFACE_VERSION\d+",

        @"SteamUtils\d+",

        @"STEAMVIDEO_INTERFACE_V\d+",

        @"STEAMUNIFIEDMESSAGES_INTERFACE_VERSION\d+",

        @"SteamMasterServerUpdater\d+",
    };

    public List<string> ScanSteamApiBinary(string dllPath)
    {
        if (!File.Exists(dllPath))
            throw new FileNotFoundException("Original Steam API binary not found.", dllPath);

        byte[] rawBytes = File.ReadAllBytes(dllPath);
        string binaryText = Encoding.Latin1.GetString(rawBytes);

        var results = new List<string>();

        foreach (string pattern in InterfacePatterns)
        {
            var matches = Regex.Matches(binaryText, pattern, RegexOptions.CultureInvariant)
                               .Select(m => m.Value)
                               .Distinct(StringComparer.Ordinal)
                               .ToList();

            if (pattern == @"SteamClient\d+" &&
                matches.Count > 1 &&
                matches.Contains("SteamClient017"))
            {
                matches = new List<string> { "SteamClient017" };
            }

            results.AddRange(matches);
        }

        return results;
    }
}
