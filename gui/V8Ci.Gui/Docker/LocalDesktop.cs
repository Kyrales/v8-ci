using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed record LocalDesktopInfo(DockerContextIdentity Identity, string EngineId, string Version);

public sealed class LocalDesktop(string executable, OperationRegistry registry, IReadOnlyDictionary<string, string>? probeEnvironment = null)
{
    public async Task<LocalDesktopInfo> ProbeAsync(OperationSnapshot owner, CancellationToken ct)
    {
        _ = registry; // The caller retains the shared registry for subsequent reserved mutations.
        var client = new DockerClient(executable, owner, probeEnvironment);
        var runtime = new DockerRuntime(executable, probeEnvironment);
        foreach (var context in (await client.ListContextsAsync(ct).ConfigureAwait(false)).OrderBy(name => name == "desktop-linux" ? 0 : 1))
        {
            var identity = await client.InspectContextAsync(context, ct).ConfigureAwait(false);
            if (!identity.Endpoint.Equals("npipe:////./pipe/dockerDesktopLinuxEngine", StringComparison.OrdinalIgnoreCase)) continue;
            using var info = JsonDocument.Parse(await runtime.ProbeAsync(owner, ["--context", context, "info", "--format", "{{json .}}"], ct).ConfigureAwait(false));
            var data = info.RootElement;
            if (!data.TryGetProperty("OSType", out var os) || os.GetString() != "linux")
                throw new IOException("В Docker Desktop включите Linux-контейнеры.");
            if (!data.TryGetProperty("Architecture", out var arch) || arch.GetString() is not ("amd64" or "x86_64"))
                throw new IOException("Для CI-образа требуется Docker Desktop Linux x64.");
            var engine = data.TryGetProperty("ID", out var id) ? id.GetString() : null;
            var version = data.TryGetProperty("ServerVersion", out var v) ? v.GetString() : null;
            if (string.IsNullOrWhiteSpace(engine) || string.IsNullOrWhiteSpace(version)) throw new IOException("Docker Desktop не вернул идентичность Engine.");
            if (identity != await client.InspectContextAsync(context, ct).ConfigureAwait(false)) throw new IOException("Docker context изменился во время проверки.");
            return new(identity, engine, version);
        }
        throw new IOException("Локальный Linux Engine Docker Desktop не найден. Запустите Docker Desktop; удалённые context здесь не используются.");
    }
}

internal static class LocalDockerCommand
{
    internal static async Task RunAsync(string executable, OperationRegistry registry, OperationSnapshot owner,
        LocalDesktopInfo desktop, IReadOnlyList<string> arguments, CancellationToken ct,
        IReadOnlyDictionary<string,string>? probeEnvironment = null, Action<CliOutput>? output = null, TimeSpan? timeout = null)
    {
        var environment = DockerRuntime.CreateHostEnvironment(owner.Environment);
        if (arguments.Contains("ONEC_HASP_SERVER") && owner.Environment.TryGetValue("ONEC_HASP_SERVER", out var licenseServer))
            environment["ONEC_HASP_SERVER"] = licenseServer;
        if (probeEnvironment is not null) foreach (var pair in probeEnvironment) environment[pair.Key] = pair.Value;
        var command = new OperationSnapshot(owner.Id, owner.Project, OperationKind.DockerBuild, executable,
            new[] { "--context", desktop.Identity.Context }.Concat(arguments).ToArray(), owner.WorkingDirectory, environment, [], owner.SensitiveValues,
            dockerEndpoint: desktop.Identity.Endpoint, dockerContext: desktop.Identity.Context);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromMinutes(10));
        var child = await new CliClient().StartAsync(command, deadline.Token).ConfigureAwait(false);
        registry.AttachComponentProcess(owner.Id, command, child.Identity);
        try
        {
            await foreach (var line in child.Output.ReadAllAsync(deadline.Token).ConfigureAwait(false)) output?.Invoke(line);
            var exit = await child.Completion.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (exit != 0 || child.DockerOutcomeUncertain)
                throw new LocalDockerCommandException(exit, child.DockerOutcomeUncertain);
        }
        finally
        {
            if (!child.Completion.IsCompleted)
            { await child.SendCancelAsync().ConfigureAwait(false); await child.Completion.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            if (child.Completion.IsCompletedSuccessfully) registry.ObserveComponentProcessExit(owner.Id, child);
        }
    }
}

internal sealed class LocalDockerCommandException(int exitCode, bool uncertain)
    : IOException("Docker завершил проверку с кодом " + exitCode + ". Подробности в журнале.")
{
    internal bool Uncertain => uncertain;
}
