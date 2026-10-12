using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;

namespace V8Ci.Gui.Tests;

public sealed class FieldCoverageTests
{
    [Fact]
    public void SchemaAlternativesRetainBothScalarAndObjectEditors()
    {
        var exchange = FieldCatalog.All.Single(f => f.Document == "runner" && f.JsonPath == "infobase.standalone.exchange");
        Assert.Equal("Variant", exchange.Editor);
        Assert.Contains("Choice", exchange.ShapeEditors);
        Assert.Contains("Object", exchange.ShapeEditors);
        Assert.Contains("sftp", exchange.Options);
    }

    [Fact]
    public void EverySupportedFieldHasEditorAndValidation()
    {
        var expected = new HashSet<(string Document, string Path)>();
        foreach (var (document, file) in new[] { ("runner", "v8project.schema.json"), ("runner-local", "v8project.local.schema.json"),
                     ("vanessa", "vanessa.schema.json"), ("vanessa-runner", "vanessa-runner.behavior.schema.json") })
        {
            using var schema = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Schemas", file)));
            Visit(schema.RootElement, schema.RootElement, "", new HashSet<string>(), path => expected.Add((document, path)));
        }
        var rust = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Contracts", "orchestrator-model.rs"));
        var body = Regex.Match(rust, @"pub struct RawConfigV2 \{(?<body>.*?)^\}", RegexOptions.Singleline | RegexOptions.Multiline).Groups["body"].Value;
        Assert.NotEmpty(body);
        foreach (Match field in Regex.Matches(body, @"^\s*pub (?<name>\w+):", RegexOptions.Multiline))
            expected.Add(("orchestrator", field.Groups["name"].Value));
        ExtractRustFields(rust, "RawConfigV2", "", new HashSet<string>(), path => expected.Add(("orchestrator", path)));
        Assert.True(expected.Count > 100, "Contract extraction must include nested schema fields.");
        var actual = FieldCatalog.All.ToDictionary(f => (f.Document, f.JsonPath));
        var unmapped = expected.Where(field => !actual.ContainsKey(field)).ToArray();
        Assert.Empty(unmapped);
        foreach (var field in expected)
        {
            Assert.False(string.IsNullOrWhiteSpace(actual[field].Editor));
            Assert.False(string.IsNullOrWhiteSpace(actual[field].ValidationRule));
            Assert.False(string.IsNullOrWhiteSpace(actual[field].Section));
        }
    }

    private static void ExtractRustFields(string source, string type, string path, HashSet<string> stack, Action<string> found)
    {
        if (path.Length > 0) found(path);
        type = type.Trim();
        foreach (var wrapper in new[] { "Option", "Presence" })
            if (type.StartsWith(wrapper + "<", StringComparison.Ordinal))
            { ExtractRustFields(source, type[(wrapper.Length + 1)..^1], path, stack, found); return; }
        if (type.StartsWith("Vec<", StringComparison.Ordinal))
        { ExtractRustFields(source, type[4..^1], path + ".*", stack, found); return; }
        if (type.StartsWith("BTreeMap<", StringComparison.Ordinal))
        { ExtractRustFields(source, type[(type.IndexOf(',') + 1)..^1], path + ".*", stack, found); return; }
        if (stack.Contains(type)) return;
        var declaration = Regex.Match(source, @"pub (?:struct|enum) " + Regex.Escape(type) + @"\s*\{");
        if (!declaration.Success) return;
        var start = declaration.Index + declaration.Length;
        var end = start; var depth = 1;
        while (depth > 0 && end < source.Length)
        { if (source[end] == '{') depth++; else if (source[end] == '}') depth--; end++; }
        var body = source[start..(end - 1)];
        var next = new HashSet<string>(stack) { type };
        if (type is "RawExecutorConfig" or "RawInfobaseConfig") found(path + ".type");
        foreach (Match variant in Regex.Matches(body, @"^\s*\w+\((?<type>[^)]+)\),", RegexOptions.Multiline))
            ExtractRustFields(source, variant.Groups["type"].Value, path, next, found);
        foreach (Match field in Regex.Matches(body, @"^\s*(?:pub )?(?<name>\w+): (?<type>[^\r\n]+),\s*$", RegexOptions.Multiline))
            ExtractRustFields(source, field.Groups["type"].Value, path.Length == 0 ? field.Groups["name"].Value : path + "." + field.Groups["name"].Value, next, found);
    }

    private static void Visit(JsonElement node, JsonElement root, string path, HashSet<string> references, Action<string> found)
    {
        if (path.Length > 0) found(path);
        if (node.ValueKind != JsonValueKind.Object) return;
        if (node.TryGetProperty("$ref", out var reference))
        {
            var text = reference.GetString()!;
            Assert.StartsWith("#/", text);
            if (references.Contains(text)) return;
            var target = root;
            foreach (var segment in text[2..].Split('/')) target = target.GetProperty(segment.Replace("~1", "/").Replace("~0", "~"));
            Visit(target, root, path, new HashSet<string>(references) { text }, found);
        }
        if (node.TryGetProperty("properties", out var properties))
            foreach (var property in properties.EnumerateObject()) Visit(property.Value, root, path.Length == 0 ? property.Name : path + "." + property.Name, references, found);
        if (node.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object) Visit(items, root, path + ".*", references, found);
        if (node.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object) Visit(additional, root, path + ".*", references, found);
        foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
            if (node.TryGetProperty(keyword, out var alternatives)) foreach (var alternative in alternatives.EnumerateArray()) Visit(alternative, root, path, references, found);
    }
}
