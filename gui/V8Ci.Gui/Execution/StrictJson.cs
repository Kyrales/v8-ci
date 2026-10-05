using System.Text.Json;

namespace V8Ci.Gui.Execution;

internal static class StrictJson
{
    public static void RequireUniqueKeys(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in node.EnumerateObject())
            {
                if (!keys.Add(property.Name)) throw new JsonException("Повторяющиеся ключи JSON.");
                RequireUniqueKeys(property.Value);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var value in node.EnumerateArray()) RequireUniqueKeys(value);
    }
}
