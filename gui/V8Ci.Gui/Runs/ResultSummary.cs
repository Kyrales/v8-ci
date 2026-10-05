namespace V8Ci.Gui.Runs;

public static class ResultSummary
{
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
