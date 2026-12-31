using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Views;

public sealed record RunTestRow(string Id, string Name, string Details, string Status, string State,
    long? Total, long? Passed, long? Failed, long? Skipped, long? Errors, bool IsSyntax)
{
    internal bool IsVanessa { get; init; }
    internal bool HasSyntaxRemarks { get; init; }
    internal int? VanessaGroupNumber { get; init; }
    internal bool IsVanessaTotal { get; init; }
    internal bool IsLastVanessaGroup { get; init; }
}

public sealed record ResultArtifact(string Name, string RelativePath, int FileCount, bool Available, string Status);
public sealed record ResultArtifactSection(string Name, string Kind, string Details, IReadOnlyList<ResultArtifact> Folders);

public sealed partial class RunViewModel
{
    public bool IsHistoryMode { get; private set; }
    public Uri? AllureReport { get; private set; }
    public bool HasAllureReport => AllureReport is not null;
    public Uri? SonarReport { get; private set; }
    public bool HasSonarReport => SonarReport is not null;
    public string? SonarStatus { get; private set; }
    public bool ShowSonarControl => SonarStatus is not null;
    private void SetSonarResult(Uri? url, string? status)
    {
        SonarReport = url; SonarStatus = status;
        foreach (var name in new[] { nameof(SonarReport), nameof(HasSonarReport), nameof(SonarStatus), nameof(ShowSonarControl) }) Changed(name);
    }
    private string? allurePublicationStatus;
    public string AllureStatus => HasAllureReport ? "Allure: открыть отчёт ↗" : allurePublicationStatus ?? "Allure: нет данных";
    public IReadOnlyList<RunTestRow> ResultRows => CurrentRun is { } run
        ? BuildResultRows(run).Select(row => row with { Name = MaskResult(row.Name), Details = MaskResult(row.Details) }).ToArray()
        : [];

    private static bool IsVanessaStage(PlannedStage plan) => plan.VaGroupIndex is not null ||
        plan.Kind == "v8.test.va" || plan.Id == "v8.test.va" || plan.Id.StartsWith("v8.test.va.", StringComparison.Ordinal);

    internal static IReadOnlyList<RunTestRow> BuildResultRows(RunObservation run)
    {
        var rows = run.Plan
        .Where(plan => !plan.IsVaBarrier && (plan.Kind is "v8.syntax" or "v8.test.yaxunit" ||
            plan.Id is "v8.syntax" or "v8.test.yaxunit" || IsVanessaStage(plan)))
        .Where(plan => run.Selection is not { Mode: "subset" } selection || selection.Ids.Contains(plan.Id))
        .OrderBy(plan => plan.Kind == "v8.syntax" || plan.Id == "v8.syntax" ? 0 : 1)
        .ThenBy(plan => plan.Order)
        .Select(plan =>
        {
            var stage = run.Stages.FirstOrDefault(stage => stage.Id == plan.Id);
            var state = stage?.State ?? "waiting";
            var status = state == "test-failed" ? "Не пройдены" : new StageNode(plan.Id, null, plan.Name, state, 0, null).StatusText;
            var counts = state is "running" or "pending" or "ready" or "waiting" ? null : stage?.Counters;
            var syntax = stage?.Syntax;
            var isSyntax = plan.Kind == "v8.syntax" || plan.Id == "v8.syntax";
            var details = stage?.Executions.LastOrDefault()?.EmptySelection == true ? "Отбор пуст · " + plan.GroupDetails : plan.GroupDetails;
            return new RunTestRow(plan.Id, plan.Name, details, status, state,
                counts?.Total, counts?.Passed, isSyntax ? null : counts?.Failed, syntax?.Excluded ?? counts?.Skipped,
                isSyntax ? (counts is null ? syntax?.Remaining : counts.Failed + counts.Errors) : counts?.Errors, isSyntax)
                { IsVanessa = IsVanessaStage(plan), HasSyntaxRemarks = syntax?.Remaining > 0 };
        }).ToArray();

        var groups = rows.Where(row => row.IsVanessa).ToArray();
        if (groups.Length <= 1) return rows;

        var state = groups.All(row => row.State == "succeeded") ? "succeeded" :
            new[] { "infra-failed", "test-failed", "running", "interrupted", "cancelled", "waiting", "pending", "ready", "skipped" }
                .FirstOrDefault(candidate => groups.Any(row => row.State == candidate)) ?? "waiting";
        long? Sum(Func<RunTestRow, long?> count)
        {
            var values = groups.Select(count).ToArray();
            return values.Any(value => value is null) ? null : values.Sum();
        }
        var countLabel = groups.Length % 100 is >= 11 and <= 14 ? "групп" :
            (groups.Length % 10) switch { 1 => "группа", 2 or 3 or 4 => "группы", _ => "групп" };
        var total = new RunTestRow("", "Vanessa", $"{groups.Length} {countLabel}",
            new StageNode("", null, "Vanessa", state, 0, null).StatusText, state,
            Sum(row => row.Total), Sum(row => row.Passed), Sum(row => row.Failed), Sum(row => row.Skipped), Sum(row => row.Errors), false)
            { IsVanessaTotal = true };
        return [
            .. rows.TakeWhile(row => !row.IsVanessa),
            total,
            .. groups.Select((row, index) => row with
            {
                VanessaGroupNumber = run.Plan.First(plan => plan.Id == row.Id).VaGroupIndex + 1 ?? index + 1,
                IsLastVanessaGroup = index == groups.Length - 1
            }),
            .. rows.SkipWhile(row => !row.IsVanessa).Where(row => !row.IsVanessa)
        ];
    }

    internal string? GetStageFailure(string id) =>
        ResultIssues.LastOrDefault(issue => !issue.Warning && issue.Step == id)?.Message;

    public string ResultFailureDescription => CurrentRun is not { } run ? "" : string.Join("\n",
        run.Plan.Where(plan => run.Stages.Any(stage => stage.Id == plan.Id && stage.State == "infra-failed"))
            .Select(plan => GetStageFailure(plan.Id) is { Length: > 0 } message ? MaskResult(plan.Name) + ": " + message : "")
            .Where(message => message.Length > 0));

    internal string MaskResultDetail(string value) => MaskResult(value);
    public string ResultTestCounts => CurrentRun is { } run && run.Stages.Any(stage => stage.Id == "v8.syntax" || stage.Id.StartsWith("v8.test.", StringComparison.Ordinal) || stage.Counters is not null) ? MaskResult(ResultSummary.TestResults(run)) : "";
    public string ResultExecutionStatus => RunStatus + (Stages.Where(stage => stage.State == "running").Select(stage => stage.Name).ToArray() is { Length: > 0 } names ? " · " + string.Join(", ", names) : "");
    public string ResultCleanup => CurrentRun is { Cleanup: not null } run && run.Cleanup != new ObservedCleanup(0, 0, false) ? ResultSummary.CleanupStatus(run) : "";
    public bool ShowAllureControl => HasAllureReport || allurePublicationStatus is not null;
    public string ResultRunId => CurrentRun?.RunId ?? "";
    private string? resultBranch;
    public string ResultBranchLabel => IsRemoteMode && remoteSourceLabel is { } source
        ? MaskResult(source)
        : "Ветка: " + (resultBranch is null ? "Не зафиксирована" : MaskResult(resultBranch));
    public string ResultStartedLabel => "Начало: " + ((CurrentRun?.StartedAt ?? HistoryResult?.StartedAt)?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") ?? "Нет данных");
    public string ResultDurationLabel => "Длительность: " + ResultDuration;
    public string ResultDuration
    {
        get
        {
            long? milliseconds = CurrentRun?.DurationMs ?? HistoryResult?.DurationMs;
            if (CurrentRun is { ExecutionStopped: false, State: "running" or "cleanup-pending" or "terminalizing" } &&
                (CurrentRun.StartedAt ?? HistoryResult?.StartedAt) is { } start)
                milliseconds = Math.Max(0, (long)(DateTimeOffset.UtcNow - start).TotalMilliseconds);
            else if (CurrentRun is { ExecutionStopped: true, StartedAt: { } stoppedStart } stopped && milliseconds is null or 0)
                milliseconds = Math.Max(0, (long)(stopped.ExecutionEnd - stoppedStart).TotalMilliseconds);
            if (milliseconds is null) return "Нет данных";
            var seconds = milliseconds.Value / 1000;
            return $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
        }
    }
    public IReadOnlyList<ObservedIssue> ResultIssues => CurrentRun?.Issues.Select(issue => issue with
        { Step = issue.Step is { } step ? MaskResult(step) : null, Code = MaskResult(issue.Code), Message = MaskResult(issue.Message) }).ToArray() ?? [];
    public IReadOnlyList<ResultArtifact> ResultArtifacts => CurrentRun is not { } run ? [] : run.Artifacts
        .GroupBy(artifact => ArtifactFolder(run, artifact.RelativePath), StringComparer.OrdinalIgnoreCase)
        .OrderBy(group => ArtifactStageOrder(run, group.Key == "prepared" ? "v8.prepare" : ArtifactStage(run, group.Key)))
        .ThenBy(group => group.Key.StartsWith("results/tests/", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
        .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var available = group.Any(artifact => new ResultLinks().ResolveArtifact(run.Root, artifact.RelativePath) is not null ||
                IsRemoteMode && RemoteArtifactLoader is not null && artifact.RelativePath.StartsWith("results/",StringComparison.Ordinal) && artifact.Sha256.Length == 64 && artifact.Size <= 64 * 1024 * 1024);
            var stage = ArtifactStage(run, group.Key);
            var name = group.Key switch
            {
                "results/publications/report.publish" => "Файлы отчёта",
                "prepared" => "Подготовленная база", "steps" => "Журналы этапов",
                _ when stage.Length != 0 && group.Key.StartsWith("results/diagnostics/", StringComparison.Ordinal) => "Диагностика",
                _ when stage == "sonar.scan" || stage.Length != 0 && group.Key.StartsWith("results/tests/", StringComparison.Ordinal) => "Результаты",
                "results/publications/release.publish" => "Файлы публикации",
                "." => "Каталог сборки", "results" => "Результаты и файлы сборки", _ => group.Key
            };
            return new ResultArtifact(MaskResult(name), group.Key, group.Count(), available, available ? IsRemoteMode ? "Получить и открыть" : "Открыть папку" : "Недоступно");
        }).ToArray();
    private bool serviceArtifactsExpanded;
    public bool ServiceArtifactsExpanded
    {
        get => serviceArtifactsExpanded;
        set
        {
            if (serviceArtifactsExpanded == value) return;
            serviceArtifactsExpanded = value;
            Changed(nameof(ServiceArtifactsExpanded));
        }
    }

    public IReadOnlyList<ResultArtifactSection> ResultArtifactSections => CurrentRun is not { } run ? [] : ResultArtifacts
        .GroupBy(folder => ArtifactStage(run, folder.RelativePath))
        .Select(group =>
        {
            var stage = run.Plan.FirstOrDefault(stage => stage.Id == group.Key);
            var name = group.Key switch
            {
                "v8.syntax" => "Синтаксическая проверка",
                "v8.test.yaxunit" => "YAxUnit",
                "v8.test.va" => "Vanessa Automation · общие результаты",
                "sonar.scan" => "SonarQube",
                "report.publish" => "Отчеты Allure",
                "release.publish" => "Публикация релиза",
                "" => "Служебные файлы",
                _ => stage?.Name ?? group.Key
            };
            var kind = group.Key.StartsWith("v8.test.va.", StringComparison.Ordinal) || stage?.VaGroupIndex is not null
                ? "v8.test.va" : group.Key;
            return new ResultArtifactSection(MaskResult(name), kind, MaskResult(stage?.GroupDetails ?? ""), group.ToArray());
        }).OrderBy(section => section.Kind.Length == 0).ToArray();

    private static string ArtifactStage(RunObservation run, string folder) => folder switch
    {
            _ when IsVanessaFolder(folder) && folder.Count(ch => ch == '/') == 3 =>
                VanessaArtifactStage(run, folder[(folder.LastIndexOf('/') + 1)..])?.Id ?? "",
            "results/tests/syntax" or "results/diagnostics/syntax" => "v8.syntax",
            "results/tests/yaxunit" or "results/diagnostics/yaxunit" => "v8.test.yaxunit",
            "results/tests/va" or "results/diagnostics/va" => "v8.test.va",
            "results/sonar" or "results/sonar/sonar.scan" => "sonar.scan",
            "results/publications/report.publish" => "report.publish",
            "results/publications/release.publish" => "release.publish",
            _ => ""
    };

    private static int ArtifactStageOrder(RunObservation run, string step) =>
        run.Plan.Where(stage => stage.Id == step || step == "v8.test.va" && !stage.IsVaBarrier &&
            (stage.VaGroupIndex is not null || stage.Id.StartsWith("v8.test.va.", StringComparison.Ordinal)))
            .Select(stage => stage.Order).DefaultIfEmpty(int.MaxValue).Min();

    private static bool IsVanessaFolder(string path) => path.StartsWith("results/tests/va/", StringComparison.Ordinal) ||
        path.StartsWith("results/diagnostics/va/", StringComparison.Ordinal);

    private static PlannedStage? VanessaArtifactStage(RunObservation run, string folder)
    {
        var groups = run.Plan.Where(stage => !stage.IsVaBarrier &&
            (stage.VaGroupIndex is not null || stage.Kind == "v8.test.va" || stage.Id.StartsWith("v8.test.va.", StringComparison.Ordinal)));
        return groups.FirstOrDefault(stage => stage.VaGroupIndex is { } index && folder == $"v8.test.va.{index + 1}") ??
            groups.FirstOrDefault(stage => stage.Id == folder);
    }

    internal static string ArtifactFolder(RunObservation run, string path)
    {
        path = path.Replace('\\', '/');
        var parts = path.Split('/');
        if (parts.Length == 1) return ".";
        var depth = parts[0] == "results" && parts.Length >= 3 ? 2 : 1;
        if (parts.Length >= 4 && parts[0] == "results" && parts[1] is "tests" or "diagnostics" or "publications") depth = 3;
        if (parts.Length >= 5 && IsVanessaFolder(path) && VanessaArtifactStage(run, parts[3]) is not null)
            depth = 4;
        return string.Join('/', parts.Take(depth));
    }
    private string MaskResult(string value)
    { foreach (var secret in operationSecrets) value = value.Replace(secret, "[скрыто]", StringComparison.Ordinal); return value; }
    private void ResultChanged()
    { foreach (var name in new[] { nameof(ResultRows), nameof(ResultTestCounts), nameof(ResultExecutionStatus), nameof(ResultCleanup), nameof(ShowAllureControl), nameof(ResultRunId), nameof(ResultBranchLabel), nameof(ResultStartedLabel), nameof(ResultDuration), nameof(ResultDurationLabel), nameof(ResultIssues), nameof(ResultFailureDescription), nameof(ResultArtifacts), nameof(ResultArtifactSections) }) Changed(name); }
    public string? GetArtifactFolder(ResultArtifact artifact)
    {
        if (CurrentRun is not { } run || !run.Artifacts.Any(item => ArtifactFolder(run, item.RelativePath).Equals(artifact.RelativePath, StringComparison.OrdinalIgnoreCase) &&
            new ResultLinks().ResolveArtifact(run.Root, item.RelativePath) is not null)) return null;
        return artifact.RelativePath == "." ? run.Root : new ResultLinks().ResolveArtifact(run.Root, artifact.RelativePath);
    }
    public HistoryEntry? HistoryResult { get; private set; }
    public async Task<IReadOnlyList<string>> GetHistorySecretsAsync() => SensitiveValuesCollector.Collect(documents, EnvironmentSettings,
        await EnvironmentSettings.CreateSnapshotAsync(inheritedEnvironment()));
    public HistoryProjectMapping HistoryMapping => new(documents.Project, documents.ConfigurationPath,
        new[] { Path.Combine(documents.ConfigurationRoot, "build", "v8-ci") }
            .Concat(documents.HostPolicy?.Settings.Continuation.ManagedStateRoots.Values.AsEnumerable() ?? []).ToArray());
    public IReadOnlyList<ManagedHistoryBinding> ManagedHistoryRoots => documents.HostPolicy?.Settings.Continuation.ManagedStateRoots
        .Select(pair => new ManagedHistoryBinding(pair.Key, pair.Value, "")).ToArray() ?? [];
    public async Task ObserveHistoryAsync(HistoryEntry entry, IReadOnlyList<string> secrets, CancellationToken ct, IReadOnlyList<string>? knownConfigurations = null)
    {
        operations?.Refresh();
        var recordedRoot = entry.OperationId is { } operationId && operations?.Records.Any(record =>
            record.Id == operationId && record.Project.Id == entry.Project.Id && record.RunId == entry.RunId &&
            string.Equals(record.RunRoot, entry.RunRoot, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(record.ConfigurationPath, entry.ConfigurationPath, StringComparison.OrdinalIgnoreCase)) == true;
        var knownLocalRoot = entry.ConfigurationPath is { } configuration && knownConfigurations?.Any(path =>
            string.Equals(path, configuration, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetDirectoryName(entry.RunRoot), Path.Combine(Path.GetDirectoryName(path)!, "build", "v8-ci"), StringComparison.OrdinalIgnoreCase)) == true;
        if (activeOperationId is not null || entry.Project.Id != documents.Project.Id ||
            entry.ManagedBinding is { } binding && !ManagedHistoryIdentity.Matches(binding, entry.RunRoot) ||
            !Path.GetFileName(entry.RunRoot).Equals(entry.RunId.ToString(), StringComparison.OrdinalIgnoreCase) ||
            !ResultLinks.UnchangedPhysicalPath(entry.RunRoot) || !recordedRoot && !knownLocalRoot && !HistoryMapping.RunRoots.Any(parent =>
                entry.RunRoot.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Каталог результатов не подтверждён.");
        StopTracking(); runReader = new(); HistoryResult = entry; IsHistoryMode = true;
        resultBranch = entry.GitBranchName;
        AllureReport = entry.AllureUrl is { } url ? new ResultLinks().ResolveAllure(url, secrets) : null;
        allurePublicationStatus = entry.AllureStatus;
        SetSonarResult(null, null);
        Changed(nameof(AllureReport)); Changed(nameof(HasAllureReport)); Changed(nameof(AllureStatus));
        trackedRoot = entry.RunRoot; trackedRunId = entry.RunId.ToString();
        operationSecrets = secrets.SelectMany(value => new[] { value }.Concat(value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
            .Where(value => value.Length != 0).Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        RunLog = new(secrets); Changed(nameof(RunLog)); RunParametersExpanded = false;
        Changed(nameof(IsHistoryMode)); Changed(nameof(HistoryResult)); AvailabilityChanged();
        await RefreshRunAsync(ct);
    }

    public bool PrepareRepeat(HistoryEntry entry)
    {
        if (!InputsEditable || WorkspaceBlocked) { Error = "Дождитесь завершения операции проекта."; return false; }
        if (documents.IsDirty) { Error = "Сохраните или отмените изменения перед повтором."; return false; }
        try
        {
            if (entry.Project.Id != documents.Project.Id || entry.ConfigurationPath is { } configuration &&
                !DocumentPaths.Canonical(configuration).Equals(documents.ConfigurationPath, StringComparison.OrdinalIgnoreCase))
            { Error = "Выберите настройки проекта этой сборки."; return false; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { Error = "Не удалось проверить настройки проекта этой сборки."; return false; }
        IsContinuation = false; IsStaged = false; IsPartialPipeline = false;
        SelectedProfile = entry.Profile is null ? null : Profiles.FirstOrDefault(choice => choice.Name == entry.Profile);
        SelectedPipeline = entry.Pipeline is { } name && Pipelines.Contains(name) ? name : null;
        Invalidate(); Error = null;
        return true;
    }

    public async Task<bool> PrepareRepeatAsync(HistoryEntry entry, CancellationToken ct)
    {
        if (!PrepareRepeat(entry)) return false;
        var original = await new RunReader().ReadAsync(entry.RunRoot, ct);
        if (original.IsStale) { Error = "Не удалось прочитать сохранённый выбор этапов."; return false; }
        repeatSelection = original.Selection; InvalidateCatalog();
        await ShowPlanAsync(ct, repeatSelection is not null);
        return StageSelection is not null;
    }
}
