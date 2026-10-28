using System.IO;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Views;

public sealed partial class RunViewModel
{
    private Guid? recoveredOperationId;
    private bool recoveredAlive;
    private OperationState? recoveredState;
    public bool CanDetachRecovered => recoveredOperationId is not null && recoveredState == OperationState.Unknown;
    public async Task ObserveRecoveredAsync(OperationRecord record, CancellationToken ct)
    {
        if (activeOperationId is not null || record.Project.Id != documents.Project.Id) return;
        if (recoveredOperationId != record.Id || trackedRoot is null && record.RunRoot is not null)
        {
            StopTracking(); runReader = new(); CurrentRun = null; InvocationExitCode = null; Stages.Clear();
            SetSonarResult(null, null);
            trackedRoot = null; trackedRunId = null; operationSecrets = [];
            RunLog = new(); Changed(nameof(RunLog));
            recoveredOperationId = record.Id;
            resultBranch = record.Kind == OperationKind.Run ? record.GitBranchName : operations?.Records
                .FirstOrDefault(origin => origin.Kind == OperationKind.Run && origin.RunId is not null && origin.RunId == record.RunId)?.GitBranchName;
            try
            {
                var secrets = record.RunId is { } savedId && record.RunRoot is { } savedRoot
                    ? operations!.ReadRunSensitiveValues(record.Project, savedId, savedRoot) : operations!.ReadSensitiveValues(record.Id);
                operationSecrets = secrets.SelectMany(value => new[] { value }.Concat(value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
                    .Where(value => value.Length != 0).Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
                RunLog = new(secrets); Changed(nameof(RunLog));
                if (record.RunRoot is { } path && record.RunId is { } runId)
                {
                    var root = ProjectCatalog.FinalPath(path);
                    var allowed = new[] { Path.Combine(Path.GetDirectoryName(documents.ConfigurationPath)!, "build", "v8-ci") }
                        .Concat(documents.HostPolicy?.Settings.Continuation.ManagedStateRoots.Values.AsEnumerable() ?? []);
                    if (!root.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), StringComparison.OrdinalIgnoreCase) ||
                        !Path.GetFileName(root).Equals(runId.ToString(), StringComparison.OrdinalIgnoreCase) ||
                        !allowed.Any(parent => root.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                        throw new IOException("Каталог восстановленного запуска не подтверждён.");
                    trackedRoot = root; trackedRunId = runId.ToString(); RunParametersExpanded = false;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            { Error = "Не удалось восстановить безопасный просмотр запуска. Проверьте реестр операций."; }
        }
        recoveredState = record.State; recoveredAlive = record.State is OperationState.Running or OperationState.Cancelling;
        AllureReport = record.AllureUrl is { } report ? new V8Ci.Gui.Runs.ResultLinks().ResolveAllure(report, operationSecrets) : null;
        Changed(nameof(AllureReport)); Changed(nameof(HasAllureReport)); Changed(nameof(AllureStatus));
        Status = record.State switch { OperationState.Unknown => "Статус неизвестен", OperationState.Interrupted => "Процесс завершён · итог запуска проверяется по файлам CLI",
            OperationState.Succeeded or OperationState.Failed => $"Команда завершена: код {record.ExitCode?.ToString() ?? "неизвестен"}", OperationState.Detached => "Операция отвязана", _ => "Выполняется · восстановлено наблюдение" };
        Changed(nameof(CanDetachRecovered)); AvailabilityChanged();
        await RefreshRunAsync(ct);
    }
    public void ReleaseRecovered(Guid id)
    {
        if (recoveredOperationId != id) return;
        recoveredOperationId = null; recoveredAlive = false; recoveredState = null;
        Status = "Операция отвязана"; Changed(nameof(CanDetachRecovered)); AvailabilityChanged();
    }
    public Guid? RecoveredOperationId => recoveredOperationId;
    public async Task WaitForIdleAsync()
    {
        while (busy) await Task.Delay(25);
        if (Observation is { } observation) await observation;
    }
}
