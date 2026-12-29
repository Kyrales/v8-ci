using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public sealed partial class RunViewModel
{
    private RunReader runReader = new();
    private string? trackedRoot, trackedRunId;
    private string[] allowedRunRoots = [], operationSecrets = [];
    private CancellationTokenSource? polling;
    private Task? pollingTask;
    private bool refreshingRun;
    private long trackingGeneration;
    private bool parametersExpanded = true;
    private IReadOnlyList<PlannedStage> observedGraphPlan = [];
    private IReadOnlyList<string>? observedGraphSelection;
    public bool RunParametersExpanded { get => parametersExpanded; set { if (parametersExpanded == value) return; parametersExpanded = value; Changed(); } }
    public RunObservation? CurrentRun { get; private set; }
    public bool HasCurrentRun => CurrentRun is not null;
    public IReadOnlyList<PlannedStage> GraphPlan => CurrentRun is not null ? observedGraphPlan : StageSelection?.Catalog.Stages ?? Plan;
    public IReadOnlyList<string>? GraphSelectedIds => CurrentRun is not null ? observedGraphSelection :
        IsPartialPipeline ? StageSelection?.SelectedIds ?? [] : null;
    public int? InvocationExitCode { get; private set; }
    public ObservableCollection<StageNode> Stages { get; } = [];
    public RunLogViewModel RunLog { get; private set; } = new();
    public string RunStatus => CurrentRun is not { } run ? "" :
        (run.IsStale ? "Состояние устарело · " : "") + (run.State switch {
            "running" => run.Plan.Count == 0 && run.Stages.Count == 0 ? "Подготовка к запуску" : "В работе", "cleanup-pending" => "Ожидает очистки",
            "terminalizing" => "Завершается", "terminal" => run.TerminalExit switch {
                "success" => "Успешно", "test" => "Тесты не пройдены", "config" => "Ошибка настроек", "infra" => "Ошибка инфраструктуры", "cancelled" => "Отменено", _ => "Завершено" }, _ => "Состояние неизвестно" });
    public string InvocationStatus => InvocationExitCode is { } exit &&
        (CurrentRun is not { State: "terminal", IsStale: false } run || exit != (run.TerminalExit switch
        { "success" => 0, "test" => 1, "config" => 2, "infra" => 3, "cancelled" => 130, _ => (int?)null }))
        ? $"Команда CLI завершена: код {exit}" : "";

    private void ClearDisplayedRun()
    {
        StopTracking(); runReader = new(); trackedRoot = null; trackedRunId = null;
        displayedOperationId = null;
        resultBranch = null;
        remoteReportFailure = null;
        recoveredOperationId = null; recoveredAlive = false; recoveredState = null; Changed(nameof(CanDetachRecovered));
        CurrentRun = null; observedGraphPlan = []; observedGraphSelection = null; InvocationExitCode = null; Stages.Clear();
        AllureReport = null; allurePublicationStatus = null; Changed(nameof(AllureReport)); Changed(nameof(HasAllureReport)); Changed(nameof(AllureStatus));
        SetSonarResult(null, null);
        RunParametersExpanded = true;
        allowedRunRoots = []; operationSecrets = [];
        RunLog = new(); Changed(nameof(RunLog));
        TrackingChanged();
    }

    private void StartTracking(OperationSnapshot snapshot)
    {
        ClearDisplayedRun();
        operationSecrets = snapshot.SensitiveValues.SelectMany(value => new[] { value }.Concat(value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
            .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        RunLog = new(snapshot.SensitiveValues); Changed(nameof(RunLog));
        var configuration = ReadinessService.Argument(snapshot.Arguments, "--config")!;
        allowedRunRoots = new[] { Path.Combine(Path.GetDirectoryName(configuration)!, "build", "v8-ci") }
            .Concat(documents.HostPolicy?.Settings.Continuation.ManagedStateRoots.Values.AsEnumerable() ?? [])
            .Select(Path.GetFullPath).ToArray();
        TrackingChanged();
    }

    private async Task ConsumeRunEventAsync(CliOutput line)
    {
        try
        {
            using var json = JsonDocument.Parse(line.Text);
            StrictJson.RequireUniqueKeys(json.RootElement);
            var root = json.RootElement;
            if (!line.IsTerminated || root.GetProperty("protocol").GetInt32() != 1) throw new JsonException();
            if (root.GetProperty("event").GetString() != "run-started") return;
            var id = root.GetProperty("run_id").GetString();
            var path = root.GetProperty("run_root").GetString();
            if (!Guid.TryParseExact(id, "D", out _) || path is null || !Path.IsPathFullyQualified(path)) throw new JsonException();
            var canonical = ProjectCatalog.FinalPath(path);
            if (!canonical.Equals(ProjectCatalog.NormalizeAbsolutePath(path), StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(canonical).Equals(id, StringComparison.OrdinalIgnoreCase) ||
                !allowedRunRoots.Any(allowed => canonical.StartsWith(Path.TrimEndingDirectorySeparator(allowed) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                throw new JsonException();
            if (trackedRoot is not null && (trackedRoot != canonical || trackedRunId != id)) throw new JsonException();
            if (trackedRoot is null) RunParametersExpanded = false;
            trackedRoot = canonical; trackedRunId = id;
            if (activeOperationId is { } operationId)
                try
                {
                    operations!.AttachRun(operationId, Guid.Parse(id!), canonical);
                    var secrets = operations.ReadRunSensitiveValues(documents.Project, Guid.Parse(id!), canonical);
                    operationSecrets = secrets.SelectMany(value => new[] { value }.Concat(value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
                        .Where(value => value.Length != 0).Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
                    RunLog = new(secrets); Changed(nameof(RunLog));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                { trackedRoot = null; trackedRunId = null; Error = "Не удалось подтвердить маскирование журнала сборки. Проверьте реестр операций."; return; }
            await RefreshRunAsync(CancellationToken.None);
            if (polling is null)
            {
                polling = new(); pollingTask = PollRunAsync(polling.Token);
            }
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException)
        { Error = "CLI вернул неподтверждённое событие запуска. Проверьте журнал команды."; }
    }

    private async Task PollRunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(750, ct);
                await RefreshRunAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    public async Task RefreshRunAsync(CancellationToken ct)
    {
        if (disposed || trackedRoot is null || refreshingRun) return;
        var generation = trackingGeneration;
        var root = trackedRoot;
        var runId = trackedRunId;
        var reader = runReader;
        refreshingRun = true;
        try
        {
            var observation = await reader.ReadAsync(root, ct);
            if (disposed || generation != trackingGeneration) return;
            CurrentRun = observation with { RunId = runId!, InvocationExit = InvocationExitCode };
            string? reportFailure = null;
            if (!observation.IsStale)
            {
                var publication = await new ReportPublicationReader().ReadAsync(CurrentRun, operationSecrets, ct);
                var sonar = await new SonarPublicationReader().ReadAsync(CurrentRun, operationSecrets, ct);
                if (disposed || generation != trackingGeneration) return;
                SetSonarResult(sonar.Url, sonar.HasEvidence ? sonar.Status : null);
                if (publication.HasEvidence)
                {
                    AllureReport = publication.Url; allurePublicationStatus = publication.Status;
                    Changed(nameof(AllureReport)); Changed(nameof(HasAllureReport)); Changed(nameof(AllureStatus));
                }
                else if (remoteReportFailure is { } message && !HasAllureReport &&
                    CurrentRun.Stages.Any(stage => stage.Id == GitLabReportFailure.Stage && stage.State is "pending" or "ready"))
                {
                    reportFailure = message;
                    CurrentRun = GitLabReportFailure.Supplement(CurrentRun, message);
                }
            }
            else if (ShowSonarControl)
                SetSonarResult(null, "Состояние SonarQube устарело · ссылка не подтверждена");
            RunLog.UpdateObservation(CurrentRun);
            var mask = new StageIdentityMask(CurrentRun.Plan.Select(stage => stage.Id), operationSecrets);
            observedGraphPlan = CurrentRun.Plan.Select(mask.Stage).ToArray();
            observedGraphSelection = (CurrentRun.Selection is { Mode: "subset" } selection ? selection.Ids : OnlyStageIds)
                ?.Select(mask.Id).ToArray();
            var index = 0;
            foreach (var original in StageGraph.Build(CurrentRun, false))
            {
                var attempt = original.Attempt; var duration = original.DurationMs;
                if (original.State is "running" or "interrupted" && RunLog.AttemptFor(original.SourceId) is { } timing)
                { attempt = timing.Number; duration = Math.Max(0, (long)((timing.EndedAt ?? original.FinishedAt ?? DateTimeOffset.UtcNow) - timing.StartedAt).TotalMilliseconds); }
                var stage = new StageNode(mask.Id(original.Id), original.Parent,
                    original.Gateway is { Name: null } ? mask.Id(original.Id) : mask.Text(original.Name),
                    original.State, attempt, duration, mask.Text(original.Dependencies), original.StartedAt, original.FinishedAt)
                {
                    SourceId = original.SourceId,
                    Gateway = mask.Gateway(original.Gateway),
                    GatewayDecision = mask.Decision(original.GatewayDecision),
                    SkipReason = original.SkipReason is { } reason ? mask.Text(reason) : null
                };
                stage.SetGroupDetails(mask.Text(original.SourceId == GitLabReportFailure.Stage && reportFailure is not null
                    ? reportFailure : original.GroupDetails));
                var existing = Stages.FirstOrDefault(card => card.SourceId == stage.SourceId);
                if (existing is null) Stages.Insert(index, stage);
                else { existing.UpdateFrom(stage); var previousIndex = Stages.IndexOf(existing); if (previousIndex != index) Stages.Move(previousIndex, index); }
                index++;
            }
            while (Stages.Count > index) Stages.RemoveAt(Stages.Count - 1);
            TrackingChanged();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (generation != trackingGeneration) return;
            if (CurrentRun is { } previous) CurrentRun = previous with { IsStale = true };
            TrackingChanged();
        }
        finally { refreshingRun = false; }
    }

    private async Task CompleteTrackingAsync(int exit)
    {
        polling?.Cancel();
        if (pollingTask is { } pending) await pending;
        InvocationExitCode = exit;
        await RefreshRunAsync(CancellationToken.None);
        TrackingChanged();
    }
    private void StopTracking() { trackingGeneration++; polling?.Cancel(); polling?.Dispose(); polling = null; pollingTask = null; }
    private void TrackingChanged()
    { Changed(nameof(CurrentRun)); Changed(nameof(GraphPlan)); Changed(nameof(GraphSelectedIds)); Changed(nameof(HasCurrentRun)); Changed(nameof(RunStatus)); Changed(nameof(InvocationExitCode)); Changed(nameof(InvocationStatus)); ResultChanged(); }
}
