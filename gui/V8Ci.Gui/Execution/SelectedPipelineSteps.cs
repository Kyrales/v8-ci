using System.Text.Json.Nodes;

namespace V8Ci.Gui.Execution;

internal static class SelectedPipelineSteps
{
    internal static IEnumerable<(string Kind, JsonObject? Settings)> Read(JsonNode? pipeline, IReadOnlyList<string>? selected)
    {
        var steps = pipeline as JsonArray ?? (pipeline as JsonObject)?["steps"] as JsonArray;
        if (steps is null) yield break;
        for (var index = 0; index < steps.Count; index++)
        {
            var settings = steps[index] as JsonObject;
            var kind = (settings is null ? steps[index] : settings["step"])?.ToString();
            if (kind is null) continue;
            var id = pipeline is JsonObject ? settings?["id"]?.ToString() : kind == "exec" ? $"exec.{index}" : kind;
            if (selected is null || id is not null && selected.Contains(id, StringComparer.Ordinal) ||
                pipeline is JsonArray && kind == "v8.test.va" && selected.Any(step => step.StartsWith("v8.test.va.", StringComparison.Ordinal)))
                yield return (kind, settings);
        }
    }
}
