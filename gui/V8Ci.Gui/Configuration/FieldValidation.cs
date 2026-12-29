using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace V8Ci.Gui.Configuration;

public sealed record FieldDiagnostic(string DocumentPath, string Pointer, string Message)
{
    internal bool IsGatewayError { get; init; }
    public string DisplayMessage => DocumentPath + (Pointer.Length == 0 ? "" : " " + Pointer) + ": " + Message;
}

public static class FieldValidation
{
    private static readonly Dictionary<string, JsonSchema> Schemas = LoadSchemas();
    public static string ResolvePath(string documentPath, string value) => Path.GetFullPath(value, Path.GetDirectoryName(Path.GetFullPath(documentPath))!);

    public static IReadOnlyList<string> Validate(DocumentSet documents, IReadOnlyDictionary<string, string>? formats = null)
        => ValidateDetailed(documents, formats).Select(issue => issue.DisplayMessage).ToArray();

    public static IReadOnlyList<FieldDiagnostic> ValidateDetailed(DocumentSet documents, IReadOnlyDictionary<string, string>? formats = null)
    {
        var errors = new List<FieldDiagnostic>();
        foreach (var document in documents.Documents)
        {
            if (!document.IsSyntaxValid) { errors.Add(new(document.Path, "", "исправьте исходный текст.")); continue; }
            var format = formats?.GetValueOrDefault(document.Path) ?? documents.GetFormat(document);
            if (format is null)
            {
                if (document.Role == DocumentRole.TestSettings) errors.Add(new(document.Path, "", documents.GetFormatDiagnostic(document.Path) ?? "не удалось определить поддерживаемую схему параметров тестов по содержимому файла."));
                continue;
            }
            try
            {
            using var json = System.IO.Path.GetExtension(document.Path).Equals(".json", StringComparison.OrdinalIgnoreCase)
                ? JsonDocument.Parse(document.Draft) : JsonDocument.Parse(ToJson(document.YamlRoot)?.ToJsonString() ?? "{}");
            if (format == "orchestrator") ValidateOrchestrator(json.RootElement, document.Path, errors);
            else if (Schemas.TryGetValue(format, out var schema))
                CollectErrors(schema.Evaluate(json.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical }), document.Path, errors, document.Role == DocumentRole.TestSettings);
            else errors.Add(new(document.Path, "", "формат настроек не поддерживается."));
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidCastException or ArgumentException or JsonException)
            { errors.Add(new(document.Path, "", "неподдерживаемая структура настроек.")); }
        }
        return errors.Distinct().ToArray();
    }

    private static Dictionary<string, JsonSchema> LoadSchemas()
    {
        var result = new Dictionary<string, JsonSchema>();
        foreach (var (format, file) in new[] { ("runner", "v8project.schema.json"), ("runner-local", "v8project.local.schema.json"),
                     ("vanessa", "vanessa.schema.json"), ("vanessa-runner", "vanessa-runner.behavior.schema.json") })
        {
            using var stream = typeof(FieldValidation).Assembly.GetManifestResourceStream("V8Ci.Gui.Assets.Schemas." + file)!;
            using var document = JsonDocument.Parse(stream);
            result.Add(format, JsonSchema.Build(document.RootElement.Clone(), new BuildOptions { SchemaRegistry = new() }));
        }
        return result;
    }

    private static void CollectErrors(EvaluationResults result, string path, List<FieldDiagnostic> errors, bool testSettings)
    {
        if (result.IsValid) return;
        if (result.Errors?.Count > 0) errors.Add(new(path, result.InstanceLocation.ToString(),
            result.Errors.ContainsKey("additionalProperties")
                ? testSettings ? "файл содержит поля, не предусмотренные схемой параметров тестов." : "поле не предусмотрено схемой настроек."
                : "значение не соответствует схеме."));
        if (result.Details is { } details) foreach (var child in details) CollectErrors(child, path, errors, testSettings);
    }

    internal static JsonNode? ToJson(YamlNode? node) => ToJson(node, new HashSet<YamlNode>(ReferenceEqualityComparer.Instance));
    private static JsonNode? ToJson(YamlNode? node, HashSet<YamlNode> ancestors)
    {
        if (node is null) return null;
        if (ancestors.Count >= 64 || !ancestors.Add(node)) throw new InvalidOperationException();
        try
        {
        if (node is YamlMappingNode mapping)
        {
            var result = new JsonObject();
            foreach (var pair in mapping.Children) result[((YamlScalarNode)pair.Key).Value ?? ""] = ToJson(pair.Value, ancestors);
            return result;
        }
        if (node is YamlSequenceNode sequence) return new JsonArray(sequence.Children.Select(child => ToJson(child, ancestors)).ToArray());
        if (node is not YamlScalarNode scalar) return null;
        var value = scalar.Value;
        if (scalar.Style is ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted or ScalarStyle.Literal or ScalarStyle.Folded)
            return JsonValue.Create(value);
        if (value is null or "" or "~" or "null" or "Null" or "NULL") return null;
        if (bool.TryParse(value, out var boolean)) return JsonValue.Create(boolean);
        if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)) return JsonValue.Create(integer);
        if (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return JsonValue.Create(number);
        return JsonValue.Create(value);
        }
        finally { ancestors.Remove(node); }
    }

    private static void ValidateOrchestrator(JsonElement root, string file, List<FieldDiagnostic> errors)
    {
        if (root.ValueKind != JsonValueKind.Object) { errors.Add(new(file, "", "ожидается объект настроек.")); return; }
        ValidateRequiredFields(root, file, errors);
        foreach (var field in FieldCatalog.All.Where(f => f.Document == "orchestrator"))
            foreach (var (path, value) in Find(root, field.JsonPath.Split('.'), 0, ""))
            {
                if (value.ValueKind == JsonValueKind.Null)
                {
                    if (!field.AllowsNull) errors.Add(new(file, path, "поле не допускает null."));
                    continue;
                }
                var valid = field.ValidationRule switch {
                    "schema-v2" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var version) && version == 2,
                    "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    "object" or "executor" or "infobase" or "profiles" or "pipelines" or "string-map" => value.ValueKind == JsonValueKind.Object,
                    "array" or "steps" or "strings" or "env-names" => value.ValueKind == JsonValueKind.Array,
                    "port" => value.TryGetInt32Safe(out var port) && port is >= 1 and <= 65535,
                    "nonnegative-integer" => value.TryGetInt64Safe(out var integer) && integer >= 0,
                    "positive-integer" => value.TryGetInt64Safe(out var positive) && positive > 0,
                    "nonempty-array" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0,
                    "va-database-csv" => value.ValueKind == JsonValueKind.String && !value.GetString()!.Any(character => character == ';' || char.IsControl(character)),
                    "va-tag-csv" => value.ValueKind == JsonValueKind.String && ValidVaTags(value.GetString()!),
                    "test-retry" => value.TryGetInt32Safe(out var retry) && retry is >= 0 and <= 255,
                    "duration" => value.ValueKind == JsonValueKind.String && IsDuration(value.GetString()!),
                    "enum" => value.ValueKind == JsonValueKind.String && field.Options.Contains(value.GetString()!),
                    "exec" => value.ValueKind == JsonValueKind.Object,
                    "step" => value.ValueKind == JsonValueKind.Object || value.ValueKind == JsonValueKind.String && PipelineEditor.BuiltInSteps.Contains(value.GetString()!),
                    "step-name" => value.ValueKind == JsonValueKind.String && PipelineEditor.Kinds.Contains(value.GetString()!),
                    "env-reference" => value.ValueKind == JsonValueKind.String && ProjectFieldBinding.Reference(value.GetString()) is not null,
                    _ => value.ValueKind == JsonValueKind.String };
                if (!valid) errors.Add(new(file, path, "некорректное значение."));
                if (field.SecretReference && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } secret &&
                    !Regex.IsMatch(secret, @"^\$\{[A-Za-z_][A-Za-z0-9_]*\}$", RegexOptions.CultureInvariant))
                    errors.Add(new(file, path, "укажите ссылку на переменную окружения."));
            }
        if (root.TryGetProperty("pipelines", out var pipelines) && pipelines.ValueKind == JsonValueKind.Object)
            foreach (var pipeline in pipelines.EnumerateObject())
            {
                var expanded = pipeline.Value.ValueKind == JsonValueKind.Object;
                var steps = pipeline.Value;
                if (expanded && (!steps.TryGetProperty("steps", out steps) || steps.ValueKind != JsonValueKind.Array))
                {
                    errors.Add(new(file, Pointer(["pipelines", pipeline.Name]), "укажите список этапов."));
                    continue;
                }
                if (steps.ValueKind != JsonValueKind.Array) continue;
                var index = 0;
                var seenVa = false;
                var endedVa = false;
                foreach (var step in steps.EnumerateArray())
                {
                    var name = step.ValueKind == JsonValueKind.String ? step.GetString() :
                        step.ValueKind == JsonValueKind.Object && step.TryGetProperty("step", out var namedStep) && namedStep.ValueKind == JsonValueKind.String ? namedStep.GetString() : null;
                    if (name == "v8.test.va")
                    {
                        if (!expanded && endedVa) errors.Add(new(file, Pointer(["pipelines", pipeline.Name, index.ToString(CultureInfo.InvariantCulture)]), "этапы Vanessa Automation должны идти подряд, без других этапов между ними."));
                        seenVa = true;
                    }
                    else if (seenVa) endedVa = true;
                    if (step.ValueKind == JsonValueKind.Object)
                    {
                        var kindName = step.TryGetProperty("step", out var stepKind) && stepKind.ValueKind == JsonValueKind.String ? stepKind.GetString() : null;
                        string StepPointer(string field) => Pointer(expanded
                            ? ["pipelines", pipeline.Name, "steps", index.ToString(CultureInfo.InvariantCulture), field]
                            : ["pipelines", pipeline.Name, index.ToString(CultureInfo.InvariantCulture), field]);
                        if (expanded && kindName == "gateway")
                        {
                            ValidateGateway(step, (field, message) =>
                                errors.Add(new(file, StepPointer(field), message) { IsGatewayError = true }));
                            index++;
                            continue;
                        }
                        foreach (var property in step.EnumerateObject())
                            if (property.Name is not ("step" or "timeout" or "retry" or "tag" or "untag" or "needs" or "extensions" or  "command" or "args" or "cwd" or "env") &&
                                !(expanded && property.Name is "id" or "block" or "database" or "legacy_va_index" or "databases_by_profile"))
                                errors.Add(new(file, StepPointer(property.Name), "неизвестное поле этапа."));
                        if (kindName != "v8.test.va")
                            foreach (var field in new[] {"tag", "untag"})
                                if (step.TryGetProperty(field, out _)) errors.Add(new(file, StepPointer(field), "поле поддерживается только для Vanessa Automation."));
                        if (step.TryGetProperty("extensions", out var extensions))
                        {
                            if (kindName != "v8.make.cfe")
                                errors.Add(new(file, StepPointer("extensions"), "поле поддерживается только для Сборки CFE."));
                            else if (extensions.ValueKind != JsonValueKind.Array || extensions.GetArrayLength() == 0 ||
                                !ValidExtensionNames(extensions))
                                errors.Add(new(file, StepPointer("extensions"), "укажите уникальные непустые имена или удалите поле для сборки всех расширений."));
                        }
                        if (kindName == "exec")
                        {
                            if (!expanded && step.TryGetProperty("needs", out _)) errors.Add(new(file, StepPointer("needs"), "поле не поддерживается для exec."));
                            if (step.TryGetProperty("retry", out _)) errors.Add(new(file, StepPointer("retry"), "поле не поддерживается для exec."));
                            if (!step.TryGetProperty("command", out var command) || command.ValueKind == JsonValueKind.Null)
                                errors.Add(new(file, StepPointer("command"), "укажите команду."));
                        }
                        else
                            foreach (var field in new[] { "command", "args", "cwd", "env" })
                                if (step.TryGetProperty(field, out _)) errors.Add(new(file, StepPointer(field), "поле поддерживается только для exec."));
                    }
                    if (step.ValueKind == JsonValueKind.Object && step.TryGetProperty("retry", out var retry) && retry.ValueKind != JsonValueKind.Null &&
                        retry.TryGetInt32Safe(out var count) && count > 0 &&
                        (!step.TryGetProperty("step", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() is not ("v8.syntax" or "v8.test.yaxunit" or "v8.test.va")))
                        errors.Add(new(file, Pointer(["pipelines", pipeline.Name, index.ToString(CultureInfo.InvariantCulture), "retry"]), "повтор разрешён только для тестов."));
                    index++;
                }
            }
    }

    private static void ValidateGateway(JsonElement step, Action<string, string> report)
    {
        foreach (var property in step.EnumerateObject())
            if (property.Name is not ("id" or "step" or "phase" or "name" or "needs" or "success_of" or "then" or "else"))
                report(property.Name, "неизвестное поле шлюза.");
        if (!step.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { Length: > 0 } identity || !char.IsAsciiLetter(identity[0]) ||
            identity.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            report("id", "укажите идентификатор шлюза, который начинается с латинской буквы.");
        if (!step.TryGetProperty("phase", out var phase) || phase.ValueKind != JsonValueKind.String ||
            phase.GetString() is not ("prepare" or "checks" or "result"))
            report("phase", "выберите группу шлюза.");
        if (step.TryGetProperty("name", out var name) && (name.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(name.GetString()) || name.GetString()!.Any(char.IsControl)))
            report("name", "укажите непустое название без управляющих символов.");
        var needs = ReadIds("needs");
        var checkedInputs = ReadIds("success_of");
        var yes = ReadIds("then");
        var no = ReadIds("else");
        if (needs?.Count == 0) report("needs", "выберите хотя бы один вход шлюза.");
        if (step.TryGetProperty("success_of", out _) && checkedInputs is not null &&
            (checkedInputs.Count == 0 || needs is not null && !checkedInputs.IsSubsetOf(needs)))
            report("success_of", "выберите один или несколько этапов из входов шлюза.");
        if (yes?.Count == 0 && no?.Count == 0) report("then", "выберите цель хотя бы для одного выхода шлюза.");
        if (yes is not null && no is not null && yes.Overlaps(no))
            report("else", "укажите разные цели для выходов «Да» и «Нет».");

        HashSet<string>? ReadIds(string field)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (!step.TryGetProperty(field, out var value)) return ids;
            if (value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(
                item => item.ValueKind == JsonValueKind.String && ids.Add(item.GetString()!)))
                return ids;
            report(field, "укажите список уникальных идентификаторов этапов.");
            return null;
        }
    }

    private static bool ValidVaTags(string text) => string.IsNullOrWhiteSpace(text) || text.Split(',').All(entry =>
    {
        var tag = entry.Trim().TrimStart('@');
        return tag.Length > 0 && !tag.Any(char.IsWhiteSpace) && !tag.Contains('@');
    });

    private static bool ValidExtensionNames(JsonElement extensions)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return extensions.EnumerateArray().All(value =>
            value.ValueKind == JsonValueKind.String && value.GetString() is { } name &&
            !string.IsNullOrWhiteSpace(name) && names.Add(name));
    }

    private static void ValidateRequiredFields(JsonElement root, string file, List<FieldDiagnostic> errors)
    {
        void Require(JsonElement value, string path, params string[] names)
        {
            if (value.ValueKind != JsonValueKind.Object) return;
            foreach (var name in names)
                if (!value.TryGetProperty(name, out var child) || child.ValueKind == JsonValueKind.Null)
                    errors.Add(new(file, path + "/" + Escape(name), "обязательное поле."));
        }
        void At(string pattern, params string[] names)
        {
            foreach (var (path, value) in Find(root, pattern.Split('.'), 0, "")) Require(value, path, names);
        }
        // Required fields mirror the pinned RawConfigV2 serde model. Optional/defaulted
        // parents are checked only when present; discriminator branches have their own requirements.
        Require(root, "", "version", "pipelines");
        foreach (var prefix in new[] { "executor", "profiles.*.executor" })
        {
            At(prefix, "type");
            foreach (var (path, value) in Find(root, prefix.Split('.'), 0, ""))
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "docker")
                    Require(value, path, "image");
            At(prefix + ".mounts.*", "source", "target");
        }
        foreach (var prefix in new[] { "infobase", "profiles.*.infobase" })
        {
            At(prefix, "type");
            foreach (var (path, value) in Find(root, prefix.Split('.'), 0, ""))
                if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "server")
                    Require(value, path, "seed", "server", "user", "dbms", "databases", "locks");
            At(prefix + ".dbms", "kind", "server", "user", "password");
            At(prefix + ".databases", "prepare", "yaxunit", "va");
            At(prefix + ".cluster_auth", "user", "password");
            At(prefix + ".locks", "root");
        }
        At("prepare.after.*", "command");
        At("pipelines.*.*", "step");
        At("report.publish.allure", "service_url", "project_id", "request_timeout");
        At("report.publish.allure.locks", "root");
        At("report.publish.allure.auth", "enabled");
        foreach (var (path, value) in Find(root, ["report", "publish", "allure", "auth"], 0, ""))
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("enabled", out var enabled) &&
                enabled.ValueKind == JsonValueKind.True)
                Require(value, path, "username", "password");
        foreach (var provider in new[] { "gitflic", "gitlab" })
            At("release.publish." + provider, "api_url", "project", "token", "connect_timeout", "request_timeout");
        At("notify.send.telegram", "api_url", "chat_id", "token", "request_timeout");
    }

    private static bool IsDuration(string value)
    {
        var match = Regex.Match(value, @"^(?<number>[0-9]+)(?<unit>ms|s|m|h)$", RegexOptions.CultureInvariant);
        if (!match.Success || !ulong.TryParse(match.Groups["number"].Value, out var number)) return false;
        var factor = match.Groups["unit"].Value switch { "h" => 3600000UL, "m" => 60000UL, "s" => 1000UL, _ => 1UL };
        return number <= ulong.MaxValue / factor;
    }

    private static IEnumerable<(string Path, JsonElement Value)> Find(JsonElement node, string[] keys, int offset, string path)
    {
        if (offset == keys.Length) { yield return (path, node); yield break; }
        var key = keys[offset];
        if (key == "*")
        {
            if (node.ValueKind == JsonValueKind.Object)
                foreach (var property in node.EnumerateObject()) foreach (var result in Find(property.Value, keys, offset + 1, path + "/" + Escape(property.Name))) yield return result;
            else if (node.ValueKind == JsonValueKind.Array)
            { var index = 0; foreach (var child in node.EnumerateArray()) { foreach (var result in Find(child, keys, offset + 1, path + "/" + index)) yield return result; index++; } }
        }
        else if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value))
            foreach (var result in Find(value, keys, offset + 1, path + "/" + Escape(key))) yield return result;
    }

    public static string Pointer(IEnumerable<string> keys) => "/" + string.Join("/", keys.Select(Escape));
    private static string Escape(string key) => key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static bool TryGetInt32Safe(this JsonElement value, out int number)
    { number = 0; return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number); }
    private static bool TryGetInt64Safe(this JsonElement value, out long number)
    { number = 0; return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out number); }
}
