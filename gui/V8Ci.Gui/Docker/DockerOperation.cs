using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed record DockerOperationResult(Guid? OperationId, bool Succeeded, bool Uncertain, int? ExitCode, DockerImage? Image)
{
    public string? PublishedDigest {get;init;}
    public string? FailureMessage { get; init; }
}

public sealed class DockerOperation(string executable, OperationRegistry registry, IReadOnlyDictionary<string, string>? probeEnvironment = null) : IDisposable
{
    private CancellationTokenSource? cancellation;
    private CliInvocation? invocation;
    public bool IsBusy { get; private set; }
    public Guid? ActiveOperationId { get; private set; }
    public Task<DockerOperationResult>? Observation { get; private set; }
    public event Action? Changed;
    public event Action<CliOutput>? Output;
    public Task<DockerOperationResult> PullAsync(OperationSnapshot owner, string context, string reference, CancellationToken ct)
    {
        if (IsBusy) throw new InvalidOperationException("Дождитесь завершения операции Docker.");
        IsBusy = true; Changed?.Invoke();
        Observation = ExecuteAsync(owner, context, reference, null, ct); return Observation;
    }
    public static bool IsPushReference(string reference) =>
        System.Text.RegularExpressions.Regex.IsMatch(reference,
            @"\A(?:localhost|[a-zA-Z0-9-]+(?:\.[a-zA-Z0-9-]+)+|[a-zA-Z0-9-]+:[0-9]+)(?::[0-9]+)?/[a-z0-9][a-z0-9._/-]*:[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,127}\z");
    public Task<DockerOperationResult> PushAsync(OperationSnapshot owner, string context, string reference, CancellationToken ct,
        string? expectedImageId=null,Guid? buildOperationId=null)
    {
        if (IsBusy) throw new InvalidOperationException("Дождитесь завершения операции Docker.");
        IsBusy = true; Changed?.Invoke();
        Observation = ExecuteAsync(owner, context, reference, null, ct, push: true,expectedImageId:expectedImageId,buildOperationId:buildOperationId); return Observation;
    }
    public Task<DockerOperationResult> BuildAsync(OperationSnapshot owner, string context, DockerBuildRequest request, CancellationToken ct)
    {
        if (IsBusy) throw new InvalidOperationException("Дождитесь завершения операции Docker.");
        IsBusy = true; Changed?.Invoke();
        var frozen = request.Freeze();
        Observation = ExecuteAsync(owner, context, frozen.Reference, frozen, ct); return Observation;
    }
    public Task<DockerOperationResult> BuildReservedAsync(OperationSnapshot owner, string context, DockerBuildRequest request,
        Func<DockerImage, CancellationToken, Task<DockerImage>> finalize, CancellationToken ct)
    {
        if (IsBusy) throw new InvalidOperationException("Дождитесь завершения операции Docker.");
        if (!registry.Active.Any(record => record.Id == owner.Id && record.ComponentBuild is { } checkpoint && checkpoint.CandidateReference == request.Reference &&
            record.DockerContext == context && record.DockerEndpoint == owner.DockerEndpoint))
            throw new IOException("Отсутствует резервирование сборки компонентов.");
        IsBusy = true; Changed?.Invoke(); var frozen = request.Freeze();
        Observation = ExecuteAsync(owner, context, frozen.Reference, frozen, ct, true, finalize); return Observation;
    }
    private async Task<DockerOperationResult> ExecuteAsync(OperationSnapshot owner, string context, string reference, DockerBuildRequest? build, CancellationToken ct,
        bool reserved = false, Func<DockerImage, CancellationToken, Task<DockerImage>>? finalize = null, bool push = false,
        string? expectedImageId=null,Guid? buildOperationId=null)
    {
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct); int? exit = null; int? releaseExit = null;
        string? iidDirectory = null; var confirmedFailure = false; var terminalBuildError = false; var registryRejected = false; var registryQuotaExceeded = false; var transportFailure = false; var componentAttached = false;
        string? publishedDigest=null;
        IDisposable? temporaryCleanup = null;
        var launchAttempted=false;
        try
        {
            var client = new DockerClient(executable, owner, probeEnvironment); client.ValidateReference(reference);
            if (push && !IsPushReference(reference)) throw new ArgumentException("Укажите registry/repository:tag для отправки образа.");
            if (build?.BuildArguments?.Values.Any(value=>owner.SensitiveValues.Any(secret=>secret.Length!=0 && value.Contains(secret,StringComparison.Ordinal)))==true)
                throw new InvalidOperationException("Закрытые значения нельзя передавать в Docker build args.");
            var expected = await client.InspectContextAsync(context, cancellation.Token);
            if (reserved && expected.Endpoint != owner.DockerEndpoint) throw new IOException("Docker context отличается от зарезервированной операции.");
            if (reserved && registry.Active.Single(record => record.Id == owner.Id).ComponentBuild?.ContextFingerprint is { } fingerprint && fingerprint != expected.Fingerprint)
                throw new IOException("Docker context изменился после проверки компонентов.");
            var sourceImage = push ? await client.InspectAsync(context, reference, cancellation.Token) : null;
            var environment = DockerRuntime.CreateHostEnvironment(owner.Environment);
            if (probeEnvironment is not null) foreach (var pair in probeEnvironment) environment[pair.Key] = pair.Value;
            var arguments = new List<string> { "--context", context };
            var lockedPaths = owner.LockedPaths.ToList();
            var hashes = owner.FileHashes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            string? iidFile = null;
            if (build is not null)
            {
                var inputs = await build.FreezeFilesAsync(cancellation.Token);
                foreach (var pair in inputs) { hashes[pair.Key] = pair.Value; lockedPaths.Add(pair.Key); }
                if (reserved) await registry.AddComponentInputLeasesAsync(owner.Id, inputs, cancellation.Token);
                iidDirectory = V8Ci.Gui.Storage.UserStorage.CreateTemporaryDirectory("v8-ci-docker-iid-"); iidFile = Path.Combine(iidDirectory, "image-id.txt");
                temporaryCleanup = Storage.TemporaryCleanup.Track(iidDirectory, ProjectFiles.ProjectFileCleanup.Directory,
                    "1. Папка временного ID Docker-образа удаляется создавшей операцией после её завершения, включая обработанный сбой");
                arguments.AddRange(["build", "--iidfile", iidFile, "--tag", reference, "--file", Path.GetFullPath(build.DockerfilePath)]);
                if (build.NoCache) arguments.Add("--no-cache");
                if (build.PullBase) arguments.Add("--pull");
                foreach (var pair in build.BuildArguments ?? new Dictionary<string,string>()) arguments.AddRange(["--build-arg", pair.Key + "=" + pair.Value]);
                arguments.Add(Path.GetFullPath(build.ContextDirectory));
            }
            else arguments.AddRange(["image", push ? "push" : "pull", reference]);
            var launchExecutable = executable;
            if (build?.Adapter is { } adapter)
            {
                launchExecutable = adapter.Executable;
                arguments = ["-NoProfile", "-NonInteractive", "-File", adapter.ScriptPath, "-DockerExecutable", executable,
                    "-DockerContext", context, "-IidFile", iidFile!, "-Reference", reference,
                    "-Dockerfile", Path.GetFullPath(build.DockerfilePath), "-BuildContext", Path.GetFullPath(build.ContextDirectory)];
                if (build.NoCache) arguments.Add("-NoCache");
                if (build.PullBase) arguments.Add("-PullBase");
                if (build.BuildArguments is not null)
                {
                    var parameters = Path.Combine(iidDirectory!, "build-parameters.json");
                    await File.WriteAllTextAsync(parameters, JsonSerializer.Serialize(build.BuildArguments), cancellation.Token);
                    using var stream = File.OpenRead(parameters);
                    hashes[parameters] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)); lockedPaths.Add(parameters);
                    arguments.AddRange(["-BuildParameters", parameters]);
                }
            }
            var snapshot = new OperationSnapshot(reserved ? owner.Id : Guid.NewGuid(), owner.Project, push ? OperationKind.DockerPush : build is null ? OperationKind.DockerPull : OperationKind.DockerBuild, launchExecutable,
                arguments, owner.WorkingDirectory, environment, lockedPaths, owner.SensitiveValues,
                hashes, dockerImageReference: reference, resourceKeys: [V8Ci.Gui.Docker.DockerResourceIdentity.Key(expected.Endpoint, reference)], dockerEndpoint: expected.Endpoint, cancelProcessTree: build?.Adapter is not null, dockerContext: context);
            if (!reserved) await registry.ReserveAsync(snapshot, cancellation.Token);
            ActiveOperationId = snapshot.Id; Changed?.Invoke();
            if(push&&buildOperationId is {} buildId)registry.LinkDockerPush(snapshot.Id,buildId,reference);
            if (expected != await client.InspectContextAsync(context, cancellation.Token)) throw new IOException("Docker context изменился перед обновлением.");
            if (push && sourceImage != await client.InspectAsync(context, reference, cancellation.Token))
                throw new IOException("Тег образа изменился перед отправкой.");
            if(push&&expectedImageId is not null&&sourceImage?.Id!=expectedImageId)
                throw new IOException("Собранный образ изменился перед отправкой.");
            invocation = await new CliClient().StartAsync(snapshot, cancellation.Token, () => launchAttempted=true);
            if (reserved) { registry.AttachComponentProcess(snapshot.Id, snapshot, invocation.Identity); componentAttached = true; }
            else registry.AttachProcess(snapshot.Id, invocation.Identity);
            cancellation.Token.ThrowIfCancellationRequested();
            await foreach (var line in invocation.Output.ReadAllAsync(cancellation.Token))
            {
                if(push)
                {
                    var match=System.Text.RegularExpressions.Regex.Match(line.Text,@"(?:^|\s)digest:\s+(sha256:[a-f0-9]{64})(?:\s|$)");
                    if(match.Success)publishedDigest=match.Groups[1].Value;
                }
                if (push && line.Stream == CliOutputStream.StandardError && line.Text.StartsWith("error from registry:", StringComparison.OrdinalIgnoreCase) &&
                    line.Text.Contains("Превышены лимиты занимаемого места", StringComparison.OrdinalIgnoreCase)) registryQuotaExceeded = true;
                if (push && line.Stream == CliOutputStream.StandardError &&
                    (line.Text.StartsWith("unauthorized:", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.StartsWith("denied:", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.Contains("no basic auth credentials", StringComparison.OrdinalIgnoreCase) ||
                     System.Text.RegularExpressions.Regex.IsMatch(line.Text, @"unexpected status from (?:POST|PUT|HEAD|GET) request to https?://\S+: (?:401|403)(?:\s|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                    registryRejected = true;
                if (line.Stream == CliOutputStream.StandardError &&
                    (line.Text.StartsWith("ERROR: failed to build: failed to solve:", StringComparison.Ordinal) ||
                     line.Text.StartsWith("ERROR: failed to solve:", StringComparison.Ordinal))) terminalBuildError = true;
                if (line.Stream == CliOutputStream.StandardError &&
                    (line.Text.Contains("rpc error: code = Unavailable", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.Contains("error reading from server: EOF", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.Contains("unexpected EOF", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.Contains("connection reset", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.Contains("failed to receive status:", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.Contains("context canceled", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.Contains("context cancelled", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.Contains("deadline exceeded", StringComparison.OrdinalIgnoreCase))) transportFailure = true;
                Output?.Invoke(line);
            }
            exit = await invocation.Completion;
            if (componentAttached) { registry.ObserveComponentProcessExit(snapshot.Id, invocation); componentAttached = false; }
            // Only the direct client's terminal solver error proves failure; wrappers and lost transport need recovery.
            if (exit != 0 && build is { Adapter: null } && terminalBuildError && !transportFailure && invocation.DroppedOutputLines == 0 && !invocation.DockerOutcomeUncertain && !cancellation.IsCancellationRequested)
            {
                var remaining = await client.FindTagAsync(context, reference, cancellation.Token);
                if ((reserved && remaining is not null) || expected != await client.InspectContextAsync(context, cancellation.Token))
                    throw new IOException("Состояние Docker после ошибки сборки не подтверждено.");
                confirmedFailure = true; releaseExit = exit;
                return new(snapshot.Id, false, false, exit, null);
            }
            if (push && exit != 0 && (registryRejected || registryQuotaExceeded) && !transportFailure && invocation.DroppedOutputLines == 0 &&
                !invocation.DockerOutcomeUncertain && !cancellation.IsCancellationRequested)
            {
                confirmedFailure = true; releaseExit = exit;
                return new(snapshot.Id, false, false, exit, null) { FailureMessage = registryQuotaExceeded
                    ? "В registry превышен лимит занимаемого места. Освободите место или увеличьте квоту, затем повторите отправку. Пересборка образа не нужна." : null };
            }
            if (exit != 0 || invocation.DockerOutcomeUncertain) { releaseExit = exit; return new(snapshot.Id, false, true, exit, null); }
            var image = await client.InspectAsync(context, reference, cancellation.Token);
            if (image.Endpoint != expected.Endpoint || image.ContextFingerprint != expected.Fingerprint) throw new IOException("Docker context изменился во время обновления.");
            if (sourceImage is not null && image.Id != sourceImage.Id) throw new IOException("Тег образа изменился во время отправки.");
            if (iidFile is not null)
            {
                if (!File.Exists(iidFile) || new FileInfo(iidFile).Length > 256 || (File.GetAttributes(iidFile) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Сборка не выдала проверенный ID образа.");
                var iid = (await File.ReadAllTextAsync(iidFile, new System.Text.UTF8Encoding(false, true), cancellation.Token)).TrimEnd('\r', '\n');
                if (!System.Text.RegularExpressions.Regex.IsMatch(iid, @"\Asha256:[a-f0-9]{64}\z") || image.Id != iid)
                    throw new IOException("Тег образа не совпадает с ID выполненной сборки.");
                var immutable = await client.InspectAsync(context, iid, cancellation.Token);
                if (immutable.Id != iid || immutable.Endpoint != expected.Endpoint || immutable.ContextFingerprint != expected.Fingerprint)
                    throw new IOException("ID результата сборки не подтверждён.");
                image = await client.InspectAsync(context, reference, cancellation.Token);
                if (image.Id != iid || image.Endpoint != expected.Endpoint || image.ContextFingerprint != expected.Fingerprint)
                    throw new IOException("Тег образа изменился после проверки результата сборки.");
            }
            if (finalize is not null)
            {
                var candidate = image;
                image = await finalize(candidate, cancellation.Token);
                if (image.Id != candidate.Id || image.Endpoint != expected.Endpoint || image.ContextFingerprint != expected.Fingerprint ||
                    image != await client.InspectAsync(context, image.Reference, cancellation.Token))
                    throw new IOException("Итоговый тег не соответствует проверенному кандидату сборки.");
            }
            registry.RecordDockerImage(snapshot.Id, image);
            releaseExit = 0; return new(snapshot.Id, true, false, exit, image){PublishedDigest=publishedDigest};
        }
        catch (OperationCanceledException)
        {
            if (invocation is { } child) { await child.SendCancelAsync(); exit = await child.Completion; }
            return new(ActiveOperationId, false, ActiveOperationId is not null && (!push || launchAttempted), exit, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or TimeoutException or KeyNotFoundException)
        {
            if (invocation is { } child && !child.Completion.IsCompleted) { await child.SendCancelAsync(); exit = await child.Completion; }
            Output?.Invoke(new(CliOutputStream.StandardError, "Не удалось подтвердить результат операции. Проверьте Docker context и состояние операции."));
            return new(ActiveOperationId, false, ActiveOperationId is not null && (!push || launchAttempted), exit, null);
        }
        finally
        {
            try
            {
                if (componentAttached && invocation?.Completion.IsCompletedSuccessfully == true && ActiveOperationId is { } componentId)
                    registry.ObserveComponentProcessExit(componentId, invocation);
                if (!reserved && ActiveOperationId is { } id)
                {
                    if(push&&!launchAttempted)registry.FinishUnstartedDockerPush(id);
                    else if (confirmedFailure) registry.FinishFailedDockerOperation(id, invocation!);
                    else registry.Release(id, releaseExit);
                }
            }
            finally
            {
                try { if (iidDirectory is not null && Directory.Exists(iidDirectory)) { foreach (var file in Directory.GetFiles(iidDirectory)) File.Delete(file); Directory.Delete(iidDirectory); } }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Output?.Invoke(new(CliOutputStream.StandardError, "Не удалось удалить временный файл ID образа.")); }
                finally { temporaryCleanup?.Dispose(); invocation = null; ActiveOperationId = null; cancellation.Dispose(); cancellation = null; IsBusy = false; Changed?.Invoke(); }
            }
        }
    }
    public Task<DockerOperationResult> RunLegacyAsync(OperationSnapshot owner,string context,ScriptPreparation preparation,CancellationToken ct)
    {
        if(IsBusy) throw new InvalidOperationException("Дождитесь завершения операции Docker.");
        IsBusy=true;Changed?.Invoke();Observation=ExecuteLegacyAsync(owner,context,preparation,ct);return Observation;
    }
    private async Task<DockerOperationResult> ExecuteLegacyAsync(OperationSnapshot owner,string context,ScriptPreparation preparation,CancellationToken ct)
    {
        cancellation=CancellationTokenSource.CreateLinkedTokenSource(ct);int? exit=null;Guid? idResult=null;
        try
        {
            var client=new DockerClient(executable,owner,probeEnvironment);client.ValidateReference(preparation.ExpectedReference);
            var endpoint=await client.InspectContextAsync(context,cancellation.Token);
            var hashes=owner.FileHashes.ToDictionary(pair=>pair.Key,pair=>pair.Value,StringComparer.OrdinalIgnoreCase);
            foreach(var pair in preparation.Snapshot.FileHashes) hashes[pair.Key]=pair.Value;
            var environment=new Dictionary<string,string>(preparation.Snapshot.Environment,StringComparer.OrdinalIgnoreCase);
            environment["DOCKER_CONTEXT"]=context;environment["PUSH_IMAGE"]="false";environment["DOCKER_SYSTEM_PRUNE"]="false";
            var snapshot=new OperationSnapshot(Guid.NewGuid(),owner.Project,OperationKind.DockerBuild,preparation.Snapshot.Executable,
                preparation.Snapshot.Arguments,preparation.Snapshot.WorkingDirectory,environment,hashes.Keys.ToArray(),owner.SensitiveValues.Concat(preparation.Snapshot.SensitiveValues).Distinct(StringComparer.Ordinal).ToArray(),hashes,
                dockerImageReference:preparation.ExpectedReference,resourceKeys:[DockerResourceIdentity.Key(endpoint.Endpoint,preparation.ExpectedReference)],
                dockerEndpoint:endpoint.Endpoint,cancelProcessTree:true,dockerContext:context);
            await registry.ReserveAsync(snapshot,cancellation.Token);ActiveOperationId=snapshot.Id;idResult=snapshot.Id;Changed?.Invoke();
            if(endpoint!=await client.InspectContextAsync(context,cancellation.Token)) throw new IOException("Docker context изменился перед запуском скрипта.");
            invocation=await new CliClient().StartAsync(snapshot,cancellation.Token);registry.AttachProcess(snapshot.Id,invocation.Identity);
            cancellation.Token.ThrowIfCancellationRequested();
            await foreach(var line in invocation.Output.ReadAllAsync(cancellation.Token)) Output?.Invoke(line);
            exit=await invocation.Completion;
        }
        catch(OperationCanceledException)
        {
            if(invocation is { } child) { await child.SendCancelAsync();exit=await child.Completion; }
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException or TimeoutException)
        {
            if(invocation is { } child && !child.Completion.IsCompleted) { await child.SendCancelAsync();exit=await child.Completion; }
            Output?.Invoke(new(CliOutputStream.StandardError,"Не удалось выполнить внешний скрипт. Проверьте файл и Docker context."));
        }
        finally
        {
            try {if(ActiveOperationId is { } id) registry.Release(id,null);}
            finally
            {
                try {if(idResult is { } id)registry.ReleaseTemporaryInputLeases(id,[preparation.EnvironmentPath]);}
                finally {invocation=null;ActiveOperationId=null;cancellation.Dispose();cancellation=null;IsBusy=false;Changed?.Invoke();}
            }
        }
        // Neither a tag file nor exit0 proves the immutable image produced by a legacy script.
        return new(idResult,false,idResult is not null,exit,null);
    }
    public async Task CancelAsync()
    {
        if (ActiveOperationId is { } id) registry.MarkCancelling(id);
        cancellation?.Cancel();
        if (invocation is { } child) await child.SendCancelAsync();
    }
    public async Task WaitForIdleAsync() { if (Observation is { } task) await task; }
    public void Dispose() { Output = null; Changed = null; }
}
