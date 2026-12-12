using System.Globalization;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.ProjectFiles;

internal sealed record ProjectImageBinding(string Reference, string Id, bool Working, bool Confirmed = true);

internal static class ProjectFilesImages
{
    internal const string MetadataFormat = """{"Id":{{json .Id}},"Size":{{json .Size}},"Created":{{json .Created}},"Metadata":{{json .Metadata}},"RepoTags":{{json .RepoTags}},"RepoDigests":{{json .RepoDigests}},"Config":{"Labels":{"v8-ci.project":{{if .Config}}{{json (index .Config.Labels "v8-ci.project")}}{{else}}null{{end}}}}}""";
    internal static IReadOnlyList<ProjectFileNode> Read(string json, string current,
        IReadOnlyDictionary<string, IReadOnlyList<ProjectImageBinding>> bindings,
        IReadOnlyDictionary<string, string> labels, IReadOnlyList<string> sharedIds,
        IReadOnlyDictionary<string, string>? projectNames = null, IReadOnlyDictionary<string, long?>? listedSizes = null)
    {
        using var document = JsonDocument.Parse(json);
        var result = new List<ProjectFileNode>();
        var taggedIds = document.RootElement.EnumerateArray().Where(image => image.ValueKind == JsonValueKind.Object
                && image.TryGetProperty("Id", out var identity) && identity.ValueKind == JsonValueKind.String
                && Strings(image,"RepoTags").Any(tag => !tag.Contains('@')))
            .Select(image => image.GetProperty("Id").GetString()).ToHashSet(StringComparer.Ordinal);
        foreach (var image in document.RootElement.EnumerateArray())
        {
            try
            {
                var id = image.GetProperty("Id").GetString();
                if (string.IsNullOrWhiteSpace(id)) continue;
                var digests = Strings(image, "RepoDigests");
                var tags = Strings(image, "RepoTags").Distinct(StringComparer.Ordinal).ToArray();
                var owners = bindings.Where(pair => pair.Value.Any(binding => binding.Confirmed && (binding.Id == id || digests.Contains(binding.Id))))
                    .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
                string? projectLabel = null;
                if (image.TryGetProperty("Config", out var config) && config.ValueKind == JsonValueKind.Object && config.TryGetProperty("Labels", out var metadata)
                    && metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("v8-ci.project", out var label)
                    && label.GetString() is { } value)
                { projectLabel = value; if (labels.TryGetValue(value, out var owner)) owners.Add(owner); }
                var shared = sharedIds.Contains(id);
                if (projectNames is not null && owners.Count == 0)
                    foreach (var (candidate, name) in projectNames)
                        if (tags.Any(tag => ProjectImages.Matches(new ServerImage(tag, id, digests, false) { ProjectName = projectLabel }, name,
                            bindings.GetValueOrDefault(candidate, []).Select(binding => binding.Reference)))) owners.Add(candidate);
                var selectedCurrent = bindings.TryGetValue(current, out var selectedBindings)
                    && selectedBindings.Any(binding => binding.Working && (tags.Contains(binding.Reference) || digests.Contains(binding.Reference)));
                if (projectNames is not null && (selectedCurrent || owners.Contains(current))) owners = [current];
                if (!shared && owners.Count != 1) continue;
                var project = owners.Count == 1 ? owners.Single() : null;
                var created = Date(image, "Created");
                var tagged = image.TryGetProperty("Metadata", out var tagging) && tagging.ValueKind == JsonValueKind.Object ? Date(tagging, "LastTagTime") : null;
                var references = tags.Length > 0 ? tags : digests.Length > 0 ? digests : [id];
                foreach (var reference in references)
                {
                    if (reference.Contains('@') && taggedIds.Contains(id)) continue;
                    var working = project == current && bindings.TryGetValue(current, out var projectBindings)
                        && projectBindings.Any(binding => binding.Working && (projectNames is not null || binding.Id == id || binding.Id.Length == 0)
                            && (binding.Reference == reference || reference == references.First(item => !item.Contains('@') || !taggedIds.Contains(id))
                                && (digests.Contains(binding.Reference) || binding.Id == id && !references.Contains(binding.Reference))));
                    result.Add(new(reference, reference, ProjectFileKind.Image)
                    {
                        Owner = project, IsWorkingImage = working, IsUntaggedImage = tags.Length == 0,
                        Description = working ? "Рабочий CI-образ проекта" : shared ? "Общий образ v8-ci" : "CI-образ проекта",
                        Bytes = listedSizes is not null ? listedSizes.GetValueOrDefault(id)
                            : image.TryGetProperty("Size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) && bytes >= 0 ? bytes : null,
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
        return result.DistinctBy(node => node.Path, StringComparer.Ordinal).ToArray();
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
