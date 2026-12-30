using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.ProjectFiles;
using static V8Ci.Gui.Servers.ServerUninstallPlan;

namespace V8Ci.Gui.Servers;

internal sealed class ServerUninstallInventory(ServerProfile profile, IServerSsh ssh)
{
    internal const string RootPython = """
        run_as_root() {
            if [ "$(id -u)" = 0 ]; then exec "$@"; fi
            command -v sudo >/dev/null 2>&1 && sudo -n true >/dev/null 2>&1 || exit 77
            shift
            exec sudo -n -- /usr/bin/env DOCKER_HOST="${DOCKER_HOST-}" DOCKER_CONTEXT="${DOCKER_CONTEXT-}" \
                DOCKER_CONFIG="${DOCKER_CONFIG:-$HOME/.docker}" /usr/bin/python3 "$@"
        }
        run_as_root python3
        """;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const string StorageRoot = "/srv/v8-ci";

    internal static string NetworkScope(ServerProfile profile) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',
            profile.BinaryPath, profile.PolicyPath, profile.StateRoot.TrimEnd('/')))));

    internal async Task<Inventory> ReadAsync(CancellationToken ct)
    {
        Inventory storage;
        try { storage = await ReadStorageAsync(ct).ConfigureAwait(false); }
        catch (UninstallPrivilegesException error)
        {
            return new(profile.HostKeyFingerprint, "", false, [], [], [error.Message]);
        }
        var script = DockerRecipeTemplate.Render("project-files-images.py", new Dictionary<string, string>(), false);
        try
        {
            var images = await ProbeAsync<DockerReport>(new
            {
                Mode = "list", RequireLocal = true, Config = profile.DockerConfigPath
            }, script, ct).ConfigureAwait(false);
            if (!images.Local || string.IsNullOrWhiteSpace(images.EngineId))
                return storage with { Errors = [.. storage.Errors, .. images.Errors ?? []] };
            if (images.Ids is null || images.SharedIds is null || images.Partial)
                throw new InvalidDataException("Список образов неполный.");
            var containers = await ProbeAsync<DockerReport>(new
            {
                Mode = "containers", RequireLocal = true, Config = profile.DockerConfigPath, images.EngineId,
                NetworkScope = NetworkScope(profile)
            }, script, ct).ConfigureAwait(false);
            if (containers.Containers is null || containers.Partial || !containers.Local
                || !string.Equals(images.EngineId, containers.EngineId, StringComparison.Ordinal))
                throw new InvalidDataException("Список контейнеров неполный.");
            var items = images.Ids.Select(id => (images.Scanners?.GetValueOrDefault(id)
                ?? (id == images.ScannerId && images.SharedIds.Contains(id) ? images.ScannerTags : null)) is { Length: > 0 } tags
                ? new Resource("image", id, ServerUninstall.ScannerEvidencePrefix + JsonSerializer.Serialize(tags), [], null)
                : images.Managed is { } managed && managed.TryGetValue(id, out var references)
                    ? new Resource("image", id, (images.SharedIds.Contains(id)
                        ? ServerUninstall.OfflineImageEvidencePrefix : ServerUninstall.ImageEvidencePrefix)
                        + JsonSerializer.Serialize(references), [], null)
                    : new Resource("image", id, "", [], "Принадлежность образа требует дополнительной проверки."));
            var volumes = (containers.Volumes ?? []).Select(pair =>
                pair.Value.Proof is { } proof
                    ? new Resource("volume", pair.Key, ServerUninstall.DockerResourceEvidencePrefix + proof, [], null)
                    : new Resource("volume", pair.Key, "", [], "Принадлежность тома v8-ci не подтверждена."));
            var networks = (containers.Networks ?? []).Select(pair =>
                pair.Value.Proof is { } proof
                    ? new Resource("network", pair.Key, ServerUninstall.DockerResourceEvidencePrefix + proof, [], null)
                    : new Resource("network", pair.Key, "", [], $"Сеть «{pair.Value.Name}» сохранена. Принадлежность v8-ci не подтверждена."));
            return storage with
            {
                EngineId = images.EngineId, Local = true,
                Items = ServerUninstallDocker.Merge([.. storage.Items, .. items, .. volumes, .. networks], containers.Containers,
                    containers.Volumes),
                Containers = containers.Containers,
                Volumes = containers.Volumes ?? [],
                Errors = [.. storage.Errors, .. images.Errors ?? [], .. containers.Errors ?? []]
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or JsonException)
        {
            return storage with { Errors = [.. storage.Errors, "Не удалось полностью обследовать Docker."] };
        }
    }

    internal async Task<Inventory> ReadStorageAsync(CancellationToken ct)
    {
        var roots = new SortedSet<string>(StringComparer.Ordinal) { StorageRoot };
        var errors = new List<string>();
        var items = new List<Resource>();
        Dictionary<string, string> managedRoots = [];
        string AddPath(string value)
        {
            var path = ServerSsh.ValidateAbsolutePath(value).TrimEnd('/');
            if (path.Length == 0)
                throw new ArgumentException("Корневой каталог нельзя включить в инвентаризацию v8-ci.");
            roots.Add(path);
            return path;
        }

        string binary;
        string policy;
        string state;
        try
        {
            binary = AddPath(profile.BinaryPath);
            policy = AddPath(profile.PolicyPath);
            state = AddPath(profile.StateRoot);
        }
        catch (ArgumentException)
        {
            errors.Add("Проверьте пути установки v8-ci в профиле сервера.");
            return new(profile.HostKeyFingerprint, "", false, roots.ToArray(), [], errors.ToArray());
        }

        var fileScript = DockerRecipeTemplate.Render("project-files.py", new Dictionary<string, string>(), false);
        try
        {
            var policyDocument = await ProbeAsync<JsonElement>(new { Mode = "policy", Path = policy, AllowedRoots = new[] { policy }, AllowMissing = true }, fileScript, ct);
            if (policyDocument.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                throw new InvalidDataException("Сервер вернул некорректную политику.");
            var policyText = policyDocument.GetString();
            managedRoots = ServerProjectFilesTimers.ManagedRoots(policyText, strict: true);
            foreach (var root in managedRoots.Values)
                AddPath(root);
            if (ServerProjectFilesTimers.DurableLockRoot(policyText, strict: true) is { } locks)
                AddPath(locks);
        }
        catch (Exception error) when (error is not UninstallPrivilegesException &&
            error is IOException or InvalidDataException or TimeoutException or JsonException or ArgumentException)
        {
            errors.Add("Не удалось проверить политику v8-ci.");
        }

        var discovery = await ServerProjectFilesDiscovery.ReadAsync<ProjectFileNode>((offset, token) =>
            ProbeAsync<ServerProjectFilesDiscovery.Page<ProjectFileNode>>(new
            {
                Mode = "discover", Strict = true, Offset = offset, State = state,
                Projects = Array.Empty<object>(), AllowedRoots = roots.ToArray()
            }, fileScript, token), ct);
        errors.AddRange(discovery.Errors);
        foreach (var node in discovery.Nodes)
            if (node.Path is { } path)
                items.Add(new("path", path, "", [], "Принадлежность v8-ci требует дополнительной проверки."));

        var timerScript = DockerRecipeTemplate.Render("project-files-timers.py", new Dictionary<string, string>(), false);
        try
        {
            var report = await ProbeAsync<TimerReport>(new
            {
                Strict = true, BinaryPath = binary, PolicyPath = policy, StateRoot = state,
                profile.Username, Sweep = ServerDirectCleanup.Sweep.ReplaceLineEndings("\n")
            }, timerScript, ct);
            if (report.Timers is null || report.Errors is null)
                throw new InvalidDataException("Список заданий отсутствует.");
            errors.AddRange(report.Errors);
            foreach (var timer in report.Timers)
            {
                if (timer.ServiceActive)
                    errors.Add($"Выполняется задание очистки {timer.Service}. Дождитесь его завершения.");
                var dependencies = new[] { timer.Service, timer.ScriptPath }.OfType<string>().ToArray();
                var evidence = timer.ManagedFiles && timer.Evidence is { Length: > 0 }
                    ? ServerUninstall.TimerEvidencePrefix + JsonSerializer.Serialize(new
                    {
                        timer.Unit, timer.Service, Hash = timer.Evidence, timer.ScriptPath, timer.ScriptHash
                    })
                    : null;
                items.Add(new("timer", timer.Unit, evidence ?? "", dependencies, evidence is null
                    ? "Расположение и принадлежность службы требуют дополнительной проверки." : null));
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or JsonException)
        {
            errors.Add("Не удалось проверить задания автоматической очистки.");
        }

        return new(profile.HostKeyFingerprint, "", false, roots.ToArray(), items.ToArray(),
            errors.Distinct(StringComparer.Ordinal).ToArray()) { ManagedRoots = managedRoots };
    }

    private async Task<T> ProbeAsync<T>(object payload, string script, CancellationToken ct)
    {
        var argument = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(payload));
        var result = await ssh.RunAsync((RootPython + " - " + ServerSsh.Quote(argument)).ReplaceLineEndings("\n"),
            ct, script, Timeout).WaitAsync(ct);
        if (result.ExitCode == 77)
            throw new UninstallPrivilegesException();
        if (result.ExitCode != 0)
            throw new IOException("Сервер не подтвердил успешное обследование.");
        return JsonSerializer.Deserialize<T>(result.Output, Json)
            ?? throw new InvalidDataException("Отсутствует результат обследования сервера.");
    }

    private sealed class UninstallPrivilegesException() :
        IOException("Для обследования и удаления v8-ci нужны root или sudo без запроса пароля.");

    private sealed record TimerReport(Timer[]? Timers, string[]? Errors);
    private sealed record Timer(string Unit, string Service, string? ScriptPath, string? Evidence,
        bool ManagedFiles, string? ScriptHash, bool ServiceActive);
    private sealed record DockerReport(string EngineId, bool Local, string[]? Ids, string[]? SharedIds,
        ServerUninstallDocker.Container[]? Containers, bool Partial, string[]? Errors, string? ScannerId,
        string[]? ScannerTags, Dictionary<string, string[]>? Managed, Dictionary<string, string[]>? Scanners,
        Dictionary<string, ServerUninstallDocker.Volume>? Volumes, Dictionary<string, DockerNetwork>? Networks);
    private sealed record DockerNetwork(string Name, string? Proof);
}
