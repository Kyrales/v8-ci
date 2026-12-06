using System.IO;
using System.Text.Json.Nodes;

namespace V8Ci.Gui.Configuration;

public sealed record RunnerSourceRequirements(string Format, string ConfigurationPath, bool RequiresEdt)
{
    public static RunnerSourceRequirements Read(DocumentSet documents)
    {
        var reference = documents.ReadYamlScalar(documents.ConfigurationPath, ["project"]) ?? "v8project.yaml";
        if (reference.Contains("${", StringComparison.Ordinal))
            throw new InvalidOperationException("Путь проекта runner содержит неразрешённую переменную.");
        var primary = Path.GetFullPath(reference, documents.ConfigurationRoot);
        JsonObject ReadLayer(ConfigurationDocument document)
        {
            if (!document.IsSyntaxValid || document.YamlRoot is null || FieldValidation.ToJson(document.YamlRoot) is not JsonObject layer)
                throw new InvalidOperationException("Проверьте файл настроек runner: " + document.Path);
            return layer;
        }
        var effective = ReadLayer(documents.Get(primary));
        var localPath = Path.Combine(Path.GetDirectoryName(primary)!, "v8project.local.yaml");
        if (documents.Documents.FirstOrDefault(document => document.Path.Equals(localPath, StringComparison.OrdinalIgnoreCase)) is { } local)
            Merge(effective, ReadLayer(local));

        var format = effective.ContainsKey("format") ? SourceFormat(effective["format"]) : "DESIGNER";
        var configurations = (effective["source-set"] as JsonArray)?.OfType<JsonObject>()
            .Where(source => source["type"]?.GetValue<string>() == "CONFIGURATION").ToArray() ?? [];
        if (configurations.Length != 1)
            throw new InvalidOperationException("Для сборки требуется ровно один источник CONFIGURATION в source-set.");
        var path = configurations[0]["path"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(path) || path.Contains("${", StringComparison.Ordinal))
            throw new InvalidOperationException("Укажите путь исходников CONFIGURATION без неразрешённых переменных.");
        return new(format, Path.GetFullPath(path, Path.GetDirectoryName(primary)!), NeedsEdt(effective));
    }

    internal static bool NeedsEdt(JsonObject config)
    {
        var format = config.ContainsKey("format") ? SourceFormat(config["format"]) : "DESIGNER";
        var requiresEdt = format == "EDT";
        var extension = config["tools"]?["client_mcp"]?["extension"];
        if (extension?["source"] is { } source)
        {
            if (extension["artifact"] is not null)
                throw new InvalidOperationException("Для расширения инструмента выберите source либо artifact.");
            var toolFormat = source.AsObject().ContainsKey("format") && source["format"] is not null
                ? SourceFormat(source["format"]) : format;
            requiresEdt |= toolFormat == "EDT";
        }
        return requiresEdt;
    }

    private static string SourceFormat(JsonNode? value) => value?.GetValue<string>() switch
    {
        "DESIGNER" => "DESIGNER",
        "EDT" => "EDT",
        _ => throw new InvalidOperationException("Формат исходников runner должен быть DESIGNER или EDT.")
    };

    private static void Merge(JsonObject target, JsonObject overlay)
    {
        foreach (var (key, value) in overlay)
            if (target[key] is JsonObject existing && value is JsonObject mapping) Merge(existing, mapping);
            else target[key] = value?.DeepClone();
    }
}
