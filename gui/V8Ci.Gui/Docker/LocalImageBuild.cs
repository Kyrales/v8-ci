using System.IO;
using System.Text;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed record LocalBuildTarget(LocalProjectKey Project, string? Profile, LocalDesktopInfo Desktop,
    OperationSnapshot Owner, string FinalReference, string? OldFinalImageId)
{
    public LocalImageBinding? OriginalBinding { get; init; }
    public bool ProjectSelection { get; init; }
    public bool ForServer { get; init; }
}
public sealed record LocalBuildProgress(string Stage, string Message, long? Bytes = null, long? TotalBytes = null);
public sealed record LocalApplyResult(bool Applied, bool Uncertain, string Message);
public sealed record LocalImageBuildResult(DockerImage? Candidate, string FinalReference, bool Verified, bool Uncertain,
    string? Error, TimeSpan Duration)
{
    public LocalApplyResult? Application { get; init; }
    public LocalBuildTarget? Target { get; init; }
    public RemoteImageInputs? Composition { get; init; }
    public string? InputFingerprint { get; init; }
    public Guid? BuildOperationId { get; init; }
}

public sealed class LocalImageBuild
{
    private readonly string executable;
    private readonly OperationRegistry registry;
    private readonly IReadOnlyDictionary<string,string>? probeEnvironment;
    private readonly Func<RemoteImageInputs,CancellationToken,IProgress<OfflinePreparationProgress>?,Task<RunnerDownload>> prepareRunner;
    public event Action<CliOutput>? Output;

    public LocalImageBuild(string executable, OperationRegistry registry) : this(executable, registry, null, RunnerReleaseDownload.PrepareAsync) { }
    internal LocalImageBuild(string executable, OperationRegistry registry, IReadOnlyDictionary<string,string>? probeEnvironment,
        Func<RemoteImageInputs,CancellationToken,IProgress<OfflinePreparationProgress>?,Task<RunnerDownload>> prepareRunner)
    { this.executable = executable; this.registry = registry; this.probeEnvironment = probeEnvironment; this.prepareRunner = prepareRunner; }

    public async Task<LocalImageBuildResult> BuildAndApplyAsync(LocalBuildTarget target, RemoteImageInputs inputs, string? basePassword,
        IProgress<LocalBuildProgress> progress, Func<LocalImageBuildResult,CancellationToken,Task<LocalApplyResult>> apply, CancellationToken ct,
        LocalServerImageArtifact? reusable = null)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string? workspace = null;
        IDisposable? workspaceCleanup = null;
        var reserved = false; var uncertain = false; var verified = false;
        DockerImage? candidate = null;
        LocalApplyResult? applied = null;
        string? inputFingerprint = null;
        ComponentBuildCheckpoint? checkpoint = null;
        void Stage(string stage, string message) { progress.Report(new(stage, message)); Output?.Invoke(new(CliOutputStream.StandardOutput, message)); }
        void Save(ComponentBuildCheckpoint value) { registry.RecordComponentCheckpoint(target.Owner.Id, value); checkpoint = value; }
        try
        {
            ct.ThrowIfCancellationRequested();
            _ = ServerImageBuild.GenerateRecipe(inputs, RecipeBuilder.RuntimeRunnerVersion);
            var desktop = await new LocalDesktop(executable, registry, probeEnvironment).ProbeAsync(target.Owner, ct);
            if (desktop.Identity != target.Desktop.Identity || desktop.EngineId != target.Desktop.EngineId) throw new IOException("Docker Engine изменился перед сборкой.");
            var client = new DockerClient(executable, target.Owner, probeEnvironment);
            if ((await client.FindTagAsync(desktop.Identity.Context, target.FinalReference, ct))?.Id != target.OldFinalImageId)
                throw new IOException("Итоговый тег изменился перед сборкой.");
            var reference = "v8-ci-current-pc:" + target.Owner.Id.ToString("N");
            workspace = ComponentImageRecipe.CreateWorkspace();
            workspaceCleanup = Storage.TemporaryCleanup.Track(workspace, ProjectFiles.ProjectFileCleanup.Directory,
                "1. Рабочий каталог сборки Docker удаляется после подтверждённого завершения; при неизвестном результате сохраняется для проверки");
            Stage("validate", "Проверка файлов на ПК");
            var hashes = target.Owner.FileHashes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            var sourcePaths = new[] { inputs.Base.LocalPath, inputs.Platform.LocalPath, inputs.Edt?.LocalPath, inputs.RunnerFilePath }.OfType<string>()
                .Select(path => Path.GetFullPath(path, target.Owner.Project.RepositoryPath)).ToArray();
            foreach (var source in sourcePaths)
            {
                SeedPreparation.RequireRegular(source);
                hashes[source] = await ReadinessService.HashAsync(source, ct) ?? throw new IOException("Не найден исходный файл образа: " + source);
            }
            var environment = DockerRuntime.CreateHostEnvironment(target.Owner.Environment);
            if (target.Owner.Environment.TryGetValue("ONEC_HASP_SERVER", out var licenseServer)) environment["ONEC_HASP_SERVER"] = licenseServer;
            var owner = new OperationSnapshot(target.Owner.Id, target.Owner.Project, OperationKind.DockerBuild, executable, [], target.Owner.WorkingDirectory,
                environment, target.Owner.LockedPaths.Concat(sourcePaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                target.Owner.SensitiveValues.Concat(string.IsNullOrEmpty(basePassword) ? [] : new[] { basePassword }).ToArray(), hashes,
                dockerImageReference: reference, resourceKeys: target.Owner.ResourceKeys.Concat(new[] { reference, target.FinalReference, reusable?.Image.Reference }.OfType<string>()
                    .Select(value => DockerResourceIdentity.Key(desktop.Identity.Endpoint, value))).Distinct(StringComparer.Ordinal).ToArray(),
                dockerEndpoint: desktop.Identity.Endpoint, dockerContext: desktop.Identity.Context);
            target = target with { Owner = owner };
            await registry.ReserveAsync(owner, ct); reserved = true;
            Save(new(workspace, reference, target.FinalReference, target.OldFinalImageId, null, ComponentBuildPhase.Preparing, []) { ContextFingerprint = desktop.Identity.Fingerprint });
            Stage("prepare", "Подготовка контекста и v8-runner на ПК");
            using var runner = await prepareRunner(inputs.RunnerCommit is { } commit ? inputs with { RunnerRevision = commit } : inputs,
                ct, new Progress<OfflinePreparationProgress>(value => progress.Report(new("prepare", value.State, value.Bytes, value.Total > 0 ? value.Total : null))));
            if (inputs.RunnerCommit is not null && (runner.Commit != inputs.RunnerCommit || runner.Version != inputs.RunnerVersion || runner.Sha256 != inputs.RunnerSha256))
                throw new IOException("Выбранный v8-runner не соответствует сохранённой версии и контрольной сумме.");
            inputs = inputs with { RunnerCommit = string.IsNullOrEmpty(runner.Commit) ? null : runner.Commit,
                RunnerVersion = runner.Version, RunnerSha256 = runner.Sha256, RunnerLocalPath = runner.LocalPath };
            await registry.AddComponentInputLeasesAsync(owner.Id, new Dictionary<string,string?> { [runner.LocalPath] = runner.Sha256 }, ct);
            var context = await PrepareContextAsync(owner.Project, inputs, runner.LocalPath, runner.Version, ct, workspace);
            if(target.ForServer||reusable is not null)
                inputFingerprint = await LocalServerImageArtifact.FingerprintAsync(context, ct, inputs);
            if (reusable is not null && reusable.Fingerprint == inputFingerprint && reusable.Desktop.Identity == desktop.Identity &&
                reusable.Desktop.EngineId == desktop.EngineId &&
                (await client.FindTagAsync(desktop.Identity.Context, reusable.Image.Reference, ct))?.Id == reusable.Image.Id)
            {
                candidate = reusable.Image;
                verified = true;
                Stage("verify", "Состав CI-образа не изменился. Используется готовый локальный образ.");
                Save(checkpoint! with { CandidateId = candidate.Id, Phase = ComponentBuildPhase.Checking });
                var completed = new LocalImageBuildResult(candidate, target.FinalReference, true, false, null, watch.Elapsed)
                { Target = target, Composition = inputs, InputFingerprint = inputFingerprint, BuildOperationId = reusable.BuildOperationId };
                applied = await apply(completed, ct);
                uncertain = applied.Uncertain;
                if (applied.Applied)
                {
                    var promoted = await client.InspectAsync(desktop.Identity.Context, target.FinalReference, ct);
                    if (promoted.Id != candidate.Id) throw new IOException("Итоговый тег изменился при повторном использовании образа.");
                    registry.RecordDockerImage(owner.Id, promoted);
                    Save(checkpoint! with { Phase = ComponentBuildPhase.Promoted });
                }
                return completed with { Application = applied, Uncertain = uncertain, Error = applied.Applied ? null : applied.Message, Duration = watch.Elapsed };
            }
            if(target.ForServer)
            {
                Stage("prepare","Проверка места в Docker на ПК");
                await LocalBuildStorage.RequireDockerSpaceAsync(executable,registry,owner,desktop,inputs,Save,checkpoint!,ct,probeEnvironment);
            }
            await File.AppendAllTextAsync(Path.Combine(context, "Dockerfile"), $"\nLABEL v8-ci.build-operation=\"{owner.Id:N}\" v8-ci.runner-sha256=\"{runner.Sha256}\"\n", ct);
            Save(checkpoint! with { Phase = ComponentBuildPhase.Building });
            Stage("build", "Сборка Docker-образа");
            using var build = new DockerOperation(executable, registry, probeEnvironment);
            build.Output += line => Output?.Invoke(line);
            var knownRuntimeFailure = false;
            var result = await build.BuildReservedAsync(owner, desktop.Identity.Context,
                new(reference, context, Path.Combine(context, "Dockerfile"), false, false), async (image, token) =>
                {
                    candidate = image;
                    Save(checkpoint! with { CandidateId = image.Id, Phase = ComponentBuildPhase.Checking });
                    Stage("verify", "Проверка собранного образа");
                    var runtimeName = "v8-ci-component-" + owner.Id.ToString("N") + "-" + Guid.NewGuid().ToString("N")[..8];
                    Save(checkpoint! with { RuntimeContainerName = runtimeName });
                    try
                    {
                        await VerifyRuntimeAsync(target, inputs, runner, image, workspace, basePassword, runtimeName, token);
                        Save(checkpoint! with { RuntimeContainerName = null });
                    }
                    catch (LocalDockerCommandException error) when (!error.Uncertain)
                    { knownRuntimeFailure = true; Save(checkpoint! with { RuntimeContainerName = null }); throw; }
                    verified = true;
                    var completed = new LocalImageBuildResult(image, target.FinalReference, true, false, null, watch.Elapsed)
                        { Target = target, Composition = inputs, InputFingerprint = inputFingerprint, BuildOperationId = owner.Id };
                    applied = await apply(completed, token);
                    if (applied.Uncertain) throw new IOException(applied.Message);
                    if (!applied.Applied) return image;
                    var promoted = await client.InspectAsync(desktop.Identity.Context, target.FinalReference, token);
                    if(promoted.Id!=image.Id)throw new IOException("Итоговый тег изменился после сохранения.");
                    if(reference!=target.FinalReference)
                    {
                        var cleanupStarted=false;
                        try
                        {
                            var temporary=await client.InspectAsync(desktop.Identity.Context,reference,token);
                            var label=await new DockerRuntime(executable,probeEnvironment).ProbeAsync(owner,
                                ["--context",desktop.Identity.Context,"image","inspect",reference,"--format","{{index .Config.Labels \"v8-ci.build-operation\"}}"],token);
                            if(temporary.Id!=image.Id || label.Trim()!=owner.Id.ToString("N"))
                                throw new IOException("Временный тег сборки изменился. Очистка остановлена.");
                            cleanupStarted=true;
                            await LocalDockerCommand.RunAsync(executable,registry,owner,desktop,["image","rm","--no-prune",reference],token,probeEnvironment);
                        }
                        catch(Exception error) when(error is IOException and not LocalDockerCommandException {Uncertain:true} ||
                            error is TimeoutException&&!cleanupStarted)
                        {
                            Output?.Invoke(new(CliOutputStream.StandardError,"Образ применён, но временный тег "+reference+" не очищен: "+error.Message));
                        }
                    }
                    Save(checkpoint! with { Phase = ComponentBuildPhase.Promoted });
                    return promoted;
                }, ct);
            if (!result.Succeeded)
            {
                uncertain = result.Uncertain && !knownRuntimeFailure;
                return new(candidate, target.FinalReference, verified, uncertain, applied?.Message ?? result.FailureMessage ??
                    (knownRuntimeFailure ? "Проверка содержимого образа не прошла. Подробности в журнале." : "Docker не подтвердил завершение сборки."), watch.Elapsed) { Application = applied, Target = target };
            }
            return new(candidate, target.FinalReference, verified, false, null, watch.Elapsed)
                { Application = applied, Target = target, Composition = inputs, InputFingerprint = inputFingerprint, BuildOperationId = owner.Id };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OperationCanceledException or TimeoutException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException)
        {
            uncertain = reserved && checkpoint?.Phase is not ComponentBuildPhase.Preparing;
            return new(candidate, target.FinalReference, verified, uncertain,
                error is OperationCanceledException ? "Сборка отменена; состояние операции проверяется отдельно." : error.Message, watch.Elapsed) { Application = applied, Target = target };
        }
        finally
        {
            workspaceCleanup?.Dispose();
            if (reserved) registry.FinishComponentOperation(target.Owner.Id, applied?.Applied == true && !uncertain ? 0 : 1, uncertain);
            if (!uncertain && workspace is not null)
                await BuildContext.ClearPreparedAsync(workspace, registry.GetLockedPaths(), CancellationToken.None);
        }
    }

    private async Task VerifyRuntimeAsync(LocalBuildTarget target, RemoteImageInputs inputs, RunnerDownload runner, DockerImage image, string workspace, string? basePassword, string runtimeName, CancellationToken ct)
    {
        var args = new List<string> { "run", "--rm", "--name", runtimeName, "--network", "none", "--cap-drop", "ALL", "--security-opt", "no-new-privileges" };
        var script = "v8-ci --version; v8-ci --help >/dev/null; test \"$(v8-runner --version)\" = 'v8-runner " + runner.Version + "'; " +
            "test \"$(sha256sum /usr/local/bin/v8-runner | cut -d' ' -f1)\" = '" + runner.Sha256 + "'; " +
            "test -x /opt/1cv8/x86_64/" + inputs.PlatformVersion + "/1cv8; test -S /tmp/.X11-unix/X99; " +
            (inputs.Edt is null ? "test ! -e /opt/1C/1CE; " : "test -x /opt/1C/1CE/components/1cedt/1cedt; ") +
            "test -s /opt/onec-ci/base-ib/" + (inputs.BaseFormat == RemoteBaseFormat.Dump ? "base.dt" : "1Cv8.1CD") + "; ";
        if (inputs.BaseFormat == RemoteBaseFormat.File)
        {
            var secret = Path.Combine(workspace, "base-check.args");
            await File.WriteAllTextAsync(secret, ServerImageBuild.DesignerArguments(inputs.BaseLogin, basePassword), ct);
            args.AddRange(["--mount", "type=bind,src=" + secret + ",dst=/run/v8-ci-designer.args,readonly"]);
            script += ServerImageBuild.FileBaseValidationScript(inputs.PlatformVersion);
        }
        if (target.Owner.Environment.ContainsKey("ONEC_HASP_SERVER")) args.AddRange(["--env", "ONEC_HASP_SERVER"]);
        args.Add(image.Id); args.AddRange(["/bin/bash", "-ec", script]);
        // Let the inner 600-second 1C check report its terminal result before the transport deadline.
        await LocalDockerCommand.RunAsync(executable, registry, target.Owner, target.Desktop, args, ct, probeEnvironment,
            line => Output?.Invoke(line), TimeSpan.FromMinutes(12));
    }
    public static string Reference(RemoteImageInputs inputs, string repository)
    {
        if(!Enum.IsDefined(inputs.BaseFormat) || !System.Text.RegularExpressions.Regex.IsMatch(inputs.PlatformVersion,@"\A8\.[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\z") ||
            inputs.Edt is not null && !System.Text.RegularExpressions.Regex.IsMatch(inputs.EdtVersion,@"\A[0-9]+(?:\.[0-9]+){1,3}\z"))
            throw new ArgumentException("Укажите полную версию платформы и версию EDT, если он включён.");
        ServerImageTarget.ValidateQualifiedRepository(repository);
        var reference = $"{repository}:{inputs.PlatformVersion}_{(inputs.Edt is null ? "no-edt" : inputs.EdtVersion)}_{(inputs.BaseFormat == RemoteBaseFormat.Dump ? "dt" : "1cd")}";
        ComponentImageRecipe.ValidateReference(reference);
        return reference;
    }

    internal static async Task<string> PrepareContextAsync(ProjectIdentity project, RemoteImageInputs inputs,
        string runnerPath, string runnerVersion, CancellationToken ct, string? contextRoot = null)
    {
        var recipe = ServerImageBuild.GenerateRecipe(inputs with { ServerWithoutInternet = false, ProjectName = project.Name }, runnerVersion);
        var settings = new DockerBuildSettings { PlatformDistribution = inputs.Platform.LocalPath,
            EdtDistribution = inputs.Edt?.LocalPath ?? "", RequiresEdt = inputs.Edt is not null,
            RunnerDistribution = runnerPath, RunnerVersion = runnerVersion, SeedPath = inputs.Base.LocalPath,
            SeedMode = inputs.BaseFormat == RemoteBaseFormat.Dump ? "server" : "file",
            ContextDirectory = contextRoot ?? ".v8-ci/docker/context" };
        var directory = await BuildContext.PrepareAsync(project, settings, ct).ConfigureAwait(false);
        try
        {
            foreach (var (relative, content) in recipe)
            {
                var path = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
            }
            return directory;
        }
        catch
        {
            await BuildContext.ClearPreparedAsync(directory, new HashSet<string>(), CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
