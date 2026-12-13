using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace RobinHood.Models;

public enum PatchMode
{
    ExperimentalOverlay = 0,
    RegularStable = 1,
    ColdClientLoader = 2
}

public class DetectedDllInfo
{
    public string FullPath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public bool Is64Bit { get; set; }
    public string Architecture => Is64Bit ? "x64" : "x86";
    public bool HasBackup { get; set; }
    public bool IsPatched { get; set; }
}

public class DlcEntry : INotifyPropertyChanged
{
    private string _id = string.Empty;
    private string _name = string.Empty;
    private bool _enabled = true;

    public string Id
    {
        get => _id;
        set { _id = value; OnPropertyChanged(); }
    }

    public string Name
    {
        get => _name;
        set { _name = value; OnPropertyChanged(); }
    }

    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class ExtraDllEntry : INotifyPropertyChanged
{
    private string _sourcePath = string.Empty;
    private string _fileName = string.Empty;
    private bool _enabled = true;

    public string SourcePath
    {
        get => _sourcePath;
        set { _sourcePath = value; OnPropertyChanged(); }
    }

    public string FileName
    {
        get => _fileName;
        set { _fileName = value; OnPropertyChanged(); }
    }

    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class AchievementPreviewItem
{
    public string ApiName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public double GlobalPercent { get; set; }
    public bool Unlocked { get; set; }
    public string StatusBadge => Unlocked ? "UNLOCKED" : "LOCKED";
    public string PercentFormatted => $"{GlobalPercent:0.0}%";
}

public class SteamGameMetadata
{
    public string AppId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string HeaderImageUrl { get; set; } = string.Empty;
    public List<DlcEntry> Dlcs { get; set; } = new();
    public List<string> SupportedLanguages { get; set; } = new();
}

public class GbeConfigProfile
{
    // configs.user.ini
    public string AccountName { get; set; } = string.Empty;
    public string AccountSteamId { get; set; } = string.Empty;
    public string EpicId { get; set; } = string.Empty;
    public string Language { get; set; } = "english";
    public string IpCountry { get; set; } = "US";
    public bool UsePortableSaves { get; set; } = false;
    public string LocalSavePath { get; set; } = "./GSE_Saves";
    public string SavesFolderName { get; set; } = "GSE Saves";
    public string EncryptedTicketBase64 { get; set; } = string.Empty;

    // Media / Avatar / Font / Sounds
    public string AvatarSourcePath { get; set; } = string.Empty;
    public string FontOverrideSourcePath { get; set; } = string.Empty;
    public string FontOverrideFileName { get; set; } = string.Empty;
    public string AchievementSoundPath { get; set; } = string.Empty;
    public string FriendSoundPath { get; set; } = string.Empty;

    // configs.main.ini
    public bool NewAppTicket { get; set; } = true;
    public bool GcToken { get; set; } = true;
    public bool DisableLanOnly { get; set; } = false;
    public bool DisableNetworking { get; set; } = false;
    public int ListenPort { get; set; } = 47584;
    public bool OfflineMode { get; set; } = false;
    public bool EnableAccountAvatar { get; set; } = true;
    public bool AllowUnknownStats { get; set; } = false;
    public bool StatAchievementProgress { get; set; } = true;
    public bool SaveOnlyHigherStatProgress { get; set; } = true;
    public bool RecordPlaytime { get; set; } = true;
    public bool PausePlaytimeUnfocused { get; set; } = true;
    public int SteamHardwareType { get; set; } = 0; // 0=PC, 1=Deck, 2=Machine, 3=Frame
    public bool ShareLeaderboardsOverNetwork { get; set; } = false;
    public bool EnableSteamPreownedIds { get; set; } = false;
    public bool AchievementsBypass { get; set; } = false;
    public bool ForceSteamHttpSuccess { get; set; } = false;

    // configs.app.ini
    public bool IsBetaBranch { get; set; } = false;
    public string BranchName { get; set; } = "public";
    public bool UnlockAllDlcs { get; set; } = true;
    public bool EnableSteamInput { get; set; } = false;
    public string ControllerType { get; set; } = "XBOX360";
    public bool CreateDefaultCloudDir { get; set; } = false;
    public List<DlcEntry> Dlcs { get; set; } = new();
    public List<string> SupportedLanguages { get; set; } = new();
    public string AppPathsText { get; set; } = string.Empty;

    // configs.overlay.ini
    public bool EnableExperimentalOverlay { get; set; } = true;
    public int HookDelaySec { get; set; } = 0;
    public int RendererDetectorTimeoutSec { get; set; } = 15;
    public bool DisableAchievementNotification { get; set; } = false;
    public bool DisableFriendNotification { get; set; } = false;
    public bool DisableAchievementProgress { get; set; } = false;
    public bool DisableWarningAny { get; set; } = true;
    public bool AlwaysShowFps { get; set; } = false;
    public bool AlwaysShowFrametime { get; set; } = false;
    public bool AlwaysShowPlaytime { get; set; } = false;
    public bool EnableScreenshot { get; set; } = true;
    public string KeyCombo { get; set; } = "shift + tab";
    public string ScreenshotCombo { get; set; } = "f12";
    public double FontSize { get; set; } = 20.0;
    public double NotificationRounding { get; set; } = 10.0;
    public double NotificationAnimation { get; set; } = 0.35;
    public double NotificationDurationAchievement { get; set; } = 7.0;
    public double NotificationDurationProgress { get; set; } = 6.0;
    public string PosAchievement { get; set; } = "bot_right";
    public string PosInvitation { get; set; } = "top_right";
    public string NotificationHexColor { get; set; } = "#1E2436";
    public double BackgroundAlpha { get; set; } = 0.55;

    // LAN & Extra Files
    public string CustomBroadcastIps { get; set; } = string.Empty;
    public bool AutoAcceptAnyInvite { get; set; } = false;
    public string AutoAcceptInviteIds { get; set; } = string.Empty;
    public string PurchasedKeysText { get; set; } = string.Empty;
    public string DepotsText { get; set; } = string.Empty;
    public bool DeployLegacySteamOldLib { get; set; } = false;
    public List<ExtraDllEntry> ExtraDlls { get; set; } = new();

    // ColdClientLoader
    public bool ColdForceInjectSteamClient { get; set; } = false;
    public bool ColdForceInjectOverlay { get; set; } = false;
    public bool ColdInjectStubDrmExtra { get; set; } = false;
    public int ColdPersistenceMode { get; set; } = 0;
    public string ColdCommandLine { get; set; } = string.Empty;

    public GbeConfigProfile Clone()
    {
        var json = JsonSerializer.Serialize(this);
        return JsonSerializer.Deserialize<GbeConfigProfile>(json) ?? new GbeConfigProfile();
    }
}

public class ManagedGameEntry : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private string _appId = string.Empty;
    private string _gameDirectory = string.Empty;
    private string _executablePath = string.Empty;
    private string _launchArguments = string.Empty;
    private bool _runAsAdmin;
    private string _coverImageUrl = string.Empty;
    private ImageSource? _coverBitmap;
    private ImageSource? _thumbnailBitmap;
    private PatchMode _patchMode = PatchMode.ExperimentalOverlay;
    private bool _isPatched;
    private string _coreVersionUsed = string.Empty;
    private DateTime _lastModified = DateTime.Now;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name
    {
        get => _name;
        set { _name = value; OnPropertyChanged(); }
    }

    public string AppId
    {
        get => _appId;
        set { _appId = value; OnPropertyChanged(); }
    }

    public string GameDirectory
    {
        get => _gameDirectory;
        set { _gameDirectory = value; OnPropertyChanged(); }
    }

    public string ExecutablePath
    {
        get => _executablePath;
        set { _executablePath = value; OnPropertyChanged(); }
    }

    public string LaunchArguments
    {
        get => _launchArguments;
        set { _launchArguments = value; OnPropertyChanged(); }
    }

    public bool RunAsAdmin
    {
        get => _runAsAdmin;
        set { _runAsAdmin = value; OnPropertyChanged(); }
    }

    private bool _isPinned;
    /// <summary>Pinned games are listed above all others (any number can be pinned). Saved in library.json.</summary>
    public bool IsPinned
    {
        get => _isPinned;
        set { _isPinned = value; OnPropertyChanged(); }
    }

    public string CoverImageUrl
    {
        get => _coverImageUrl;
        set { _coverImageUrl = value; OnPropertyChanged(); }
    }

    [JsonIgnore]
    public ImageSource? CoverBitmap
    {
        get => _coverBitmap;
        set { _coverBitmap = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasCoverBitmap)); }
    }

    [JsonIgnore]
    public ImageSource? ThumbnailBitmap
    {
        get => _thumbnailBitmap;
        set { _thumbnailBitmap = value; OnPropertyChanged(); }
    }

    [JsonIgnore]
    public bool HasCoverBitmap => _coverBitmap != null;

    public PatchMode PatchMode
    {
        get => _patchMode;
        set { _patchMode = value; OnPropertyChanged(); OnPropertyChanged(nameof(PatchModeLabel)); NotifyEngineLabels(); }
    }

    public bool IsPatched
    {
        get => _isPatched;
        set { _isPatched = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusLabel)); OnPropertyChanged(nameof(StatusColorHex)); OnPropertyChanged(nameof(SidebarTitleColorHex)); OnPropertyChanged(nameof(RequiresPatchTransition)); }
    }

    public string CoreVersionUsed
    {
        get => _coreVersionUsed;
        set { _coreVersionUsed = value; OnPropertyChanged(); }
    }

    public DateTime LastModified
    {
        get => _lastModified;
        set { _lastModified = value; OnPropertyChanged(); }
    }

    // ---- Engine backend: desired selection vs what is actually deployed on disk ----
    // Desired = Backend + PatchMode (PatchMode keeps its original meaning: the Next-Gen mode).
    // Applied = Applied* fields, written only after a deployment fully succeeds.
    // Records saved before 0.9.2 have none of these keys: Backend defaults to NextGen and
    // LibraryMigration fills the applied fields for games that were already patched.

    private EngineBackend _backend = EngineBackend.NextGen;
    private EngineBackend? _appliedBackend;
    private PatchMode? _appliedPatchMode;
    private string _appliedEngineFingerprint = string.Empty;
    private string _appliedArchitecture = string.Empty;
    private DateTime? _appliedAt;
    private DeploymentState _deploymentState = DeploymentState.None;

    /// <summary>The backend the user wants for this game. Changing it never patches by itself.</summary>
    public EngineBackend Backend
    {
        get => _backend;
        set { _backend = value; OnPropertyChanged(); NotifyEngineLabels(); }
    }

    /// <summary>The backend currently deployed in the game folder, or null when none is.</summary>
    public EngineBackend? AppliedBackend
    {
        get => _appliedBackend;
        set { _appliedBackend = value; OnPropertyChanged(); NotifyEngineLabels(); }
    }

    /// <summary>The Next-Gen mode currently deployed, or null (also null for Legacy Stable).</summary>
    public PatchMode? AppliedPatchMode
    {
        get => _appliedPatchMode;
        set { _appliedPatchMode = value; OnPropertyChanged(); NotifyEngineLabels(); }
    }

    /// <summary>SHA-256 prefix of the engine payload that was deployed.</summary>
    public string AppliedEngineFingerprint
    {
        get => _appliedEngineFingerprint;
        set { _appliedEngineFingerprint = value ?? string.Empty; OnPropertyChanged(); }
    }

    /// <summary>Architectures deployed, for example "x64" or "x86+x64".</summary>
    public string AppliedArchitecture
    {
        get => _appliedArchitecture;
        set { _appliedArchitecture = value ?? string.Empty; OnPropertyChanged(); }
    }

    public DateTime? AppliedAt
    {
        get => _appliedAt;
        set { _appliedAt = value; OnPropertyChanged(); }
    }

    public DeploymentState DeploymentState
    {
        get => _deploymentState;
        set { _deploymentState = value; OnPropertyChanged(); NotifyEngineLabels(); }
    }

    [JsonIgnore]
    public EngineSelection DesiredSelection => Backend == EngineBackend.LegacyStable
        ? EngineSelection.Legacy
        : EngineSelection.NextGen(PatchMode);

    [JsonIgnore]
    public EngineSelection? AppliedSelection => AppliedBackend switch
    {
        EngineBackend.LegacyStable => EngineSelection.Legacy,
        EngineBackend.NextGen when AppliedPatchMode is PatchMode m => EngineSelection.NextGen(m),
        _ => null
    };

    /// <summary>True when the folder is patched with something other than the desired selection.</summary>
    [JsonIgnore]
    public bool RequiresPatchTransition => IsPatched && AppliedSelection is EngineSelection applied && applied != DesiredSelection;

    [JsonIgnore]
    public string DesiredSelectionLabel => DesiredSelection.Label;

    [JsonIgnore]
    public string AppliedSelectionLabel => AppliedSelection?.Label ?? "Not applied";

    private void NotifyEngineLabels()
    {
        OnPropertyChanged(nameof(DesiredSelection));
        OnPropertyChanged(nameof(AppliedSelection));
        OnPropertyChanged(nameof(RequiresPatchTransition));
        OnPropertyChanged(nameof(DesiredSelectionLabel));
        OnPropertyChanged(nameof(AppliedSelectionLabel));
    }

    public List<DetectedDllInfo> DetectedDlls { get; set; } = new();
    public GbeConfigProfile Config { get; set; } = new();

    public string StatusLabel => IsPatched ? "PATCHED" : "ORIGINAL";
    public string StatusColorHex => IsPatched ? "#59BF40" : "#5D6570";
    public string SidebarTitleColorHex => IsPatched ? "#FFFFFF" : "#8B929A";
    public string DlcSummaryBadge => Config.Dlcs.Count > 0 ? $"{Config.Dlcs.Count} DLCs" : "Base";
    public string PatchModeLabel => PatchMode switch
    {
        PatchMode.ExperimentalOverlay => "Experimental + Overlay",
        PatchMode.RegularStable => "Regular Stable",
        PatchMode.ColdClientLoader => "ColdClient Zero-Touch",
        _ => "Unknown"
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class InstalledCoreInfo
{
    /// <summary>
    /// Which backend produced these files. Patchers refuse an engine of the wrong backend, so
    /// Legacy Stable and Next-Gen binaries can never be mixed in one deployment.
    /// </summary>
    public EngineBackend Backend { get; set; } = EngineBackend.NextGen;

    /// <summary>SHA-256 prefix of the embedded payload these files were unpacked from.</summary>
    public string Fingerprint { get; set; } = string.Empty;

    public string VersionTag { get; set; } = string.Empty;
    public string InstallDirectory { get; set; } = string.Empty;
    public DateTime InstalledAt { get; set; }
    public string? RegularDll32 { get; set; }
    public string? RegularDll64 { get; set; }
    public string? ExperimentalDll32 { get; set; }
    public string? ExperimentalDll64 { get; set; }
    public string? SteamClient32 { get; set; }
    public string? SteamClient64 { get; set; }
    public string? ExperimentalStubClient32 { get; set; }
    public string? ExperimentalStubClient64 { get; set; }
    public string? OverlayRenderer32 { get; set; }
    public string? OverlayRenderer64 { get; set; }
    public string? ColdLoader32 { get; set; }
    public string? ColdLoader64 { get; set; }
    public string? ExtraDrmDll32 { get; set; }
    public string? ExtraDrmDll64 { get; set; }
    public string? LobbyConnect32 { get; set; }
    public string? LobbyConnect64 { get; set; }
    public string? SteamOldLibDll { get; set; }
    public string? ExampleSoundsDir { get; set; }

    public bool IsValid =>
        !string.IsNullOrEmpty(RegularDll64) ||
        !string.IsNullOrEmpty(ExperimentalDll64) ||
        !string.IsNullOrEmpty(RegularDll32);
}

public class AppPreferences
{
    public string ActiveTheme { get; set; } = "SteamModern";
    public string ActiveAppIcon { get; set; } = "green";
    public string ActiveBackground { get; set; } = "bg_ruined_castle";
    public double BackgroundOpacity { get; set; } = 0.35;
    public string CustomBackgroundPath { get; set; } = string.Empty;
    public string UiLanguage { get; set; } = "en";

    // Legacy keys retained purely so existing preferences.json files keep deserializing cleanly.
    // Robin Hood now ships a single built-in engine, so nothing reads or writes these any more.
    public string PreferredBuildVariant { get; set; } = "vs26";
    public string ActiveCoreVersion { get; set; } = string.Empty;

    public bool MinimizeToTray { get; set; } = false;
    public bool HideActivityConsole { get; set; } = false;

    public bool AutoSyncDisplay { get; set; } = true;

    public string UiScaleMode { get; set; } = "auto";
    public string SteamWebApiKey { get; set; } = string.Empty;
    public GbeConfigProfile DefaultProfile { get; set; } = new();
}
