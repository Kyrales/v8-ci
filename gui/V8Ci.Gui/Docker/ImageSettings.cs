using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;

namespace V8Ci.Gui.Docker;

public sealed class ImageSettings
{
    private readonly DocumentSet documents;
    public ConfigurationDocument Document { get; }
    private ImageSettings(DocumentSet documents, ConfigurationDocument document) { this.documents = documents; Document = document; }
    public static async Task<ImageSettings> LoadAsync(DocumentSet documents, CancellationToken ct)
    {
        var file = await documents.AddDocumentAsync(Path.Combine(documents.Project.RepositoryPath, ".v8-ci", "gui", "docker.json"), DocumentRole.DockerPreferences, ct);
        if (file.Role != DocumentRole.DockerPreferences) throw new IOException("Файл настроек Docker занят другим документом.");
        return new(documents, file);
    }
    public string Context => Text("dockerContext") ?? "";
    public string Reference => Text("imageReference") ?? "";
    public string Variable => Text("envVariable") ?? "CI_IMAGE";
    public string? Profile => Text("profile");
    public bool ApplyAfterPull => Read()["applyAfterPull"]?.GetValue<bool>() ?? false;
    private string? Text(string key) => Read()[key]?.GetValue<string>();
    internal JsonObject Read()
    {
        if (Document.Draft.Length == 0) return new() { ["version"] = 1 };
        if (!Document.IsSyntaxValid || JsonNode.Parse(Document.Draft) is not JsonObject value || value["version"]?.GetValue<int>() != 1)
            throw new IOException("Неподдерживаемый формат настроек Docker.");
        return value;
    }
    public void Set(string key, string? value) => SetValue(key, value is null ? null : JsonValue.Create(value));
    public void Set(string key, bool value) => SetValue(key, JsonValue.Create(value));
    internal void SetContextInputs(IEnumerable<JsonObject> inputs) => SetValue("contextInputs", new JsonArray(inputs.Select(node => (JsonNode?)node.DeepClone()).ToArray()));
    internal void SetScriptArguments(IEnumerable<string> arguments)=>SetValue("script.arguments",new JsonArray(arguments.Select(value=>(JsonNode?)JsonValue.Create(value)).ToArray()));
    private void SetValue(string key, JsonNode? value)
    {
        if (key is not ("dockerContext" or "imageReference" or "envVariable" or "profile" or "applyAfterPull" or "mode" or "buildMethod" or "contextInputs" or "dockerignorePath" or "registry" or "repository" or "tag" or "baseImage" or "onecVersion" or "edtVersion" or "runnerVersion" or "seed" or "noCache" or "pullBase" or "applyAfterBuild" or "dockerfilePath" or "contextPath" or "buildEnvPath" or "packages") && !key.StartsWith("distributions.", StringComparison.Ordinal) && !key.StartsWith("script.",StringComparison.Ordinal)) throw new ArgumentException("Неизвестное поле Docker.");
        var root = Read();
        var keys = key.Split('.');
        JsonNode? current = root;
        foreach (var part in keys) current = current?[part];
        if (JsonNode.DeepEquals(current, value)) return;
        if (Document.Draft.Length == 0)
        {
            var target = root;
            foreach (var part in keys[..^1]) { target[part] ??= new JsonObject(); target = target[part] as JsonObject ?? throw new IOException("Исправьте настройки Docker."); }
            target[keys[^1]] = value;
            documents.SetDraft(Document.Path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        else documents.SetJsonValue(Document.Path, keys, value);
    }
}
