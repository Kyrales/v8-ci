using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Execution;

internal static class SensitiveValuesCollector
{
    public static IReadOnlyList<string> Collect(DocumentSet documents, EnvironmentWorkspace workspace, IReadOnlyDictionary<string, string> environment)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? value) { if (!string.IsNullOrEmpty(value)) values.Add(value); }
        foreach (var entry in workspace.Current.Entries.Where(entry => entry.Kind == EnvValueKind.SecretReference)) Add(environment.GetValueOrDefault(entry.Name));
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
                else foreach (Match reference in refs) Add(environment.GetValueOrDefault(reference.Groups[1].Value));
            }
            else if (node is JsonObject obj) foreach (var pair in obj) Walk(pair.Value, [.. keys, pair.Key], pattern);
            else if (node is JsonArray array) for (var index = 0; index < array.Count; index++) Walk(array[index], [.. keys, index.ToString(System.Globalization.CultureInfo.InvariantCulture)], pattern);
        }
    }
}
