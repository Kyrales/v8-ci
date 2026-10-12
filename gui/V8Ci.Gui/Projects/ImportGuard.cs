using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Projects;

public sealed record ImportRestriction(string Kind, string DocumentPath, string[] Keys, string Format, string OriginalHash, string Label, string? AcceptedHash = null);
public sealed class ImportGuard
{
    private sealed record State(int Version, ImportRestriction[] Restrictions);
    private readonly DocumentSet documents;
    private readonly ConfigurationDocument state;
    private readonly EnvironmentWorkspace environment;
    private ImportGuard(DocumentSet documents, ConfigurationDocument state, EnvironmentWorkspace environment)
    { this.documents = documents; this.state = state; this.environment = environment; }
    public IReadOnlyList<ImportRestriction> Restrictions
    {
        get
        {
            if (state.Draft.Length == 0) return [];
            var value = JsonSerializer.Deserialize<State>(state.Draft);
            if (value is not { Version: 1, Restrictions: not null } || value.Restrictions.Length > 10000 ||
                value.Restrictions.Any(issue => issue is null || issue.Kind is not ("resource" or "path" or "hidden-review" or "format" or "file" or "path-field") ||
                    string.IsNullOrWhiteSpace(issue.Label) || issue.Keys is null || issue.Keys.Any(key => key is null) ||
                    issue.DocumentPath is null || issue.Format is null || issue.OriginalHash is null ||
                    issue.Kind is "resource" or "hidden-review" or "format" or "file" or "path-field" && (!Path.IsPathFullyQualified(issue.DocumentPath) ||
                        string.IsNullOrEmpty(issue.Format) || !Regex.IsMatch(issue.OriginalHash, @"\A[0-9A-F]{64}\z", RegexOptions.CultureInvariant)) ||
                    issue.Kind == "format" && issue.Format is not ("vanessa" or "vanessa-runner") ||
                    issue.Kind == "file" && issue.Format is not ("Dockerfile" or "DockerBuildFile" or "DockerPreferences")))
                throw new InvalidOperationException("Некорректное состояние копирования.");
            return value.Restrictions;
        }
    }
    public bool IsBlocked
    {
        get
        {
            try { return Restrictions.Any(issue => issue.Kind is not ("hidden-review" or "format" or "file") &&
                (issue.Kind == "path-field" ? !PathResolved(issue) : issue.Kind != "resource" || !ResourceResolved(issue))); }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { return true; }
        }
    }
    public IReadOnlyList<string> PendingLabels
    {
        get
        {
            try { return Restrictions.Where(Pending).Select(issue => issue.Label).Distinct(StringComparer.Ordinal).ToArray(); }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { return ["Не удалось прочитать результаты копирования настроек."]; }
        }
    }
    private bool Pending(ImportRestriction issue) => issue.Kind is not ("hidden-review" or "format" or "file") &&
        (issue.Kind == "path-field" ? !PathResolved(issue) : issue.Kind != "resource" || !ResourceResolved(issue));
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci-gui", "imports");
    public static async Task<ImportGuard> LoadAsync(DocumentSet documents, string? root, CancellationToken ct, string? environmentRoot = null)
    {
        var path = Path.Combine(root ?? DefaultRoot, Hash(documents.Project.Id), "import-state.json");
        var document = await documents.AddDocumentAsync(path, DocumentRole.ImportPreferences, ct);
        if (document.Role != DocumentRole.ImportPreferences) throw new InvalidOperationException("Файл состояния совпадает с другим файлом настроек.");
        var environment = await EnvironmentWorkspace.LoadAsync(documents, environmentRoot ?? (root is null ? null : Path.Combine(root, "environment")), ct);
        var guard = new ImportGuard(documents, document, environment);
        foreach (var issue in guard.Restrictions.Where(issue => issue.Kind == "file"))
        {
            var role = Enum.Parse<DocumentRole>(issue.Format);
            var attached = await documents.AddDocumentAsync(issue.DocumentPath, role, ct);
            if (attached.Role != role) throw new InvalidOperationException("Перенесённый файл совпадает с другим документом.");
        }
        documents.ImportGuard = guard; guard.ApplyMetadata(); return guard;
    }
    internal static async Task LoadExistingAsync(DocumentSet documents, CancellationToken ct, string? root = null, string? environmentRoot = null)
    {
        if (File.Exists(Path.Combine(root ?? DefaultRoot, Hash(documents.Project.Id), "import-state.json")))
            await LoadAsync(documents, root, ct, environmentRoot);
    }
    internal void SetRestrictions(IEnumerable<ImportRestriction> restrictions)
    { state.Draft = JsonSerializer.Serialize(new State(1, restrictions.ToArray())); ApplyMetadata(); }
    private void ApplyMetadata()
    {
        foreach (var issue in Restrictions.Where(issue => issue.Kind == "format"))
            if (documents.Documents.FirstOrDefault(document => document.Path.Equals(issue.DocumentPath, StringComparison.OrdinalIgnoreCase)) is { Role: DocumentRole.TestSettings } document)
                documents.SetTestSettingsFormatDraft(document.Path, issue.Format);
        foreach (var issue in Restrictions.Where(issue => issue.Kind == "hidden-review"))
            if (documents.Documents.FirstOrDefault(document => document.Path.Equals(issue.DocumentPath, StringComparison.OrdinalIgnoreCase)) is { } document)
                document.HideReviewValues = true;
    }
    public void AcknowledgeSharedResource(string label)
    {
        var restrictions = Restrictions.ToArray();
        var index = Array.FindIndex(restrictions, issue => issue.Kind == "resource" && issue.Label == label);
        if (index < 0) throw new ArgumentException("Ресурс отсутствует в списке копирования.");
        var value = ResourceValue(restrictions[index]);
        if (string.IsNullOrWhiteSpace(value) || value.Contains("${", StringComparison.Ordinal)) throw new InvalidOperationException("Укажите имя ресурса.");
        restrictions[index] = restrictions[index] with { AcceptedHash = Hash(value) }; SetRestrictions(restrictions);
    }
    public void SetSharedResources(IEnumerable<string> labels)
    {
        var selected = labels.ToHashSet(StringComparer.Ordinal);
        var restrictions = Restrictions.ToArray();
        if (selected.Any(label => !restrictions.Any(issue => issue.Kind == "resource" && issue.Label == label)))
            throw new ArgumentException("Ресурс отсутствует в списке копирования.");
        for (var index = 0; index < restrictions.Length; index++)
        {
            var issue = restrictions[index];
            if (issue.Kind != "resource") continue;
            string? accepted = null;
            if (selected.Contains(issue.Label))
            {
                var value = ResourceValue(issue);
                if (string.IsNullOrWhiteSpace(value) || value.Contains("${", StringComparison.Ordinal))
                    throw new InvalidOperationException("Укажите имя ресурса.");
                accepted = Hash(value);
            }
            restrictions[index] = issue with { AcceptedHash = accepted };
        }
        SetRestrictions(restrictions);
    }
    public string? ResourceName(string label) => Restrictions.FirstOrDefault(issue => issue.Kind == "resource" && issue.Label == label) is { } issue ? ResourceValue(issue) : null;
    private bool ResourceResolved(ImportRestriction issue)
    {
        var value = ResourceValue(issue);
        if (string.IsNullOrWhiteSpace(value) || value.Contains("${", StringComparison.Ordinal)) return false;
        var hash = Hash(value); return hash != issue.OriginalHash || hash == issue.AcceptedHash;
    }
    private bool PathResolved(ImportRestriction issue)
    {
        try
        {
            var value = new ConfigurationForm(documents, issue.DocumentPath, issue.Format).ReadValue(issue.Keys)?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(value) || value.Contains('$')) return false;
            // VA's runtime-relative base is intentionally not inferred from its JSON owner.
            if (ImportFieldRules.IsVa(issue.Format) && !Path.IsPathFullyQualified(value)) return false;
            var path = Path.GetFullPath(value, Path.GetDirectoryName(issue.DocumentPath)!);
            var canonical = Directory.Exists(path) ? ProjectCatalog.FinalPath(path) : DocumentPaths.Canonical(path);
            return (File.Exists(canonical) || Directory.Exists(canonical)) && Hash(canonical.ToUpperInvariant()) != issue.OriginalHash;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return false; }
    }
    private string? ResourceValue(ImportRestriction issue)
    {
        try
        {
            var value = issue.Format == "docker-image"
                ? DockerSettingsFields.ImageReference(System.Text.Json.Nodes.JsonNode.Parse(documents.Get(issue.DocumentPath).Draft))
                : new ConfigurationForm(documents, issue.DocumentPath, issue.Format).ReadValue(issue.Keys)?.GetValue<string>();
            if (value is null) return null;
            var resolved = Regex.Replace(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", match => environment.ReadValue(match.Groups[1].Value) ?? match.Value, RegexOptions.CultureInvariant);
            if (ImportFieldRules.Connection(issue.Format, issue.Keys) && !ImportFieldRules.CredentialFreeConnection(resolved)) return null;
            return resolved;
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or ArgumentException) { return null; }
    }
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
