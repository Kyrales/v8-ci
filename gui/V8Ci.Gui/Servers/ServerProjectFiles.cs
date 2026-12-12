using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using V8Ci.Gui.Docker;
using V8Ci.Gui.ProjectFiles;

namespace V8Ci.Gui.Servers;

internal sealed class ServerProjectFiles
{
    private const string StorageRoot = "/srv/v8-ci";
    private readonly ServerProfile profile;
    private readonly LocalProjectKey project;
    private readonly IServerSsh ssh;
    private readonly TimeSpan timeout;
    private readonly string owner;
    private readonly string? projectName;
    private readonly Dictionary<string, ServerProfile> projects;
    private readonly HashSet<string> recursive = new(StringComparer.Ordinal);
    private HashSet<string> knownAllowed = [];
    private HashSet<string> knownManaged = [];
    private IReadOnlyList<ServerProjectFilesTimers.RetentionRule> knownRetention = [];
    private ProjectFilesSnapshot? knownLayout;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    internal ServerProjectFiles(ServerProfile profile, LocalProjectKey project, IServerSsh ssh, TimeSpan? timeout = null, string? projectName = null)
    {
        // Deep-copy persisted collections as well as the selected profile before background work starts.
        this.profile = JsonSerializer.Deserialize<ServerProfile>(JsonSerializer.Serialize(profile))! with { ProjectScope = profile.ProjectScope };
        this.project = project.Canonical();
        this.ssh = ssh;
        this.timeout = timeout ?? TimeSpan.FromSeconds(45);
        owner = project.ProjectId;
        this.projectName = projectName;
        var currentKey = ServerProjectProfiles.Key(project);
        projects = [];
        foreach (var key in profile.ProjectBindings.Keys.Append(currentKey).Distinct())
        {
            try
            {
                var parts = JsonSerializer.Deserialize<string[]>(key);
                if (parts is { Length: 2 }) projects[key] = ServerProjectProfiles.ForProject(this.profile, new(parts[0], parts[1]));
            }
            catch (Exception error) when (error is JsonException or ArgumentException) { }
        }
        projects[currentKey] = this.profile;
    }

    internal ProjectFilesSnapshot KnownPaths()
    {
        recursive.Clear();
        var state = ServerSsh.ValidateAbsolutePath(profile.StateRoot).TrimEnd('/');
        var roots = new List<ProjectFileNode>();
        Insert(roots, new("v8-ci", StorageRoot, ProjectFileKind.Directory));
        if (state != StorageRoot) Insert(roots, new(state.Split('/').Last(), state, ProjectFileKind.Directory));
        void Add(string path, string description, string? projectOwner = null, bool scan = false,
            ProjectFileCleanup cleanup = ProjectFileCleanup.None, string rule = "", ProjectFileKind? kind = null)
        {
            ServerSsh.ValidateAbsolutePath(path);
            var file = path == profile.BinaryPath || path == profile.PolicyPath || path.EndsWith(".dt", StringComparison.Ordinal)
                || path.EndsWith(".1CD", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/v8-runner", StringComparison.Ordinal);
            var node = new ProjectFileNode(path.Split('/').Last(), path, kind ?? (file ? ProjectFileKind.File : ProjectFileKind.Directory))
            { Owner = projectOwner, Description = description, Cleanup = cleanup, CleanupRule = rule };
            Insert(roots, node);
            if (scan && !file) recursive.Add(path);
        }
        Add(StorageRoot + "/inputs", "Исходные файлы для сборки образов");
        Add(StorageRoot + "/inputs/software", "Общие дистрибутивы для сборки", scan: true);
        foreach (var component in new[] { "platform", "edt", "v8-runner" })
            Add(StorageRoot + "/inputs/software/" + component, component == "v8-runner" ? "Дистрибутив запуска" : component == "edt" ? "Дистрибутивы EDT" : "Дистрибутивы платформы 1С",
                cleanup: profile.DoNotStoreDistributions ? ProjectFileCleanup.Contents : ProjectFileCleanup.None,
                rule: profile.DoNotStoreDistributions ? "3. Неиспользуемые дистрибутивы после подтверждённой сборки или доставки и при подключении" : "");
        Add(StorageRoot + "/inputs/software/system", "Astra Linux, пакеты и шрифты",
            cleanup: profile.ServerWithoutInternet && profile.DoNotStoreSystemDistributions ? ProjectFileCleanup.Contents : ProjectFileCleanup.None,
            rule: profile.ServerWithoutInternet && profile.DoNotStoreSystemDistributions ? "4. Неиспользуемые системные дистрибутивы после сборки или доставки" : "");
        Add(StorageRoot + "/offline-cache/files", "Прежний кеш загрузок", scan: true);
        Add(StorageRoot + "/offline-cache/images", "Идентификаторы образов для сборки без интернета", scan: true);
        Add(StorageRoot + "/ci-image-builds", "Операции сборки образов по проектам");
        Add(state + "/direct", "Запуски по SSH");
        Add(state + "/locks/direct", "Блокировки SSH-запусков", scan: true);
        Add(state + "/direct-locks", "Прежние блокировки SSH-запусков", scan: true);
        Add(StorageRoot + "/registry-client", "Клиентская конфигурация реестра, только метаданные", scan: true);
        foreach (var name in new[] { "inputs.lock", "system-inputs.lock", "software-manifest.lock", "layout.lock" })
            Add(StorageRoot + "/locks/" + name, "Блокировка подготовки и публикации компонентов", kind: ProjectFileKind.File);
        Add(StorageRoot + "/locks/scanners/sonarsource/sonar-scanner-cli/latest.lock", "Блокировка обновления SonarScanner", kind: ProjectFileKind.File);
        Add(profile.BinaryPath, "Установленный v8-ci");
        Add(profile.PolicyPath, "Политика v8-ci");
        foreach (var (key, saved) in projects)
        {
            var projectOwner = ProjectId(key);
            if (saved.GitLabActivationLockPath is { Length: > 0 } activation) Add(activation, "Блокировка активации CI", projectOwner);
            foreach (var inputs in new[] { saved.ImageInputs, saved.PendingImageInputs }.OfType<RemoteImageInputs>())
            {
                if (inputs.Base.ExistingServerPath is { } basePath) Add(basePath, "База для сборки образа", projectOwner);
                foreach (var input in new[] { inputs.Platform, inputs.Edt }.OfType<RemoteImageInput>())
                    if (input.ExistingServerPath is { } path) Add(path, "Сохранённый дистрибутив", scan: false);
                if (inputs.RunnerServerPath is { } runner) Add(runner, "Дистрибутив запуска");
            }
        }
        roots.Add(new("Образы", null, ProjectFileKind.Images) { Description = WorkingReference is null ? "Рабочий образ проекта не выбран" : "Проверяем рабочий образ проекта" });
        return knownLayout = new(owner, roots) { CleanupRules = Rules() };
    }

    private IReadOnlyList<string> Rules()
    {
        var rules = new List<string>
        {
            "1. Автоматически очищать старые данные v8-ci. Проверяем расписания CI и SSH…",
            "2. Временные файлы сборки и прежний кеш загрузок. При штатном обслуживании очищаются подтверждённые временные данные завершённых операций в /srv/v8-ci/ci-image-builds/ и управляемые записи /srv/v8-ci/offline-cache/files/, когда нет активных потребителей."
        };
        if (profile.DoNotStoreDistributions) rules.Add("3. Включено «Не хранить дистрибутивы 1С на сервере». Неиспользуемые копии /srv/v8-ci/inputs/software/platform/, edt/ и v8-runner/ очищаются после подтверждённой сборки или доставки и при подключении, если ранее собранный образ найден. Активная операция откладывает очистку.");
        if (profile.ServerWithoutInternet && profile.DoNotStoreSystemDistributions) rules.Add("4. Включены «Сервер без интернета» и «Не хранить системные дистрибутивы для образа на сервере». Неиспользуемые файлы /srv/v8-ci/inputs/software/system/ очищаются при тех же событиях.");
        return rules;
    }

    internal async IAsyncEnumerable<ProjectFilesSnapshot> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var snapshot = KnownPaths();
        knownRetention = [];
        IReadOnlyList<ServerProjectFilesTimers.RetentionRule> retentionRoots = [];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(timeout);
        var updates = Channel.CreateBounded<Func<ProjectFilesSnapshot, ProjectFilesSnapshot>>(new BoundedChannelOptions(8)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        async Task Run(Func<CancellationToken, Task> work)
        {
            try { await work(stop.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or OperationCanceledException or JsonException or InvalidOperationException) { }
        }
        ValueTask Publish(Func<ProjectFilesSnapshot, ProjectFilesSnapshot> update) => updates.Writer.WriteAsync(update, stop.Token);
        var tasks = new[]
        {
            Run(token => ReadFiles(snapshot, Publish, token)),
            Run(token => ReadImages(Publish, token)),
            Run(async token =>
            {
                var status = await ServerProjectFilesTimers.ReadStatusAsync(ssh, profile, timeout, token).ConfigureAwait(false);
                var script = DockerRecipeTemplate.Render("project-files.py", new Dictionary<string, string>(), false);
                var services = new List<ProjectFileNode>();
                foreach (var service in status.ServicePaths)
                {
                    var value = service;
                    try
                    {
                        var package = await ReadPackage(new { Mode = "metadata", service.Path, Scan = false, Offset = 0, AllowedRoots = new[] { service.Path } }, script, token).ConfigureAwait(false);
                        var measured = package.Nodes.SingleOrDefault(node => node.Path == service.Path);
                        if (measured is not null) value = service with { Bytes = measured.Bytes, Modified = measured.Modified, Measurement = measured.Measurement };
                    }
                    catch (IOException) { value = service with { Measurement = ProjectFileMeasurement.Unavailable }; }
                    services.Add(value);
                }
                await Publish(current =>
                {
                    retentionRoots = status.Rules;
                    knownRetention = status.Rules;
                    var roots = current.Roots;
                    foreach (var service in services) roots = WithInserted(roots, service);
                    return current with { Roots = roots, CleanupRules = new[] { status.Description }.Concat(current.CleanupRules.Skip(1)).ToArray() };
                });
            })
        };
        _ = Task.WhenAll(tasks).ContinueWith(_ => updates.Writer.TryComplete(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        await foreach (var update in updates.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            snapshot = update(snapshot);
            snapshot = snapshot with { Roots = ApplyRetention(snapshot.Roots, retentionRoots) };
            yield return snapshot with { CleanupPaths = CleanupPaths(snapshot.Roots, retentionRoots) };
        }
        ct.ThrowIfCancellationRequested();
        yield return snapshot with
        {
            Roots = Finish(snapshot.Roots), CleanupPaths = CleanupPaths(snapshot.Roots, retentionRoots),
            CleanupRules = snapshot.CleanupRules.Select(rule => rule.Replace("Проверяем расписания CI и SSH…", "Расписание недоступно", StringComparison.Ordinal)).ToArray()
        };
    }

    private IReadOnlyList<ProjectCleanupPath> CleanupPaths(IReadOnlyList<ProjectFileNode> roots,
        IReadOnlyList<ServerProjectFilesTimers.RetentionRule> retention)
    {
        var candidates = new HashSet<string>(retention.Select(rule => rule.Root.TrimEnd('/')), StringComparer.Ordinal)
        { StorageRoot + "/ci-image-builds", StorageRoot + "/offline-cache/files" };
        if (profile.DoNotStoreDistributions)
            foreach (var component in new[] { "platform", "edt", "v8-runner" }) candidates.Add(StorageRoot + "/inputs/software/" + component);
        if (profile.ServerWithoutInternet && profile.DoNotStoreSystemDistributions) candidates.Add(StorageRoot + "/inputs/software/system");
        return Flatten(roots).Where(node => node.Kind == ProjectFileKind.Directory && node.Path is not null
                && node.Measurement == ProjectFileMeasurement.Complete && candidates.Contains(node.Path))
            .Select(node => new ProjectCleanupPath(node.Path!, node.Path!, "")).DistinctBy(item => item.Path).ToArray();
    }

    private sealed record ImagesPackage(string EngineId, string[] Ids, string[] SharedIds, JsonElement Images, bool Partial, Dictionary<string,string>? ListedSizes = null);

    private const string RetentionCleanupRule = "1. Старые завершённые запуски удаляются по подтверждённому расписанию. Активные запуски пропускаются.";

    private static IReadOnlyList<ProjectFileNode> ApplyRetention(IReadOnlyList<ProjectFileNode> nodes, IReadOnlyList<ServerProjectFilesTimers.RetentionRule> roots) => nodes.Select(node =>
    {
        var current = node with { Children = ApplyRetention(node.Children, roots) };
        if (RetainedBy(current, roots))
            return current with { Cleanup = ProjectFileCleanup.Directory, CleanupRule = RetentionCleanupRule };
        return current.CleanupRule == RetentionCleanupRule
            ? current with { Cleanup = ProjectFileCleanup.None, CleanupRule = "" }
            : current;
    }).ToArray();

    private static bool RetainedBy(ProjectFileNode node, IReadOnlyList<ServerProjectFilesTimers.RetentionRule> rules) =>
        node.RetentionRoot is { } root && node.RetentionTimestamp is { } timestamp
        && rules.Any(rule => rule.Root == root && timestamp < DateTimeOffset.UtcNow - rule.Age);

    private async Task ReadImages(Func<Func<ProjectFilesSnapshot, ProjectFilesSnapshot>, ValueTask> publish, CancellationToken ct)
    {
        var script = DockerRecipeTemplate.Render("project-files-images.py", new Dictionary<string, string>(), false);
        async Task<ImagesPackage> Read(string mode, string[] ids, string? engine)
        {
            var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { Mode = mode, Ids = ids, EngineId = engine, Config = profile.DockerConfigPath }));
            var result = await ssh.RunAsync("# v8-ci-project-files-docker-inspect\npython3 - " + ServerSsh.Quote(payload), ct, script, timeout).WaitAsync(ct).ConfigureAwait(false);
            if (result.ExitCode != 0) throw new IOException("Docker недоступен");
            return JsonSerializer.Deserialize<ImagesPackage>(result.Output, Json) ?? throw new IOException("Docker недоступен");
        }
        var catalog = await Read("list", [], null).ConfigureAwait(false);
        var bindings = ImageBindings(catalog.EngineId);
        var nodes = new List<ProjectFileNode>();
        var partial = catalog.Partial;
        ValueTask PublishImages(ProjectFileMeasurement state)
        {
            var ready = nodes.ToArray();
            return publish(current => current with
            {
                Roots = current.Roots.Select(node => node.Kind == ProjectFileKind.Images
                    ? node with { Children = ready, Measurement = state,
                        Description = WorkingReference is null ? "Рабочий образ проекта не выбран"
                            : ready.Any(image => image.IsWorkingImage) ? ""
                            : state == ProjectFileMeasurement.Pending ? "Проверяем рабочий образ проекта"
                            : "Выбранный рабочий образ отсутствует или его принадлежность не подтверждена" } : node).ToArray()
            });
        }
        await PublishImages(ProjectFileMeasurement.Pending);
        foreach (var ids in catalog.Ids.Chunk(16))
        {
            try
            {
                var inspected = await Read("inspect", ids, catalog.EngineId).ConfigureAwait(false);
                if (inspected.EngineId != catalog.EngineId) throw new IOException("Docker Engine изменился");
                nodes.AddRange(ProjectFilesImages.Read(inspected.Images.GetRawText(), owner, bindings, ImageLabels(), catalog.SharedIds,
                    projectName is null ? null : projects.GroupBy(pair => ProjectId(pair.Key)).ToDictionary(group => group.Key,
                        group => group.Key == owner ? projectName : group.First().Value.ImageInputs?.ProjectName ?? System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(JsonSerializer.Deserialize<string[]>(group.First().Key)![1])) ?? ""),
                    catalog.ListedSizes?.ToDictionary(pair => pair.Key, pair => DockerImageSize.Parse(pair.Value), StringComparer.Ordinal)));
                nodes = nodes.DistinctBy(node => node.Path, StringComparer.Ordinal).ToList();
                partial |= inspected.Partial;
                await PublishImages(ProjectFileMeasurement.Pending);
            }
            catch (IOException) { partial = true; }
        }
        await PublishImages(partial ? ProjectFileMeasurement.Partial : ProjectFileMeasurement.Complete);
    }

    private string? WorkingReference => ServerRunImages.Get(profile, project);

    private IReadOnlyDictionary<string, IReadOnlyList<ProjectImageBinding>> ImageBindings(string engineId)
    {
        var result = new Dictionary<string, IReadOnlyList<ProjectImageBinding>>();
        foreach (var (key, saved) in projects)
        {
            var bindings = new List<ProjectImageBinding>();
            var currentConfiguration = key == ServerProjectProfiles.Key(project);
            if (profile.DirectImages.TryGetValue(key, out var direct) && !string.IsNullOrEmpty(direct.Id))
                bindings.Add(new(direct.Reference, direct.Id, currentConfiguration && string.IsNullOrEmpty(saved.CiProvider), false));
            if (saved.LastBuiltImage is { } built && saved.LastBuiltImageId is { } builtId)
                bindings.Add(new(built, builtId, currentConfiguration && saved.WorkingImage == built, false));
            if (saved.RollbackImage is { } previous && (saved.RollbackImageId ?? saved.RollbackImageDigest) is { } previousId)
                bindings.Add(new(previous, previousId, false, false));
            if (saved.LocalImageDelivery is { Stage: "delivered", DeliveredImage: { ImageId: { Length: > 0 } deliveredId } delivered, RemoteEngineId: { } deliveredEngine } checkpoint
                && deliveredEngine == engineId && checkpoint.Matches(saved, checkpoint.Project))
                bindings.Add(new(delivered.Reference, deliveredId, currentConfiguration && WorkingReference == delivered.Reference));
            if (currentConfiguration && WorkingReference is { } reference && !bindings.Any(binding => binding.Reference == reference && binding.Working))
                bindings.Add(new(reference, "", true, false));
            var projectOwner = ProjectId(key);
            result[projectOwner] = result.GetValueOrDefault(projectOwner, []).Concat(bindings).ToArray();
        }
        return result;
    }

    private IReadOnlyDictionary<string, string> ImageLabels() => projects
        .Where(pair => pair.Value.ImageInputs?.ProjectName is { Length: > 0 })
        .GroupBy(pair => ProjectImages.Identity(pair.Value.ImageInputs!.ProjectName!))
        .Where(group => group.Select(pair => ProjectId(pair.Key)).Distinct().Count() == 1)
        .ToDictionary(group => group.Key, group => ProjectId(group.First().Key));

    private async Task ReadFiles(ProjectFilesSnapshot initial, Func<Func<ProjectFilesSnapshot, ProjectFilesSnapshot>, ValueTask> publish, CancellationToken ct)
    {
        var script = DockerRecipeTemplate.Render("project-files.py", new Dictionary<string, string>(), false);
        var allowedRoots = new HashSet<string>(StringComparer.Ordinal)
        { StorageRoot, profile.StateRoot.TrimEnd('/'), profile.BinaryPath, profile.PolicyPath };
        var managedRoots = new HashSet<string>(StringComparer.Ordinal);
        var paths = Flatten(initial.Roots).Where(node => node.Path is not null).ToList();
        try
        {
            var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { Mode = "policy", Path = profile.PolicyPath }));
            var response = await ssh.RunAsync("# v8-ci-project-files-read-policy\npython3 - " + ServerSsh.Quote(payload), ct, script, timeout).WaitAsync(ct).ConfigureAwait(false);
            if (response.ExitCode == 0)
            {
                var text = JsonSerializer.Deserialize<string>(response.Output);
                if (ServerProjectFilesTimers.DurableLockRoot(text) is { } locks)
                {
                    allowedRoots.Add(locks.TrimEnd('/'));
                    var service = new ProjectFileNode("Общие блокировки CI", locks, ProjectFileKind.Directory)
                    { Description = "Блокировки из политики v8-ci" };
                    paths.Add(service);
                    recursive.Add(locks.TrimEnd('/'));
                    await publish(current => current with { Roots = WithInserted(current.Roots, service) });
                }
                foreach (var managed in ServerProjectFilesTimers.PolicyRoots(text))
                {
                    allowedRoots.Add(managed.TrimEnd('/'));
                    managedRoots.Add(managed.TrimEnd('/'));
                    var managedRoot = new ProjectFileNode(managed.TrimEnd('/').Split('/').Last(), managed.TrimEnd('/'), ProjectFileKind.Directory)
                    { Description = "Данные запусков CI" };
                    paths.Add(managedRoot);
                    await publish(current => current with { Roots = WithInserted(current.Roots, managedRoot) });
                    var identities = projects.Where(pair => pair.Value.ProjectUrl is { } url && V8Ci.Gui.Runs.ManagedHistoryIdentity.ValidProject(url))
                        .GroupBy(pair => pair.Value.ProjectUrl!, StringComparer.Ordinal)
                        .Where(group => group.Select(pair => ProjectId(pair.Key)).Distinct().Count() == 1);
                    foreach (var group in identities)
                    {
                        var entry = group.First();
                        var branch = new ProjectFileNode(group.Key, managed.TrimEnd('/') + "/" + Hash(group.Key), ProjectFileKind.Directory)
                        { Owner = ProjectId(entry.Key), Description = "Данные CI проекта", ChildrenComplete = false };
                        recursive.Add(branch.Path!);
                        paths.Add(branch);
                        await publish(current => current with { Roots = WithInserted(current.Roots, branch) });
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or JsonException) { }
        var discovery = projects.Select(pair => new
        {
            Owner = ProjectId(pair.Key), ProjectId = ProjectId(pair.Key),
            Scope = pair.Value.ProjectScope ?? pair.Value.ProjectUrl ?? BuildScope(pair.Value),
            InputScopes = new[]
            {
                Hash(BuildScope(pair.Value)),
                Hash(BuildScope(pair.Value) + "/" + pair.Key),
                pair.Value.ImageInputs?.Base.StorageScope
            }.OfType<string>().ToArray(),
            LegacyBuild = StorageRoot + "/ci-image-builds/" + BuildScope(pair.Value),
            LegacyDirect = profile.StateRoot.TrimEnd('/') + "/direct/" + ProjectId(pair.Key)
        }).ToArray();
        var (discovered, complete) = await ReadDiscovery(offset => new { Mode = "discover", Offset = offset,
            State = profile.StateRoot, Projects = discovery, AllowedRoots = allowedRoots.ToArray() }, script, ct).ConfigureAwait(false);
        foreach (var node in discovered)
        {
            if (node.Path is null || node.Owner is null || !projects.Keys.Any(key => ProjectId(key) == node.Owner)) continue;
            var accepted = node.Path.StartsWith(StorageRoot + "/ci-image-builds/", StringComparison.Ordinal)
                || node.Path.StartsWith(StorageRoot + "/inputs/", StringComparison.Ordinal) && !node.Path.StartsWith(StorageRoot + "/inputs/software", StringComparison.Ordinal)
                || node.Path.StartsWith(profile.StateRoot.TrimEnd('/') + "/direct/", StringComparison.Ordinal);
            if (!accepted) continue;
            recursive.Add(node.Path);
            paths.Add(node);
            await publish(current => current with { Roots = WithInserted(current.Roots, node) });
        }
        knownAllowed = allowedRoots; knownManaged = managedRoots;
        await ReadFileQueue(paths.Select(node => (node, recursive.Contains(node.Path!))), allowedRoots, managedRoots, publish, ct).ConfigureAwait(false);
        if (!complete)
            await publish(current => current with { Roots = IncompleteDiscovery(current.Roots) });
    }

    internal async Task<ProjectFilesSnapshot> RefreshDirectoryAsync(ProjectFilesSnapshot snapshot, ProjectFileNode directory, CancellationToken ct)
    {
        if (directory.Path is not { } path || directory.Kind != ProjectFileKind.Directory) return snapshot;
        var original = Flatten(snapshot.Roots).Single(node => node.Path == path);
        bool Inside(string child, string parent) => child == parent || child.StartsWith(parent.TrimEnd('/') + "/", StringComparison.Ordinal);
        var scoped = new[] { StorageRoot + "/inputs", StorageRoot + "/ci-image-builds", profile.StateRoot.TrimEnd('/') + "/direct" }
            .Concat(knownManaged).Where(root => Inside(root, path)).ToArray();
        var traverse = recursive.Any(root => Inside(path, root));
        var branch = traverse ? original with { Children = [], Bytes = null, HasDirectMeasurement = false } : original;
        if (scoped.Length > 0)
        {
            ProjectFileNode ClearScoped(ProjectFileNode node) => scoped.Contains(node.Path)
                ? node with { Children = knownLayout is null ? [] : Flatten(knownLayout.Roots).FirstOrDefault(known => known.Path == node.Path)?.Children ?? [], Bytes = 0, HasDirectMeasurement = false }
                : node with { Children = node.Children.Select(ClearScoped).ToArray() };
            branch = ClearScoped(branch);
        }
        var working = snapshot with { Roots = [branch] };
        var script = DockerRecipeTemplate.Render("project-files.py", new Dictionary<string,string>(), false);
        var (discovered, complete) = scoped.Length == 0 ? (Array.Empty<ProjectFileNode>(), true) : await ReadDiscovery(offset => new
        {
            Mode = "discover", Offset = offset, State = profile.StateRoot, AllowedRoots = knownAllowed.ToArray(), DiscoverRoots = scoped,
            Projects = projects.Select(pair => new
            {
                Owner = ProjectId(pair.Key), ProjectId = ProjectId(pair.Key), Scope = pair.Value.ProjectScope ?? pair.Value.ProjectUrl ?? BuildScope(pair.Value),
                InputScopes = new[] { Hash(BuildScope(pair.Value)), Hash(BuildScope(pair.Value) + "/" + pair.Key), pair.Value.ImageInputs?.Base.StorageScope }.OfType<string>().ToArray(),
                LegacyBuild = StorageRoot + "/ci-image-builds/" + BuildScope(pair.Value),
                LegacyDirect = profile.StateRoot.TrimEnd('/') + "/direct/" + ProjectId(pair.Key)
            }).ToArray()
        }, script, ct).ConfigureAwait(false);
        foreach (var node in discovered.Where(node => node.Path is not null && Inside(node.Path, path)
            && node.Owner is not null && projects.Keys.Any(key => ProjectId(key) == node.Owner)))
        { recursive.Add(node.Path!); working = working with { Roots = WithInserted(working.Roots, node) }; }
        // The known CI project branch remains valid even when it does not yet exist.
        foreach (var node in Flatten(original.Children).Where(node => node.Owner is not null && node.Path is not null
            && knownManaged.Any(root => node.Path[..node.Path.LastIndexOf('/')] == root)))
            working = working with { Roots = WithInserted(working.Roots, node with { Children = [] }) };
        var requests = traverse ? new[] { (branch, true) }
            : Flatten(working.Roots).Where(node => node.Path is not null).Select(node => (node, recursive.Contains(node.Path!))).ToArray();
        ValueTask Publish(Func<ProjectFilesSnapshot, ProjectFilesSnapshot> update) { working = update(working); return ValueTask.CompletedTask; }
        await ReadFileQueue(requests, knownAllowed, knownManaged, Publish, ct).ConfigureAwait(false);
        if (!complete) working = working with { Roots = IncompleteDiscovery(working.Roots) };
        var updated = ApplyRetention(Finish(working.Roots), knownRetention).Single(node => node.Path == path);
        var roots = ProjectFilesTree.ReplaceBranch(snapshot.Roots, updated);
        return snapshot with { Roots = roots, CleanupPaths = CleanupPaths(roots, knownRetention) };
    }

    private async Task ReadFileQueue(IEnumerable<(ProjectFileNode Node, bool Scan)> requests,
        HashSet<string> allowedRoots, HashSet<string> managedRoots,
        Func<Func<ProjectFilesSnapshot, ProjectFilesSnapshot>, ValueTask> publish, CancellationToken ct)
    {
        var script = DockerRecipeTemplate.Render("project-files.py", new Dictionary<string, string>(), false);
        var queue = new Queue<(ProjectFileNode Node, bool Scan, int Offset)>(requests.Select(request => (request.Node, request.Scan, 0)));
        var visited = new Dictionary<string, bool>(StringComparer.Ordinal);
        while (queue.TryDequeue(out var request))
        {
            ct.ThrowIfCancellationRequested();
            if (request.Offset == 0)
            {
                if (visited.TryGetValue(request.Node.Path!, out var scanned) && (scanned || !request.Scan)) continue;
                visited[request.Node.Path!] = request.Scan;
            }
            try
            {
                var response = await ReadPackage(new { Mode = "metadata", request.Node.Path, request.Scan, request.Offset, State = profile.StateRoot,
                    AllowedRoots = allowedRoots.ToArray(), ManagedRoots = managedRoots.ToArray(), ExpectedOwner = request.Node.Owner,
                    CiProjects = projects.Where(pair => ProjectId(pair.Key) == request.Node.Owner).Select(pair => pair.Value.ProjectUrl).OfType<string>().Distinct().ToArray()
                }, script, ct).ConfigureAwait(false);
                foreach (var measured in response.Nodes)
                {
                    if (measured.Path != request.Node.Path) continue;
                    var node = request.Node with { Bytes = measured.Bytes, Modified = measured.Modified, Measurement = measured.Measurement,
                        HasDirectMeasurement = measured.Kind == ProjectFileKind.File || measured.Bytes.HasValue,
                        ChildrenComplete = response.NextOffset is null,
                        Kind = measured.Measurement is ProjectFileMeasurement.Missing or ProjectFileMeasurement.Unavailable ? request.Node.Kind : measured.Kind,
                        Cleanup = measured.Cleanup != ProjectFileCleanup.None ? measured.Cleanup : request.Node.Cleanup,
                        CleanupRule = measured.CleanupRule.Length > 0 ? measured.CleanupRule : request.Node.CleanupRule,
                        RetentionRoot = measured.RetentionRoot, RetentionTimestamp = measured.RetentionTimestamp };
                    // These containers expose only confirmed project branches from discovery.
                    // A readable container with no matching project is an empty scoped view.
                    if (!request.Scan && measured.Kind == ProjectFileKind.Directory && measured.Measurement == ProjectFileMeasurement.Complete
                        && (node.Path == StorageRoot + "/ci-image-builds" || node.Path == profile.StateRoot.TrimEnd('/') + "/direct"
                            || managedRoots.Contains(node.Path!)))
                        node = node with { Bytes = 0, HasDirectMeasurement = false };
                    var children = new List<ProjectFileNode>();
                    foreach (var child in measured.Children)
                    {
                        if (child.Path is null || child.Path.Contains("/../", StringComparison.Ordinal)
                            || child.Path[..child.Path.LastIndexOf('/')] != request.Node.Path) continue;
                        var owned = child with { Owner = request.Node.Owner,
                            Measurement = child.Kind == ProjectFileKind.Directory && child.Measurement == ProjectFileMeasurement.Complete
                                ? ProjectFileMeasurement.Pending : child.Measurement };
                        children.Add(owned);
                        if (child.Kind == ProjectFileKind.Directory && child.Measurement != ProjectFileMeasurement.Unavailable)
                            queue.Enqueue((owned, true, 0));
                    }
                    await publish(current => current with { Roots = MergePacket(current.Roots, node, children) });
                }
                if (response.NextOffset is { } next && next > request.Offset) queue.Enqueue((request.Node, request.Scan, next));
            }
            catch (IOException)
            {
                var unavailable = request.Node with { Measurement = ProjectFileMeasurement.Unavailable,
                    ChildrenComplete = false, RetentionRoot = null, RetentionTimestamp = null };
                await publish(current => current with { Roots = Replace(current.Roots, unavailable) });
            }
        }
    }

    private sealed record Package(ProjectFileNode[] Nodes, int? NextOffset);
    private async Task<(ProjectFileNode[] Nodes, bool Complete)> ReadDiscovery(
        Func<int, object> request, string script, CancellationToken ct)
    {
        var nodes = new List<ProjectFileNode>();
        var offset = 0;
        try
        {
            while (true)
            {
                var page = await ReadPackage(request(offset), script, ct).ConfigureAwait(false);
                nodes.AddRange(page.Nodes);
                if (page.NextOffset is not { } next) return (nodes.ToArray(), true);
                if (next <= offset) break;
                offset = next;
            }
        }
        catch (Exception error) when (error is IOException or TimeoutException) { }
        return (nodes.ToArray(), false);
    }

    private IReadOnlyList<ProjectFileNode> IncompleteDiscovery(IEnumerable<ProjectFileNode> nodes) => nodes.Select(node =>
    {
        var children = IncompleteDiscovery(node.Children);
        if (node.Path == StorageRoot + "/inputs" || node.Path == StorageRoot + "/ci-image-builds"
            || node.Path == profile.StateRoot.TrimEnd('/') + "/direct")
            return node with { Children = children, ChildrenComplete = false, Measurement = ProjectFileMeasurement.Unavailable,
                Bytes = null, HasDirectMeasurement = false };
        return node with { Children = children };
    }).ToArray();
    private static string ProjectId(string key) => JsonSerializer.Deserialize<string[]>(key)![0];
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string BuildScope(ServerProfile value) => value.Id.ToString("N") + "/" + Hash(value.ProjectUrl ?? "");
    private async Task<Package> ReadPackage(object payload, string script, CancellationToken ct)
    {
        var argument = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(payload));
        var response = await ssh.RunAsync("# v8-ci-project-files-read\npython3 - " + ServerSsh.Quote(argument), ct, script, timeout).WaitAsync(ct).ConfigureAwait(false);
        if (response.ExitCode != 0) throw new IOException("Метаданные недоступны");
        return JsonSerializer.Deserialize<Package>(response.Output, Json) ?? throw new IOException("Метаданные недоступны");
    }

    private static IEnumerable<ProjectFileNode> Flatten(IEnumerable<ProjectFileNode> roots) => roots.SelectMany(node => new[] { node }.Concat(Flatten(node.Children)));
    private static IReadOnlyList<ProjectFileNode> Finish(IReadOnlyList<ProjectFileNode> nodes) => nodes.Select(node => node with
    { Measurement = node.Measurement == ProjectFileMeasurement.Pending
        ? node.Kind == ProjectFileKind.Images && node.Children.Count > 0 ? ProjectFileMeasurement.Partial : ProjectFileMeasurement.Unavailable
        : node.Measurement, Children = Finish(node.Children) }).ToArray();
    private static IReadOnlyList<ProjectFileNode> Replace(IReadOnlyList<ProjectFileNode> nodes, ProjectFileNode value) => nodes.Select(node =>
        node.Path == value.Path ? value with { Children = node.Children } : node with { Children = Replace(node.Children, value) }).ToArray();
    private static IReadOnlyList<ProjectFileNode> MergePacket(IReadOnlyList<ProjectFileNode> nodes, ProjectFileNode value, IReadOnlyList<ProjectFileNode> children) =>
        nodes.Select(node =>
        {
            if (node.Path == value.Path)
            {
                var additions = children.Where(child => child.Path is not null).ToDictionary(child => child.Path!, StringComparer.Ordinal);
                var existing = node.Children.Select(previous => previous.Path is not null && additions.Remove(previous.Path, out var updated)
                    ? updated with
                    {
                        Children = previous.Children, Owner = previous.Owner ?? updated.Owner,
                        Description = previous.Description.Length > 0 ? previous.Description : updated.Description,
                        Cleanup = previous.Cleanup != ProjectFileCleanup.None ? previous.Cleanup : updated.Cleanup,
                        CleanupRule = previous.CleanupRule.Length > 0 ? previous.CleanupRule : updated.CleanupRule
                    } : previous).ToArray();
                return value with { Children = existing.Concat(additions.Values).ToArray() };
            }
            if (node.Path is not null && !value.Path!.StartsWith(node.Path.TrimEnd('/') + "/", StringComparison.Ordinal)) return node;
            return node with { Children = MergePacket(node.Children, value, children) };
        }).ToArray();
    private static IReadOnlyList<ProjectFileNode> WithInserted(IReadOnlyList<ProjectFileNode> roots, ProjectFileNode value)
    {
        var copy = roots.ToList();
        Insert(copy, value);
        return copy;
    }
    private static void Insert(List<ProjectFileNode> roots, ProjectFileNode value, bool topLevel = true)
    {
        for (var index = 0; index < roots.Count; index++)
        {
            var node = roots[index];
            if (node.Path == value.Path)
            {
                roots[index] = value with
                {
                    Children = node.Children, Owner = node.Owner ?? value.Owner,
                    Description = node.Description.Length > 0 ? node.Description : value.Description,
                    Cleanup = node.Cleanup != ProjectFileCleanup.None ? node.Cleanup : value.Cleanup,
                    CleanupRule = node.CleanupRule.Length > 0 ? node.CleanupRule : value.CleanupRule
                };
                return;
            }
            if (node.Path is null || !value.Path!.StartsWith(node.Path.TrimEnd('/') + "/", StringComparison.Ordinal)) continue;
            var suffix = value.Path[(node.Path.TrimEnd('/').Length + 1)..];
            var slash = suffix.IndexOf('/');
            var children = node.Children.ToList();
            if (slash >= 0)
            {
                var parentPath = node.Path.TrimEnd('/') + "/" + suffix[..slash];
                if (!children.Any(child => child.Path == parentPath)) children.Add(new(suffix[..slash], parentPath, ProjectFileKind.Directory));
            }
            Insert(children, value, false);
            roots[index] = node with { Children = children };
            return;
        }
        var firstSlash = value.Path!.IndexOf('/', 1);
        var insertion = roots.FindIndex(node => node.Kind == ProjectFileKind.Images);
        if (insertion < 0) insertion = roots.Count;
        if (topLevel && firstSlash > 0)
        {
            var parentPath = value.Path[..firstSlash];
            roots.Insert(insertion, new(parentPath, parentPath, ProjectFileKind.Directory));
            Insert(roots, value);
        }
        else roots.Insert(insertion, value);
    }
}
