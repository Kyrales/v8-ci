using System.IO;
using System.Text.Json;
using V8Ci.Gui.Configuration;

namespace V8Ci.Gui.Security;

public enum PolicyReviewChoice { SaveUntrusted, Accept, Cancel }
public sealed record PolicySettings
{
    public int Version { get; init; } = 1;
    public string? ExternalPath { get; init; }
    public PolicyExceptions Manual { get; init; } = new();
    public bool Staged { get; init; }
    public ContinuationPolicySettings Continuation { get; init; } = new();
}

public sealed class PolicyWorkspace
{
    public Projects.ProjectIdentity Project => documents.Project;
    private readonly DocumentSet documents;
    private readonly ConfigurationDocument preferences;
    private readonly ConfigurationDocument generated;
    private readonly PolicyBuilder builder;
    private readonly PolicyTrust trust;
    private readonly EnvironmentWorkspace environment;
    private readonly Func<IReadOnlyDictionary<string, string>> inheritedEnvironment;
    private string? approvedHash;
    private string? approvedPath;
    private IReadOnlyList<PolicyGrant> approvedGrants = [];
    private string? reviewedHash;
    private string? selectedProfile;
    private long selectionRevision;
    private string? EffectiveProfile => selectedProfile ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]);
    public void SelectProfile(string? name)
    {
        var previous = EffectiveProfile;
        selectedProfile = name;
        if (previous == EffectiveProfile) return;
        selectionRevision++;
        Preview = null; approvedHash = null; reviewedHash = null;
        Diagnostic = null;
        Updated?.Invoke(this, EventArgs.Empty);
    }
    private PolicyWorkspace(DocumentSet documents, ConfigurationDocument preferences, ConfigurationDocument generated,
        PolicyBuilder builder, PolicyTrust trust, EnvironmentWorkspace environment, Func<IReadOnlyDictionary<string, string>> inheritedEnvironment)
    { this.documents = documents; this.preferences = preferences; this.generated = generated; this.builder = builder; this.trust = trust; this.environment = environment; this.inheritedEnvironment = inheritedEnvironment; }

    public event EventHandler? Updated;
    public event EventHandler? InputsChanged { add => documents.Changed += value; remove => documents.Changed -= value; }

    public Func<PolicyDraft, Task<PolicyReviewChoice>> Review { get; set; } = _ => Task.FromResult(PolicyReviewChoice.SaveUntrusted);
    public string EffectivePath => Settings.ExternalPath ?? generated.Path;
    public bool IsExternal => Settings.ExternalPath is not null;
    internal bool AutomaticallyTrustGenerated { get; set; }
    public PolicySettings Settings => preferences.Draft.Length == 0 ? new() :
        JsonSerializer.Deserialize<PolicySettings>(preferences.Draft) ?? throw new InvalidOperationException("Некорректные настройки политики.");
    public string? Diagnostic { get; private set; }
    public void RequestReview() { reviewedHash = null; }
    public string PrepareLocalAllureLockRoot() => environment.PrepareLocalAllureLockRoot();
    public PolicyDraft? Preview { get; private set; }
    public bool IsTrusted => Preview is { } draft && trust.IsTrusted(documents.Project.Id, draft.ContentHash, draft.Path) &&
        !documents.IsDirty && PreviewMatchesDisk(draft);
    internal bool ExternalMatchesPreview => !IsExternal || Preview is { } draft && PreviewMatchesDisk(draft);

    public static async Task<PolicyWorkspace> LoadAsync(DocumentSet documents, EnvironmentWorkspace environment, string? root, CancellationToken ct,
        Func<IReadOnlyDictionary<string, string>>? inheritedEnvironment = null)
    {
        var builder = new PolicyBuilder(root);
        var policyPath = Path.Combine(root ?? PolicyBuilder.DefaultRoot,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(documents.Project.Id))), "host-policy.yaml");
        var preferences = await documents.AddDocumentAsync(Path.Combine(Path.GetDirectoryName(policyPath)!, "settings.json"), DocumentRole.PolicyPreferences, ct);
        var generated = await documents.AddDocumentAsync(policyPath, DocumentRole.HostPolicy, ct);
        if (preferences.Role != DocumentRole.PolicyPreferences || generated.Role != DocumentRole.HostPolicy)
            throw new InvalidOperationException("Файл политики совпадает с другим файлом проекта.");
        var workspace = new PolicyWorkspace(documents, preferences, generated, builder,
            new PolicyTrust(Path.Combine(root ?? PolicyBuilder.DefaultRoot, "trust")), environment, inheritedEnvironment ?? ProcessEnvironmentSnapshot);
        var settings = workspace.Settings;
        if (settings.Version != 1 || settings.Manual is null || settings.Continuation is null)
            throw new InvalidOperationException("Неподдерживаемая версия настроек политики.");
        documents.HostPolicy = workspace;
        await workspace.RefreshAsync(ct);
        return workspace;
    }

    public void SetSettings(PolicySettings settings)
    {
        if (settings.Version != 1 || settings.Manual is null || settings.Continuation is null) throw new ArgumentException("Некорректные настройки политики.");
        if (settings.ExternalPath != Settings.ExternalPath) throw new InvalidOperationException("Выберите внешний файл через диалог выбора политики.");
        preferences.Draft = JsonSerializer.Serialize(settings, V8Ci.Gui.Storage.SettingsJson.Options);
        approvedHash = null; reviewedHash = null;
    }

    public async Task SelectExternalAsync(string path, CancellationToken ct)
    {
        var canonical = DocumentPaths.Canonical(Path.GetFullPath(path));
        var bytes = await DocumentSet.ReadBytesAsync(canonical, ct) ?? throw new IOException("Файл политики отсутствует.");
        _ = ParseExternal(canonical, bytes);
        if (documents.Documents.Any(file => file.Path.Equals(canonical, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Внешняя политика совпадает с файлом проекта или генерируемой политикой.");
        preferences.Draft = JsonSerializer.Serialize(Settings with { ExternalPath = canonical }, V8Ci.Gui.Storage.SettingsJson.Options);
        generated.Draft = generated.OriginalText;
        approvedHash = null; reviewedHash = null;
        await RefreshAsync(ct);
    }

    public async Task UseGeneratedAsync(CancellationToken ct)
    {
        preferences.Draft = JsonSerializer.Serialize(Settings with { ExternalPath = null }, V8Ci.Gui.Storage.SettingsJson.Options);
        approvedHash = null; reviewedHash = null; await RefreshAsync(ct);
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        var revision = selectionRevision;
        try
        {
            var settings = Settings;
            if (settings.ExternalPath is { } path)
                Preview = ParseExternal(path, await DocumentSet.ReadBytesAsync(path, ct) ?? throw new IOException("Внешняя политика отсутствует."));
            else
            {
                var profile = selectedProfile;
                var snapshot = await environment.CreateSnapshotAsync(inheritedEnvironment());
                if (revision != selectionRevision) return;
                var draft = builder.Build(documents.Project, documents, settings.Staged,
                    snapshot, settings.Manual, settings.Continuation, profile);
                Preview = draft with { FileHash = ConfigurationDocument.Hash(generated.EncodeText(draft.Text)) };
            }
            Diagnostic = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
        { Preview = null; Diagnostic = error is IOException or UnauthorizedAccessException ? "Не удалось прочитать файл политики." : error.Message; }
        Updated?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshSavedAsync(CancellationToken ct)
    {
        var revision = selectionRevision;
        try
        {
            var draft = ParseExternal(EffectivePath, await DocumentSet.ReadBytesAsync(EffectivePath, ct) ?? throw new IOException("Политика отсутствует."));
            if (revision != selectionRevision) return;
            if (!IsExternal && !draft.Text.StartsWith(PolicyBuilder.ProfileHeader(EffectiveProfile), StringComparison.Ordinal))
                throw new InvalidOperationException("Подтвердите доступы выбранного профиля при сохранении.");
            Preview = draft; Diagnostic = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
        { Preview = null; Diagnostic = error.Message; }
        Updated?.Invoke(this, EventArgs.Empty);
    }

    internal async Task<bool> PrepareSaveAsync(CancellationToken ct)
    {
        await RefreshAsync(ct);
        if (Preview is not { } draft) return false;
        if (!IsExternal) generated.Draft = draft.Text;
        var inputHashes = documents.Documents.ToDictionary(document => document.Path, document => document.DraftHash, StringComparer.OrdinalIgnoreCase);
        if (reviewedHash != draft.ContentHash && !trust.IsTrusted(documents.Project.Id, draft.ContentHash, draft.Path))
        {
            var grants = PolicyGrant.Read(draft.Text,draft.Path);
            var previousGrants = trust.ApprovedGrants(documents.Project.Id);
            var additions = grants.Where(grant => !grant.IsCoveredBy(previousGrants)).ToArray();
            var corrupt = false;
            try { if (generated.OriginalText.Length != 0) _ = ParsePermissions(generated.OriginalText); }
            catch (Exception error) when (error is YamlDotNet.Core.YamlException or InvalidOperationException or ArgumentException or IndexOutOfRangeException)
            { corrupt = true; }
            var changes = additions.Select(grant => "+ " + grant.Display).ToArray();
            if (corrupt) changes = ["Существующая автополитика повреждена и будет пересоздана.", .. changes];
            var choice = additions.Length == 0 || AutomaticallyTrustGenerated && !IsExternal
                ? PolicyReviewChoice.Accept : await Review(draft with { TrustChanges = changes });
            if (choice == PolicyReviewChoice.Cancel) { Diagnostic = "Сохранение политики отменено."; return false; }
            reviewedHash = draft.ContentHash;
            if (choice == PolicyReviewChoice.Accept)
            { approvedHash = draft.ContentHash; approvedPath = draft.Path; approvedGrants = previousGrants.Concat(grants).Distinct().ToArray(); }
        }
        await RefreshAsync(ct);
        if (Preview?.ContentHash != draft.ContentHash || Preview.Path != draft.Path || documents.Documents.Count != inputHashes.Count || documents.Documents.Any(document =>
            !inputHashes.TryGetValue(document.Path, out var hash) || hash != document.DraftHash) || !ExternalMatchesPreview)
        { approvedHash = null; reviewedHash = null; Diagnostic = "Настройки или политика изменились во время просмотра."; return false; }
        return true;
    }

    internal bool AfterSave()
    {
        if (!documents.IsDirty && Preview is { } draft && approvedHash == draft.ContentHash && approvedPath == draft.Path && PreviewMatchesDisk(draft))
        {
            try { trust.AcceptPermissions(documents.Project.Id, draft.ContentHash, draft.Path, approvedGrants); approvedHash = null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Diagnostic = "Настройки сохранены, но не удалось сохранить подтверждение доступов."; Updated?.Invoke(this, EventArgs.Empty); return false; }
        }
        Updated?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private static IReadOnlyDictionary<string, string> ProcessEnvironmentSnapshot() => Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
        .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);

    private static bool PreviewMatchesDisk(PolicyDraft draft)
    {
        try
        {
            if (!File.Exists(draft.Path) || !DocumentPaths.Canonical(draft.Path).Equals(draft.Path, StringComparison.OrdinalIgnoreCase)) return false;
            using var stream = new FileStream(draft.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 10 * 1024 * 1024) return false;
            var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
            return ConfigurationDocument.Hash(bytes) == draft.ContentHash;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static PolicyDraft ParseExternal(string path, byte[] bytes)
    {
        var document = new ConfigurationDocument(path, DocumentRole.HostPolicy, bytes);
        if (!document.IsSyntaxValid) throw new InvalidOperationException("Некорректный файл политики.");
        var root = FieldValidation.ToJson(document.YamlRoot) as System.Text.Json.Nodes.JsonObject ?? throw new InvalidOperationException("Ожидается объект политики.");
        var allowed = new[] { "allowed_env", "mount_roots", "approved_shared_lock_roots", "sonar_mounts", "continuation", "resource_registry_root" };
        if (root.Any(entry => !allowed.Contains(entry.Key, StringComparer.Ordinal))) throw new InvalidOperationException("Неизвестное поле политики.");
        var permissions = ParsePermissions(document.Draft);
        return new(path, document.Draft, permissions, permissions) { StagedEnabled = root["continuation"] is not null, FileHash = ConfigurationDocument.Hash(bytes) };
    }

    private static string[] ParsePermissions(string text)
    {
        var stream = new YamlDotNet.RepresentationModel.YamlStream(); stream.Load(new StringReader(text));
        var root = FieldValidation.ToJson(stream.Documents[0].RootNode) as System.Text.Json.Nodes.JsonObject ?? throw new InvalidOperationException("Ожидается объект политики.");
        var permissions = new List<string>();
        foreach (var (key, label) in new[] { ("allowed_env", "Переменная: "), ("mount_roots", "Монтирование: "), ("approved_shared_lock_roots", "Общая блокировка: ") })
        {
            if (root[key] is null) continue;
            if (root[key] is not System.Text.Json.Nodes.JsonArray list) throw new InvalidOperationException("Ожидается список разрешений: " + key);
            foreach (var entry in list)
                if (entry is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var permission)) permissions.Add(label + permission);
                else throw new InvalidOperationException("Ожидается строка разрешения: " + key);
        }
        if (root["continuation"] is { } continuation) permissions.Add("Продолжение CI: " + continuation.ToJsonString());
        if (root["sonar_mounts"] is { } sonar)
        {
            if (sonar is not System.Text.Json.Nodes.JsonArray grants) throw new InvalidOperationException("Ожидается список разрешений sonar_mounts.");
            foreach (var item in grants)
            {
                if (item is not System.Text.Json.Nodes.JsonObject grant || grant.Count != 2 ||
                    grant["endpoint"] is not System.Text.Json.Nodes.JsonValue endpoint || !endpoint.TryGetValue<string>(out var endpointText) ||
                    grant["root"] is not System.Text.Json.Nodes.JsonValue directory || !directory.TryGetValue<string>(out var rootText))
                    throw new InvalidOperationException("Укажите endpoint и root разрешения SonarScanner.");
                new SonarMountGrant(endpointText, rootText).Validate();
                permissions.Add("SonarScanner: " + endpointText + " → " + rootText);
            }
        }
        return permissions.ToArray();
    }
}
