using System.Globalization;
using System.Text.Json;

namespace V8Ci.Gui.ProjectFiles;

internal sealed record ProjectImageBinding(string Reference, string Id, bool Working, bool Confirmed = true);

internal static class ProjectFilesImages
{
    internal const string MetadataFormat = """{"Id":{{json .Id}},"Size":{{json .Size}},"Created":{{json .Created}},"Metadata":{{json .Metadata}},"RepoTags":{{json .RepoTags}},"RepoDigests":{{json .RepoDigests}},"Config":{"Labels":{"v8-ci.project":{{if .Config}}{{json (index .Config.Labels "v8-ci.project")}}{{else}}null{{end}}}}}""";
    internal static IReadOnlyList<ProjectFileNode> Read(string json, string current,
        IReadOnlyDictionary<string, IReadOnlyList<ProjectImageBinding>> bindings,
        IReadOnlyDictionary<string, string> labels, IReadOnlyList<string> sharedIds)
    {
        using var document = JsonDocument.Parse(json);
        var result = new List<ProjectFileNode>();
        foreach (var image in document.RootElement.EnumerateArray())
        {
            try
            {
                var id = image.GetProperty("Id").GetString();
                if (string.IsNullOrWhiteSpace(id)) continue;
                var digests = Strings(image, "RepoDigests");
                var owners = bindings.Where(pair => pair.Value.Any(binding => binding.Confirmed && (binding.Id == id || digests.Contains(binding.Id))))
                    .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
                if (image.TryGetProperty("Config", out var config) && config.ValueKind == JsonValueKind.Object && config.TryGetProperty("Labels", out var metadata)
                    && metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("v8-ci.project", out var label)
                    && label.GetString() is { } value && labels.TryGetValue(value, out var owner)) owners.Add(owner);
                var shared = sharedIds.Contains(id);
                if (!shared && owners.Count != 1) continue;
                var project = shared ? null : owners.Single();
                var created = Date(image, "Created");
                var tagged = image.TryGetProperty("Metadata", out var tagging) && tagging.ValueKind == JsonValueKind.Object ? Date(tagging, "LastTagTime") : null;
                var tags = Strings(image, "RepoTags");
                var references = tags.Length > 0 ? tags : digests.Length > 0 ? digests : [id];
                foreach (var reference in references)
                {
                    var working = project == current && bindings.TryGetValue(current, out var projectBindings)
                        && projectBindings.Any(binding => binding.Working && (binding.Id == id || binding.Id.Length == 0) && binding.Reference == reference);
                    result.Add(new(reference, reference, ProjectFileKind.Image)
                    {
                        Owner = project, IsWorkingImage = working, IsUntaggedImage = tags.Length == 0,
                        Description = working ? "Рабочий CI-образ проекта" : shared ? "Общий образ v8-ci" : "CI-образ проекта",
                        Bytes = image.TryGetProperty("Size", out var size) && size.TryGetInt64(out var bytes) && bytes >= 0 ? bytes : null,
                        Modified = tagged ?? created, DateSource = tagged.HasValue ? "Последнее изменение тегов образа" : "Дата создания образа",
                        Measurement = ProjectFileMeasurement.Complete
                    });
                }
            }
            catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or FormatException)
            {
                // A malformed inspect row must not hide valid rows returned by the same Engine.
            }
        }
        return result;
    }

    private static string[] Strings(JsonElement element, string property) =>
        element.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).Where(value => value.Length > 0 && value != "<none>:<none>").ToArray() : [];

    private static DateTimeOffset? Date(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
        && parsed > DateTimeOffset.MinValue ? parsed : null;
}
