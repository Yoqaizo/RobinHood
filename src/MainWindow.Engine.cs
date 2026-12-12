using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using RobinHood.Models;
using RobinHood.Services;

namespace RobinHood;

public partial class MainWindow : Window
{
    #region Dual Backend: engine selection modal, Library backend selector, deployments

    private LegacyEngineService _legacyEngineService = null!;
    private EngineDeploymentService _deploymentService = null!;
    private TaskCompletionSource<EngineSelection?>? _engineSelectTcs;
    private EngineSelectionState? _engineSelectState;

    /// <summary>Called from the constructor, before the library is loaded.</summary>
    private void InitializeEngines()
    {
        _legacyEngineService = new LegacyEngineService();
        // Deployments share _diskSyncGate with the background settings sync, so a debounced
        // auto-save can never race a patch or rollback in the same folder.
        _deploymentService = new EngineDeploymentService(_engineService, _legacyEngineService, _patcherService, _journalService, _diskSyncGate);
    }

    private string L(string key) => LocalizationService.T(_prefs.UiLanguage, key);

    /// <summary>
    /// Deploys the game's desired engine selection with consistent logging, and returns true on
    /// success. Shows the reason and leaves the game consistent on failure.
    /// </summary>
    private async Task<bool> DeployGameAsync(ManagedGameEntry game, string errorTitle, EngineSelection? selection = null, bool showErrors = true)
    {
        try
        {
            var result = await _deploymentService.DeployAsync(game, msg => Dispatcher.Invoke(() => AppendLog(msg)), selection);
            AppendLog($"[ENGINE] {result.Summary}");
            return true;
        }
        catch (Exception ex)
        {
            AppendLog($"[ERROR] {game.Name}: {ex.Message}");
            if (showErrors)
                MessageBox.Show(ex.Message, errorTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            _storageService.SaveLibrary(_library);
            if (ReferenceEquals(game, _currentGame)) RefreshEngineStatus(game);
        }
    }

    // ---------------- Modal ----------------

    /// <summary>
    /// Shows the two-card selection modal and returns the user's choice, or null when cancelled.
    /// Nothing is pre-selected, and nothing touches the game until the caller acts on the result.
    /// </summary>
    private Task<EngineSelection?> ShowEngineSelectModalAsync(string gameName, string? progressNote = null)
    {
        _engineSelectTcs?.TrySetResult(null);
        _engineSelectTcs = new TaskCompletionSource<EngineSelection?>();

        // Both engines are embedded in every build (a missing payload fails the build), so both
        // cards are always selectable.
        bool legacyAvailable = _deploymentService.IsAvailable(EngineBackend.LegacyStable);
        _engineSelectState = new EngineSelectionState(legacyAvailable);

        EngineSelectGameNameText.Text = string.IsNullOrWhiteSpace(progressNote)
            ? (string.IsNullOrWhiteSpace(gameName) ? "Unknown Game" : gameName)
            : $"{gameName}  ·  {progressNote}";
        EngineSelectErrorText.Visibility = Visibility.Collapsed;

        _uiSyncDepth++;
        try
        {
            EngineModeRegular.IsChecked = false;
            EngineModeExperimental.IsChecked = false;
            EngineModeColdClient.IsChecked = false;
        }
        finally
        {
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }
        RenderEngineSelection(animateModes: false);

        EngineSelectOverlay.Visibility = Visibility.Visible;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        EngineSelectOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        EngineSelectScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        EngineSelectScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        Dispatcher.BeginInvoke(() => (legacyAvailable ? EngineCardLegacy : EngineCardNextGen).Focus(), System.Windows.Threading.DispatcherPriority.Input);

        return _engineSelectTcs.Task;
    }

    private void RenderEngineSelection(bool animateModes)
    {
        var st = _engineSelectState;
        if (st == null) return;

        var accent = (Brush)Application.Current.Resources["AccentPrimaryBrush"];
        var subtle = (Brush)Application.Current.Resources["BorderSubtleBrush"];
        bool legacy = st.Backend == EngineBackend.LegacyStable;
        bool nextGen = st.Backend == EngineBackend.NextGen;

        EngineCardLegacy.BorderBrush = legacy ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#59BF40")) : subtle;
        EngineCardNextGen.BorderBrush = nextGen ? accent : subtle;
        EngineLegacyCheck.Visibility = legacy ? Visibility.Visible : Visibility.Collapsed;
        EngineNextGenCheck.Visibility = nextGen ? Visibility.Visible : Visibility.Collapsed;

        bool wasHidden = EngineModesPanel.Visibility != Visibility.Visible;
        EngineModesPanel.Visibility = st.ShowNextGenModes ? Visibility.Visible : Visibility.Collapsed;
        if (st.ShowNextGenModes && wasHidden && animateModes && IsLoaded)
            AnimateSubViewIn(EngineModesPanel, EngineModesPanelTransform);

        EngineModalConfirmBtn.IsEnabled = st.CanConfirm;
    }

    private void EngineCardLegacy_Click(object sender, RoutedEventArgs e)
    {
        if (_engineSelectState?.SelectLegacy() != true) return;
        _uiSyncDepth++;
        try
        {
            // Legacy has no modes: clear any Next-Gen sub-selection.
            EngineModeRegular.IsChecked = false;
            EngineModeExperimental.IsChecked = false;
            EngineModeColdClient.IsChecked = false;
        }
        finally
        {
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }
        RenderEngineSelection(animateModes: false);
    }

    private void EngineCardNextGen_Click(object sender, RoutedEventArgs e)
    {
        if (_engineSelectState?.SelectNextGen() != true) return;
        RenderEngineSelection(animateModes: true);
        if (_engineSelectState.NextGenMode == null)
            Dispatcher.BeginInvoke(() => EngineModeRegular.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void EngineMode_Checked(object sender, RoutedEventArgs e)
    {
        if (IsSyncingUi || sender is not RadioButton rb || !int.TryParse(rb.Tag as string, out int tag)) return;
        if (_engineSelectState?.SelectMode((PatchMode)tag) != true) return;
        RenderEngineSelection(animateModes: true);
    }

    private void EngineSelectConfirmBtn_Click(object sender, RoutedEventArgs e) => ResolveEngineSelect(confirm: true);
    private void EngineSelectCancelBtn_Click(object sender, RoutedEventArgs e) => ResolveEngineSelect(confirm: false);
    private void EngineSelectCancel_MouseDown(object sender, MouseButtonEventArgs e) => ResolveEngineSelect(confirm: false);

    /// <summary>Closes the modal exactly once. Repeated clicks or key presses are ignored.</summary>
    private void ResolveEngineSelect(bool confirm)
    {
        var st = _engineSelectState;
        var tcs = _engineSelectTcs;
        if (st == null || tcs == null) return;

        EngineSelection? result = null;
        if (confirm)
        {
            if (!st.TryConfirm(out var sel))
            {
                EngineSelectErrorText.Text = st.Backend == EngineBackend.NextGen ? L("EngineModalPickMode") : L("EngineModalPickEngine");
                EngineSelectErrorText.Visibility = Visibility.Visible;
                return;
            }
            result = sel;
        }
        else if (!st.Cancel())
        {
            return;
        }

        EngineModalConfirmBtn.IsEnabled = false;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (_engineSelectTcs == null || _engineSelectTcs.Task.IsCompleted)
                EngineSelectOverlay.Visibility = Visibility.Collapsed;
        };
        EngineSelectOverlay.BeginAnimation(OpacityProperty, fade);
        tcs.TrySetResult(result);
    }

    /// <summary>Escape cancels, Enter confirms when the modal is open. Returns true if handled.</summary>
    private bool HandleEngineSelectKey(Key key)
    {
        if (EngineSelectOverlay.Visibility != Visibility.Visible || _engineSelectState?.IsResolved != false) return false;
        if (key == Key.Escape) { ResolveEngineSelect(confirm: false); return true; }
        // Enter on a focused button (e.g. Cancel) must activate THAT button, not confirm the patch.
        if (key == Key.Enter && Keyboard.FocusedElement is System.Windows.Controls.Button) return false;
        if (key == Key.Enter && _engineSelectState.CanConfirm) { ResolveEngineSelect(confirm: true); return true; }
        return false;
    }

    /// <summary>Applies a confirmed modal selection to the game's desired state (no patching).</summary>
    private static void ApplySelectionToGame(ManagedGameEntry game, EngineSelection selection)
    {
        game.Backend = selection.Backend;
        if (selection.NextGenMode is PatchMode mode)
        {
            game.PatchMode = mode;
            // Same overlay coupling as the Library mode selector.
            if (mode == PatchMode.ExperimentalOverlay) game.Config.EnableExperimentalOverlay = true;
            else if (mode == PatchMode.RegularStable) game.Config.EnableExperimentalOverlay = false;
        }
        // Legacy Stable leaves PatchMode and every Next-Gen setting untouched, so switching back
        // later restores them exactly.
    }

    // ---------------- Library backend selector ----------------

    private void EngineBackendCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSyncingUi || _currentGame == null || EngineBackendCombo.SelectedItem is not ComboBoxItem item) return;
        if (!int.TryParse(item.Tag as string, out int tag)) return;
        var backend = (EngineBackend)tag;

        // Only the desired selection changes. Nothing is patched until the user presses PATCH.
        _currentGame.Backend = backend;
        _storageService.SaveLibrary(_library);
        SyncEngineSelectorsToGame(_currentGame);
        if (_currentGame.RequiresPatchTransition)
            AppendLog($"[ENGINE] {_currentGame.Name}: {_currentGame.DesiredSelectionLabel} selected. Press PATCH to switch from {_currentGame.AppliedSelectionLabel}.");
    }

    /// <summary>Puts the Library selectors in line with the game, without triggering handlers.</summary>
    private void SyncEngineSelectorsToGame(ManagedGameEntry game)
    {
        _uiSyncDepth++;
        try
        {
            EngineBackendCombo.SelectedItem = game.Backend == EngineBackend.LegacyStable ? EngineBackendItemLegacy : EngineBackendItemNextGen;
            bool nextGen = game.Backend == EngineBackend.NextGen;
            PatchModeCombo.IsEnabled = nextGen;
            PatchModeCombo.Opacity = nextGen ? 1.0 : 0.5;
            LblPatchMode.Opacity = nextGen ? 1.0 : 0.5;
        }
        finally
        {
            _uiSyncDepth = Math.Max(0, _uiSyncDepth - 1);
        }
        RefreshEngineStatus(game);
    }

    /// <summary>
    /// One line describing selected vs deployed engine. It never claims an engine is active just
    /// because DLLs exist: "deployed" comes only from a recorded successful deployment.
    /// </summary>
    private void RefreshEngineStatus(ManagedGameEntry game)
    {
        if (EngineStatusText == null) return;
        string selected = game.DesiredSelectionLabel;
        string status;
        Brush color;
        if (!game.IsPatched)
        {
            status = $"{L("EngineStatusSelected")}: {selected} · {L("EngineStatusNotApplied")}";
            color = (Brush)Application.Current.Resources["TextSecondaryBrush"];
        }
        else if (game.RequiresPatchTransition)
        {
            status = $"{L("EngineStatusSelected")}: {selected} · {L("EngineStatusDeployed")}: {game.AppliedSelectionLabel} · {L("EngineStatusPatchToSwitch")}";
            color = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E5A93C"));
        }
        else
        {
            string version = string.IsNullOrEmpty(game.CoreVersionUsed) ? string.Empty : $" · {game.CoreVersionUsed}";
            string arch = string.IsNullOrEmpty(game.AppliedArchitecture) ? string.Empty : $" · {game.AppliedArchitecture}";
            string inferred = game.DeploymentState == DeploymentState.Unknown ? $" · {L("EngineStatusInferred")}" : string.Empty;
            status = $"{L("EngineStatusDeployed")}: {game.AppliedSelectionLabel}{version}{arch}{inferred}";
            color = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#59BF40"));
        }
        EngineStatusText.Text = status;
        EngineStatusText.Foreground = color;
        EngineStatusText.ToolTip = status;
    }

    #endregion
}
