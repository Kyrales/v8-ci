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
        Observation = ExecutePullAsync(owner, context, reference, ct); return Observation;
    }
    private async Task<DockerOperationResult> ExecutePullAsync(OperationSnapshot owner, string context, string reference, CancellationToken ct)
    {
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct); int? exit = null; int? releaseExit = null;
        try
        {
            var client = new DockerClient(executable, owner, probeEnvironment); client.ValidateReference(reference);
            var expected = await client.InspectContextAsync(context, cancellation.Token);
            var environment = DockerRuntime.CreateHostEnvironment(owner.Environment);
            if (probeEnvironment is not null) foreach (var pair in probeEnvironment) environment[pair.Key] = pair.Value;
            var snapshot = new OperationSnapshot(Guid.NewGuid(), owner.Project, OperationKind.DockerPull, executable,
                ["--context", context, "image", "pull", reference], owner.WorkingDirectory, environment, owner.LockedPaths, owner.SensitiveValues,
                owner.FileHashes, dockerImageReference: reference, resourceKeys: [V8Ci.Gui.Docker.DockerResourceIdentity.Key(expected.Endpoint, reference)], dockerEndpoint: expected.Endpoint);
            registry.Reserve(snapshot); ActiveOperationId = snapshot.Id; Changed?.Invoke();
            if (expected != await client.InspectContextAsync(context, cancellation.Token)) throw new IOException("Docker context изменился перед обновлением.");
            invocation = await new CliClient().StartAsync(snapshot, cancellation.Token);
            registry.AttachProcess(snapshot.Id, invocation.Identity);
            cancellation.Token.ThrowIfCancellationRequested();
            await foreach (var line in invocation.Output.ReadAllAsync(cancellation.Token)) Output?.Invoke(line);
            exit = await invocation.Completion;
            if (exit != 0 || invocation.DockerOutcomeUncertain) { releaseExit = exit; return new(snapshot.Id, false, true, exit, null); }
            var image = await client.InspectAsync(context, reference, cancellation.Token);
            if (image.Endpoint != expected.Endpoint || image.ContextFingerprint != expected.Fingerprint) throw new IOException("Docker context изменился во время обновления.");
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
            Output?.Invoke(new(CliOutputStream.StandardError, "Не удалось подтвердить обновление образа. Проверьте Docker context и состояние операции."));
            return new(ActiveOperationId, false, ActiveOperationId is not null, exit, null);
        }
        finally
        {
            try { if (ActiveOperationId is { } id) registry.Release(id, releaseExit); }
            finally { invocation = null; ActiveOperationId = null; cancellation.Dispose(); cancellation = null; IsBusy = false; Changed?.Invoke(); }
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
