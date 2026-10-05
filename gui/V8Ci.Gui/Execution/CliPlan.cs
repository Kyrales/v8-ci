using System.Text.Json;

namespace V8Ci.Gui.Execution;

public sealed record PlannedStage(string Id, int Order, string Name, string Dependencies)
{
    public string Heading => $"{Order}. {Name}";
}

public static class CliPlan
{
    public static IReadOnlyList<PlannedStage> Parse(string text, IReadOnlyList<string>? sensitiveValues = null)
    {
        var secrets = (sensitiveValues ?? []).SelectMany(value => value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        string Mask(string value)
        {
            foreach (var secret in secrets) value = value.Replace(secret, "[скрыто]", StringComparison.Ordinal);
            return value;
        }
        using var parsed = JsonDocument.Parse(text);
        StrictJson.RequireUniqueKeys(parsed.RootElement);
        var nodes = parsed.RootElement.GetProperty("nodes");
        if (nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() > 4096) throw new JsonException();
        var result = new List<PlannedStage>();
        var ids = new HashSet<string>(StringComparer.Ordinal); var ordinals = new HashSet<int>();
        foreach (var node in nodes.EnumerateArray())
        {
            var id = node.GetProperty("id").GetString(); var ordinal = node.GetProperty("ordinal").GetInt32();
            if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Any(char.IsControl) || !ids.Add(id) || ordinal < 0 || ordinal == int.MaxValue || !ordinals.Add(ordinal)) throw new JsonException();
            var step = node.GetProperty("step"); var type = step.GetProperty("type").GetString();
            var name = type switch { "exec" => "Команда", "built-in" => step.GetProperty("kind").GetString()!, _ => "Неизвестный этап" };
            name = name switch { "v8.prepare" => "Подготовка", "v8.test.yaxunit" => "YAxUnit", "v8.test.va" => "Vanessa", "report.publish" => "Отчёты", "v8.make.cf" => "Сборка CF", "release.publish" => "Публикация", "notify.send" => "Уведомление", "v8.cleanup" => "Очистка", _ => name };
            var dependencies = new List<string>();
            foreach (var dependency in node.GetProperty("dependencies").EnumerateArray())
            {
                if (dependency.TryGetProperty("artifact", out var artifact)) dependencies.Add("Артефакт от " + artifact.GetProperty("producer").GetString());
                else if (dependency.TryGetProperty("all-selected-tests-terminal", out var terminal)) dependencies.Add("Завершение тестов: " + Names(terminal.GetProperty("tests")));
                else if (dependency.TryGetProperty("all-selected-tests-succeeded", out var succeeded)) dependencies.Add("Успех тестов: " + Names(succeeded.GetProperty("tests")));
                else if (dependency.TryGetProperty("pipeline-terminal", out var pipeline)) dependencies.Add("Завершение этапов: " + Names(pipeline.GetProperty("nodes")));
                else dependencies.Add("Неизвестная зависимость CLI");
            }
            result.Add(new(Mask(id), ordinal + 1, Mask(name), Mask(string.Join(" · ", dependencies))));
        }
        return result.OrderBy(stage => stage.Order).ToArray();
    }
    private static string Names(JsonElement array) => string.Join(", ", array.EnumerateArray().Select(value => value.GetString()));
}
