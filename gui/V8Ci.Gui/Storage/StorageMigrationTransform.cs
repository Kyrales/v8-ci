using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using YamlDotNet.RepresentationModel;

namespace V8Ci.Gui.Storage;

// Only the application-owned roots are translated; external files and remote paths stay unchanged.
internal sealed class StorageMigrationTransform
{
    private readonly StoragePathMap map;
    private readonly IReadOnlyList<MigrationFile> files;
    private readonly Dictionary<string, byte[]> converted = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Project, string Configuration)> identities = [];
    internal StorageMigrationTransform(StoragePathMap map, IReadOnlyList<MigrationFile> files)
    {
        this.map = map; this.files = files;
        foreach (var file in files.Where(f => Path.GetExtension(f.Source).Equals(".json", StringComparison.OrdinalIgnoreCase)))
        {
            var node = Parse(File.ReadAllBytes(file.Backup));
            CollectIdentities(node);
            if (Path.GetFileName(file.Source) == "projects.json" && node is JsonArray projects)
                foreach (var value in projects)
                    if (value is JsonValue item && item.TryGetValue<string>(out var repository) && Directory.Exists(repository))
                    {
                        var project = ProjectCatalog.Resolve(repository);
                        identities.Add((project.Id, Path.Combine(project.RepositoryPath, "v8ci.yaml")));
                        foreach (var preference in files.Where(f => f.Source.Contains(Path.DirectorySeparatorChar + "configuration-paths" + Path.DirectorySeparatorChar)))
                        {
                            var selection = Parse(File.ReadAllBytes(preference.Backup));
                            foreach (var path in StringValues(selection).Where(Path.IsPathFullyQualified)) identities.Add((project.Id, path));
                        }
                    }
        }
    }
    private void CollectIdentities(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var project = obj["ProjectId"]?.GetValue<string>() ?? (obj["Project"] as JsonObject)?["Id"]?.GetValue<string>();
            if (project is not null && obj["ConfigurationPath"] is JsonValue config && config.TryGetValue<string>(out var path)) identities.Add((project, path));
            foreach (var child in obj) CollectIdentities(child.Value);
        }
        else if (node is JsonArray array) foreach (var child in array) CollectIdentities(child);
    }
    internal void Prepare(MigrationFile file)
    {
        var extension = Path.GetExtension(file.Source);
        if (extension.Equals(".json",StringComparison.OrdinalIgnoreCase) || IsEnvironment(file.Source) || IsRecovery(file.Source) || IsPolicy(file.Source))
            File.WriteAllBytes(file.Prepared, ConvertBytes(file.Source, File.ReadAllBytes(file.Backup)));
        else File.Copy(file.Backup, file.Prepared, true);
    }
    private static bool IsEnvironment(string path) => Path.GetFileName(path).Equals("environment.bin",StringComparison.OrdinalIgnoreCase);
    private static bool IsRecovery(string path) => Path.GetExtension(path).Equals(".bin",StringComparison.OrdinalIgnoreCase) &&
        path.Contains(Path.DirectorySeparatorChar + "backups" + Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    private static bool IsPolicy(string path) => path.Contains(Path.DirectorySeparatorChar + "policies" + Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) &&
        Path.GetExtension(path) is ".yaml" or ".yml";
    private byte[] ConvertBytes(string path, byte[] bytes)
    {
        var key = path + "|" + Convert.ToHexString(SHA256.HashData(bytes));
        if (converted.TryGetValue(key, out var cached)) return cached;
        byte[] result;
        if (IsEnvironment(path) && bytes.Length != 0)
        {
            var document = new ConfigurationDocument(path, DocumentRole.ProtectedEnvironment, bytes);
            var node = JsonNode.Parse(document.Draft);
            // Entries can contain secret values that happen to look like paths. Do not edit them.
            if (node is JsonObject env)
                foreach (var field in new[]{"PlainPath","PlaintextAcceptedPaths"})
                    if (env[field] is { } value) env[field] = Rewrite(value.DeepClone());
            var target = new ConfigurationDocument(map.Rewrite(path), DocumentRole.ProtectedEnvironment, null);
            result = target.EncodeText(node?.ToJsonString(SettingsJson.Options) ?? document.Draft);
        }
        else if (IsRecovery(path) && bytes.Length != 0) result = ConvertRecovery(path, bytes);
        else if (Path.GetExtension(path).Equals(".json",StringComparison.OrdinalIgnoreCase))
        {
            var original = Parse(bytes);
            if (path.Contains(Path.DirectorySeparatorChar+"operations"+Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                CheckOperation(original);
            var node = Rewrite(original.DeepClone());
            FixTrust(original, node);
            FixCheckpointHashes(original, node);
            result = Encoding.UTF8.GetBytes(node.ToJsonString(SettingsJson.Options));
        }
        else if (IsPolicy(path))
        {
            var text = Decode(bytes); var yaml = new YamlStream(); yaml.Load(new StringReader(text));
            var patches = new List<(int Start, int Length, string Text)>();
            void Visit(YamlNode node)
            {
                if (node is YamlScalarNode scalar && scalar.Value is { } value)
                {
                    var next = map.Rewrite(value);
                    if (next != value) patches.Add(((int)scalar.Start.Index, (int)(scalar.End.Index - scalar.Start.Index), JsonSerializer.Serialize(next)));
                }
                else if (node is YamlMappingNode obj) foreach (var entry in obj.Children) { Visit(entry.Key); Visit(entry.Value); }
                else if (node is YamlSequenceNode list) foreach (var item in list.Children) Visit(item);
            }
            foreach(var document in yaml.Documents) Visit(document.RootNode);
            // Patch scalar tokens only: generated policy headers, ordering and JSON-in-YAML
            // formatting are part of the approved policy's byte contract.
            foreach (var patch in patches.OrderByDescending(patch => patch.Start))
                text = text.Remove(patch.Start, patch.Length).Insert(patch.Start, patch.Text);
            result = patches.Count == 0 ? bytes : Encoding.UTF8.GetBytes(text);
        }
        else result = bytes;
        converted[key] = result;
        return result;
    }
    private byte[] ConvertRecovery(string path, byte[] bytes)
    {
        foreach (var (project, config) in identities)
        {
            var entropy = SHA256.HashData(Encoding.UTF8.GetBytes(project+"\0"+config.ToUpperInvariant()));
            byte[] plaintext;
            try { plaintext = ProtectedData.Unprotect(bytes, entropy, DataProtectionScope.CurrentUser); }
            catch (CryptographicException) { continue; }
            try
            {
                var package = JsonSerializer.Deserialize<RecoveryPackage>(plaintext) ?? throw new IOException("Некорректный пакет восстановления.");
                if (package.ProjectId != project || !package.ConfigurationPath.Equals(config,StringComparison.OrdinalIgnoreCase)) throw new IOException("Некорректная привязка восстановления.");
                var updated = package with { Files = package.Files.Select(entry => entry with {
                    Path = map.Rewrite(entry.Path),
                    Before = entry.Before is null ? null : ConvertRecoveryEntry(entry.Path,entry.Before),
                    Desired = ConvertRecoveryEntry(entry.Path,entry.Desired)
                }).ToArray() };
                var payload = JsonSerializer.SerializeToUtf8Bytes(updated);
                try { return ProtectedData.Protect(payload,entropy,DataProtectionScope.CurrentUser); }
                finally { CryptographicOperations.ZeroMemory(payload); }
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        if (Path.GetFileName(path).StartsWith("pending-",StringComparison.OrdinalIgnoreCase))
            throw new IOException("Не удалось определить проект незавершённого сохранения: " + path + ". Исходные данные сохранены.");
        // Archived packets from deleted/unavailable projects are kept byte-for-byte, never discarded.
        return bytes;
    }
    private byte[] ConvertRecoveryEntry(string path, byte[] bytes)
        => map.Rewrite(path) != path || files.Any(file => file.Source.Equals(path, StringComparison.OrdinalIgnoreCase))
            ? ConvertBytes(path, bytes) : bytes;

    private void FixTrust(JsonNode original, JsonNode node)
    {
        if (original is not JsonObject obj || node is not JsonObject next || obj["PolicyPath"] is not JsonValue value || !value.TryGetValue<string>(out var oldPath)) return;
        var policy = files.SingleOrDefault(f=>f.Source.Equals(oldPath,StringComparison.OrdinalIgnoreCase));
        if (policy is not null && obj["ContentHash"]?.GetValue<string>() == policy.SourceHash)
            next["ContentHash"] = Convert.ToHexString(SHA256.HashData(ConvertBytes(policy.Source,File.ReadAllBytes(policy.Backup))));
        // Permission values are themselves canonical JSON. Retain the canonical serializer.
        if (obj["Grants"] is JsonArray grants && next["Grants"] is JsonArray newGrants)
            for(var i=0;i<grants.Count;i++)
                if (grants[i] is JsonObject grant && newGrants[i] is JsonObject newGrant && grant["Value"] is JsonValue permission && permission.TryGetValue<string>(out var encoded))
                    newGrant["Value"] = Rewrite(JsonNode.Parse(encoded)!).ToJsonString();
    }
    private void FixCheckpointHashes(JsonNode original, JsonNode node)
    {
        if (original is JsonObject obj && node is JsonObject next)
        {
            if (obj["OriginalFileHashes"] is JsonObject hashes && next["OriginalFileHashes"] is JsonObject rewritten)
                foreach (var (oldPath, hash) in hashes)
                {
                    var file=files.SingleOrDefault(f=>f.Source.Equals(oldPath,StringComparison.OrdinalIgnoreCase));
                    if (file is not null && hash?.GetValue<string>() == file.SourceHash)
                        rewritten[map.Rewrite(oldPath)] = Convert.ToHexString(SHA256.HashData(ConvertBytes(file.Source,File.ReadAllBytes(file.Backup))));
                }
            foreach(var child in obj) if(child.Value is not null && next[child.Key] is { } target) FixCheckpointHashes(child.Value,target);
        }
        else if (original is JsonArray array && node is JsonArray targets)
            for(var i=0;i<array.Count;i++) if(array[i] is { } child && targets[i] is { } target) FixCheckpointHashes(child,target);
    }
    private JsonNode Rewrite(JsonNode node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text)) return JsonValue.Create(map.Rewrite(text))!;
        if (node is JsonObject obj)
        {
            foreach (var (key,child) in obj.ToArray())
            {
                // ProjectBindings keys are stable serialized identities, never reformat them.
                var nextKey = map.Rewrite(key);
                var nextValue = child is null ? null : Rewrite(child.DeepClone());
                if (nextKey != key) obj.Remove(key);
                obj[nextKey] = nextValue;
            }
        }
        else if (node is JsonArray array)
            for(var i=0;i<array.Count;i++) if(array[i] is { } child) array[i] = Rewrite(child.DeepClone());
        return node;
    }
    private static void CheckOperation(JsonNode node)
    {
        var operation = node.Deserialize<OperationRecord>() ?? throw new IOException("Повреждена запись операции.");
        if (!OperationRegistry.IsBlocking(operation)) return;
        // Uncertain operations can still own detached Docker processes; migration must not relocate their resources.
        throw new IOException("Перед переносом настроек проверьте и завершите незавершённую операцию v8-ci: " + operation.Id);
    }
    private static IEnumerable<string> StringValues(JsonNode? node)
    {
        if(node is JsonValue value && value.TryGetValue<string>(out var text))yield return text;
        else if(node is JsonObject obj) foreach(var child in obj)foreach(var textValue in StringValues(child.Value))yield return textValue;
        else if(node is JsonArray array)foreach(var child in array)foreach(var textValue in StringValues(child))yield return textValue;
    }
    private static JsonNode Parse(byte[] bytes) => JsonNode.Parse(Decode(bytes)) ?? throw new IOException("Пустой JSON настроек.");
    private static string Decode(byte[] bytes) => Encoding.UTF8.GetString(bytes).TrimStart('\ufeff');
}
