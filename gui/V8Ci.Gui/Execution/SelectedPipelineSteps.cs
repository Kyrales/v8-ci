using System.Text.Json.Nodes;

namespace V8Ci.Gui.Execution;

internal static class SelectedPipelineSteps
{
    internal static IEnumerable<(string Kind, JsonObject? Settings, int? VanessaIndex)> Read(JsonNode? pipeline, IReadOnlyList<string>? selected)
    {
        var steps = pipeline as JsonArray ?? (pipeline as JsonObject)?["steps"] as JsonArray;
        if (steps is null) yield break;
        var vanessaIndex = 0;
        var legacyStreams = pipeline is JsonArray && (steps.Count(item =>
            (item is JsonObject node ? node["step"] : item)?.ToString() == "v8.test.va") > 1 ||
            steps.OfType<JsonObject>().Any(node => node["step"]?.ToString() == "v8.test.va" &&
                (!string.IsNullOrWhiteSpace(node["tag"]?.ToString()) || !string.IsNullOrWhiteSpace(node["untag"]?.ToString()))));
        for (var index = 0; index < steps.Count; index++)
        {
            var settings = steps[index] as JsonObject;
            var kind = (settings is null ? steps[index] : settings["step"])?.ToString();
            if (kind is null) continue;
            int? va = kind == "v8.test.va" ? vanessaIndex++ : null;
            var id = pipeline is JsonObject ? settings?["id"]?.ToString() :
                kind == "exec" ? $"exec.{index}" : va is { } slot && legacyStreams ? $"{kind}.{slot + 1}" : kind;
            if (selected is null || id is not null && selected.Contains(id, StringComparer.Ordinal))
                yield return (kind, settings, va);
        }
    }
}
