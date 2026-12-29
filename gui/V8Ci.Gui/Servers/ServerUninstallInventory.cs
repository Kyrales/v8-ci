using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.ProjectFiles;
using static V8Ci.Gui.Servers.ServerUninstallPlan;

namespace V8Ci.Gui.Servers;

internal sealed class ServerUninstallInventory(ServerProfile profile, IServerSsh ssh)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private const string StorageRoot = "/srv/v8-ci";

    internal async Task<Inventory> ReadAsync(CancellationToken ct)
    {
        var storage = await ReadStorageAsync(ct).ConfigureAwait(false);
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
                Mode = "containers", RequireLocal = true, Config = profile.DockerConfigPath, images.EngineId
            }, script, ct).ConfigureAwait(false);
            if (containers.Containers is null || containers.Partial || !containers.Local
                || !string.Equals(images.EngineId, containers.EngineId, StringComparison.Ordinal))
                throw new InvalidDataException("Список контейнеров неполный.");
            var items = images.Ids.Select(id => id == images.ScannerId && images.SharedIds.Contains(id)
                && images.ScannerTags is { Length: > 0 } tags
                ? new Resource("image", id, ServerUninstall.ScannerEvidencePrefix + JsonSerializer.Serialize(tags), [], null)
                : new Resource("image", id, "", [], "Принадлежность образа требует дополнительной проверки."));
            return storage with
            {
                EngineId = images.EngineId, Local = true,
                Items = ServerUninstallDocker.Merge([.. storage.Items, .. items], containers.Containers),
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
            var policyText = await ProbeAsync<string>(new { Mode = "policy", Path = policy, AllowedRoots = new[] { policy } }, fileScript, ct);
            foreach (var root in ServerProjectFilesTimers.PolicyRoots(policyText, strict: true))
                AddPath(root);
            if (ServerProjectFilesTimers.DurableLockRoot(policyText, strict: true) is { } locks)
                AddPath(locks);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or JsonException or ArgumentException)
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
                var dependencies = new[] { timer.Service, timer.ScriptPath }.OfType<string>().ToArray();
                items.Add(new("timer", timer.Unit, timer.Evidence ?? "", dependencies,
                    "Расположение и принадлежность службы требуют дополнительной проверки."));
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or JsonException)
        {
            errors.Add("Не удалось проверить задания автоматической очистки.");
        }

        return new(profile.HostKeyFingerprint, "", false, roots.ToArray(), items.ToArray(),
            errors.Distinct(StringComparer.Ordinal).ToArray());
    }

    private async Task<T> ProbeAsync<T>(object payload, string script, CancellationToken ct)
    {
        var argument = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(payload));
        var result = await ssh.RunAsync("python3 - " + ServerSsh.Quote(argument), ct, script, Timeout).WaitAsync(ct);
        if (result.ExitCode != 0)
            throw new IOException("Сервер не подтвердил успешное обследование.");
        return JsonSerializer.Deserialize<T>(result.Output, Json)
            ?? throw new InvalidDataException("Отсутствует результат обследования сервера.");
    }

    private sealed record TimerReport(Timer[]? Timers, string[]? Errors);
    private sealed record Timer(string Unit, string Service, string? ScriptPath, string? Evidence);
    private sealed record DockerReport(string EngineId, bool Local, string[]? Ids, string[]? SharedIds,
        ServerUninstallDocker.Container[]? Containers, bool Partial, string[]? Errors, string? ScannerId, string[]? ScannerTags);
}
