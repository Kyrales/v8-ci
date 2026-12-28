using System.Windows;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class DirectRunsView
{
    private StageSelectionState? stageSelection;
    private string? catalogError;
    private CancellationTokenSource? catalogRequest;
    private SelectionInputs? catalogInputs;
    private (SelectionInputs Inputs, string Fingerprint, IReadOnlyList<string> StageIds)? rememberedSelection;
    private bool showingRunResult;
    private bool PartialRunEnabled => PartialPipeline.IsChecked == true;
    private bool EditingStages => !HistoryMode && PartialRunEnabled && !active && !showingRunResult;
    private bool PartialRunReady => !PartialRunEnabled || stageSelection is { ValidationError: null } && catalogInputs is not null;
    private IReadOnlyList<string>? RequestedStageIds => PartialRunEnabled ? stageSelection?.SelectedSourceIds : null;

    private void PartialModeChanged(object sender, RoutedEventArgs e)
    {
        ClearLaunchFailure();
        showingRunResult = false;
        RefreshStageCatalog();
    }

    private void EditStagesAfterResult(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, LaunchParameters) || !showingRunResult || !PartialRunEnabled || active) return;
        showingRunResult = false;
        if (stageSelection is null) RefreshStageCatalog();
        else UpdateButtons();
    }

    private void UpdateRunActivity(bool isActive)
    {
        var finished = active && !isActive;
        active = isActive;
        if (!finished || !PartialRunEnabled) return;
        showingRunResult = true;
        LaunchParameters.IsExpanded = false;
        UpdateButtons();
    }

    private sealed record SelectionInputs(DocumentSet Project, RemoteWorkspace Workspace, string Pipeline,
        string Profile, string Image, string ConfigurationHash);

    private void StageSelectionChanged(object? sender, EventArgs e)
    {
        ClearLaunchFailure();
        if (catalogInputs is { } inputs && stageSelection is { } selection)
            rememberedSelection = (inputs, selection.Catalog.Fingerprint, selection.SelectedSourceIds);
        UpdateButtons();
    }

    private void ClearStageCatalog()
    {
        catalogRequest?.Cancel();
        catalogRequest = null;
        if (stageSelection is not null) stageSelection.Changed -= StageSelectionChanged;
        stageSelection = null;
        catalogInputs = null;
        catalogError = null;
        SelectionGraph.Selection = null;
        SelectionGraph.Plan = null;
    }

    private async void RefreshStageCatalog()
    {
        ClearStageCatalog();
        UpdateButtons();
        if (!EditingStages || !IsLoaded || !IsVisible || workspace is not { } connected ||
            !ReferenceEquals(connected, shell?.RemoteWorkspace) || connected.Connection.IsCancellationRequested ||
            documents is not { IsDirty: false, HasUnresolvedWrites: false } project ||
            choices?.SelectedPipeline is not { } pipeline || choices.SelectedProfile is not { } profile) return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(connected.Connection);
        catalogRequest = request;
        var executionProfile = EffectiveExecutionProfile ?? profile.Name ?? "";
        var image = (Images.SelectedItem as ServerImage)?.Reference ?? "";
        UpdateButtons();
        try
        {
            var (configuration, hash) = await ServerDirectRun.ReadDirectConfigurationAsync(project.ConfigurationPath, request.Token);
            var catalog = await ServerDirectRun.ReadStageCatalogAsync(project, configuration, pipeline, executionProfile, image, request.Token, secrets);
            if (!ReferenceEquals(catalogRequest, request) || request.IsCancellationRequested) return;
            var (_, currentHash) = await ServerDirectRun.ReadDirectConfigurationAsync(project.ConfigurationPath, request.Token);
            if (!ReferenceEquals(catalogRequest, request) || request.IsCancellationRequested) return;
            if (currentHash != hash)
            {
                RefreshStageCatalog();
                return;
            }
            var inputs = new SelectionInputs(project, connected, pipeline, executionProfile, image, hash);
            var selection = new StageSelectionState(catalog);
            if (rememberedSelection is { } previous && (previous.Inputs with { Image = image }) == inputs &&
                previous.Fingerprint == catalog.Fingerprint)
                selection.RestoreExact(previous.StageIds);
            catalogInputs = inputs;
            stageSelection = selection;
            rememberedSelection = (inputs, catalog.Fingerprint, selection.SelectedSourceIds);
            stageSelection.Changed += StageSelectionChanged;
            SelectionGraph.Plan = catalog.Stages;
            SelectionGraph.Selection = stageSelection;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (Expected(error))
        {
            if (ReferenceEquals(catalogRequest, request)) catalogError = error.Message;
        }
        finally
        {
            if (ReferenceEquals(catalogRequest, request))
            {
                catalogRequest = null;
                UpdateButtons();
            }
        }
    }

    private void UpdateStageControls()
    {
        SelectionGraph.Visibility = EditingStages && stageSelection is not null ? Visibility.Visible : Visibility.Collapsed;
        SelectionGraph.SelectionEditable = EditingStages && !working;
        if (RunHost.Content is RunView runView) runView.SetRunGraphVisible(!EditingStages);
        SelectionError.Text = EditingStages
            ? catalogError ?? stageSelection?.ValidationError ??
                (documents?.IsDirty == true ? "Сохраните изменения проекта, чтобы выбрать этапы."
                    : catalogRequest is not null ? "Загрузка этапов…" : "")
            : "";
    }

    private void SelectionInputsChanged(object? sender, EventArgs e)
    {
        ClearLaunchFailure();
        if (PartialRunEnabled) RefreshStageCatalog();
    }
}
