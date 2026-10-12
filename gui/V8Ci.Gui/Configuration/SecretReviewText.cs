using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.RepresentationModel;

namespace V8Ci.Gui.Configuration;

internal static class SecretReviewText
{
    public static string Mask(string text, bool json)
    {
        try
        {
            if (json)
            {
                var root = JsonNode.Parse(text);
                MaskJson(root, false, 0);
                return root?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? text;
            }
            var stream = new YamlStream(); stream.Load(new System.IO.StringReader(text));
            var spans = new HashSet<(int Start, int End)>();
            var ancestors = new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);
            foreach (var document in stream.Documents) Walk(document.RootNode, false, 0);
            foreach (var (start, end) in spans.OrderByDescending(span => span.Start))
                text = text[..start] + "\"••••\"" + text[end..];
            return text;

            void Walk(YamlNode node, bool secret, int depth)
            {
                if (depth > 64 || !ancestors.Add(node)) throw new InvalidOperationException();
                try
                {
                    if (node is YamlScalarNode scalar && secret && !IsReference(scalar.Value)) spans.Add((checked((int)scalar.Start.Index), checked((int)scalar.End.Index)));
                    else if (node is YamlMappingNode mapping)
                        foreach (var pair in mapping.Children) Walk(pair.Value, secret || pair.Key is YamlScalarNode key && FieldCatalog.IsSecret(key.Value ?? ""), depth + 1);
                    else if (node is YamlSequenceNode sequence)
                        foreach (var child in sequence.Children) Walk(child, secret, depth + 1);
                }
                finally { ancestors.Remove(node); }
            }
        }
        catch (Exception error) when (error is JsonException or YamlDotNet.Core.YamlException or ArgumentException or InvalidOperationException)
        { return "Исходный текст скрыт: структура не позволяет безопасно показать значения."; }
    }
    private static bool IsReference(string? value) => value is not null && System.Text.RegularExpressions.Regex.IsMatch(value, @"^\$\{[A-Za-z_][A-Za-z0-9_]*\}$");
    private static void MaskJson(JsonNode? node, bool secret, int depth)
    {
        if (depth > 64) throw new InvalidOperationException();
        if (node is JsonObject mapping)
            foreach (var key in mapping.Select(pair => pair.Key).ToArray())
            {
                var child = mapping[key]; var sensitive = secret || FieldCatalog.IsSecret(key);
                if (sensitive && child is JsonValue scalar && !(scalar.TryGetValue<string>(out var value) && IsReference(value))) mapping[key] = "••••";
                else MaskJson(child, sensitive, depth + 1);
            }
        else if (node is JsonArray array)
            for (var i = 0; i < array.Count; i++)
                if (secret && array[i] is JsonValue scalar && !(scalar.TryGetValue<string>(out var value) && IsReference(value))) array[i] = "••••";
                else MaskJson(array[i], secret, depth + 1);
    }
}
