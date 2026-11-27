using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public enum RemoteBaseFormat { Dump, File }

public sealed record RemoteImageInput(string LocalPath, string? ExistingServerPath = null);

public sealed record RemoteImageInputs
{
    public const string DefaultRunnerRepository = "https://github.com/Kyrales/v8-runner-rust.git";
    public RemoteBaseFormat BaseFormat { get; init; }
    public RemoteImageInput Base { get; init; } = new("");
    public RemoteImageInput Platform { get; init; } = new("");
    public RemoteImageInput? Edt { get; init; }
    public string PlatformVersion { get; init; } = "8.5.1.1522";
    public string EdtVersion { get; init; } = "2026.1.2";
    public string RunnerRepository { get; init; } = DefaultRunnerRepository;
    public string RunnerRevision { get; init; } = "develop";
    public string BaseLogin { get; init; } = "";
}

public sealed record RemoteImageBuildPlan(string Reference, string BasePath, string PlatformPath, string? EdtPath, bool RequiresPush)
{
    public string CandidateReference { get; init; } = "";
    public string? ActivationUnavailableReason { get; init; }
    public bool IsActivationEligible => RequiresPush && ActivationUnavailableReason is null;

    public RemoteImageInputs Promote(RemoteImageInputs inputs) => inputs with
    {
        Base = inputs.Base with { ExistingServerPath = BasePath },
        Platform = inputs.Platform with { ExistingServerPath = PlatformPath },
        Edt = inputs.Edt is { } edt ? edt with { ExistingServerPath = EdtPath } : null
    };
}

public sealed record RemoteImageBuildState(Guid OperationId, string Status, string Stage, string Reference,
    string? ImageId, string? Digest, string? RunnerCommit, string? RunnerVersion, string Log, bool Verified)
{
    public bool IsActivationEligible => Status == "succeeded" && Verified && Digest is not null;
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
    private readonly string root;
    private readonly string scope;
    private readonly string docker;
    private readonly bool dockerhost;

    public ServerImageBuild(IServerSsh ssh, ServerProfile profile) : this(ssh, profile, CiImageRuntime.OpenAsync) { }

    internal ServerImageBuild(IServerSsh ssh, ServerProfile profile, Func<CancellationToken, Task<Stream>> openRuntime)
    {
        this.ssh = ssh;
        this.profile = profile;
        this.openRuntime = openRuntime;
        root = "/srv/v8-ci";
        dockerhost = Uri.TryCreate(profile.ProjectUrl, UriKind.Absolute, out var project) &&
            project.Host.Equals("gitlab.kpkrs.ru", StringComparison.OrdinalIgnoreCase) &&
            project.AbsolutePath.TrimEnd('/') == "/otus/v8_ci_gitlab";
        var projectHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(profile.ProjectUrl ?? "")));
        scope = $"{profile.Id:N}/{projectHash}";
        var config = profile.DockerConfigPath ?? (dockerhost ? ServerRegistry.RegistryDockerConfig : null);
        docker = config is null ? "docker" : "docker --config " + Quote(ValidateAbsolutePath(config));
    }

    public RemoteImageBuildPlan Preview(Guid operationId, RemoteImageInputs inputs)
    {
        _ = OperationPath(operationId);
        _ = GenerateRecipe(inputs, RecipeBuilder.RuntimeRunnerVersion);
        return Describe(operationId,inputs);
    }

    internal RemoteImageBuildPlan Describe(Guid operationId, RemoteImageInputs inputs)
    {
        var baseName = inputs.BaseFormat == RemoteBaseFormat.Dump ? "base.dt" : "1Cv8.1CD";
        var unavailable = dockerhost ? (inputs.BaseFormat, inputs.PlatformVersion, inputs.Edt) switch
        {
            (RemoteBaseFormat.File, _, _) => "Текущий pipeline dockerhost требует исходную выгрузку base.dt.",
            (_, not "8.5.1.1522", _) => "Текущий pipeline dockerhost требует платформу 8.5.1.1522.",
            (_, _, null) => "Для активации на dockerhost нужна подтверждённая поддержка сборки без EDT в CI-проекте.",
            _ => null
        } : null;
        var gitlab = profile.CiProvider.Equals("GitLab", StringComparison.OrdinalIgnoreCase) && profile.ProjectUrl is not null;
        string? repository = gitlab ? RegistryRepository(profile.WorkingImage) : null;
        if (gitlab && unavailable is null && repository is null)
            unavailable = "Для публикации укажите проверенный рабочий образ проекта с адресом registry.";
        return new RemoteImageBuildPlan(CombinedReference(inputs,repository),
            Destination(operationId, inputs.Base, "ci-image-inputs", baseName),
            Destination(operationId, inputs.Platform, "platform", "platform.run"),
            inputs.Edt is { } edt ? Destination(operationId, edt, "edt", "edt.tar.gz") : null,
            repository is not null) { ActivationUnavailableReason = unavailable,CandidateReference=Reference(operationId,repository) };
    }

    public async Task<string[]> VerifyInputsAsync(RemoteImageInputs inputs, CancellationToken ct)
    {
        var plan = Preview(Guid.NewGuid(), inputs);
        var missing = new List<string>();
        foreach (var (input, _, destination) in Files(inputs, plan))
        {
            if (input.ExistingServerPath is null) continue;
            var check = await ssh.RunAsync(RegularFile(destination), ct);
            if (check.ExitCode != 0) missing.Add(destination);
        }
        return missing.ToArray();
    }

    public async Task<RemoteImageBuildState> BuildAsync(Guid operationId, RemoteImageInputs inputs, string? basePassword,
        CancellationToken ct, IProgress<string>? progress = null,IProgress<RemoteImageTransferProgress>? transferProgress=null)
    {
        var operation = OperationPath(operationId);
        if (await GetStatusAsync(operationId, ct) is { } recovered) return recovered;
        var preview = Preview(operationId, inputs);
        var plan = preview with {Reference=preview.CandidateReference};
        var files = Files(inputs, plan).ToArray();
        foreach (var (input, name, _) in files)
            if (input.ExistingServerPath is null) ValidateLocalFile(input.LocalPath, name);
        await EnsureStorageAsync(inputs, ct);
        var credentials = inputs.BaseFormat == RemoteBaseFormat.File ? DesignerArguments(inputs.BaseLogin, basePassword) : null;
        using var runtime = await openRuntime(ct);
        var context = operation + "/context";
        var created = await ssh.RunAsync($$"""
            umask 077; op={{Quote(operation)}}; parent=${op%/*};
            test "$(realpath -m -- "$parent")" = "$parent" && mkdir -p -- "$parent" || exit 45;
            test "$(realpath -e -- "$parent")" = "$parent" || exit 45;
            mkdir -m 700 -- "$op" || { test -d "$op" && exit 44; exit 45; };
            printf '%s\n' {{Quote(plan.Reference)}} > "$op/reference" &&
            printf '%s\n' {{Quote(EmptyState)}} > "$op/status.tmp" && mv -- "$op/status.tmp" "$op/status" &&
            mkdir -p -- "$op/context/inputs" "$op/context/scripts" "$op/builder" || exit 45
            """, ct);
        if (created.ExitCode == 44)
            return await GetStatusAsync(operationId, ct) ?? throw new IOException("Операция сборки уже зарезервирована на сервере.");
        if (created.ExitCode != 0) throw new IOException("Не удалось создать закрытый каталог сборки на сервере.");

        try
        {
            foreach (var (input, name, destination) in files)
            {
                progress?.Report("Передача: " + name);
                var staged = context + "/inputs/" + name;
                if (input.ExistingServerPath is null) await UploadInputAsync(input.LocalPath, name, staged, ct,transferProgress);
                else await RequireAsync($"{RegularFile(destination)} && (umask 077; cp --reflink=auto -- {Quote(destination)} {Quote(staged)})",
                    "Сохранённый вход недоступен: " + destination, ct, TimeSpan.FromMinutes(30));
            }
            progress?.Report("Передача рецепта и встроенного v8-ci");
            await UploadWithProgressAsync(runtime,"v8-ci",context+"/v8-ci",ct,transferProgress);
            foreach (var (path, contents) in GenerateRecipe(inputs, RecipeBuilder.RuntimeRunnerVersion))
                await UploadTextAsync(contents, context + "/" + path, ct);
            await UploadTextAsync(Template("remote-runner.Dockerfile"), operation + "/builder/Dockerfile", ct);
            await UploadTextAsync(BuildScript(operationId, inputs, plan, files), operation + "/build.sh", ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            try
            {
                await DiscardStagingAsync(operationId,ct);
            }
            catch (Exception saveError) when (saveError is not OperationCanceledException) { }
            throw new IOException("Не удалось подготовить удалённую сборку. " + error.Message, error);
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
        return await GetStatusAsync(operationId, ct) ?? throw new IOException("Сервер не подтвердил состояние сборки.");
    }

    public async Task DiscardStagingAsync(Guid operationId,CancellationToken ct)
    {
        var operation = Quote(OperationPath(operationId));
        var command = $$"""
            set -eu
            op={{operation}}
            test "$(realpath -e -- "$op")" = "$op" && test -O "$op"
            exec 9> "$op/worker.lock"
            flock -n 9
            IFS= read -r current < "$op/status"
            case "$current" in staging*) ;; *) exit 45;; esac
            if [ ! -d "$op/launch" ]; then mkdir -- "$op/launch"; fi
            printf 'failed\ttransfer\t-\t-\t-\t-\n' > "$op/status.tmp"
            mv -- "$op/status.tmp" "$op/status"
            rm -rf -- "$op/context" "$op/builder"
            """;
        await RequireAsync(command,"Операция уже запущена либо каталог подготовки недоступен. Обновите состояние.",ct,TimeSpan.FromMinutes(2));
    }

    public async Task<RemoteImageBuildState?> GetStatusAsync(Guid operationId, CancellationToken ct)
    {
        var operation = OperationPath(operationId);
        var result = await ssh.RunAsync($"""
            op={Quote(operation)}; test -e "$op" || exit 44;
            test "$(realpath -e -- "$op")" = "$op" && test -O "$op" || exit 45;
            if test -f "$op/finalized"; then
              test "$(realpath -e -- "$op/finalized")" = "$op/finalized" || exit 45;
              head -c 4096 -- "$op/finalized" || exit 45;
            elif test -f "$op/status" && test -f "$op/reference"; then
              head -c 2048 -- "$op/reference" && status=$(head -c 2048 -- "$op/status") || exit 45;
              case "$status" in
                running*) if test -f "$op/worker.lock" && flock -n "$op/worker.lock" -c true; then
                              status=$(head -c 2048 -- "$op/status");
                              case "$status" in running*) status=$(printf 'failed\tinterrupted\t-\t-\t-\t-');; esac;
                          fi;;
              esac;
              printf '%s\n' "$status";
            else
              printf '%s\n' '-' {Quote(EmptyState)};
            fi;
            if test -f "$op/build.log"; then tail -c 65536 -- "$op/build.log"; fi
            """, ct);
        if (result.ExitCode == 44) return null;
        if (result.ExitCode != 0) throw new IOException("Не удалось прочитать состояние операции сборки.");
        var lines = result.Output.Split('\n', 3);
        if (lines.Length < 2) throw new IOException("Некорректная запись состояния сборки.");
        var reference = lines[0];
        var fields = lines[1].Split('\t');
        if (fields.Length != 6 || fields[0] is not ("staging" or "running" or "succeeded" or "failed") ||
            !Regex.IsMatch(fields[1], @"\A[a-z-]{1,32}\z") ||
            fields[2] != "-" && !Hash.IsMatch(fields[2]) || fields[3] != "-" && !Hash.IsMatch(fields[3]) ||
            fields[4] != "-" && !Commit.IsMatch(fields[4]) || fields[5] != "-" && !Version.IsMatch(fields[5]))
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
        var state = new RemoteImageBuildState(operationId, fields[0], fields[1], reference,
            Present(fields[2]), Present(fields[3]), Present(fields[4]), Present(fields[5]), lines.ElementAtOrDefault(2) ?? "", false);
        return state.Status == "succeeded" ? state with { Verified = await VerifyImageAsync(state, ct) } : state;
    }

    private async Task<bool> VerifyImageAsync(RemoteImageBuildState state, CancellationToken ct)
    {
        if (state.ImageId is null || state.RunnerCommit is null || state.RunnerVersion is null) return false;
        var identity = ImageIdentity(state.Reference);
        var command = $"test \"$({identity})\" = {Quote(state.ImageId + " " + state.OperationId.ToString("N"))}";
        if (state.Digest is { } digest)
            command += $" && test \"$({RegistryDigest(state.Reference)})\" = {Quote(digest)}";
        return (await ssh.RunAsync(command, ct, timeout: TimeSpan.FromMinutes(2))).ExitCode == 0;
    }

    internal static IReadOnlyDictionary<string, string> GenerateRecipe(RemoteImageInputs inputs, string runnerVersion)
    {
        if (!Enum.IsDefined(inputs.BaseFormat)) throw new ArgumentException("Выберите формат исходной базы.");
        ScriptAdapter.ValidateControlledBuildArguments(new Dictionary<string, string>
        {
            ["V8_RUNNER_REPOSITORY"] = inputs.RunnerRepository, ["V8_RUNNER_REV"] = inputs.RunnerRevision
        });
        if (inputs.RunnerRepository.Length == 0 || inputs.RunnerRevision.Length == 0)
            throw new ArgumentException("Укажите HTTPS-репозиторий и ревизию v8-runner.");
        var settings = new DockerBuildSettings
        {
            Repository = "v8-ci-remote", RequiresEdt = inputs.Edt is not null, OnecVersion = inputs.PlatformVersion,
            EdtVersion = inputs.EdtVersion, SeedMode = inputs.BaseFormat == RemoteBaseFormat.Dump ? "server" : "file", RunnerVersion = runnerVersion
        };
        return new RecipeBuilder().GenerateRemote(settings)
            .Where(pair => pair.Key != RecipePrefix + "build.env")
            .ToDictionary(pair => pair.Key[RecipePrefix.Length..], pair => pair.Value, StringComparer.Ordinal);
    }

    private string OperationPath(Guid operationId) => operationId != Guid.Empty
        ? $"{root}/ci-image-builds/{scope}/{operationId:N}" : throw new ArgumentException("Не указан идентификатор сборки.");

    private string Destination(Guid operationId, RemoteImageInput input, string component, string name)
    {
        var prefix = $"{root}/{component}/{scope}/";
        var label = Uri.TryCreate(profile.ProjectUrl,UriKind.Absolute,out var project)
            ? project.AbsolutePath.TrimEnd('/').Split('/').Last() : profile.Name;
        var slug = Regex.Replace(label.ToLowerInvariant(), "[^a-z0-9_-]+", "-").Trim('-');
        if (slug.Length == 0) slug = "server";
        if (slug.Length > 36) slug = slug[..36];
        var storageKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..12];
        var shortPrefix = $"{root}/inputs/{slug}-{storageKey}/";
        if (input.ExistingServerPath is not { } existing) return $"{shortPrefix}{operationId.ToString("N")[..12]}/{name}";
        ValidateAbsolutePath(existing);
        var oldPath = existing.StartsWith(prefix,StringComparison.Ordinal) &&
            Regex.IsMatch(existing[prefix.Length..], @"\A[0-9a-f]{32}/" + Regex.Escape(name) + @"\z");
        var shortPath = Regex.IsMatch(existing, "\\A" + Regex.Escape(root + "/inputs/") +
            "[a-z0-9_-]{1,36}-" + storageKey + "/[0-9a-f]{12}/" + Regex.Escape(name) + "\\z");
        if (!oldPath && !shortPath)
            throw new ArgumentException("Сохранённый вход не принадлежит этому серверу и CI-проекту.");
        return existing;
    }

    private static IEnumerable<(RemoteImageInput Input, string Name, string Destination)> Files(RemoteImageInputs inputs, RemoteImageBuildPlan plan)
    {
        yield return (inputs.Base, inputs.BaseFormat == RemoteBaseFormat.Dump ? "base.dt" : "1Cv8.1CD", plan.BasePath);
        yield return (inputs.Platform, "platform.run", plan.PlatformPath);
        if (inputs.Edt is { } edt && plan.EdtPath is { } edtPath) yield return (edt, "edt.tar.gz", edtPath);
    }

    private static string Reference(Guid operationId, string? repository) => $"{repository ?? "v8-ci-remote"}:{operationId:N}";

    private static string CombinedReference(RemoteImageInputs inputs,string? repository)
    {
        var tag=$"{inputs.PlatformVersion}_{(inputs.Edt is null?"no-edt":inputs.EdtVersion)}_{(inputs.BaseFormat==RemoteBaseFormat.Dump?"dt":"1cd")}";
        var reference=$"{repository ?? "v8-ci-remote"}:{tag}";
        ComponentImageRecipe.ValidateReference(reference);
        return reference;
    }

    private static string? RegistryRepository(string? workingImage)
    {
        if (string.IsNullOrWhiteSpace(workingImage)) return null;
        ComponentImageRecipe.ValidateReference(workingImage);
        var repository = workingImage.Split('@', 2)[0];
        var slash = repository.LastIndexOf('/');
        var colon = repository.LastIndexOf(':');
        if (slash < 0) return null;
        if (colon > slash) repository = repository[..colon];
        var host = repository.Split('/', 2)[0];
        if (!host.Contains('.') && !host.Contains(':') && host != "localhost") return null;
        return repository;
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

    private async Task UploadInputAsync(string path, string name, string target, CancellationToken ct,IProgress<RemoteImageTransferProgress>? progress)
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
            var temporary = Path.Combine(Path.GetTempPath(), "v8-ci-platform-" + Guid.NewGuid().ToString("N"));
            using var extracted = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                128 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            await BuildContext.CopyZipInstallerAsync(source, extracted, ct);
            extracted.Position = 0;
            await UploadWithProgressAsync(extracted,name,target,ct,progress);
        }
        else await UploadWithProgressAsync(source,name,target,ct,progress);
    }

    private async Task UploadWithProgressAsync(Stream source,string name,string target,CancellationToken ct,IProgress<RemoteImageTransferProgress>? progress)
    {
        if(progress is null) {await ssh.UploadAsync(source,target,ct);return;}
        progress.Report(new(name,0,source.Length));
        using var measured=new ImageTransferStream(source,name,progress);
        await ssh.UploadAsync(measured,target,ct);
        progress.Report(new(name,source.Length,source.Length,true));
    }

    private async Task UploadTextAsync(string text, string path, CancellationToken ct)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await ssh.UploadAsync(source, path, ct);
    }

    private async Task RequireAsync(string command, string error, CancellationToken ct, TimeSpan? timeout = null)
    {
        if ((await ssh.RunAsync(command, ct, timeout: timeout)).ExitCode != 0) throw new IOException(error);
    }

    private static string DesignerArguments(string login, string? password)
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

    private string ImageIdentity(string reference) =>
        $"{docker} image inspect --format '{{{{.Id}}}} {{{{index .Config.Labels \"v8-ci.build-operation\"}}}}' -- {Quote(reference)}";

    private string RegistryDigest(string reference) =>
        $"{docker} buildx imagetools inspect {Quote(reference)} | awk '$1 == \"Digest:\" && !seen++ {{ print $2 }}'";

    private string BuildScript(Guid operationId, RemoteImageInputs inputs, RemoteImageBuildPlan plan,
        (RemoteImageInput Input, string Name, string Destination)[] files)
    {
        var script = Template("remote-image-build");
        var id = operationId.ToString("N");
        var localBase = plan.RequiresPush && dockerhost ? "v8-ci-remote-base:" + id : plan.Reference;
        var policy = dockerhost && profile.PolicyPath == "/srv/v8-ci/policy.yaml"
            ? "/srv/v8-ci-gitlab/tools/v8-ci-policy.yaml" : profile.PolicyPath;
        var seed=inputs.BaseFormat==RemoteBaseFormat.Dump?"base.dt":"1Cv8.1CD";
        var overlayEdt=inputs.Edt is null?"test ! -e /opt/1C/1CE":"test -d /opt/1C/1CE";
        var overlay = plan.RequiresPush && dockerhost ? $$"""
            stage=overlay; state running
            {{RegularFile(ValidateAbsolutePath(policy))}}
            mkdir overlay
            cp -- {{Quote(policy)}} overlay/policy.yaml
            cp -- context/v8-ci overlay/v8-ci
            cat > overlay/Dockerfile <<'DOCKERFILE'
            FROM {{localBase}}
            COPY v8-ci /usr/local/bin/v8-ci
            COPY policy.yaml /etc/v8-ci/policy.yaml
            RUN chmod 0755 /usr/local/bin/v8-ci && /usr/local/bin/v8-ci --help >/dev/null && test -s /etc/v8-ci/policy.yaml && test -s /opt/onec-ci/base-ib/{{seed}} && test -x /opt/1cv8/x86_64/{{inputs.PlatformVersion}}/ibcmd && {{overlayEdt}}
            LABEL org.opencontainers.image.title="v8_ci_gitlab CI"
            DOCKERFILE
            docker_cmd build --platform linux/amd64 --tag "$reference" --label v8-ci.build-operation="$id" overlay
            """ : "";
        var verifyBase = inputs.BaseFormat == RemoteBaseFormat.File ? """
            printf '%s\n' 'Проверка доступа к файловой исходной базе'
            docker_cmd run --rm --network none --cap-drop ALL --security-opt no-new-privileges \
              --mount "type=bind,src=$secret,dst=/run/v8-ci-designer.args,readonly" "$image" \
              /bin/bash -ec 'mkdir -m 700 /tmp/v8-ci-base; cp /opt/onec-ci/base-ib/1Cv8.1CD /tmp/v8-ci-base/; timeout 600 1cv8 @/run/v8-ci-designer.args >/dev/null 2>&1; test -s /tmp/v8-ci-base/check.cf'
            rm -f -- "$secret"; secret=-
            """ : "";
        var edtCheck = inputs.Edt is not null ? "test -x /opt/1C/1CE/components/1cedt/1cedt;" : "test ! -e /opt/1C/1CE;";
        var seedCheck = "/opt/onec-ci/base-ib/" + files[0].Name;
        var check = $"v8-ci --version; v8-ci --help >/dev/null; test \"$(v8-runner --version)\" = \"v8-runner $1\"; test -x /opt/1cv8/x86_64/{inputs.PlatformVersion}/1cv8; test -s {seedCheck}; {edtCheck} test -S /tmp/.X11-unix/X99";
        var promotions = files.Where(file => file.Input.ExistingServerPath is null).Select(file =>
            $"promote {Quote("context/inputs/" + file.Name)} {Quote(file.Destination)}");
        var replacements = new Dictionary<string, string>
        {
            ["ID"] = Quote(id), ["REFERENCE"] = Quote(plan.Reference), ["BASE_IMAGE"] = Quote(localBase),
            ["DOCKER"] = docker, ["REPOSITORY"] = Quote(inputs.RunnerRepository), ["REVISION"] = Quote(GitRevision(inputs.RunnerRevision)),
            ["RUNNER_PLACEHOLDER"] = RecipeBuilder.RuntimeRunnerVersion, ["OVERLAY"] = overlay, ["VERIFY_BASE"] = verifyBase,
            ["VERIFY_IMAGE"] = Quote(check), ["IMAGE_IDENTITY"] = ImageIdentity(plan.Reference),
            ["PUBLISH"] = "", // Only a verified image is published under its final component tag.
            ["PROMOTE"] = string.Join('\n', promotions)
        };
        return Regex.Replace(script, @"\{\{([A-Z_]+)\}\}", match => replacements[match.Groups[1].Value]);
    }

    private static string Template(string name) => DockerRecipeTemplate.Render(name, new Dictionary<string, string>(), false);

    private static string GitRevision(string revision) => Version.IsMatch(revision) ? "refs/tags/v" + revision : revision;
}
