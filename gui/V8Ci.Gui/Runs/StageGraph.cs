using System.ComponentModel;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Runs;

public sealed class StageNode(string id, string? parent, string name, string state, int attempt, long? durationMs, string dependencies = "", DateTimeOffset? startedAt = null, DateTimeOffset? finishedAt = null) : INotifyPropertyChanged
{
    public GatewayInfo? Gateway { get; internal set; }
    public GatewayResult? GatewayDecision { get; internal set; }
    public string? SkipReason { get; internal set; }
    internal string GatewayDetails => GatewayDecision is { } result
        ? "Выход «" + (result.Branch == "yes" ? "Да" : "Нет") + "»\n" +
            string.Join("\n", result.Inputs.Select(input => input.Key + " · " +
                (input.Value == "succeeded" ? "Успешно" : new StageNode(input.Key, null, "", input.Value, 0, null).StatusText)))
        : SkipReason ?? "";
    public string GroupDetails { get; private set; } = "";
    internal void SetGroupDetails(string value) => GroupDetails = value;
    public string Id { get; private set; } = id;
    public string? Parent { get; private set; } = parent;
    public string Name { get; private set; } = name;
    public string State { get; private set; } = state;
    public int Attempt { get; private set; } = attempt;
    public long? DurationMs { get; private set; } = durationMs;
    public DateTimeOffset? StartedAt { get; private set; } = startedAt;
    public DateTimeOffset? FinishedAt { get; private set; } = finishedAt;
    public string Dependencies { get; private set; } = dependencies;
    internal string SourceId { get; init; } = id;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void UpdateFrom(StageNode current)
    {
        if (SourceId != current.SourceId) throw new ArgumentException("Этап изменился.");
        if (Id == current.Id && Parent == current.Parent && Name == current.Name && State == current.State &&
            Attempt == current.Attempt && DurationMs == current.DurationMs && Dependencies == current.Dependencies && GroupDetails == current.GroupDetails &&
            StartedAt == current.StartedAt && FinishedAt == current.FinishedAt && Gateway == current.Gateway &&
            GatewayDecision == current.GatewayDecision && SkipReason == current.SkipReason) return;
        Id = current.Id; Parent = current.Parent; Name = current.Name; State = current.State;
        Attempt = current.Attempt; DurationMs = current.DurationMs; Dependencies = current.Dependencies; GroupDetails = current.GroupDetails;
        Gateway = current.Gateway; GatewayDecision = current.GatewayDecision; SkipReason = current.SkipReason;
        StartedAt = current.StartedAt; FinishedAt = current.FinishedAt;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
    public string GroupHeading => Parent == "tests" ? "Параллельная тестовая группа" : "";
    public string StatusText => State switch {
        "running" => "В работе", "ready" => "Ожидает", "succeeded" => "Успешно", "test-failed" => "Не пройдены",
        "infra-failed" => "Ошибка инфраструктуры", "interrupted" => "Прерван", "cancelled" => "Отменён", "skipped" => "Пропущен", "not-selected" => "Не выбран", _ => "Ожидает" };
    public string Symbol => State switch { "running" => "▶", "succeeded" => "✓", "test-failed" or "infra-failed" or "interrupted" => "!", "cancelled" => "■", _ => "○" };
    public string TimingText => DurationMs is { } duration ? $"{duration / 3600000:00}:{duration / 60000 % 60:00}:{duration / 1000 % 60:00}" : "—";
    public string DetailsText => Id + (GroupDetails.Length == 0 ? "" : "\n" + GroupDetails) + (Dependencies.Length == 0 ? "" : "\nЗависимости: " + Dependencies);
    public string AttemptText => Attempt <= 1 ? "" : $"Попытка {Attempt}";
}

public static class StageGraph
{
    public static long? ElapsedMilliseconds(IEnumerable<StageNode> stages, DateTimeOffset now)
    {
        var nodes = stages.ToArray();
        var timed = nodes.Where(s => s.StartedAt is not null).ToArray();
        if (timed.Length == 0) return nodes.Select(s => s.DurationMs).DefaultIfEmpty(null).Max();
        var start = timed.Min(s => s.StartedAt!.Value);
        var end = nodes.Any(s => s.FinishedAt is null && s.State is "running" or "ready" or "waiting") ? now :
            timed.Max(s => s.FinishedAt ?? s.StartedAt!.Value.AddMilliseconds(s.DurationMs ?? 0));
        return Math.Max(0, (long)(end - start).TotalMilliseconds);
    }

    public static IReadOnlyList<StageNode> Build(RunObservation observation, bool parallelCapability)
        => observation.Plan.Select(stage =>
        {
            var observed = observation.Stages.FirstOrDefault(state => state.Id == stage.Id);
            var attempt = observed?.Attempts.LastOrDefault();
            var selected = observation.Selection is not { Mode: "subset" } selection || selection.Ids.Contains(stage.Id) ||
                stage.IsVaBarrier && stage.PredecessorIds.Any(selection.Ids.Contains);
            var observedState = selected ? observed?.State : "not-selected";
            var stageLogCompleted = observation.StageLogs.Any(log =>
                log.StepId == stage.Id && log.Lifecycle == "completed");
            if (!stageLogCompleted && observedState == "running" && attempt is not null) attempt = attempt with { DurationMs = null };
            if (stageLogCompleted && observedState == "running" && attempt is { Outcome: not "running" })
                observedState = attempt.Outcome switch
                {
                    "succeeded" => "succeeded",
                    "test-failed" => "test-failed",
                    "cancelled" => "cancelled",
                    "skipped" => "skipped",
                    _ => "infra-failed"
                };
            var grouped = !stage.IsVaBarrier && (stage.VaGroupIndex is not null && observation.VaGroupsParallel || parallelCapability && stage.Id.StartsWith("v8.test.", StringComparison.Ordinal));
            var clock = observation.StageLogs.FirstOrDefault(log => log.StepId == stage.Id);
            var finishedAt = clock?.FinishedAt ?? (observation.ExecutionStopped ? observation.ExecutionEnd : (DateTimeOffset?)null);
            if (observation.ExecutionStopped && observedState == "running") observedState = "interrupted";
            var duration = attempt?.DurationMs ?? (finishedAt is { } end && clock?.StartedAt is { } start
                ? Math.Max(0, (long)(end - start).TotalMilliseconds) : (long?)null);
            var node = new StageNode(stage.Id, grouped ? "tests" : null, stage.Name,
                observedState is { } value ? value is "pending" ? "waiting" : value : "waiting",
                attempt?.Number ?? 0, duration, stage.Dependencies, clock?.StartedAt, finishedAt)
            { Gateway = stage.Gateway, GatewayDecision = observed?.GatewayDecision, SkipReason = observed?.SkipReason };
            var execution = observed?.Executions.LastOrDefault();
            node.SetGroupDetails(stage.GroupDetails + (execution?.Container is { } container ? " · Контейнер: " + container : ""));
            return node;
        }).ToArray();
}
