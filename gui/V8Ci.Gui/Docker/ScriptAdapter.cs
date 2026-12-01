using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using System.IO;
using System.Text;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed partial class ScriptAdapter
{
    public async Task<ScriptReview> ReviewAsync(ProjectIdentity project,string scriptPath,CancellationToken ct)
    {
        var path=RegularFile(project,scriptPath);var bytes=await ReadSmallAsync(path,ct);
        return new(path,Convert.ToHexString(SHA256.HashData(bytes)),new UTF8Encoding(false,true).GetString(bytes).TrimStart('\uFEFF'));
    }
    internal static void ValidateControlledBuildArguments(IReadOnlyDictionary<string,string>? arguments)
    {
        if (arguments is null) return;
        var allowed = new HashSet<string>(["DOCKER_REGISTRY_URL", "CI_PROJECT_NAME", "CI_IMAGE_NAME", "ONEC_VERSION", "EDT_VERSION", "V8_RUNNER_REPOSITORY", "V8_RUNNER_REV", "SERVER_MODE_1C", "BUILD_DATE"], StringComparer.Ordinal);
        foreach (var (name, value) in arguments)
        {
            if (!allowed.Contains(name) || value.Length is 0 or > 4096 || value.Any(char.IsControl)) throw new InvalidOperationException("Недопустимый параметр Docker build: " + name);
            var valid = name switch
            {
                "DOCKER_REGISTRY_URL" => Matches(value, @"[a-z0-9][a-z0-9.-]*(?::[0-9]{1,5})?(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*"),
                "ONEC_VERSION" or "EDT_VERSION" => Matches(value, @"[0-9]+(?:\.[0-9]+)*"),
                "CI_PROJECT_NAME" => Matches(value, @"[A-Za-z0-9][A-Za-z0-9._-]*"),
                "CI_IMAGE_NAME" => Matches(value, @"[a-z0-9]+(?:[._-][a-z0-9]+)*"),
                "V8_RUNNER_REV" => Matches(value, @"[A-Za-z0-9][A-Za-z0-9._/-]*") && !value.Contains("..", StringComparison.Ordinal),
                "V8_RUNNER_REPOSITORY" => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 && Matches(uri.AbsolutePath, @"/[A-Za-z0-9._/-]+") && !uri.AbsolutePath.Contains("..", StringComparison.Ordinal),
                "SERVER_MODE_1C" => value is "true" or "false",
                "BUILD_DATE" => DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out _),
                _ => false
            };
            if (!valid) throw new InvalidOperationException("Проверьте параметр Docker build: " + name);
        }
    }
    public async Task<ControlledScriptPreparation> PrepareControlledLaunchAsync(ProjectIdentity project, CancellationToken ct)
    {
        if (ProjectCatalog.Resolve(project.RepositoryPath).Id != project.Id) throw new IOException("Выбранный проект изменился.");
        var executable = FindPowerShell();
        RequireGitBash();
        var root = CreatePrivateDirectory();
        var path = Path.Combine(root, "onec-images-adapter.ps1");
        try
        {
            using var resource = typeof(ScriptAdapter).Assembly.GetManifestResourceStream("V8Ci.Gui.Assets.Docker.onec-images-adapter.ps1") ?? throw new IOException("Не найден встроенный адаптер.");
            using var reader = new StreamReader(resource, new UTF8Encoding(false, true));
            await File.WriteAllTextAsync(path, (await reader.ReadToEndAsync(ct)).Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false), ct);
            return new(new(executable, path), root);
        }
        catch { if (File.Exists(path)) File.Delete(path); Directory.Delete(root); throw; }
    }
    private static string CreatePrivateDirectory()
    {
        var root = Path.Combine(V8Ci.Gui.Storage.UserStorage.TemporaryRoot, "v8-ci-script-" + Guid.NewGuid().ToString("N"));
        var security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(root).Create(security); return root;
    }
    public async Task<ScriptPreparation> PrepareAsync(ProjectIdentity project, string scriptPath, DockerBuildSettings settings, CancellationToken ct)
    {
        var parameterOverrides=settings.BuildParameters?.ToDictionary(pair=>pair.Key,pair=>pair.Value,StringComparer.Ordinal);
        var parameterSecrets=settings.BuildSensitiveValues.ToArray();
        if (ProjectCatalog.Resolve(project.RepositoryPath).Id != project.Id) throw new IOException("Выбранный проект изменился.");
        var script = RegularFile(project, scriptPath);
        var envPath = settings.BuildEnvironmentPath.Length == 0 ? null : RegularFile(project, settings.BuildEnvironmentPath);
        var scriptBytes = await ReadSmallAsync(script, ct);
        var hash = Convert.ToHexString(SHA256.HashData(scriptBytes));
        if (settings.ScriptTrustHash != hash) throw new InvalidOperationException("Подтвердите доверие к выбранному скрипту и его текущей версии.");
        var envBytes = envPath is null ? [] : await ReadSmallAsync(envPath, ct);
        var text = new UTF8Encoding(false, true).GetString(envBytes).TrimStart('\uFEFF');
        var document = EnvDocument.Parse(text);
        if (!document.IsValid || document.Entries.Any(entry => entry.Kind is EnvValueKind.SecretReference or EnvValueKind.Unset))
            throw new InvalidOperationException("Исправьте файл параметров сборки.");
        var cwd = Path.GetFullPath(settings.ScriptWorkingDirectory.Length == 0 ? Path.GetDirectoryName(script)! : settings.ScriptWorkingDirectory, project.RepositoryPath);
        if (!Directory.Exists(cwd) || !ProjectCatalog.FinalPath(cwd).Equals(cwd, StringComparison.OrdinalIgnoreCase)) throw new IOException("Проверьте рабочий каталог скрипта.");
        var selectedInputs = document.Entries.ToDictionary(entry => entry.Name, entry => document[entry.Name] ?? "", StringComparer.Ordinal);
        if(parameterOverrides is { } overrides)
            foreach(var pair in overrides) selectedInputs[pair.Key]=pair.Value;
        var inputs = ValidateLegacyInputs(selectedInputs, Path.GetDirectoryName(script)!);
        inputs = new ReadOnlyDictionary<string,string>(new Dictionary<string,string>(inputs, StringComparer.Ordinal)
        {
            ["NO_CACHE"] = settings.NoCache ? "true" : "false",
            ["REBUILD_ONEC_PLATFORM"] = settings.RebuildOnecPlatform ? "true" : "false",
            ["REBUILD_EDT"] = settings.RebuildEdt ? "true" : "false"
        });
        if (settings.Context.Length is 0 or > 256 || settings.Context.Any(char.IsControl)) throw new InvalidOperationException("Выберите Docker context.");
        var executable = settings.ScriptExecutable is "" or "pwsh" or "pwsh.exe" ? FindPowerShell() : RegularFile(project, settings.ScriptExecutable);
        RequirePowerShellSeven(executable);RequireGitBash();
        var root = CreatePrivateDirectory();
        try
        {
            var operationEnv = Path.Combine(root, "operation.env");
            var tagOutput = Path.Combine(root, "image-tag.txt");
            var envText = string.Concat(inputs.Select(pair => pair.Key + "=" + BashLiteral(pair.Value) + "\n")) +
                "CI_IMAGE_TAG_OUTPUT_FILE=" + BashLiteral(tagOutput.Replace('\\', '/')) + "\n";
            await File.WriteAllTextAsync(operationEnv, envText, new UTF8Encoding(false), ct);
            var inherited = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(pair => (string)pair.Key, pair => (string)pair.Value!, StringComparer.OrdinalIgnoreCase);
            var environment = DockerRuntime.CreateHostEnvironment(inherited);
            environment["DOCKER_CONTEXT"] = settings.Context; environment["PUSH_IMAGE"] = "false"; environment["DOCKER_SYSTEM_PRUNE"] = "false";
            var hashes = new Dictionary<string, string?> { [script] = hash,
                [operationEnv] = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(operationEnv, ct))) };
            if(envPath is not null) hashes[envPath]=Convert.ToHexString(SHA256.HashData(envBytes));
            var sensitive = inputs.Where(pair=>pair.Key is "ServerUser1C" or "ServerPassword1C" or "ONEC_USERNAME" or "ONEC_PASSWORD" or "DOCKER_LOGIN" or "DOCKER_PASSWORD").Select(pair=>pair.Value).Concat(parameterSecrets).Where(value=>value.Length!=0).Distinct(StringComparer.Ordinal).ToArray();
            var snapshot = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.DockerBuild, executable,
                ["-NoProfile", "-NonInteractive", "-File", script, "-EnvFile", operationEnv], cwd, environment,
                hashes.Keys.ToArray(), sensitive, hashes);
            var reference = inputs["DOCKER_REGISTRY_URL"]+"/"+inputs["CI_IMAGE_NAME"]+":"+inputs["ONEC_VERSION"]+"_"+inputs["EDT_VERSION"]+inputs.GetValueOrDefault("CI_SUFFIX","")+
                (inputs.GetValueOrDefault("ServerMode1C", "false")=="true" ? "_dt" : "");
            return new(snapshot, root, operationEnv, tagOutput,reference);
        }
        catch { foreach (var file in Directory.EnumerateFiles(root)) File.Delete(file); Directory.Delete(root); throw; }
    }

    internal static string FindPowerShell()
    {
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        RequirePowerShellSeven(file);
        return file;
    }
    private static void RequirePowerShellSeven(string path)
    {
        if(!File.Exists(path) || !Path.GetFileName(path).Equals("pwsh.exe",StringComparison.OrdinalIgnoreCase) || System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductMajorPart!=7)
            throw new ScriptPrerequisiteException("Установите PowerShell 7 или выберите его pwsh.exe.");
    }
    private static void RequireGitBash()
    {
        var candidates=new[]{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Git","bin","bash.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","Git","bin","bash.exe")};
        if(!candidates.Any(File.Exists))throw new ScriptPrerequisiteException("Установите Git for Windows с Git Bash.");
    }
    private static string RegularFile(ProjectIdentity project, string value)
    {
        if (value.Length == 0 || value.Any(char.IsControl)) throw new IOException("Выберите файл скрипта или параметров.");
        var path = Path.GetFullPath(value, project.RepositoryPath);
        if (!File.Exists(path)) throw new IOException("Файл не найден.");
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Путь проходит через ссылку или junction.");
        if (!ProjectCatalog.FinalPath(path).Equals(path, StringComparison.OrdinalIgnoreCase)) throw new IOException("Файл изменился.");
        return path;
    }
    private static async Task<byte[]> ReadSmallAsync(string path, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        if (stream.Length > 1024 * 1024) throw new IOException("Файл скрипта или параметров слишком большой.");
        var bytes = new byte[checked((int)stream.Length)]; await stream.ReadExactlyAsync(bytes, ct); return bytes;
    }
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "ONEC_VERSION", "EDT_VERSION", "DOCKER_REGISTRY_URL", "CI_PROJECT_NAME", "CI_IMAGE_NAME",
        "CI_SUFFIX", "V8_RUNNER_REV", "BASE_IB_PATH", "ServerMode1C", "NO_CACHE",
        "REBUILD_ONEC_PLATFORM", "REBUILD_EDT", "PUSH_IMAGE", "DOCKER_SYSTEM_PRUNE",
        "ServerUser1C", "ServerPassword1C", "ONEC_USERNAME", "ONEC_PASSWORD", "DOCKER_LOGIN", "DOCKER_PASSWORD", "ONEC_DESIGNER_PATH", "DOCKER_AUTH_REGISTRY_URL", "V8_RUNNER_REPOSITORY"
    };
    internal static bool IsKnownLegacyParameter(string name)=>Allowed.Contains(name);
    internal static bool IsLegacyCredential(string name)=>name is "ServerUser1C" or "ServerPassword1C" or "ONEC_USERNAME" or "ONEC_PASSWORD" or "DOCKER_LOGIN" or "DOCKER_PASSWORD";
    internal static bool ValidLegacyParameter(string name,string value)=>Allowed.Contains(name) && value.Length<=4096 && (name switch
    {
        "ONEC_VERSION" or "EDT_VERSION" => Matches(value,@"[0-9]+(?:\.[0-9]+)*"),
        "DOCKER_REGISTRY_URL" => Matches(value,@"[a-z0-9][a-z0-9.-]*(?::[0-9]{1,5})?(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*"),
        "CI_PROJECT_NAME" => Matches(value,@"[A-Za-z0-9][A-Za-z0-9._-]*"),
        "CI_IMAGE_NAME" => Matches(value,@"[a-z0-9]+(?:[._-][a-z0-9]+)*"),
        "CI_SUFFIX" => Matches(value,@"[A-Za-z0-9._-]*"),
        "V8_RUNNER_REV" => Matches(value,@"[A-Za-z0-9][A-Za-z0-9._/-]*") && !value.Contains("..",StringComparison.Ordinal),
        "BASE_IB_PATH" => value.Length!=0 && !value.Any(char.IsControl),
        "ONEC_DESIGNER_PATH" => !value.Any(char.IsControl),
        "ServerUser1C" or "ServerPassword1C" or "ONEC_USERNAME" or "ONEC_PASSWORD" or "DOCKER_LOGIN" or "DOCKER_PASSWORD" => !value.Contains('\0'),
        "DOCKER_AUTH_REGISTRY_URL" => Matches(value,@"[a-z0-9][a-z0-9.-]*(?::[0-9]{1,5})?"),
        "V8_RUNNER_REPOSITORY" => Uri.TryCreate(value,UriKind.Absolute,out var repository) && repository.Scheme=="https" && repository.UserInfo.Length==0 && repository.Query.Length==0 && repository.Fragment.Length==0,
        _ => value is "true" or "false"
    });

    public static IReadOnlyDictionary<string, string> ValidateLegacyInputs(IReadOnlyDictionary<string, string> inputs, string scriptDirectory)
    {
        if (scriptDirectory.Length == 0 || scriptDirectory.Contains('\'') || scriptDirectory.Any(char.IsControl))
            throw new InvalidOperationException("Каталог скрипта содержит символы, несовместимые с eval. Выберите адаптированный рецепт.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in inputs)
        {
            if (!Allowed.Contains(name)) throw new InvalidOperationException("Неизвестный параметр сборки: " + name);
            if (!ValidLegacyParameter(name,value)) throw new InvalidOperationException("Проверьте параметр сборки: " + name);
            result[name] = value;
        }
        foreach (var required in new[] { "ONEC_VERSION", "EDT_VERSION", "DOCKER_REGISTRY_URL", "CI_PROJECT_NAME", "CI_IMAGE_NAME", "BASE_IB_PATH" })
            if (!result.ContainsKey(required)) throw new InvalidOperationException("Задайте параметр сборки: " + required);
        result["PUSH_IMAGE"] = "false";
        result["DOCKER_SYSTEM_PRUNE"] = "false";
        return new ReadOnlyDictionary<string, string>(result);
    }

    private static bool Matches(string value, string pattern) => Regex.IsMatch(value, "\\A(?:" + pattern + ")\\z", RegexOptions.CultureInvariant);

    public static string BashLiteral(string value)
    {
        if (value.Contains('\0')) throw new InvalidOperationException("Параметр содержит нулевой символ.");
        return "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    }
}

public sealed record ScriptReview(string Path,string Hash,string Text);
public sealed class ScriptPrerequisiteException(string message):IOException(message);

public sealed record ScriptBuildLaunch(string Executable, string ScriptPath);
public sealed class ControlledScriptPreparation(ScriptBuildLaunch launch, string ownedRoot) : IDisposable
{
    public ScriptBuildLaunch Launch { get; } = launch;
    public void Dispose()
    {
        if (!Directory.Exists(ownedRoot)) return;
        if (!ProjectCatalog.FinalPath(ownedRoot).Equals(ownedRoot, StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(ownedRoot) & FileAttributes.ReparsePoint) != 0 || !Path.GetDirectoryName(Launch.ScriptPath)!.Equals(ownedRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Каталог адаптера изменился.");
        if (File.Exists(Launch.ScriptPath))
        {
            if ((File.GetAttributes(Launch.ScriptPath) & FileAttributes.ReparsePoint) != 0) throw new IOException("Файл адаптера изменился.");
            File.Delete(Launch.ScriptPath);
        }
        if (!Directory.EnumerateFileSystemEntries(ownedRoot).Any()) Directory.Delete(ownedRoot);
    }
}

public sealed class ScriptPreparation(OperationSnapshot snapshot, string ownedRoot, string environmentPath, string tagOutputPath,string expectedReference) : IDisposable
{
    public OperationSnapshot Snapshot { get; } = snapshot;
    public string EnvironmentPath { get; } = environmentPath;
    public string TagOutputPath { get; } = tagOutputPath;
    public bool CanApplyImage => false;
    public string ExpectedReference { get; }=expectedReference;
    private bool disposed;
    public void Dispose()
    {
        if (disposed) return;
        if (!Directory.Exists(ownedRoot)) { disposed = true; return; }
        if (!ProjectCatalog.FinalPath(ownedRoot).Equals(ownedRoot, StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(ownedRoot) & FileAttributes.ReparsePoint) != 0) throw new IOException("Каталог операции изменился.");
        // Only our named outputs are removed. Never recursively remove arbitrary script output.
        foreach (var path in new[] { EnvironmentPath, TagOutputPath })
            if (File.Exists(path))
            {
                if (!ProjectCatalog.FinalPath(path).Equals(path, StringComparison.OrdinalIgnoreCase) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Файл операции изменился.");
                File.Delete(path);
            }
        if (!Directory.EnumerateFileSystemEntries(ownedRoot).Any()) Directory.Delete(ownedRoot);
        disposed = true;
    }
}
