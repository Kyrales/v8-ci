using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Execution;

public sealed class ReadinessResult
{
    private readonly OperationSnapshot snapshot;
    private readonly DockerRuntime? docker;
    private readonly DockerExecutionIdentity? dockerIdentity;
    private readonly DockerExecutionIdentity? sonarIdentity;
    public OperationSnapshot PreparedSnapshot { get; }
    public bool CanRun { get; }
    public DockerExecutionIdentity? UpdatedDockerImage { get; init; }
    public IReadOnlyList<string> Diagnostics { get; }
    public IReadOnlyList<string> TechnicalDiagnostics { get; init; } = [];
    public IReadOnlyDictionary<string, string?> FileHashes => PreparedSnapshot.FileHashes;
    public string? ExecutableHash { get; }
    public string? DockerContext => ReadinessService.Argument(PreparedSnapshot.Arguments, "--docker-context");
    public string? DockerEndpoint => ReadinessService.Argument(PreparedSnapshot.Arguments, "--expected-docker-endpoint");
    public string? DockerImageId => ReadinessService.Argument(PreparedSnapshot.Arguments, "--expected-docker-image-id");
    internal ReadinessResult(OperationSnapshot snapshot, bool ready, IReadOnlyList<string> diagnostics, string? executableHash,
        OperationSnapshot? prepared = null, DockerRuntime? docker = null, DockerExecutionIdentity? dockerIdentity = null, DockerExecutionIdentity? sonarIdentity = null)
    { this.snapshot = snapshot; PreparedSnapshot = prepared ?? snapshot; this.docker = docker; this.dockerIdentity = dockerIdentity; this.sonarIdentity = sonarIdentity;
        CanRun = ready; Diagnostics = Array.AsReadOnly(diagnostics.ToArray()); ExecutableHash = executableHash; }

    public async Task<bool> IsCurrentAsync(OperationSnapshot candidate, CancellationToken ct)
    {
        if (!CanRun || !(ReferenceEquals(snapshot, candidate) || ReferenceEquals(PreparedSnapshot, candidate)) || !await ReadinessService.FilesMatchAsync(candidate, ct).ConfigureAwait(false)) return false;
        try { return await ReadinessService.HashAsync(candidate.Executable, ct).ConfigureAwait(false) == ExecutableHash &&
            (docker is null || (dockerIdentity is null || await docker.IsCurrentAsync(PreparedSnapshot, dockerIdentity, ct).ConfigureAwait(false)) &&
                (sonarIdentity is null || await docker.IsCurrentAsync(PreparedSnapshot, sonarIdentity, ct).ConfigureAwait(false))); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}

public sealed class ReadinessService(DockerRuntime? dockerRuntime = null)
{
    internal Task<bool> IsDockerImageCurrentAsync(OperationSnapshot snapshot, DockerExecutionIdentity image, CancellationToken ct)
        => (dockerRuntime ?? new DockerRuntime(DockerRuntime.LocateExecutable(snapshot.Environment))).IsCurrentAsync(snapshot, image, ct);
    public async Task<ReadinessResult> CheckAsync(OperationSnapshot snapshot, CancellationToken ct, Func<CliInvocation, Task>? invocationStarted = null)
    {
        string? executableHash = null;
        string Redact(string detail)
        {
            foreach (var secret in snapshot.SensitiveValues.Where(value => value.Length > 0).OrderByDescending(value => value.Length))
                detail = detail.Replace(secret, "[скрыто]", StringComparison.Ordinal);
            return detail;
        }
        ReadinessResult Failed(string diagnostic, Exception? error = null)
        {
            var message = Redact(diagnostic);
            return new(snapshot, false, [message], executableHash)
            {
                TechnicalDiagnostics = error?.Data[DockerRuntime.ProbeDiagnosticKey] is string details
                    ? [message, Redact(details)] : [message]
            };
        }
        if (!snapshot.ConfigurationReady) return Failed("Сохраните настройки, устраните ошибки и подтвердите политику хоста.");
        try
        {
            if (!await FilesMatchAsync(snapshot, ct).ConfigureAwait(false)) return Failed("Файлы проекта изменились. Перечитайте настройки и повторите проверку.");
            var compatibility = await new CliCompatibility().CheckAsync(snapshot, ct).ConfigureAwait(false);
            executableHash = compatibility.ExecutableHash;
            if (!compatibility.CanRun) return new(snapshot, false, compatibility.Diagnostics, executableHash);
            var prepared = snapshot; DockerExecutionIdentity? identity = null; DockerExecutionIdentity? scannerIdentity = null; DockerRuntime? docker = null;
            if (snapshot.DockerImageReference is { } image)
            {
                docker = dockerRuntime ?? new DockerRuntime(DockerRuntime.LocateExecutable(snapshot.Environment));
                identity = await docker.InspectAsync(snapshot, Argument(snapshot.Arguments, "--docker-context"), image, ct).ConfigureAwait(false);
                if (Argument(snapshot.Arguments, "--expected-docker-endpoint") is { } expectedEndpoint && identity.Endpoint != expectedEndpoint)
                    return Failed("Изменилось подключение Docker. Откройте раздел «Серверы» и выберите образ в нужном подключении.");
                if (Argument(snapshot.Arguments, "--expected-docker-image-id") is { } expectedImage && identity.ImageId != expectedImage)
                    return new(snapshot, false, ["Образ под этим именем пересобран или обновлён вне GUI. Подтвердите использование новой сборки при проверке запуска."], executableHash)
                    { UpdatedDockerImage = identity };
                var args = snapshot.Arguments.ToList();
                void Set(string flag, string value) { var index = args.IndexOf(flag); if (index < 0) args.AddRange([flag, value]); else args[index + 1] = value; }
                Set("--docker-context", identity.Context); Set("--expected-docker-endpoint", identity.Endpoint); Set("--expected-docker-image-id", identity.ImageId);
                prepared = new(snapshot.Id, snapshot.Project, snapshot.Kind, snapshot.Executable, args, snapshot.WorkingDirectory, snapshot.Environment,
                    snapshot.LockedPaths, snapshot.SensitiveValues, snapshot.FileHashes, snapshot.ConfigurationReady, snapshot.DockerImageReference,
                    snapshot.ResourceKeys.Append(V8Ci.Gui.Docker.DockerResourceIdentity.Key(identity.Endpoint, image)).Distinct(StringComparer.Ordinal).ToArray(), identity.Endpoint, snapshot.CancelProcessTree, snapshot.DockerContext, snapshot.StageSelection) { GitBranchName = snapshot.GitBranchName, SonarScannerImageReference = snapshot.SonarScannerImageReference };
            }
            if (snapshot.SonarScannerImageReference is { } scannerImage)
            {
                docker ??= dockerRuntime ?? new DockerRuntime(DockerRuntime.LocateExecutable(snapshot.Environment));
                try
                {
                    scannerIdentity = await docker.InspectAsync(snapshot, Argument(snapshot.Arguments, "--sonar-docker-context"), scannerImage, ct).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or TimeoutException)
                {
                    return Failed($"Ошибка проверки образа SonarScanner. {error.Message}", error);
                }
                if (Argument(snapshot.Arguments, "--expected-sonar-docker-endpoint") is { } scannerEndpoint && scannerIdentity.Endpoint != scannerEndpoint ||
                    Argument(snapshot.Arguments, "--expected-sonar-docker-image-id") is { } scannerId && scannerIdentity.ImageId != scannerId)
                    return Failed("Docker context или образ SonarScanner изменился. Повторите проверку.");
                var args = prepared.Arguments.ToList();
                void Set(string flag, string value) { var index = args.IndexOf(flag); if (index < 0) args.AddRange([flag, value]); else args[index + 1] = value; }
                Set("--sonar-docker-context", scannerIdentity.Context); Set("--expected-sonar-docker-endpoint", scannerIdentity.Endpoint); Set("--expected-sonar-docker-image-id", scannerIdentity.ImageId);
                prepared = new OperationSnapshot(prepared.Id, prepared.Project, prepared.Kind, prepared.Executable, args, prepared.WorkingDirectory, prepared.Environment,
                    prepared.LockedPaths, prepared.SensitiveValues, prepared.FileHashes, prepared.ConfigurationReady, prepared.DockerImageReference,
                    prepared.ResourceKeys, prepared.DockerEndpoint, prepared.CancelProcessTree, prepared.DockerContext, prepared.StageSelection)
                    { GitBranchName = prepared.GitBranchName, SonarScannerImageReference = scannerImage };
            }
            var validation = ValidationSnapshot(prepared);
            var invocation = await new CliClient().StartAsync(validation, ct).ConfigureAwait(false);
            var diagnostics = new Queue<string>(); var finished = false; int? reportedExit = null; var badProtocol = false;
            try
            {
                if (invocationStarted is not null) await invocationStarted(invocation).ConfigureAwait(false);
                await foreach (var line in invocation.Output.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (line.Stream == CliOutputStream.StandardError)
                    {
                        if (diagnostics.Count == 50) diagnostics.Dequeue();
                        diagnostics.Enqueue(line.Text.Length <= 2000 ? line.Text : "Длинная строка диагностики: откройте журнал проверки.");
                        continue;
                    }
                    try
                    {
                        using var parsed = JsonDocument.Parse(line.Text);
                        var root = parsed.RootElement;
                        if (!line.IsTerminated || root.GetProperty("protocol").GetInt32() != 1 || root.TryGetProperty("run_id", out _))
                        { badProtocol = true; continue; }
                        if (root.GetProperty("event").GetString() == "invocation-finished")
                        {
                            if (finished) badProtocol = true;
                            finished = true; reportedExit = root.GetProperty("exit_code").GetInt32();
                        }
                    }
                    catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
                    { badProtocol = true; }
                }
                var exit = await invocation.Completion.WaitAsync(ct).ConfigureAwait(false);
                if (badProtocol || !finished || reportedExit != exit || invocation.DroppedOutputLines != 0)
                    return Failed("CLI вернул неполный или несовместимый результат проверки.");
                if (exit != 0)
                {
                    var details = diagnostics.Count == 0 ? [$"Проверка CLI завершилась с кодом {exit}."] : diagnostics.ToArray();
                    var errors = details.Where(text => !text.Contains("[INFO]", StringComparison.Ordinal)
                        && !text.StartsWith("v8-ci version ", StringComparison.Ordinal)
                        && !text.StartsWith("v8-runner version ", StringComparison.Ordinal)).ToArray();
                    return new(snapshot, false, (errors.Length == 0 ? [$"Проверка CLI завершилась с кодом {exit}."] :
                        errors.Select(LocalizeDiagnostic).Distinct().ToArray()), executableHash)
                    { TechnicalDiagnostics = details };
                }
            }
            catch (OperationCanceledException)
            {
                await invocation.SendCancelAsync().ConfigureAwait(false);
                // Keep the operation owned until cleanup ends; transport continues draining both streams.
                await invocation.Completion.ConfigureAwait(false);
                throw;
            }
            catch
            {
                if (!invocation.Completion.IsCompleted)
                {
                    await invocation.SendCancelAsync().ConfigureAwait(false);
                    await invocation.Completion.ConfigureAwait(false);
                }
                throw;
            }
            if (!await FilesMatchAsync(snapshot, ct).ConfigureAwait(false) || await HashAsync(snapshot.Executable, ct).ConfigureAwait(false) != executableHash)
                return Failed("Настройки или CLI изменились во время проверки. Повторите проверку.");
            if (docker is not null && identity is not null &&
                await docker.InspectAsync(prepared, identity.Context, identity.ImageReference, ct).ConfigureAwait(false) != identity)
                return Failed("Подключение Docker или образ запуска CI изменилось во время проверки.");
            if (docker is not null && scannerIdentity is not null &&
                await docker.InspectAsync(prepared, scannerIdentity.Context, scannerIdentity.ImageReference, ct).ConfigureAwait(false) != scannerIdentity)
                return Failed("Подключение Docker или образ SonarScanner изменилось во время проверки.");
            return new(snapshot, true, [], executableHash, prepared, docker, identity, scannerIdentity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or TimeoutException)
        { return Failed(error.Message, error); }
    }

    private static string LocalizeDiagnostic(string text)
    {
        foreach (var (pattern, translation) in new (string, string)[] {
            (@"unsupported v8-runner version (\S+); expected at least (\S+)", "Установите v8-runner $2 или новее: обнаружена версия $1. Проверьте V8_CI_RUNNER и PATH."),
            (@"unsupported v8-runner version (\S+); supported versions: ([^\r\n]+)", "Обнаружена версия v8-runner $1. Поддерживаемые версии — $2. Проверьте V8_CI_RUNNER и PATH."),
            (@"required environment variable (\S+) is missing", "Не задана переменная окружения $1. Заполните её в настройках проекта."),
            (@"environment variable (\S+) is not administratively allowed", "Переменная окружения $1 не разрешена политикой хоста."),
            (@"pipeline (\S+) has (\d+) VA groups but databases.va has (\d+) names", "В конвейере $1 групп VA: $2, а баз в databases.va: $3. Укажите отдельную базу для каждой группы."),
            (@"\bstage (\S+) has multiple outgoing routes: ([^\r\n]+)", "У этапа «$1» несколько выходов — $2. Оставьте один выход или добавьте шлюз для разветвления."),
            (@"registered server database Ref is missing: (.+)", "На сервере 1С не найдена назначенная база: $1. Проверьте имя базы и подключение."),
            (@"(?:default pipeline|pipeline) (\S+) does not exist", "Конвейер $1 не найден. Проверьте pipelines и default_pipeline в YAML."),
            (@"unknown pipeline (?!step\b)(\S+)", "Конвейер $1 не найден. Выберите существующий конвейер."),
            (@"profile (\S+) does not exist", "Профиль $1 не найден. Выберите существующий профиль."),
            (@"unknown pipeline step (\S+)", "Неизвестный этап конвейера: $1. Проверьте имя этапа в YAML."),
            (@"runtime path is missing: (.+)", "В Docker-образе отсутствует необходимый файл: $1."),
            (@"invalid duration (\S+)", "Неверная длительность: $1. Используйте формат 30s, 5m или 1h."),
            (@"unsupported configuration version (\S+)", "Версия формата конфигурации $1 не поддерживается."),
        })
        {
            var match = Regex.Match(text, pattern, RegexOptions.CultureInvariant);
            if (match.Success) return match.Result(translation);
        }
        if (text.Contains("trusted file owner, mode or ACL is unsafe", StringComparison.Ordinal))
            return "Проверьте владельца и права доступа к инструментам staged CI. EXE должен находиться в каталоге, где другие пользователи не могут его изменять.";
        if (text.Contains("invalid YAML configuration", StringComparison.Ordinal))
            return "Ошибка в YAML: проверьте отступы, имена полей и типы значений. Подробности — в журнале команды CLI.";
        if (text.Contains("scheduling.max_parallel", StringComparison.Ordinal))
            return "scheduling.max_parallel должен быть целым числом больше нуля.";
        if (text.Contains("server database names must be nonempty and unique", StringComparison.Ordinal))
            return "Имена баз подготовки и проверок должны быть заполнены и различаться.";
        if (text.Contains("all v8.test.va steps must form one contiguous block", StringComparison.Ordinal))
            return "Расположите этапы Vanessa Automation подряд в YAML.";
        if (text.Contains("all VA groups must declare the same needs", StringComparison.Ordinal))
            return "У всех групп Vanessa Automation должны быть одинаковые зависимости needs. Проверьте этапы v8.test.va в YAML.";
        var detail = text.StartsWith("v8-ci: ", StringComparison.Ordinal) ? text["v8-ci: ".Length..] : text;
        return "Ошибка CLI. " + detail;
    }

    private static OperationSnapshot ValidationSnapshot(OperationSnapshot snapshot)
    {
        var args = snapshot.Arguments.ToList();
        var command = snapshot.Kind switch { OperationKind.Run => "run", OperationKind.Continue => "continue", OperationKind.Validate => "validate", _ => throw new ArgumentException("Проверка готовности доступна для запуска и продолжения.") };
        // Root options are generated before the command; positional values may themselves contain command names.
        var commandIndex = 4;
        if (args.Count > commandIndex && args[commandIndex] == "--gui-events") commandIndex++;
        if (args.Count > commandIndex && args[commandIndex] == "--gui-control") commandIndex++;
        if (args.Count <= commandIndex || args[commandIndex] != command) throw new ArgumentException("Неизвестная структура команды.");
        args[commandIndex] = "validate";
        if (snapshot.Kind == OperationKind.Run)
        {
            var pipeline = args[commandIndex + 1]; args.RemoveAt(commandIndex + 1);
            args.InsertRange(commandIndex + 1, ["--pipeline", pipeline]);
            args.Remove("--keep-failed-infobase");
        }
        if (snapshot.Kind == OperationKind.Continue)
        {
            var handoff = args.IndexOf("--handoff"); if (handoff >= 0) args[handoff] = "--handoff-in";
        }
        if (args.Contains("--through") && !args.Contains("--staged")) args.Add("--staged");
        return new(Guid.NewGuid(), snapshot.Project, OperationKind.Validate, snapshot.Executable, args, snapshot.WorkingDirectory,
            snapshot.Environment, snapshot.LockedPaths, snapshot.SensitiveValues, snapshot.FileHashes, snapshot.ConfigurationReady, snapshot.DockerImageReference,
            snapshot.ResourceKeys, snapshot.DockerEndpoint, snapshot.CancelProcessTree, snapshot.DockerContext, snapshot.StageSelection) { GitBranchName = snapshot.GitBranchName, SonarScannerImageReference = snapshot.SonarScannerImageReference };
    }

    internal static string? Argument(IReadOnlyList<string> args, string flag)
    { for (var index = 0; index < args.Count - 1; index++) if (args[index] == flag) return args[index + 1]; return null; }

    internal static async Task<bool> FilesMatchAsync(OperationSnapshot snapshot, CancellationToken ct)
    {
        try
        {
            if (ProjectCatalog.Resolve(snapshot.Project.RepositoryPath) != snapshot.Project) return false;
            foreach (var flag in new[] { "--config", "--policy", "--context" })
                if (Argument(snapshot.Arguments, flag) is { } path && (!snapshot.FileHashes.TryGetValue(path, out var requiredHash) || requiredHash is null)) return false;
            if (snapshot.FileHashes.Count == 0) return false;
            foreach (var entry in snapshot.FileHashes)
            {
                if (!DocumentPaths.Canonical(entry.Key).Equals(entry.Key, StringComparison.OrdinalIgnoreCase) ||
                    await HashAsync(entry.Key, ct).ConfigureAwait(false) != entry.Value) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static async Task<string?> HashAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }
}
