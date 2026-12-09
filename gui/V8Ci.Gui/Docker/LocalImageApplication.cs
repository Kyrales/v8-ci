using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Docker;

public sealed class LocalImageApplication
{
    internal static void RequireUnboundTarget(IEnumerable<LocalImageBinding> bindings, string engineId, string reference, string imageId)
    {
        if (bindings.Any(binding => binding.EngineId == engineId &&
            DockerResourceIdentity.Key(binding.Image.Endpoint,binding.Image.Reference)==DockerResourceIdentity.Key(binding.Image.Endpoint,reference) && binding.Image.Id != imageId))
            throw new IOException("Итоговый тег уже выбран для локального запуска другого образа. Выберите другое имя образа.");
    }

    // Used by build-for-server: publish a local tag without selecting a local execution target.
    internal async Task<LocalApplyResult> SaveTagAsync(LocalBuildTarget target, LocalImageBuildResult built, CancellationToken ct)
    {
        var changed = false;
        try
        {
            if (!built.Verified || built.Uncertain || built.Candidate is not { } image || built.FinalReference != target.FinalReference)
                throw new IOException("Локальный образ ещё не проверен.");
            if (store.HasPendingTargetConflict(target.Desktop, target.FinalReference, target.Owner.Id))
                throw new IOException("Итоговый тег уже изменяется другой операцией. Завершите её перед продолжением.");
            RequireUnboundTarget(store.ProtectedBindings(includeSelections: false, includeRollback: false), target.Desktop.EngineId, target.FinalReference, image.Id);
            await EnsureDesktopAsync(target, ct);
            var client = new DockerClient(executable, target.Owner, probeEnvironment);
            if ((await client.FindTagAsync(target.Desktop.Identity.Context, target.FinalReference, ct))?.Id != target.OldFinalImageId ||
                (await client.InspectAsync(target.Desktop.Identity.Context, image.Reference, ct)).Id != image.Id ||
                !await ReadinessService.FilesMatchAsync(target.Owner, ct))
                throw new IOException("Локальный тег или входы изменились во время сборки.");
            if (registry.Active.SingleOrDefault(record => record.Id == target.Owner.Id)?.ComponentBuild is { } component)
                registry.RecordComponentCheckpoint(target.Owner.Id, component with { Phase = ComponentBuildPhase.Promoting });
            changed = true;
            await LocalDockerCommand.RunAsync(executable, registry, target.Owner, target.Desktop,
                ["image", "tag", image.Id, target.FinalReference], ct, probeEnvironment);
            await EnsureDesktopAsync(target, ct);
            if ((await client.InspectAsync(target.Desktop.Identity.Context, target.FinalReference, ct)).Id != image.Id)
                throw new IOException("Итоговый локальный тег не подтверждён.");
            await store.ReplaceTagBindingsAsync(target.Desktop, target.FinalReference, image with { Reference = target.FinalReference }, target.OldFinalImageId, ct);
            await RemoveReplacedLocalImageAsync(target, target.OldFinalImageId, image.Id);
            return new(true, false, "Локальный образ готов; настройки запуска сохранены.");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or TimeoutException)
        { return new(false, changed, error.Message); }
    }

    internal async Task RemoveReplacedLocalImageAsync(LocalBuildTarget target, string? oldImageId, string newImageId)
    {
        if (string.IsNullOrWhiteSpace(oldImageId) || oldImageId == newImageId) return;
        if (store.ProtectedBindings(includeSelections: true, includeRollback: false).Any(binding =>
            binding.EngineId == target.Desktop.EngineId &&
            binding.Image.Endpoint == target.Desktop.Identity.Endpoint &&
            binding.Image.Id == oldImageId))
            return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var count = await new DockerRuntime(executable, probeEnvironment).ProbeAsync(target.Owner,
                ["--context", target.Desktop.Identity.Context, "image", "inspect", oldImageId, "--format", DockerRuntime.RepoTagsCountFormat], timeout.Token);
            if (count.Trim() != "0") return;
            var environment = DockerRuntime.CreateHostEnvironment(target.Owner.Environment);
            if (probeEnvironment is not null) foreach (var pair in probeEnvironment) environment[pair.Key] = pair.Value;
            var command = new OperationSnapshot(Guid.NewGuid(), target.Owner.Project, OperationKind.DockerBuild, executable,
                ["--context", target.Desktop.Identity.Context, "image", "rm", "--no-prune", oldImageId], target.Owner.WorkingDirectory, environment, [], target.Owner.SensitiveValues,
                dockerEndpoint: target.Desktop.Identity.Endpoint, dockerContext: target.Desktop.Identity.Context);
            var child = await new CliClient().StartAsync(command, timeout.Token).ConfigureAwait(false);
            var exit = -1;
            try
            {
                await foreach (var _ in child.Output.ReadAllAsync(timeout.Token).ConfigureAwait(false)) { }
                exit = await child.Completion.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                if (!child.Completion.IsCompleted)
                {
                    await child.SendCancelAsync().ConfigureAwait(false);
                    try { await child.Completion.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
                    catch (TimeoutException) { }
                }
            }
            if (exit != 0 || child.DockerOutcomeUncertain) return;
            await store.ClearDeletedImageAsync(target.Desktop,
                new DockerImage(oldImageId, oldImageId, 0, target.Desktop.Identity.Context, target.Desktop.Identity.Endpoint, target.Desktop.Identity.Fingerprint),
                CancellationToken.None, imageIdRemoved: true);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
        { }
    }
    private readonly LocalImageSettingsStore store;
    private readonly OperationRegistry registry;
    private readonly string executable;
    private readonly SaveCoordinator saver;
    private readonly IReadOnlyDictionary<string,string>? probeEnvironment;

    public LocalImageApplication(LocalImageSettingsStore store, OperationRegistry registry, string dockerExecutable,
        SaveCoordinator? saver = null, IReadOnlyDictionary<string,string>? probeEnvironment = null)
    {
        this.store = store; this.registry = registry; executable = dockerExecutable;
        this.saver = saver ?? new SaveCoordinator(); this.probeEnvironment = probeEnvironment;
    }

    public async Task<LocalApplyResult> ApplyAsync(LocalBuildTarget target, LocalImageBuildResult built,
        DocumentSet documents, EnvironmentWorkspace environment, CancellationToken ct)
    {
        LocalApplyCheckpoint? pending = null;
        var profilePrepared = false;
        string? preparedJournal = null;
        var original = documents.Get(documents.ConfigurationPath).OriginalBytes;
        try
        {
            if (!built.Verified || built.Uncertain || built.Candidate is not { } candidate || built.FinalReference != target.FinalReference ||
                LocalProjectKey.From(documents).Canonical() != target.Project.Canonical()) throw new IOException("Кандидат образа не подтверждён для этого проекта.");
            var preferences = store.Read(target.Project) ?? throw new IOException("Не найдены локальные настройки состава образа.");
            if (preferences.PendingApply is not null) throw new IOException("Предыдущее применение образа не завершено.");
            if (store.HasPendingTargetConflict(target.Desktop, target.FinalReference, target.Owner.Id))
                throw new IOException("Итоговый тег уже изменяется другой операцией. Завершите её перед продолжением.");
            if ((target.ProjectSelection?preferences.WorkingImage:preferences.Bindings.SingleOrDefault(value => value.Profile == target.Profile)) != target.OriginalBinding)
                throw new IOException("Привязка профиля изменена во время сборки. Кандидат сохранён отдельно.");
            await EnsureDesktopAsync(target, ct);
            if (!await ReadinessService.FilesMatchAsync(target.Owner, ct)) throw new IOException("Настройки проекта изменились во время сборки. Кандидат сохранён отдельно.");
            var client = new DockerClient(executable, target.Owner, probeEnvironment);
            if ((await client.FindTagAsync(target.Desktop.Identity.Context, target.FinalReference, ct))?.Id != target.OldFinalImageId)
                throw new IOException("Рабочий тег изменён другим клиентом. Кандидат сохранён отдельно.");
            if ((await client.InspectAsync(target.Desktop.Identity.Context, candidate.Reference, ct)).Id != candidate.Id)
                throw new IOException("Кандидат образа изменился после проверки.");
            if(!target.ProjectSelection){PrepareProfile(documents, target.Profile, candidate with { Reference = target.FinalReference });profilePrepared = true;}
            // Keep the logical reservation; release only our OS read handle for the file we are about to replace.
            registry.ReleaseTemporaryInputLeases(target.Owner.Id, [documents.ConfigurationPath]);
            string? journal = null;
            var file = documents.Get(documents.ConfigurationPath);
            if (!target.ProjectSelection && file.IsDirty)
                journal = await saver.PrepareOnlyAsync(documents, OtherLockedPaths(target.Owner.Id), new HashSet<string> { file.Path }, ct);
            preparedJournal = journal;
            var desired = new LocalImageBinding(target.ProjectSelection?null:target.Profile, candidate with { Reference = target.FinalReference }, target.Desktop.EngineId);
            pending = new(target.Owner.Id, target.Project, target.Profile, target.Desktop, target.FinalReference, LocalApplyPhase.Prepared,
                candidate, target.OldFinalImageId, preferences.Bindings.SingleOrDefault(value => value.Profile == target.Profile), desired,
                target.Owner.FileHashes, target.Owner.ResourceKeys, journal) { DesiredConfigurationHash = target.ProjectSelection?await ReadinessService.HashAsync(file.Path,ct):ConfigurationDocument.Hash(file.EncodeDraft()),
                    ProjectSelection=target.ProjectSelection,PreviousWorkingImage=preferences.WorkingImage,PreviousProjectImage=preferences.PreviousImage };
            await StoreCheckpointAsync(pending, ct);
            var component = registry.Active.Single(record => record.Id == target.Owner.Id).ComponentBuild!;
            registry.RecordComponentCheckpoint(target.Owner.Id, component with { Phase = ComponentBuildPhase.Promoting });
            await LocalDockerCommand.RunAsync(executable, registry, target.Owner, target.Desktop,
                ["image", "tag", candidate.Id, target.FinalReference], ct, probeEnvironment);
            await EnsureDesktopAsync(target, ct);
            if ((await client.InspectAsync(target.Desktop.Identity.Context, target.FinalReference, ct)).Id != candidate.Id)
                throw new IOException("Новый рабочий тег не подтверждён.");
            pending = pending with { Phase = LocalApplyPhase.Promoted }; await StoreCheckpointAsync(pending, ct);
            if (journal is not null)
            {
                var saved = await saver.WritePreparedAsync(documents, ct);
                if (!saved.Success) throw new IOException(string.Join("; ", saved.Diagnostics));
            }
            pending = pending with { Phase = LocalApplyPhase.ProfileWritten }; await StoreCheckpointAsync(pending, ct);
            var latest = store.Read(target.Project)!;
            pending = pending with { Phase = LocalApplyPhase.Committed };
            var nextPrevious = NextPreviousImage(target.Desktop, preferences.WorkingImage, preferences.PreviousImage, target.FinalReference, target.OldFinalImageId, candidate.Id);
            await store.SaveAsync(target.Project, target.ProjectSelection
                ? latest with{WorkingImage=desired,PreviousImage=nextPrevious,PendingApply=pending}
                : latest with { Bindings = latest.Bindings.Where(value => value.Profile != target.Profile).Append(desired).ToArray(), PendingApply = pending }, ct);
            if (journal is not null) await saver.CompletePreparedAsync(documents, ct);
            await store.ReplaceTagBindingsAsync(target.Desktop, target.FinalReference, candidate with { Reference = target.FinalReference }, target.OldFinalImageId, ct, activeProject: target.Project);
            await store.SaveAsync(target.Project, store.Read(target.Project)! with { PendingApply = null }, ct);
            registry.RecordComponentCheckpoint(target.Owner.Id, component with { Phase = ComponentBuildPhase.Promoted });
            await RemoveReplacedLocalImageAsync(target, target.OldFinalImageId, candidate.Id);
            return new(true, false, "Образ проверен и выбран для локального запуска.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or OperationCanceledException or TimeoutException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException)
        {
            if (pending is null)
            {
                if (profilePrepared && preparedJournal is not null && documents.RecoveryPath == preparedJournal)
                {
                    var restored = await saver.RestoreAsync(documents, OtherLockedPaths(target.Owner.Id), CancellationToken.None);
                    if (!restored.Success) return new(false, true, "Не удалось подтвердить восстановление профиля.");
                }
                else if (profilePrepared && documents.Get(documents.ConfigurationPath).IsDirty &&
                    RecoveryJournal.Hash(await DocumentSet.ReadBytesAsync(documents.ConfigurationPath, CancellationToken.None)) == RecoveryJournal.Hash(original))
                    documents.SetDraft(documents.ConfigurationPath, documents.Get(documents.ConfigurationPath).OriginalText);
                return new(false, false, error is OperationCanceledException ? "Применение отменено; кандидат сохранён отдельно." : error.Message);
            }
            if (pending.Phase == LocalApplyPhase.Committed) return new(false, true, "Применение требует итоговой сверки после сохранения: " + error.Message);
            if (error is OperationCanceledException or TimeoutException or LocalDockerCommandException { Uncertain: true })
                return new(false, true, "Ответ Docker при применении потерян. Выполните сверку состояния; блокировка сохранена.");
            try
            {
                using var recovery = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                await RestoreAsync(target, pending, documents, recovery.Token);
                return new(false, false, "Образ собран, но не применён. Прежний образ и профиль восстановлены. " + error.Message);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException or TimeoutException)
            { return new(false, true, "Исход применения неизвестен. Блокировка сохранена: " + failure.Message); }
        }
    }

    private HashSet<string> OtherLockedPaths(Guid id) => registry.Active.Where(record => record.Id != id)
        .SelectMany(record => record.LockedPaths).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public async Task<LocalApplyResult> ReconcileAsync(LocalProjectKey key, DocumentSet documents, CancellationToken ct)
    {
        var pending = store.Read(key)?.PendingApply;
        if (pending is null) return new(false, false, "Незавершённых применений образа нет.");
        try
        {
            if (pending.Project.Canonical() != LocalProjectKey.From(documents).Canonical()) throw new IOException("Откройте исходную конфигурацию операции.");
            registry.Refresh();
            var record = registry.Active.SingleOrDefault(value => value.Id == pending.OperationId) ?? throw new IOException("Не найдена блокировка исходной операции. Требуется ручная проверка.");
            if (record.Project.Id != key.ProjectId || record.ComponentBuild is not { } component || component.TargetReference != pending.FinalReference ||
                component.CandidateReference != pending.Candidate.Reference || component.CandidateId != pending.Candidate.Id)
                throw new IOException("Сведения исходной сборки не совпадают с записью применения.");
            if (record.ProcessId is not null && await OperationRecovery.InspectAsync(record) != ProcessObservation.Exited)
                throw new IOException("Процесс операции ещё выполняется либо его завершение не подтверждено.");
            var host = DockerRuntime.CreateHostEnvironment(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(pair => (string)pair.Key, pair => (string)pair.Value!, StringComparer.OrdinalIgnoreCase));
            if (probeEnvironment is not null) foreach (var pair in probeEnvironment) host[pair.Key] = pair.Value;
            var owner = new OperationSnapshot(record.Id, record.Project, OperationKind.DockerBuild, executable, [], record.WorkingDirectory,
                host, record.LockedPaths, registry.ReadSensitiveValues(record.Id), pending.OriginalFileHashes,
                dockerImageReference: pending.Candidate.Reference, resourceKeys: pending.ResourceKeys,
                dockerEndpoint: pending.Desktop.Identity.Endpoint, dockerContext: pending.Desktop.Identity.Context);
            var target = new LocalBuildTarget(key, pending.Profile, pending.Desktop, owner, pending.FinalReference, pending.OldFinalImageId);
            await EnsureDesktopAsync(target, ct);
            if (pending.ConfigurationRecoveryPath is { } path && File.Exists(path))
            {
                if (Path.GetFullPath(path) != Path.GetFullPath(RecoveryJournal.PathFor(documents, saver.BackupRoot)))
                    throw new IOException("Журнал профиля не соответствует конфигурации.");
                if (documents.RecoveryPath is null)
                {
                    if (documents.IsDirty) throw new IOException("Перед сверкой сохраните или отмените текущие черновики.");
                    await RecoveryJournal.LoadAsync(documents, saver.BackupRoot, ct);
                }
                if (documents.RecoveryPath != path || documents.Recovery is null) throw new IOException("Не удалось прочитать журнал профиля.");
            }
            var client = new DockerClient(executable, owner, probeEnvironment);
            if (pending.Phase == LocalApplyPhase.Committed)
            {
                var current = await client.FindTagAsync(pending.Desktop.Identity.Context, pending.FinalReference, ct);
                var stored=store.Read(key)!;
                var binding = pending.ProjectSelection?stored.WorkingImage:stored.Bindings.SingleOrDefault(value => value.Profile == pending.Profile);
                var expectedPrevious = NextPreviousImage(pending.Desktop, pending.PreviousWorkingImage, pending.PreviousProjectImage, pending.FinalReference, pending.OldFinalImageId, pending.Candidate.Id);
                if (current?.Id != pending.Candidate.Id || binding != pending.DesiredBinding ||
                    pending.ProjectSelection && stored.PreviousImage != expectedPrevious ||
                    await ReadinessService.HashAsync(documents.ConfigurationPath, ct) != pending.DesiredConfigurationHash)
                    throw new IOException("Сохранённые тег, профиль или ID изменились. Автоматическая сверка остановлена.");
                if (!pending.ProjectSelection && pending.ConfigurationRecoveryPath is not null && documents.RecoveryPath==pending.ConfigurationRecoveryPath && documents.Recovery is not null)
                    await saver.CompletePreparedAsync(documents, ct);
                await store.ReplaceTagBindingsAsync(pending.Desktop, pending.FinalReference, pending.Candidate with { Reference = pending.FinalReference }, pending.OldFinalImageId, ct, activeProject: key);
                await store.SaveAsync(key, store.Read(key)! with { PendingApply = null }, ct);
                registry.RecordDockerImage(owner.Id, pending.DesiredBinding.Image);
                registry.RecordComponentCheckpoint(owner.Id, component with { Phase = ComponentBuildPhase.Promoted });
                registry.FinishComponentOperation(owner.Id, 0, false);
                await RemoveReplacedLocalImageAsync(target, pending.OldFinalImageId, pending.Candidate.Id);
                return new(true, false, "Образ и профиль подтверждены после перезапуска.");
            }
            await RestoreAsync(target, pending, documents, ct);
            registry.FinishComponentOperation(owner.Id, 1, false);
            return new(false, false, "Прежний образ и профиль восстановлены. Проверенный кандидат сохранён отдельно.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or OperationCanceledException or TimeoutException or System.Text.Json.JsonException)
        { return new(false, true, "Исход применения неизвестен; блокировка сохранена. " + error.Message); }
    }

    private async Task EnsureDesktopAsync(LocalBuildTarget target, CancellationToken ct)
    {
        var current = await new LocalDesktop(executable, registry, probeEnvironment).ProbeAsync(target.Owner, ct);
        if (current.Identity != target.Desktop.Identity || current.EngineId != target.Desktop.EngineId)
            throw new IOException("Docker Desktop Engine изменился. Применение остановлено.");
    }

    private async Task StoreCheckpointAsync(LocalApplyCheckpoint checkpoint, CancellationToken ct)
    {
        var preferences = store.Read(checkpoint.Project) ?? throw new IOException("Настройки проекта удалены.");
        if (preferences.PendingApply is { } existing && existing.OperationId != checkpoint.OperationId)
            throw new IOException("Другая операция уже изменяет образ проекта.");
        if(checkpoint.ProjectSelection && (preferences.WorkingImage!=checkpoint.PreviousWorkingImage||preferences.PreviousImage!=checkpoint.PreviousProjectImage))
            throw new IOException("Выбор рабочего или предыдущего образа изменён извне.");
        await store.SaveAsync(checkpoint.Project, preferences with { PendingApply = checkpoint }, ct);
    }

    private async Task RestoreAsync(LocalBuildTarget target, LocalApplyCheckpoint checkpoint, DocumentSet documents, CancellationToken ct)
    {
        await EnsureDesktopAsync(target, ct);
        if (!checkpoint.ProjectSelection && documents.Recovery is not null && (checkpoint.ConfigurationRecoveryPath is null ||
            !string.Equals(documents.RecoveryPath, checkpoint.ConfigurationRecoveryPath, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Открыт другой журнал восстановления. Автоматический откат остановлен.");
        var needsProfileRestore = checkpoint.ConfigurationRecoveryPath is not null && documents.Recovery is not null;
        if (checkpoint.ConfigurationRecoveryPath is not null && !needsProfileRestore)
        {
            // A previous version may have archived the journal before persisting rollback completion.
            // Only accept that window when every original file is already restored and no draft exists.
            if (checkpoint.Phase != LocalApplyPhase.RollingBack || documents.IsDirty || documents.HasUnresolvedWrites ||
                !await ReadinessService.FilesMatchAsync(target.Owner, ct))
                throw new IOException("Журнал восстановления профиля недоступен.");
        }
        if (needsProfileRestore)
        {
            if (documents.Recovery is not { } packet) throw new IOException("Журнал восстановления профиля недоступен.");
            foreach (var entry in packet.Files)
            {
                var hash = RecoveryJournal.Hash(await DocumentSet.ReadBytesAsync(entry.Path, ct));
                if (hash != RecoveryJournal.Hash(entry.Before) && hash != RecoveryJournal.Hash(entry.Desired))
                    throw new IOException("Профиль изменён вне операции. Восстановление остановлено.");
            }
        }
        var preferences=store.Read(target.Project)!;
        var currentBinding = checkpoint.ProjectSelection?preferences.WorkingImage:preferences.Bindings.SingleOrDefault(binding => binding.Profile == checkpoint.Profile);
        var expectedCommittedPrevious = NextPreviousImage(checkpoint.Desktop, checkpoint.PreviousWorkingImage, checkpoint.PreviousProjectImage, checkpoint.FinalReference, checkpoint.OldFinalImageId, checkpoint.Candidate.Id);
        if(checkpoint.ProjectSelection && preferences.PreviousImage!=checkpoint.PreviousProjectImage && preferences.PreviousImage!=expectedCommittedPrevious)
            throw new IOException("Предыдущий рабочий образ изменён извне; восстановление остановлено.");
        if (currentBinding != (checkpoint.ProjectSelection?checkpoint.PreviousWorkingImage:checkpoint.PreviousBinding) && currentBinding != checkpoint.DesiredBinding)
            throw new IOException("Привязка образа изменена вне операции; восстановление остановлено.");
        var client = new DockerClient(executable, target.Owner, probeEnvironment);
        var current = await client.FindTagAsync(target.Desktop.Identity.Context, target.FinalReference, ct);
        if (current?.Id != checkpoint.OldFinalImageId && current?.Id != checkpoint.Candidate.Id)
            throw new IOException("Рабочий тег изменён вне операции; восстановление не выполнялось.");
        checkpoint = checkpoint with { Phase = LocalApplyPhase.RollingBack }; await StoreCheckpointAsync(checkpoint, ct);
        if (current?.Id != checkpoint.OldFinalImageId)
            await LocalDockerCommand.RunAsync(executable, registry, target.Owner, target.Desktop,
                checkpoint.OldFinalImageId is { } old ? ["image", "tag", old, target.FinalReference] : ["image", "rm", target.FinalReference], ct, probeEnvironment);
        if ((await client.FindTagAsync(target.Desktop.Identity.Context, target.FinalReference, ct))?.Id != checkpoint.OldFinalImageId)
            throw new IOException("Прежний рабочий тег не подтверждён.");
        if (needsProfileRestore)
        {
            var result = await saver.RestoreAsync(documents, OtherLockedPaths(target.Owner.Id), ct);
            if (!result.Success) throw new IOException(string.Join("; ", result.Diagnostics));
            var file = documents.Get(documents.ConfigurationPath);
            if (ConfigurationDocument.Hash(file.EncodeDraft()) == checkpoint.DesiredConfigurationHash)
                documents.SetDraft(file.Path, file.OriginalText);
        }
        var latest = store.Read(target.Project)!;
        if (latest.PendingApply?.OperationId != checkpoint.OperationId) throw new IOException("Запись применения изменена извне.");
        var bindings = latest.Bindings.Where(binding => binding.Profile != checkpoint.Profile).ToList();
        if (checkpoint.PreviousBinding is { } previous) bindings.Add(previous);
        await store.SaveAsync(target.Project, checkpoint.ProjectSelection
            ?latest with{WorkingImage=checkpoint.PreviousWorkingImage,PreviousImage=checkpoint.PreviousProjectImage,PendingApply=null}
            : latest with { Bindings = bindings, PendingApply = null }, ct);
    }
    internal static LocalImageBinding? RollbackImage(LocalImageBinding? binding)=>binding is null?null:binding with{Profile=null,Image=binding.Image with{Reference=binding.Image.Id}};

    internal static LocalImageBinding? NextPreviousImage(LocalDesktopInfo desktop, LocalImageBinding? currentWorking,
        LocalImageBinding? currentPrevious, string finalReference, string? oldFinalImageId, string newImageId)
    {
        var targetKey = DockerResourceIdentity.Key("local", finalReference);
        var sameTag = currentWorking is not null &&
            currentWorking.EngineId == desktop.EngineId &&
            currentWorking.Image.Endpoint == desktop.Identity.Endpoint &&
            DockerResourceIdentity.Key("local", currentWorking.Image.Reference) == targetKey;
        if (!sameTag) return RollbackImage(currentWorking);
        if (currentPrevious is null) return null;
        if (oldFinalImageId != newImageId &&
            currentPrevious.EngineId == desktop.EngineId &&
            currentPrevious.Image.Endpoint == desktop.Identity.Endpoint &&
            (DockerResourceIdentity.Key("local", currentPrevious.Image.Reference) == targetKey ||
                oldFinalImageId is not null && currentPrevious.Image.Id == oldFinalImageId))
            return null;
        return currentPrevious;
    }

    internal static void PrepareProfile(DocumentSet documents, string? profile, DockerImage image)
    {
        var document = documents.Get(documents.ConfigurationPath);
        if (document.IsDirty || document.IsReadOnly || !document.IsSyntaxValid || document.HasExternalChange || documents.HasUnresolvedWrites)
            throw new InvalidOperationException("Образ собран; профиль не изменён: сохраните или сравните изменения конфигурации.");
        var form = new ConfigurationForm(documents, document.Path, "orchestrator");
        var profiles = form.ReadValue(["profiles"]) as JsonObject;
        if (profile == "Основной" && profiles is null) profile = null;
        if (profile is not null && profiles?[profile] is not JsonObject)
            throw new InvalidOperationException("Образ собран; исходный профиль запуска больше не существует.");
        string[] ownPath = profile is null ? ["executor"] : ["profiles", profile, "executor"];
        var own = form.ReadValue(ownPath) as JsonObject;
        var effective = own ?? form.ReadValue(["executor"]) as JsonObject;
        if (effective?["type"]?.GetValue<string>() != "docker")
            throw new InvalidOperationException("Образ собран; выбранный профиль использует нативный запуск. Настройки профиля не изменены.");
        ComponentImageRecipe.ValidateReference(image.Reference);
        if (own is null)
        {
            var replacement = (JsonObject)effective.DeepClone();
            replacement["image"] = image.Reference;
            documents.SetYamlValue(document.Path, ownPath, replacement);
        }
        else documents.SetYamlValue(document.Path, [.. ownPath, "image"], image.Reference);
        if (document.NeedsDiffApproval) documents.ApproveRewrite(document.Path, document.DraftHash);
    }
}
