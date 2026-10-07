using System.IO;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed class ComponentBuildRecovery(OperationRegistry registry, IReadOnlyDictionary<string, string>? probeEnvironment = null)
{
    // Called only after the user has verified that Docker's background operation has finished.
    // Startup reconciliation never changes image tags.
    public async Task<bool> RestorePreviousTargetAsync(Guid id, Func<ComponentBuildCheckpoint, Task<bool>> confirm, CancellationToken ct)
    {
        registry.Refresh();
        var record = registry.Active.SingleOrDefault(value => value.Id == id && value.State == OperationState.Unknown)
            ?? throw new IOException("Операция больше не требует восстановления.");
        var checkpoint = record.ComponentBuild ?? throw new IOException("Нет контрольной точки сборки.");
        if (await OperationRecovery.InspectAsync(record) != ProcessObservation.Exited)
            throw new IOException("Процесс операции ещё работает либо его завершение не подтверждено.");
        if (checkpoint.Phase is not (ComponentBuildPhase.Promoting or ComponentBuildPhase.Promoted or ComponentBuildPhase.RollingBack)) return true;
        var environment = DockerRuntime.CreateHostEnvironment(new Dictionary<string, string>());
        if (probeEnvironment is not null) foreach (var pair in probeEnvironment) environment[pair.Key] = pair.Value;
        var owner = new OperationSnapshot(id, record.Project, OperationKind.DockerBuild, record.Executable, [], record.WorkingDirectory,
            environment, [], registry.ReadSensitiveValues(id), dockerContext: record.DockerContext, dockerEndpoint: record.DockerEndpoint);
        var client = new DockerClient(record.Executable, owner, probeEnvironment);
        async Task VerifyContext()
        {
            var context = await client.InspectContextAsync(record.DockerContext!, ct);
            if (context.Endpoint != record.DockerEndpoint || context.Fingerprint != checkpoint.ContextFingerprint)
                throw new IOException("Docker context изменился. Блокировка сохранена.");
        }
        await VerifyContext();
        var current = await client.FindTagAsync(record.DockerContext!, checkpoint.TargetReference, ct);
        if (current?.Id == checkpoint.OldTargetId) return true;
        if (current?.Id != checkpoint.CandidateId || checkpoint.CandidateId is null)
            throw new IOException("Итоговый тег изменён другим клиентом. Блокировка сохранена.");
        if (checkpoint.OldTargetId is { } previous && (await client.InspectAsync(record.DockerContext!, previous, ct)).Id != previous)
            throw new IOException("Прежний образ не подтверждён. Блокировка сохранена.");
        if (!await confirm(checkpoint)) return false;
        await VerifyContext();
        if ((await client.FindTagAsync(record.DockerContext!, checkpoint.TargetReference, ct))?.Id != checkpoint.CandidateId)
            throw new IOException("Итоговый тег изменился после подтверждения. Блокировка сохранена.");
        registry.RecordComponentCheckpoint(id, checkpoint with { Phase = ComponentBuildPhase.RollingBack });
        var args = checkpoint.OldTargetId is { } old
            ? new[] { "--context", record.DockerContext!, "image", "tag", old, checkpoint.TargetReference }
            : new[] { "--context", record.DockerContext!, "image", "rm", checkpoint.TargetReference };
        var stage = new OperationSnapshot(id, record.Project, OperationKind.DockerBuild, record.Executable, args, record.WorkingDirectory,
            environment, [], owner.SensitiveValues, dockerContext: record.DockerContext, dockerEndpoint: record.DockerEndpoint);
        CliInvocation? child = null;
        try
        {
            child = await new CliClient().StartAsync(stage, ct);
            registry.AttachComponentProcess(id, stage, child.Identity);
            await foreach (var _ in child.Output.ReadAllAsync(ct)) { }
            if (await child.Completion.WaitAsync(ct) != 0) throw new IOException("Восстановление тега не подтверждено. Блокировка сохранена.");
            await VerifyContext();
            if ((await client.FindTagAsync(record.DockerContext!, checkpoint.TargetReference, ct))?.Id != checkpoint.OldTargetId)
                throw new IOException("Прежний тег не подтверждён после восстановления. Блокировка сохранена.");
            return true;
        }
        finally
        {
            try { if (child is { Completion.IsCompleted: false }) await child.SendCancelAsync(); }
            finally
            {
                var latest = registry.Active.FirstOrDefault(value => value.Id == id);
                if (latest is not null) registry.SetRecovered(latest with { State = OperationState.Unknown });
            }
        }
    }
}
