using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerUninstallPlan;

namespace V8Ci.Gui.Servers;

internal sealed class ServerUninstall(ServerProfile profile, IServerSsh ssh)
{
    internal const string ScannerEvidencePrefix = "scanner:";
    internal const string TimerEvidencePrefix = "timer:";
    internal const string ImageEvidencePrefix = "image:";
    internal const string OfflineImageEvidencePrefix = "offline-image:";
    internal const string DockerResourceEvidencePrefix = "docker-resource:";
    private const string DistributionEvidencePrefix = "distribution:";
    private const string InstallationEvidencePrefix = "installation:";
    private const string OrphanEvidencePrefix = "orphan:";
    private const string RunEvidencePrefix = "run:";
    private bool StandardPaths => profile.BinaryPath == "/usr/local/bin/v8-ci"
        && profile.PolicyPath == "/srv/v8-ci/policy.yaml" && profile.StateRoot == "/srv/v8-ci";
    private sealed record SavedBase(string Path, string? Scope, string Sha256);
    internal sealed record UninstallReport(string[] Removed, Resource[] Preserved, bool Verified, string[] Issues);

    internal async Task<UninstallPlan> PreviewAsync(CancellationToken ct)
    {
        var inventory = await new ServerUninstallInventory(profile, ssh).ReadAsync(ct);
        try
        {
            var inspectInstallation = inventory.Items.Where(item => item.Kind == "timer")
                .All(item => item.KeepReason is null);
            var initialPlan = Build(inventory);
            var report = await ReadFilesAsync(new
            {
                Mode = "inventory", inventory.EngineId, StandardPaths, InspectInstallation = inspectInstallation,
                profile.BinaryPath, profile.PolicyPath, profile.StateRoot, profile.Username,
                inventory.ManagedRoots,
                Sweep = ServerDirectCleanup.Sweep.ReplaceLineEndings("\n"),
                Services = inventory.Items.Where(item => item.Kind == "timer").SelectMany(item => item.Dependencies)
                    .Where(dependency => dependency.EndsWith(".service", StringComparison.Ordinal)),
                BootstrapPolicyHash = new ServerAutoClean(ssh, profile).BootstrapPolicyHash,
                Images = initialPlan.Keep.Where(item => item.Kind == "image").Select(item => item.Id),
                Bases = await ReadSavedBasesAsync(ct)
            }, ct);
            if (report.Issue is { } issue)
                return Build(inventory with { Errors = [.. inventory.Errors, issue] });
            var protectedPaths = report.ProtectedPaths ?? [];
            var resources = DescribeFiles(report.Files, DistributionEvidencePrefix)
                .Concat(DescribeFiles(report.Installation ?? [], InstallationEvidencePrefix)
                    .Select(item => item with { KeepReason = report.InstallationKeepReason }))
                .Concat(DescribeFiles(report.Orphaned ?? [], OrphanEvidencePrefix).Select(item => item with
                {
                    Dependencies = report.Orphaned!.Keys.Where(path => path != item.Id).ToArray()
                }))
                .Concat((report.PreservedFiles ?? []).Select(pair =>
                    new Resource("path", pair.Key, "", [], pair.Value)))
                .Concat((report.Runs ?? []).Select(pair => pair.Value.ValueKind == JsonValueKind.Null
                    ? new Resource("path", pair.Key, "", [], "В каталоге запуска есть новые или изменённые данные.")
                    : new Resource("path", pair.Key, RunEvidencePrefix + pair.Value.GetRawText(), [],
                        pair.Value.GetProperty("Ancillary").EnumerateArray().Any(file => inventory.Containers.Any(container =>
                            container.BindSources.Any(source => file.GetString() is { } path &&
                                ServerUninstallDocker.Overlap(source, path)))
                            || protectedPaths.Any(source => file.GetString() is { } path &&
                                ServerUninstallDocker.Overlap(source, path)))
                            ? "Служебные файлы запуска используются Docker." : null)));
            if (report.PreservedPolicy is { } policy)
                resources = resources.Append(new Resource("path", policy, "", [],
                    "Принадлежность файла политики установке v8-ci не подтверждена."));
            var items = inventory.Items.Where(item => item.Kind != "container" &&
                    (item.Kind != "path" || report.Runs?.ContainsKey(item.Id) != true))
                .Select(item => item.Kind == "timer" && item.KeepReason is null
                    && protectedPaths.Concat(inventory.Containers.SelectMany(container => container.BindSources))
                        .Any(source => item.Dependencies.Append(item.Id).Any(path =>
                            ServerUninstallDocker.Overlap(source,
                                path.StartsWith('/') ? path : "/etc/systemd/system/" + path)))
                    ? item with { KeepReason = "Файлы задания используются Docker." } : item)
                .ToArray();
            if (report.Recovery)
                items = items.Select(item => item with
                {
                    KeepReason = item.KeepReason ?? "Сначала завершите ранее начатое удаление запуска."
                }).ToArray();
            if (items.Any(item => item.Kind == "timer" && item.KeepReason is not null))
                resources = resources.Where(item => !item.Evidence.StartsWith(InstallationEvidencePrefix, StringComparison.Ordinal));
            resources = resources.Select(item => item.Id.EndsWith("/.v8-ci-owner", StringComparison.Ordinal)
                && inventory.Containers.Any(container => container.BindSources.Any(source =>
                    ServerUninstallDocker.Overlap(source, item.Id[..item.Id.LastIndexOf('/')])))
                    ? item with { KeepReason = "Каталог используется контейнером." } : item);
            resources = resources.Select(item => protectedPaths.Any(source =>
                    ServerUninstallDocker.Overlap(source, item.Id))
                ? item with { KeepReason = "Путь используется контейнером или томом Docker." } : item);
            var combined = inventory with
            {
                Items = ServerUninstallDocker.Merge([.. items, .. resources],
                    report.Recovery ? inventory.Containers.Select(container => container with { Evidence = null })
                        : inventory.Containers, inventory.Volumes)
            };
            var plan = Build(combined);
            if (plan.Keep.Any(item => item.Kind == "path" &&
                    item.Id.StartsWith("/srv/v8-ci/inputs/software/", StringComparison.Ordinal)))
            {
                combined = combined with { Items = combined.Items.Select(item =>
                    item.Id is "/srv/v8-ci/inputs/software/.manifest.json" or
                        "/srv/v8-ci/inputs/software/.v8-ci-owner" or "/srv/v8-ci/inputs/software/system/.v8-ci-managed"
                        ? item with { KeepReason = "Описание сохраняемого каталога дистрибутивов." } : item).ToArray() };
                plan = Build(combined);
            }
            return plan.Keep.Any(item => item.Evidence.StartsWith(InstallationEvidencePrefix, StringComparison.Ordinal))
                ? Build(combined with { Items = combined.Items.Select(item =>
                    item.Evidence.StartsWith(InstallationEvidencePrefix, StringComparison.Ordinal)
                        ? item with { KeepReason = "Часть установки используется сохраняемым ресурсом." } : item).ToArray() })
                : plan;
        }
        catch (Exception error) when (error is IOException or JsonException or TimeoutException or ArgumentException)
        {
            return Build(inventory with { Errors = [.. inventory.Errors, "Не удалось проверить каталог дистрибутивов."] });
        }
    }

    private static IEnumerable<Resource> DescribeFiles(Dictionary<string, JsonElement> files, string evidence)
    {
        static (long Device, long Inode) Identity(JsonElement file) =>
            (file[1][0].GetInt64(), file[1][1].GetInt64());
        var locks = files.Where(pair => pair.Key.EndsWith(".lock", StringComparison.Ordinal))
            .ToLookup(pair => Identity(pair.Value), pair => pair.Key);
        foreach (var (path, file) in files)
        {
            string[] aliases = path.EndsWith(".lock", StringComparison.Ordinal)
                ? locks[Identity(file)].Where(alias => alias != path).ToArray() : [];
            yield return new("path", path, evidence + file.GetRawText(), aliases, null);
        }
    }

    private async Task<SavedBase[]> ReadSavedBasesAsync(CancellationToken ct)
    {
        var saved = ServerProjectProfiles.Configurations(profile)
            .SelectMany(configuration => configuration.DistributionCleanupInputs
                .Prepend(configuration.ImageInputs).OfType<RemoteImageInputs>())
            .Select(inputs => inputs.Base).Distinct();
        var result = new List<SavedBase>();
        foreach (var input in saved)
        {
            if (input.ExistingServerPath is not { } path
                || !path.StartsWith("/srv/v8-ci/inputs/", StringComparison.Ordinal))
                continue;
            var digest = input.ContentSha256;
            if (digest is null && Path.IsPathFullyQualified(input.LocalPath) && File.Exists(input.LocalPath))
            {
                try
                {
                    await using var stream = File.OpenRead(input.LocalPath);
                    digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
            }
            if (digest is not null)
                result.Add(new(path, input.StorageScope, digest.ToLowerInvariant()));
        }
        return result.Distinct().OrderBy(item => item.Path, StringComparer.Ordinal).ToArray();
    }

    internal async Task<UninstallReport> ExecuteAsync(UninstallPlan approved, CancellationToken ct)
    {
        if (approved.Blockers.Length != 0 || approved.Remove.Length == 0)
            throw new InvalidOperationException("Нет однозначно подтверждённого списка удаления.");

        var scanners = approved.Remove.Where(item => item.Kind == "image"
            && item.Evidence.StartsWith(ScannerEvidencePrefix, StringComparison.Ordinal)).ToArray();
        var files = approved.Remove.Where(item => item.Kind == "path"
            && item.Evidence.StartsWith(DistributionEvidencePrefix, StringComparison.Ordinal)).ToArray();
        var installation = approved.Remove.Where(item => item.Kind == "path"
            && item.Evidence.StartsWith(InstallationEvidencePrefix, StringComparison.Ordinal)).ToArray();
        var orphaned = approved.Remove.Where(item => item.Kind == "path"
            && item.Evidence.StartsWith(OrphanEvidencePrefix, StringComparison.Ordinal)).ToArray();
        var runs = approved.Remove.Where(item => item.Kind == "path"
            && item.Evidence.StartsWith(RunEvidencePrefix, StringComparison.Ordinal)).ToArray();
        var timers = approved.Remove.Where(item => item.Kind == "timer"
            && item.Evidence.StartsWith(TimerEvidencePrefix, StringComparison.Ordinal)).ToArray();
        var images = approved.Remove.Where(item => item.Kind == "image" &&
            (item.Evidence.StartsWith(ImageEvidencePrefix, StringComparison.Ordinal)
                || item.Evidence.StartsWith(OfflineImageEvidencePrefix, StringComparison.Ordinal)))
            .OrderBy(item => item.Evidence.StartsWith(OfflineImageEvidencePrefix, StringComparison.Ordinal)).ToArray();
        var dockerResources = approved.Remove.Where(item => item.Kind is "container" or "volume" or "network"
            && item.Evidence.StartsWith(DockerResourceEvidencePrefix, StringComparison.Ordinal)).ToArray();
        if (scanners.Length + files.Length + timers.Length + images.Length + installation.Length
            + dockerResources.Length + orphaned.Length + runs.Length
            != approved.Remove.Length)
            throw new InvalidOperationException("Для этого ресурса безопасное удаление ещё не поддерживается.");

        var current = await PreviewAsync(ct);
        if (!string.Equals(current.Fingerprint, approved.Fingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("Состав ресурсов изменился. Проверьте обновлённый список.");

        var engineId = approved.Source.EngineId;
        var imageRequests = new List<object>();
        foreach (var scanner in scanners)
            imageRequests.Add(new
            {
                Mode = "remove-scanner", RequireLocal = true, Config = profile.DockerConfigPath,
                EngineId = engineId, ScannerId = scanner.Id,
                ScannerTags = JsonSerializer.Deserialize<string[]>(scanner.Evidence[ScannerEvidencePrefix.Length..])
            });
        foreach (var image in images)
            imageRequests.Add(new
            {
                Mode = "remove-managed-image", RequireLocal = true, Config = profile.DockerConfigPath,
                EngineId = engineId, ImageId = image.Id,
                Tags = JsonSerializer.Deserialize<string[]>(image.Evidence[(image.Evidence.IndexOf(':') + 1)..])
            });

        var report = await ReadFilesAsync(new
        {
            Mode = "apply",
            EngineId = engineId,
            StandardPaths,
            profile.BinaryPath, profile.PolicyPath, profile.StateRoot, profile.Username,
            current.Source.ManagedRoots,
            Sweep = ServerDirectCleanup.Sweep.ReplaceLineEndings("\n"),
            BootstrapPolicyHash = new ServerAutoClean(ssh, profile).BootstrapPolicyHash,
            Bases = await ReadSavedBasesAsync(ct),
            Timers = timers.Select(item => JsonSerializer.Deserialize<JsonElement>(item.Evidence[TimerEvidencePrefix.Length..])),
            Images = imageRequests,
            DockerResources = dockerResources.Select(item => new
            {
                Mode = "remove-docker-resource", RequireLocal = true, Config = profile.DockerConfigPath,
                EngineId = engineId, Kind = item.Kind, ResourceId = item.Id,
                NetworkScope = ServerUninstallInventory.NetworkScope(profile),
                ApprovedContainers = dockerResources.Where(resource => resource.Kind == "container").Select(resource => resource.Id),
                Proof = item.Evidence[DockerResourceEvidencePrefix.Length..]
            }),
            ImageScript = DockerRecipeTemplate.Render("project-files-images.py", new Dictionary<string, string>(), false),
            Installation = installation.ToDictionary(item => item.Id, item =>
                JsonSerializer.Deserialize<JsonElement>(item.Evidence[InstallationEvidencePrefix.Length..])),
            Orphaned = orphaned.ToDictionary(item => item.Id, item =>
                JsonSerializer.Deserialize<JsonElement>(item.Evidence[OrphanEvidencePrefix.Length..])),
            Runs = runs.ToDictionary(item => item.Id, item =>
                JsonSerializer.Deserialize<JsonElement>(item.Evidence[RunEvidencePrefix.Length..])),
            Files = files.ToDictionary(item => item.Id, item =>
                JsonSerializer.Deserialize<JsonElement>(item.Evidence[DistributionEvidencePrefix.Length..]))
        }, ct);
        var after = await PreviewAsync(ct);
        var verified = ServerUninstallVerification.Verify(approved, after.Source);
        string[] issues = report.Issue is { } issue ? [issue, .. after.Blockers] : after.Blockers;
        var newCandidates = after.Remove.Select(item => item with
        {
            KeepReason = "Объект остался после операции. Проверьте новый список перед удалением."
        });
        var preservedBases = approved.Keep.Where(item => item.Kind == "path"
            && item.Id.StartsWith("/srv/v8-ci/inputs/", StringComparison.Ordinal)
            && (item.Id.EndsWith(".dt", StringComparison.OrdinalIgnoreCase)
                || item.Id.EndsWith("/1Cv8.1CD", StringComparison.Ordinal)));
        return new(report.Removed, after.Keep.Concat(preservedBases).Concat(newCandidates).Concat(verified.Remaining)
            .DistinctBy(item => (item.Kind, item.Id)).ToArray(), verified.Complete && issues.Length == 0
                && report.Removed.Length == approved.Remove.Length, issues);
    }

    private async Task<FileReport> ReadFilesAsync(object payload, CancellationToken ct)
    {
        var script = DockerRecipeTemplate.Render("uninstall-files.py", new Dictionary<string, string>(), false);
        const string launcher = "import json, sys; request = json.loads(sys.stdin.buffer.readline()); exec(sys.stdin.buffer.read())";
        var input = JsonSerializer.Serialize(payload) + "\n" + script;
        var command = (ServerUninstallInventory.RootPython + " -c " + ServerSsh.Quote(launcher)).ReplaceLineEndings("\n");
        var result = await ssh.RunAsync(command, ct, input, TimeSpan.FromMinutes(10));
        if (result.ExitCode != 0)
            throw new IOException("Сервер не подтвердил состояние файлов и заданий.");
        var report = JsonSerializer.Deserialize<FileReport>(result.Output);
        if (report?.Files is null || report.Removed is null)
            throw new IOException("Отчёт о дистрибутивах неполный.");
        return report;
    }

    private sealed record FileReport(Dictionary<string, JsonElement> Files, string[] Removed, string? Issue,
        Dictionary<string, JsonElement>? Installation, Dictionary<string, JsonElement>? Orphaned,
        Dictionary<string, JsonElement>? Runs, string? InstallationKeepReason,
        string[]? ProtectedPaths, string? PreservedPolicy, bool Recovery, Dictionary<string, string>? PreservedFiles);
}
