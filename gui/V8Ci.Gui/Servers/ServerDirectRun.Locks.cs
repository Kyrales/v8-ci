using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Servers;

internal sealed record SharedLockRequest(
    JsonObject LocksNode,
    string FieldPath,
    string TargetKind,
    string RawValue,
    string? ExpandedPath,
    string? EnvVarName,
    bool IsDeferredServerEnv);

internal sealed record LockCollectionResult(
    IReadOnlyList<(JsonObject Locks, string Identity)> LocalLocations,
    IReadOnlyList<SharedLockRequest> SharedRequests);

internal sealed partial class ServerDirectRun
{
    private const string SharedLockPathHint =
        "Укажите абсолютный серверный путь Linux, разрешённый в политике хоста, либо переключите locks.mode на local.";

    private static readonly Regex EnvVarReferencePattern = new(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled);
    private static readonly Regex SingleEnvVarPattern = new(@"\A\$\{([A-Za-z_][A-Za-z0-9_]*)\}\z", RegexOptions.Compiled);
    private static readonly Regex WindowsDrivePattern = new(@"\A[A-Za-z]:", RegexOptions.Compiled);

    private static string DirectStoragePermissions =>
        DockerRecipeTemplate.Render("storage-permissions.py",new Dictionary<string,string>(),false)+"\n"+"""
import pathlib
home=pathlib.Path(p['home'])
root=pathlib.Path(p['stateRoot'])
storage_root(root,create=True)
if home.parent != root:
 working_directory(home.parent,create=True)
working_directory(home,create=True)
"""+"\n";

    internal static LockCollectionResult CollectAndValidateLockRequests(
        JsonNode config,
        string directory,
        IReadOnlyDictionary<string, string> environment,
        IReadOnlySet<string>? serverEnvKeys = null,
        bool allowDeferredServerEnv = false)
    {
        var localLocations = new List<(JsonObject Locks, string Identity)>();
        var sharedRequests = new List<SharedLockRequest>();

        void Visit(JsonNode node, string currentPath)
        {
            if (node is JsonObject obj)
            {
                // Supply a local directory in the temporary SSH configuration, including for older CLIs.
                if (currentPath is "report.publish.allure" or "allure" &&
                    (!obj.ContainsKey("locks") || obj["locks"] is JsonObject previous &&
                        previous["root"]?.ToString() == "${ALLURE_LOCK_ROOT}"))
                {
                    var automatic = obj["locks"] as JsonObject ?? new JsonObject();
                    automatic["mode"] = "local";
                    automatic["root"] = "/allure";
                    obj["locks"] = automatic;
                }
                if (obj.TryGetPropertyValue("locks", out var locksNode))
                {
                    var fieldPath = string.IsNullOrEmpty(currentPath) ? "locks" : currentPath + ".locks";
                    if (locksNode is not JsonObject locks)
                        throw new IOException($"Некорректный блок блокировок «{fieldPath}»: ожидается объект с параметрами mode и root.");

                    var mode = ParseLockMode(locks, fieldPath);
                    if (!locks.TryGetPropertyValue("root", out var rootNode) ||
                        rootNode is not JsonValue rootValue ||
                        !rootValue.TryGetValue<string>(out var original))
                    {
                        throw new IOException($"Укажите строковый параметр «{fieldPath}.root» для каталога блокировок проекта.");
                    }

                    if (mode == "local")
                    {
                        var identity = ResolveLocalLockIdentity(original, directory, environment, serverEnvKeys, allowDeferredServerEnv);
                        localLocations.Add((locks, identity));
                    }
                    else
                    {
                        var targetKind = ResolveLockTargetKind(fieldPath);
                        sharedRequests.Add(ResolveSharedLockRequest(
                            locks, fieldPath, targetKind, original, environment, serverEnvKeys, allowDeferredServerEnv));
                    }
                }

                foreach (var pair in obj)
                {
                    if (pair.Key == "locks" || pair.Value is null) continue;
                    var childPath = string.IsNullOrEmpty(currentPath) ? pair.Key : currentPath + "." + pair.Key;
                    Visit(pair.Value, childPath);
                }
            }
            else if (node is JsonArray array)
            {
                for (var index = 0; index < array.Count; index++)
                {
                    if (array[index] is { } child)
                        Visit(child, $"{currentPath}[{index}]");
                }
            }
        }

        Visit(config, "");
        return new LockCollectionResult(localLocations, sharedRequests);
    }

    private static string ParseLockMode(JsonObject locks, string fieldPath)
    {
        if (!locks.TryGetPropertyValue("mode", out var modeNode) || modeNode is null)
            return "shared";
        if (modeNode is JsonValue modeValue &&
            modeValue.TryGetValue<string>(out var modeText) &&
            modeText is "shared" or "local")
        {
            return modeText;
        }
        throw new IOException($"Некорректный режим блокировок в «{fieldPath}.mode»: допустимы значения «shared» или «local».");
    }

    private static string ResolveLockTargetKind(string fieldPath)
    {
        if (fieldPath == "report.publish.allure.locks" || fieldPath.EndsWith(".allure.locks", StringComparison.Ordinal))
            return "allure";
        if (fieldPath == "infobase.locks" || fieldPath.EndsWith(".infobase.locks", StringComparison.Ordinal))
            return "database";
        return "other";
    }

    private static string ResolveLocalLockIdentity(
        string original,
        string directory,
        IReadOnlyDictionary<string, string> environment,
        IReadOnlySet<string>? serverEnvKeys,
        bool allowDeferredServerEnv)
    {
        var hasDeferredEnv = false;
        var expanded = EnvVarReferencePattern.Replace(original, match =>
        {
            var key = match.Groups[1].Value;
            if (environment.TryGetValue(key, out var value))
                return value;
            if (serverEnvKeys?.Contains(key) == true)
                throw new IOException($"Переменная каталога блокировок {key} задана только в серверном CI_ENV_FILE и не может использоваться для локального пути до упаковки.");
            if (allowDeferredServerEnv)
            {
                hasDeferredEnv = true;
                return "";
            }
            throw new IOException("Не задана переменная каталога блокировок: " + key);
        });
        if (hasDeferredEnv)
            return "";
        if (string.IsNullOrWhiteSpace(expanded) || expanded.Any(char.IsControl))
            throw new IOException("Укажите корректный каталог блокировок проекта.");
        return expanded.StartsWith('/') ? expanded.TrimEnd('/') :
            Path.GetFullPath(expanded, directory).Replace('\\', '/').TrimEnd('/').ToUpperInvariant();
    }

    private static SharedLockRequest ResolveSharedLockRequest(
        JsonObject locks,
        string fieldPath,
        string targetKind,
        string original,
        IReadOnlyDictionary<string, string> environment,
        IReadOnlySet<string>? serverEnvKeys,
        bool allowDeferredServerEnv)
    {
        if (original.Contains("${", StringComparison.Ordinal))
        {
            var match = SingleEnvVarPattern.Match(original);
            if (!match.Success)
            {
                throw new IOException(FormatSharedLockPathError(
                    fieldPath,
                    original,
                    "поддерживается только абсолютный путь Linux или одиночная ссылка ${VAR} без составных выражений."));
            }

            var envVarName = match.Groups[1].Value;
            if (environment.TryGetValue(envVarName, out var envValue))
            {
                var normalized = ValidateAndNormalizeSharedLinuxPath(envValue, fieldPath);
                locks["root"] = normalized;
                return new SharedLockRequest(locks, fieldPath, targetKind, original, normalized, envVarName, IsDeferredServerEnv: false);
            }

            if (allowDeferredServerEnv)
                return new SharedLockRequest(locks, fieldPath, targetKind, original, ExpandedPath: null, envVarName, IsDeferredServerEnv: true);

            if (serverEnvKeys?.Contains(envVarName) == true)
                return new SharedLockRequest(locks, fieldPath, targetKind, original, ExpandedPath: null, envVarName, IsDeferredServerEnv: false);

            throw new IOException("Не задана переменная каталога блокировок: " + envVarName);
        }

        var normalizedLiteral = ValidateAndNormalizeSharedLinuxPath(original, fieldPath);
        locks["root"] = normalizedLiteral;
        return new SharedLockRequest(locks, fieldPath, targetKind, original, normalizedLiteral, EnvVarName: null, IsDeferredServerEnv: false);
    }

    internal static string ValidateAndNormalizeSharedLinuxPath(string candidate, string fieldPath)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            throw new IOException(FormatSharedLockPathError(fieldPath, candidate, "путь не должен быть пустым."));
        if (candidate.Any(char.IsControl))
            throw new IOException(FormatSharedLockPathError(fieldPath, candidate, "путь содержит недопустимые управляющие символы."));
        if (candidate.Contains('\\', StringComparison.Ordinal) || WindowsDrivePattern.IsMatch(candidate))
            throw new IOException(FormatSharedLockPathError(fieldPath, candidate, "путь Windows не может использоваться для общей серверной блокировки Linux."));
        if (!candidate.StartsWith('/'))
            throw new IOException(FormatSharedLockPathError(fieldPath, candidate, "относительный путь не допускается."));

        var normalized = candidate.TrimEnd('/');
        if (normalized.Length == 0)
            throw new IOException(FormatSharedLockPathError(fieldPath, candidate, "корневой каталог «/» не допускается."));
        if (normalized.Split('/').Contains("..", StringComparer.Ordinal))
            throw new IOException(FormatSharedLockPathError(fieldPath, candidate, "сегменты «..» не допускаются."));

        return normalized;
    }

    private static string FormatSharedLockPathError(string fieldPath, string path, string reason)
        => $"Некорректный общий путь блокировок в «{fieldPath}.root» («{path}»): {reason} {SharedLockPathHint}";

    private async Task<string[]> AllocateLocalLockRootsAsync(
        IReadOnlyList<(JsonObject Locks, string Identity)> localLocations,
        CancellationToken ct)
    {
        if (localLocations.Count == 0)
            return [];

        var home = DirectStateRoot + "/locks/direct";
        var allocation = await ssh.RunAsync(
            "python3 -",
            ct,
            PythonParameters(new
            {
                stateRoot = DirectStateRoot,
                home,
                legacyHome = DirectStateRoot + "/direct-locks",
                identities = localLocations.Select(value => value.Identity).Distinct().ToArray()
            }) + DirectStoragePermissions + AllocateDirectory + "\n" + AllocateLockDirectories);
        if (allocation.ExitCode != 0)
            throw new IOException("Не удалось подготовить локальные каталоги блокировок. " + allocation.Error);

        var mapped = JsonSerializer.Deserialize<Dictionary<string, string>>(allocation.Output)!;
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (locks, identity) in localLocations)
        {
            var remote = mapped[identity];
            locks["root"] = remote;
            roots.Add(remote);
        }
        return roots.Order(StringComparer.Ordinal).ToArray();
    }

    internal const string AllocateLockDirectories="""
import hashlib
result={}
# Check the complete batch before allocating anything; old workers may open these paths later.
for identity in p['identities']:
 legacy=pathlib.Path(p['legacyHome'])/hashlib.sha256(identity.encode('utf-8')).hexdigest()
 if legacy.exists() or legacy.is_symlink(): raise RuntimeError('legacy direct locks require migration; finish operations and migrate server locks')
for identity in p['identities']:
 name=pathlib.PurePosixPath(identity).name.lower()
 result[identity]=str(allocate(pathlib.Path(p['home']),name,identity,'.resource.json'))
print(json.dumps(result))
""";

}
