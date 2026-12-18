using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Views;

public sealed record EnvironmentRow(string Name, EnvValueKind Kind, string Purpose, bool OverridesInherited = false);
public sealed record CredentialBinding(string Purpose, string Variable, bool HasLiteral, string[] Keys, string DraftHash, bool Inherited = false);
public sealed class EnvironmentEditorViewModel
{
    public EnvironmentWorkspace Workspace { get; }
    public DocumentSet Documents { get; }
    public string SelectedProfile { get; set; }
    public string? PreferredVariable { get; set; }
    private readonly IReadOnlyDictionary<string, string> inherited;
    public bool IncludeProjectBindings { get; }
    public EnvironmentEditorViewModel(EnvironmentWorkspace workspace, DocumentSet documents, IReadOnlyDictionary<string, string>? inherited = null, bool includeProjectBindings = true)
    {
        Workspace = workspace; Documents = documents; IncludeProjectBindings = includeProjectBindings;
        this.inherited = inherited is null ? Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => entry.Value?.ToString() ?? "", StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(inherited, StringComparer.OrdinalIgnoreCase);
        var selected = Root()?["default_profile"]?.ToString();
        SelectedProfile = selected is not null && Profiles.Contains(selected) ? selected : "";
    }
    private JsonObject? Root()
    {
        if(!IncludeProjectBindings)return null;
        var document = Documents.Get(Documents.ConfigurationPath);
        return document.IsSyntaxValid && !document.IsReadOnly ? new ConfigurationForm(Documents, document.Path, "orchestrator").ReadValue([]) as JsonObject : null;
    }
    public IReadOnlyList<string> Profiles => Root()?["profiles"] is JsonObject profiles ? profiles.Select(pair => pair.Key).ToArray() : [];
    public IReadOnlyList<CredentialBinding> Credentials
    {
        get
        {
            var root = Root();
            if (root is null) return [];
            var selectedProfile = SelectedProfile.Length > 0 && root["profiles"] is JsonObject profiles ? profiles[SelectedProfile] as JsonObject : null;
            if (SelectedProfile.Length > 0 && selectedProfile is null) return [];
            var isProfile = selectedProfile is not null;
            var profileInfobase = selectedProfile?["infobase"] as JsonObject;
            var infobase = profileInfobase ?? root["infobase"] as JsonObject;
            if (infobase is null) return [];
            string[] prefix = isProfile ? ["profiles", SelectedProfile, "infobase"] : ["infobase"];
            var names = new[] { ("user", "Пользователь 1С", "IB_USER"), ("password", "Пароль 1С", "IB_PASSWORD"),
                ("dbms.user", "Пользователь СУБД", "DB_USER"), ("dbms.password", "Пароль СУБД", "DB_PASSWORD"),
                ("cluster_auth.user", "Пользователь кластера", "CLUSTER_USER"), ("cluster_auth.password", "Пароль кластера", "CLUSTER_PASSWORD") };
            var result = new List<CredentialBinding>();
            foreach (var (path, purpose, suffix) in names)
            {
                var segments = path.Split('.');
                if (segments.Length > 1 && infobase[segments[0]] is not JsonObject) continue;
                JsonNode? value = infobase;
                foreach (var part in segments) value = value is JsonObject mapping ? mapping[part] : null;
                var text = value is JsonValue scalar && scalar.TryGetValue<string>(out var literal) ? literal : null;
                var match = text is null ? Match.Empty : Regex.Match(text, @"^\$\{([A-Za-z_][A-Za-z0-9_]*)\}$");
                JsonNode? baseValue = root["infobase"];
                foreach (var part in segments) baseValue = baseValue is JsonObject baseMapping ? baseMapping[part] : null;
                var sharedBaseReference = isProfile && match.Success && baseValue is JsonValue baseScalar && baseScalar.TryGetValue<string>(out var baseText) && baseText == text;
                var key = !isProfile ? "" : "P" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SelectedProfile)))[..8] + "_";
                result.Add(new(purpose, match.Success && !sharedBaseReference && !(isProfile && profileInfobase is null) ? match.Groups[1].Value : "V8CI_" + key + suffix, !string.IsNullOrEmpty(text) && !match.Success,
                    [.. prefix, .. segments], Documents.Get(Documents.ConfigurationPath).DraftHash, isProfile && profileInfobase is null));
            }
            return result;
        }
    }
    public void LinkCredential(CredentialBinding binding, string name)
    {
        if (!EnvDocument.ValidName(name)) throw new ArgumentException("Некорректное имя переменной.");
        var current = Credentials.SingleOrDefault(candidate => candidate.Keys.SequenceEqual(binding.Keys));
        if (Documents.Get(Documents.ConfigurationPath).DraftHash != binding.DraftHash || current is null)
            throw new InvalidOperationException("Настройки профиля изменились.");
        var form = new ConfigurationForm(Documents, Documents.ConfigurationPath, "orchestrator");
        if (current.Inherited)
        {
            var inherited = form.ReadValue(["infobase"]) as JsonObject ?? throw new InvalidOperationException("Общие настройки базы изменились.");
            form.SetValue(binding.Keys[..3], inherited);
        }
        form.SetValue(binding.Keys, JsonValue.Create("${" + name + "}"));
    }
    public IReadOnlyList<EnvironmentRow> Rows
    {
        get
        {
            var entries = Workspace.Current.Entries.ToDictionary(entry => entry.Name, StringComparer.OrdinalIgnoreCase);
            var credentials = Credentials;
            var root = Root();
            var selected = SelectedProfile.Length > 0 && root?["profiles"] is JsonObject profiles ? profiles[SelectedProfile] as JsonObject : null;
            var sonarToken = root?["sonar"] is JsonObject sonar ? sonar["token_env"]?.ToString() ?? "SONAR_TOKEN" : null;
            var effectiveExecutor = selected?["executor"] ?? root?["executor"];
            var executors = new[] { effectiveExecutor };
            var forwarded = executors.OfType<JsonObject>().SelectMany(executor => (executor["env"] as JsonArray)?.Select(value => value?.ToString() ?? "") ?? [])
                .Where(EnvDocument.ValidName);
            var names = entries.Keys.Concat(Workspace.DeclaredNames).Concat(forwarded).Concat(sonarToken is not null && EnvDocument.ValidName(sonarToken) ? new[] { sonarToken } : []).Concat(PreferredVariable is { } preferred ? new[] { preferred } : []).Concat((IncludeProjectBindings ? Documents.SourceDocuments : []).SelectMany(document =>
                Regex.Matches(document.Draft, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}").Select(match => match.Groups[1].Value)))
                .Concat(credentials.Where(credential => !credential.HasLiteral).Select(credential => credential.Variable)).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name == PreferredVariable ? -1 : name == "ONEC_HASP_SERVER" ? 0 : 1)
                .ThenBy(name => { var index = credentials.ToList().FindIndex(binding => binding.Variable.Equals(name, StringComparison.OrdinalIgnoreCase)); return index < 0 ? int.MaxValue : index; })
                .ThenBy(name => name, StringComparer.OrdinalIgnoreCase);
            return names.Where(name => !EnvironmentWorkspace.IsLegacyAllureLock(name)).Select(name => new EnvironmentRow(name, entries.GetValueOrDefault(name)?.Kind ?? EnvValueKind.Unset,
                name == sonarToken ? "Токен анализа SonarQube" : name == "ONEC_HASP_SERVER" ? "Сервер лицензирования 1С" : string.Join(", ", credentials.Where(credential => credential.Variable.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(credential => credential.Purpose)) is { Length: > 0 } purpose ? purpose : "Переменная окружения",
                entries.TryGetValue(name, out var entry) && entry.Kind != EnvValueKind.Unset && inherited.TryGetValue(name, out var inheritedValue) && Workspace.ReadValue(name) != inheritedValue)).ToArray();
        }
    }
    public void Set(string name, EnvValueKind kind, string? value)
    {
        Workspace.Set(name, kind, value);
        if (kind == EnvValueKind.Unset) return;
        // Filling a named credential is the explicit action that links an unset
        // YAML field. Existing literals remain unchanged until the Link action.
        foreach (var credential in Credentials.Where(binding => !binding.HasLiteral && binding.Variable.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
            LinkCredential(credential with { DraftHash = Documents.Get(Documents.ConfigurationPath).DraftHash }, name);
    }
    public string? ReadValue(string name) => Workspace.ReadValue(name);
}
