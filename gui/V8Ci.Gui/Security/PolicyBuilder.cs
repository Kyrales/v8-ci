using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Security;

public sealed record PolicyDraft(string Path, string Text, IReadOnlyList<string> Permissions, IReadOnlyList<string> TrustChanges)
{
    public IReadOnlyList<string> AllowedEnv { get; init; } = [];
    public IReadOnlyList<string> MountRoots { get; init; } = [];
    public IReadOnlyList<string> SharedLockRoots { get; init; } = [];
    public bool StagedEnabled { get; init; }
    public IReadOnlyList<string> Sources { get; init; } = [];
    public IReadOnlyList<string> ManualPermissions { get; init; } = [];
    internal string? FileHash { get; init; }
    public string ContentHash => FileHash ?? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Text)));
}

/// <summary>Permission requests derived from fields actually consumed by the CLI.
/// Building or saving this document never constitutes acceptance of those requests.</summary>
public sealed partial class PolicyBuilder(string? policiesRoot = null)
{
    public static string DefaultRoot => V8Ci.Gui.Storage.UserStorage.PathFor("security/policies");

    public PolicyDraft Build(ProjectIdentity project, DocumentSet documents, bool staged,
        IReadOnlyDictionary<string, string>? environment = null, PolicyExceptions? exceptions = null,
        ContinuationPolicySettings? continuation = null, string? profileName = null, IReadOnlySet<string>? preparedDirectories = null)
    {
        if (project != documents.Project) throw new ArgumentException("Настройки принадлежат другому проекту.");
        if (staged && continuation is null) throw new InvalidOperationException("Для продолжения CI задайте и проверьте корни состояния, инструменты и аренду процесса.");
        var document = documents.Get(documents.ConfigurationPath);
        if (!document.IsSyntaxValid || document.SchemaVersion != 2)
            throw new InvalidOperationException("Политика доступна для корректной конфигурации версии 2.");
        var root = FieldValidation.ToJson(document.YamlRoot) as JsonObject ?? throw new InvalidOperationException("Ожидается объект настроек.");
        var env = new SortedSet<string>(StringComparer.Ordinal);
        var mounts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var locks = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var provenance = new SortedSet<string>(StringComparer.Ordinal);
        var manual = new SortedSet<string>(StringComparer.Ordinal);
        var continuationPermissions = new List<string>();

        void Reference(JsonNode? node, string field)
        {
            var value = Text(node);
            if (value is null || !value.Contains("${", StringComparison.Ordinal)) return;
            var match = ReferencePattern().Match(value);
            if (!match.Success) throw new InvalidOperationException("Неверная ссылка на переменную: " + field);
            env.Add(match.Groups[1].Value); provenance.Add(field + " → " + match.Groups[1].Value);
        }
        void Fields(JsonObject? obj, string prefix, params string[] names)
        { if (obj is not null) foreach (var name in names) Reference(obj[name], prefix + "." + name); }
        void Names(JsonNode? node, string field)
        {
            if (node is not JsonArray names) return;
            foreach (var entry in names)
            {
                var name = Text(entry);
                if (name is null || !NamePattern().IsMatch(name)) throw new InvalidOperationException("Неверное имя переменной: " + field);
                env.Add(name); provenance.Add(field + " → " + name);
            }
        }
        string RequestedRoot(JsonNode? node, string field, bool interpolate = true)
        {
            if (!interpolate && Text(node)?.Contains("${", StringComparison.Ordinal) == true)
                throw new InvalidOperationException("CLI не подставляет переменные в путь монтирования: " + field);
            Reference(node, field);
            var value = Text(node) ?? throw new InvalidOperationException("Не указан путь: " + field);
            var match = ReferencePattern().Match(value);
            if (match.Success)
            {
                if (environment is null || !environment.TryGetValue(match.Groups[1].Value, out var resolved) || string.IsNullOrWhiteSpace(resolved))
                    throw new InvalidOperationException("Для пути нужна переменная: " + match.Groups[1].Value);
                value = resolved;
            }
            var path = System.IO.Path.GetFullPath(value, documents.ConfigurationRoot);
            if (!Directory.Exists(path) && !File.Exists(path) && preparedDirectories?.Contains(path) != true) throw new InvalidOperationException("Путь разрешения не существует: " + field);
            path = Directory.Exists(path)||File.Exists(path)?ProjectCatalog.FinalPath(path):path;
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (path.Equals(System.IO.Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase) ||
                path.Equals(profile, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Выберите конкретный каталог вместо корня диска или профиля: " + field);
            provenance.Add(field + " → " + path); return path;
        }
        string ExplicitRoot(string path, string field)
        {
            if (!System.IO.Path.IsPathFullyQualified(path)) throw new InvalidOperationException("Укажите абсолютный путь: " + field);
            return RequestedRoot(JsonValue.Create(path), field);
        }
        void Lock(JsonObject? obj, string prefix)
        {
            if (obj is null) return;
            Reference(obj["root"], prefix + ".root");
            if (Text(obj["mode"]) is null or "shared") locks.Add(RequestedRoot(obj["root"], prefix + ".root"));
        }
        void Executor(JsonObject? obj, string prefix)
        {
            if (obj is null) return;
            Names(obj["env"], prefix + ".env");
            if (Text(obj["type"]) != "docker") return;
            Reference(obj["image"], prefix + ".image");
            if (obj["extra_hosts"] is JsonObject hosts)
                foreach (var host in hosts) { Reference(JsonValue.Create(host.Key), prefix + ".extra_hosts.key"); Reference(host.Value, prefix + ".extra_hosts"); }
            if (obj["mounts"] is JsonArray list)
                foreach (var mount in list.OfType<JsonObject>()) mounts.Add(RequestedRoot(mount["source"], prefix + ".mounts.source", interpolate: false));
        }
        void Infobase(JsonObject? obj, string prefix)
        {
            if (obj is null) return;
            Fields(obj, prefix, "seed", "user", "password");
            if (Text(obj["type"]) != "server") return;
            Fields(obj, prefix, "server", "cluster_host");
            Fields(obj["dbms"] as JsonObject, prefix + ".dbms", "server", "user", "password");
            Fields(obj["cluster_auth"] as JsonObject, prefix + ".cluster_auth", "user", "password");
            Lock(obj["locks"] as JsonObject, prefix + ".locks");
        }
        void Command(JsonObject obj, string prefix)
        {
            Reference(obj["command"], prefix + ".command");
            if (obj["args"] is JsonArray args) foreach (var arg in args) Reference(arg, prefix + ".args");
            Names(obj["env"], prefix + ".env");
        }
        profileName ??= Text(root["default_profile"]);
        var profile = profileName is null ? null : (root["profiles"] as JsonObject)?[profileName] as JsonObject
            ?? throw new InvalidOperationException("Неизвестный профиль: " + profileName);
        // CLI profile sections replace their base sections; they are not merged field by field.
        var executor = profile?["executor"] as JsonObject ?? root["executor"] as JsonObject;
        var infobase = profile?["infobase"] as JsonObject ?? root["infobase"] as JsonObject;
        Executor(executor, profile?["executor"] is JsonObject ? "profiles." + profileName + ".executor" : "executor");
        Infobase(infobase, profile?["infobase"] is JsonObject ? "profiles." + profileName + ".infobase" : "infobase");
        var prepare = root["prepare"] as JsonObject;
        Fields(prepare?["migration"] as JsonObject, "prepare.migration", "close_epf");
        if (prepare?["after"] is JsonArray after) foreach (var cmd in after.OfType<JsonObject>()) Command(cmd, "prepare.after");
        var usedSteps = new HashSet<string>(StringComparer.Ordinal);
        if (root["pipelines"] is JsonObject pipelines)
            foreach (var pipeline in pipelines)
                if ((pipeline.Value is JsonObject expanded ? expanded["steps"] : pipeline.Value) is JsonArray steps) foreach (var step in steps)
                {
                    if (Text(step) is { } builtIn) usedSteps.Add(builtIn);
                    if (step is JsonObject cmd)
                    {
                        if (Text(cmd["step"]) is { } kind) usedSteps.Add(kind);
                        if (Text(cmd["step"]) == "exec" || cmd.ContainsKey("command")) Command(cmd, "pipelines." + pipeline.Key);
                    }
                }
        var allure = usedSteps.Contains("report.publish") ? root["report"]?["publish"]?["allure"] as JsonObject : null;
        Fields(allure, "report.publish.allure", "service_url", "project_id");
        if (allure?["auth"] is JsonObject auth && auth["enabled"] is JsonValue enabled &&
            enabled.TryGetValue<bool>(out var authEnabled) && authEnabled)
            Fields(auth, "report.publish.allure.auth", "username", "password");
        if (allure?["locks"] is JsonObject reportLocks && Text(reportLocks["root"]) != "${ALLURE_LOCK_ROOT}")
            Lock(reportLocks, "report.publish.allure.locks");
        if (usedSteps.Contains("release.publish"))
            foreach (var provider in new[] { "gitflic", "gitlab" })
                Fields(root["release"]?["publish"]?[provider] as JsonObject, "release.publish." + provider, "api_url", "project", "token", "registry_token");
        if (usedSteps.Contains("notify.send")) Fields(root["notify"]?["send"]?["telegram"] as JsonObject, "notify.send.telegram", "api_url", "chat_id", "token");
        if (usedSteps.Contains("sonar.scan") && root["sonar"] is JsonObject sonar)
        {
            var runnerPath = System.IO.Path.GetFullPath(Text(root["project"]) ?? "v8project.yaml", documents.ConfigurationRoot);
            mounts.Add(RequestedRoot(JsonValue.Create(System.IO.Path.GetDirectoryName(runnerPath)!), "sonar.project_root", interpolate: false));
            var tokenName = Text(sonar["token_env"]) ?? "SONAR_TOKEN";
            if (!NamePattern().IsMatch(tokenName)) throw new InvalidOperationException("Проверьте имя переменной токена SonarQube.");
            env.Add(tokenName); provenance.Add("sonar.token_env → " + tokenName);
            Fields(sonar, "sonar", "properties_file", "server_url");
            Fields(sonar["scanner"] as JsonObject, "sonar.scanner", "image", "context", "transport", "host_project_root", "timeout", "cache_volume");
        }
        if (exceptions is not null)
        {
            foreach (var name in exceptions.AllowedEnv)
            {
                if (!NamePattern().IsMatch(name)) throw new InvalidOperationException("Неверное имя ручного разрешения.");
                env.Add(name); manual.Add("Переменная: " + name);
            }
            foreach (var value in exceptions.MountRoots) { var path = ExplicitRoot(value, "Ручное монтирование"); mounts.Add(path); manual.Add("Монтирование: " + path); }
            foreach (var value in exceptions.SharedLockRoots) { var path = ExplicitRoot(value, "Ручная блокировка"); locks.Add(path); manual.Add("Общая блокировка: " + path); }
            foreach (var grant in exceptions.SonarMounts)
            {
                grant.Validate();
                manual.Add("SonarScanner: " + grant.Endpoint + " → " + grant.Root);
            }
        }
        static string List(string key, IEnumerable<string> values) => key + ": " + JsonSerializer.Serialize(values) + "\n";
        var text = ProfileHeader(profileName) + List("allowed_env", env) + List("mount_roots", mounts) + List("approved_shared_lock_roots", locks);
        var sonarMounts = exceptions?.SonarMounts ?? [];
        if (sonarMounts.Length > 0)
            text += "sonar_mounts: " + JsonSerializer.Serialize(sonarMounts.Select(grant => new { endpoint = grant.Endpoint, root = grant.Root })) + "\n";
        if (staged && continuation is { } options)
        {
            if (options.ManagedStateRoots.Count == 0 || options.CiExportRoots.Length == 0 || options.ToolPaths.Length == 0 ||
                string.IsNullOrWhiteSpace(options.RunnerInstanceId) || options.RunnerInstanceId.Length > 256 || options.RunnerInstanceId.Any(char.IsControl) ||
                options.MaxHandoffBytes is 0 or > 64 * 1024 * 1024 || options.MaxHandoffFiles is 0 or > 2048 ||
                options.MaxHandoffFileBytes is 0 or > 16 * 1024 * 1024 || options.MaxHandoffFileBytes > options.MaxHandoffBytes ||
                !LeasePattern().IsMatch(options.ProcessLease))
                throw new InvalidOperationException("Проверьте параметры продолжения CI и лимиты передачи.");
            var state = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in options.ManagedStateRoots)
            {
                if (string.IsNullOrEmpty(entry.Key) || entry.Key.Length > 128 || entry.Key.Any(char.IsControl)) throw new InvalidOperationException("Некорректный ID корня состояния.");
                var path = ExplicitRoot(entry.Value, "Корень состояния " + entry.Key);
                if (!Directory.Exists(path)&&preparedDirectories?.Contains(path)!=true) throw new InvalidOperationException("Корень состояния должен быть каталогом.");
                state.Add(entry.Key, path);
            }
            string DirectoryRoot(string path, string field)
            { var result = ExplicitRoot(path, field); if (!Directory.Exists(result)&&preparedDirectories?.Contains(result)!=true) throw new InvalidOperationException("Ожидается каталог: " + field); return result; }
            var export = options.CiExportRoots.Select(path => DirectoryRoot(path, "CI export")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var durable = DirectoryRoot(options.DurableLockRoot, "Блокировки продолжения");
            var tools = options.ToolPaths.Select(path =>
            {
                if (!System.IO.Path.IsPathFullyQualified(path) || !File.Exists(path) || !System.IO.Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Выберите существующий exe инструмента.");
                return DirectoryRoot(System.IO.Path.GetDirectoryName(ProjectCatalog.FinalPath(path))!, "Инструмент");
            }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            // The authoritative ownership/ACL and executable checks remain CLI staged preflight,
            // before any resource creation; path existence alone never marks readiness.
            var value = new { managed_state_roots = state, ci_export_roots = export, durable_lock_root = durable,
                runner_instance_id = options.RunnerInstanceId, process_lease = options.ProcessLease,
                max_handoff_bytes = options.MaxHandoffBytes, max_handoff_files = options.MaxHandoffFiles,
                max_handoff_file_bytes = options.MaxHandoffFileBytes, trusted_tool_roots = tools };
            text += "continuation: " + JsonSerializer.Serialize(value) + "\n";
            continuationPermissions.AddRange(state.Select(pair => "Состояние CI " + pair.Key + ": " + pair.Value));
            continuationPermissions.AddRange(export.Select(path => "Передача CI: " + path));
            continuationPermissions.Add("Блокировки продолжения: " + durable);
            continuationPermissions.AddRange(tools.Select(path => "Инструменты CI: " + path));
            continuationPermissions.Add("Экземпляр runner: " + options.RunnerInstanceId + "; аренда: " + options.ProcessLease);
            continuationPermissions.Add($"Лимиты передачи: {options.MaxHandoffBytes} байт, {options.MaxHandoffFiles} файлов, {options.MaxHandoffFileBytes} байт на файл");
        }
        var policyPath = DocumentPaths.Canonical(System.IO.Path.Combine(policiesRoot ?? DefaultRoot,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(project.Id))), "host-policy.yaml"));
        var permissions = env.Select(name => "Переменная: " + name).Concat(mounts.Select(path => "Монтирование: " + path))
            .Concat(locks.Select(path => "Общая блокировка: " + path)).Concat(sonarMounts.Select(grant => "SonarScanner: " + grant.Endpoint + " → " + grant.Root)).Concat(continuationPermissions).ToArray();
        return new(policyPath, text, permissions, permissions)
        { AllowedEnv = env.ToArray(), MountRoots = mounts.ToArray(), SharedLockRoots = locks.ToArray(), Sources = provenance.ToArray(),
          ManualPermissions = manual.ToArray(), StagedEnabled = staged };
    }

    internal static string ProfileHeader(string? name) => "# run profile: " + JsonSerializer.Serialize(name) + "\n";
    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    [GeneratedRegex(@"\A\$\{([A-Za-z_][A-Za-z0-9_]*)\}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReferencePattern();
    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
    [GeneratedRegex(@"\A[1-9][0-9]*(?:ms|s|m|h|d)\z", RegexOptions.CultureInvariant)]
    private static partial Regex LeasePattern();
}
