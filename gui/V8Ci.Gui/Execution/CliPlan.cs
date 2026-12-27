using System.Text.Json;

namespace V8Ci.Gui.Execution;

public sealed record PlannedStage(string Id, int Order, string Name, string Dependencies)
{
    public IReadOnlyList<string> PredecessorIds { get; init; } = [];
    public int? VaGroupIndex { get; init; }
    public IReadOnlyList<string> IncludeTags { get; init; } = [];
    public IReadOnlyList<string> ExcludeTags { get; init; } = [];
    public string? Database { get; init; }
    public GatewayInfo? Gateway { get; init; }
    public GatewayRoute? Route { get; init; }
    public bool IsVaBarrier { get; init; }
    public string? Kind { get; init; }
    public IReadOnlyList<string> RequiredIds { get; init; } = [];
    public string GroupDetails => VaGroupIndex is null ? "" : string.Join(" · ",
        new[] { IncludeTags.Count == 0 && ExcludeTags.Count == 0 ? "Фильтры профиля" : "",
            IncludeTags.Count > 0 ? "Теги: " + string.Join(", ", IncludeTags) : "",
            ExcludeTags.Count > 0 ? "Исключить: " + string.Join(", ", ExcludeTags) : "",
            Database is null ? "Отдельная файловая база" : "База: " + Database }.Where(value => value.Length != 0));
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
            var gate = type == "gateway" ? GatewayInfo.Read(step) : null;
            if (gate?.Name is { } title) gate = gate with { Name = Mask(title) };
            GatewayRoute? route = null;
            var name = type switch { "gateway" => gate!.Name ?? id, "exec" => "Команда", "va-barrier" => "Завершение Vanessa", "built-in" => step.GetProperty("kind").GetString()!, _ => "Неизвестный этап" };
            name = name switch { "v8.prepare" => "Подготовка", "v8.syntax" => "Синтаксическая проверка", "v8.test.yaxunit" => "YAxUnit", "v8.test.va" => "Vanessa", "sonar.scan" => "SonarQube", "report.publish" => "Отчеты Allure", "v8.make.cf" => "Сборка CF", "v8.make.cfe" => "Сборка CFE", "release.publish" => "Публикация", "notify.send" => "Уведомление", "v8.cleanup" => "Очистка", _ => name };
            int? groupIndex = null; string? database = null;
            IReadOnlyList<string> tags = [], excluded = [];
            var kind = type == "built-in" ? step.GetProperty("kind").GetString() : type == "exec" ? "exec" : null;
            if (node.TryGetProperty("database_reference", out var reference) && reference.ValueKind != JsonValueKind.Null)
            {
                database = reference.GetString();
                if (string.IsNullOrWhiteSpace(database) || database.Length > 4096 || database.Any(char.IsControl)) throw new JsonException();
                database = Mask(database);
            }
            if (node.TryGetProperty("va_group", out var group) && group.ValueKind != JsonValueKind.Null)
            {
                if (type != "built-in" || step.GetProperty("kind").GetString() != "v8.test.va" || !ValidGroupId(id)) throw new JsonException();
                groupIndex = group.GetProperty("index").GetInt32();
                if (groupIndex is < 0 or >= 4096) throw new JsonException();
                if (group.TryGetProperty("selection", out var selection) && selection.ValueKind != JsonValueKind.Null)
                { tags = ReadTags(selection.GetProperty("tag")).Select(Mask).ToArray(); excluded = ReadTags(selection.GetProperty("untag")).Select(Mask).ToArray(); }
                if (group.TryGetProperty("database", out var db) && db.ValueKind != JsonValueKind.Null)
                { database = db.GetString(); if (string.IsNullOrWhiteSpace(database) || database.Length > 4096 || database.Any(char.IsControl)) throw new JsonException(); database = Mask(database); }
                name += " · группа " + (groupIndex + 1);
            }
            var dependencies = new List<string>();
            var predecessors = new List<string>();
            foreach (var dependency in node.GetProperty("dependencies").EnumerateArray())
            {
                if (dependency.TryGetProperty("gateway", out var control))
                {
                    var branch = control.GetProperty("branch").GetString();
                    if (route is not null || branch is not ("yes" or "no")) throw new JsonException();
                    route = new(GatewayInfo.Id(control.GetProperty("controller").GetString()), branch);
                    continue;
                }
                if (dependency.TryGetProperty("artifact", out var source)) predecessors.Add(source.GetProperty("producer").GetString()!);
                foreach (var key in new[] { "all-selected-tests-terminal", "all-selected-tests-succeeded", "pipeline-terminal" })
                    if (dependency.TryGetProperty(key, out var sources))
                        predecessors.AddRange(sources.GetProperty(key == "pipeline-terminal" ? "nodes" : "tests").EnumerateArray().Select(value => value.GetString()!));
                if (dependency.TryGetProperty("artifact", out var artifact)) dependencies.Add("Артефакт от " + artifact.GetProperty("producer").GetString());
                else if (dependency.TryGetProperty("all-selected-tests-terminal", out var terminal)) dependencies.Add("Завершение тестов: " + Names(terminal.GetProperty("tests")));
                else if (dependency.TryGetProperty("all-selected-tests-succeeded", out var succeeded)) dependencies.Add("Успех тестов: " + Names(succeeded.GetProperty("tests")));
                else if (dependency.TryGetProperty("pipeline-terminal", out var pipeline)) dependencies.Add("Завершение этапов: " + Names(pipeline.GetProperty("nodes")));
                else dependencies.Add("Неизвестная зависимость CLI");
            }
            result.Add(new(Mask(id), ordinal + 1, Mask(name), Mask(string.Join(" · ", dependencies)))
                {PredecessorIds = predecessors.Distinct(StringComparer.Ordinal).Select(Mask).ToArray(), VaGroupIndex = groupIndex, IncludeTags = tags, ExcludeTags = excluded, Database = database, IsVaBarrier = type == "va-barrier", Kind = kind, Gateway = gate, Route = route});
        }
        var byId = result.ToDictionary(stage => stage.Id, StringComparer.Ordinal);
        foreach (var stage in result)
        {
            if (stage.Gateway is { } gate && gate.Inputs.Any(id => !ids.Contains(id) || id == stage.Id))
                throw new JsonException();
            if (stage.Route is { } route && (!byId.TryGetValue(route.Controller, out var controller) ||
                controller.Gateway is not { } gateway || !(route.Branch == "yes" ? gateway.Yes : gateway.No).Contains(stage.Id)))
                throw new JsonException();
        }
        return result.OrderBy(stage => stage.Order).ToArray();
    }
    private static bool ValidGroupId(string id) =>
        id.StartsWith("v8.test.va.", StringComparison.Ordinal)
            ? id.Length > 11 && id[11..].All(char.IsAsciiDigit)
            : char.IsAsciiLetter(id[0]) && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static IReadOnlyList<string> ReadTags(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 4096) throw new JsonException();
        return array.EnumerateArray().Select(value => {
            var tag = value.GetString();
            if (string.IsNullOrWhiteSpace(tag) || tag.Length > 1024 || tag.Any(char.IsWhiteSpace) || tag.Any(char.IsControl)) throw new JsonException();
            return tag;
        }).ToArray();
    }
    private static string Names(JsonElement array) => string.Join(", ", array.EnumerateArray().Select(value => value.GetString()));
}
