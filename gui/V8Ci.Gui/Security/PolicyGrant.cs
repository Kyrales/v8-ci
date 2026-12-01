using System.Text.Json.Nodes;
using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using YamlDotNet.RepresentationModel;

namespace V8Ci.Gui.Security;

internal sealed record PolicyGrant(string Key, string Value)
{
    internal string Display => Key switch
    {
        "allowed_env" => "Переменная: " + JsonNode.Parse(Value)?.GetValue<string>(),
        "mount_roots" => "Монтирование: " + JsonNode.Parse(Value)?.GetValue<string>(),
        "approved_shared_lock_roots" => "Общая блокировка: " + JsonNode.Parse(Value)?.GetValue<string>(),
        _ => Key + ": " + Value
    };

    internal bool IsCoveredBy(IEnumerable<PolicyGrant> approved) => approved.Any(grant => grant == this ||
        grant.Key == Key && (Key is "continuation.max_handoff_bytes" or "continuation.max_handoff_files" or "continuation.max_handoff_file_bytes") &&
        ulong.TryParse(Value,out var requested) && ulong.TryParse(grant.Value,out var maximum) && requested <= maximum);

    internal static IReadOnlyList<PolicyGrant> Read(string text, string? policyPath = null)
    {
        var stream = new YamlStream(); stream.Load(new StringReader(text));
        var root = FieldValidation.ToJson(stream.Documents[0].RootNode) as JsonObject
            ?? throw new InvalidOperationException("Ожидается объект политики.");
        var result = new List<PolicyGrant>();
        var directory = policyPath is null ? Environment.CurrentDirectory : Path.GetDirectoryName(Path.GetFullPath(policyPath))!;
        JsonNode? ResolvePath(JsonNode? node)
        {
            if(node is not JsonValue value || !value.TryGetValue<string>(out var path))return node;
            var full=Path.GetFullPath(path,directory);
            return JsonValue.Create(Directory.Exists(full)?ProjectCatalog.FinalPath(full):DocumentPaths.Canonical(full));
        }
        string Canonical(JsonNode? node) => node switch
        {
            JsonObject mapping => new JsonObject(mapping.OrderBy(pair => pair.Key,StringComparer.Ordinal)
                .Select(pair => KeyValuePair.Create(pair.Key,JsonNode.Parse(Canonical(pair.Value))))).ToJsonString(),
            JsonArray array => new JsonArray(array.Select(value => JsonNode.Parse(Canonical(value))).ToArray()).ToJsonString(),
            _ => node?.ToJsonString() ?? "null"
        };
        void Add(string key,JsonNode? node)
        {
            var path = key is "mount_roots" or "approved_shared_lock_roots" or "resource_registry_root" or
                "continuation.ci_export_roots" or "continuation.durable_lock_root" or "continuation.trusted_tool_roots";
            if(node is JsonArray list)foreach(var value in list)result.Add(new(key,Canonical(path?ResolvePath(value):value)));
            else if(node is not null)result.Add(new(key,Canonical(path?ResolvePath(node):node)));
        }
        foreach(var (key,value) in root)
        {
            if(key == "continuation" && value is JsonObject continuation)
                foreach(var (part,permission) in continuation)
                    if(part == "managed_state_roots" && permission is JsonObject roots)
                        foreach(var (id,path) in roots)result.Add(new("continuation.managed_state_roots",Canonical(new JsonObject{[id]=ResolvePath(path)?.DeepClone()})));
                    else Add("continuation."+part,permission);
            else Add(key,value);
        }
        return result.Distinct().ToArray();
    }
}
