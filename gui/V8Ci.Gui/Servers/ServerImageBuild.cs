using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public enum RemoteBaseFormat { Dump, File }

public sealed record RemoteImageInput(string LocalPath, string? ExistingServerPath = null)
{
    public string? StorageScope { get; init; }
    public string? ContentSha256 { get; init; }
}

public sealed record ServerBaseUploadTarget(string Path, string? StorageScope);

public sealed record RemoteImageInputs
{
    public bool? UpdateRegistry {get;init;}
    public bool PublishWorkingTag {get;init;}
    public string? RegistryDockerConfigDirectory {get;init;}
    public string? RegistryDockerEndpoint {get;init;}
    public string? RegistryDockerEngineId {get;init;}
    public string? ProjectName { get; init; }
    public string? BaseProjectName { get; init; }
    public const string DefaultRunnerRepository = "https://github.com/Kyrales/v8-runner-rust.git";
    public const string DefaultRunnerRevision = "develop";
    public RemoteBaseFormat BaseFormat { get; init; }
    public RemoteImageInput Base { get; init; } = new("");
    public ServerBaseUploadTarget? BaseUploadTarget { get; init; }
    public RemoteImageInput Platform { get; init; } = new("");
    public RemoteImageInput? Edt { get; init; }
    public string PlatformVersion { get; init; } = "8.5.1.1522";
    public string EdtVersion { get; init; } = "2026.1.2";
    public string RunnerRepository { get; init; } = DefaultRunnerRepository;
    public string RunnerRevision { get; init; } = DefaultRunnerRevision;
    public string BaseLogin { get; init; } = "";
    public string? BaseName { get; init; }
    public string? TargetRepository { get; init; }
    public string? RunnerServerPath { get; init; }
    public string? RunnerLocalPath { get; init; }
    public string? RunnerFilePath { get; init; }
    public string? RunnerStorageScope { get; init; }
    public string? RunnerCommit { get; init; }
    public string? RunnerVersion { get; init; }
    public string? RunnerSha256 { get; init; }
    public bool ServerWithoutInternet { get; init; }
    public string ImageFilesDirectory { get; init; } = "";

    public RemoteImageInputs WithServerPreparation(ServerProfile profile)=>this with
    {ServerWithoutInternet=profile.ServerWithoutInternet,ImageFilesDirectory=profile.ImageFilesDirectory};
}

public sealed record RemoteImageBuildPlan(string Reference, string BasePath, string PlatformPath, string? EdtPath, bool RequiresPush)
{
    public string RunnerPath { get; init; } = "";
    public string StorageScope { get; init; } = "";
    internal ServerBaseUploadTarget? RetainedBaseUploadTarget { get; init; }
    public string CandidateReference { get; init; } = "";
    public string? ActivationUnavailableReason { get; init; }
    public bool PublishAfterBuild {get;init;}
    public bool IsActivationEligible => (RequiresPush||PublishAfterBuild) && ActivationUnavailableReason is null;

    public RemoteImageInputs Promote(RemoteImageInputs inputs) => inputs with
    {
        Base = inputs.Base with { ExistingServerPath = BasePath, StorageScope =
            inputs.Base.ExistingServerPath == BasePath ? inputs.Base.StorageScope :
            RetainedBaseUploadTarget is { } target ? target.StorageScope : StorageScope },
        BaseUploadTarget = null,
        Platform = inputs.Platform with { ExistingServerPath = PlatformPath,StorageScope=ServerImageBuild.SoftwareStorageScope },
        Edt = inputs.Edt is { } edt ? edt with { ExistingServerPath = EdtPath,StorageScope=ServerImageBuild.SoftwareStorageScope } : null,
        RunnerServerPath=RunnerPath,RunnerStorageScope=ServerImageBuild.SoftwareStorageScope
    };
}

public sealed record RemoteImageBuildState(Guid OperationId, string Status, string Stage, string Reference,
    string? ImageId, string? Digest, string? RunnerCommit, string? RunnerVersion, string Log, bool Verified)
{
    public RegistryPublicationResult? Publication {get;init;}
    public string? PublishedDigest => Publication is null?Digest:
        Publication.Status==RegistryPublicationStatus.Published?Publication.Digest:null;
    public TimeSpan? Duration { get; init; }
    public string? RunnerSha256 { get; init; }
    internal SharedInputHashes? InputHashes { get; init; }
    internal IReadOnlySet<string> RemovedDistributions {get;init;}=new HashSet<string>();
    public bool IsActivationEligible => Status == "succeeded" && Verified && PublishedDigest is not null;
}

public sealed partial class ServerImageBuild
{
    private const string RecipePrefix = ".v8-ci/docker/";
    private const string EmptyState = "staging\ttransfer\t-\t-\t-\t-";
    private static readonly Regex Hash = new(@"\Asha256:[0-9a-f]{64}\z");
    private static readonly Regex Commit = new(@"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z");
    private static readonly Regex Version = new(@"\A[0-9]+\.[0-9]+\.[0-9]+(?:[-+][a-zA-Z0-9.-]+)*\z");
    private readonly IServerSsh ssh;
    private readonly ServerProfile profile;
    private readonly Func<CancellationToken, Task<Stream>> openRuntime;
    private readonly Func<RemoteImageInputs,CancellationToken,IProgress<OfflinePreparationProgress>?,Task<RunnerDownload>> prepareRunner;
    private readonly Func<RemoteImageInputs,CancellationToken,IProgress<OfflinePreparationProgress>?,Task<OfflineImageBundle>> prepareOffline;
    private readonly Func<RemoteImageInputs,CancellationToken,IProgress<OfflinePreparationProgress>?,Task<RegistryImageBundle?>> prepareScanner;
    private readonly string root;
    private readonly string scope;
    private readonly string docker;

    public ServerImageBuild(IServerSsh ssh, ServerProfile profile) : this(ssh, profile, CiImageRuntime.OpenAsync) { }

    internal ServerImageBuild(IServerSsh ssh, ServerProfile profile, Func<CancellationToken, Task<Stream>> openRuntime,
        Func<RemoteImageInputs,CancellationToken,Task<RunnerDownload>>? prepareRunner=null,
        Func<RemoteImageInputs,CancellationToken,Task<OfflineImageBundle>>? prepareOffline=null,
        Func<RemoteImageInputs,CancellationToken,IProgress<OfflinePreparationProgress>?,Task<RegistryImageBundle?>>? prepareScanner=null)
    {
        this.ssh = ServerStorageSsh.Protect(ssh);
        this.profile = profile;
        this.openRuntime = openRuntime;
        this.prepareRunner=(inputs,ct,progress)=>prepareRunner is null?RunnerReleaseDownload.PrepareAsync(inputs,ct,progress):prepareRunner(inputs,ct);
        this.prepareOffline=(inputs,ct,progress)=>prepareOffline is null?OfflineImageBundle.PrepareAsync(inputs.ImageFilesDirectory,ct,progress):prepareOffline(inputs,ct);
        this.prepareScanner=prepareScanner??(async(inputs,ct,progress)=>await SonarScannerDownload.PrepareAsync(inputs.ImageFilesDirectory,ct,progress,IsScannerInstalledAsync));
        // Image distributions use the agreed common storage root, including existing operations.
        root = "/srv/v8-ci";
        var projectHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(profile.ProjectUrl ?? "")));
        scope = $"{profile.Id:N}/{projectHash}";
        var config = profile.DockerConfigPath;
        docker = config is null ? "docker" : "docker --config " + Quote(ValidateAbsolutePath(config));
    }

    public RemoteImageBuildPlan Preview(Guid operationId, RemoteImageInputs inputs)
    {
        if(operationId==Guid.Empty)throw new ArgumentException("Не указан идентификатор сборки.");
        _ = GenerateRecipe(inputs, RecipeBuilder.RuntimeRunnerVersion);
        return Describe(operationId,inputs);
    }

    internal RemoteImageBuildPlan Describe(Guid operationId, RemoteImageInputs inputs)
    {
        var baseName = inputs.BaseFormat == RemoteBaseFormat.Dump ? "base.dt" : "1Cv8.1CD";
        var repository = inputs.TargetRepository ?? ServerImageTarget.QualifiedRepository(profile);
        // Older operations used this exact bare repository before destinations were persisted.
        if (repository != "v8-ci-remote") ServerImageTarget.ValidateQualifiedRepository(repository);
        var (basePath,retainedBase)=BaseDestination(inputs,baseName);
        return new RemoteImageBuildPlan(CombinedReference(inputs,repository),
            basePath,
            Destination(inputs.Platform,"platform","platform.run","platform/"+ReadableSegment(inputs.PlatformVersion)+"/platform.run"),
            inputs.Edt is { } edt ? Destination(edt,"edt","edt.tar.gz","edt/"+ReadableSegment(inputs.EdtVersion)+"/edt.tar.gz") : null,
            (inputs.UpdateRegistry is null || inputs.UpdateRegistry==true&&inputs.PublishWorkingTag) &&
                repository != "v8-ci-remote" && !repository.StartsWith("local/", StringComparison.Ordinal))
            { CandidateReference=Reference(operationId,repository),StorageScope=InputStorageScope,
                RetainedBaseUploadTarget=retainedBase,
                PublishAfterBuild=inputs.UpdateRegistry==true&&!inputs.PublishWorkingTag&&!repository.StartsWith("local/",StringComparison.Ordinal),
                RunnerPath=Destination(new RemoteImageInput("",inputs.RunnerServerPath){StorageScope=inputs.RunnerStorageScope,ContentSha256=inputs.RunnerSha256},"v8-runner","v8-runner","v8-runner/"+ReadableSegment(inputs.RunnerRevision)+"/v8-runner") };
    }

    internal static RemoteImageInputs OperationInputs(RemoteImageBuildState state, RemoteImageInputs inputs)
    {
        if(state.InputHashes is {} hashes)inputs=inputs with
        {Platform=inputs.Platform with{ContentSha256=hashes.Platform},Edt=inputs.Edt is {} edt?edt with{ContentSha256=hashes.Edt}:null,
            RunnerSha256=state.RunnerSha256??inputs.RunnerSha256,
            Base=hashes.BasePath is {} basePath?inputs.Base with{ExistingServerPath=basePath,StorageScope=hashes.BaseStorageScope}:inputs.Base,
            BaseUploadTarget=hashes.BasePath is not null?null:inputs.BaseUploadTarget};
        if (inputs.TargetRepository is not null || state.Reference == "-") return inputs;
        ComponentImageRecipe.ValidateReference(state.Reference);
        var repository = state.Reference.Split('@', 2)[0];
        var colon = repository.LastIndexOf(':');
        if (colon > repository.LastIndexOf('/')) repository = repository[..colon];
        if (repository != "v8-ci-remote") ServerImageTarget.ValidateQualifiedRepository(repository);
        return inputs with { TargetRepository = repository };
    }

    public async Task<string[]> VerifyInputsAsync(RemoteImageInputs inputs, CancellationToken ct)
    {
        var plan = Preview(Guid.NewGuid(), inputs);
        var missing = new List<string>();
        foreach (var (input, name, destination) in Files(inputs, plan))
        {
            if (input.ExistingServerPath is null) continue;
            var check = await ssh.RunAsync(StoredInputCheck(input,input.ExistingServerPath,name is "base.dt" or "1Cv8.1CD"), ct);
            if (check.ExitCode != 0) missing.Add(destination);
        }
        if(inputs.RunnerServerPath is {} runnerPath)
        {
            var runner=new RemoteImageInput("",runnerPath){StorageScope=inputs.RunnerStorageScope,ContentSha256=inputs.RunnerSha256};
            var check=await ssh.RunAsync(StoredInputCheck(runner,runnerPath),ct);
            if(check.ExitCode!=0)missing.Add(runnerPath);
        }
        return missing.ToArray();
    }

    public async Task<RemoteImageBuildState> BuildAsync(Guid operationId, RemoteImageInputs inputs, string? basePassword,
        CancellationToken ct, IProgress<string>? progress = null,IProgress<RemoteImageTransferProgress>? transferProgress=null,
        IProgress<OfflinePreparationProgress>? preparationProgress=null,Action<IReadOnlySet<string>>? distributionsRemoved=null)
    {
        var preparationClock = System.Diagnostics.Stopwatch.StartNew();
        if (await GetStatusAsync(operationId, ct) is { } recovered) return recovered;
        var preview = Preview(operationId, inputs);
        var files = Files(inputs, preview).ToArray();
        foreach (var (input, name, _) in files)
            if (input.ExistingServerPath is null) ValidateLocalFile(input.LocalPath, name);
        var plan=preview with {Reference=preview.CandidateReference};
        var operation = await ResolveOperationPathAsync(operationId,ct,true,["inputs","offline-cache","offline-cache/images"]);
        var context = operation + "/context";
        var created = await ssh.RunAsync($$"""
            umask 077; op={{Quote(operation)}}; parent=${op%/*};
            test "$(realpath -m -- "$parent")" = "$parent" && mkdir -p -- "$parent" || exit 45;
            test "$(realpath -e -- "$parent")" = "$parent" || exit 45;
            test ! -L {{Quote(root+"/locks/inputs.lock")}} || exit 45;
            exec 7>>{{Quote(root+"/locks/inputs.lock")}}; flock -s 7 || exit 45;
            test ! -L "$op/worker.lock" || exit 45;
            exec 9>>"$op/worker.lock"; flock -x 9 || exit 45;
            if test -f "$op/operation.json"; then test ! -f "$op/status" || exit 44;
            else mkdir -m 700 -- "$op" || { test -d "$op" && exit 44; exit 45; }; fi;
            printf '%s\n' "$(( $(date +%s) - {{(long)preparationClock.Elapsed.TotalSeconds}} ))" > "$op/started-at" || exit 45;
            printf '%s\n' {{Quote(plan.Reference)}} > "$op/reference" &&
            printf '%s\n' {{Quote(EmptyState)}} > "$op/status.tmp" && mv -- "$op/status.tmp" "$op/status" &&
            mkdir -p -- "$op/context/inputs" "$op/context/scripts" || exit 45;
            exec 9>&-;
            exec 7>&-;
            {{WatchStaging(operation,DiscardStagingCommand(operation),"grep -q '^staging' -- \"$1/status\"")}}
            """, ct);
        if (created.ExitCode == 44)
            return await GetStatusAsync(operationId, ct) ?? throw new IOException("Операция сборки уже зарезервирована на сервере.");
        if (created.ExitCode != 0) throw new IOException("Не удалось создать закрытый каталог сборки на сервере.");

        try
        {
            using var normalizedPlatform=await PreparePlatformInstallerAsync(inputs.Platform,ct);
            if(normalizedPlatform is not null)inputs=inputs with{Platform=inputs.Platform with{LocalPath=normalizedPlatform.Path}};
            progress?.Report("Проверка состава готового CI-образа");
            using var runner=inputs.RunnerServerPath is null?await prepareRunner(inputs,ct,preparationProgress):null;
            if(runner is not null)inputs=inputs with{RunnerCommit=string.IsNullOrEmpty(runner.Commit)?null:runner.Commit,RunnerVersion=runner.Version,RunnerSha256=runner.Sha256,RunnerLocalPath=runner.LocalPath};
            inputs=await ResolveSoftwareHashesAsync(inputs,ct);
            preview=Preview(operationId,inputs);
            files=Files(inputs,preview).ToArray();
            var reusable=inputs.PublishWorkingTag?null:await FindReusableImageAsync(inputs,ct,runner?.LocalPath);
            if(inputs.UpdateRegistry is not null&&reusable is not null)reusable=reusable with{Digest=null};
            plan = reusable is null?preview with {Reference=preview.CandidateReference}:preview;
            using var offline=reusable is null&&inputs.ServerWithoutInternet
                ?await FindInstalledSystemAsync(ct)??await TryReadServerSystemBundleAsync(ct)??await prepareOffline(inputs,ct,preparationProgress):null;
            using var scanner=inputs.ServerWithoutInternet?await prepareScanner(inputs,ct,preparationProgress):null;
            var offlineDefinition=offline is null?null:new OfflineSystemBuild(offline.RecipeRevision,offline.LocalReference,offline.SourceManifestDigest,offline.BaseLayers,offline.InstalledSystemOnly);
            var systemReady=offlineDefinition is not null&&await IsOfflineImageReadyAsync(offlineDefinition,false,ct);
            var baseReady=offlineDefinition is not null&&!systemReady&&await IsOfflineImageReadyAsync(offlineDefinition,true,ct);
            using var runtime = reusable is null?await openRuntime(ct):null;
            ServerStorageBudget? storage=null;
            var storageDetail="Готовый CI-образ используется повторно; место под второй CI-образ не требуется. Новые файлы отдельных компонентов проверяются перед записью.";
            progress?.Report("Проверка файлов на сервере");
            var credentials = reusable is null&&inputs.BaseFormat == RemoteBaseFormat.File ? DesignerArguments(inputs.BaseLogin, basePassword) : null;
            var removedCache=await PruneDistributionCacheAsync(inputs,plan,offline,ct,progress);
            if(removedCache.Count>0)distributionsRemoved?.Invoke(removedCache);
            if(reusable is null)
            {
                var recipeBytes=GenerateRecipe(inputs,RecipeBuilder.RuntimeRunnerVersion).Sum(file=>(long)Encoding.UTF8.GetByteCount(LinuxText(file.Value)));
                storage=await EnsureStorageAsync(inputs,ct,checked((runtime?.Length??0)+recipeBytes),context+"/inputs");
                storageDetail=storage.Detail;
            }
            progress?.Report(storageDetail);
            if(reusable is not null)
                await RequireAsync("printf '%s\\n' "+Quote(plan.Reference)+" > "+Quote(operation+"/reference.tmp")+
                    " && mv -f -- "+Quote(operation+"/reference.tmp")+" "+Quote(operation+"/reference"),
                    "Не удалось записать тег повторно используемого образа.",ct);
            var publishedBase=reusable is null?plan.Promote(inputs).Base:profile.ImageInputs!.Base;
            await UploadTextAsync(System.Text.Json.JsonSerializer.Serialize(new SharedInputHashes(inputs.Platform.ContentSha256!,inputs.Edt?.ContentSha256)
                {BasePath=publishedBase.ExistingServerPath,BaseStorageScope=publishedBase.StorageScope}),operation+"/input-hashes.json",ct);
            if(reusable is not null)
            {
                progress?.Report("CI-образ не изменился. Подготовка только отдельных образов");
                await UploadTextAsync(System.Text.Json.JsonSerializer.Serialize(reusable),operation+"/reuse.json",ct);
                await StageScannerAsync(scanner,operation,ct,transferProgress,progress);
                await UploadTextAsync("printf '%s\\n' "+Quote(storageDetail)+"\n"+ReuseWorkerScript(reusable,plan.Reference,CachePruneCommand(inputs,plan,offline,true)),operation+"/build.sh",ct);
            }
            else
            {
                foreach (var (input, name, destination) in files)
                {
                    progress?.Report((input.ExistingServerPath is null?"Проверка файла: ":"Использование файла на сервере: ")+name);
                    var staged = context + "/inputs/" + name;
                    if (input.ExistingServerPath is null)
                        await UploadInputAsync(input.LocalPath, name, staged, ct, transferProgress, progress,
                            name is "base.dt" or "1Cv8.1CD" ? plan.RetainedBaseUploadTarget : null,storage!.ReusedInputs.GetValueOrDefault(name));
                    else if(!await TryStageReusedInputAsync(storage!.ReusedInputs[name],staged,name is "base.dt" or "1Cv8.1CD",ct))
                        throw new IOException("Сохранённый вход изменился после проверки: "+input.ExistingServerPath);
                }
                progress?.Report("Передача рецепта и встроенного v8-ci");
                await StageUploadAsync(runtime!,"v8-ci",context+"/v8-ci",ct,transferProgress,progress);
                foreach (var (path, contents) in GenerateRecipe(inputs, RecipeBuilder.RuntimeRunnerVersion))
                {
                    using var text=new MemoryStream(Encoding.UTF8.GetBytes(LinuxText(contents)));
                    await StageUploadAsync(text,path,context+"/"+path,ct,transferProgress,progress);
                }
                if(runner is not null)
                    await UploadInputAsync(runner.LocalPath,"v8-runner",context+"/inputs/v8-runner",ct,transferProgress,progress,reuse:storage!.ReusedInputs.GetValueOrDefault("v8-runner"));
                else
                {
                    if(!await TryStageReusedInputAsync(storage!.ReusedInputs["v8-runner"],context+"/inputs/v8-runner",false,ct))
                        throw new IOException("Сохранённый v8-runner изменился после проверки. Повторите подготовку.");
                }
                var systemScript=offlineDefinition is null?"":offlineDefinition.WorkerScript(systemReady?"-":
                    await StageOfflineSystemAsync(offline!,offlineDefinition,baseReady,operation,ct,transferProgress,progress));
                await StageScannerAsync(scanner,operation,ct,transferProgress,progress);
                await UploadTextAsync("printf '%s\\n' "+Quote(storageDetail)+"\n"+BuildScript(operationId, inputs, plan, files,systemScript), operation + "/build.sh", ct);
            }
            progress?.Report("Запуск сборки на сервере");
            var launch = await ssh.RunAsync($"""
            umask 077; op={Quote(operation)};
            test "$(realpath -e -- "$op")" = "$op" || exit 45;
            exec 9> "$op/worker.lock";
            flock -n 9 || exit 45;
            mkdir -- "$op/launch" || exit 44;
            secret=-;
            {(credentials is null ? "" : """
            test "$(stat -f -c %T /dev/shm)" = tmpfs || exit 45;
            secret=$(mktemp /dev/shm/v8-ci-base.XXXXXXXXXX) || exit 45;
            trap 'rm -f -- "$secret"' EXIT;
            cat > "$secret" && test -s "$secret" || exit 45;
            """)}
            printf 'running\tstart\t-\t-\t-\t-\n' > "$op/status.tmp" && mv -- "$op/status.tmp" "$op/status" || exit 45;
            nohup timeout --signal TERM --kill-after=30s 8h bash "$op/build.sh" "$secret" </dev/null > "$op/build.log" 2>&1 &
            if test "$secret" != -; then nohup bash -c 'sleep 8h; rm -f -- "$1"' -- "$secret" </dev/null >/dev/null 2>&1 9>&- & fi;
            trap - EXIT;
            """, ct, credentials);
            if (launch.ExitCode is not (0 or 44)) throw new IOException("Сервер не подтвердил запуск сборки. Сверьте состояние операции.");
        }
        catch (Exception error)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                await RequireAsync(DiscardStagingCommand(operation)+"\ncd -- "+Quote(operation)+"\n"+
                    CachePruneCommand(inputs,plan,null,true)+"\ndate +%s > finished-at.tmp && mv -f -- finished-at.tmp finished-at",
                    "Не удалось очистить подготовку на сервере.",cleanup.Token,TimeSpan.FromMinutes(2));
                var removed=await ReadRemovedCacheAsync(operationId,cleanup.Token);
                if(removed.Count>0)distributionsRemoved?.Invoke(removed);
            }
            catch (Exception saveError) when(saveError is IOException or TimeoutException or OperationCanceledException or Renci.SshNet.Common.SshException)
            { throw new IOException("Не удалось очистить подготовку на сервере. Обновите состояние операции. "+error.Message,saveError); }
            if(error is OperationCanceledException)throw;
            throw new IOException("Не удалось подготовить удалённую сборку. " + error.Message, error);
        }
        return await GetStatusAsync(operationId, ct) ?? throw new IOException("Сервер не подтвердил состояние сборки.");
    }

    public async Task DiscardStagingAsync(Guid operationId,CancellationToken ct)
        => await RequireAsync(DiscardStagingCommand((await ResolveOperationPathAsync(operationId,ct))),
            "Операция уже запущена либо каталог подготовки недоступен. Обновите состояние.",ct,TimeSpan.FromMinutes(2));

    internal async Task CleanUnusedUploadsAsync(CancellationToken ct,string? verifiedReference=null,string? verifiedId=null)
    {
        await EnsureStorageLocksAsync(ct);
        var script=DockerRecipeTemplate.Render("remote-upload-cleanup.py",new Dictionary<string,string>(),false);
        var command="python3 - "+Quote(root);
        if(profile.ServerWithoutInternet&&profile.DoNotStoreSystemDistributions&&verifiedReference is not null&&verifiedId is not null)
        {
            ComponentImageRecipe.ValidateReference(verifiedReference);
            if(!Hash.IsMatch(verifiedId))throw new IOException("Не подтверждён ID итогового образа.");
            // The software-system publisher and readers must take this same lock before using managed sets.
            var gate=Quote(root+"/locks/system-inputs.lock");
            command=$"test ! -L {gate} && test -O {gate} || exit 45; umask 077; exec 7>>{gate}; if flock -n 7; then exec {command} {Quote(docker)} {Quote(verifiedReference)} {Quote(verifiedId)}; fi; exec {command}";
        }
        var systemSweep=profile.ServerWithoutInternet&&profile.DoNotStoreSystemDistributions&&verifiedReference is not null&&verifiedId is not null;
        var result=await ssh.RunAsync(command,ct,script,TimeSpan.FromMinutes(systemSweep?30:2));
        if(result.ExitCode!=0)throw new IOException("Сервер не подтвердил очистку временных файлов загрузки.");
    }

    private static string DiscardStagingCommand(string operation)
    {
        return $$"""
            set -eu
            op={{Quote(operation)}}
            test "$(realpath -e -- "$op")" = "$op" && test -O "$op"
            exec 9> "$op/worker.lock"
            flock -n 9
            IFS= read -r current < "$op/status"
            tab=$(printf '\t')
            case "$current" in staging*|failed"$tab"transfer"$tab"*) ;; *) exit 45;; esac
            if [ ! -d "$op/launch" ]; then mkdir -- "$op/launch"; fi
            rm -rf -- "$op/context" "$op/builder" "$op/system"
            rm -f -- "$op/scanner.tar"
            printf 'failed\ttransfer\t-\t-\t-\t-\n' > "$op/status.tmp"
            mv -- "$op/status.tmp" "$op/status"
            """;
    }

    private static string WatchStaging(string directory,string discard,string pending="true")
    {
        // One upload can take two hours. Refreshing files keeps active transfers out of the idle cleanup.
        var script = $$"""
            while [[ -d $1 ]] && {{pending}}; do
              if [[ -z $(find "$1" -xdev -newermt '3 hours ago' -print -quit) ]]; then
                bash -c {{Quote(discard)}} && exit 0
              fi
              sleep 60
            done
            """;
        return $"nohup bash -c {Quote(script)} -- {Quote(directory)} </dev/null >/dev/null 2>&1 &";
    }

    public async Task<RemoteImageBuildState?> GetStatusAsync(Guid operationId, CancellationToken ct,bool confirmAbsence=false)
    {
        var operation = await ResolveOperationPathAsync(operationId,ct,confirmAbsence:confirmAbsence);
        var result = await ssh.RunAsync($"""
            op={Quote(operation)}; test ! -L "$op" || exit 45; test -e "$op" || exit 44;
            test "$(realpath -e -- "$op")" = "$op" && test -O "$op" || exit 45;
            if test -f "$op/finalized"; then
              test "$(realpath -e -- "$op/finalized")" = "$op/finalized" || exit 45;
              head -c 4096 -- "$op/finalized" || exit 45;
            elif test -f "$op/status" && test -f "$op/reference"; then
              head -c 2048 -- "$op/reference" && status=$(head -c 2048 -- "$op/status") || exit 45;
              case "$status" in
                succeeded*|failed*) if ! test -f "$op/finished-at" && test -f "$op/worker.lock" && ! flock -n "$op/worker.lock" -c true; then
                                      status=$(printf 'running\tcleanup\t-\t-\t-\t-');
                                    fi;;
                running*) if test -f "$op/worker.lock" && flock -n "$op/worker.lock" -c true; then
                              status=$(head -c 2048 -- "$op/status");
                              case "$status" in running*) status=$(printf 'failed\tinterrupted\t-\t-\t-\t-');; esac;
                          fi;;
              esac;
              printf '%s\n' "$status";
            else
              printf '%s\n' '-' {Quote(EmptyState)};
            fi;
            if test -f "$op/started-at"; then
              started=$(head -c 32 -- "$op/started-at"); ended=$(date +%s);
              if test -f "$op/finished-at"; then ended=$(head -c 32 -- "$op/finished-at"); fi;
              if ! test -f "$op/finished-at" && grep -qE '^(failed|succeeded)' "$op/status"; then ended=$(stat -c %Y -- "$op/status"); fi;
              case "$started:$ended" in *[!0-9:]*|:*|*:) ;; *) printf '@v8-ci-duration:%s\n' "$((ended-started))";; esac;
            fi;
            if test -f "$op/build.log"; then tail -c 65536 -- "$op/build.log"; fi
            """, ct);
        if (result.ExitCode == 44) return null;
        if (result.ExitCode != 0) throw new IOException("Не удалось прочитать состояние операции сборки.");
        var lines = result.Output.Split('\n', 3);
        if (lines.Length < 2) throw new IOException("Некорректная запись состояния сборки.");
        var reference = lines[0];
        var fields = lines[1].Split('\t');
        if (fields.Length is not (6 or 7) || fields[0] is not ("staging" or "running" or "succeeded" or "failed") ||
            !Regex.IsMatch(fields[1], @"\A[a-z-]{1,32}\z") ||
            fields[2] != "-" && !Hash.IsMatch(fields[2]) || fields[3] != "-" && !Hash.IsMatch(fields[3]) ||
            fields[4] != "-" && !Commit.IsMatch(fields[4]) || fields[5] != "-" && !Version.IsMatch(fields[5]) ||
            fields.Length==7 && fields[6]!="-" && !Regex.IsMatch(fields[6],@"\A[0-9a-f]{64}\z"))
            throw new IOException("Некорректная запись состояния сборки.");
        if (reference != "-")
        {
            ComponentImageRecipe.ValidateReference(reference);
            var tag=reference[(reference.LastIndexOf(':')+1)..];
            if (!reference.EndsWith(":" + operationId.ToString("N"), StringComparison.Ordinal) &&
                !Regex.IsMatch(tag,@"\A[0-9]+(?:\.[0-9]+){2,3}_(?:no-edt|[0-9]+(?:\.[0-9]+){1,3}(?:[-+][A-Za-z0-9.-]+)?)_(?:dt|1cd)\z"))
                throw new IOException("Тег сборки не соответствует идентификатору операции.");
        }
        else if (fields[0] != "staging") throw new IOException("Не найден тег сборки.");
        var log=lines.ElementAtOrDefault(2)??"";
        TimeSpan? duration=null;
        if(log.StartsWith("@v8-ci-duration:",StringComparison.Ordinal))
        {
            var end=log.IndexOf('\n');
            if(end>=0 && long.TryParse(log[16..end],out var seconds) && seconds>=0 && seconds<=TimeSpan.MaxValue.TotalSeconds)
                duration=TimeSpan.FromSeconds(seconds);
            if(end>=0)log=log[(end+1)..];
        }
        var state = new RemoteImageBuildState(operationId, fields[0], fields[1], reference,
            Present(fields[2]), Present(fields[3]), Present(fields[4]), Present(fields[5]), log, false)
            {RunnerSha256=fields.Length==7?Present(fields[6]):null,Duration=duration};
        if(state.Status is "succeeded" or "failed")state=state with{RemovedDistributions=await ReadRemovedCacheAsync(operationId,ct)};
        return state.Status == "succeeded" ? state with { Verified = await VerifyImageAsync(state, ct),InputHashes=await ReadSharedInputHashesAsync(operationId,ct) } : state;
    }

    private async Task<bool> VerifyImageAsync(RemoteImageBuildState state, CancellationToken ct)
    {
        if (state.ImageId is null || state.RunnerCommit is null && state.RunnerSha256 is null || state.RunnerVersion is null) return false;
        var originalOperation=state.OperationId;
        var imported = await ReadImportReceiptAsync(state, ct);
        if (imported is not null) originalOperation = imported.BuildOperationId;
        if(state.Stage=="reused")
        {
            var receiptPath=(await ResolveOperationPathAsync(state.OperationId,ct))+"/reuse.json";
            var receipt=await ssh.RunAsync($"{RegularFile(receiptPath)} && head -c 16384 -- {Quote(receiptPath)}",ct);
            if(receipt.ExitCode!=0)return false;
            try
            {
                var reused=System.Text.Json.JsonSerializer.Deserialize<ReusableCiImage>(receipt.Output);
                if(reused is null||reused.OperationId==Guid.Empty||reused.ImageId!=state.ImageId||reused.RunnerSha256!=state.RunnerSha256||reused.RunnerVersion!=state.RunnerVersion||reused.RunnerCommit!=state.RunnerCommit||reused.Digest!=state.Digest)return false;
                originalOperation=reused.OperationId;
            }
            catch(System.Text.Json.JsonException){return false;}
        }
        var identity = ImageIdentity(state.Reference);
        var command = $"test \"$({identity})\" = {Quote(state.ImageId + " " + originalOperation.ToString("N"))}";
        if (imported is not null)
            command += $" && test \"$({docker} info --format {Quote("{{.ID}}")})\" = {Quote(imported.RemoteEngineId)}";
        if(state.RunnerSha256 is {} runnerHash)
            command+=$" && test \"$({docker} image inspect --format {Quote("{{index .Config.Labels \"v8-ci.runner-sha256\"}}") } {Quote(state.Reference)})\" = {Quote(runnerHash)}";
        if (state.Digest is { } digest)
            command += $" && test \"$({RegistryDigest(state.Reference)})\" = {Quote(digest)}";
        return (await ssh.RunAsync(command, ct, timeout: TimeSpan.FromMinutes(2))).ExitCode == 0;
    }

    internal static IReadOnlyDictionary<string, string> GenerateRecipe(RemoteImageInputs inputs, string runnerVersion)
    {
        if (!Enum.IsDefined(inputs.BaseFormat)) throw new ArgumentException("Выберите формат исходной базы.");
        if (inputs.RunnerFilePath is {} runnerFile)
        {
            if (string.IsNullOrWhiteSpace(runnerFile))
                throw new ArgumentException("Выберите файл v8-runner на ПК.");
            if (inputs.RunnerVersion is null || inputs.RunnerSha256 is null)
                throw new ArgumentException("Дождитесь успешной проверки файла v8-runner.");
        }
        else
        {
            ScriptAdapter.ValidateControlledBuildArguments(new Dictionary<string, string>
            {
                ["V8_RUNNER_REPOSITORY"] = inputs.RunnerRepository, ["V8_RUNNER_REV"] = inputs.RunnerRevision
            });
            if (inputs.RunnerRepository.Length == 0 || inputs.RunnerRevision.Length == 0)
                throw new ArgumentException("Укажите HTTPS-репозиторий и ревизию v8-runner.");
        }
        var settings = new DockerBuildSettings
        {
            Repository = "v8-ci-remote", RequiresEdt = inputs.Edt is not null, OnecVersion = inputs.PlatformVersion,
            EdtVersion = inputs.EdtVersion, SeedMode = inputs.BaseFormat == RemoteBaseFormat.Dump ? "server" : "file", RunnerVersion = runnerVersion
        };
        var recipe = (inputs.ServerWithoutInternet?new RecipeBuilder().GenerateRemoteOffline(settings):new RecipeBuilder().GenerateRemote(settings))
            .Where(pair => pair.Key != RecipePrefix + "build.env")
            .ToDictionary(pair => pair.Key[RecipePrefix.Length..], pair => pair.Value, StringComparer.Ordinal);
        if(inputs.ProjectName is {Length:>0} project)recipe["Dockerfile"] += $"\nLABEL {ProjectImages.Label}=\"{ProjectImages.Identity(project)}\"\n";
        return recipe;
    }


    private static IEnumerable<(RemoteImageInput Input, string Name, string Destination)> Files(RemoteImageInputs inputs, RemoteImageBuildPlan plan)
    {
        yield return (inputs.Base, inputs.BaseFormat == RemoteBaseFormat.Dump ? "base.dt" : "1Cv8.1CD", plan.BasePath);
        yield return (inputs.Platform, "platform.run", plan.PlatformPath);
        if (inputs.Edt is { } edt && plan.EdtPath is { } edtPath) yield return (edt, "edt.tar.gz", edtPath);
    }

    private static string Reference(Guid operationId, string repository) => $"{repository}:{operationId:N}";

    private static string CombinedReference(RemoteImageInputs inputs,string repository)
    {
        var tag=$"{inputs.PlatformVersion}_{(inputs.Edt is null?"no-edt":inputs.EdtVersion)}_{(inputs.BaseFormat==RemoteBaseFormat.Dump?"dt":"1cd")}";
        var reference=$"{repository}:{tag}";
        ComponentImageRecipe.ValidateReference(reference);
        return reference;
    }

    private static string? Present(string value) => value == "-" ? null : value;

    private static string RegularFile(string path) =>
        $"test -f {Quote(path)} && test -s {Quote(path)} && test \"$(realpath -e -- {Quote(path)})\" = {Quote(path)}";

    private static void ValidateLocalFile(string path, string name)
    {
        path = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !(name switch
            {
                "platform.run" => path.EndsWith(".run", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
                "base.dt" => path.EndsWith(".dt", StringComparison.OrdinalIgnoreCase),
                "edt.tar.gz" => path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase),
                _ => Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase)
            })) throw new IOException("Проверьте локальный путь и формат файла для " + name + ".");
        SeedPreparation.RequireRegular(path);
    }

    private async Task UploadInputAsync(string path, string name, string target, CancellationToken ct,IProgress<RemoteImageTransferProgress>? progress,IProgress<string>? status=null,
        ServerBaseUploadTarget? retainedBase=null,ServerInputReuse? reuse=null)
    {
        path = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (source.Length is <= 0 or > SeedPreparation.MaximumBytes) throw new IOException("Файл должен быть непустым и не превышать 16 GiB: " + name);
        SeedPreparation.RequireRegular(path);
        if (name == "edt.tar.gz")
        {
            await BuildContext.ValidateArchiveAsync(source, ct);
            source.Position = 0;
        }
        if (name == "platform.run" && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var temporary = Path.Combine(V8Ci.Gui.Storage.UserStorage.TemporaryRoot, "v8-ci-platform-" + Guid.NewGuid().ToString("N"));
            using var cleanup = Storage.TemporaryCleanup.Track(temporary, ProjectFiles.ProjectFileCleanup.File,
                "1. Временный файл платформы удаляется при закрытии файла создавшей операцией");
            using var extracted = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                128 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await BuildContext.CopyZipInstallerAsync(source, extracted, ct);
            extracted.Position = 0;
            await StageUploadAsync(extracted,name,target,ct,progress,status,reuse:reuse);
        }
        else await StageUploadAsync(source,name,target,ct,progress,status,retainedBase,reuse);
    }

    internal async Task StageUploadAsync(Stream source,string name,string target,CancellationToken ct,
        IProgress<RemoteImageTransferProgress>? progress=null,IProgress<string>? status=null,ServerBaseUploadTarget? retainedBase=null,ServerInputReuse? reuse=null)
    {
        if(!source.CanSeek||source.Length<=0)throw new IOException("Для передачи нужен непустой файл с известным размером: "+name);
        if(!target.StartsWith(root+"/ci-image-builds/",StringComparison.Ordinal))throw new IOException("Файл должен принадлежать операции сборки.");
        _=ValidateAbsolutePath(target);
        source.Position=0;
        var hash=Convert.ToHexStringLower(await SHA256.HashDataAsync(source,ct));
        source.Position=0;
        if(reuse is not null&&reuse.Bytes==source.Length&&reuse.Sha256==hash&&
            await TryStageReusedInputAsync(reuse,target,name is "base.dt" or "1Cv8.1CD",ct))
        {
            status?.Report("Файл совпадает с серверной копией, без передачи: "+name);
            return;
        }
        if(retainedBase is not null)
        {
            var path=Quote(retainedBase.Path);
            var destination=Quote(target);
            var gate=Quote(root+"/locks/inputs.lock");
            var retainedResult=await ssh.RunAsync($$"""
                # v8-ci-reuse-local-base
                set -eu
                test -f {{gate}} && test ! -L {{gate}}
                exec 7<{{gate}}; flock -s 7
                {{RetainedBaseDestinationCheck(retainedBase)}} || exit 45
                test -s {{path}} || exit 44
                actual=$(sha256sum -- {{path}}); test "${actual%% *}" = {{Quote(hash)}} || exit 44
                if ! { test "$(stat -c %a -- {{path}})" = 600 && ln -- {{path}} {{destination}} 2>/dev/null; }; then
                  if ! cp --reflink=always -- {{path}} {{destination}} 2>/dev/null; then
                    rm -f -- {{destination}}
                    available=$(LC_ALL=C df -B1 --output=avail -- {{Quote(target[..target.LastIndexOf('/')])}} | tail -n 1)
                    test "$available" -ge {{source.Length}} || exit 46
                    cp --reflink=never -- {{path}} {{destination}}
                  fi
                  chmod 600 -- {{destination}}
                fi
                """,ct,timeout:TimeSpan.FromMinutes(10));
            if(retainedResult.ExitCode==0)
            {
                status?.Report("Файл совпадает с серверной копией: "+name);
                return;
            }
            if(retainedResult.ExitCode!=44)throw new IOException("Не удалось использовать серверную копию базы: "+retainedBase.Path+" "+retainedResult.Error);
        }
        status?.Report("Передаётся: "+name);
        // The operation context is private and its worker starts only after every upload has passed verification.
        await UploadWithProgressAsync(source,name,target,ct,progress);
        await RequireAsync($"{RegularFile(target)} && test \"$(sha256sum -- {Quote(target)} | cut -d' ' -f1)\" = {Quote(hash)} && chmod {(name=="v8-runner"?"700":"600")} -- {Quote(target)}",
            "Переданный файл не прошёл серверную проверку: "+name,ct,TimeSpan.FromMinutes(10));
    }

    private async Task UploadWithProgressAsync(Stream source,string name,string target,CancellationToken ct,IProgress<RemoteImageTransferProgress>? progress)
    {
        await RequireFileStorageAsync(target,source.Length,ct);
        if(progress is null) {await ssh.UploadAsync(source,target,ct);return;}
        progress.Report(new(name,0,source.Length));
        using var measured=new ImageTransferStream(source,name,progress);
        await ssh.UploadAsync(measured,target,ct);
        progress.Report(new(name,source.Length,source.Length,true));
    }

    private async Task UploadTextAsync(string text, string path, CancellationToken ct)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(LinuxText(text)));
        await ssh.UploadAsync(source, path, ct);
    }

    private async Task RequireAsync(string command, string error, CancellationToken ct, TimeSpan? timeout = null)
    {
        if ((await ssh.RunAsync(command, ct, timeout: timeout)).ExitCode != 0) throw new IOException(error);
    }

    internal static string DesignerArguments(string login, string? password)
    {
        static string Argument(string name, string value)
        {
            if (value.Any(character => char.IsControl(character) || character is '"' or '\\'))
                throw new ArgumentException("Для проверки файловой базы логин и пароль должны быть однострочными, без кавычек и обратной косой черты.");
            return value.Length == 0 ? "" : $"{name} \"{value}\"\n";
        }
        return "DESIGNER\n/F /tmp/v8-ci-base\n/DisableStartupMessages\n/DisableStartupDialogs\n/DumpCfg /tmp/v8-ci-base/check.cf\n" +
            Argument("/N", login) + Argument("/P", password ?? "");
    }

    internal static string FileBaseValidationScript(string platformVersion) => $$"""
            mkdir -m 700 /tmp/v8-ci-base
            cp /opt/onec-ci/base-ib/1Cv8.1CD /tmp/v8-ci-base/
            if grep -q '^/P "' /run/v8-ci-designer.args; then
                printf '%s\n' 'Проверка базы с паролем через Designer: требуется доступная лицензия 1С.'
                timeout 600 1cv8 @/run/v8-ci-designer.args >/dev/null 2>&1 || { printf '%s\n' 'Не удалось проверить защищённую базу: проверьте учётные данные и лицензию 1С на сервере.'; exit 1; }
            else
            tool=/opt/1cv8/x86_64/{{platformVersion}}/ibcmd
            test -x "$tool" || { printf '%s\n' 'Для проверки файловой базы требуется ibcmd в дистрибутиве платформы.'; exit 1; }
            auth=()
            while IFS= read -r arg; do
                case "$arg" in
                    '/N "'*'"') auth+=("--user=${arg:4:${#arg}-5}");;
                esac
            done < /run/v8-ci-designer.args
            timeout 600 "$tool" infobase --db-path /tmp/v8-ci-base config save "${auth[@]}" /tmp/v8-ci-base/check.cf >/dev/null 2>&1 || { printf '%s\n' 'Не удалось прочитать файловую базу через ibcmd. Проверьте имя пользователя и файл базы.'; exit 1; }
            fi
            test -s /tmp/v8-ci-base/check.cf
            """.Replace("\r\n", "\n");

    private string ImageIdentity(string reference) =>
        $"{docker} image inspect --format '{{{{.Id}}}} {{{{index .Config.Labels \"v8-ci.build-operation\"}}}}' -- {Quote(reference)}";

    private string RegistryDigest(string reference) =>
        $"{docker} buildx imagetools inspect {Quote(reference)} | awk '$1 == \"Digest:\" && !seen++ {{ print $2 }}'";

    private string BuildScript(Guid operationId, RemoteImageInputs inputs, RemoteImageBuildPlan plan,
        (RemoteImageInput Input, string Name, string Destination)[] files,string offlineSystem="")
    {
        var script = Template("remote-image-build");
        var id = operationId.ToString("N");
        var localBase = plan.Reference;
        var policy = profile.PolicyPath;
        var overlay = $$"""
            # An existing configured server policy is optional image content.
            # A missing policy never restricts the selected platform/base/EDT composition.
            if {{RegularFile(ValidateAbsolutePath(policy))}}; then
            stage=overlay; state running
            mkdir overlay
            copy_file {{Quote(policy)}} overlay/policy.yaml
            copy_file context/v8-ci overlay/v8-ci
            cat > overlay/Dockerfile <<'DOCKERFILE'
            FROM {{localBase}}
            COPY v8-ci /usr/local/bin/v8-ci
            COPY policy.yaml /etc/v8-ci/policy.yaml
            RUN chmod 0755 /usr/local/bin/v8-ci && /usr/local/bin/v8-ci --help >/dev/null && test -s /etc/v8-ci/policy.yaml
            LABEL org.opencontainers.image.title="v8-ci CI"
            DOCKERFILE
            docker_cmd build --platform linux/amd64 {{(inputs.ServerWithoutInternet?"--pull=false --network=none":"")}} --tag "$reference" --label v8-ci.build-operation="$id" --label v8-ci.runner-sha256="$runner_sha" overlay
            fi
            """;
        var checkBase = FileBaseValidationScript(inputs.PlatformVersion);
        var verifyBase = inputs.BaseFormat == RemoteBaseFormat.File ? $$"""
            printf '%s\n' 'Проверка доступа к файловой исходной базе'
            docker_cmd run --rm --network none --cap-drop ALL --security-opt no-new-privileges \
              --mount "type=bind,src=$secret,dst=/run/v8-ci-designer.args,readonly" "$image" \
              /bin/bash -ec {{Quote(checkBase)}}
            rm -f -- "$secret"; secret=-
            """ : "";
        var edtCheck = inputs.Edt is not null ? "test -x /opt/1C/1CE/components/1cedt/1cedt;" : "test ! -e /opt/1C/1CE;";
        var seedCheck = "/opt/onec-ci/base-ib/" + files[0].Name;
        var check = $"v8-ci --version; v8-ci --help >/dev/null; test \"$(v8-runner --version)\" = \"v8-runner $1\"; test \"$(sha256sum /usr/local/bin/v8-runner | cut -d' ' -f1)\" = \"$2\"; test -x /opt/1cv8/x86_64/{inputs.PlatformVersion}/1cv8; test -s {seedCheck}; {edtCheck} test -S /tmp/.X11-unix/X99";
        var promotions = files.Where(file => file.Input.ExistingServerPath != file.Destination).Select(file =>
            $"promote {Quote("context/inputs/" + file.Name)} {Quote(file.Destination)}" +
            (file.Name is "base.dt" or "1Cv8.1CD" ? " 600 base" : ""))
            .Append($"promote context/inputs/v8-runner {Quote(plan.RunnerPath)} 700");
        var replacements = new Dictionary<string, string>
        {
            ["ID"] = Quote(id), ["REFERENCE"] = Quote(plan.Reference), ["BASE_IMAGE"] = Quote(localBase),
            ["DOCKER"] = docker,
            ["RUNNER_PLACEHOLDER"] = RecipeBuilder.RuntimeRunnerVersion, ["OVERLAY"] = overlay, ["VERIFY_BASE"] = verifyBase,
            ["RUNNER_COMMIT"]=Quote(inputs.RunnerCommit??"-"),["RUNNER_VERSION"]=Quote(inputs.RunnerVersion??"-"),
            ["RUNNER_SHA"]=Quote(inputs.RunnerSha256??"-"),
            ["OFFLINE_SYSTEM"]=offlineSystem,
            ["CACHE_CLEANUP"]=CachePruneCommand(inputs,plan,null,true),
            ["SONAR_SCANNER"]=ScannerWorkerScript(null),
            ["BUILD_ARGUMENTS"]=inputs.ServerWithoutInternet?"--pull=false --network=none --build-arg \"V8_CI_SYSTEM_IMAGE=$system_image\"":"",
            ["VERIFY_IMAGE"] = Quote(check), ["IMAGE_IDENTITY"] = ImageIdentity(plan.Reference),
            ["PUBLISH"] = "", // Only a verified image is published under its final component tag.
            ["INPUTS_BASE"]=Quote(root+"/inputs"),["INPUT_OWNER"]=Quote(InputStorageScope),
            ["LEGACY_BASE_INPUTS"]=Quote($"{root}/ci-image-inputs/{scope}"),
            ["INPUT_LOCK"]=Quote(root+"/locks/inputs.lock"),
            ["ROLLBACK_MANIFEST"]="",
            ["PROMOTE"] = string.Join('\n', promotions)+"\n"+CatalogPublication(plan.Promote(inputs))+"\n"+ServerRunnerStorage.PruneScript
        };
        return Regex.Replace(script, @"\{\{([A-Z_]+)\}\}", match => replacements[match.Groups[1].Value]);
    }

    private static string Template(string name) => DockerRecipeTemplate.Render(name, new Dictionary<string, string>(), false);

}
