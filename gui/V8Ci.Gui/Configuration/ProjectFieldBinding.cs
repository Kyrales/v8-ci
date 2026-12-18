using System.Text.Json.Nodes;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Configuration;

public sealed record BoundField(string? Value, string? Variable, bool IsSecret, bool IsDefined);

public sealed class ProjectFieldBinding(DocumentSet documents, EnvironmentWorkspace environment)
{
    private readonly ConfigurationForm form = new(documents, documents.ConfigurationPath, "orchestrator");

    internal IEnumerable<string> ReferencedVariables =>
        System.Text.RegularExpressions.Regex.Matches(form.Document.Draft, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")
            .Select(match => match.Groups[1].Value);

    public IReadOnlyList<string> AvailableVariables => environment.Current.Entries.Select(entry => entry.Name)
        .Concat(environment.DeclaredNames).Concat(ReferencedVariables).Where(name => !EnvironmentWorkspace.IsLegacyAllureLock(name))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Where(variable => !IsSecretVariable(variable))
        .OrderBy(variable => variable, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    internal IEnumerable<string> VariablesFor(string key)
    {
        var standard = key switch
        {
            "server" => "Server1C",
            "user" => "ServerUser1C",
            "password" => "ServerPassword1C",
            "dbms.server" => "ServerPG",
            "dbms.user" => "ServerUserPG",
            "dbms.password" => "ServerPasswordPG",
            _ => null
        };
        var secret = FieldCatalog.IsSecret(key);
        var known = environment.Current.Entries.Select(entry => entry.Name)
            .Concat(environment.DeclaredNames).Concat(ReferencedVariables).Where(name => !EnvironmentWorkspace.IsLegacyAllureLock(name))
            .Where(name => IsSecretVariable(name) == secret).Order(StringComparer.OrdinalIgnoreCase);
        return (standard is not null && (secret || !IsSecretVariable(standard)) ? known.Prepend(standard) : known)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<string> AffectedProfiles(string variable)
    {
        if (form.ReadValue([]) is not JsonObject root) return [];
        var result = new List<string>();
        var profiles = root["profiles"] as JsonObject;
        if (Uses(root["infobase"], root["executor"])) result.Add("Проект без выбора профиля");
        foreach (var (name, value) in profiles ?? [])
        {
            var profile = value as JsonObject;
            if (Uses(profile?["infobase"] ?? root["infobase"], profile?["executor"] ?? root["executor"]))
                result.Add(name);
        }
        return result;

        bool Uses(JsonNode? infobase, JsonNode? executor) =>
            UsesReference(infobase, variable) || UsesReference(executor, variable) ||
            executor is JsonObject execution && execution["env"] is JsonArray forwarded &&
                forwarded.Any(value => value is JsonValue scalar && scalar.TryGetValue<string>(out var name) &&
                    variable.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool UsesReference(JsonNode? node, string variable) => node switch
    {
        JsonObject mapping => mapping.Any(pair => UsesReference(pair.Value, variable)),
        JsonArray array => array.Any(value => UsesReference(value, variable)),
        JsonValue scalar when scalar.TryGetValue<string>(out var text) =>
            text.Contains("${" + variable + "}", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    public BoundField Read(string profile, string key)
    {
        var path = KeyPath(key);
        var raw = ReadRaw(profile, path);
        var variable = Reference(raw);
        var secret = FieldCatalog.IsSecret(key) || variable is not null && IsSecretVariable(variable);
        if (variable is null)
            return new(secret ? null : raw, null, secret, !secret && raw is not null);
        var value = environment.ReadValue(variable) ?? Environment.GetEnvironmentVariable(variable);
        return new(value, variable, secret, value is not null);
    }

    public void Bind(string profile, string key, string? variable)
    {
        var current = Read(profile, key);
        if (variable is null)
        {
            if (current.IsSecret || !current.IsDefined)
                throw new InvalidOperationException("Сначала задайте доступное значение поля. Для секрета нужна переменная.");
            if (current.Variable is not null) Write(profile, KeyPath(key), current.Value!);
            return;
        }

        if (!EnvDocument.ValidName(variable))
            throw new ArgumentException("Некорректное имя переменной.", nameof(variable));
        if (!FieldCatalog.IsSecret(key) && IsSecretVariable(variable))
            throw new InvalidOperationException("Секретную переменную нельзя выбрать для открытого поля.");
        Write(profile, KeyPath(key), "${" + variable + "}");
    }

    public bool IsSecretVariable(string variable)
    {
        if (environment.Current.Entries.Any(entry => entry.Kind == EnvValueKind.SecretReference &&
                entry.Name.Equals(variable, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (form.ReadValue([]) is not JsonObject root)
            return false;
        if (root["sonar"] is JsonObject sonar &&
            variable.Equals(sonar["token_env"]?.ToString() ?? "SONAR_TOKEN", StringComparison.OrdinalIgnoreCase))
            return true;
        return HasSecretReference(root, variable);
    }

    private static bool HasSecretReference(JsonNode? node, string variable, bool secret = false)
    {
        if (node is JsonObject mapping)
            return mapping.Any(pair => IsNamedCollection(pair)
                ? ((JsonObject)pair.Value!).Any(entry => HasSecretReference(entry.Value, variable, secret))
                : HasSecretReference(pair.Value, variable, secret || IsSecretProperty(pair.Key)));
        if (node is JsonArray array)
            return array.Any(value => HasSecretReference(value, variable, secret));
        return secret && node is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
            variable.Equals(Reference(text), StringComparison.OrdinalIgnoreCase);
    }

    public void Edit(string profile, string key, string value)
    {
        var current = Read(profile, key);
        var variable = current.Variable;
        if (variable is null && current.IsSecret)
        {
            var yaml = form.Document.Draft;
            do
            {
                variable = "V8CI_" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
            } while (yaml.Contains(variable, StringComparison.OrdinalIgnoreCase)
                || environment.ReadValue(variable) is not null
                || Environment.GetEnvironmentVariable(variable) is not null);
            Bind(profile, key, variable);
        }
        if (variable is not null)
        {
            environment.TrackAffectedProfiles(variable, AffectedProfiles(variable));
            environment.Set(variable,
                value.Length == 0 ? EnvValueKind.Empty
                    : current.IsSecret ? EnvValueKind.SecretReference
                    : EnvValueKind.Value,
                value);
            return;
        }
        Write(profile, KeyPath(key), value);
    }

    private static string[] KeyPath(string key)
    {
        var path = key.Split('.');
        return path[0] == "infobase" ? path : ["infobase", .. path];
    }

    private string? ReadRaw(string profile, string[] path)
    {
        var keys = profile.Length > 0 && form.ReadValue(["profiles", profile, path[0]]) is JsonObject
            ? new[] { "profiles", profile }.Concat(path).ToArray()
            : path;
        return form.ReadValue(keys) is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private void Write(string profile, string[] path, string value)
    {
        if (profile.Length == 0)
        {
            if (path[0] == "infobase" && form.ReadValue(["infobase"]) is null)
                form.SetValue(["infobase"], new JsonObject { ["type"] = "file" });
            form.SetValue(path, JsonValue.Create(value));
            return;
        }

        var profilePath = new[] { "profiles", profile, path[0] };
        if (form.ReadValue(profilePath) is null && form.ReadValue([path[0]]) is JsonObject inherited)
        {
            var parent = inherited;
            foreach (var segment in path.Skip(1).SkipLast(1))
            {
                if (parent[segment] is not JsonObject child)
                    parent[segment] = child = new JsonObject();
                parent = child;
            }
            parent[path[^1]] = JsonValue.Create(value);
            if (ContainsLiteralSecret(inherited))
                throw new InvalidOperationException("Сначала замените открытый секрет в общих настройках ссылкой на переменную.");
            form.SetValue(profilePath, inherited);
            return;
        }
        form.SetValue([.. profilePath, ..path.Skip(1)], JsonValue.Create(value));
    }

    internal static bool ContainsLiteralSecret(JsonNode? node, bool secret = false)
    {
        if (node is JsonObject mapping)
            return mapping.Any(pair => IsNamedCollection(pair)
                ? ((JsonObject)pair.Value!).Any(entry => ContainsLiteralSecret(entry.Value, secret))
                : ContainsLiteralSecret(pair.Value, secret || IsSecretProperty(pair.Key)));
        if (node is JsonArray array)
            return array.Any(value => ContainsLiteralSecret(value, secret));
        return secret && node is JsonValue scalar &&
            (!scalar.TryGetValue<string>(out var text) || text.Length > 0 && Reference(text) is null);
    }

    private static bool IsSecretProperty(string name) => name is "password" or "token" or "registry_token";

    private static bool IsNamedCollection(KeyValuePair<string, JsonNode?> pair) =>
        pair.Key is "profiles" or "pipelines" && pair.Value is JsonObject;

    internal static string? Reference(string? value)
    {
        if (value is not { Length: > 3 } || !value.StartsWith("${", StringComparison.Ordinal) || value[^1] != '}')
            return null;
        var name = value[2..^1];
        return EnvDocument.ValidName(name) ? name : null;
    }
}
