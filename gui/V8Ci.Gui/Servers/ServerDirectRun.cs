using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using YamlDotNet.RepresentationModel;

namespace V8Ci.Gui.Servers;

internal sealed record DirectRunRequest(string ProjectRoot, string ConfigurationPath, string Pipeline, string Profile,
    IReadOnlyList<string>? OnlyStages, IReadOnlyDictionary<string,string> Environment, string ImageReference)
{
    public string? ExpectedImageId { get; init; }
    public LocalProjectKey? ProjectKey { get; init; }
    public string? ExpectedConfigurationHash { get; init; }
    public Func<string?>? ResolveAllureProjectIdFallback { get; init; }
}
internal sealed class DirectStageSelectionException(string message, bool configurationChanged = false) : IOException(message)
{
    public bool ConfigurationChanged { get; } = configurationChanged;
}
internal sealed record DirectRunSubmission(string Id, string Root, string ConfigurationPath, string Pipeline, string Profile)
{
    public string? ImageReference { get; init; }
    public string? ImageId { get; init; }
    public DirectHistorySummary? Summary { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string RunIdLabel => Summary?.RunId ?? Id;
    [System.Text.Json.Serialization.JsonIgnore] public string ResultsPath => Summary?.RunRoot ?? "Не определён";
    [System.Text.Json.Serialization.JsonIgnore] public string ImageLabel => ImageReference ?? Summary?.ExecutionImage ?? ImageId ?? "Не зафиксирован";
    [System.Text.Json.Serialization.JsonIgnore] public string StartedLabel => Summary?.StartedUnixMs is >=0 and <=253402300799999
        ? DateTimeOffset.FromUnixTimeMilliseconds(Summary.StartedUnixMs.Value).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") : SubmittedAtLocal.ToString("dd.MM.yyyy HH:mm:ss");
    [System.Text.Json.Serialization.JsonIgnore] public string DurationLabel => Summary?.DurationMs is >=0 and <=315537897599999
        ? TimeSpan.FromMilliseconds(Summary.DurationMs.Value).ToString(@"hh\:mm\:ss") : "Нет данных";
    [System.Text.Json.Serialization.JsonIgnore] public string ArtifactsSizeLabel => Summary?.ArtifactsBytes is >=0 ? $"{Summary.ArtifactsBytes.Value/1_000_000m:N2} МБ" : "Нет данных";
    [System.Text.Json.Serialization.JsonIgnore] public string StatusLabel => Summary?.Phase == "terminal" ? Summary.Terminal switch
        { "success"=>"Успешно", "test"=>"Тесты не пройдены", "config" or "infra"=>"Ошибка", "cancelled"=>"Отменено", _=>"Неизвестно" } :
        Summary?.Phase is "running" or "cleanup-pending" or "terminalizing" ? "В работе" : "Неизвестно";    public int Version { get; init; } = 1;
    public long SubmittedUnixMs { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public string PolicyPath { get; init; } = "";
    public string? Branch { get; init; }
    public string? Commit { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string BranchDisplay => Branch ?? (Commit is { Length: > 0 } commit ? "Без ветки · " + commit[..Math.Min(8, commit.Length)] : "Ветка не сохранена");
    [System.Text.Json.Serialization.JsonIgnore]
    public string CommitDisplay => Commit is {Length:>0} commit ? commit[..Math.Min(8,commit.Length)] : "—";
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset SubmittedAtLocal => SubmittedUnixMs is >= 0 and <= 253402300799999
        ? DateTimeOffset.FromUnixTimeMilliseconds(SubmittedUnixMs).ToLocalTime() : DateTimeOffset.MinValue;
}
internal sealed record DirectHistorySummary(string? Phase,string? Terminal,long? StartedUnixMs,long? DurationMs,long? ArtifactsBytes,string? RunId,string? RunRoot,string? ExecutionImage);
internal sealed record DirectRunObservation(DirectRunSubmission Submission, RemoteRun? Run, string Console, int? ExitCode, bool Active);

internal sealed partial class ServerDirectRun(IServerSsh transport, ServerProfile profile, string localProjectId)
{
    private readonly IServerSsh ssh = ServerStorageSsh.Protect(transport);
    private string ProjectIdentity => Path.GetFullPath(localProjectId).TrimEnd('\\','/').ToUpperInvariant();
    private string DirectStateRoot => ServerSsh.ValidateAbsolutePath(profile.StateRoot).TrimEnd('/');
    private string DirectHome => DirectStateRoot + "/direct";
    internal string ProjectRoot => DirectHome + "/" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ProjectIdentity)));

    private static string RunnerReference(JsonObject config, JsonObject? selected)
        => (selected?["project"] ?? config["project"])?.GetValue<string>() ?? "v8project.yaml";

    internal static bool? RequiresEdt(string configurationPath, string? profileName)
    {
        try
        {
        var config = ParseConfiguration(File.ReadAllText(configurationPath));
        var selected = profileName is null ? null : config["profiles"]?[profileName] as JsonObject;
        var runner = RunnerReference(config, selected);
        if (runner.Contains("${", StringComparison.Ordinal)) return null;
        return RunnerSourceRequirements.NeedsEdt(ParseConfiguration(File.ReadAllText(
            Path.GetFullPath(runner, Path.GetDirectoryName(configurationPath)!))));
        }
        catch (YamlDotNet.Core.YamlException error)
        {
            throw new IOException("Проверьте синтаксис настроек runner.", error);
        }
    }

    internal async Task<DirectRunSubmission> StartAsync(DirectRunRequest request, CancellationToken ct,
        IProgress<RemoteImageTransferProgress>? progress=null, bool ensureAutoCleanup=false,
        Func<SharedLockRepairPlan, CancellationToken, Task<SharedLockRepairApproval>>? confirmSharedLockRepair = null)
    {
        progress?.Report(new("Подготовка проекта для SSH-запуска…",0,0));
        var ciEnvFile = ValidateCiEnvFilePath(request.Environment);
        var id = Guid.NewGuid().ToString("D");
        var local = Path.GetFullPath(request.ProjectRoot);
        var config = Path.GetFullPath(request.ConfigurationPath, local);
        var relative = Relative(local, config);
        var git = await CaptureGitAsync(local, ct);
        var (configuration, hash) = await ReadDirectConfigurationAsync(config, ct);
        if (request.ExpectedConfigurationHash is { } expectedConfig && expectedConfig != hash)
            throw new DirectStageSelectionException("Конфигурация изменилась. Выключите и снова включите выбор этапов.", configurationChanged: true);
        if (request.OnlyStages is { } stageIds && stageIds.Count == 0)
            throw new DirectStageSelectionException("Выберите хотя бы один этап.");
        var effective = ProjectConfiguration(configuration, request.Pipeline, request.Profile, request.ImageReference);
        request = request with { Profile = effective["default_profile"]!.GetValue<string>() };
        var selected = (JsonObject)effective["profiles"]![request.Profile]!;
        var selectedPipeline = effective["pipelines"]![request.Pipeline];
        var steps = SelectedPipelineSteps.Read(selectedPipeline, request.OnlyStages).Select(step => step.Kind).ToHashSet(StringComparer.Ordinal);
        foreach(var (section,stage) in new[]{("release","release.publish"),("report","report.publish"),("notify","notify.send"),("sonar","sonar.scan")})
            if (!steps.Contains(stage)) effective.Remove(section);
        var configDirectory = Path.GetDirectoryName(config)!;
        LockCollectionResult lockRequests;
        if (ciEnvFile is null)
        {
            lockRequests = CollectAndValidateLockRequests(effective, configDirectory, request.Environment, serverEnvKeys: null, allowDeferredServerEnv: false);
        }
        else
        {
            CollectAndValidateLockRequests(effective.DeepClone(), configDirectory, request.Environment, serverEnvKeys: null, allowDeferredServerEnv: true);
            lockRequests = null!;
        }
        if (request.OnlyStages is not null)
            await CheckStageSelectionSupportAsync(ct);
        var rawRunnerValue = RunnerReference(effective, selected);
        var hasDynamicRunnerPath = rawRunnerValue.Contains("${", StringComparison.Ordinal);
        string runnerPath = "";
        JsonObject runnerConfig = null!;
        string[] requiredDirectories = [];
        if (!hasDynamicRunnerPath)
            (runnerPath, runnerConfig, requiredDirectories) = await LoadAndValidateRunnerAsync(local, config, rawRunnerValue, request.Environment, null, ct);
        var serverEnvKeys = ciEnvFile is null ? new HashSet<string>(StringComparer.Ordinal) : await InspectEnvFileAsync(ciEnvFile, ct);
        if (hasDynamicRunnerPath)
            (runnerPath, runnerConfig, requiredDirectories) = await LoadAndValidateRunnerAsync(local, config, rawRunnerValue, request.Environment, serverEnvKeys, ct);
        if (ciEnvFile is not null)
            lockRequests = CollectAndValidateLockRequests(effective, configDirectory, request.Environment, serverEnvKeys, allowDeferredServerEnv: false);
        string? fallbackAllureProjectId = null;
        if (steps.Contains("report.publish") &&
            string.IsNullOrWhiteSpace(request.Environment.GetValueOrDefault("ALLURE_PROJECT_ID")) &&
            !serverEnvKeys.Contains("ALLURE_PROJECT_ID"))
        {
            fallbackAllureProjectId = request.ResolveAllureProjectIdFallback?.Invoke();
        }
        string[] approvedSharedLockRoots = [];
        if (lockRequests.SharedRequests.Count > 0)
        {
            var preflight = await InspectSharedLocksAsync(lockRequests.SharedRequests, ciEnvFile, request.Environment, ct);
            if (preflight.Status == SharedLockStatus.Blocked)
                throw new IOException("Запуск с общими серверными блокировками заблокирован: " +
                    FormatSharedLockFailureDetails(preflight.Diagnostics, "не удалось подтвердить общие каталоги блокировок."));
            if (preflight.Status == SharedLockStatus.Fixable)
            {
                if (confirmSharedLockRepair is null)
                    throw new IOException("Требуется подтверждение настройки общих серверных блокировок на сервере: " +
                        FormatSharedLockFailureDetails(preflight.Diagnostics, "подтвердите настройку политики и каталогов блокировок."));
                var approval = await confirmSharedLockRepair(preflight.RepairPlan!, ct);
                if (!approval.Approved)
                    throw new OperationCanceledException("Настройка общих блокировок отменена; сервер не изменён.");
                preflight = await ApplySharedLockRepairAsync(preflight.RepairPlan!, approval, lockRequests.SharedRequests, ciEnvFile, request.Environment, ct);
            }
            approvedSharedLockRoots = preflight.ConfirmedApprovedRoots;
        }
        if (ensureAutoCleanup)
        {
            var cleanup = await new ServerAutoClean(ssh, profile).InspectAsync(ct);
            if (cleanup is { Enabled: true, Active: true } && int.TryParse(cleanup.RetentionDaysDisplay, out var days))
                await ServerDirectCleanup.EnsureAsync(ssh, profile, days, ct);
        }
        var scannerIdentity = effective["sonar"] is JsonObject sonar &&
            string.IsNullOrWhiteSpace(sonar["scanner"]?["image"]?.GetValue<string>())
            ? await PrepareScannerAsync(sonar, ct) : null;
        var localLockRoots=await AllocateLocalLockRootsAsync(lockRequests.LocalLocations,ct);
        var preparation=await ssh.RunAsync("python3 -",ct,PythonParameters(new { stateRoot=DirectStateRoot, home=DirectHome, identity=ProjectIdentity,
            name=Path.GetFileName(Path.TrimEndingDirectorySeparator(localProjectId)), legacy=ProjectRoot })+DirectStoragePermissions+Prepare);
        if(preparation.ExitCode!=0)
            throw new IOException("Не удалось подготовить изолированный каталог SSH-запуска. "+preparation.Error);
        var root=JsonSerializer.Deserialize<string>(preparation.Output)??throw new IOException("Не получен каталог SSH-запуска.");
        var project=root[..root.LastIndexOf('/')];
        var remoteConfig=root+"/workspace/"+relative+".direct.json";
        var submission=new DirectRunSubmission(id,root,remoteConfig,request.Pipeline,request.Profile)
            { PolicyPath=root+"/policy.json", Branch=git.Branch, Commit=git.Commit };
        var archive = Path.Combine(V8Ci.Gui.Storage.UserStorage.TemporaryRoot,"v8-ci-direct-"+id+".tar.gz");
        var launchDispatched=false;
        try
        {
            RewritePaths(effective,local,Path.GetDirectoryName(config)!,root + "/workspace");
            var usedNames = CollectUsedEnvironmentNames(effective, runnerConfig, request.Pipeline, request.OnlyStages);
            foreach (var sharedRequest in lockRequests.SharedRequests)
                if (sharedRequest.EnvVarName is { Length: > 0 } envVarName)
                    usedNames.Add(envVarName);
            var referenced = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in usedNames)
            {
                if (request.Environment.TryGetValue(key, out var value))
                {
                    if (key == "ALLURE_PROJECT_ID" && string.IsNullOrWhiteSpace(value) && serverEnvKeys.Contains("ALLURE_PROJECT_ID"))
                        continue;
                    referenced[key] = value;
                }
            }
            if (fallbackAllureProjectId is not null && usedNames.Contains("ALLURE_PROJECT_ID"))
            {
                referenced["ALLURE_PROJECT_ID"] = fallbackAllureProjectId;
                if (git.Branch is { } branch && await CaptureAllureOriginAsync(local, ct) is { } origin)
                {
                    referenced["V8CI_ALLURE_AUTO_BRANCH"] = branch;
                    referenced["V8CI_ALLURE_GIT_ORIGIN"] = origin;
                }
            }
            RewritePaths(runnerConfig,local,Path.GetDirectoryName(runnerPath)!,root+"/workspace");
            if(profile.DockerConfigPath is {} dockerConfig)referenced["DOCKER_CONFIG"]=ServerSsh.ValidateAbsolutePath(dockerConfig);
            var allowedEnv = usedNames
                .Where(key => referenced.ContainsKey(key) || serverEnvKeys.Contains(key))
                .Concat(referenced.Keys)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToArray();
            progress?.Report(new("Упаковка файлов проекта…",0,0));
            await Task.Run(()=>CreateArchiveAsync(local,config,relative+".direct.json",effective,archive,runnerPath,runnerConfig,requiredDirectories,ct),ct);
            progress?.Report(new("Проверка образа на сервере…",0,0));
            // Resolve the tag on the target daemon, then pin both configuration and invocation.
            var images = await new ServerRegistry(ssh,profile.Registry,profile.WorkingImage,profile.DockerConfigPath).ListImagesAsync(ct);
            var image = images.FirstOrDefault(value=>value.Reference==request.ImageReference || value.Id==request.ImageReference || value.Digests.Contains(request.ImageReference,StringComparer.Ordinal));
            if(image is null || request.ExpectedImageId is {} expected && image.Id!=expected || !Regex.IsMatch(image.Id,@"\Asha256:[a-f0-9]{64}\z"))
                throw new InvalidOperationException("Выберите проверенный CI-образ, установленный на сервере.");
            if (!image.IsCiImage)
            {
                if (request.ProjectKey is not { } key || request.ExpectedImageId != image.Id ||
                    !ServerRunImages.IsApproved(profile, key, image, RunnerSourceRequirements.NeedsEdt(runnerConfig)))
                    throw new InvalidOperationException("Требуется повторная проверка совместимости CI-образа.");
            }
            submission=submission with {ImageReference=image.Reference,ImageId=image.Id};
            if (request.ExpectedConfigurationHash is { } catalogHash &&
                (await ReadDirectConfigurationAsync(config, ct)).Hash != catalogHash)
                throw new DirectStageSelectionException("Конфигурация изменилась. Выключите и снова включите выбор этапов.", configurationChanged: true);
            await using (var input=File.OpenRead(archive))
            {
                progress?.Report(new("Передача проекта",0,input.Length));
                using var measured=progress is null?null:new ImageTransferStream(input,"Передача проекта",progress);
                await ssh.UploadAsync(measured ?? (Stream)input,root+"/project.tar.gz",ct);
                progress?.Report(new("Передача проекта",input.Length,input.Length,true));
            }
            progress?.Report(new("Файлы переданы. Запуск проекта на сервере…",0,0));
            var args = new List<string> { profile.BinaryPath,"--config",remoteConfig,"--policy",submission.PolicyPath,"--gui-events","--gui-control","run",request.Pipeline,"--profile",request.Profile,"--expected-docker-image-id",image.Id };
            if(scannerIdentity is {} scanner)
                args.AddRange(["--managed-sonar-scanner-image",SonarScannerDownload.Reference,"--sonar-docker-context",scanner.Context,
                    "--expected-sonar-docker-endpoint",scanner.Endpoint,"--expected-sonar-docker-image-id",scanner.ImageId]);
            foreach(var stage in request.OnlyStages??[]) { args.Add("--only-stage"); args.Add(stage); }
            var sharedLockChecks = lockRequests.SharedRequests.Select(sharedRequest => new
            {
                fieldPath = sharedRequest.FieldPath,
                targetKind = sharedRequest.TargetKind,
                expandedPath = sharedRequest.ExpandedPath,
                envVarName = sharedRequest.EnvVarName,
                isDeferredServerEnv = sharedRequest.IsDeferredServerEnv
            }).ToArray();
            var payload = new { project, legacy=ProjectRoot, root, submission, args, environment=referenced, allowed_env=allowedEnv, ci_env_file=ciEnvFile, imageId=image.Id, worker=Worker,
                lockHome=ServerSsh.ValidateAbsolutePath(profile.StateRoot).TrimEnd('/')+"/locks/direct",
                lockRoots=localLockRoots, approved_shared_lock_roots=approvedSharedLockRoots,
                policyPath=sharedLockChecks.Length > 0 ? ServerSsh.ValidateAbsolutePath(profile.PolicyPath) : profile.PolicyPath,
                sharedLockChecks };
            launchDispatched=true;
            var launched = await ssh.RunAsync("python3 -",ct,PythonParameters(payload)+Launch);
            Require(launched,"Не удалось запустить проект по SSH. Проверьте доступы, образ и отсутствие активного запуска этого проекта.");
            return submission;
        }
        catch
        {
            // A dispatched launch may have succeeded even when SSH lost its response.
            if(!launchDispatched)
                try
                {
                    using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await ssh.RunAsync("python3 -",cleanup.Token,PythonParameters(new { project, root })+DiscardStaging,TimeSpan.FromSeconds(5));
                }
                catch(Exception) { /* Preserve the original failure if bounded best-effort cleanup also fails. */ }
            throw;
        }
        finally { File.Delete(archive); }
    }

    private static string FormatSharedLockFailureDetails(IReadOnlyList<SharedLockDiagnostic> diagnostics, string fallback)
    {
        if (diagnostics.Count == 0)
            return fallback;
        return string.Join("; ", diagnostics.Select(d =>
            string.IsNullOrWhiteSpace(d.PathDisplay) ? d.Reason : $"{d.PathDisplay}: {d.Reason}"));
    }

    private static async Task<(string RunnerPath, JsonObject RunnerConfig, string[] RequiredDirectories)> LoadAndValidateRunnerAsync(
        string local, string config, string rawRunnerValue, IReadOnlyDictionary<string, string> environment,
        IReadOnlySet<string>? serverEnvKeys, CancellationToken ct)
    {
        var runnerValue = Regex.Replace(rawRunnerValue, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", match =>
            environment.TryGetValue(match.Groups[1].Value, out var value) ? value :
            serverEnvKeys?.Contains(match.Groups[1].Value) == true
                ? throw new IOException($"Переменная пути проекта {match.Groups[1].Value} задана только в серверном CI_ENV_FILE и не может использоваться для локального пути до упаковки.")
                : throw new IOException("Не задана переменная пути проекта: " + match.Groups[1].Value));
        var runnerPath = Path.GetFullPath(runnerValue, Path.GetDirectoryName(config)!);
        Relative(local, runnerPath);
        var runnerConfig = ParseConfiguration(await File.ReadAllTextAsync(runnerPath, ct));
        var requiredDirectories = (runnerConfig["source-set"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(source => source["path"]?.GetValue<string>()).OfType<string>()
            .Select(path => Path.GetFullPath(path, Path.GetDirectoryName(runnerPath)!)).ToArray();
        foreach (var path in requiredDirectories) Relative(local, path);
        foreach (var source in requiredDirectories)
        {
            if (Excluded(Relative(local, source))) throw new IOException("Объявленный источник содержит исключённую зависимость SSH-пакета: " + source);
            var pending = new Stack<string>(); pending.Push(source);
            while (pending.TryPop(out var folder))
                foreach (var path in Directory.EnumerateFileSystemEntries(folder))
                {
                    ct.ThrowIfCancellationRequested();
                    var relativeSource = Relative(local, path);
                    if (Excluded(relativeSource) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Объявленный источник содержит исключённую зависимость SSH-пакета: " + relativeSource);
                    if (Directory.Exists(path)) pending.Push(path);
                }
        }
        return (runnerPath, runnerConfig, requiredDirectories);
    }

    internal static JsonObject ParseConfiguration(string text)
    {
        var yaml=new YamlStream(); yaml.Load(new StringReader(text));
        return FieldValidation.ToJson(yaml.Documents.Single().RootNode) as JsonObject ?? throw new IOException("Ожидался объект настроек проекта.");
    }

    private static readonly HashSet<string> ExcludedDirectories=new(StringComparer.OrdinalIgnoreCase)
        { ".git",".ssh",".v8-ci","build","node_modules","target","bin","obj",".idea",".vs" };
    internal static bool Excluded(string relative)
    {
        var parts=relative.Replace('\\','/').Split('/');
        return parts.Any(p=>ExcludedDirectories.Contains(p)) || parts.Any(p=>p.StartsWith(".env",StringComparison.OrdinalIgnoreCase)) ||
            parts[^1].Equals("v8project.local.yaml",StringComparison.OrdinalIgnoreCase) ||
            new[]{".exe",".dll",".pdb",".key",".pem",".pfx"}.Contains(Path.GetExtension(relative),StringComparer.OrdinalIgnoreCase);
    }
    internal static string Relative(string root,string path)
    {
        var relative=Path.GetRelativePath(root,path).Replace('\\','/');
        if(relative==".." || relative.StartsWith("../",StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new IOException("Зависимость проекта находится вне выбранного каталога: "+path);
        return relative;
    }
    private static void RewritePaths(JsonNode node,string root,string documentDirectory,string remoteRoot)
    {
        if(node is JsonObject obj)
            foreach(var pair in obj.ToArray())
            {
                if(pair.Key=="locks" && pair.Value is JsonObject locks &&
                    (locks["mode"] is not JsonValue modeVal || !modeVal.TryGetValue<string>(out var modeText) || modeText!="local"))
                    continue;
                if(pair.Value is JsonValue value && value.TryGetValue<string>(out var text) &&
                    (Regex.IsMatch(text,@"\A[A-Za-z]:[\\/]") || text.StartsWith("\\\\",StringComparison.Ordinal)))
                    obj[pair.Key]=remoteRoot+"/"+Relative(root,Path.GetFullPath(text));
                else if(pair.Value is not null) RewritePaths(pair.Value,root,documentDirectory,remoteRoot);
                if(pair.Value is JsonValue path && path.TryGetValue<string>(out var candidate) &&
                    pair.Key is "project" or "exception_file" or "seed" or "params_path" or "epf_path" or "feature_path" or "path" or "source" &&
                    !candidate.StartsWith("image:",StringComparison.Ordinal) && !candidate.Contains("${",StringComparison.Ordinal) && !candidate.Contains("://",StringComparison.Ordinal))
                {
                    var localPath=Path.GetFullPath(candidate,documentDirectory);
                    var relative=Relative(root,localPath);
                    if(Excluded(relative) || (!File.Exists(localPath) && !Directory.Exists(localPath)))
                        throw new IOException("Зависимость не включена в SSH-пакет: "+candidate);
                }
            }
        else if(node is JsonArray array) foreach(var child in array) if(child is not null) RewritePaths(child,root,documentDirectory,remoteRoot);
    }
    private static async Task CreateArchiveAsync(string root,string originalConfig,string generatedName,JsonObject config,string archive,string runnerPath,
        JsonObject runnerConfig,IReadOnlyList<string> requiredDirectories,CancellationToken ct)
    {
        await using var output=new FileStream(archive,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        await using var gzip=new GZipStream(output,CompressionLevel.Fastest);
        await using var tar=new TarWriter(gzip,leaveOpen:true);
        var pending=new Stack<string>(); pending.Push(root);
        long size=0; var count=0;
        while(pending.TryPop(out var dir))
            foreach(var path in Directory.EnumerateFileSystemEntries(dir))
            {
                ct.ThrowIfCancellationRequested();
                var relative=Relative(root,path);
                if(Excluded(relative))
                {
                    if(requiredDirectories.Any(source=>path.Equals(source,StringComparison.OrdinalIgnoreCase) || path.StartsWith(Path.TrimEndingDirectorySeparator(source)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)))
                        throw new IOException("Объявленный источник содержит исключённую зависимость SSH-пакета: "+relative);
                    continue;
                }
                var attributes=File.GetAttributes(path);
                if((attributes&FileAttributes.ReparsePoint)!=0) throw new IOException("SSH-пакет не поддерживает ссылки: "+relative);
                if((attributes&FileAttributes.Directory)!=0) { pending.Push(path); continue; }
                if(path.Equals(originalConfig,StringComparison.OrdinalIgnoreCase)) continue;
                if(++count>100000 || (size+=new FileInfo(path).Length)>10L*1024*1024*1024) throw new IOException("SSH-пакет превышает 100000 файлов или 10 ГБ.");
                await using var input=File.OpenRead(path);
                if(path.Equals(runnerPath,StringComparison.OrdinalIgnoreCase))
                {
                    // Preserve relative source paths; machine-specific overlays are excluded above.
                    using var bytes=new MemoryStream(Encoding.UTF8.GetBytes(runnerConfig.ToJsonString()));
                    await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile,relative){DataStream=bytes,Mode=UnixFileMode.UserRead|UnixFileMode.UserWrite},ct);
                }
                else await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile,relative){DataStream=input,Mode=UnixFileMode.UserRead|UnixFileMode.UserWrite},ct);
            }
        using var generated=new MemoryStream(Encoding.UTF8.GetBytes(config.ToJsonString()));
        await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile,generatedName){DataStream=generated,Mode=UnixFileMode.UserRead|UnixFileMode.UserWrite},ct);
    }
    private static string PythonParameters(object value)=>"import json\np=json.loads("+JsonSerializer.Serialize(JsonSerializer.Serialize(value))+ ")\n";
    private static void Require(ServerCommandResult result,string message) { if(result.ExitCode!=0) throw new IOException(message); }

    internal const string AllocateDirectory="""
import os,pathlib,fcntl,re
os.umask(0o077)
def physical(path):
 if str(path.resolve())!=str(path) or path.stat().st_uid!=os.getuid(): raise RuntimeError('redirected directory')
def allocate(home,name,identity,marker):
 for parent in [home,*home.parents]:
  if parent.exists() and str(parent.resolve())!=str(parent): raise RuntimeError('redirected parent')
 home.mkdir(parents=True,exist_ok=True); physical(home)
 # Serialize only name ownership, never the operation itself.
 fd=os.open(home/'.names.lock',os.O_CREAT|os.O_RDWR|os.O_NOFOLLOW,0o600)
 with os.fdopen(fd,'a') as gate:
  fcntl.flock(gate,fcntl.LOCK_EX)
  for folder in sorted(home.iterdir()):
   if not folder.is_dir() or folder.is_symlink(): continue
   metadata=folder/marker
   if metadata.is_file() and not metadata.is_symlink():
    try:
     if json.loads(metadata.read_text()).get('identity')==identity: physical(folder); return folder
    except (ValueError,OSError): pass
  stem=re.sub(r'[^\w.-]+','-',name).strip('.-')[:60] or 'resource'
  index=1
  while True:
   folder=home/(stem if index==1 else stem+'-'+str(index))
   try: folder.mkdir(mode=0o700)
   except FileExistsError: index+=1; continue
   (folder/marker).write_text(json.dumps({'identity':identity}))
   return folder
""";
    internal static readonly string Prepare=AllocateDirectory+"\n"+"""
import datetime
project=allocate(pathlib.Path(p['home']),p['name'],p['identity'],'.project.json')
legacy=pathlib.Path(p['legacy'])
new=project/'.launch.lock'
if legacy.exists() or legacy.is_symlink():
 physical(legacy)
 # Keep the existing old gate inode while legacy history is present.
 old=legacy/'.launch.lock'
 fd=os.open(old,os.O_CREAT|os.O_RDWR|os.O_NOFOLLOW,0o600); os.close(fd)
 try: os.link(old,new)
 except FileExistsError:
  if new.is_symlink() or not os.path.samefile(old,new): raise RuntimeError('project lock migration requires idle bridge')
else:
 fd=os.open(new,os.O_CREAT|os.O_RDWR|os.O_NOFOLLOW,0o600); os.close(fd)
with open(new,'a') as gate:
 fcntl.flock(gate,fcntl.LOCK_EX|fcntl.LOCK_NB)
 stem=datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%d_%H-%M-%S'); index=1
 while True:
  root=project/(stem if index==1 else stem+'-'+str(index))
  try: root.mkdir(mode=0o700); break
  except FileExistsError: index+=1
print(json.dumps(str(root)))
""";
    private const string DiscardStaging="""
# discard-staging: only a private submission that has never dispatched a worker
import pathlib,re,shutil
project=pathlib.Path(p['project']); root=pathlib.Path(p['root'])
if root.parent!=project or not re.fullmatch(r'\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}(?:-\d+)?',root.name): raise RuntimeError('invalid staging identity')
if root.exists():
 if str(root.resolve(strict=True))!=str(root) or str(project.resolve(strict=True))!=str(project): raise RuntimeError('redirected staging')
 if any((root/name).exists() or (root/name).is_symlink() for name in ['submission.json','process.json','worker.lock','worker.py','exit.json']): raise RuntimeError('submission may have launched')
 shutil.rmtree(root)
""";
    internal static readonly string Launch =
        EnvFileParserPython + "\n" +
        SharedLockPolicyParserPython + "\n" +
        "_POLICY_PARSER_CODE = ''\n" +
        SharedLockInspectorPython + "\n" +
        SharedLockLaunchVerifyPython + "\n" + """
import os,pathlib,tarfile,fcntl,subprocess
os.umask(0o077)
project=pathlib.Path(p['project']); root=pathlib.Path(p['root'])
if str(root.resolve())!=str(root): raise RuntimeError('redirected submission')
with open(project/'.launch.lock','a') as lock:
 fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
 for old in [*project.glob('*/process.json'),*pathlib.Path(p['legacy']).glob('*/process.json')]:
  if (old.parent/'exit.json').exists(): continue
  try:
   proc=json.loads(old.read_text()); proc_stat=pathlib.Path('/proc')/str(proc['pid'])/'stat'
   if proc_stat.exists() and proc_stat.read_text().split(') ',1)[1].split()[19]==proc['start']: raise RuntimeError('project already active')
  except (ValueError,KeyError,FileNotFoundError): pass
 verify_shared_locks_at_launch(p)
 workspace=root/'workspace'; workspace.mkdir(mode=0o700)
 with tarfile.open(root/'project.tar.gz') as archive:
  for member in archive.getmembers():
   name=pathlib.PurePosixPath(member.name)
   if not member.isfile() or name.is_absolute() or '..' in name.parts: raise RuntimeError('unsafe package entry')
   target=workspace.joinpath(*name.parts)
   if not target.resolve().is_relative_to(workspace.resolve()): raise RuntimeError('unsafe package path')
   target.parent.mkdir(parents=True,exist_ok=True)
   with archive.extractfile(member) as src,open(target,'xb') as dst:
    import shutil
    shutil.copyfileobj(src,dst)
   target.chmod(0o600)
 config=pathlib.Path(p['submission']['ConfigurationPath'])
 data=json.loads(config.read_text()); data['profiles'][p['submission']['Profile']]['executor']['image']=p['imageId']; config.write_text(json.dumps(data))
 lock_home=pathlib.Path(p['lockHome'])
 if p['lockRoots']:
  lock_home.mkdir(mode=0o700,parents=True,exist_ok=True)
  if str(lock_home.resolve())!=str(lock_home): raise RuntimeError('redirected lock home')
 for name in p['lockRoots']:
  folder=pathlib.Path(name)
  if folder.parent!=lock_home or folder.name in ('','.','..'): raise RuntimeError('invalid lock root')
  folder.mkdir(mode=0o700,exist_ok=True)
  if str(folder.resolve())!=str(folder) or folder.stat().st_uid!=os.getuid(): raise RuntimeError('redirected lock root')
 (root/'submission.json').write_text(json.dumps(p['submission']))
 if p.get('ci_env_file'): (root/'ci_env_file.json').write_text(json.dumps({'path':p['ci_env_file']}))
 (root/'policy.json').write_text(json.dumps({'allowed_env':p['allowed_env'],'mount_roots':[str(workspace)],'approved_shared_lock_roots':p['approved_shared_lock_roots']}))
 (root/'request.json').write_text(json.dumps({'args':p['args'],'environment':p['environment'],'allowed_env':p['allowed_env'],'ci_env_file':p.get('ci_env_file')}))
 (root/'worker.py').write_text(p['worker'])
 with open(root/'bootstrap.log','ab') as output:
  worker=subprocess.Popen(['python3',str(root/'worker.py'),str(root),str(lock.fileno())],stdin=subprocess.DEVNULL,stdout=output,stderr=output,start_new_session=True,close_fds=True,pass_fds=(lock.fileno(),))
 (root/'project.tar.gz').unlink()
print('started')
""";
    private static readonly string Worker = EnvFileParserPython + "\n" + WorkerBuildEnvironmentPython + "\n" + """
import os,json,pathlib,subprocess,time,sys,fcntl
os.umask(0o077)
root=pathlib.Path(sys.argv[1])
project_lock_fd=int(sys.argv[2]); os.fstat(project_lock_fd)
worker_lock=open(root/'worker.lock','a'); fcntl.flock(worker_lock,fcntl.LOCK_EX)
start=pathlib.Path('/proc',str(os.getpid()),'stat').read_text().split(') ',1)[1].split()[19]
registration=root/'process.tmp'
registration.write_text(json.dumps({'pid':os.getpid(),'start':start})); registration.replace(root/'process.json')
def finish(code):
 tmp=root/'exit.tmp'; tmp.write_text(json.dumps({'exit':code})); tmp.replace(root/'exit.json')
 marker=root/'exit.txt.tmp'; marker.write_text(str(code)); marker.replace(root/'exit.txt')
try:
 maintenance_gate=pathlib.Path('/run/v8-ci-maintenance.lock')
 if maintenance_gate.exists() or maintenance_gate.is_symlink():
  maintenance_fd=os.open(maintenance_gate,os.O_RDONLY|os.O_NOFOLLOW|os.O_NONBLOCK)
  mode=os.fstat(maintenance_fd)
  if mode.st_uid!=0 or mode.st_nlink!=1 or mode.st_mode&0o177777!=0o100644:
   raise RuntimeError('Invalid maintenance lock')
  fcntl.flock(maintenance_fd,fcntl.LOCK_SH|fcntl.LOCK_NB)
 gate=pathlib.Path('/run/v8-ci-docker-update.lock')
 if gate.exists() or gate.is_symlink():
  gate_fd=os.open(gate,os.O_RDONLY|os.O_NOFOLLOW); fcntl.flock(gate_fd,fcntl.LOCK_SH)
 request=json.loads((root/'request.json').read_text()); (root/'request.json').unlink()
 environment=build_worker_environment(os.environ,request,root)
 with open(root/'stdout.log','ab',buffering=0) as output,open(root/'stderr.log','ab',buffering=0) as error:
  child=subprocess.Popen(request['args'],cwd=root/'workspace',env=environment,stdin=subprocess.PIPE,stdout=output,stderr=error)
  cancelled=False
  while child.poll() is None:
   if (root/'cancel').exists() and not cancelled:
    try: child.stdin.write(b'{"protocol":1,"command":"cancel"}\n'); child.stdin.flush()
    except BrokenPipeError: pass
    cancelled=True
   time.sleep(0.5)
  finish(child.returncode)
except BaseException:
 finish(3)
 raise
""";
}
