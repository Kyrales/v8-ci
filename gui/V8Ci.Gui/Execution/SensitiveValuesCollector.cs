using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Execution;

internal static class SensitiveValuesCollector
{
    public static bool IsSecretVariable(DocumentSet documents, EnvironmentWorkspace workspace, string name)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Collect(documents, workspace, new Dictionary<string, string>(), names);
        return names.Contains(name);
    }
    public static bool ContainsSecret(DocumentSet documents, EnvironmentWorkspace workspace, string value)
    {
        if (value.Length == 0) return false;
        var environment = workspace.Current.Entries.ToDictionary(entry => entry.Name, entry => workspace.ReadValue(entry.Name) ?? "", StringComparer.OrdinalIgnoreCase);
        return Collect(documents, workspace, environment).SelectMany(secret => new[] { secret }.Concat(secret.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
            .Any(secret => secret.Length != 0 && value.Contains(secret, StringComparison.Ordinal));
    }
    public static IReadOnlyList<string> Collect(DocumentSet documents, EnvironmentWorkspace workspace, IReadOnlyDictionary<string, string> environment, ISet<string>? names = null)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? value) { if (!string.IsNullOrEmpty(value)) values.Add(value); }
        foreach (var entry in workspace.Current.Entries.Where(entry => entry.Kind == EnvValueKind.SecretReference && !entry.Name.Equals("CI_ENV_FILE", StringComparison.OrdinalIgnoreCase))) { names?.Add(entry.Name); Add(environment.GetValueOrDefault(entry.Name)); }
        foreach (var document in documents.SourceDocuments.Where(document => document.IsSyntaxValid && !document.IsReadOnly))
        {
            var format = documents.GetFormat(document); if (format is null) continue;
            var form = new ConfigurationForm(documents, document.Path, format);
            var root = form.ReadValue([]);
            foreach (var descriptor in form.Fields.Where(field => field.SecretReference)) Walk(root, [], descriptor.JsonPath.Split('.'));
        }
        return values.OrderByDescending(value => value.Length).ToArray();

        void Walk(JsonNode? node, string[] keys, string[] pattern)
        {
            if (keys.Length > pattern.Length) return;
            if (keys.Length != 0 && pattern[keys.Length - 1] != "*" && pattern[keys.Length - 1] != keys[^1]) return;
            if (keys.Length == pattern.Length && node is JsonValue scalar && scalar.TryGetValue<string>(out var value))
            {
                var refs = Regex.Matches(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant);
                if (refs.Count == 0) Add(value);
                else foreach (Match reference in refs) { var name = reference.Groups[1].Value; if (name.Equals("CI_ENV_FILE", StringComparison.OrdinalIgnoreCase)) continue; names?.Add(name); Add(environment.GetValueOrDefault(name)); }
            }
            else if (node is JsonObject obj) foreach (var pair in obj) Walk(pair.Value, [.. keys, pair.Key], pattern);
            else if (node is JsonArray array) for (var index = 0; index < array.Count; index++) Walk(array[index], [.. keys, index.ToString(System.Globalization.CultureInfo.InvariantCulture)], pattern);
        }
    }
}
