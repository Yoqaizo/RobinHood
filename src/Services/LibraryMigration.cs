using System;
using System.Collections.Generic;
using RobinHood.Models;

namespace RobinHood.Services;

/// <summary>
/// Brings library.json records written before 0.9.2 up to the dual-backend model, in memory.
///
/// Rules (never destructive, never re-targeting a game):
///  - PatchMode keeps its stored integer value and meaning. It is never reordered or reinterpreted.
///  - A record without a backend key already deserializes to <see cref="EngineBackend.NextGen"/>,
///    because NextGen = 0. Nothing is ever migrated to Legacy Stable.
///  - A game that was patched before RobinHood tracked deployments gets its applied backend recorded
///    as Next-Gen with its stored PatchMode, and <see cref="DeploymentState.Unknown"/> to make clear
///    the values were inferred.
/// </summary>
public static class LibraryMigration
{
    /// <summary>Returns how many records were changed.</summary>
    public static int Apply(IEnumerable<ManagedGameEntry> games)
    {
        int changed = 0;
        foreach (var g in games)
        {
            if (g == null) continue;
            bool touched = false;

            if (!Enum.IsDefined(g.Backend))
            {
                g.Backend = EngineBackend.NextGen;
                touched = true;
            }

            if (g.IsPatched && g.AppliedBackend == null)
            {
                g.AppliedBackend = EngineBackend.NextGen;
                g.AppliedPatchMode = Enum.IsDefined(g.PatchMode) ? g.PatchMode : PatchMode.ExperimentalOverlay;
                if (string.IsNullOrEmpty(g.AppliedEngineFingerprint) &&
                    g.CoreVersionUsed.StartsWith("builtin-", StringComparison.Ordinal))
                    g.AppliedEngineFingerprint = g.CoreVersionUsed["builtin-".Length..];
                g.DeploymentState = DeploymentState.Unknown;
                touched = true;
            }
            else if (!g.IsPatched && g.AppliedBackend != null && g.DeploymentState == DeploymentState.Deployed)
            {
                // Inconsistent record (e.g. files restored outside RobinHood): trust the disk scan.
                EngineDeploymentService.MarkNotApplied(g);
                touched = true;
            }

            if (touched) changed++;
        }
        return changed;
    }
}
