using System.ComponentModel;

namespace V8Ci.Gui.Runs;

public sealed class StageNode(string id, string? parent, string name, string state, int attempt, long? durationMs, string dependencies = "") : INotifyPropertyChanged
{
    public string Id { get; private set; } = id;
    public string? Parent { get; private set; } = parent;
    public string Name { get; private set; } = name;
    public string State { get; private set; } = state;
    public int Attempt { get; private set; } = attempt;
    public long? DurationMs { get; private set; } = durationMs;
    public string Dependencies { get; private set; } = dependencies;
    internal string SourceId { get; init; } = id;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void UpdateFrom(StageNode current)
    {
        if (SourceId != current.SourceId) throw new ArgumentException("Этап изменился.");
        if (Id == current.Id && Parent == current.Parent && Name == current.Name && State == current.State &&
            Attempt == current.Attempt && DurationMs == current.DurationMs && Dependencies == current.Dependencies) return;
        Id = current.Id; Parent = current.Parent; Name = current.Name; State = current.State;
        Attempt = current.Attempt; DurationMs = current.DurationMs; Dependencies = current.Dependencies;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }
    public string GroupHeading => Parent == "tests" ? "Параллельная тестовая группа" : "";
    public string StatusText => State switch {
        "running" => "В работе", "ready" => "Готов", "succeeded" => "Успешно", "test-failed" => "Тесты не пройдены",
        "infra-failed" => "Ошибка инфраструктуры", "cancelled" => "Отменён", "skipped" => "Пропущен", _ => "Ожидает" };
    public string Symbol => State switch { "running" => "▶", "succeeded" => "✓", "test-failed" or "infra-failed" => "!", "cancelled" => "■", _ => "○" };
    public string TimingText => DurationMs is { } duration ? $"{duration / 3600000:00}:{duration / 60000 % 60:00}:{duration / 1000 % 60:00}" : "—";
    public string DetailsText => Id + (Dependencies.Length == 0 ? "" : "\nЗависимости: " + Dependencies);
    public string AttemptText => Attempt <= 1 ? "" : $"Попытка {Attempt}";
}

public static class StageGraph
{
    public static IReadOnlyList<StageNode> Build(RunObservation observation, bool parallelCapability)
        => observation.Plan.Select(stage =>
        {
            var observed = observation.Stages.FirstOrDefault(state => state.Id == stage.Id);
            var attempt = observed?.Attempts.LastOrDefault();
            if (observed?.State == "running" && attempt?.Outcome != "running") attempt = null;
            return new StageNode(stage.Id, parallelCapability && stage.Id.StartsWith("v8.test.", StringComparison.Ordinal) ? "tests" : null, stage.Name,
                observed?.State is { } value ? value is "pending" ? "waiting" : value : "waiting",
                attempt?.Number ?? 0, attempt?.DurationMs, stage.Dependencies);
        }).ToArray();
}
