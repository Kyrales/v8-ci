using System.ComponentModel;
using System.IO;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Shell;

public sealed partial class ShellViewModel
{
    public OperationRegistry Operations { get; }
    private bool reconciling;
    private readonly Dictionary<Guid, OperationRecord> recovered = [];
    private readonly HashSet<Guid> managedCards = [];
    private bool OperationBlocksSave => Operations.Diagnostic is not null || Documents is not null && Operations.Active.Any(record =>
        record.Project.Id == Documents.Project.Id || record.LockedPaths.Intersect(Documents.Documents.Select(document => document.Path), StringComparer.OrdinalIgnoreCase).Any());
    public bool HasOwnedOperations => AllRunModels.Any(model => model.IsBusy || model.ActiveOperationId is not null) || dockerModels.Values.Any(model => model.IsBusy || model.ActiveOperationId is not null) || LocalImageTransfers.Values.Any(session=>session.Result is null);
    public bool HasUncancellableOperations => Operations.Active.Any(record => !LocalImageOperations.Contains(record.Id) && !AllRunModels.Any(model => model.ActiveOperationId == record.Id) && !dockerModels.Values.Any(model => model.ActiveOperationId == record.Id));
    private void RunStateChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is RunViewModel selected && ReferenceEquals(selected, Run) && args.PropertyName is nameof(RunViewModel.SelectedProfile) or nameof(RunViewModel.IsContinuation) or nameof(RunViewModel.IsStaged)) DockerSettings?.RefreshTarget();
        if (args.PropertyName is nameof(RunViewModel.Status) or nameof(RunViewModel.CurrentRun) or nameof(RunViewModel.ActiveOperationId))
        { UpdateOperationCards(); Changed(nameof(RunDisplay)); }
        if (sender is RunViewModel run && ReferenceEquals(run, Run) && args.PropertyName == nameof(RunViewModel.DockerContext) && DockerSettings is { InputsEditable: true } docker && docker.ProjectId == Documents?.Project.Id) docker.Context = run.DockerContext;
    }
    private void OperationsChanged()
    { UpdateOperationCards(); Changed(nameof(CanSave)); Changed(nameof(CanReviewSave)); Changed(nameof(CanRestore)); }
    private void UpdateOperationCards()
    {
        var records = Operations.Active;
        foreach (var removed in ActiveBuilds.Where(card => managedCards.Contains(card.OperationId) && !records.Any(record => record.Id == card.OperationId)).ToArray())
        { ActiveBuilds.Remove(removed); managedCards.Remove(removed.OperationId); }
        foreach (var record in records)
        {
            var model = AllRunModels.FirstOrDefault(model => model.ActiveOperationId == record.Id || model.RecoveredOperationId == record.Id);
            var stage = model?.Stages.FirstOrDefault(stage => stage.State == "running")?.Name ?? "—";
            var state = record.State switch { OperationState.Starting or OperationState.Prepared => "Подготовка", OperationState.Cancelling => "Отмена…", OperationState.Unknown => "Статус неизвестен", _ => "Выполняется" };
            var elapsed = DateTimeOffset.UtcNow - record.CreatedAt;
            var duration = $"{Math.Max(0, (long)elapsed.TotalHours):00}:{Math.Max(0, elapsed.Minutes):00}:{Math.Max(0, elapsed.Seconds):00}";
            var card = ActiveBuilds.FirstOrDefault(card => card.OperationId == record.Id);
            if (card is null) { card = new(record.Project, record.Id, record.Pipeline, state, stage, duration, record.Kind is OperationKind.DockerBuild or OperationKind.DockerPull or OperationKind.DockerPush or OperationKind.DockerUpdate ? "Docker" : "CI", record.RunId); ActiveBuilds.Add(card); managedCards.Add(record.Id); }
            else card.Update(state, stage, duration, record.RunId);
            if ((Run?.ActiveOperationId == record.Id || dockerModels.GetValueOrDefault(record.Project.Id)?.ActiveOperationId == record.Id) && SelectedProject?.Id == record.Project.Id && SelectedOperationId is null)
            { SelectedOperationId = record.Id; Changed(nameof(RunDisplay)); }
        }
        UpdateBuildSelection(); Changed(nameof(SelectedOperationId)); Changed(nameof(IsDockerOperationSelected)); Changed(nameof(IsRecoveredDockerSelected)); Changed(nameof(RecoveredDockerBlocksControls)); Changed(nameof(CanDetachRecoveredDocker)); Changed(nameof(RecoveredDockerMessage));
    }
    public async Task RefreshOperationsAsync(CancellationToken ct)
    {
        if (reconciling) return;
        reconciling = true;
        try
        {
            var owned = AllRunModels.Select(model => model.ActiveOperationId).Concat(dockerModels.Values.Select(model => model.ActiveOperationId)).OfType<Guid>().Concat(LocalImageOperations).ToHashSet();
            await new OperationRecovery(Operations).ReconcileAsync(ct, owned);
            foreach (var record in Operations.Records) recovered[record.Id] = record;
            foreach (var record in Operations.Records)
                foreach (var model in AllRunModels.Where(model => model.ActiveOperationId is null && model.RecoveredOperationId == record.Id)) await model.ObserveRecoveredAsync(record, ct);
            UpdateOperationCards(); Changed(nameof(CanSave)); Changed(nameof(CanRestore)); Changed(nameof(CanReviewSave));
        }
        catch (IOException error) { Error = error.Message; }
        finally { reconciling = false; }
    }
    public async Task CancelOwnedAndWaitAsync()
    {
        var transfers=LocalImageTransfers.Values.Where(session=>session.Result is null).ToArray();
        foreach(var session in transfers)session.Cancellation.Cancel();
        foreach(var session in transfers)if(session.Observation is {} task)await task;
        var models = AllRunModels.Where(model => model.IsBusy || model.ActiveOperationId is not null).ToArray();
        foreach (var model in models)
        {
            await model.CancelAsync();
            while (model.IsBusy) { await Task.Delay(25); await model.CancelAsync(); }
            await model.CancelAsync();
        }
        await Task.WhenAll(models.Select(model => model.WaitForIdleAsync()));
        var docker = dockerModels.Values.Where(model => model.IsBusy || model.ActiveOperationId is not null).ToArray();
        foreach (var model in docker) await model.CancelAsync();
        await Task.WhenAll(docker.Select(model => model.WaitForIdleAsync()));
    }
    public void DetachUnknown(Guid id)
    {
        Operations.Detach(id); recovered.Remove(id);
        foreach (var model in AllRunModels) model.ReleaseRecovered(id);
        OperationsChanged();
    }
    private async Task BindRecoveredAsync(CancellationToken ct)
    {
        if (Run is not { } run || Documents is not { } documents || run.ActiveOperationId is not null ||
            run.HasCurrentRun && run.RecoveredOperationId is null) return;
        var candidates = recovered.Values.Where(record => record.Project.Id == documents.Project.Id &&
            (record.ConfigurationPath is null || StringComparer.OrdinalIgnoreCase.Equals(record.ConfigurationPath, documents.ConfigurationPath)))
            .OrderByDescending(record => record.CreatedAt).ToArray();
        var active = Operations.Active.Select(record => record.Id).ToHashSet();
        var record = candidates.FirstOrDefault(item => IsRun(item) && active.Contains(item.Id))
            ?? candidates.FirstOrDefault(item => IsRun(item) && item.RunId is not null && Directory.Exists(item.RunRoot))
            ?? candidates.FirstOrDefault(item => active.Contains(item.Id) &&
                item.Kind is not (OperationKind.DockerBuild or OperationKind.DockerPull or OperationKind.DockerPush or OperationKind.DockerUpdate));
        if (record is not null) await run.ObserveRecoveredAsync(record, ct);

        static bool IsRun(OperationRecord item) => item.Kind is OperationKind.Run or OperationKind.Continue;
    }
    public void DisposeOperations()
    { historicalDisplay?.Dispose(); foreach (var model in dockerModels.Values) { model.PropertyChanged -= DockerStateChanged; model.Dispose(); } foreach (var model in AllRunModels) model.Dispose(); Operations.Changed -= OperationsChanged; Operations.Dispose(); }
}
