using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed record DockerOperationResult(Guid? OperationId, bool Succeeded, bool Uncertain, int? ExitCode, DockerImage? Image);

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
    public Task<DockerOperationResult> BuildAsync(OperationSnapshot owner, string context, DockerBuildRequest request, CancellationToken ct)
    {
        if (IsBusy) throw new InvalidOperationException("Дождитесь завершения операции Docker.");
        IsBusy = true; Changed?.Invoke();
        Observation = ExecuteAsync(owner, context, request.Reference, request, ct); return Observation;
    }
    private async Task<DockerOperationResult> ExecuteAsync(OperationSnapshot owner, string context, string reference, DockerBuildRequest? build, CancellationToken ct)
    {
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct); int? exit = null; int? releaseExit = null;
        string? iidDirectory = null;
        try
        {
            var client = new DockerClient(executable, owner, probeEnvironment); client.ValidateReference(reference);
            var expected = await client.InspectContextAsync(context, cancellation.Token);
            var environment = DockerRuntime.CreateHostEnvironment(owner.Environment);
            if (probeEnvironment is not null) foreach (var pair in probeEnvironment) environment[pair.Key] = pair.Value;
            var arguments = new List<string> { "--context", context };
            var lockedPaths = owner.LockedPaths.ToList();
            var hashes = owner.FileHashes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            string? iidFile = null;
            if (build is not null)
            {
                foreach (var pair in await build.FreezeFilesAsync(cancellation.Token)) { hashes[pair.Key] = pair.Value; lockedPaths.Add(pair.Key); }
                iidDirectory = Directory.CreateTempSubdirectory("v8-ci-docker-iid-").FullName; iidFile = Path.Combine(iidDirectory, "image-id.txt");
                arguments.AddRange(["build", "--iidfile", iidFile, "--tag", reference, "--file", Path.GetFullPath(build.DockerfilePath)]);
                if (build.NoCache) arguments.Add("--no-cache");
                if (build.PullBase) arguments.Add("--pull");
                arguments.Add(Path.GetFullPath(build.ContextDirectory));
            }
            else arguments.AddRange(["image", "pull", reference]);
            var snapshot = new OperationSnapshot(Guid.NewGuid(), owner.Project, build is null ? OperationKind.DockerPull : OperationKind.DockerBuild, executable,
                arguments, owner.WorkingDirectory, environment, lockedPaths, owner.SensitiveValues,
                hashes, dockerImageReference: reference, resourceKeys: [V8Ci.Gui.Docker.DockerResourceIdentity.Key(expected.Endpoint, reference)], dockerEndpoint: expected.Endpoint);
            await registry.ReserveAsync(snapshot, cancellation.Token); ActiveOperationId = snapshot.Id; Changed?.Invoke();
            if (expected != await client.InspectContextAsync(context, cancellation.Token)) throw new IOException("Docker context изменился перед обновлением.");
            invocation = await new CliClient().StartAsync(snapshot, cancellation.Token);
            registry.AttachProcess(snapshot.Id, invocation.Identity);
            cancellation.Token.ThrowIfCancellationRequested();
            await foreach (var line in invocation.Output.ReadAllAsync(cancellation.Token)) Output?.Invoke(line);
            exit = await invocation.Completion;
            if (exit != 0 || invocation.DockerOutcomeUncertain) { releaseExit = exit; return new(snapshot.Id, false, true, exit, null); }
            var image = await client.InspectAsync(context, reference, cancellation.Token);
            if (image.Endpoint != expected.Endpoint || image.ContextFingerprint != expected.Fingerprint) throw new IOException("Docker context изменился во время обновления.");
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
            registry.RecordDockerImage(snapshot.Id, image);
            releaseExit = 0; return new(snapshot.Id, true, false, exit, image);
        }
        catch (OperationCanceledException)
        {
            if (invocation is { } child) { await child.SendCancelAsync(); exit = await child.Completion; }
            return new(ActiveOperationId, false, ActiveOperationId is not null, exit, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or TimeoutException or KeyNotFoundException)
        {
            if (invocation is { } child && !child.Completion.IsCompleted) { await child.SendCancelAsync(); exit = await child.Completion; }
            Output?.Invoke(new(CliOutputStream.StandardError, "Не удалось подтвердить результат операции. Проверьте Docker context и состояние операции."));
            return new(ActiveOperationId, false, ActiveOperationId is not null, exit, null);
        }
        finally
        {
            try { if (ActiveOperationId is { } id) registry.Release(id, releaseExit); }
            finally
            {
                try { if (iidDirectory is not null && Directory.Exists(iidDirectory)) { foreach (var file in Directory.GetFiles(iidDirectory)) File.Delete(file); Directory.Delete(iidDirectory); } }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Output?.Invoke(new(CliOutputStream.StandardError, "Не удалось удалить временный файл ID образа.")); }
                finally { invocation = null; ActiveOperationId = null; cancellation.Dispose(); cancellation = null; IsBusy = false; Changed?.Invoke(); }
            }
        }
    }
    public async Task CancelAsync()
    {
        cancellation?.Cancel();
        if (invocation is { } child) { await child.SendCancelAsync(); if (ActiveOperationId is { } id) registry.MarkCancelling(id); }
    }
    public async Task WaitForIdleAsync() { if (Observation is { } task) await task; }
    public void Dispose() { Output = null; Changed = null; }
}
