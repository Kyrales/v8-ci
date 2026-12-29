using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

public sealed partial class RunViewModel
{
    private bool partialPipeline;
    private string? catalogInputs;
    private StageSelectionSnapshot? repeatSelection;
    public StageSelectionState? StageSelection { get; private set; }
    public bool IsPartialPipeline
    {
        get => partialPipeline;
        set { if (!InputsEditable) return; SetPartialMode(value); }
    }
    private void SetPartialMode(bool value)
    {
        if (partialPipeline == value) return;
        partialPipeline = value; Invalidate(); Changed(nameof(IsPartialPipeline)); Changed(nameof(GraphSelection)); Changed(nameof(GraphSelectedIds));
    }
    public StageSelectionState? GraphSelection => IsPartialPipeline ? StageSelection : null;
    private IReadOnlyList<string>? OnlyStageIds => IsPartialPipeline ? StageSelection?.SelectedSourceIds ?? [] : null;
    private IReadOnlyList<string>? SelectedStageKinds => StageSelection is { } stageSelection
        ? stageSelection.Catalog.Stages.Where(stage => !IsPartialPipeline || stageSelection.SelectedIds.Contains(stage.Id))
            .Select(stage => stage.Kind ?? stage.SourceId).ToArray()
        : OnlyStageIds;
    private StageSelectionSnapshot? SelectionSnapshot => StageSelection is { } selection
        ? new(IsPartialPipeline ? "subset" : "full", IsPartialPipeline ? selection.SelectedSourceIds : selection.Catalog.Stages.Where(stage => !stage.IsVaBarrier).Select(stage => stage.SourceId), selection.Catalog.Fingerprint) : null;
    private string CatalogInputIdentity => documents.Get(documents.ConfigurationPath).DraftHash + "|" + profile?.Name + "|" + pipeline;
    public void ApplySelectionCatalog(StageSelectionCatalog catalog)
    {
        var selection = new StageSelectionState(catalog);
        if (StageSelection is { } previous)
        {
            if (previous.Catalog.Fingerprint == catalog.Fingerprint)
                selection.RestoreExact(previous.SelectedSourceIds);
            previous.Changed -= SelectionChanged;
        }
        StageSelection = selection;
        selection.Changed += SelectionChanged;
        catalogInputs = CatalogInputIdentity;
        if (repeatSelection is { } repeat)
        {
            repeatSelection = null;
            if (repeat.CatalogFingerprint == catalog.Fingerprint)
            { selection.RestoreExact(repeat.Ids); SetPartialMode(repeat.Mode == "subset"); }
            else { SetPartialMode(false); Error = "Схема конвейера изменилась. Выберите этапы заново и выполните проверку."; }
        }
        Plan.Clear(); foreach (var stage in catalog.Stages) Plan.Add(stage);
        Changed(nameof(StageSelection)); Changed(nameof(GraphSelection)); Changed(nameof(GraphSelectedIds)); Changed(nameof(GraphPlan));
    }
    private void SelectionChanged(object? sender, EventArgs args)
    { if (!IsActive) ClearDisplayedRun(); Invalidate(); Changed(nameof(GraphSelection)); Changed(nameof(GraphPlan)); Changed(nameof(GraphSelectedIds)); }
    private void InvalidateCatalog()
    {
        if (StageSelection is { } selection) selection.Changed -= SelectionChanged;
        StageSelection = null; catalogInputs = null; if (!active) Plan.Clear(); Invalidate();
        Changed(nameof(StageSelection)); Changed(nameof(GraphSelection)); Changed(nameof(GraphSelectedIds)); Changed(nameof(GraphPlan));
    }
    private bool SelectionIsCurrent() => SelectionSnapshot is { } current
        ? readiness?.PreparedSnapshot.StageSelection?.Matches(current) == true
        : readiness?.PreparedSnapshot.StageSelection is null;
}
