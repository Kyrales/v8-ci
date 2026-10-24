namespace V8Ci.Gui.Runs;

public static class ResultSummary
{
    public static string TestResults(RunObservation run)
    {
        var results = run.Stages.Where(stage => stage.Id != "v8.test.va.barrier").Where(stage => stage.Id == "v8.syntax" || stage.Id.StartsWith("v8.test.", StringComparison.Ordinal) || stage.Counters is not null)
            .Select(stage =>
            {
                var planned = run.Plan.FirstOrDefault(item => item.Id == stage.Id);
                var name = planned?.Name ?? (stage.Id == "v8.syntax" ? "Синтаксическая проверка" : stage.Id);
                var status = new StageNode(stage.Id, null, name, stage.State, 0, null).StatusText;
                var counts = stage.Counters is null ? "результатов пока нет" : TestCounts(run with { Stages = [stage] });
                if (stage.Syntax is { } syntax) counts = $"диагностик: {syntax.Original} · исключено: {syntax.Excluded} · осталось: {syntax.Remaining}";
                var execution = stage.Executions.LastOrDefault();
                if (execution?.EmptySelection == true) counts = "Отбор пуст: 0 сценариев";
                var details = planned?.GroupDetails;
                return $"{name} · {status}: {counts}" + (string.IsNullOrEmpty(details) ? "" : " · " + details);
            }).ToArray();
        return results.Length == 0 ? "Нет данных" : string.Join("\n", results);
    }

    public static string TestCounts(RunObservation run)
    {
        var counters = run.Stages.Select(stage => stage.Counters).OfType<TestCounters>().ToArray();
        if (counters.Length == 0) return "Нет данных";
        return $"Всего: {counters.Sum(item => (decimal)item.Total)} · прошли: {counters.Sum(item => (decimal)item.Passed)} · упали: {counters.Sum(item => (decimal)item.Failed)} · пропущены: {counters.Sum(item => (decimal)item.Skipped)} · ошибки: {counters.Sum(item => (decimal)item.Errors)}";
    }
    public static string CleanupStatus(RunObservation run) => run.Cleanup switch
    {
        null => "Очистка: нет данных",
        { Retained: true } => "Ресурсы сохранены",
        { Remaining: > 0 } result => $"Очистка не завершена · осталось: {result.Remaining}",
        var result => $"Очистка завершена · удалено: {result.Removed}"
    };
}
