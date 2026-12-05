using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Execution;

public sealed partial class OperationRegistry
{
    public void RecordComponentCheckpoint(Guid id, ComponentBuildCheckpoint checkpoint)
    {
        var frozen = checkpoint with { ComponentAliases = checkpoint.ComponentAliases.ToArray(), ComponentImageIds = checkpoint.ComponentImageIds.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal) };
        if (ReadSensitiveValues(id).Any(secret => secret.Length != 0 && JsonSerializer.Serialize(frozen).Contains(secret, StringComparison.Ordinal)))
            throw new IOException("Запись сборки содержит закрытое значение.");
        Update(id, record =>
        {
            if (!IsBlocking(record) || !ValidComponentCheckpoint(record, frozen)) throw new IOException("Контрольная точка не соответствует операции сборки.");
            if (record.ComponentBuild is { } previous && (previous.WorkspaceDirectory != frozen.WorkspaceDirectory || previous.CandidateReference != frozen.CandidateReference ||
                previous.TargetReference != frozen.TargetReference || previous.OldTargetId != frozen.OldTargetId || previous.ContextFingerprint != frozen.ContextFingerprint || !previous.ComponentAliases.SequenceEqual(frozen.ComponentAliases) ||
                previous.ComponentImageIds.Any(pair => !frozen.ComponentImageIds.TryGetValue(pair.Key, out var value) || value != pair.Value) ||
                previous.CandidateId is not null && previous.CandidateId != frozen.CandidateId))
                throw new IOException("Идентичность сборки изменилась.");
            return record with { ComponentBuild = frozen, LockedPaths = record.LockedPaths.Append(Path.GetFullPath(frozen.WorkspaceDirectory)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
        });
    }

    private static bool ValidComponentCheckpoint(OperationRecord record, ComponentBuildCheckpoint checkpoint)
    {
        bool Id(string? value) => value is null || Regex.IsMatch(value, @"\Asha256:[a-f0-9]{64}\z");
        bool Reference(string? value) => value is { Length: > 0 and <= 1024 } && !value.Contains("://", StringComparison.Ordinal) && Regex.IsMatch(value, @"\A[a-zA-Z0-9][a-zA-Z0-9._/:-]*(?:@sha256:[a-fA-F0-9]{64})?\z");
        return record.Kind == OperationKind.DockerBuild && record.DockerEndpoint is not null && record.DockerContext is not null &&
            checkpoint.WorkspaceDirectory is not null && Path.IsPathFullyQualified(checkpoint.WorkspaceDirectory) &&
            Regex.IsMatch(Path.GetFileName(checkpoint.WorkspaceDirectory), @"\Av8-ci-docker-context-[a-f0-9]{32}\z") &&
            Reference(checkpoint.CandidateReference) && Reference(checkpoint.TargetReference) && checkpoint.CandidateReference != checkpoint.TargetReference &&
            Id(checkpoint.OldTargetId) && Id(checkpoint.CandidateId) && Enum.IsDefined(checkpoint.Phase) &&
            (checkpoint.Phase is not (ComponentBuildPhase.Promoting or ComponentBuildPhase.Promoted or ComponentBuildPhase.RollingBack) || checkpoint.CandidateId is not null) &&
            checkpoint.ComponentAliases is { Count: <= 2 } && checkpoint.ComponentAliases.All(Reference) &&
            (checkpoint.ContextFingerprint is null || Regex.IsMatch(checkpoint.ContextFingerprint, @"\A[A-Fa-f0-9]{64}\z")) &&
            (checkpoint.RuntimeContainerName is null || Regex.IsMatch(checkpoint.RuntimeContainerName, @"\Av8-ci-component-" + record.Id.ToString("N") + @"-[a-f0-9]{8}\z")) &&
            checkpoint.ComponentImageIds is { Count: <= 2 } && checkpoint.ComponentImageIds.All(pair => checkpoint.ComponentAliases.Contains(pair.Key) && pair.Value is not null && Id(pair.Value)) &&
            checkpoint.ComponentAliases.Append(checkpoint.TargetReference).Append(checkpoint.CandidateReference).All(reference => record.ResourceKeys.Contains(DockerResourceIdentity.Key(record.DockerEndpoint, reference)));
    }

    public void AttachComponentProcess(Guid id, OperationSnapshot stage, CliProcessIdentity identity) => Update(id, record =>
    {
        if (record.ComponentBuild is null || !IsBlocking(record) || stage.Id != id || stage.Project.Id != record.Project.Id ||
            stage.Kind is not (OperationKind.SeedPreparation or OperationKind.DockerBuild or OperationKind.DockerPull) ||
            stage.Kind is OperationKind.DockerBuild or OperationKind.DockerPull && (stage.DockerContext != record.DockerContext || stage.DockerEndpoint != record.DockerEndpoint) ||
            identity.ProcessId <= 0 || identity.ExecutableHash.Length != 64 || identity.ExecutableHash.Any(character => !Uri.IsHexDigit(character)) ||
            !Path.GetFullPath(identity.Executable).Equals(Path.GetFullPath(stage.Executable), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Процесс не соответствует этапу сборки.");
        if (record.ProcessId is not null && record.ProcessId != identity.ProcessId && OperationRecovery.InspectAsync(record).GetAwaiter().GetResult() != ProcessObservation.Exited)
            throw new IOException("Предыдущий процесс сборки ещё не завершён или его состояние неизвестно.");
        return record with { Executable = Path.GetFullPath(stage.Executable), ProcessId = identity.ProcessId,
            ProcessCreationTime = identity.CreationTime, ExecutableIdentity = identity.ExecutableHash,
            State = identity.CreationTime is null ? OperationState.Unknown : OperationState.Running };
    });

    public void ObserveComponentProcessExit(Guid id, CliInvocation invocation)
    {
        if(!invocation.Completion.IsCompletedSuccessfully)throw new IOException("Процесс этапа ещё не завершён.");
        ObserveComponentProcessExit(id,invocation.Identity);
    }
    internal void ObserveComponentProcessExit(Guid id, CliProcessIdentity identity) => Update(id, record =>
    {
        if (record.ComponentBuild is null || !IsBlocking(record) ||
            record.ProcessId != identity.ProcessId || record.ProcessCreationTime != identity.CreationTime ||
            record.ExecutableIdentity != identity.ExecutableHash ||
            !record.Executable.Equals(Path.GetFullPath(identity.Executable), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Завершение процесса этапа сборки не подтверждено владельцем.");
        // Completion observes the process handle; a later PID lookup can belong to a different process.
        return record with { ProcessId = null, ProcessCreationTime = null, ExecutableIdentity = null };
    });

    public async Task AddComponentInputLeasesAsync(Guid id, IReadOnlyDictionary<string, string?> hashes, CancellationToken ct)
    {
        var frozen = hashes.ToDictionary(pair => DocumentPaths.Canonical(pair.Key), pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        await Task.Run(() => InGate(() =>
        {
            Load();
            if (!records.TryGetValue(id, out var record) || record.ComponentBuild is null || !IsBlocking(record)) throw new IOException("Операция сборки отсутствует или завершена.");
            var paths = record.LockedPaths.Concat(frozen.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (paths.Length > 4096 || records.Values.Where(other => other.Id != id && IsBlocking(other)).Any(other => other.LockedPaths.Intersect(frozen.Keys, StringComparer.OrdinalIgnoreCase).Any()))
                throw new ResourceBusyException("Файлы сборки используются другой операцией.");
            var added = new List<FileStream>();
            try
            {
                foreach (var pair in frozen)
                {
                    ct.ThrowIfCancellationRequested(); SeedPreparation.RequireRegular(pair.Key);
                    var stream = new FileStream(pair.Key, FileMode.Open, FileAccess.Read, FileShare.Read); added.Add(stream);
                    if (pair.Value is null || !HashLease(stream, OperationKind.DockerBuild, ct).Equals(pair.Value, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Файл сборки изменился перед запуском.");
                }
                var updated = record with { LockedPaths = paths }; Write(updated); records[id] = updated;
                if (!fileLeases.TryGetValue(id, out var leases)) fileLeases[id] = leases = [];
                leases.AddRange(added); return true;
            }
            catch { foreach (var stream in added) stream.Dispose(); throw; }
        }), ct);
        Changed?.Invoke();
    }

    public void FinishComponentOperation(Guid id, int? exitCode, bool uncertain) => Update(id, record =>
    {
        if (record.ComponentBuild is not { } checkpoint || !IsBlocking(record)) throw new IOException("Операция сборки отсутствует или завершена.");
        if (!uncertain && record.ProcessId is not null && OperationRecovery.InspectAsync(record).GetAwaiter().GetResult() != ProcessObservation.Exited)
            throw new IOException("Процесс сборки ещё не завершён или его состояние неизвестно.");
        if (!uncertain && exitCode == 0 && (checkpoint.Phase != ComponentBuildPhase.Promoted || checkpoint.CandidateId is null ||
            record.DockerImageId != checkpoint.CandidateId || record.DockerImageReference != checkpoint.TargetReference))
            throw new IOException("Итоговый образ ещё не подтверждён.");
        return record with { State = uncertain ? OperationState.Unknown : exitCode == 0 ? OperationState.Succeeded : OperationState.Failed,
            ExitCode = exitCode, ComponentBuild = uncertain ? checkpoint : checkpoint with { Phase = ComponentBuildPhase.Finished } };
    });
}
