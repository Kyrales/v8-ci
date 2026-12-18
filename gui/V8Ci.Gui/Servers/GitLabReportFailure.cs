using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Servers;

internal static class GitLabReportFailure
{
    internal const string Stage = "report.publish";
    private const string Job = "report_publish";
    private const string PublicationResult = "results/publications/report.publish/result.json";

    internal static IReadOnlyList<CiJob> CurrentJobs(IEnumerable<CiJob> jobs) =>
        JobAttempts(jobs).Select(attempts => attempts.Last()).ToArray();

    internal static CiJob? FirstFailedReportJob(IEnumerable<CiJob> jobs)
    {
        // A retry can finish after its downstream jobs. Keep the original place in the
        // failure sequence, but use the latest attempt's status and trace.
        var first = JobAttempts(jobs)
            .Where(attempts => attempts.Last().Status == "failed")
            .Select(attempts => new
            {
                Current = attempts.Last(),
                First = attempts.Where(job => job.Status == "failed")
                    .MinBy(job => (FailureTime(job), JobNumber(job)))!
            })
            .MinBy(entry => (FailureTime(entry.First), JobNumber(entry.First)))?.Current;
        return first?.Name == Job ? first : null;
    }

    private static IEnumerable<IOrderedEnumerable<CiJob>> JobAttempts(IEnumerable<CiJob> jobs) =>
        jobs.GroupBy(job => job.Name, StringComparer.Ordinal).Select(group => group.OrderBy(JobNumber));

    private static long JobNumber(CiJob job) => long.TryParse(job.LocalId, out var number) ? number : 0;
    private static DateTimeOffset FailureTime(CiJob job) =>
        job.FinishedAt ?? job.StartedAt ?? job.CreatedAt ?? DateTimeOffset.MaxValue;

    internal static bool MatchesLatestRun(RemoteRun run, IReadOnlyList<RemoteRun> runs) =>
        runs.Count == 1 || run.StartedAt is { } started &&
        runs.All(other => other.Id == run.Id || other.StartedAt is { } otherStarted && otherStarted < started);

    internal static bool CanSupplement(RemoteRun run)
    {
        if (!run.Plan.Any(stage => stage.Id == Stage) ||
            run.Stages.FirstOrDefault(stage => stage.Id == Stage)?.State is not ("pending" or "ready") ||
            run.StateJson.Length == 0)
            return false;

        using var document = JsonDocument.Parse(run.StateJson);
        var state = document.RootElement;
        if (state.TryGetProperty("stage_logs", out var logs) && logs.ValueKind == JsonValueKind.Object &&
            logs.TryGetProperty(Stage, out var log) && log.ValueKind == JsonValueKind.Object &&
            (log.TryGetProperty("started_unix_ms", out _) || log.TryGetProperty("finished_unix_ms", out _)))
            return false;
        if (state.TryGetProperty("attempt_history", out var attempts) && attempts.ValueKind == JsonValueKind.Object &&
            attempts.TryGetProperty(Stage, out var reportAttempts) &&
            (reportAttempts.ValueKind != JsonValueKind.Array || reportAttempts.GetArrayLength() > 0))
            return false;
        if (state.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array &&
            errors.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object &&
                (!item.TryGetProperty("step", out var step) || step.ValueKind == JsonValueKind.Null ||
                    step.ValueKind == JsonValueKind.String && step.GetString() == Stage)))
            return false;
        return !state.TryGetProperty("artifacts", out var artifacts) || artifacts.ValueKind != JsonValueKind.Object ||
            !artifacts.EnumerateObject().Any(item => item.Value.ValueKind == JsonValueKind.Object &&
                item.Value.TryGetProperty("relative_path", out var path) &&
                path.ValueKind == JsonValueKind.String && path.GetString() == PublicationResult);
    }

    internal static string Describe(string? trace, string token)
    {
        if (string.IsNullOrWhiteSpace(trace))
            return "Задание GitLab report_publish завершилось ошибкой. Журнал задания недоступен.";

        const string prefix = "Публикация Allure не началась. ";
        using var lines = new StringReader(trace);
        while (lines.ReadLine() is { } rawLine)
        {
            if (rawLine.Length > 16384) continue;
            var line = Regex.Replace(rawLine, @"\x1B\[[0-?]*[ -/]*[@-~]", "");
            if (!(line.StartsWith("v8-ci: requested shared lock root ", StringComparison.Ordinal) ||
                line.StartsWith("v8-ci: configured shared lock root ", StringComparison.Ordinal)) ||
                !line.Contains(" cannot be resolved: ", StringComparison.Ordinal))
                continue;

            var permissions = Regex.Match(line, @"incompatible permissions for inspect shared lock root at .*: shared lock directory must not grant permissions to others \(got ([0-7]{4})\)$");
            if (permissions.Success)
            {
                var mode = permissions.Groups[1].Value;
                var modeLabel = token.Length > 0 && mode.Contains(token, StringComparison.Ordinal) ? "" : $" (режим {mode})";
                return prefix + $"Каталог блокировок доступен другим пользователям{modeLabel}.";
            }
            if (line.Contains("incompatible permissions for inspect shared lock root", StringComparison.Ordinal))
                return prefix + "Права или владелец каталога блокировок не соответствуют требованиям.";
            return prefix + "CLI не смог открыть каталог блокировок.";
        }

        return "Задание GitLab report_publish завершилось ошибкой. Подробности доступны в журнале задания.";
    }

    internal static RunObservation Supplement(RunObservation observation, string message) => observation with
    {
        Stages = observation.Stages.Select(stage => stage.Id == Stage ? stage with { State = "infra-failed" } : stage).ToArray(),
        Issues = [.. observation.Issues, new(Stage, "gitlab.report_publish", message, false)]
    };
}
