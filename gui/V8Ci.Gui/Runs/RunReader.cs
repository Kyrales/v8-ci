using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Runs;

public sealed record StageAttempt(int Number, string Outcome, long? DurationMs);
public sealed record TestCounters(long Total, long Passed, long Failed, long Skipped, long Errors);
public sealed record ObservedStageLog(string StepId, string RelativePath, string Lifecycle)
{
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
}
public sealed record ObservedArtifact(string Name, string RelativePath, long Size, string Sha256);
public sealed record VaGroupExecution(int Attempt, string Database, string? Container, bool EmptySelection);
public sealed record SyntaxDiagnostics(long Original, long Excluded, long Remaining)
{
    public string? Remarks { get; init; }
}
public sealed record ObservedStage(string Id, string State, IReadOnlyList<StageAttempt> Attempts, TestCounters? Counters)
{
    public GatewayResult? GatewayDecision { get; init; }
    public string? SkipReason { get; init; }
    internal static string? ReadSkipReason(JsonElement value) =>
        value.TryGetProperty("reason", out var reason) && reason.ValueKind != JsonValueKind.Null &&
        reason.TryGetProperty("message", out var message)
            ? message.GetString() : null;
    public IReadOnlyList<VaGroupExecution> Executions { get; init; } = [];
    public SyntaxDiagnostics? Syntax { get; init; }
}
public sealed record ObservedIssue(string? Step, string Code, string Message, bool Warning);
public sealed record ObservedCleanup(int Removed, int Remaining, bool Retained);
public sealed record RunObservation(string RunId, string Root, string State, bool IsStale,
    IReadOnlyList<ObservedStage> Stages, IReadOnlyList<PlannedStage> Plan)
{
    public string ExecutionMode { get; init; } = "legacy";
    public ulong MaxParallel { get; init; } = 1;
    public bool VaGroupsParallel { get; init; }
    public int? InvocationExit { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<ObservedStageLog> StageLogs { get; init; } = [];
    public IReadOnlyList<ObservedArtifact> Artifacts { get; init; } = [];
    public string? TerminalExit { get; init; }
    public ulong Generation { get; init; }
    public IReadOnlyList<ObservedIssue> Issues { get; init; } = [];
    public ObservedCleanup? Cleanup { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public long? DurationMs { get; init; }
    public string? Profile { get; init; }
    public string? ExecutionImage { get; init; }
    public bool ExecutionStopped => InvocationExit is not null || TerminalExit is not null || State == "terminal";
    public DateTimeOffset ExecutionEnd => StartedAt is { } start && DurationMs is > 0
        ? start.AddMilliseconds(DurationMs.Value) : UpdatedAt;
    public StageSelectionSnapshot? Selection { get; init; }
    public RunObservation WithInvocationExit(int exit) => this with { InvocationExit = exit };
}

public sealed class RunReader
{
    private readonly Dictionary<string, RunObservation> lastGood = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<RunObservation> ReadAsync(string runRoot, CancellationToken ct)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runRoot));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            try
            {
                if (!ProjectCatalog.FinalPath(root).Equals(root, StringComparison.OrdinalIgnoreCase)) throw new IOException("Корень запуска изменился.");
                var runText = await ReadBoundedAsync(root, "run.json", ct).ConfigureAwait(false);
                if (runText != await ReadBoundedAsync(root, "run.json", ct).ConfigureAwait(false)) throw new IOException("Состояние изменилось во время чтения.");
                using var parsed = JsonDocument.Parse(runText);
                StrictJson.RequireUniqueKeys(parsed.RootElement);
                var run = parsed.RootElement;
                var generation = run.GetProperty("version").GetUInt64();
                if (lastGood.TryGetValue(root, out var known) && generation < known.Generation) throw new JsonException();
                var phase = run.GetProperty("lifecycle").GetProperty("phase").GetString();
                if (phase is not ("running" or "cleanup-pending" or "terminalizing" or "terminal")) throw new JsonException();
                var states = run.GetProperty("states");
                if (states.ValueKind != JsonValueKind.Object) throw new JsonException();
                var stages = new List<ObservedStage>();
                foreach (var entry in states.EnumerateObject())
                {
                    if (stages.Count >= 4096 || entry.Name.Length > 256 || stages.Any(stage => stage.Id == entry.Name)) throw new JsonException();
                    var state = entry.Value.GetProperty("state").GetString();
                    if (state is not ("pending" or "ready" or "running" or "succeeded" or "test-failed" or "infra-failed" or "cancelled" or "skipped")) throw new JsonException();
                    var attempts = new List<StageAttempt>();
                    if (run.TryGetProperty("attempt_history", out var history) && history.TryGetProperty(entry.Name, out var records))
                    {
                        if (records.ValueKind != JsonValueKind.Array || records.GetArrayLength() > 4096) throw new JsonException();
                        foreach (var record in records.EnumerateArray())
                        {
                            var number = record.GetProperty("attempt").GetInt32();
                            var duration = record.GetProperty("duration_ms").GetInt64();
                            var outcome = record.GetProperty("outcome").GetString();
                            if (number <= 0 || duration < 0 || string.IsNullOrWhiteSpace(outcome) || outcome.Length > 64 ||
                                attempts.Count != 0 && number <= attempts[^1].Number) throw new JsonException();
                            attempts.Add(new(number, outcome, duration));
                        }
                    }
                    TestCounters? counters = null;
                    if (run.TryGetProperty("test_statistics", out var statistics) && statistics.TryGetProperty(entry.Name, out var values))
                    {
                        long Count(string name) { var count = values.GetProperty(name).GetInt64(); if (count is < 0 or > uint.MaxValue) throw new JsonException(); return count; }
                        counters = new(Count("total"), Count("passed"), Count("failed"), Count("skipped"), Count("errors"));
                        if (counters.Passed + counters.Failed + counters.Skipped + counters.Errors > counters.Total) throw new JsonException();
                    }
                    var executions = new List<VaGroupExecution>();
                    if (run.TryGetProperty("va_group_executions", out var groupExecutions) && groupExecutions.TryGetProperty(entry.Name, out var executionValues))
                    {
                        if (executionValues.ValueKind != JsonValueKind.Array || executionValues.GetArrayLength() > 4096) throw new JsonException();
                        foreach (var execution in executionValues.EnumerateArray())
                        {
                            var number = execution.GetProperty("attempt").GetInt32();
                            var database = execution.GetProperty("database").GetString();
                            var container = execution.GetProperty("container").ValueKind == JsonValueKind.Null ? null : execution.GetProperty("container").GetString();
                            var empty = execution.GetProperty("empty_selection").GetBoolean();
                            if (number <= 0 || executions.Count > 0 && number <= executions[^1].Attempt || string.IsNullOrWhiteSpace(database) || database.Length > 4096 || database.Any(char.IsControl) || container?.Length > 256 || container?.Any(char.IsControl) == true || container is not null && string.IsNullOrWhiteSpace(container)) throw new JsonException();
                            executions.Add(new(number, database, container, empty));
                        }
                    }
                    if (executions.Count > 0 && executions[^1].EmptySelection && counters is not null && counters.Total > 0) throw new JsonException();
                    stages.Add(new(entry.Name, state, attempts.AsReadOnly(), counters) {Executions = executions.AsReadOnly(), GatewayDecision = GatewayResult.Read(run, entry.Name, state), SkipReason = ObservedStage.ReadSkipReason(entry.Value)});
                }
                var preflightFailure = phase == "terminal" && stages.Count == 0 &&
                    run.TryGetProperty("plan_written", out var written) && written.ValueKind == JsonValueKind.False &&
                    run.TryGetProperty("terminal_exit", out var earlyExit) && earlyExit.GetString() is "infra" or "config" or "cancelled";
                var preparing = phase == "running" && stages.Count == 0 &&
                    run.TryGetProperty("plan_written", out var planWritten) && planWritten.ValueKind == JsonValueKind.False &&
                    (!run.TryGetProperty("terminal_exit", out var terminalExit) || terminalExit.ValueKind == JsonValueKind.Null) &&
                    (!lastGood.TryGetValue(root, out var prior) || prior.Plan.Count == 0);
                var planText = preflightFailure || preparing ? "{\"nodes\":[]}" : await ReadBoundedAsync(root, "plan.json", ct).ConfigureAwait(false);
                if (runText != await ReadBoundedAsync(root, "run.json", ct).ConfigureAwait(false)) throw new IOException("Состояние изменилось во время чтения.");
                var plan = CliPlan.Parse(planText);
                var executablePlan = plan;
                using var parsedPlan = JsonDocument.Parse(planText);
                StageSelectionSnapshot? selection = null;
                if (!preflightFailure && !preparing && run.TryGetProperty("selection", out var selectionJson) && selectionJson.ValueKind != JsonValueKind.Null)
                {
                    var catalog = StageSelectionCatalog.Parse(planText);
                    var ids = selectionJson.GetProperty("ids").EnumerateArray().Select(id => id.GetString() ?? throw new JsonException()).ToArray();
                    selection = new(selectionJson.GetProperty("mode").GetString()!, ids, selectionJson.GetProperty("catalog_fingerprint").GetString()!);
                    if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length || ids.Length == 0 || selection.CatalogFingerprint != catalog.Fingerprint ||
                        !ids.Order(StringComparer.Ordinal).SequenceEqual(plan.Where(node => !node.IsVaBarrier).Select(node => node.Id).Order(StringComparer.Ordinal))) throw new JsonException();
                    var userStages = catalog.Stages.Where(node => !node.IsVaBarrier).ToDictionary(node => node.Id, StringComparer.Ordinal);
                    if (ids.Any(id => !userStages.ContainsKey(id) || userStages[id].RequiredIds.Any(required => !ids.Contains(required))) ||
                        selection.Mode == "full" && ids.Length != userStages.Count) throw new JsonException();
                    plan = catalog.Stages;
                }
                var executionMode = "legacy";
                ulong maxParallel = 1;
                if (parsedPlan.RootElement.TryGetProperty("execution", out var planExecution))
                {
                    executionMode = planExecution.GetProperty("mode").GetString() ?? "";
                    maxParallel = planExecution.GetProperty("max_parallel").GetUInt64();
                    if (executionMode is not ("legacy" or "graph") || maxParallel == 0) throw new JsonException();
                }
                if (stages.Any(stage => !executablePlan.Any(node => node.Id == stage.Id))) throw new JsonException();
                foreach (var stage in stages)
                {
                    var gate = executablePlan.First(item => item.Id == stage.Id).Gateway;
                    if (stage.GatewayDecision is { } result) result.Validate(gate ?? throw new JsonException());
                    else if (gate is not null && stage.State == "succeeded") throw new JsonException();
                }
                var logs = new List<ObservedStageLog>();
                if (run.TryGetProperty("stage_logs", out var logMetadata))
                    foreach (var entry in logMetadata.EnumerateObject())
                    {
                        var id = entry.Value.GetProperty("step_id").GetString();
                        var position = entry.Value.GetProperty("plan_position").GetInt32();
                        var path = entry.Value.GetProperty("relative_path").GetString();
                        var lifecycle = entry.Value.GetProperty("lifecycle").GetString();
                        if (logs.Count >= 4096 || id != entry.Name || !executablePlan.Any(stage => stage.Id == id && stage.Order == position + 1) ||
                            !SafeRelative(path) || lifecycle is not ("opening" or "active" or "completed") || logs.Any(log => log.StepId == id || log.RelativePath.Equals(path, StringComparison.OrdinalIgnoreCase))) throw new JsonException();
                        DateTimeOffset? Clock(string key) => entry.Value.TryGetProperty(key, out var stamp)
                            ? DateTimeOffset.FromUnixTimeMilliseconds(stamp.GetInt64()) : null;
                        var startedAt = Clock("started_unix_ms");
                        var finishedAt = Clock("finished_unix_ms");
                        if (finishedAt < startedAt) throw new JsonException();
                        logs.Add(new(id!, path!, lifecycle) { StartedAt = startedAt, FinishedAt = finishedAt });
                    }
                var artifacts = new List<ObservedArtifact>();
                if (run.TryGetProperty("artifacts", out var artifactMetadata))
                    foreach (var entry in artifactMetadata.EnumerateObject())
                    {
                        var path = entry.Value.GetProperty("relative_path").GetString();
                        var size = entry.Value.GetProperty("size").GetInt64();
                        var hash = entry.Value.TryGetProperty("sha256", out var sha) ? sha.GetString() : "";
                        if (artifacts.Count >= 4096 || entry.Name.Length > 256 || !SafeRelative(path) || size < 0 || hash is null ||
                            hash.Length != 0 && (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)) || artifacts.Any(artifact => artifact.Name == entry.Name)) throw new JsonException();
                        artifacts.Add(new(entry.Name, path!, size, hash));
                    }
                var syntaxIndex = stages.FindIndex(stage => stage.Id == "v8.syntax" || plan.Any(item => item.Id == stage.Id && item.Kind == "v8.syntax"));
                if (syntaxIndex >= 0 && stages[syntaxIndex].Attempts.LastOrDefault() is { } syntaxAttempt)
                {
                    var relative = $"results/diagnostics/syntax/attempt-{syntaxAttempt.Number}/summary.json";
                    var artifact = artifacts.SingleOrDefault(item => item.RelativePath == relative);
                    if (artifact is not null)
                    {
                        var text = await ReadBoundedAsync(root, relative, ct).ConfigureAwait(false);
                        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                        if (artifact.Size != bytes.LongLength || !Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase)) throw new JsonException();
                        using var summary = JsonDocument.Parse(text);
                        StrictJson.RequireUniqueKeys(summary.RootElement);
                        if (summary.RootElement.GetProperty("completed").GetBoolean())
                        {
                            long Count(string name) { var value = summary.RootElement.GetProperty(name).GetInt64(); if (value is < 0 or > uint.MaxValue) throw new JsonException(); return value; }
                            var diagnostics = new SyntaxDiagnostics(Count("original"), Count("excluded"), Count("remaining"))
                                { Remarks = SyntaxRemarks(summary.RootElement) };
                            if (diagnostics.Excluded + diagnostics.Remaining != diagnostics.Original) throw new JsonException();
                            stages[syntaxIndex] = stages[syntaxIndex] with { Syntax = diagnostics };
                        }
                    }
                }
                var terminal = run.TryGetProperty("terminal_exit", out var exit) && exit.ValueKind != JsonValueKind.Null ? exit.GetString() : null;
                if (terminal is not (null or "success" or "test" or "config" or "infra" or "cancelled")) throw new JsonException();
                var issues = new List<ObservedIssue>();
                foreach (var key in new[] { "errors", "warnings" })
                    if (run.TryGetProperty(key, out var messages))
                    {
                        if (messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() > 4096) throw new JsonException();
                        foreach (var message in messages.EnumerateArray())
                        {
                            var step = message.TryGetProperty("step", out var owner) ? owner.GetString() : null;
                            var code = message.GetProperty("code").GetString(); var text = message.GetProperty("message").GetString();
                            if (step?.Length > 256 || code is null || code.Length > 256 || text is null || text.Length > 65536) throw new JsonException();
                            issues.Add(new(step, code, text, key == "warnings"));
                        }
                    }
                ObservedCleanup? cleanup = null;
                if (run.TryGetProperty("cleanup", out var cleaned) && cleaned.ValueKind != JsonValueKind.Null)
                {
                    var removed = cleaned.GetProperty("removed"); var remaining = cleaned.GetProperty("remaining");
                    if (removed.ValueKind != JsonValueKind.Array || remaining.ValueKind != JsonValueKind.Array || removed.GetArrayLength() > 4096 || remaining.GetArrayLength() > 4096) throw new JsonException();
                    cleanup = new(removed.GetArrayLength(), remaining.GetArrayLength(), cleaned.GetProperty("retained").GetBoolean());
                }
                DateTimeOffset? started = run.TryGetProperty("started_unix_ms", out var stamp) && stamp.TryGetInt64(out var milliseconds) && milliseconds > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;
                long? runDuration = run.TryGetProperty("duration_ms", out var elapsed) && elapsed.TryGetInt64(out var value) && value >= 0 ? value : null;
                var profile = run.TryGetProperty("profile", out var selectedProfile) && selectedProfile.ValueKind == JsonValueKind.String ? selectedProfile.GetString() : null;
                if (profile?.Length > 256 || profile?.Any(char.IsControl) == true) profile = null;
                string? executionImage = null;
                if (run.TryGetProperty("cleanup_access", out var access) && access.ValueKind == JsonValueKind.Object &&
                    access.TryGetProperty("canonical", out var canonical) && canonical.ValueKind == JsonValueKind.Object &&
                    canonical.TryGetProperty("executor", out var executor) && executor.ValueKind == JsonValueKind.Object &&
                    executor.TryGetProperty("type", out var executorType) && executorType.ValueKind == JsonValueKind.String && executorType.GetString() == "docker" &&
                    executor.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String)
                    executionImage = image.GetString();
                if (executionImage?.Length is 0 or > 1024 || executionImage?.Any(char.IsControl) == true) executionImage = null;
                var vaGroups = plan.Where(stage => stage.VaGroupIndex is not null).ToArray();
                var parallelGroups = vaGroups.Length > 1 && vaGroups.All(stage => !stage.PredecessorIds.Any(id => vaGroups.Any(other => other.Id == id)));
                DateTimeOffset updatedAt = File.GetLastWriteTimeUtc(Path.Combine(root, "run.json"));
                if (terminal is not null && runDuration is null or 0)
                {
                    // Old failed runs lack a duration; later reconciliation may rewrite run.json.
                    var logTimes = logs.Select(log => new ResultLinks().ResolveArtifact(root, log.RelativePath))
                        .Where(path => path is not null && File.Exists(path)).Select(path => File.GetLastWriteTimeUtc(path!)).ToArray();
                    if (logTimes.Length > 0) updatedAt = logTimes.Max();
                }
                var observation = new RunObservation(Path.GetFileName(root), root, phase, false, stages.AsReadOnly(), plan)
                    { VaGroupsParallel = executionMode == "graph" || parallelGroups, StageLogs = logs.AsReadOnly(), Artifacts = artifacts.AsReadOnly(), TerminalExit = terminal, Generation = generation, Issues = issues.AsReadOnly(), Cleanup = cleanup,
                        StartedAt = started, DurationMs = runDuration, Profile = profile, ExecutionImage = executionImage, ExecutionMode = executionMode, MaxParallel = maxParallel, Selection = selection,
                        UpdatedAt = updatedAt };
                if (lastGood.Count >= 64 && !lastGood.ContainsKey(root)) lastGood.Remove(lastGood.Keys.First());
                lastGood[root] = observation;
                return observation;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException or System.Text.DecoderFallbackException)
            {
                return lastGood.TryGetValue(root, out var previous) ? previous with { IsStale = true } :
                    new(Path.GetFileName(root), root, "unknown", true, [], []);
            }
        }
        finally { gate.Release(); }
    }

    internal static bool SafeRelative(string? path)
        => !string.IsNullOrWhiteSpace(path) && path.Length <= 4096 && !Path.IsPathRooted(path) && !path.Contains(':') && !path.Any(char.IsControl) &&
            path.Split(['/', '\\']).All(part => part.Length != 0 && part is not ("." or "..") && !part.EndsWith('.') && !part.EndsWith(' '));

    internal static string? SyntaxRemarks(JsonElement summary)
    {
        if (summary.TryGetProperty("issues", out var groupedIssues) && groupedIssues.ValueKind == JsonValueKind.Array &&
            groupedIssues.EnumerateArray().Any(issue => SyntaxIssueText(issue, "display_group") is { Length: > 0 }))
        {
            var groups = groupedIssues.EnumerateArray()
                .Select(issue => (Header: SyntaxIssueText(issue, "display_group"),
                    Severity: SyntaxIssueText(issue, "severity"), Text: SyntaxIssueText(issue, "full_text"),
                    Context: SyntaxIssueText(issue, "context")))
                .Where(issue => issue.Text is { Length: > 0 })
                .GroupBy(issue => (issue.Header, issue.Severity, Text: issue.Header is null ? issue.Text : null));
            var displayed = groups.Select(group =>
            {
                if (group.Key.Header is not { } header) return NormalizeSyntaxText(group.Key.Text!);
                var first = group.First();
                if (group.Count() == 1) return NormalizeSyntaxText(first.Text!);
                var contexts = group.GroupBy(issue => issue.Context, StringComparer.Ordinal).ToArray();
                var labels = contexts.Where(context => !string.IsNullOrEmpty(context.Key))
                    .Select(context => $"{context.Key} ×{context.Count()}");
                var suffix = string.Join(", ", labels);
                var title = suffix.Length == 0 ? $"{header} · Повторы ×{group.Count()}"
                    : contexts.Any(context => string.IsNullOrEmpty(context.Key))
                        ? $"{header} · {suffix} (всего ×{group.Count()})"
                        : $"{header} · {suffix}";
                var fragments = group.Select(issue =>
                {
                    var text = issue.Text!;
                    var newline = text.IndexOf('\n');
                    return newline < 0 ? "" : NormalizeSyntaxText(text[(newline + 1)..]);
                }).Where(fragment => fragment.Length > 0).Distinct(StringComparer.Ordinal);
                return string.Join("\n  ", fragments.Prepend(title));
            });
            return string.Join("\n", displayed) + "\n";
        }
        if (summary.TryGetProperty("remarks", out var remarks) && remarks.ValueKind == JsonValueKind.String)
            return remarks.GetString();
        if (!summary.TryGetProperty("issues", out var issues) || issues.ValueKind != JsonValueKind.Array)
            return null;

        // Previously saved runs only carry the full text of each retained issue.
        var lines = issues.EnumerateArray()
            .Where(issue => issue.ValueKind == JsonValueKind.Object &&
                issue.TryGetProperty("full_text", out var text) && text.ValueKind == JsonValueKind.String)
            .Select(issue => NormalizeSyntaxText(issue.GetProperty("full_text").GetString()!))
            .Where(line => line.Length != 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return lines.Length == 0 ? null : string.Join("\n", lines) + "\n";
    }

    private static string? SyntaxIssueText(JsonElement issue, string property)
        => issue.ValueKind == JsonValueKind.Object && issue.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string NormalizeSyntaxText(string text)
        => string.Join(" ", text.TrimStart('\uFEFF').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static async Task<string> ReadBoundedAsync(string root, string name, CancellationToken ct)
    {
        var path = Path.GetFullPath(Path.Combine(root, name));
        if (!ProjectCatalog.FinalPath(path).Equals(path, StringComparison.OrdinalIgnoreCase)) throw new IOException("Путь журнала изменился.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        const int limit = 4 * 1024 * 1024;
        if (stream.Length > limit) throw new IOException("Журнал слишком большой.");
        using var buffer = new MemoryStream();
        var bytes = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(bytes, ct).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > limit) throw new IOException("Журнал слишком большой.");
            buffer.Write(bytes, 0, count);
        }
        return new System.Text.UTF8Encoding(false, true).GetString(buffer.ToArray());
    }
}
