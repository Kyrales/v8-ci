using System.IO;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed record ServerImageUpdateResult(bool Succeeded, bool Uncertain, int? ExitCode);

public sealed class ServerImageUpdateOperation(OperationRegistry registry) : IDisposable
{
    private CancellationTokenSource? cancellation;
    private CliInvocation? invocation;
    private Task<ServerImageUpdateResult>? observation;
    public bool IsBusy { get; private set; }
    public Guid? ActiveOperationId { get; private set; }
    public event Action? Changed;
    public event Action<CliOutput>? Output;

    public Task<ServerImageUpdateResult> ExecuteAsync(OperationSnapshot snapshot, CancellationToken ct)
    {
        if (IsBusy) throw new InvalidOperationException("Дождитесь завершения обновления сервера.");
        if (snapshot.Kind != OperationKind.DockerUpdate) throw new ArgumentException("Ожидается операция обновления сервера.", nameof(snapshot));
        IsBusy = true;
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Changed?.Invoke();
        observation = RunAsync(snapshot, cancellation.Token);
        return observation;
    }

    private async Task<ServerImageUpdateResult> RunAsync(OperationSnapshot snapshot, CancellationToken ct)
    {
        var attached = false;
        var uncertain = false;
        int? exit = null;
        try
        {
            await registry.ReserveAsync(snapshot, ct);
            ActiveOperationId = snapshot.Id;
            Changed?.Invoke();
            invocation = await new CliClient().StartAsync(snapshot, ct);
            registry.AttachProcess(snapshot.Id, invocation.Identity);
            attached = true;
            await foreach (var line in invocation.Output.ReadAllAsync(ct)) Output?.Invoke(line);
            exit = await invocation.Completion;
            // A failed local helper may have lost SSH while the remote update continues.
            uncertain = exit != 0 || ct.IsCancellationRequested || invocation.DockerOutcomeUncertain;
        }
        catch (OperationCanceledException) { uncertain = invocation is not null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            uncertain = invocation is not null;
            Output?.Invoke(new(CliOutputStream.StandardError, "Не удалось подтвердить обновление сервера. Проверьте результат на сервере."));
        }
        finally
        {
            try
            {
                if (invocation is { } child)
                {
                    if (!child.Completion.IsCompleted)
                    {
                        uncertain = true;
                        try { await child.SendCancelAsync(); }
                        catch (IOException) { /* Keep ownership until the process actually exits. */ }
                    }
                    try { exit = await child.Completion; }
                    catch (Exception error) when (error is IOException or InvalidOperationException) { uncertain = true; }
                    if (!attached) { registry.AttachProcess(snapshot.Id, child.Identity); attached = true; }
                }
                if (ActiveOperationId is { } id)
                {
                    if (attached && invocation!.Completion.IsCompletedSuccessfully)
                        registry.FinishServerImageUpdate(id, invocation, uncertain);
                    else if (invocation is null) registry.FinishUnstartedServerImageUpdate(id);
                    else registry.Release(id);
                }
            }
            finally
            {
                invocation = null; ActiveOperationId = null;
                cancellation!.Dispose(); cancellation = null;
                IsBusy = false; Changed?.Invoke();
            }
        }
        return new(!uncertain && exit == 0, uncertain, exit);
    }

    public async Task CancelAsync()
    {
        cancellation?.Cancel();
        if (ActiveOperationId is { } id) registry.MarkCancelling(id);
        if (invocation is { } child) await child.SendCancelAsync();
    }
    public async Task WaitForIdleAsync() { if (observation is { } task) await task; }
    public void Dispose() { Changed = null; Output = null; }
}
