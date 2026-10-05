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
    private JsonObject Read()
    {
        if (Document.Draft.Length == 0) return new() { ["version"] = 1 };
        if (!Document.IsSyntaxValid || JsonNode.Parse(Document.Draft) is not JsonObject value || value["version"]?.GetValue<int>() != 1)
            throw new IOException("Неподдерживаемый формат настроек Docker.");
        return value;
    }
    public void Set(string key, string? value) => SetValue(key, value is null ? null : JsonValue.Create(value));
    public void Set(string key, bool value) => SetValue(key, JsonValue.Create(value));
    private void SetValue(string key, JsonNode? value)
    {
        if (key is not ("dockerContext" or "imageReference" or "envVariable" or "profile" or "applyAfterPull")) throw new ArgumentException("Неизвестное поле Docker.");
        var root = Read();
        if (JsonNode.DeepEquals(root[key], value)) return;
        if (Document.Draft.Length == 0) { root[key] = value; documents.SetDraft(Document.Path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); }
        else documents.SetJsonValue(Document.Path, [key], value);
    }
}
