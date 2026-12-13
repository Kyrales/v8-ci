using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Servers;
using YamlDotNet.RepresentationModel;

namespace V8Ci.Gui.ProjectFiles;

internal sealed record LocalProjectFilesProject(ProjectIdentity Project, string ConfigurationPath)
{
    internal IReadOnlyDictionary<string,string> AdditionalSettings { get; init; } = new Dictionary<string,string>();
}

internal sealed class LocalProjectFiles
{
    private readonly LocalProjectFilesProject current;
    private readonly LocalProjectFilesProject[] projects;
    private readonly string userRoot;
    private readonly string[] distributionRoots;
    private readonly HashSet<string> excludedDistributionRoots;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ProjectFileNode>>>? readImages;
    private readonly Func<Action<ProjectFileNode>, CancellationToken, Task>? readImageProgress;
    private readonly TimeSpan timeout;
    private readonly Func<string, IEnumerable<string>> enumerate;

    internal LocalProjectFiles(LocalProjectFilesProject current, IReadOnlyList<LocalProjectFilesProject> others,
        string userRoot, IReadOnlyList<string> distributionRoots,
        Func<CancellationToken, Task<IReadOnlyList<ProjectFileNode>>>? readImages = null, TimeSpan? timeout = null,
        Func<string, IEnumerable<string>>? enumerate = null,
        Func<Action<ProjectFileNode>, CancellationToken, Task>? readImageProgress = null,
        IEnumerable<string>? excludedDistributionRoots = null)
    {
        this.current = current;
        projects = new[] { current }.Concat(others.Where(other => other.Project.Id != current.Project.Id)).ToArray();
        this.userRoot = Path.GetFullPath(userRoot);
        this.distributionRoots = distributionRoots.Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        this.excludedDistributionRoots = (excludedDistributionRoots ?? []).Where(Path.IsPathFullyQualified)
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        this.readImages = readImages;
        this.readImageProgress = readImageProgress;
        this.timeout = timeout ?? TimeSpan.FromSeconds(45);
        this.enumerate = enumerate ?? Directory.EnumerateFileSystemEntries;
    }

    internal ProjectFilesSnapshot KnownPaths() => new(current.Project.Id,
        projects.Select(project => ProjectNode(project, [
            new("build", Path.Combine(project.Project.RepositoryPath, "build"), ProjectFileKind.Directory) { Description = "Результаты сборок и запусков" },
            ConfigurationNode(project)
        ])).Concat(new[]
        {
            new ProjectFileNode(userRoot, userRoot, ProjectFileKind.Directory) { Description = "Настройки текущего пользователя Windows" },
            new ProjectFileNode("Образы", null, ProjectFileKind.Images)
        }).ToArray()) { CleanupRules = Rules };

    private static readonly string[] Rules =
    [
        "1. Временные файлы удаляет создавшая их операция после завершения, включая обработанный сбой. Рабочие каталоги сборок Docker удаляются при подтверждённом результате. При неизвестном результате они сохраняются для проверки. Остатки прежних операций автоматически не очищаются.",
        "2. Управляемые дистрибутивы. Прежние управляемые файлы удаляются после проверки и сохранения нового комплекта."
    ];

    internal async Task<ProjectFilesSnapshot> RefreshDirectoryAsync(ProjectFilesSnapshot snapshot, ProjectFileNode directory, CancellationToken ct)
    {
        if (directory.Path is null || directory.Kind != ProjectFileKind.Directory) return snapshot;
        var path = Path.GetFullPath(directory.Path);
        IEnumerable<ProjectFileNode> All(IEnumerable<ProjectFileNode> nodes) => nodes.SelectMany(node => new[] { node }.Concat(All(node.Children)));
        directory = All(snapshot.Roots).Single(node => string.Equals(node.Path, path, StringComparison.OrdinalIgnoreCase));
        var project = projects.FirstOrDefault(value => value.Project.RepositoryPath.Equals(path, StringComparison.OrdinalIgnoreCase));
        var branch = await Task.Run(() =>
        {
            if (project is not null) return ReadProject(project, ct, _ => { });
            var userStore = path.Equals(userRoot, StringComparison.OrdinalIgnoreCase) || IsInside(path, userRoot);
            var fullTree = userStore || projects.Any(value => path.Equals(Path.Combine(value.Project.RepositoryPath,"build"), StringComparison.OrdinalIgnoreCase)
                || IsInside(path, Path.Combine(value.Project.RepositoryPath,"build")))
                || distributionRoots.Any(root => path.Equals(root, StringComparison.OrdinalIgnoreCase) || IsInside(path, root));
            if (fullTree) return Scan(path, directory.Owner, directory.Description, ct, userStore);
            // A settings-only branch must not expand the scope to unrelated repository files.
            ProjectFileNode Listed(ProjectFileNode value)
            {
                if (value.Path is null) return value;
                var metadata = Metadata(value.Path, value.Owner, value.Description, value.Kind);
                return value.Kind == ProjectFileKind.Directory && metadata.Measurement == ProjectFileMeasurement.Complete
                    ? metadata with { Children = value.Children.Select(Listed).ToArray() } : metadata;
            }
            return Listed(directory);
        }, ct).ConfigureAwait(false);
        var roots = ProjectFilesTree.ReplaceBranch(snapshot.Roots, branch);
        return snapshot with { Roots = roots, CleanupPaths = CleanupPaths(roots) };
    }

    internal async IAsyncEnumerable<ProjectFilesSnapshot> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var snapshot = KnownPaths();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(timeout);
        using var fileStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fileToken = fileStop.Token;
        fileStop.CancelAfter(timeout);
        void FileProgress()
        {
            fileToken.ThrowIfCancellationRequested();
            try { fileStop.CancelAfter(timeout); }
            catch (ObjectDisposedException) when (fileToken.IsCancellationRequested) { fileToken.ThrowIfCancellationRequested(); }
        }
        var channel = Channel.CreateUnbounded<Func<ProjectFilesSnapshot, ProjectFilesSnapshot>>(new() { SingleReader = true });
        async Task Run(Func<Task> action, CancellationToken token)
        {
            try { await action().WaitAsync(token).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException
                or TimeoutException or JsonException or InvalidOperationException or ArgumentException) { }
        }
        var files = Run(() => Task.Run(() =>
        {
            void ReadProjectAndPublish(LocalProjectFilesProject project)
            {
                FileProgress();
                void Publish(ProjectFileNode root)
                {
                    FileProgress();
                    channel.Writer.TryWrite(value => value with
                    { Roots = value.Roots.Select(node => node.Owner == project.Project.Id ? root : node).ToArray() });
                }
                Publish(ReadProject(project, fileToken, Publish, FileProgress));
            }
            ReadProjectAndPublish(projects[0]);
            void PublishUser(ProjectFileNode user) => channel.Writer.TryWrite(value => value with
            { Roots = value.Roots.Select(node => node.Path == userRoot ? user : node).ToArray() });
            PublishUser(Scan(userRoot, null, "Настройки текущего пользователя Windows", fileToken, true, PublishUser, FileProgress));
            foreach (var project in projects.Skip(1)) ReadProjectAndPublish(project);
            foreach (var directory in distributionRoots)
            {
                if (directory.Equals(userRoot, StringComparison.OrdinalIgnoreCase) || IsInside(directory, userRoot)) continue;
                var root = ReadDistributionRoot(directory, fileToken, FileProgress);
                if (root.Children.Count == 0) continue;
                channel.Writer.TryWrite(value => ContainsPath(value.Roots, directory) ? value : value with
                { Roots = value.Roots.Where(node => node.Kind != ProjectFileKind.Images).Append(root)
                    .Concat(value.Roots.Where(node => node.Kind == ProjectFileKind.Images)).ToArray() });
            }
        }, fileToken), fileToken);
        var images = Run(async () =>
        {
            if (readImageProgress is not null)
            {
                await readImageProgress(group => channel.Writer.TryWrite(value => value with
                { Roots = value.Roots.Select(node => node.Kind == ProjectFileKind.Images ? group : node).ToArray() }), stop.Token).ConfigureAwait(false);
                return;
            }
            if (readImages is null) return;
            var result = await readImages(stop.Token).WaitAsync(stop.Token).ConfigureAwait(false);
            channel.Writer.TryWrite(value => value with { Roots = value.Roots.Select(node => node.Kind == ProjectFileKind.Images
                ? node with { Children = result, Measurement = ProjectFileMeasurement.Complete } : node).ToArray() });
        }, stop.Token);
        _ = Task.WhenAll(files, images).ContinueWith(_ => channel.Writer.TryComplete(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var publication = System.Diagnostics.Stopwatch.StartNew();
        var published = false;
        await foreach (var update in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            snapshot = update(snapshot);
            // Updates are cumulative. Apply every branch, but prepare at most four trees per second.
            while (channel.Reader.TryRead(out var pending)) snapshot = pending(snapshot);
            if (published && publication.Elapsed < TimeSpan.FromMilliseconds(250)) continue;
            published = true;
            publication.Restart();
            yield return snapshot with { CleanupPaths = CleanupPaths(snapshot.Roots) };
        }
        ct.ThrowIfCancellationRequested();
        yield return snapshot with { Roots = Finish(snapshot.Roots), CleanupPaths = CleanupPaths(snapshot.Roots) };
    }

    internal ProjectFileNode ReadDistributionRoot(string directory, CancellationToken ct, Action? activity = null)
    {
        var root = Metadata(directory, null, "Дистрибутивы для выбранного сервера на текущем ПК", ProjectFileKind.Directory);
        if (root.Measurement != ProjectFileMeasurement.Complete || root.Kind != ProjectFileKind.Directory || Protected(directory)) return root;
        var components = new List<ProjectFileNode>();
        foreach (var component in OfflineComponentCache.Components.Append(SonarScannerDownload.Source.CacheComponent))
        {
            ct.ThrowIfCancellationRequested();
            activity?.Invoke();
            var path = Path.Combine(directory, component);
            if (Directory.Exists(path)) components.Add(Scan(path, null, "Компоненты для сборки образа", ct, activity: activity));
        }
        return root with { Children = components, Bytes = components.Count == 0 ? 0 : null };
    }

    private ProjectFileNode ReadProject(LocalProjectFilesProject project, CancellationToken ct, Action<ProjectFileNode> progress, Action? activity = null)
    {
        if (Protected(project.Project.RepositoryPath)) return ProjectNode(project, []);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<ProjectFileNode>();
        void Add(string? reference, string basis, string description)
        {
            if (string.IsNullOrWhiteSpace(reference)) return;
            if (reference.Contains("${", StringComparison.Ordinal))
            {
                unknown.Add(new("Путь пока не определён", null, ProjectFileKind.File)
                { Owner = project.Project.Id, Description = description, Measurement = ProjectFileMeasurement.Unknown });
                return;
            }
            try
            {
                var path = Path.GetFullPath(reference, basis);
                if (Protected(path))
                {
                    unknown.Add(new("Защищённый файл настроек", null, ProjectFileKind.File)
                    { Owner = project.Project.Id, Description = description, Measurement = ProjectFileMeasurement.Unavailable });
                    return;
                }
                files.TryAdd(path, description);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException) { }
        }
        var basis = Path.GetDirectoryName(project.ConfigurationPath)!;
        foreach (var setting in project.AdditionalSettings)
            if (!IsInside(setting.Key, userRoot)) Add(setting.Key, basis, setting.Value);
        Add(project.ConfigurationPath, basis, "Настройки v8-ci");
        var yaml = ReadConfiguration(project.ConfigurationPath);
        var runners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Runner(YamlNode? config, bool useDefault)
        {
            var reference = Scalar(config, "project") ?? (useDefault ? "v8project.yaml" : null);
            Add(reference, basis, "Настройки v8-runner-rust, включая YAxUnit");
            if (reference is not null && !reference.Contains("${", StringComparison.Ordinal))
                try { runners.Add(Path.GetFullPath(reference, basis)); } catch (ArgumentException) { }
            Add(Scalar(config, "sonar", "properties_file") ?? (Find(config, "sonar") is not null ? "sonar-project.properties" : null),
                basis, "Настройки SonarQube");
            Add(Scalar(config, "env_file"), basis, "Переменные окружения, только метаданные");
            Add(Scalar(config, "policy"), basis, "Политика v8-ci");
            Add(Scalar(config, "syntax", "exception_file"), basis, "Исключения синтаксической проверки");
        }
        Runner(yaml, true);
        if (Find(yaml, "profiles") is YamlMappingNode profiles)
            foreach (var profile in profiles.Children.Values) Runner(profile, false);
        foreach (var runner in runners)
        {
            ct.ThrowIfCancellationRequested();
            var runnerBasis = Path.GetDirectoryName(runner)!;
            var local = Path.Combine(runnerBasis, "v8project.local.yaml");
            if (File.Exists(local)) Add(local, runnerBasis, "Локальные настройки v8-runner-rust");
            foreach (var config in new[] { ReadConfiguration(runner), File.Exists(local) ? ReadConfiguration(local) : null })
            {
                Add(Scalar(config, "tests", "va", "params_path"), runnerBasis, "Параметры Vanessa Automation");
                Add(Scalar(config, "syntax_check", "exceptions_file"), runnerBasis, "Исключения синтаксической проверки");
            }
        }
        foreach (var (relative, description) in new[] { (".env", "Переменные окружения, только метаданные"),
            (".v8-ci/gui/docker.json", "Настройки прежнего режима Docker (Legacy)") })
        {
            var path = Path.Combine(project.Project.RepositoryPath, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(path)) Add(path, project.Project.RepositoryPath, description);
        }
        var children = new List<ProjectFileNode>();
        foreach (var (path, description) in files)
        {
            var node = Metadata(path, project.Project.Id, description, ProjectFileKind.File);
            if (IsInside(path, project.Project.RepositoryPath)) Insert(children, project.Project.RepositoryPath, node);
            else children.Add(node with { Name = path });
        }
        children.AddRange(unknown);
        var buildPath = Path.Combine(project.Project.RepositoryPath, "build");
        children.RemoveAll(node => node.Path?.Equals(buildPath, StringComparison.OrdinalIgnoreCase) == true);
        children.Insert(0, new("build", buildPath, ProjectFileKind.Directory) { Owner = project.Project.Id, Description = "Результаты сборок и запусков" });
        progress(ProjectNode(project, children.ToArray()));
        void PublishBuild(ProjectFileNode value)
        {
            children[0] = value;
            progress(ProjectNode(project, children.ToArray()));
        }
        PublishBuild(Scan(buildPath, project.Project.Id, "Результаты сборок и запусков", ct, progress: PublishBuild, activity: activity));
        return ProjectNode(project, children);
    }

    private ProjectFileNode ProjectNode(LocalProjectFilesProject project, IReadOnlyList<ProjectFileNode> children)
    {
        if (Protected(project.Project.RepositoryPath)) return new("Файлы проекта", null, ProjectFileKind.Group)
        { Owner = project.Project.Id, Measurement = ProjectFileMeasurement.Unavailable };
        return new(project.Project.RepositoryPath, project.Project.RepositoryPath, ProjectFileKind.Directory)
        { Owner = project.Project.Id, Description = "Файлы настроек проекта и результаты сборок", Children = children };
    }

    private ProjectFileNode Scan(string path, string? owner, string description, CancellationToken ct, bool userStore = false,
        Action<ProjectFileNode>? progress = null, Action? activity = null)
    {
        ct.ThrowIfCancellationRequested();
        var node = Metadata(path, owner, description, ProjectFileKind.Directory);
        if (node.Measurement != ProjectFileMeasurement.Complete || node.Kind != ProjectFileKind.Directory) return node;
        if (node.Name == SonarScannerDownload.Source.CacheComponent && distributionRoots.Contains(Path.GetDirectoryName(path), StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                const string rule = "Прежний архив удаляется после проверки актуального образа SonarScanner";
                var latest = enumerate(path).Where(file => SonarScannerDownload.IsArchiveName(Path.GetFileName(file)) && File.Exists(file + ".json"))
                    .Select(file => Metadata(file, owner, "Архив образа SonarScanner", ProjectFileKind.File))
                    .Where(file => file.Kind == ProjectFileKind.File && file.Measurement == ProjectFileMeasurement.Complete)
                    .OrderByDescending(file => file.Modified).ThenBy(file => file.Name, StringComparer.Ordinal).FirstOrDefault();
                return latest is null ? node with { Bytes = 0 } : node with
                {
                    Description = "Архив для установки SonarScanner на сервере",
                    Children = [latest with { Cleanup = ProjectFileCleanup.File, CleanupRule = rule }],
                    Cleanup = ProjectFileCleanup.Contents, CleanupRule = rule
                };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { return node with { Measurement = ProjectFileMeasurement.Unavailable }; }
        }
        // Only the aggregate metadata leaves the protected store; names and contents stay private.
        if (path.Equals(Path.Combine(userRoot, "security", "secrets"), StringComparison.OrdinalIgnoreCase))
            return MeasureOpaque(node, ct, activity);
        var children = new List<ProjectFileNode>();
        try
        {
            foreach (var child in enumerate(path))
            {
                ct.ThrowIfCancellationRequested();
                activity?.Invoke();
                if (excludedDistributionRoots.Contains(Path.TrimEndingDirectorySeparator(child))) continue;
                var childDescription = userStore ? UserDescription(child) : "";
                var metadata = Metadata(child, owner, childDescription, ProjectFileKind.File);
                if (metadata.Kind == ProjectFileKind.Directory)
                {
                    var index = children.Count;
                    children.Add(metadata with { ChildrenComplete = false });
                    children[index] = Scan(child, owner, childDescription, ct, userStore, partial =>
                    {
                        children[index] = partial;
                        progress?.Invoke(node with { Children = children.ToArray(), ChildrenComplete = false,
                            Measurement = ProjectFileMeasurement.Unavailable });
                    }, activity);
                }
                else children.Add(metadata);
                if (children.Count == 1 || children.Count % 128 == 0)
                    progress?.Invoke(node with { Children = children.ToArray(), ChildrenComplete = false, Measurement = ProjectFileMeasurement.Unavailable });
            }
            var complete = node with { Children = children, ChildrenComplete = true,
                Bytes = children.Count == 0 ? 0 : null, HasDirectMeasurement = children.Count == 0 };
            return RecognizeCache(complete);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return node with { Children = children, ChildrenComplete = false, Measurement = ProjectFileMeasurement.Unavailable }; }
    }

    private ProjectFileNode MeasureOpaque(ProjectFileNode node, CancellationToken ct, Action? activity)
    {
        long bytes = 0;
        var complete = true;
        void Visit(string directory)
        {
            try
            {
                foreach (var path in enumerate(directory))
                {
                    ct.ThrowIfCancellationRequested();
                    activity?.Invoke();
                    var entry = Metadata(path, null, "", ProjectFileKind.File);
                    if (entry.Measurement != ProjectFileMeasurement.Complete) { complete = false; continue; }
                    if (entry.Kind == ProjectFileKind.Directory) Visit(path);
                    else bytes = checked(bytes + entry.Bytes!.Value);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { complete = false; }
        }
        Visit(node.Path!);
        return node with { Bytes = bytes, HasDirectMeasurement = true,
            Measurement = complete ? ProjectFileMeasurement.Complete : ProjectFileMeasurement.Partial };
    }

    private IReadOnlyList<ProjectCleanupPath> CleanupPaths(IReadOnlyList<ProjectFileNode> roots)
    {
        IEnumerable<ProjectFileNode> All(IEnumerable<ProjectFileNode> nodes) => nodes.SelectMany(node => new[] { node }.Concat(All(node.Children)));
        string Label(string path) => path.Equals(userRoot, StringComparison.OrdinalIgnoreCase) ? ".v8-ci"
            : IsInside(path, userRoot) ? ".v8-ci\\" + Path.GetRelativePath(userRoot, path) : path;
        var directories = All(roots).Where(node => node.Path is not null && node.Measurement == ProjectFileMeasurement.Complete)
            .Select(node => node.Cleanup == ProjectFileCleanup.File ? Path.GetDirectoryName(node.Path!)
                : node.Cleanup == ProjectFileCleanup.Directory
                    || node.Cleanup == ProjectFileCleanup.Contents && OfflineComponentCache.Components.Contains(node.Name)
                    || node.Path!.Equals(Path.Combine(userRoot, "service", "workspaces", "docker-operations"), StringComparison.OrdinalIgnoreCase)
                    ? node.Path : null)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return directories.Where(path => !directories.Any(parent => IsInside(path, parent)))
            .Select(path => new ProjectCleanupPath(Label(path), path, "")).ToArray();
    }

    private ProjectFileNode RecognizeCache(ProjectFileNode node)
    {
        if (!OfflineComponentCache.Components.Contains(node.Name)) return node;
        var parent = Path.GetDirectoryName(node.Path!);
        if (!distributionRoots.Contains(parent, StringComparer.OrdinalIgnoreCase)
            && !string.Equals(parent, Path.Combine(userRoot, "cache", "downloads"), StringComparison.OrdinalIgnoreCase)) return node;
        var manifest = Path.Combine(node.Path!, ".v8-ci-manifest.json");
        try
        {
            if (!Physical(manifest) || new FileInfo(manifest).Length > 1024 * 1024) return node;
            var data = JsonSerializer.Deserialize<OfflineCacheManifest>(File.ReadAllText(manifest));
            if (data?.Identity is not { Length: 64 } || data.Files is null || data.Derived is null || data.Retired is null
                || data.Files.Concat(data.Derived).Any(file => file is null || file.RelativePath is null)
                || data.Retired.Any(string.IsNullOrEmpty)) return node;
            foreach (var file in data.Files.Concat(data.Derived))
                _ = OfflineComponentCache.OwnedPath(node.Path!, file.RelativePath);
            var owned = data.Files.Concat(data.Derived).Select(file => OfflineComponentCache.OwnedPath(node.Path!, file.RelativePath))
                .Concat(data.Retired.Select(file => OfflineComponentCache.OwnedPath(node.Path!, file))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            ProjectFileNode Mark(ProjectFileNode entry) => entry with
            {
                Children = entry.Children.Select(Mark).ToArray(),
                Cleanup = entry.Kind == ProjectFileKind.File && owned.Contains(entry.Path!) ? ProjectFileCleanup.File : entry.Cleanup,
                CleanupRule = entry.Kind == ProjectFileKind.File && owned.Contains(entry.Path!)
                    ? "2. Прежний управляемый файл удаляется после проверки и сохранения нового комплекта" : entry.CleanupRule
            };
            return node with { Children = node.Children.Select(Mark).ToArray(), Cleanup = ProjectFileCleanup.Contents,
                CleanupRule = "2. Прежние управляемые файлы удаляются после проверки и сохранения нового комплекта" };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return node; }
    }

    private static ProjectFileNode Metadata(string path, string? owner, string description, ProjectFileKind expected)
    {
        var node = new ProjectFileNode(Path.GetFileName(path), path, expected) { Owner = owner, Description = description };
        try
        {
            if (!Physical(path)) return node with { Measurement = ProjectFileMeasurement.Unavailable };
            var attributes = File.GetAttributes(path);
            var directory = attributes.HasFlag(FileAttributes.Directory);
            return V8Ci.Gui.Storage.TemporaryCleanup.Annotate(node with { Kind = directory ? ProjectFileKind.Directory : ProjectFileKind.File,
                Bytes = directory ? null : new FileInfo(path).Length, HasDirectMeasurement = !directory,
                Modified = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero), Measurement = ProjectFileMeasurement.Complete });
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        { return node with { Measurement = ProjectFileMeasurement.Missing }; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return node with { Measurement = ProjectFileMeasurement.Unavailable }; }
    }

    internal static bool Physical(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try { if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return false; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        }
        return true;
    }

    private static YamlNode? ReadYaml(string path)
    {
        try
        {
            if (!Physical(path) || !File.Exists(path) || new FileInfo(path).Length > 10 * 1024 * 1024) return null;
            var yaml = new YamlStream(); using var input = File.OpenText(path); yaml.Load(input);
            return yaml.Documents.Single().RootNode;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or YamlDotNet.Core.YamlException or InvalidOperationException) { return null; }
    }
    private bool Protected(string path) => path.Equals(Path.Combine(userRoot, "security", "secrets"), StringComparison.OrdinalIgnoreCase)
        || IsInside(path, Path.Combine(userRoot, "security", "secrets"));
    private YamlNode? ReadConfiguration(string path) => Protected(path) ? null : ReadYaml(path);
    private ProjectFileNode ConfigurationNode(LocalProjectFilesProject project) => Protected(project.ConfigurationPath)
        ? new("Защищённый файл настроек", null, ProjectFileKind.File) { Measurement = ProjectFileMeasurement.Unavailable }
        : new(Path.GetFileName(project.ConfigurationPath), project.ConfigurationPath, ProjectFileKind.File) { Description = "Настройки v8-ci" };
    private static bool ContainsPath(IEnumerable<ProjectFileNode> nodes, string path) => nodes.Any(node =>
        string.Equals(node.Path, path, StringComparison.OrdinalIgnoreCase) || ContainsPath(node.Children, path));
    private static YamlNode? Find(YamlNode? node, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (node is not YamlMappingNode mapping || !mapping.Children.TryGetValue(new YamlScalarNode(key), out node)) return null;
        }
        return node;
    }
    private static string? Scalar(YamlNode? node, params string[] keys) => (Find(node, keys) as YamlScalarNode)?.Value;
    private static bool IsInside(string path, string root) => path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static void Insert(List<ProjectFileNode> children, string root, ProjectFileNode node)
    {
        var relative = Path.GetRelativePath(root, node.Path!);
        var separator = relative.IndexOf(Path.DirectorySeparatorChar);
        if (separator < 0) { children.Add(node); return; }
        var parentPath = Path.Combine(root, relative[..separator]);
        var index = children.FindIndex(child => child.Path == parentPath);
        var parent = index < 0 ? new ProjectFileNode(relative[..separator], parentPath, ProjectFileKind.Directory) : children[index];
        var nested = parent.Children.ToList(); Insert(nested, parentPath, node);
        parent = parent with { Children = nested };
        if (index < 0) children.Add(parent); else children[index] = parent;
    }
    private string UserDescription(string path) => Path.GetFileName(path) switch
    {
        "projects.json" => "Каталог проектов", "servers.json" => "Серверы и их привязки", "local-images.json" => "Настройки сборки и выбранные образы",
        "registry-logins.json" => "История входов в реестры Docker", "preferences" => "Пользовательские настройки",
        "security" => "Политики и защищённое хранилище", "secrets" => "Защищённое хранилище, записи скрыты",
        "service" => "Служебные данные операций", "cache" => "Скачанные компоненты и временные файлы",
        "temporary" => "Временные файлы операций", "launches" => IsInside(path, Path.Combine(userRoot, "service")) ? "Записи о запусках" : "Прежние записи о запусках",
        "image-files" => "Сохранённые служебные файлы образов",
        "workspaces" => "Рабочие каталоги подготовки и сборки",
        "docker-operations" => "Контексты сборок Docker и подготовленные копии исходных файлов",
        "context" => "Контекст сборки Docker", "payload" => "Подготовленная исходная база",
        "Dockerfile" => "Инструкция сборки Docker-образа", "image-id.txt" => "Идентификатор собранного Docker-образа",
        "downloads" => "Кеш загруженных дистрибутивов", "05_v8-runner" => "Дистрибутив запуска v8-runner",
        ".v8-ci-manifest.json" => "Состав управляемого кеша",
        _ => Path.GetExtension(path) == ".lock" ? "Файл блокировки совместного доступа" : ""
    };
    private static IReadOnlyList<ProjectFileNode> Finish(IReadOnlyList<ProjectFileNode> nodes) => nodes.Select(node => node with
    { Measurement = node.Measurement == ProjectFileMeasurement.Pending
        ? node.Kind == ProjectFileKind.Images && node.Children.Count > 0 ? ProjectFileMeasurement.Partial : ProjectFileMeasurement.Unavailable
        : node.Measurement, Children = Finish(node.Children) }).ToArray();

    internal static async Task<IReadOnlyList<ProjectFileNode>> ReadImagesAsync(string executable, OperationSnapshot operation,
        LocalDesktopInfo desktop, IReadOnlyList<LocalProjectFilesProject> projects, string current,
        LocalImageSettingsStore store, CancellationToken ct, Action<ProjectFileNode>? progress = null,
        IReadOnlyDictionary<string,string>? probeEnvironment = null, string? configuredImage = null)
    {
        var client = new DockerClient(executable, operation, probeEnvironment);
        var runtime = new DockerRuntime(executable, probeEnvironment);
        async Task Verify()
        {
            var identity = await client.InspectContextAsync(desktop.Identity.Context, ct).ConfigureAwait(false);
            using var info = JsonDocument.Parse(await runtime.ProbeAsync(operation,
                ["--context", desktop.Identity.Context, "info", "--format", "{{json .}}"], ct).ConfigureAwait(false));
            if (identity != desktop.Identity || info.RootElement.GetProperty("ID").GetString() != desktop.EngineId)
                throw new IOException("Docker Engine изменился");
        }
        await Verify().ConfigureAwait(false);
        var bindings = new Dictionary<string, IReadOnlyList<ProjectImageBinding>>();
        var labelOwners = new Dictionary<string, HashSet<string>>();
        foreach (var project in projects)
        {
            var saved = store.Read(new(project.Project.Id, project.ConfigurationPath));
            if (saved is null) continue;
            bindings[project.Project.Id] = saved.Bindings.Concat(new[] { saved.WorkingImage, saved.PreviousImage }.OfType<LocalImageBinding>())
                .Where(binding => binding.EngineId == desktop.EngineId && binding.Image.Endpoint == desktop.Identity.Endpoint)
                .Select(binding => new ProjectImageBinding(binding.Image.Reference, binding.Image.Id,
                    saved.WorkingImage?.Image.Reference == binding.Image.Reference && saved.WorkingImage.Image.Id == binding.Image.Id)).Distinct().ToArray();
            if (saved.Composition.TargetRepository is { Length: > 0 } repository)
                bindings[project.Project.Id] = bindings[project.Project.Id].Append(new(repository, "", false, false)).ToArray();
            if (saved.Composition.ProjectName is not { Length: > 0 } name) continue;
            var label = ProjectImages.Identity(name);
            if (!labelOwners.TryGetValue(label, out var owners)) labelOwners[label] = owners = [];
            owners.Add(project.Project.Id);
        }
        var labels = labelOwners.Where(pair => pair.Value.Count == 1).ToDictionary(pair => pair.Key, pair => pair.Value.Single());
        if (configuredImage is { Length: > 0 })
            bindings[current] = bindings.GetValueOrDefault(current, []).Append(new(configuredImage, "",
                store.Read(new(current, projects.First(project => project.Project.Id == current).ConfigurationPath))?.WorkingImage is null, false)).ToArray();
        var listed = await client.ListImageReferencesAsync(desktop.Identity.Context, ct).ConfigureAwait(false);
        var rows = new List<JsonObject>();
        var scannerReferences = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            var config = ReadYaml(project.ConfigurationPath);
            var inheritedReference = Scalar(config, "sonar", "scanner", "image") ?? SonarScannerDownload.Reference;
            foreach (var section in new[] { config }.Concat(Find(config, "profiles") is YamlMappingNode profiles ? profiles.Children.Values : []))
                if ((Scalar(section, "sonar", "scanner", "image") ?? inheritedReference) is { Length: > 0 } reference && !reference.Contains("${", StringComparison.Ordinal))
                    scannerReferences.Add(reference);
        }
        var partial = false;
        var result = new List<ProjectFileNode>();
        var working = store.Read(new(current, projects.First(project => project.Project.Id == current).ConfigurationPath))?.WorkingImage;
        void Publish(ProjectFileMeasurement measurement)
        {
            progress?.Invoke(new("Образы", null, ProjectFileKind.Images)
            {
                Children = result.ToArray(), Measurement = measurement,
                Description = working is null && configuredImage is null ? "Рабочий образ проекта не выбран"
                    : result.Any(node => node.IsWorkingImage) ? ""
                    : measurement == ProjectFileMeasurement.Pending ? "Проверяем рабочий образ проекта"
                    : "Выбранный рабочий образ отсутствует или недоступен"
            });
        }
        Publish(ProjectFileMeasurement.Pending);
        foreach (var image in listed.GroupBy(image => image.Id, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var text = await runtime.ProbeAsync(operation,
                    ["--context", desktop.Identity.Context, "image", "inspect", image.Key, "--format", ProjectFilesImages.MetadataFormat], ct).ConfigureAwait(false);
                var row = JsonNode.Parse(text)?.AsObject() ?? throw new JsonException();
                if (row["Id"]?.GetValue<string>() != image.Key) throw new IOException("Идентичность образа изменилась");
                row["Size"] = image.First().ListedSizeBytes;
                await Verify().ConfigureAwait(false);
                rows.Add(row);
                var tags = row["RepoTags"]?.AsArray().Select(value => value?.GetValue<string>()).OfType<string>() ?? [];
                var digests = row["RepoDigests"]?.AsArray().Select(value => value?.GetValue<string>()).OfType<string>() ?? [];
                var scanner = tags.Concat(digests).Any(scannerReferences.Contains);
                var nodes = ProjectFilesImages.Read("[" + row.ToJsonString() + "]", current, bindings, labels, scanner ? [image.Key] : [],
                    projects.GroupBy(project => project.Project.Id).ToDictionary(group => group.Key, group => group.First().Project.Name));
                result.AddRange(nodes.Select(node => node.Owner is null && scanner
                    ? node with { Description = "SonarScanner · проверяется и обновляется при обновлении CI-образа" } : node));
                Publish(ProjectFileMeasurement.Pending);
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or TimeoutException)
            { partial = true; }
        }
        await Verify().ConfigureAwait(false);
        Publish(partial ? ProjectFileMeasurement.Partial : ProjectFileMeasurement.Complete);
        return result;
    }
}
