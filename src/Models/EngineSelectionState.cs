namespace RobinHood.Models;

/// <summary>
/// The rules of the engine-selection modal, kept free of WPF so they can be unit tested.
///  - Nothing is pre-selected.
///  - Legacy Stable needs no mode; choosing it clears any Next-Gen mode.
///  - Next-Gen needs exactly one mode before Confirm is possible.
///  - The dialog resolves once: a second Confirm or Cancel is ignored (no duplicate submissions).
/// </summary>
public sealed class EngineSelectionState
{
    public EngineSelectionState(bool legacyAvailable)
    {
        LegacyAvailable = legacyAvailable;
    }

    public bool LegacyAvailable { get; }
    public EngineBackend? Backend { get; private set; }
    public PatchMode? NextGenMode { get; private set; }
    public bool IsResolved { get; private set; }
    public bool WasCancelled { get; private set; }

    public bool ShowNextGenModes => Backend == EngineBackend.NextGen;

    public bool CanConfirm => !IsResolved && Backend switch
    {
        EngineBackend.LegacyStable => LegacyAvailable,
        EngineBackend.NextGen => NextGenMode.HasValue,
        _ => false
    };

    /// <summary>Returns false (and changes nothing) when Legacy is unavailable or the dialog is closed.</summary>
    public bool SelectLegacy()
    {
        if (IsResolved || !LegacyAvailable) return false;
        Backend = EngineBackend.LegacyStable;
        NextGenMode = null;
        return true;
    }

    public bool SelectNextGen()
    {
        if (IsResolved) return false;
        Backend = EngineBackend.NextGen;
        return true;
    }

    public bool SelectMode(PatchMode mode)
    {
        if (IsResolved || !System.Enum.IsDefined(mode)) return false;
        Backend = EngineBackend.NextGen;
        NextGenMode = mode;
        return true;
    }

    /// <summary>Resolves the dialog with the current selection, once.</summary>
    public bool TryConfirm(out EngineSelection selection)
    {
        selection = default;
        if (!CanConfirm) return false;
        selection = Backend == EngineBackend.LegacyStable
            ? EngineSelection.Legacy
            : EngineSelection.NextGen(NextGenMode!.Value);
        IsResolved = true;
        return true;
    }

    /// <summary>Resolves the dialog as cancelled. Returns false if it was already resolved.</summary>
    public bool Cancel()
    {
        if (IsResolved) return false;
        IsResolved = true;
        WasCancelled = true;
        return true;
    }
}
