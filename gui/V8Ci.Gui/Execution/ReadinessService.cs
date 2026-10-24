using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Execution;

public sealed class ReadinessResult
{
    private readonly OperationSnapshot snapshot;
    private readonly DockerRuntime? docker;
    private readonly DockerExecutionIdentity? dockerIdentity;
    public OperationSnapshot PreparedSnapshot { get; }
    public bool CanRun { get; }
    public DockerExecutionIdentity? UpdatedDockerImage { get; init; }
    public IReadOnlyList<string> Diagnostics { get; }
    public IReadOnlyDictionary<string, string?> FileHashes => PreparedSnapshot.FileHashes;
    public string? ExecutableHash { get; }
    public string? DockerContext => ReadinessService.Argument(PreparedSnapshot.Arguments, "--docker-context");
    public string? DockerEndpoint => ReadinessService.Argument(PreparedSnapshot.Arguments, "--expected-docker-endpoint");
    public string? DockerImageId => ReadinessService.Argument(PreparedSnapshot.Arguments, "--expected-docker-image-id");
    internal ReadinessResult(OperationSnapshot snapshot, bool ready, IReadOnlyList<string> diagnostics, string? executableHash,
        OperationSnapshot? prepared = null, DockerRuntime? docker = null, DockerExecutionIdentity? dockerIdentity = null)
    { this.snapshot = snapshot; PreparedSnapshot = prepared ?? snapshot; this.docker = docker; this.dockerIdentity = dockerIdentity;
        CanRun = ready; Diagnostics = Array.AsReadOnly(diagnostics.ToArray()); ExecutableHash = executableHash; }

    public async Task<bool> IsCurrentAsync(OperationSnapshot candidate, CancellationToken ct)
    {
        if (!CanRun || !(ReferenceEquals(snapshot, candidate) || ReferenceEquals(PreparedSnapshot, candidate)) || !await ReadinessService.FilesMatchAsync(candidate, ct).ConfigureAwait(false)) return false;
        try { return await ReadinessService.HashAsync(candidate.Executable, ct).ConfigureAwait(false) == ExecutableHash &&
            (docker is null || dockerIdentity is null || await docker.IsCurrentAsync(PreparedSnapshot, dockerIdentity, ct).ConfigureAwait(false)); }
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
        ReadinessResult Failed(params string[] diagnostics) => new(snapshot, false, diagnostics, executableHash);
        if (!snapshot.ConfigurationReady) return Failed("Сохраните настройки, устраните ошибки и подтвердите политику хоста.");
        try
        {
            if (!await FilesMatchAsync(snapshot, ct).ConfigureAwait(false)) return Failed("Файлы проекта изменились. Перечитайте настройки и повторите проверку.");
            var compatibility = await new CliCompatibility().CheckAsync(snapshot, ct).ConfigureAwait(false);
            executableHash = compatibility.ExecutableHash;
            if (!compatibility.CanRun) return new(snapshot, false, compatibility.Diagnostics, executableHash);
            var prepared = snapshot; DockerExecutionIdentity? identity = null; DockerRuntime? docker = null;
            if (snapshot.DockerImageReference is { } image)
            {
                docker = dockerRuntime ?? new DockerRuntime(DockerRuntime.LocateExecutable(snapshot.Environment));
                identity = await docker.InspectAsync(snapshot, Argument(snapshot.Arguments, "--docker-context"), image, ct).ConfigureAwait(false);
                if (Argument(snapshot.Arguments, "--expected-docker-endpoint") is { } expectedEndpoint && identity.Endpoint != expectedEndpoint)
                    return Failed("Изменилось подключение Docker. Откройте настройки Docker и выберите образ в нужном подключении.");
                if (Argument(snapshot.Arguments, "--expected-docker-image-id") is { } expectedImage && identity.ImageId != expectedImage)
                    return new(snapshot, false, ["Образ под этим именем пересобран или обновлён вне GUI. Подтвердите использование новой сборки при проверке запуска."], executableHash)
                    { UpdatedDockerImage = identity };
                var args = snapshot.Arguments.ToList();
                void Set(string flag, string value) { var index = args.IndexOf(flag); if (index < 0) args.AddRange([flag, value]); else args[index + 1] = value; }
                Set("--docker-context", identity.Context); Set("--expected-docker-endpoint", identity.Endpoint); Set("--expected-docker-image-id", identity.ImageId);
                prepared = new(snapshot.Id, snapshot.Project, snapshot.Kind, snapshot.Executable, args, snapshot.WorkingDirectory, snapshot.Environment,
                    snapshot.LockedPaths, snapshot.SensitiveValues, snapshot.FileHashes, snapshot.ConfigurationReady, snapshot.DockerImageReference,
                    snapshot.ResourceKeys.Append(V8Ci.Gui.Docker.DockerResourceIdentity.Key(identity.Endpoint, image)).Distinct(StringComparer.Ordinal).ToArray(), identity.Endpoint);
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
                    if (details.Any(text => text.Contains("unsupported v8-runner version", StringComparison.Ordinal)))
                        details = ["Установите v8-runner 0.11.2 или новее и проверьте выбранный V8_CI_RUNNER либо PATH.", .. details];
                    if (details.Any(text => text.Contains("trusted file owner, mode or ACL is unsafe", StringComparison.Ordinal)))
                        details = ["Проверьте владельца и права доступа к инструментам staged CI. EXE должен находиться в каталоге, где другие пользователи не могут его изменять.", .. details];
                    return new(snapshot, false, details, executableHash);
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
            if (docker is not null && identity is not null && !await docker.IsCurrentAsync(prepared, identity, ct).ConfigureAwait(false))
                return Failed("Docker context или образ изменился во время проверки.");
            return new(snapshot, true, [], executableHash, prepared, docker, identity);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or TimeoutException)
        { return Failed("Не удалось проверить проект. Проверьте файлы, CLI и выбранную политику хоста."); }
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
            snapshot.ResourceKeys, snapshot.DockerEndpoint);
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
