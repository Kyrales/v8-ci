using System.IO;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Runs;

public sealed class ManagedCleanupService(OperationRegistry registry)
{
    private CliInvocation? invocation;
    private Guid? operationId;
    public event Action<CliOutput>? Output;
    public async Task<int> ExecuteAsync(OperationSnapshot snapshot, ManagedCleanupInfo info, CancellationToken ct)
    {
        if (invocation is not null || snapshot.Kind != OperationKind.Cleanup || !snapshot.ConfigurationReady ||
            snapshot.Arguments.Contains("--dry-run") || ReadinessService.Argument(snapshot.Arguments, "--run-id") != info.Request.RunId.ToString() ||
            ReadinessService.Argument(snapshot.Arguments, "--root-id") != info.Request.RootId ||
            snapshot.Arguments.Contains("--local") != info.Request.LocalRun ||
            info.Request.Docker is { } docker && (ReadinessService.Argument(snapshot.Arguments, "--docker-context") != docker.Context ||
                ReadinessService.Argument(snapshot.Arguments, "--expected-docker-endpoint") != docker.Endpoint))
            throw new InvalidOperationException("Проверьте выбранный managed запуск и настройки очистки.");
        bool reserved = false; int? exit = null;
        try
        {
            await registry.ReserveAsync(snapshot, ct); reserved = true; operationId = snapshot.Id;
            invocation = await new CliClient().StartAsync(snapshot, ct); registry.AttachProcess(snapshot.Id, invocation.Identity);
            registry.AttachRun(snapshot.Id, info.Request.RunId, info.RunRoot);
            await foreach (var line in invocation.Output.ReadAllAsync()) Output?.Invoke(line);
            exit = await invocation.Completion;
            if (invocation.DroppedOutputLines != 0) throw new IOException("Журнал очистки получен не полностью. Проверьте сохранённое состояние запуска.");
            return exit.Value;
        }
        finally
        {
            try
            {
                if (invocation is not null) exit ??= await invocation.Completion;
                if (reserved) registry.Release(snapshot.Id, exit);
            }
            finally { invocation = null; operationId = null; }
        }
    }
    public async Task CancelAsync()
    {
        if (invocation is null) return;
        if (operationId is { } id) registry.MarkCancelling(id);
        await invocation.SendCancelAsync();
    }
}
