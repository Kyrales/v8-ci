using System.Text.Json.Nodes;

namespace V8Ci.Gui.Configuration;

public static class PipelineEditor
{
    public static IReadOnlyList<string> BuiltInSteps { get; } = Array.AsReadOnly(new[] { "v8.prepare", "v8.syntax", "v8.test.yaxunit", "v8.test.va", "sonar.scan", "report.publish", "v8.make.cf", "v8.make.cfe", "release.publish", "notify.send", "v8.cleanup" });
    public static IReadOnlyList<string> Kinds { get; } = Array.AsReadOnly(BuiltInSteps.Append("exec").ToArray());
    public static bool CanEnableParallel => true;
    public static bool CanRetry(string kind) => kind is "v8.syntax" or "v8.test.yaxunit" or "v8.test.va";
    public static void Expand(ConfigurationForm form, string[] keys)
    {
        var value = form.ReadValue(keys);
        if (value is JsonObject) return;
        if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var kind) || !BuiltInSteps.Contains(kind)) throw new InvalidOperationException();
        form.SetValue(keys, new JsonObject { ["step"] = kind });
    }
    public static void Collapse(ConfigurationForm form, string[] keys)
    {
        if (form.ReadValue(keys) is not JsonObject mapping || mapping.Count != 1 || mapping["step"] is not JsonValue scalar ||
            !scalar.TryGetValue<string>(out var kind) || !BuiltInSteps.Contains(kind)) throw new InvalidOperationException("Подробные настройки нельзя удалить без просмотра различий.");
        form.SetValue(keys, JsonValue.Create(kind));
    }
    public static void SetKind(ConfigurationForm form, string[] keys, string kind)
    {
        if (!Kinds.Contains(kind)) throw new InvalidOperationException();
        if (form.ReadValue(keys) is not JsonObject mapping)
        { form.SetValue(keys, kind == "exec" ? new JsonObject { ["step"] = kind } : JsonValue.Create(kind)); return; }
        mapping["step"] = kind;
        if (kind != "v8.test.va") { mapping.Remove("tag"); mapping.Remove("untag"); }
        if (kind != "v8.make.cfe") mapping.Remove("extensions");
        if (kind == "exec") { mapping.Remove("retry"); mapping.Remove("needs"); }
        else
        {
            foreach (var field in new[] { "command", "args", "cwd", "env" }) mapping.Remove(field);
            if (!CanRetry(kind)) mapping.Remove("retry");
        }
        form.SetValue(keys, mapping);
    }
}
