namespace V8Ci.Gui.Configuration;

internal sealed record SchemeIssue(string Message, string? Stage = null, bool Warning = false);
internal sealed record SchemePlanCheck(bool Planned, SchemeIssue? Issue = null, string? Failure = null);

internal static class PipelineSchemeChecks
{
    internal static IReadOnlyList<SchemeIssue> Inspect(ConfigurationForm form, PipelineDraft draft)
    {
        var issues = new List<SchemeIssue>();
        var steps = draft.Steps;
        if (steps.Count == 0) issues.Add(new("Добавьте хотя бы один этап."));
        if (form.ReadValue(["scheduling", "max_parallel"])?.ToString() is { } limitText &&
            (!int.TryParse(limitText, out var limit) || limit < 1))
            issues.Add(new("Лимит параллельных задач должен быть больше нуля."));

        var prepare = steps.FirstOrDefault(step => step.Kind == "v8.prepare");
        var tests = steps.Where(step => step.Kind is "v8.syntax" or "v8.test.yaxunit" or "v8.test.va").ToArray();
        foreach (var step in steps)
        {
            var stage = step.Block ?? step.Id;
            if (prepare is null && tests.Contains(step))
                issues.Add(new("Для проверки нужна «Подготовка базы».", stage));
            if (step.Kind == "report.publish" && tests.Length == 0)
                issues.Add(new("Для отчёта нужна хотя бы одна проверка 1С.", stage));
            if (step.Kind == "release.publish" && !steps.Any(item => item.Kind is "v8.make.cf" or "v8.make.cfe"))
                issues.Add(new("Для публикации добавьте «Сборка CF» или «Сборка CFE».", stage));
            if (step.Kind == "exec" && string.IsNullOrWhiteSpace(draft.ReadSetting(step.Id, "command")?.ToString()))
                issues.Add(new("В настройках внешней команды укажите программу.", stage));
            if (step.Kind != "v8.test.va") continue;
            var included = Tags(step.Tag);
            var excluded = Tags(step.Untag);
            if (included.Count == 0 && excluded.Count == 0)
                issues.Add(new("Поток Vanessa без тегов использует фильтры профиля. При пустых фильтрах он запустит все сценарии.", stage, true));
            else if (included.Overlaps(excluded))
                issues.Add(new("Один и тот же тег Vanessa включён и исключён. Включение имеет приоритет.", stage, true));
        }
        if (prepare is not null && steps.All(step => step.Kind != "v8.cleanup"))
            issues.Add(new("В схеме отсутствует «Очистка». Подготовленная база может остаться после сборки.", Warning: true));
        else if (prepare is not null && form.ReadValue(["cleanup", "enabled"])?.ToString() == "false")
            issues.Add(new("Очистка отключена для всех конвейеров. Подготовленная база может остаться после сборки.", Warning: true));
        return issues.Distinct().ToArray();

        static HashSet<string> Tags(string? value) => (value ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
    }

    internal static SchemePlanCheck ReadFailure(string diagnostic, string pipeline, IReadOnlyList<PipelineDraftStep> steps)
    {
        var graphPrefix = $"invalid graph input for {pipeline}: ";
        if (diagnostic.StartsWith(graphPrefix, StringComparison.Ordinal)) diagnostic = diagnostic[graphPrefix.Length..];
        const string missingVariable = "required environment variable ";
        if (diagnostic.StartsWith(missingVariable, StringComparison.Ordinal) && diagnostic.EndsWith(" is missing", StringComparison.Ordinal))
        {
            var variable = diagnostic[missingVariable.Length..^" is missing".Length];
            return new(false, new($"Переменная {variable} недоступна на этом компьютере. Если она задана в CI, там план может быть построен.", Warning: true));
        }
        foreach (var step in steps)
        {
            var stage = step.Block ?? step.Id;
            if (diagnostic == $"stage {step.Id}: database is missing for the selected profile")
                return new(false, new(step.Block is null ? "Укажите серверную базу для этапа." : $"Укажите серверную базу для потока «{step.Id}».", stage));
            if (diagnostic == $"stage {step.Id}: database is assigned to more than one stage")
                return new(false, new("Эта серверная база уже назначена другому этапу или потоку.", stage));
            if (diagnostic == $"pipeline node has invalid typed dependencies: {step.Id}")
                return new(false, new("Проверьте зависимости этого этапа.", stage));
            if (diagnostic.StartsWith($"step {step.Id} references missing node ", StringComparison.Ordinal))
                return new(false, new("В зависимостях указан этап, которого нет в схеме.", stage));
        }
        if (diagnostic == "pipeline graph contains a cycle")
            return new(false, new("В схеме есть замкнутая цепочка зависимостей."));
        if (diagnostic == "invalid YAML configuration: missing field `version`")
            return new(false, new("В разделе «Проект» откройте «Файлы настроек» и добавьте version: 2 в начало v8ci.yaml."));
        if (diagnostic == "configuration requires an infobase")
            return new(false, new("Настройте подключение к информационной базе в разделе «Проект», затем проверьте схему ещё раз."));
        if (diagnostic == "schema v2 release.publish must follow all declared release builders")
            return ForKind("release.publish", "Публикация должна выполняться после всех этапов сборки CF и CFE.");
        if (diagnostic == "schema v2 cleanup must be the terminal step after prepare")
            return ForKind("v8.cleanup", "Очистка должна завершать конвейер.");
        if (diagnostic.StartsWith("cannot read host policy ", StringComparison.Ordinal) ||
            diagnostic.StartsWith("invalid host policy: ", StringComparison.Ordinal))
            return new(false, Failure: "CLI не смог прочитать политику хоста. Проверьте настройки проекта.");
        return new(false, new(diagnostic));

        SchemePlanCheck ForKind(string kind, string message)
        {
            var step = steps.FirstOrDefault(item => item.Kind == kind);
            return new(false, new(message, step?.Block ?? step?.Id));
        }
    }
}
