using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Projects;

public sealed record ImportDraft(DocumentSet Documents, IReadOnlyList<string> UnresolvedPaths, IReadOnlyList<string> ResourceCollisions, IReadOnlyList<string> ExcludedFiles)
{
    public IReadOnlyList<string> SecretValues => [];
    public IReadOnlyList<string> RequiredVariables { get; init; } = [];
    public IReadOnlyList<string> CopiedFiles { get; init; } = [];
    public IReadOnlyList<ImportDocumentReview> DocumentReviews { get; init; } = [];
    public IReadOnlyDictionary<string, string?> SourceHashes { get; init; } = new Dictionary<string, string?>();
}

public sealed partial class ProjectImport(string? stateRoot = null, string? environmentRoot = null,string? buildEnvironmentRoot=null)
{
    public async Task<ImportDraft> PrepareAsync(string sourceRepository, ProjectIdentity target, DocumentSet current, CancellationToken ct, ImportOptions? options = null)
    {
        var source = ProjectCatalog.Resolve(sourceRepository);
        if (source.Id == target.Id || source.RepositoryPath.Equals(target.RepositoryPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Источник и назначение совпадают.");
        if (current.Project != target || current.IsDirty || current.HasUnresolvedWrites)
            throw new InvalidOperationException("Сначала сохраните или отбросьте изменения назначения.");
        options ??= new();
        var mappings = options.DirectoryMappings.Select(pair => (Source: CanonicalRequested(Path.GetFullPath(pair.Key)), Target: CanonicalRequested(Path.GetFullPath(pair.Value))))
            .OrderByDescending(pair => pair.Source.Length).ToArray();
        if (mappings.Select(pair => pair.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count() != mappings.Length ||
            mappings.Any(pair => Within(source.RepositoryPath, pair.Target) || Within(pair.Source, pair.Target)))
            throw new InvalidOperationException("Сопоставление ведёт обратно в источник.");
        var keepPaths = options.KeepExternalPaths.Select(path => CanonicalRequested(Path.GetFullPath(path))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var approvedDocuments = options.ReviewedDocumentHashes.ToDictionary(pair => DocumentPaths.Canonical(Path.GetFullPath(pair.Key)), pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var vaRoots = options.VaPathRoots.ToDictionary(pair => DocumentPaths.Canonical(Path.GetFullPath(pair.Key, source.RepositoryPath)),
            pair => ProjectCatalog.FinalPath(Path.GetFullPath(pair.Value, source.RepositoryPath)), StringComparer.OrdinalIgnoreCase);
        var sourceDocuments = await DocumentSet.LoadAsync(source, options.SourceConfigurationPath is { } config ? Path.GetFullPath(config, source.RepositoryPath) : Path.Combine(source.RepositoryPath, "v8ci.yaml"), ct,
            recoveryRoot: Path.Combine(stateRoot ?? ImportGuard.DefaultRoot, "unused-source-recovery"));
        var main = sourceDocuments.Get(sourceDocuments.ConfigurationPath);
        if (!main.IsSyntaxValid || main.SchemaVersion != 2)
            throw new InvalidOperationException("Копирование доступно для корректной конфигурации версии 2.");
        foreach (var selection in options.TestSettingsFormats)
            sourceDocuments.SetTestSettingsFormatDraft(Path.GetFullPath(selection.Key, source.RepositoryPath), selection.Value);
        var sourceHashes = sourceDocuments.SourceDocuments.ToDictionary(document => document.Path, document => document.OriginalHash, StringComparer.OrdinalIgnoreCase);
        var documents = await DocumentSet.LoadAsync(target, current.ConfigurationPath, ct);
        var env = await EnvironmentWorkspace.LoadAsync(documents, environmentRoot ?? (stateRoot is null ? null : Path.Combine(stateRoot, "environment")), ct);
        // A previous target selection may point to a shared env file owned by the
        // source. Imported values and unset references belong to the target store.
        env.UseProtected();
        var guard = await ImportGuard.LoadAsync(documents, stateRoot, ct, environmentRoot);
        var unresolved = new List<string>(); var resources = new List<string>(); var excluded = new List<string>(); var copied = new List<string>();
        var variables = new HashSet<string>(StringComparer.Ordinal); var restrictions = new List<ImportRestriction>();
        var imageVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var credentialVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reviews = new List<ImportDocumentReview>();
        string? MapPath(string path)
        {
            var match = mappings.FirstOrDefault(pair => Within(pair.Source, path));
            if (match.Source is not null)
                return CanonicalRequested(Path.Combine(match.Target, Path.GetRelativePath(match.Source, path)));
            return Within(source.RepositoryPath, path) ? CanonicalRequested(Path.Combine(target.RepositoryPath, Path.GetRelativePath(source.RepositoryPath, path))) : null;
        }

        foreach (var original in sourceDocuments.SourceDocuments.OrderBy(file => file.Role))
        {
            ct.ThrowIfCancellationRequested();
            if (original.OriginalBytes is null) { unresolved.Add(original.Path + ": файл отсутствует"); continue; }
            var mappedDocument = MapPath(original.Path);
            if (mappedDocument is null && original.Role != DocumentRole.Orchestrator)
            { unresolved.Add(original.Path + ": требуется сопоставление каталога"); excluded.Add(original.Path); reviews.Add(new(original.Path, null, original.OriginalHash!, "Сопоставьте каталог")); continue; }
            var destination = original.Role == DocumentRole.Orchestrator ? current.ConfigurationPath : mappedDocument!;
            destination = DocumentPaths.Canonical(destination);
            if (Within(source.RepositoryPath, destination) || sourceDocuments.SourceDocuments.Any(file => file.Path.Equals(destination, StringComparison.OrdinalIgnoreCase)) ||
                sourceDocuments.SourceDocuments.Any(file => !Within(source.RepositoryPath, file.Path) && Within(Path.GetDirectoryName(file.Path)!, destination)))
                throw new InvalidOperationException("Путь назначения ведёт в каталог исходных настроек.");
            var format = sourceDocuments.GetFormat(original);
            if (format is null || !original.IsSyntaxValid)
            {
                unresolved.Add(original.Path + ": выберите формат и проверьте документ"); excluded.Add(original.Path);
                reviews.Add(new(original.Path, destination, original.OriginalHash!, "Выберите формат и проверьте документ", original.Role == DocumentRole.TestSettings)); continue;
            }
            var root = Path.GetExtension(original.Path).Equals(".json", StringComparison.OrdinalIgnoreCase) ? JsonNode.Parse(original.Draft) : FieldValidation.ToJson(original.YamlRoot);
            var leaves = Leaves(root, []).ToArray();
            var unknown = leaves.Where(entry => Descriptor(format, entry.Keys) is null ||
                ImportFieldRules.FreeCommand(format, entry.Keys) && entry.Value is JsonValue commandValue &&
                commandValue.TryGetValue<string>(out var commandText) && commandText.Length != 0).ToArray();
            var reviewed = approvedDocuments.TryGetValue(original.Path, out var approvedHash) && approvedHash == original.OriginalHash;
            reviews.Add(new(original.Path, destination, original.OriginalHash!, unknown.Length == 0 ? "Готов к переносу" : reviewed ? "Проверен вручную" : "Поля требуют проверки: значения скрыты", original.Role == DocumentRole.TestSettings, format));
            if (unknown.Length != 0 && !reviewed)
            {
                unresolved.AddRange(unknown.Select(entry => original.Path + " · " + string.Join(".", entry.Keys) + ": требуется ручная проверка"));
                excluded.Add(original.Path); continue;
            }
            var document = await documents.AddDocumentAsync(destination, original.Role, ct);
            if (document.Role != original.Role) throw new InvalidOperationException("Назначение совпадает с другой ролью документа.");
            documents.SetDraft(destination, original.Draft);
            var removedCredentials = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in leaves)
            {
                var descriptor = Descriptor(format, entry.Keys);
                if (descriptor is null) continue;
                if (entry.Value is not JsonValue scalar || !scalar.TryGetValue<string>(out var value)) continue;
                var field = string.Join(".", entry.Keys);
                if (ImportFieldRules.Connection(format, entry.Keys) || ImportFieldRules.LaunchArguments(format, entry.Keys))
                {
                    if (value.Length != 0 && ReferenceName(value) is null) removedCredentials.Add(value);
                    foreach (Match reference in Regex.Matches(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant))
                    {
                        var name = reference.Groups[1].Value; credentialVariables.Add(name); variables.Add(name); env.Set(name, EnvValueKind.Unset, null);
                    }
                    Write(documents, destination, entry.Keys, "");
                    if (!string.IsNullOrEmpty(value) && ImportFieldRules.Connection(format, entry.Keys))
                        restrictions.Add(new("resource", destination, entry.Keys, format, ImportGuard.Hash(""), destination + " · " + field + ": заполните подключение"));
                    continue;
                }
                if (descriptor.SecretReference || ImportFieldRules.Login(format, entry.Keys))
                {
                    if (value.Length != 0 && ReferenceName(value) is null) removedCredentials.Add(value);
                    var name = ReferenceName(value) ?? "V8CI_IMPORT_" + ImportGuard.Hash(format + ":" + field)[..12];
                    variables.Add(name); env.Set(name, EnvValueKind.Unset, null);
                    credentialVariables.Add(name);
                    Write(documents, destination, entry.Keys, "${" + name + "}");
                    continue;
                }
                foreach (Match reference in Regex.Matches(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant))
                {
                    var name = reference.Groups[1].Value;
                    variables.Add(name); env.Set(name, EnvValueKind.Unset, null);
                }
                if ((descriptor.Editor == "Path" || ImportFieldRules.VaPath(format, entry.Keys)) && !value.StartsWith("image:", StringComparison.Ordinal) && ReferenceName(value) is null && !string.IsNullOrEmpty(value))
                {
                    var isVa = ImportFieldRules.IsVa(format);
                    if (isVa && ImportFieldRules.RuntimePath(value)) continue;
                    var pathBase = Path.GetDirectoryName(original.Path)!;
                    if (isVa && !Path.IsPathFullyQualified(value))
                    {
                        if (vaRoots.TryGetValue(original.Path, out var selectedRoot)) pathBase = selectedRoot;
                        else { unresolved.Add(destination + " · " + field + ": укажите базовый каталог относительных путей VA"); continue; }
                    }
                    var sourcePath = CanonicalRequested(Path.GetFullPath(value, pathBase));
                    var mapped = MapPath(sourcePath);
                    if (mapped is not null)
                    {
                        Write(documents, destination, entry.Keys, isVa ? mapped : Path.GetRelativePath(Path.GetDirectoryName(destination)!, mapped));
                    }
                    else if (format == "orchestrator" && field == "project" || format is "runner" or "runner-local" && field == "tests.va.params_path")
                    {
                        var placeholder = DocumentPaths.Canonical(Path.Combine(target.RepositoryPath, ".v8-ci", "import-pending", ImportGuard.Hash(sourcePath), Path.GetFileName(sourcePath)));
                        if (!Within(target.RepositoryPath, placeholder)) throw new InvalidOperationException("Путь временной ссылки выходит из назначения.");
                        Write(documents, destination, entry.Keys, Path.GetRelativePath(Path.GetDirectoryName(destination)!, placeholder));
                        unresolved.Add(destination + " · " + field + ": сопоставьте файл настроек");
                    }
                    else if (keepPaths.Contains(sourcePath)) Write(documents, destination, entry.Keys, sourcePath);
                    else
                    {
                        var label = destination + " · " + field + ": внешний путь требует выбора";
                        unresolved.Add(label);
                        restrictions.Add(new("path-field", destination, entry.Keys, format, ImportGuard.Hash(sourcePath.ToUpperInvariant()), label));
                    }
                }
                if (IsResource(format, field))
                {
                    if (field.EndsWith("executor.image", StringComparison.Ordinal))
                        foreach (Match reference in Regex.Matches(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant)) imageVariables.Add(reference.Groups[1].Value);
                    var label = destination + " · " + field;
                    resources.Add(label);
                    restrictions.Add(new("resource", destination, entry.Keys, format, ImportGuard.Hash(value), label));
                }
            }
            // Aliases can expose the same credential through a different, otherwise
            // nonsensitive field. Check parsed source values after all credential
            // fields have been collected, so document order cannot bypass removal.
            foreach (var entry in leaves)
            {
                var descriptor = Descriptor(format, entry.Keys);
                if (descriptor?.SecretReference == true || ImportFieldRules.Login(format, entry.Keys) ||
                    ImportFieldRules.Connection(format, entry.Keys) || ImportFieldRules.LaunchArguments(format, entry.Keys)) continue;
                if (entry.Value is not JsonValue scalar || !scalar.TryGetValue<string>(out var value) ||
                    !removedCredentials.Any(credential => value.Contains(credential, StringComparison.Ordinal))) continue;
                Write(documents, destination, entry.Keys, "");
                var label = destination + " · " + string.Join(".", entry.Keys) + ": заполните очищенное поле";
                restrictions.Add(new("resource", destination, entry.Keys, format, ImportGuard.Hash(""), label));
            }
            if (!Path.GetExtension(destination).Equals(".json", StringComparison.OrdinalIgnoreCase) && removedCredentials.Count != 0)
                documents.SetDraft(destination, RemoveCredentialComments(document.Draft, removedCredentials));
            documents.ProposeRewrite(destination, document.Draft); copied.Add(destination);
            if (original.Role == DocumentRole.TestSettings)
                restrictions.Add(new("format", destination, [], format, original.OriginalHash!, destination + ": формат параметров тестов"));
            if (unknown.Length != 0)
            {
                document.HideReviewValues = true;
                restrictions.Add(new("hidden-review", destination, [], format, original.OriginalHash!, destination + ": неизвестные значения скрыты"));
            }
        }
        var extraRecipes = await ImportDockerSettingsAsync(source.RepositoryPath, documents, MapPath, keepPaths, approvedDocuments, reviews, copied, excluded, unresolved, resources, restrictions, ct);
        foreach (var issue in restrictions.Where(issue => issue.Format == "docker-image"))
        {
            var image = DockerSettingsFields.ImageReference(JsonNode.Parse(documents.Get(issue.DocumentPath).Draft));
            foreach (Match reference in Regex.Matches(image ?? "", @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant))
            {
                var name = reference.Groups[1].Value; imageVariables.Add(name); variables.Add(name); env.Set(name, EnvValueKind.Unset, null);
            }
        }
        await ImportDockerRecipesAsync(source.RepositoryPath, documents, MapPath, approvedDocuments, reviews, copied, excluded, unresolved, restrictions, ct, extraRecipes);
        // Unknown env values are not classified by their key spelling. Only a known
        // image reference can be copied automatically; other variables are unset.
        var envPath = Path.Combine(source.RepositoryPath, ".env");
        var envBytes = await DocumentSet.ReadBytesAsync(envPath, ct);
        sourceHashes[envPath] = envBytes is null ? null : ConfigurationDocument.Hash(envBytes);
        var sourceEnv = await EnvironmentWorkspace.LoadAsync(sourceDocuments,
            environmentRoot ?? (stateRoot is null ? null : Path.Combine(stateRoot, "environment")), ct);
        var protectedSource = sourceDocuments.Get(sourceEnv.ProtectedPath);
        sourceHashes[protectedSource.Path] = protectedSource.OriginalHash;
        EnvDocument? parsed = null;
        if (protectedSource.OriginalHash is not null)
        {
            parsed = sourceEnv.Current;
            if (sourceEnv.Source == EnvironmentSource.PlainFile)
            {
                var selected = sourceDocuments.Get(sourceEnv.PlainPath!);
                sourceHashes[selected.Path] = selected.OriginalHash;
                excluded.Add(selected.Path);
            }
            excluded.Add(protectedSource.Path);
        }
        else if (envBytes is not null)
            parsed = EnvDocument.Parse(new System.Text.UTF8Encoding(false, true).GetString(envBytes));
        if (parsed is not null)
        {
            foreach (var entry in parsed.Entries)
            {
                if (entry.Kind == EnvValueKind.Value && imageVariables.Contains(entry.Name) && !credentialVariables.Contains(entry.Name) && parsed.IsValid && parsed[entry.Name] is { } image && ImageReference(image))
                {
                    env.Set(entry.Name, EnvValueKind.Value, image);
                }
                else { env.Set(entry.Name, EnvValueKind.Unset, null); variables.Add(entry.Name); }
            }
        }
        if (envBytes is not null) excluded.Add(envPath);
        await ImportBuildParametersAsync(sourceDocuments,documents,MapPath,keepPaths,sourceHashes,variables,excluded,ct);
        // Resource approval applies to the actual copied name, including an image
        // stored in the project's protected environment, rather than its ${NAME} reference.
        for (var index = 0; index < restrictions.Count; index++)
        {
            var issue = restrictions[index];
            if (issue.Kind != "resource") continue;
            var value = issue.Format == "docker-image" ? DockerSettingsFields.ImageReference(JsonNode.Parse(documents.Get(issue.DocumentPath).Draft)) :
                new ConfigurationForm(documents, issue.DocumentPath, issue.Format).ReadValue(issue.Keys)?.GetValue<string>();
            if (value is not null)
            {
                var resolved = Regex.Replace(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", match => env.ReadValue(match.Groups[1].Value) ?? match.Value, RegexOptions.CultureInvariant);
                restrictions[index] = issue with { OriginalHash = ImportGuard.Hash(resolved) };
            }
        }
        var guiDirectory = Path.Combine(source.RepositoryPath, ".v8-ci", "gui");
        if (Directory.Exists(guiDirectory))
            excluded.AddRange(Directory.EnumerateFileSystemEntries(guiDirectory).Where(path => !Path.GetFileName(path).Equals("docker.json", StringComparison.OrdinalIgnoreCase)));
        foreach (var path in new[] { "host-policy.yaml", "host-policy.yml", ".v8-ci/runs", "build", ".git" })
            if (File.Exists(Path.Combine(source.RepositoryPath, path)) || Directory.Exists(Path.Combine(source.RepositoryPath, path))) excluded.Add(Path.Combine(source.RepositoryPath, path));
        var editablePathLabels = restrictions.Where(issue => issue.Kind == "path-field").Select(issue => issue.Label).ToHashSet(StringComparer.Ordinal);
        restrictions.AddRange(unresolved.Where(label => !editablePathLabels.Contains(label)).Select(label => new ImportRestriction("path", "", [], "", "", label)));
        guard.SetRestrictions(restrictions);
        await documents.RefreshRunnerReferencesAsync(ct, retainDetachedDrafts: true);
        foreach (var review in reviews) sourceHashes[review.SourcePath] = review.ContentHash;
        foreach (var snapshot in sourceHashes)
        {
            var actual = await DocumentSet.ReadBytesAsync(snapshot.Key, ct);
            if ((actual is null ? null : ConfigurationDocument.Hash(actual)) != snapshot.Value)
                throw new IOException("Источник изменился во время подготовки копии.");
        }
        return new(documents, unresolved, resources, excluded) { RequiredVariables = variables.Order(StringComparer.Ordinal).ToArray(), CopiedFiles = copied, DocumentReviews = reviews,
            SourceHashes = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string?>(sourceHashes) };
    }

    private static bool IsResource(string format, string path) => format == "orchestrator" &&
        (path.EndsWith("executor.image", StringComparison.Ordinal) || path.Contains(".databases.", StringComparison.Ordinal) || path is "report.publish.allure.project_id" or "release.publish.gitflic.project" or "release.publish.gitlab.project" or "notify.send.telegram.chat_id") ||
        (format is "runner" or "runner-local") && path.EndsWith(".dbms.name", StringComparison.Ordinal);
    private static bool ImageReference(string value) => Regex.IsMatch(value, @"\A[a-zA-Z0-9][a-zA-Z0-9._/:-]*(?:@sha256:[a-fA-F0-9]{64})?\z", RegexOptions.CultureInvariant) && !value.Contains("://", StringComparison.Ordinal);
    private static string? ReferenceName(string value) => Regex.Match(value, @"\A\$\{([A-Za-z_][A-Za-z0-9_]*)\}\z", RegexOptions.CultureInvariant) is { Success: true } match ? match.Groups[1].Value : null;
    private static bool Escapes(string relative) => Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    private static bool Within(string root, string path) => !Escapes(Path.GetRelativePath(root, path));
    private static string CanonicalRequested(string path) => Directory.Exists(path) ? ProjectCatalog.FinalPath(path) : DocumentPaths.Canonical(path);
    private static FieldDescriptor? Descriptor(string format, string[] keys) => FieldCatalog.All.FirstOrDefault(field => field.Document == format &&
        field.JsonPath.Split('.').Length == keys.Length && field.JsonPath.Split('.').Select((part, index) => part == "*" || part == keys[index]).All(match => match));
    private static void Write(DocumentSet documents, string path, string[] keys, string value)
    { if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)) documents.SetJsonValue(path, keys, JsonValue.Create(value)); else documents.SetYamlValue(path, keys, value); }
    private static IEnumerable<(string[] Keys, JsonNode? Value)> Leaves(JsonNode? node, string[] keys)
    {
        if (node is JsonObject mapping)
            foreach (var pair in mapping) foreach (var leaf in Leaves(pair.Value, [.. keys, pair.Key])) yield return leaf;
        else if (node is JsonArray list)
            for (var index = 0; index < list.Count; index++) foreach (var leaf in Leaves(list[index], [.. keys, index.ToString(System.Globalization.CultureInfo.InvariantCulture)])) yield return leaf;
        else yield return (keys, node);
    }

    private static string RemoveCredentialComments(string yaml, IReadOnlySet<string> values)
    {
        var scanner = new YamlDotNet.Core.Scanner(new StringReader(yaml), skipComments: false);
        var patches = new List<TextPatch>();
        while (scanner.MoveNext())
            if (scanner.Current is YamlDotNet.Core.Tokens.Comment comment && values.Any(value => comment.Value.Contains(value, StringComparison.Ordinal)))
                patches.Add(new(checked((int)comment.Start.Index), checked((int)(comment.End.Index - comment.Start.Index)), "# значение удалено при копировании"));
        foreach (var patch in patches.OrderByDescending(patch => patch.Start)) yaml = patch.Apply(yaml);
        return yaml;
    }

    private static async Task ImportDockerRecipesAsync(string source, DocumentSet documents, Func<string, string?> mapPath,
        IReadOnlyDictionary<string, string> approved, List<ImportDocumentReview> reviews, List<string> copied, List<string> excluded,
        List<string> unresolved, List<ImportRestriction> restrictions, CancellationToken ct, IReadOnlyList<string> extraFiles)
    {
        var root = Path.Combine(source, ".v8-ci", "docker");
        var files = new List<string>(extraFiles);
        foreach (var name in new[] { "Dockerfile", ".dockerignore", "build.env" })
            if (File.Exists(Path.Combine(root, name))) files.Add(Path.Combine(root, name));
        var scripts = Path.Combine(root, "scripts");
        if (Directory.Exists(scripts))
        {
            var pending = new Stack<string>(); pending.Push(scripts);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pending.TryPop(out var directory))
            {
                ct.ThrowIfCancellationRequested();
                var canonical = CanonicalRequested(directory);
                if (!visited.Add(canonical)) throw new IOException("Циклическая ссылка в каталоге Docker-скриптов.");
                if (visited.Count > 512) throw new IOException("Слишком много каталогов Docker-скриптов.");
                if (mapPath(canonical) is null) { unresolved.Add(directory + ": сопоставьте каталог Docker-скриптов"); excluded.Add(directory); continue; }
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (files.Count + pending.Count > 512) throw new IOException("Слишком много файлов Docker-рецепта.");
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) { excluded.Add(entry); unresolved.Add(entry + ": ссылка требует ручного выбора"); continue; }
                    if (Directory.Exists(entry)) pending.Push(entry);
                    else if (Path.GetExtension(entry).ToLowerInvariant() is ".ps1" or ".sh" or ".cmd" or ".bat" or ".py") files.Add(entry);
                    else excluded.Add(entry);
                }
            }
        }
        if (Directory.Exists(Path.Combine(root, "context"))) excluded.Add(Path.Combine(root, "context"));
        foreach (var file in files.Select(DocumentPaths.Canonical).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            var originalPath = DocumentPaths.Canonical(file);
            var destination = mapPath(originalPath);
            var bytes = await DocumentSet.ReadBytesAsync(originalPath, ct) ?? throw new IOException("Docker-файл отсутствует.");
            var role = Path.GetFileName(file) == "Dockerfile" ? DocumentRole.Dockerfile : DocumentRole.DockerBuildFile;
            var original = new ConfigurationDocument(originalPath, role, bytes);
            var reviewed = approved.TryGetValue(originalPath, out var hash) && hash == original.OriginalHash;
            reviews.Add(new(originalPath, destination, original.OriginalHash!, reviewed ? "Проверен вручную" : "Неизвестные поля: проверьте Docker-файл, значения скрыты"));
            if (destination is null || !reviewed)
            { unresolved.Add(originalPath + (destination is null ? ": сопоставьте каталог" : ": проверьте отсутствие секретов")); excluded.Add(originalPath); continue; }
            if (Within(source, destination) || destination.Equals(originalPath, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Назначение Docker-файла ведёт в источник.");
            var target = await documents.AddDocumentAsync(destination, role, ct);
            if (target.Role != role) throw new InvalidOperationException("Назначение Docker-файла совпадает с другой ролью.");
            documents.ProposeRewrite(destination, original.Draft); target.HideReviewValues = true; copied.Add(destination);
            restrictions.Add(new("file", destination, [], role.ToString(), original.OriginalHash!, destination + ": Docker-файл"));
            restrictions.Add(new("hidden-review", destination, [], "docker-file", original.OriginalHash!, destination + ": значения Docker-файла скрыты"));
        }
    }

    private static async Task<IReadOnlyList<string>> ImportDockerSettingsAsync(string source, DocumentSet documents, Func<string, string?> mapPath,
        IReadOnlySet<string> keepPaths, IReadOnlyDictionary<string, string> approved, List<ImportDocumentReview> reviews, List<string> copied,
        List<string> excluded, List<string> unresolved, List<string> resources, List<ImportRestriction> restrictions, CancellationToken ct)
    {
        var path = DocumentPaths.Canonical(Path.Combine(source, ".v8-ci", "gui", "docker.json"));
        var bytes = await DocumentSet.ReadBytesAsync(path, ct);
        if (bytes is null) return [];
        var original = new ConfigurationDocument(path, DocumentRole.DockerPreferences, bytes);
        var destination = mapPath(path);
        var reviewed = approved.TryGetValue(path, out var hash) && hash == original.OriginalHash;
        if (!original.IsSyntaxValid || JsonNode.Parse(original.Draft) is not JsonObject root || root["version"] is not JsonValue version || !version.TryGetValue<int>(out var number) || number != 1)
        {
            reviews.Add(new(path, destination, original.OriginalHash!, "Неподдерживаемые настройки Docker"));
            unresolved.Add(path + ": проверьте формат настроек Docker"); excluded.Add(path); return [];
        }
        var removedAppliedIdentity = root.Remove("appliedImages");
        var leaves = Leaves(root, []).ToArray();
        var unknown = leaves.Any(leaf => !DockerSettingsFields.Known(string.Join(".", leaf.Keys), leaf.Value));
        reviews.Add(new(path, destination, original.OriginalHash!, unknown ? reviewed ? "Проверен вручную" : "Неизвестные поля: значения скрыты" : "Готов к переносу"));
        if (destination is null || unknown && !reviewed)
        { unresolved.Add(path + ": требуется сопоставление или ручная проверка"); excluded.Add(path); return []; }
        if (Within(source, destination) || destination == path) throw new InvalidOperationException("Настройки Docker ведут обратно в источник.");
        var target = await documents.AddDocumentAsync(destination, DocumentRole.DockerPreferences, ct);
        if (target.Role != DocumentRole.DockerPreferences) throw new InvalidOperationException("Настройки Docker совпадают с другой ролью.");
        documents.SetDraft(destination, removedAppliedIdentity ? root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) : original.Draft);
        var recipes = new List<string>();
        foreach (var leaf in leaves)
        {
            var field = string.Join(".", leaf.Keys);
            if (!DockerSettingsFields.IsPath(field) || leaf.Value is not JsonValue scalar || !scalar.TryGetValue<string>(out var text) || string.IsNullOrEmpty(text)) continue;
            if (field == "script.executable" && DockerSettingsFields.IsExecutableAlias(text)) continue;
            if (text.Contains("${", StringComparison.Ordinal)) { unresolved.Add(destination + " · " + field + ": укажите путь без переменной"); continue; }
            var originalPath = CanonicalRequested(Path.GetFullPath(text, source));
            var mapped = mapPath(originalPath);
            if (mapped is null)
            {
                if (keepPaths.Contains(originalPath) && !DockerSettingsFields.IsRecipe(field)) documents.SetJsonValue(destination, leaf.Keys, JsonValue.Create(originalPath));
                else unresolved.Add(destination + " · " + field + ": сопоставьте внешний каталог");
            }
            else documents.SetJsonValue(destination, leaf.Keys, JsonValue.Create(Path.GetRelativePath(documents.Project.RepositoryPath, mapped)));
            if (DockerSettingsFields.IsRecipe(field))
            {
                if (File.Exists(originalPath)) recipes.Add(originalPath);
                else unresolved.Add(destination + " · " + field + ": файл отсутствует");
            }
        }
        documents.ProposeRewrite(destination, target.Draft); copied.Add(destination);
        restrictions.Add(new("file", destination, [], nameof(DocumentRole.DockerPreferences), original.OriginalHash!, destination + ": настройки Docker"));
        if (unknown)
        {
            target.HideReviewValues = true;
            restrictions.Add(new("hidden-review", destination, [], "docker-settings", original.OriginalHash!, destination + ": неизвестные значения скрыты"));
        }
        if (DockerSettingsFields.ImageReference(root) is { } image)
        {
            var label = destination + " · образ"; resources.Add(label);
            restrictions.Add(new("resource", destination, [], "docker-image", ImportGuard.Hash(image), label));
        }
        return recipes;
    }
}
