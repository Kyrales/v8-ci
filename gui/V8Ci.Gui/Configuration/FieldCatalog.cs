using System.Reflection;
using System.Text.Json;

namespace V8Ci.Gui.Configuration;

public sealed record FieldDescriptor(string Document, string JsonPath, string Section, string Editor,
    string ValidationRule, bool SecretReference)
{
    public IReadOnlyList<string> Options { get; init; } = [];
    public IReadOnlyList<string> ShapeEditors { get; init; } = [];
    public string PathBase { get; init; } = "document";
    public string? Tooltip { get; init; }
    public bool CanAddFields { get; init; }
    public bool AllowsNull { get; init; }
}

public static class FieldCatalog
{
    private static readonly HashSet<(string Document, string Path)> openObjects = [];
    public static IReadOnlyList<FieldDescriptor> All { get; } = Create();
    public static bool AllowsAdditionalRootFields(string document) => openObjects.Contains((document, ""));

    private static IReadOnlyList<FieldDescriptor> Create()
    {
        var fields = new Dictionary<(string, string), FieldDescriptor>();
        foreach (var (document, file) in new[] { ("runner", "v8project.schema.json"), ("runner-local", "v8project.local.schema.json"),
                     ("vanessa", "vanessa.schema.json"), ("vanessa-runner", "vanessa-runner.behavior.schema.json") })
        {
            using var stream = typeof(FieldCatalog).Assembly.GetManifestResourceStream("V8Ci.Gui.Assets.Schemas." + file)
                ?? throw new InvalidOperationException("Отсутствует закреплённая схема: " + file);
            using var schema = JsonDocument.Parse(stream);
            ReadSchema(document, "", schema.RootElement, schema.RootElement, [], fields);
        }
        foreach (var field in OrchestratorFields.Create()) fields.Add((field.Document, field.JsonPath), field);
        return Array.AsReadOnly(fields.Values.Select(field => field.Document is "runner" or "runner-local" && field.JsonPath == "tools.client_mcp.extension" ? field with { Editor = "Extension" } : IsRunnerPath(field) ? field with { Editor = "Path",
                Tooltip = field.JsonPath == "tests.va.params_path" ? "Шаблон параметров Vanessa Automation (JSON). Путь относительно файла runner." : field.Tooltip } : field)
            .OrderBy(f => f.Document).ThenBy(f => f.JsonPath, StringComparer.Ordinal).ToArray());
    }

    private static bool IsRunnerPath(FieldDescriptor field) => field.Document is "runner" or "runner-local" && field.JsonPath is
        "workPath" or "source-set.*.path" or "tools.edt_cli.path" or "tools.platform.path" or "tools.va.epf_path" or
        "tools.client_mcp.extension.source.path" or "tools.client_mcp.extension.artifact.path" or "tools.designer_agent.host-key" or
        "tests.va.params_path" or "tests.va.profiles.*.feature_path" or "tests.va.profiles.*.features_to_run.*" or
        "infobase.web.conf" or "infobase.web.dir" or "infobases.*.web.conf" or "infobases.*.web.dir";

    private static void ReadSchema(string document, string path, JsonElement node, JsonElement root,
        HashSet<string> references, Dictionary<(string, string), FieldDescriptor> fields)
    {
        if (node.ValueKind != JsonValueKind.Object) return;
        if (node.TryGetProperty("additionalProperties", out var open) && open.ValueKind == JsonValueKind.True)
            openObjects.Add((document, path));
        if (node.TryGetProperty("$ref", out var reference))
        {
            var key = reference.GetString()!;
            if (!references.Contains(key))
            {
                if (!key.StartsWith("#/", StringComparison.Ordinal)) throw new InvalidOperationException("Внешняя ссылка схемы не закреплена.");
                var target = root;
                foreach (var part in key[2..].Split('/')) target = target.GetProperty(part.Replace("~1", "/").Replace("~0", "~"));
                ReadSchema(document, path, target, root, new(references) { key }, fields);
            }
        }
        if (path.Length > 0 && !node.TryGetProperty("$ref", out _))
        {
            var types = node.TryGetProperty("type", out var type)
                ? type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(t => t.GetString()!).ToArray() : [type.GetString()!]
                : Array.Empty<string>();
            var options = node.TryGetProperty("enum", out var choices) ? choices.EnumerateArray().Select(c => c.ToString()).ToArray() : [];
            var editor = options.Length > 0 ? "Choice" : types.Contains("array") ? "Collection" :
                types.Contains("object") ? node.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object ? "NamedCollection" : "Object" :
                types.Contains("boolean") ? "Boolean" : types.Any(t => t is "integer" or "number") ? "Number" : "Text";
            var shapes = types.Where(t => t != "null").Select(t => t switch
            {
                "string" => options.Length > 0 ? "Choice" : "Text",
                "array" => "Collection", "object" => editor is "NamedCollection" ? editor : "Object",
                "boolean" => "Boolean", "integer" or "number" => "Number", _ => "Text"
            }).Distinct().ToArray();
            if (!fields.ContainsKey((document, path)) || types.Any(t => t != "null") || options.Length > 0)
            {
                fields.TryGetValue((document, path), out var previous);
                var mergedOptions = (previous?.Options ?? []).Concat(options).Distinct(StringComparer.Ordinal).ToArray();
                var mergedShapes = (previous?.ShapeEditors ?? []).Concat(shapes).Select(shape => mergedOptions.Length > 0 && shape == "Text" ? "Choice" : shape).Distinct().ToArray();
                fields[(document, path)] = new(document, path, Section(document, path), editor, "schema:" + document + ":" + path,
                    IsSecret(path)) { Editor = mergedShapes.Length > 1 ? "Variant" : mergedShapes.FirstOrDefault() ?? editor,
                        ShapeEditors = Array.AsReadOnly(mergedShapes), Options = Array.AsReadOnly(mergedOptions),
                        CanAddFields = openObjects.Contains((document, path)) || previous?.CanAddFields == true,
                        Tooltip = node.TryGetProperty("description", out var description) ? description.GetString() : previous?.Tooltip };
            }
        }
        if (node.TryGetProperty("properties", out var properties))
            foreach (var property in properties.EnumerateObject()) ReadSchema(document, path.Length == 0 ? property.Name : path + "." + property.Name, property.Value, root, references, fields);
        if (node.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object) ReadSchema(document, path + ".*", items, root, references, fields);
        if (node.TryGetProperty("additionalProperties", out var mapped) && mapped.ValueKind == JsonValueKind.Object) ReadSchema(document, path + ".*", mapped, root, references, fields);
        foreach (var keyword in new[] { "oneOf", "anyOf", "allOf" })
            if (node.TryGetProperty(keyword, out var alternatives)) foreach (var alternative in alternatives.EnumerateArray()) ReadSchema(document, path, alternative, root, references, fields);
    }

    internal static bool IsSecret(string path) => path.Split('.').Last() != "token_env" && path.Split('.').Any(p => p.Contains("password", StringComparison.OrdinalIgnoreCase) ||
        p.Contains("token", StringComparison.OrdinalIgnoreCase) || p.Contains("Пароль", StringComparison.OrdinalIgnoreCase));
    internal static string Section(string document, string path) => document.StartsWith("vanessa", StringComparison.Ordinal) || path.StartsWith("tests", StringComparison.Ordinal) ? "Тесты" :
        path.StartsWith("infobase", StringComparison.Ordinal) ? "Базы и профили" : "Проект";
}
