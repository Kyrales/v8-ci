using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.RepresentationModel;

namespace V8Ci.Gui.Configuration;

public sealed class ConfigurationForm(DocumentSet documents, string documentPath, string format)
{
    public ConfigurationDocument Document => documents.Get(documentPath);
    internal DocumentSet Documents => documents;
    public string Format { get; } = format;
    public IReadOnlyList<FieldDescriptor> Fields => FieldCatalog.All.Where(f => f.Document == Format).ToArray();

    private JsonNode Root()
    {
        if (!Document.IsSyntaxValid || Document.IsReadOnly) throw new InvalidOperationException("Исходный текст недоступен для редактирования формой.");
        return Path.GetExtension(documentPath).Equals(".json", StringComparison.OrdinalIgnoreCase)
            ? JsonNode.Parse(Document.Draft) ?? new JsonObject() : FieldValidation.ToJson(Document.YamlRoot) ?? new JsonObject();
    }

    public JsonNode? ReadValue(IReadOnlyList<string> keys) => Locate(Root(), keys)?.DeepClone();
    public FieldDescriptor? Descriptor(IReadOnlyList<string> keys) => Fields.FirstOrDefault(f =>
    {
        var parts = f.JsonPath.Split('.');
        return parts.Length == keys.Count && parts.Select((part, index) => part == "*" || part == keys[index]).All(match => match);
    });

    public void SetValue(IReadOnlyList<string> keys, JsonNode? value)
    {
        if (keys.Count == 0) throw new ArgumentException("Не указан путь поля.");
        var root = Root();
        if (Format == "orchestrator" && keys.Count == 4 && keys[0] == "pipelines" &&
            Locate(root, keys.Take(3).ToArray()) is JsonValue step &&
            step.TryGetValue<string>(out var stepKind) && PipelineEditor.BuiltInSteps.Contains(stepKind))
        {
            Write(keys.Take(3).ToArray(), new JsonObject { ["step"] = stepKind, [keys[^1]] = value?.DeepClone() });
            return;
        }
        if (Format == "orchestrator" && keys.Count >= 2 && keys[^1] == "type" &&
            value is JsonValue discriminator && discriminator.TryGetValue<string>(out var kind) &&
            Locate(root, keys.Take(keys.Count - 1).ToArray()) is JsonObject configuration && configuration["type"]?.ToString() != kind)
        {
            var incompatible = keys[^2] switch
            {
                "executor" when kind == "local" => new[] { "image", "extra_hosts", "mounts" },
                "infobase" when kind == "file" => new[] { "server", "cluster_host", "ras_port", "dbms", "cluster_auth", "databases", "locks" },
                _ => Array.Empty<string>()
            };
            if (incompatible.Any(configuration.ContainsKey))
            {
                foreach (var key in incompatible) configuration.Remove(key);
                configuration["type"] = value.DeepClone();
                Write(keys.Take(keys.Count - 1).ToArray(), configuration);
                Document.ProposeRewrite(Document.Draft);
                return;
            }
        }
        if (Locate(root, keys) is not null) { Write(keys, value); return; }
        var parentKeys = keys.Take(keys.Count - 1).ToArray();
        var parent = Locate(root, parentKeys);
        if (parent is JsonObject mapping) mapping[keys[^1]] = value?.DeepClone();
        else if (parent is JsonArray array && int.TryParse(keys[^1], out var index) && index >= 0 && index < array.Count) array[index] = value?.DeepClone();
        else if (parent is null) { Write(keys, value); return; }
        else throw new InvalidOperationException("Родительское поле не является коллекцией.");
        if (parentKeys.Length == 0) Write(keys, value);
        else Write(parentKeys, parent);
    }

    public void Append(IReadOnlyList<string> keys, JsonNode? value)
    {
        var array = ReadValue(keys) as JsonArray ?? throw new InvalidOperationException("Поле не является списком.");
        array.Add(value?.DeepClone()); Write(keys, array);
    }

    public void AddNamed(IReadOnlyList<string> keys, string name, JsonNode? value)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("Укажите имя записи.");
        var mapping = ReadValue(keys) as JsonObject ?? throw new InvalidOperationException("Поле не является именованной коллекцией.");
        if (mapping.ContainsKey(name)) throw new InvalidOperationException("Запись с таким именем уже есть.");
        if (keys.Count == 0) { SetValue([name], value); return; }
        mapping.Add(name, value?.DeepClone()); Write(keys, mapping);
    }

    public void Remove(IReadOnlyList<string> keys)
    {
        if (keys.Count == 0) throw new ArgumentException("Не указан путь поля.");
        var parentKeys = keys.Take(keys.Count - 1).ToArray();
        var root = Root(); var parent = Locate(root, parentKeys);
        if (parent is JsonArray array) array.RemoveAt(int.Parse(keys[^1], CultureInfo.InvariantCulture));
        else if (parent is JsonObject mapping) mapping.Remove(keys[^1]);
        else throw new InvalidOperationException("Родительское поле не является коллекцией.");
        if (parentKeys.Length == 0)
            documents.ProposeRewrite(documentPath, root.ToJsonString(V8Ci.Gui.Storage.SettingsJson.Options));
        else Write(parentKeys, parent);
    }

    public void Move(IReadOnlyList<string> keys, int from, int to)
    {
        var array = ReadValue(keys) as JsonArray ?? throw new InvalidOperationException("Поле не является списком.");
        if (from < 0 || to < 0 || from >= array.Count || to >= array.Count) throw new ArgumentOutOfRangeException(nameof(from));
        var value = array[from]?.DeepClone(); array.RemoveAt(from); array.Insert(to, value); Write(keys, array);
    }

    private void Write(IReadOnlyList<string> keys, JsonNode? value)
    {
        if (Path.GetExtension(documentPath).Equals(".json", StringComparison.OrdinalIgnoreCase)) documents.SetJsonValue(documentPath, keys, value);
        else documents.SetYamlValue(documentPath, keys, value);
    }

    private static JsonNode? Locate(JsonNode? node, IReadOnlyList<string> keys)
    {
        foreach (var key in keys)
        {
            if (node is JsonObject mapping) node = mapping[key];
            else if (node is JsonArray array && int.TryParse(key, out var index) && index >= 0 && index < array.Count) node = array[index];
            else return null;
        }
        return node;
    }
}
