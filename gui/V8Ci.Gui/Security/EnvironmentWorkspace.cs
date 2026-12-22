using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;

namespace V8Ci.Gui.Security;

public enum EnvironmentSource { Protected, PlainFile }

public sealed class EnvironmentWorkspace
{
    private sealed class StoredEntry
    {
        public string Name { get; set; } = "";
        public EnvValueKind Kind { get; set; }
        public string? Value { get; set; }
        public bool ProtectInPlainSource { get; set; }
    }
    private sealed class StoredEnvironment
    {
        public int Version { get; set; }
        public string ProjectId { get; set; } = "";
        public EnvironmentSource Source { get; set; }
        public string? PlainPath { get; set; }
        public List<StoredEntry> Entries { get; set; } = [];
        public List<string> PlaintextAcceptedPaths { get; set; } = [];
        public List<string> DeclaredNames { get; set; } = [];
    }
    private readonly DocumentSet documents;
    private readonly ConfigurationDocument protectedDocument;
    private readonly string? defaultPlainPath;

    private readonly Dictionary<string, HashSet<string>> affectedProfiles = new(StringComparer.OrdinalIgnoreCase);

    internal void TrackAffectedProfiles(string variable, IEnumerable<string> profiles)
    {
        if (!documents.Documents.Any(file => file.IsEnvironment && file.IsDirty)) affectedProfiles.Clear();
        if (!affectedProfiles.TryGetValue(variable, out var names))
            affectedProfiles[variable] = names = new(StringComparer.Ordinal);
        names.UnionWith(profiles);
    }

    public IReadOnlyList<string> AffectedProfileChanges => documents.Documents.Any(file => file.IsEnvironment && file.IsDirty)
        ? affectedProfiles.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key + " · " + string.Join(", ", pair.Value.Order(StringComparer.Ordinal))).ToArray()
        : [];

    public EnvironmentSource Source => ReadStored().Source;
    public string? PlainPath => ReadStored().PlainPath;
    public string ProtectedPath => protectedDocument.Path;
    internal EnvironmentWorkspace ForDraft(DocumentSet draft) =>
        new(draft, draft.Get(ProtectedPath), defaultPlainPath is not null);
    public IReadOnlyList<string> DeclaredNames => ReadStored().DeclaredNames;
    public IReadOnlyList<string> PlaintextChangesRequiringConsent => documents.Documents.Where(file => file.Role == DocumentRole.Environment && file.IsDirty &&
        !ReadStored().PlaintextAcceptedPaths.Contains(file.Path, StringComparer.OrdinalIgnoreCase)).Select(file => file.Path).ToArray();
    public void AcceptPlaintextPaths(IReadOnlyList<string> paths)
    {
        var stored = ReadStored();
        foreach (var path in paths)
        {
            if (!documents.Documents.Any(file => file.Role == DocumentRole.Environment && file.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Состав файлов окружения изменился.");
            if (!stored.PlaintextAcceptedPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) stored.PlaintextAcceptedPaths.Add(path);
        }
        WriteStored(stored);
    }
    private EnvironmentWorkspace(DocumentSet documents, ConfigurationDocument protectedDocument, bool useProjectPlainFile)
    {
        this.documents = documents; this.protectedDocument = protectedDocument;
        var candidate = Path.Combine(documents.Project.RepositoryPath, ".env");
        defaultPlainPath = useProjectPlainFile && File.Exists(candidate) ? candidate : null;
    }

    public static async Task<EnvironmentWorkspace> LoadAsync(DocumentSet documents, string? root, CancellationToken ct, bool useProjectPlainFile = true)
    {
        root ??= V8Ci.Gui.Storage.UserStorage.PathFor("preferences/environments");
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(documents.Project.Id)));
        var path = Path.Combine(Path.GetFullPath(root), key, "environment.bin");
        var file = await documents.AddDocumentAsync(path, DocumentRole.ProtectedEnvironment, ct).ConfigureAwait(false);
        if (file.Role != DocumentRole.ProtectedEnvironment) throw new IOException("Путь хранилища занят другим документом.");
        var workspace = new EnvironmentWorkspace(documents, file, useProjectPlainFile);
        var stored = workspace.ReadStored();
        if (stored.Source == EnvironmentSource.PlainFile)
            await workspace.AttachPlainFileAsync(stored.PlainPath!, ct).ConfigureAwait(false);
        return workspace;
    }

    private StoredEnvironment ReadStored()
    {
        if (protectedDocument.Draft.Length == 0) return new() { Version = 1, ProjectId = documents.Project.Id,
            Source = defaultPlainPath is null ? EnvironmentSource.Protected : EnvironmentSource.PlainFile, PlainPath = defaultPlainPath };
        try
        {
            var stored = JsonSerializer.Deserialize<StoredEnvironment>(protectedDocument.Draft) ?? throw new JsonException();
            if (stored.Version != 1 || stored.ProjectId != documents.Project.Id || !Enum.IsDefined(stored.Source) || stored.Entries is null || stored.Entries.Count > 10000 || stored.PlaintextAcceptedPaths is null || stored.PlaintextAcceptedPaths.Count > 10000 || stored.DeclaredNames is null || stored.DeclaredNames.Count > 10000 || stored.DeclaredNames.Any(name => !EnvDocument.ValidName(name)) ||
                stored.Source == EnvironmentSource.PlainFile && (stored.PlainPath is null || !Path.IsPathFullyQualified(stored.PlainPath))) throw new JsonException();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in stored.Entries)
                if (entry is null || !EnvDocument.ValidName(entry.Name) || !names.Add(entry.Name) || !Enum.IsDefined(entry.Kind) ||
                    entry.Kind is EnvValueKind.Value or EnvValueKind.SecretReference && entry.Value is null || entry.Value?.Contains('\0') == true)
                    throw new JsonException();
            return stored;
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        { throw new IOException("Не удалось прочитать настройки окружения проекта."); }
    }

    private void WriteStored(StoredEnvironment stored) => documents.SetDraft(protectedDocument.Path, JsonSerializer.Serialize(stored, V8Ci.Gui.Storage.SettingsJson.Options));

    private async Task<ConfigurationDocument> AttachPlainFileAsync(string path, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Укажите полный путь env-файла.");
        var file = await documents.AddDocumentAsync(path, DocumentRole.Environment, ct).ConfigureAwait(false);
        if (file.Role != DocumentRole.Environment) throw new InvalidOperationException("Этот файл уже используется для других настроек.");
        return file;
    }
    public async Task UsePlainFileAsync(string path, CancellationToken ct)
    {
        var file = await AttachPlainFileAsync(path, ct).ConfigureAwait(false);
        var stored = ReadStored(); stored.Source = EnvironmentSource.PlainFile; stored.PlainPath = file.Path;
        WriteStored(stored);
    }
    public void UseProtected()
    {
        var stored = ReadStored(); stored.Source = EnvironmentSource.Protected; WriteStored(stored);
    }

    public EnvDocument Current
    {
        get
        {
            var stored = ReadStored();
            var env = stored.Source == EnvironmentSource.PlainFile
                ? EnvDocument.Parse(documents.Get(stored.PlainPath!).Draft) : EnvDocument.Parse("");
            foreach (var entry in stored.Entries)
            {
                if (stored.Source == EnvironmentSource.PlainFile && !entry.ProtectInPlainSource) continue;
                env.Set(entry.Name, entry.Kind, entry.Kind == EnvValueKind.SecretReference ? entry.Name : entry.Value);
            }
            return env;
        }
    }

    public string? ReadValue(string name)
    {
        var stored = ReadStored();
        var entry = stored.Entries.FirstOrDefault(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (stored.Source == EnvironmentSource.PlainFile && entry?.ProtectInPlainSource != true)
            return Current[name];
        return entry?.Kind switch { EnvValueKind.Unset or null => null, EnvValueKind.Empty => "", _ => entry.Value };
    }
    internal void SetProtectedSecret(string name, string value)
    {
        if (!EnvDocument.ValidName(name) || value.Contains('\0') || Encoding.UTF8.GetByteCount(value) > 512 * 1024)
            throw new ArgumentException("Недопустимое значение переменной.");
        var stored = ReadStored();
        if (stored.Source == EnvironmentSource.PlainFile)
        {
            var plain = EnvDocument.Parse(documents.Get(stored.PlainPath!).Draft);
            if (plain.Entries.Any(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                plain.Set(name, EnvValueKind.Unset, null);
                documents.SetDraft(stored.PlainPath!, plain.Text);
            }
        }
        stored.Entries.RemoveAll(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        stored.Entries.Add(new() { Name = name, Kind = value.Length == 0 ? EnvValueKind.Empty : EnvValueKind.SecretReference,
            Value = value, ProtectInPlainSource = true });
        WriteStored(stored);
    }
    public void Set(string name, EnvValueKind kind, string? value)
    {
        if (value is not null && (value.Contains('\0') || Encoding.UTF8.GetByteCount(value) > 512 * 1024)) throw new ArgumentException("Недопустимое значение переменной.");
        var stored = ReadStored();
        var config = documents.Get(documents.ConfigurationPath);
        var allurePassword = config.IsSyntaxValid && FieldValidation.ToJson(config.YamlRoot) is JsonObject root
            ? ProjectFieldBinding.Reference(AllureSettings(root)?["auth"]?["password"]?.ToString()) : null;
        if (name.Equals(allurePassword, StringComparison.OrdinalIgnoreCase) ||
            stored.Entries.Any(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && entry.ProtectInPlainSource))
        {
            SetProtectedSecret(name, value ?? "");
            return;
        }
        if (stored.Source == EnvironmentSource.PlainFile)
        {
            var env = Current;
            env.Set(name, kind == EnvValueKind.SecretReference ? EnvValueKind.Value : kind, value);
            documents.SetDraft(stored.PlainPath!, env.Text);
            if (!stored.DeclaredNames.Contains(name, StringComparer.OrdinalIgnoreCase)) { stored.DeclaredNames.Add(name); WriteStored(stored); }
            return;
        }
        // Validate state/name without putting the secret value in EnvDocument.Text.
        var validation = EnvDocument.Parse("");
        validation.Set(name, kind, kind == EnvValueKind.SecretReference ? name : value);
        if (kind == EnvValueKind.SecretReference && (value is null || value.Contains('\0'))) throw new ArgumentException("Не задано защищённое значение.");
        stored.Entries.RemoveAll(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        stored.Entries.Add(new() { Name = name, Kind = kind, Value = kind == EnvValueKind.Unset ? null : kind == EnvValueKind.Empty ? "" : value });
        WriteStored(stored);
    }

    public void Remove(string name)
    {
        if (!EnvDocument.ValidName(name)) throw new ArgumentException("Некорректное имя переменной.");
        var stored = ReadStored();
        if (stored.Source == EnvironmentSource.PlainFile)
        {
            var env = Current; env.Set(name, EnvValueKind.Unset, null); documents.SetDraft(stored.PlainPath!, env.Text);
        }
        stored.Entries.RemoveAll(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        stored.DeclaredNames.RemoveAll(declared => declared.Equals(name, StringComparison.OrdinalIgnoreCase));
        WriteStored(stored);
    }
    public void RemoveInvalidLine(int line, string expectedHash)
    {
        var stored = ReadStored();
        if (stored.Source != EnvironmentSource.PlainFile) throw new InvalidOperationException("Источник окружения изменился.");
        var document = documents.Get(stored.PlainPath!);
        if (document.DraftHash != expectedHash) throw new InvalidOperationException("Черновик изменился.");
        var env = Current;
        if (!env.Diagnostics.Any(diagnostic => diagnostic.Line == line)) throw new InvalidOperationException("Строка уже исправлена.");
        documents.SetDraft(stored.PlainPath!, env.WithoutLine(line));
    }

    public async Task<IReadOnlyDictionary<string, string>> CreateSnapshotAsync(IReadOnlyDictionary<string, string> inherited, IReadOnlyList<string>? onlyStageIds = null, bool includeAllureProjectIdFallback = true)
    {
        var stored = ReadStored();
        var secrets = stored.Entries.Where(entry => entry.Kind == EnvValueKind.SecretReference &&
                (stored.Source == EnvironmentSource.Protected || entry.ProtectInPlainSource))
            .ToDictionary(entry => entry.Name, entry => entry.Value!, StringComparer.OrdinalIgnoreCase);
        var current = Current;
        var inheritedValues = new Dictionary<string, string>(inherited, StringComparer.OrdinalIgnoreCase);
        inheritedValues.Remove("V8CI_ALLURE_AUTO_BRANCH");
        inheritedValues.Remove("V8CI_ALLURE_GIT_ORIGIN");
        foreach (var name in UnusedAllureAuthVariables(onlyStageIds))
        {
            current.Set(name, EnvValueKind.Unset, null);
            inheritedValues.Remove(name);
        }
        var snapshot = await EnvironmentSnapshot.CreateAsync(documents.Project.Id, current, inheritedValues, protectedValues: secrets, allowMissingSecrets: onlyStageIds is not null);
        if (!includeAllureProjectIdFallback) return snapshot;
        if (ResolveAllureProjectIdFallback(snapshot, onlyStageIds) is not { } projectId) return snapshot;
        var result = new Dictionary<string, string>(snapshot, StringComparer.OrdinalIgnoreCase) { ["ALLURE_PROJECT_ID"] = projectId };
        if (AllureBranchFromCheckout() is { } branch && AllureProjectIdFromBranch(branch) == projectId)
            result["V8CI_ALLURE_AUTO_BRANCH"] = branch;
        return new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(result);
    }

    public string? ResolveAllureProjectIdFallback(IReadOnlyDictionary<string, string> snapshot, IReadOnlyList<string>? onlyStageIds = null)
    {
        if (!RequiresAllureFor(onlyStageIds) || !string.IsNullOrWhiteSpace(snapshot.GetValueOrDefault("ALLURE_PROJECT_ID"))) return null;
        return AllureProjectIdFromBranch(AllureBranchFromCheckout() ?? "local");
    }

    private string? AllureBranchFromCheckout()
    {
        var gitPath = Path.Combine(documents.Project.RepositoryPath, ".git");
        // Linked worktrees and submodules store a pointer instead of a .git directory.
        if (File.Exists(gitPath))
        {
            var pointer = File.ReadAllText(gitPath).Trim();
            if (!pointer.StartsWith("gitdir: ", StringComparison.Ordinal)) throw new IOException("Некорректный файл .git проекта.");
            gitPath = Path.GetFullPath(pointer[8..].Trim(), documents.Project.RepositoryPath);
        }
        var headPath = Path.Combine(gitPath, "HEAD");
        var head = File.Exists(headPath) ? File.ReadAllText(headPath).Trim() : "";
        const string prefix = "ref: refs/heads/";
        return head.StartsWith(prefix, StringComparison.Ordinal) ? head[prefix.Length..] : null;
    }

    internal static string AllureProjectIdFromBranch(string branch)
    {
        var projectId = Regex.Replace(branch, "[^A-Za-z0-9]+", "-").Trim('-').ToLowerInvariant();
        if (projectId.Length > 0) return projectId[..Math.Min(128, projectId.Length)];
        var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(branch));
        return "ref-" + Convert.ToHexStringLower(digest)[..12];
    }

    internal static bool IsLegacyAllureLock(string name) => name.Equals("ALLURE_LOCK_ROOT", StringComparison.OrdinalIgnoreCase);
    internal static JsonObject? AllureSettings(JsonObject root) => root["version"]?.ToString() == "1"
        ? root["allure"] as JsonObject : root["report"]?["publish"]?["allure"] as JsonObject;

    internal IEnumerable<string> UnusedAllureAuthVariables(IReadOnlyList<string>? stageKinds)
    {
        var document = documents.Get(documents.ConfigurationPath);
        if (!document.IsSyntaxValid || FieldValidation.ToJson(document.YamlRoot) is not JsonObject root ||
            AllureSettings(root) is not { } allure || allure["auth"] is not JsonObject auth ||
            (auth["enabled"]?.ToString() == "true" && (stageKinds is null || stageKinds.Contains("report.publish"))))
            return [];
        var names = new[] { auth["username"]?.ToString(), auth["password"]?.ToString() }
            .OfType<string>().Select(ProjectFieldBinding.Reference).OfType<string>();
        allure.Remove("auth");
        var remaining = root.ToJsonString();
        return names.Where(name => !remaining.Contains("${" + name + "}", StringComparison.OrdinalIgnoreCase) &&
            !remaining.Contains('"' + name + '"', StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public bool RequiresAllureProjectId => documents.Get(documents.ConfigurationPath).Draft.Contains("${ALLURE_PROJECT_ID}", StringComparison.Ordinal);
    public bool RequiresAllureFor(IReadOnlyList<string>? onlyStageIds) => RequiresAllureProjectId && (onlyStageIds is null || onlyStageIds.Contains("report.publish", StringComparer.Ordinal));
}
