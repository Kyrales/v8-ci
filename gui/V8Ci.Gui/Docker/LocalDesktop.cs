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
