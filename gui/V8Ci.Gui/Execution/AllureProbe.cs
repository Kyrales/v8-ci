using System.IO;
using System.Text.Json;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Execution;

internal static class AllureProbe
{
    internal static async Task<(bool Success, string Message)> CheckAsync(ProjectIdentity project,
        string executable, string serviceUrl, string? username, string? password, CancellationToken ct)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
            environment["SystemRoot"] = systemRoot;
        var snapshot = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Plan,
            Path.GetFullPath(executable, project.RepositoryPath), ["allure-check"], project.RepositoryPath,
            environment, [], new[] { username, password }.OfType<string>().ToArray());
        var invocation = await new CliClient().StartAsync(snapshot, ct).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var input = JsonSerializer.Serialize(new { service_url = serviceUrl, username, password });
            await invocation.WriteInputAsync(input, timeout.Token).ConfigureAwait(false);
            string? message = null;
            await foreach (var line in invocation.Output.ReadAllAsync(timeout.Token).ConfigureAwait(false))
                if (line.Stream == CliOutputStream.StandardOutput && line.Text.Length <= 240) message = line.Text;
            var code = await invocation.Completion.WaitAsync(timeout.Token).ConfigureAwait(false);
            return (code == 0, message ?? "Не удалось выполнить проверку Allure. Проверьте версию CLI.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "Истекло время ожидания ответа Allure.");
        }
        finally
        {
            if (!invocation.Completion.IsCompleted) await invocation.StopProbeAsync().ConfigureAwait(false);
        }
    }
}
