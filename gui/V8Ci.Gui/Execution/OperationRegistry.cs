using System.IO;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Execution;

public sealed class ResourceBusyException(string message) : IOException(message);

public sealed partial class OperationRegistry : IDisposable
{
    private readonly string directory;
    private readonly object gate = new();
    private Dictionary<Guid, OperationRecord> records = [];
    private readonly Dictionary<Guid, List<FileStream>> fileLeases = [];
    public event Action? Changed;
    public string? Diagnostic { get; private set; }
    public IReadOnlyList<OperationRecord> Active { get { lock (gate) return records.Values.Where(IsBlocking).OrderBy(record => record.CreatedAt).ToArray(); } }
    public IReadOnlyList<OperationRecord> Records { get { lock (gate) return records.Values.OrderBy(record => record.CreatedAt).ToArray(); } }

    public OperationRegistry(string? directory = null)
    {
        this.directory = Path.GetFullPath(directory ?? V8Ci.Gui.Storage.UserStorage.PathFor("service/operations"));
        try { Refresh(); }
        catch (IOException) { /* Keep the window usable while all mutations remain blocked. */ }
    }

    public void Refresh()
    {
        try { var previous = Diagnostic; InGate(() => { Load(); return true; }); Diagnostic = null; if (previous is not null) Changed?.Invoke(); }
        catch (IOException error) { Diagnostic = error.Message; Changed?.Invoke(); throw; }
        catch (UnauthorizedAccessException error)
        {
            Diagnostic = "Нет доступа к реестру операций. Запуск и сохранение заблокированы.";
            Changed?.Invoke(); throw new IOException(Diagnostic, error);
        }
    }
    public OperationRecord Reserve(OperationSnapshot snapshot)
    {
        var result = ReserveCore(snapshot, CancellationToken.None);
        Changed?.Invoke(); return result;
    }
    internal async Task<OperationRecord> ReserveAsync(OperationSnapshot snapshot, CancellationToken ct)
    {
        var result = await Task.Run(() => ReserveCore(snapshot, ct), ct);
        Changed?.Invoke(); return result;
    }
    private OperationRecord ReserveCore(OperationSnapshot snapshot, CancellationToken ct)
    {
        return InGate(() =>
        {
            Load();
            var project = ProjectCatalog.Resolve(snapshot.Project.RepositoryPath);
            if (project.Id != snapshot.Project.Id || snapshot.Id == Guid.Empty || records.ContainsKey(snapshot.Id)) throw new IOException("Идентификатор операции или проекта изменился.");
            var paths = snapshot.LockedPaths.Select(DocumentPaths.Canonical).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var keys = snapshot.ResourceKeys.Select(V8Ci.Gui.Docker.DockerResourceIdentity.NormalizeKey).Distinct(StringComparer.Ordinal).ToArray();
            if (paths.Length > 4096 || keys.Length > 4096 || keys.Any(key => key.Length is 0 or > 4096 || key.Any(char.IsControl))) throw new IOException("Недопустимые ресурсы операции.");
            foreach (var active in records.Values.Where(IsBlocking))
            {
                var sharedReads = active.Project.Id == project.Id && active.ConfigurationPath is not null &&
                    active.ConfigurationPath == ReadinessService.Argument(snapshot.Arguments, "--config") &&
                    snapshot.Kind is OperationKind.Run or OperationKind.Validate or OperationKind.Plan &&
                    active.Kind is OperationKind.Run or OperationKind.Validate or OperationKind.Plan && active.State is not (OperationState.Unknown or OperationState.Interrupted) &&
                    (snapshot.Kind != OperationKind.Run || active.Kind != OperationKind.Run || keys.Contains("run-isolation|v1") && active.ResourceKeys.Contains("run-isolation|v1"));
                var conflicts = active.ResourceKeys.Select(V8Ci.Gui.Docker.DockerResourceIdentity.NormalizeKey)
                    .Intersect(keys, StringComparer.Ordinal).Where(key => key != "run-isolation|v1").ToArray();
                if (sharedReads)
                {
                    if (snapshot.Kind == OperationKind.Run && active.Kind == OperationKind.Run && conflicts.Any(key => key != "run-isolation|v1" && !key.StartsWith("docker-tag|", StringComparison.Ordinal)))
                        throw new ResourceBusyException("Серверная база используется другой сборкой. Выберите другой профиль с отдельными базами.");
                    continue;
                }
                if (active.Project.Id == project.Id || active.LockedPaths.Intersect(paths, StringComparer.OrdinalIgnoreCase).Any() || conflicts.Length > 0)
                    throw new ResourceBusyException("Проект, файл или Docker tag используется другой операцией.");
            }
            var pipeline = snapshot.Kind switch {
                OperationKind.Run => ReadinessService.Argument(snapshot.Arguments, "run") ?? "", OperationKind.Continue => "Продолжение",
                OperationKind.Validate => "Проверка", OperationKind.Plan => "План", OperationKind.Cleanup => "Очистка ресурсов",
                OperationKind.DockerUpdate => "Обновление сервера", OperationKind.DockerPush => "Отправка образа", OperationKind.Clean => "Очистка истории", OperationKind.DockerPull => "Обновление образа", OperationKind.DockerBuild => "Сборка образа", OperationKind.SeedPreparation => "Выгрузка базы для образа", _ => "" };
            foreach (var secret in snapshot.SensitiveValues.Where(secret => secret.Length != 0)) pipeline = pipeline.Replace(secret, "[скрыто]", StringComparison.Ordinal);
            var record = new OperationRecord(snapshot.Id, project, snapshot.Kind, Path.GetFullPath(snapshot.Executable), [], project.RepositoryPath,
                paths, null, null, null, null, null, ReadinessService.Argument(snapshot.Arguments, "--docker-context") ??
                    (snapshot.Kind is OperationKind.DockerPull or OperationKind.DockerBuild or OperationKind.DockerPush or OperationKind.DockerUpdate ? snapshot.DockerContext ?? ReadinessService.Argument(snapshot.Arguments, "--context") : null),
                snapshot.DockerEndpoint ?? ReadinessService.Argument(snapshot.Arguments, "--expected-docker-endpoint"), OperationState.Starting, DateTimeOffset.UtcNow)
                { DockerExecutable = snapshot.Kind == OperationKind.DockerBuild ? Path.GetFullPath(snapshot.Executable) : null,
                    GitBranchName = snapshot.GitBranchName, ResourceKeys = keys, Pipeline = pipeline.Length > 256 ? pipeline[..256] : pipeline,
                    ConfigurationPath = ReadinessService.Argument(snapshot.Arguments, "--config") is { } config ? DocumentPaths.Canonical(config) : null };
            var leases = new List<FileStream>();
            try
            {
                foreach (var path in paths)
                {
                    var expected = snapshot.FileHashes.FirstOrDefault(entry => DocumentPaths.Canonical(entry.Key).Equals(path, StringComparison.OrdinalIgnoreCase));
                    if (!File.Exists(path))
                    { if (expected.Value is not null) throw new IOException("Файл операции удалён."); continue; }
                    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); leases.Add(stream);
                    if (expected.Key is not null && !HashLease(stream, snapshot.Kind, ct).Equals(expected.Value, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Файл изменился перед резервированием операции.");
                }
                WriteSecrets(record.Id, snapshot.SensitiveValues);
                Write(record); records.Add(record.Id, record); fileLeases.Add(record.Id, leases); return record;
            }
            catch { foreach (var stream in leases) stream.Dispose(); throw; }
        });
    }

    public void AttachProcess(Guid id, CliProcessIdentity identity) => Update(id, record =>
    {
        if (identity.ProcessId <= 0 || identity.ExecutableHash.Length != 64 || identity.ExecutableHash.Any(character => !Uri.IsHexDigit(character)) ||
            !Path.GetFullPath(identity.Executable).Equals(record.Executable, StringComparison.OrdinalIgnoreCase)) throw new IOException("Идентичность процесса не соответствует операции.");
        return record with { ProcessId = identity.ProcessId, ProcessCreationTime = identity.CreationTime, ExecutableIdentity = identity.ExecutableHash,
            State = identity.CreationTime is null ? OperationState.Unknown : OperationState.Running };
    });
    public void AttachRun(Guid id, Guid runId, string runRoot)
    {
        var canonical = ProjectCatalog.FinalPath(Path.GetFullPath(runRoot));
        if (runId == Guid.Empty || !Path.GetFileName(canonical).Equals(runId.ToString(), StringComparison.OrdinalIgnoreCase)) throw new IOException("Идентификатор запуска не соответствует каталогу.");
        Update(id, record => record with { RunId = runId, RunRoot = canonical });
    }
    public void MarkCancelling(Guid id) => Update(id, record => IsBlocking(record) ? record with { State = OperationState.Cancelling } : record);
    internal void LinkDockerPush(Guid id,Guid buildOperationId,string? reference=null) =>
        Update(id,record=>record.Kind==OperationKind.DockerPush?record with{BuildOperationId=buildOperationId,
            DockerImageReference=reference??record.DockerImageReference}:
            throw new IOException("Операция не является отправкой Docker."));
    internal void RecordPublishedDigest(Guid id,string digest)
    {
        if(!System.Text.RegularExpressions.Regex.IsMatch(digest,@"\Asha256:[a-f0-9]{64}\z"))
            throw new IOException("Некорректный digest публикации.");
        Update(id,record=>record.Kind==OperationKind.DockerPush?record with{PublishedDigest=digest}:
            throw new IOException("Операция не является отправкой Docker."));
    }
    public void RecordDockerImage(Guid id, V8Ci.Gui.Docker.DockerImage image)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(image.Id, @"\Asha256:[a-f0-9]{64}\z") ||
            image.Reference.Length is 0 or > 1024 || image.Reference.Any(char.IsControl)) throw new IOException("Недопустимая идентичность образа.");
        if (ReadSensitiveValues(id).Any(secret => secret.Length != 0 && image.Reference.Contains(secret, StringComparison.Ordinal)))
            throw new IOException("Имя образа содержит закрытое значение.");
        Update(id, record => record.Kind is OperationKind.DockerPull or OperationKind.DockerBuild or OperationKind.DockerPush or OperationKind.DockerUpdate &&
            record.DockerContext == image.Context && record.DockerEndpoint == image.Endpoint &&
            record.ResourceKeys.Contains(V8Ci.Gui.Docker.DockerResourceIdentity.Key(image.Endpoint, image.Reference))
            ? record with { DockerImageId = image.Id, DockerImageReference = image.Reference } : throw new IOException("Образ принадлежит другой операции Docker."));
    }
    public void RecordAllure(Guid id, string candidate)
    {
        var values = ReadSensitiveValues(id);
        var uri = new V8Ci.Gui.Runs.ResultLinks().ResolveAllure(candidate, values) ?? throw new IOException("Ссылка отчёта не подтверждена или содержит закрытое значение.");
        Update(id, record => record with { AllureUrl = uri.AbsoluteUri });
    }
    public void Release(Guid id, int? exitCode = null)
    {
        Update(id, record => record with { State = exitCode == 0 ? OperationState.Succeeded :
            record.Kind is OperationKind.DockerBuild or OperationKind.DockerPull or OperationKind.DockerPush or OperationKind.DockerUpdate ? OperationState.Unknown : OperationState.Failed, ExitCode = exitCode });
    }
    internal void FinishUnstartedDockerPush(Guid id) => Update(id, record =>
        record.Kind == OperationKind.DockerPush && record.ProcessId is null && IsBlocking(record)
            ? record with { State = OperationState.Failed }
            : throw new IOException("Отсутствие запуска отправки не подтверждено."));
    internal void FinishFailedDockerOperation(Guid id, CliInvocation invocation) => Update(id, record =>
        record.Kind is OperationKind.DockerBuild or OperationKind.DockerPush && record.ComponentBuild is null && IsBlocking(record) && invocation.Completion.IsCompletedSuccessfully && invocation.Completion.Result != 0 &&
        record.ProcessId == invocation.Identity.ProcessId && record.ProcessCreationTime == invocation.Identity.CreationTime &&
        record.ExecutableIdentity == invocation.Identity.ExecutableHash &&
        record.Executable.Equals(Path.GetFullPath(invocation.Identity.Executable), StringComparison.OrdinalIgnoreCase)
            ? record with { State = OperationState.Failed, ExitCode = invocation.Completion.Result }
            : throw new IOException("Не подтверждено завершение неудачной операции Docker."));

    internal void FinishServerImageUpdate(Guid id, CliInvocation invocation, bool uncertain) => Update(id, record =>
    {
        var identity = invocation.Identity;
        if (record.Kind != OperationKind.DockerUpdate || !IsBlocking(record) || !invocation.Completion.IsCompletedSuccessfully ||
            record.ProcessId != identity.ProcessId || record.ProcessCreationTime != identity.CreationTime ||
            record.ExecutableIdentity != identity.ExecutableHash ||
            !record.Executable.Equals(Path.GetFullPath(identity.Executable), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Завершение обновления сервера не подтверждено владельцем.");
        // Completion observes the original process handle, avoiding later PID reuse.
        var exit = invocation.Completion.Result;
        return record with { ProcessId = null, ProcessCreationTime = null, ExecutableIdentity = null, ExitCode = exit,
            State = uncertain || invocation.DockerOutcomeUncertain || exit != 0 ? OperationState.Unknown : OperationState.Succeeded };
    });

    internal void FinishUnstartedServerImageUpdate(Guid id) => Update(id, record =>
        record.Kind == OperationKind.DockerUpdate && record.ProcessId is null
            ? record with { State = OperationState.Failed }
            : throw new IOException("Операция обновления сервера уже запущена."));

    internal void ReleaseTemporaryInputLeases(Guid id,IReadOnlyList<string> paths)
    {
        var selected=paths.Select(path=>Path.GetFullPath(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock(gate)
        {
            if(!fileLeases.TryGetValue(id,out var leases))return;
            foreach(var stream in leases.Where(stream=>selected.Contains(stream.Name)).ToArray())
            {stream.Dispose();leases.Remove(stream);}
        }
    }
    public void Detach(Guid id) => Update(id, record => record.State == OperationState.Unknown ? record with { State = OperationState.Detached } : throw new InvalidOperationException("Отвязать можно только неизвестную операцию."));
    internal void SetRecovered(OperationRecord observation) => Update(observation.Id, record =>
        IsBlocking(record) && record.ProcessId == observation.ProcessId && record.ProcessCreationTime == observation.ProcessCreationTime && record.ExecutableIdentity == observation.ExecutableIdentity
            ? record with { State = observation.State } : record);

    public bool CanUseProject(ProjectIdentity project)
    { Refresh(); return !Active.Any(record => record.Project.Id == project.Id); }
    public IReadOnlySet<string> GetLockedPaths()
    { Refresh(); return Active.SelectMany(record => record.LockedPaths).ToHashSet(StringComparer.OrdinalIgnoreCase); }

    public IReadOnlyList<string> ReadSensitiveValues(Guid id)
    {
        var path = Path.Combine(directory, id + ".secrets");
        if (new FileInfo(path).Length > 32 * 1024 * 1024) throw new IOException("Хранилище маскирования слишком большое.");
        byte[]? plaintext = null;
        try
        {
            plaintext = ProtectedData.Unprotect(File.ReadAllBytes(path), Encoding.UTF8.GetBytes("v8-ci-gui:operation:" + id), DataProtectionScope.CurrentUser);
            var values = JsonSerializer.Deserialize<string[]>(plaintext) ?? throw new JsonException();
            if (values.Any(value => value is null)) throw new JsonException();
            _ = new V8Ci.Gui.Runs.LogReader(values);
            return values;
        }
        catch (Exception error) when (error is CryptographicException or JsonException or ArgumentException)
        { throw new IOException("Не удалось восстановить маскирование журнала операции.", error); }
        finally { if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext); }
    }
    public IReadOnlyList<string> ReadRunSensitiveValues(ProjectIdentity project, Guid runId, string runRoot)
    {
        Refresh();
        var canonical = ProjectCatalog.FinalPath(Path.GetFullPath(runRoot));
        var matching = Records.Where(record => record.RunRoot?.Equals(canonical, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        if (matching.Length == 0 || matching.Any(record => record.Project.Id != project.Id || record.RunId != runId))
            throw new IOException("Не удалось подтвердить операции сборки для маскирования журнала.");
        var values = matching.SelectMany(record => ReadSensitiveValues(record.Id)).Distinct(StringComparer.Ordinal).ToArray();
        _ = new V8Ci.Gui.Runs.LogReader(values);
        return values;
    }
    private void WriteSecrets(Guid id, IReadOnlyList<string> values)
    {
        _ = new V8Ci.Gui.Runs.LogReader(values);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(values);
        try
        {
            var encrypted = ProtectedData.Protect(plaintext, Encoding.UTF8.GetBytes("v8-ci-gui:operation:" + id), DataProtectionScope.CurrentUser);
            using var stream = new FileStream(Path.Combine(directory, id + ".secrets"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(encrypted); stream.Flush(true);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private void Update(Guid id, Func<OperationRecord, OperationRecord> change)
    {
        InGate(() => {
            Load(); if (!records.TryGetValue(id, out var previous)) throw new IOException("Запись операции отсутствует.");
            var updated = change(previous); if (updated == previous) return true;
            Write(updated); records[id] = updated;
            if (!IsBlocking(updated) && fileLeases.Remove(id, out var leases)) foreach (var stream in leases) stream.Dispose();
            return true;
        });
        Changed?.Invoke();
    }
    internal static bool IsBlocking(OperationRecord record) => record.State is OperationState.Prepared or OperationState.Starting or OperationState.Running or OperationState.Cancelling or OperationState.Unknown;
    private T InGate<T>(Func<T> action)
    {
        lock (gate)
        {
            Directory.CreateDirectory(directory);
            FileStream lease;
            try { lease = new FileStream(Path.Combine(directory, ".registry.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { throw new ResourceBusyException("Реестр операций занят другим окном GUI. Повторите действие."); }
            using (lease) return action();
        }
    }
    private void Load()
    {
        var loaded = new Dictionary<Guid, OperationRecord>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (loaded.Count >= 4096 || new FileInfo(path).Length > 1024 * 1024) throw new IOException("Реестр операций слишком большой.");
            try
            {
                var text = File.ReadAllText(path, new UTF8Encoding(false, true));
                using var json = JsonDocument.Parse(text); StrictJson.RequireUniqueKeys(json.RootElement);
                var record = JsonSerializer.Deserialize<OperationRecord>(text) ?? throw new JsonException();
                if (record.Id == Guid.Empty || Path.GetFileNameWithoutExtension(path) != record.Id.ToString() || record.Project is null ||
                    !Path.IsPathFullyQualified(record.Project.RepositoryPath) || !Path.IsPathFullyQualified(record.Executable) || record.LockedPaths is null ||
                    record.Project.Id != Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(record.Project.RepositoryPath).ToUpperInvariant()))).ToLowerInvariant() ||
                    record.LockedPaths.Count > 4096 || record.LockedPaths.Any(path => !Path.IsPathFullyQualified(path)) || record.ResourceKeys is null ||
                    record.ResourceKeys.Count > 4096 || record.ResourceKeys.Any(key => key is null || key.Length is 0 or > 4096 || key.Any(char.IsControl)) ||
                    record.Pipeline is null || record.Pipeline.Length > 256 || record.DockerImageId is { } imageId && !System.Text.RegularExpressions.Regex.IsMatch(imageId, @"\Asha256:[a-f0-9]{64}\z") ||
                    record.DockerImageReference is { } imageRef && (imageRef.Length is 0 or > 1024 || imageRef.Any(char.IsControl)) ||
                    record.DockerExecutable is { } docker && !Path.IsPathFullyQualified(docker) ||
                    record.ConfigurationPath is { } config && !Path.IsPathFullyQualified(config) || record.ComponentBuild is { } checkpoint && !ValidComponentCheckpoint(record, checkpoint) ||
                    record.AllureUrl is { } url && new V8Ci.Gui.Runs.ResultLinks().ResolveAllure(url) is null || !Enum.IsDefined(record.State) || !Enum.IsDefined(record.Kind) || record.Arguments is null || record.Arguments.Count != 0)
                    throw new JsonException();
                loaded.Add(record.Id, record);
            }
            catch (Exception error) when (error is JsonException or ArgumentException or DecoderFallbackException)
            { throw new IOException("Повреждена запись реестра операций. Запуск и сохранение заблокированы до проверки реестра.", error); }
        }
        records = loaded;
    }
    private void Write(OperationRecord record)
    {
        var target = Path.Combine(directory, record.Id + ".json"); var temporary = target + "." + Guid.NewGuid() + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record, V8Ci.Gui.Storage.SettingsJson.Options);
            if (bytes.Length > 1024 * 1024) throw new IOException("Запись операции слишком большая.");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(true); }
            File.Move(temporary, target, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static string HashLease(Stream stream, OperationKind kind, CancellationToken ct)
    {
        var maximum = kind is OperationKind.DockerBuild or OperationKind.SeedPreparation ? 16L * 1024 * 1024 * 1024 : 10L * 1024 * 1024;
        if (stream.Length > maximum) throw new IOException("Файл операции слишком большой.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = stream.Read(buffer)) != 0) { ct.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, read); }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    public void Dispose()
    { lock (gate) { foreach (var leases in fileLeases.Values) foreach (var stream in leases) stream.Dispose(); fileLeases.Clear(); } }
}
