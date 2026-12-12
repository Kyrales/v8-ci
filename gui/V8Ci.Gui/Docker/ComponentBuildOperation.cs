using System.IO;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed class ComponentBuildOperation(string executable, OperationRegistry registry,
    IReadOnlyDictionary<string, string>? probeEnvironment = null, string? storageRoot = null,
    Func<string, string, string>? designerLocator = null) : IDisposable
{
    private CancellationTokenSource? cancellation;
    private CliInvocation? child;
    private DockerOperation? buildOperation;
    public bool IsBusy { get; private set; }
    public Guid? ActiveOperationId { get; private set; }
    public string? WorkspaceDirectory { get; private set; }
    public string? Error { get; private set; }
    public string Status { get; private set; } = "Не проверено";
    public Task<DockerOperationResult>? Observation { get; private set; }
    public event Action? Changed;
    public event Action<CliOutput>? Output;

    public Task<DockerOperationResult> BuildAsync(OperationSnapshot owner, DockerBuildSettings settings, CancellationToken ct)
    {
        if (IsBusy) throw new InvalidOperationException("Дождитесь завершения операции Docker.");
        IsBusy = true; Error = null; Changed?.Invoke();
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Observation = ExecuteAsync(owner, settings, cancellation.Token); return Observation;
    }

    private async Task<DockerOperationResult> ExecuteAsync(OperationSnapshot owner, DockerBuildSettings settings, CancellationToken ct)
    {
        var id = Guid.NewGuid(); var candidate = "v8-ci-component-build:" + id.ToString("N");
        var aliases = settings.RequiresEdt
            ? new[] { "v8-ci-component-platform:" + id.ToString("N"), "v8-ci-component-edt:" + id.ToString("N") }
            : new[] { "v8-ci-component-platform:" + id.ToString("N") };
        var references = settings.RequiresEdt ? new[] { settings.ComponentPlatformImage, settings.ComponentEdtImage } : new[] { settings.ComponentPlatformImage };
        var versions = settings.RequiresEdt ? new[] { settings.OnecVersion, settings.EdtVersion } : new[] { settings.OnecVersion };
        var secrets = owner.SensitiveValues.Concat(settings.BuildSensitiveValues).Where(value => value.Length != 0).Distinct(StringComparer.Ordinal).ToArray();
        OperationSnapshot? reservation = null; ComponentBuildCheckpoint? checkpoint = null; DockerClient? client = null;
        DockerContextIdentity? expected = null; var reserved = false; var uncertain = false; DockerImage? resultImage = null;
        IDisposable? workspaceCleanup = null;
        void Stage(string text) { Status = text; Output?.Invoke(new(CliOutputStream.StandardOutput, text)); Changed?.Invoke(); }
        void Save(ComponentBuildCheckpoint value) { registry.RecordComponentCheckpoint(id, value); checkpoint = value; }
        async Task EnsureContext(CancellationToken token)
        { if (expected != await client!.InspectContextAsync(settings.Context, token)) throw new IOException("Docker context изменился во время сборки."); }
        async Task Run(IReadOnlyList<string> args, string label, CancellationToken token, TimeSpan? timeout = null)
        {
            Stage(label); await EnsureContext(token);
            var environment = DockerRuntime.CreateHostEnvironment(reservation!.Environment);
            if (probeEnvironment is not null) foreach (var pair in probeEnvironment) environment[pair.Key] = pair.Value;
            var snapshot = new OperationSnapshot(id, owner.Project, OperationKind.DockerBuild, executable,
                new[] { "--context", settings.Context }.Concat(args).ToArray(), owner.WorkingDirectory, environment, [], secrets,
                dockerEndpoint: expected!.Endpoint, dockerContext: settings.Context);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(timeout ?? TimeSpan.FromMinutes(10));
            var attached = false;
            try
            {
                child = await new CliClient().StartAsync(snapshot, deadline.Token); registry.AttachComponentProcess(id, snapshot, child.Identity); attached = true;
                await foreach (var line in child.Output.ReadAllAsync(deadline.Token)) Output?.Invoke(line);
                var exit = await child.Completion.WaitAsync(deadline.Token);
                if (exit != 0)
                {
                    // An exited --rm container reports a terminal runtime error. Tag/pull mutations need reconciliation.
                    if (args[0] != "run") uncertain = true;
                    throw new IOException(label + ": код выхода " + exit + ".");
                }
                await EnsureContext(deadline.Token);
            }
            catch
            {
                if (child is { Completion.IsCompleted: false } running)
                { uncertain = true; await running.SendCancelAsync(); await running.Completion.WaitAsync(TimeSpan.FromSeconds(10)); }
                else if (child?.DockerOutcomeUncertain == true) uncertain = true;
                throw;
            }
            finally
            {
                if (attached && child?.Completion.IsCompletedSuccessfully == true) registry.ObserveComponentProcessExit(id, child);
                if (child?.Completion.IsCompleted == true) child = null;
            }
        }
        async Task Runtime(string image, string script, string label, bool entrypoint, CancellationToken token)
        {
            var name = "v8-ci-component-" + id.ToString("N") + "-" + Guid.NewGuid().ToString("N")[..8];
            Save(checkpoint! with { RuntimeContainerName = name });
            var args = new List<string> { "run", "--rm", "--pull", "never", "--name", name, "--label", "v8-ci.component-operation=" + id,
                "--network", "none", "--read-only", "--tmpfs", "/tmp:rw", "--tmpfs", "/opt/1cv8/conf:rw", "--tmpfs", "/v8-ci-run:rw" };
            if (!entrypoint) args.AddRange(["--entrypoint", "/bin/sh"]);
            args.Add(image); if (entrypoint) args.Add("/bin/bash"); args.AddRange(["-c", script]);
            await Run(args, label, token, TimeSpan.FromMinutes(5));
            Save(checkpoint! with { RuntimeContainerName = null });
        }
        async Task AssertAlias(string alias, string imageId, CancellationToken token)
        {
            var image = await client!.FindTagAsync(settings.Context, alias, token);
            if (image?.Id != imageId || image.Endpoint != expected!.Endpoint || image.ContextFingerprint != expected.Fingerprint)
                throw new IOException("Компонентный тег изменился: " + alias);
        }
        async Task RemoveTag(string reference, string imageId, CancellationToken token)
        {
            await EnsureContext(token); var image = await client!.FindTagAsync(settings.Context, reference, token);
            if (image is null) return;
            if (image.Id != imageId) throw new IOException("Временный тег изменён другим клиентом; он сохранён для проверки.");
            await Run(["image", "rm", reference], "Удаление временного тега", token, TimeSpan.FromSeconds(30));
        }
        async Task Rollback(CancellationToken token)
        {
            await EnsureContext(token); var current = await client!.FindTagAsync(settings.Context, checkpoint!.TargetReference, token);
            if (current?.Id == checkpoint.OldTargetId) return;
            if (current?.Id != checkpoint.CandidateId) throw new IOException("Итоговый тег изменён другим клиентом; автоматический откат остановлен.");
            Save(checkpoint with { Phase = ComponentBuildPhase.RollingBack });
            if (checkpoint.OldTargetId is { } previous) await Run(["image", "tag", previous, checkpoint.TargetReference], "Восстановление прежнего образа", token, TimeSpan.FromSeconds(30));
            else await Run(["image", "rm", checkpoint.TargetReference], "Удаление неприменённого итогового тега", token, TimeSpan.FromSeconds(30));
            if ((await client.FindTagAsync(settings.Context, checkpoint.TargetReference, token))?.Id != checkpoint.OldTargetId)
                throw new IOException("Прежний итоговый тег не подтверждён после отката.");
        }
        try
        {
            var target = new RecipeBuilder().Reference(settings);
            _ = new ComponentImageRecipe().Generate(settings, settings.ComponentPlatformImage, settings.ComponentEdtImage);
            var source = Path.GetFullPath(settings.SeedPath, owner.Project.RepositoryPath);
            if (Directory.Exists(source)) source = Path.Combine(source, "1Cv8.1CD");
            SeedPreparation.RequireRegular(source);
            if (!Path.GetFileName(source).Equals("1Cv8.1CD", StringComparison.OrdinalIgnoreCase) && !(settings.SeedMode == "server" && source.EndsWith(".dt", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Выберите 1Cv8.1CD, каталог файловой ИБ или готовую выгрузку .dt для серверного режима.");
            if (new FileInfo(source).Length is <= 0 or > SeedPreparation.MaximumBytes) throw new IOException("Исходная база должна быть непустой и не превышать 16 GiB.");
            client = new DockerClient(executable, owner, probeEnvironment);
            expected = await client.InspectContextAsync(settings.Context, ct);
            var oldTarget = await client.FindTagAsync(settings.Context, target, ct);
            WorkspaceDirectory = ComponentImageRecipe.CreateWorkspace(storageRoot);
            workspaceCleanup = Storage.TemporaryCleanup.Track(WorkspaceDirectory, ProjectFiles.ProjectFileCleanup.Directory,
                "1. Рабочий каталог сборки Docker удаляется после подтверждённого завершения; при неизвестном результате сохраняется для проверки");
            var hashes = owner.FileHashes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                hashes[source] = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(input, ct));
            reservation = new(id, owner.Project, OperationKind.DockerBuild, executable, [], owner.WorkingDirectory, owner.Environment,
                owner.LockedPaths.Append(source).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), secrets, hashes,
                dockerImageReference: candidate, resourceKeys: aliases.Concat([candidate, target]).Concat(references)
                    .Select(reference => DockerResourceIdentity.Key(expected.Endpoint, reference)).ToArray(), dockerEndpoint: expected.Endpoint, dockerContext: settings.Context);
            await registry.ReserveAsync(reservation, ct); reserved = true; ActiveOperationId = id; Changed?.Invoke();
            Save(new(WorkspaceDirectory, candidate, target, oldTarget?.Id, null, ComponentBuildPhase.Preparing, aliases) { ContextFingerprint = expected.Fingerprint });
            for (var index = 0; index < references.Length; index++)
            {
                var reference = references[index];
                var missing = (reference.Contains('@') ? await client.FindDigestAsync(settings.Context, reference, ct) : await client.FindTagAsync(settings.Context, reference, ct)) is null;
                if (settings.PullBase || missing) await Run(["image", "pull", reference], index == 0 ? "Получение образа платформы 1С" : "Получение образа EDT", ct);
                Stage(index == 0 ? "Проверка платформы 1С" : "Проверка EDT");
                var image = await client.InspectComponentAsync(settings.Context, reference, versions[index], index == 1, ct);
                var ids = checkpoint!.ComponentImageIds.ToDictionary(pair => pair.Key, pair => pair.Value); ids[aliases[index]] = image.Id;
                Save(checkpoint with { ComponentImageIds = ids });
                await Run(["image", "tag", image.Id, aliases[index]], "Фиксация компонентного образа", ct, TimeSpan.FromSeconds(30));
                await AssertAlias(aliases[index], image.Id, ct);
                var script = index == 0 ? "test -x /opt/1cv8/x86_64/" + versions[index] + "/1cv8" :
                    "test -x /opt/1C/1CE/components/1cedt/1cedt && grep -Fx 'product.version=" + versions[index] + "' /opt/1C/1CE/components/1cedt/configuration/config.ini";
                if (!settings.RequiresEdt) script += " && test ! -d /opt/1C/1CE";
                await Runtime(image.Id, script, "Проверка содержимого компонента", false, ct);
            }
            Stage("Подготовка исходной базы");
            var seed = await new SeedPreparation(registry, line => Output?.Invoke(line), designerLocator).PrepareAsync(reservation, settings, WorkspaceDirectory, ct, id);
            await registry.AddComponentInputLeasesAsync(id, seed.SourceHashes, ct);
            var context = await new ComponentImageRecipe().PrepareContextAsync(settings, aliases[0], settings.RequiresEdt ? aliases[1] : "", seed, WorkspaceDirectory, ct);
            Save(checkpoint! with { Phase = ComponentBuildPhase.Building });
            buildOperation = new(executable, registry, probeEnvironment); buildOperation.Output += line => Output?.Invoke(line);
            var finalized = false;
            var result = await buildOperation.BuildReservedAsync(reservation, settings.Context,
                new(candidate, context, Path.Combine(context, "Dockerfile"), settings.NoCache, false, BuildArguments: ComponentImageRecipe.BuildArguments(settings)),
                async (image, token) =>
                {
                    finalized = true;
                    try
                    {
                        Save(checkpoint! with { CandidateId = image.Id, Phase = ComponentBuildPhase.Checking });
                        foreach (var pair in checkpoint!.ComponentImageIds) await AssertAlias(pair.Key, pair.Value, token);
                        await Runtime(image.Id, "v8-runner --version && test -S /tmp/.X11-unix/X99 && grep -Fx 'DisableUnsafeActionProtection=.*' /opt/1cv8/conf/conf.cfg && test -s /opt/1cv8/conf/logcfg.xml && test -s /opt/onec-ci/base-ib/" + (settings.SeedMode == "server" ? "base.dt" : "1Cv8.1CD"), "Проверка собранного образа", true, token);
                        await EnsureContext(token);
                        if ((await client.FindTagAsync(settings.Context, target, token))?.Id != checkpoint.OldTargetId)
                            throw new IOException("Итоговый тег изменён другим клиентом. Пересборка не применена.");
                        Save(checkpoint with { Phase = ComponentBuildPhase.Promoting });
                        await Run(["image", "tag", image.Id, target], "Применение проверенного образа", token, TimeSpan.FromSeconds(30));
                        var promoted = await client.InspectAsync(settings.Context, target, token);
                        if (promoted.Id != image.Id || promoted.Endpoint != expected.Endpoint || promoted.ContextFingerprint != expected.Fingerprint) throw new IOException("Итоговый тег не подтверждён.");
                        Save(checkpoint! with { Phase = ComponentBuildPhase.Promoted }); return promoted;
                    }
                    catch (Exception error) { Error = Mask(error.Message, secrets); throw; }
                }, ct);
            if (!result.Succeeded || result.Image is null)
            {
                uncertain |= result.Uncertain && !finalized;
                throw new IOException(Error ?? (!result.Uncertain && result.ExitCode is { } code && code != 0
                    ? "Сборка Docker завершилась с кодом " + code + ". Проверьте журнал Docker."
                    : "Не удалось подтвердить сборку кандидата. Проверьте журнал Docker."));
            }
            resultImage = result.Image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException or TimeoutException or OperationCanceledException or KeyNotFoundException)
        {
            Error ??= error is OperationCanceledException ? "Сборка отменена" : Mask(error.Message, secrets);
            if (!uncertain && checkpoint?.Phase is ComponentBuildPhase.Promoting or ComponentBuildPhase.Promoted or ComponentBuildPhase.RollingBack)
            {
                try { using var recovery = new CancellationTokenSource(TimeSpan.FromMinutes(2)); await Rollback(recovery.Token); uncertain = false; }
                catch (Exception failure) { uncertain = true; Error += " " + Mask(failure.Message, secrets); }
            }
        }
        finally
        {
            try
            {
                if (reserved && checkpoint is not null)
                {
                    if (!uncertain && child is not { Completion.IsCompleted: false })
                    {
                        try
                        {
                            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                            if (checkpoint.CandidateId is { } imageId) await RemoveTag(candidate, imageId, cleanup.Token);
                            foreach (var pair in checkpoint.ComponentImageIds) await RemoveTag(pair.Key, pair.Value, cleanup.Token);
                        }
                        catch (Exception error)
                        {
                            uncertain = true; Error = "Временные теги не удалены: " + Mask(error.Message, secrets);
                            // A failed cleanup must not report an unapplied build while leaving the working tag changed.
                            if (resultImage is not null)
                            {
                                resultImage = null;
                                try
                                {
                                    using var rollback = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                                    await Rollback(rollback.Token);
                                    Error += " Прежний итоговый тег восстановлен; временные файлы сохранены для проверки.";
                                }
                                catch (Exception failure) { Error += " " + Mask(failure.Message, secrets); }
                            }
                        }
                    }
                    else uncertain = true;
                    registry.FinishComponentOperation(id, resultImage is null ? 1 : 0, uncertain);
                }
                else if (reserved) { uncertain = true; registry.Release(id, 1); }
                if (!uncertain && WorkspaceDirectory is { } directory && Directory.Exists(directory))
                {
                    try { await BuildContext.ClearPreparedAsync(directory, registry.GetLockedPaths(), CancellationToken.None); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { Error = (resultImage is null ? "Временный контекст не удалён: " : "Образ проверен, временный контекст не удалён: ") + Mask(error.Message, secrets); }
                }
            }
            finally { workspaceCleanup?.Dispose(); ActiveOperationId = null; cancellation!.Dispose(); cancellation = null; IsBusy = false; Changed?.Invoke(); }
        }
        Status = uncertain ? "Результат операции неизвестен · проверьте Docker" : resultImage is not null ? "Образ собран" : "Сборка не выполнена";
        var summary = "Итог: " + Status;
        if (!uncertain && resultImage is not null) summary += " · " + resultImage.Reference + " · ID: " + resultImage.Id;
        if (Error is not null) summary += " · " + Error;
        Output?.Invoke(new(CliOutputStream.StandardOutput, Mask(summary, secrets)));
        Changed?.Invoke(); return new(reserved ? id : null, resultImage is not null && !uncertain, uncertain, resultImage is null ? 1 : 0, uncertain ? null : resultImage);
    }

    private static string Mask(string text, IReadOnlyList<string> secrets)
    { foreach (var secret in secrets.SelectMany(value => value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).OrderByDescending(value => value.Length)) text = text.Replace(secret, "[скрыто]", StringComparison.Ordinal); return text; }
    public async Task CancelAsync()
    { if (ActiveOperationId is { } id) registry.MarkCancelling(id); cancellation?.Cancel(); if (child is { } running) await running.SendCancelAsync(); if (buildOperation is { } building) await building.CancelAsync(); }
    public async Task WaitForIdleAsync() { if (Observation is { } task) await task; }
    public void Dispose() { buildOperation?.Dispose(); Output = null; Changed = null; }
}
