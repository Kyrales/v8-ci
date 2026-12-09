using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Servers;

public sealed record LocalProjectKey(string ProjectId, string ConfigurationPath)
{
    public static LocalProjectKey From(DocumentSet documents) => new(documents.Project.Id, documents.ConfigurationPath);
    internal LocalProjectKey Canonical()
    {
        if (string.IsNullOrWhiteSpace(ProjectId) || !Path.IsPathFullyQualified(ConfigurationPath))
            throw new ArgumentException("Не определён проект или полный путь конфигурации.");
        return this with { ConfigurationPath = DocumentPaths.Canonical(ConfigurationPath).ToUpperInvariant() };
    }
}

public sealed record LocalImageBinding(string? Profile, DockerImage Image, string EngineId);
public enum LocalApplyPhase { Prepared, Promoted, ProfileWritten, Committed, RollingBack }
public sealed record LocalApplyCheckpoint(Guid OperationId, LocalProjectKey Project, string? Profile, LocalDesktopInfo Desktop,
    string FinalReference, LocalApplyPhase Phase, DockerImage Candidate, string? OldFinalImageId,
    LocalImageBinding? PreviousBinding, LocalImageBinding DesiredBinding,
    IReadOnlyDictionary<string, string?> OriginalFileHashes, IReadOnlyList<string> ResourceKeys, string? ConfigurationRecoveryPath)
{
    public string? DesiredConfigurationHash { get; init; }
    public bool ProjectSelection { get; init; }
    public LocalImageBinding? PreviousWorkingImage { get; init; }
    public LocalImageBinding? PreviousProjectImage { get; init; }
}
public sealed record LocalImagePreferences(RemoteImageInputs Composition, IReadOnlyList<LocalImageBinding> Bindings)
{
    public Guid? LastRegistryPublicationBuildId {get;init;}
    public string? LastRegistryPublicationReference {get;init;}
    public LocalImageBinding? WorkingImage { get; init; }
    public bool SuppressLegacySelection { get; init; }
    public LocalImageBinding? PreviousImage { get; init; }
    public IReadOnlyList<string> Notices { get; init; } = [];
    public LocalApplyCheckpoint? PendingApply { get; init; }
}

/// <summary>User preferences for the built-in current-PC target, independent of Legacy and SSH.</summary>
public sealed class LocalImageSettingsStore
{
    private sealed record Entry(LocalProjectKey Key, LocalImagePreferences Value);
    private sealed record State(int Version, Entry[] Entries);
    private static readonly JsonSerializerOptions JsonOptions = CreateOptions();
    private readonly string directory;
    private readonly SecretStore secrets;
    private readonly Dictionary<LocalProjectKey, string?> observed = [];
    private string SettingsPath => Path.Combine(directory, "local-images.json");

    public LocalImageSettingsStore(string? directory = null, SecretStore? secrets = null)
    {
        this.directory = Path.GetFullPath(directory ?? V8Ci.Gui.Storage.UserStorage.Root);
        this.secrets = secrets ?? new SecretStore();
    }

    public LocalImagePreferences? Read(LocalProjectKey key)
    {
        key = key.Canonical();
        var value = Load().State.Entries.SingleOrDefault(entry => entry.Key.Canonical() == key)?.Value;
        lock (observed) observed[key] = Fingerprint(value);
        return value;
    }

    public LocalImageBinding? FindBinding(LocalProjectKey key, string? profile, string reference)
    {
        var value = Read(key);
        if (value?.PendingApply is not null) throw new IOException("Применение образа не завершено. Откройте «Серверы → Текущий ПК» для проверки результата.");
        return value?.Bindings.SingleOrDefault(binding => binding.Profile == profile && binding.Image.Reference == reference);
    }
    internal LocalImageBinding? FindWorkingImage(LocalProjectKey key)
    {
        var value=Read(key);
        if(value?.PendingApply is not null)throw new IOException("Применение образа не завершено. Откройте «Серверы → Текущий ПК».");
        return value?.WorkingImage;
    }
    internal IReadOnlyList<RemoteImageInputs> ReadCompositions() => Load().State.Entries.Select(entry => entry.Value.Composition).ToArray();

    internal IReadOnlyList<LocalImageBinding> ProtectedBindings(bool includeSelections = true, bool includeRollback = true) => Load().State.Entries.SelectMany(entry =>
        (includeSelections && entry.Value.WorkingImage is null?entry.Value.Bindings:[]).Concat(new[]{includeSelections?entry.Value.WorkingImage:null,includeRollback?entry.Value.PreviousImage:null}.OfType<LocalImageBinding>()).Concat(entry.Value.PendingApply is { } pending
            ? new[] { pending.PreviousBinding, pending.DesiredBinding, pending.PreviousWorkingImage,pending.PreviousProjectImage, new LocalImageBinding(pending.Profile, pending.Candidate, pending.Desktop.EngineId),
                pending.OldFinalImageId is {} old ? new LocalImageBinding(pending.Profile,pending.Candidate with{Reference=old,Id=old},pending.Desktop.EngineId) : null }.OfType<LocalImageBinding>()
            : [])).ToArray();

    public async Task SaveAsync(LocalProjectKey key, LocalImagePreferences value, CancellationToken ct)
    {
        key = key.Canonical();
        value = Normalize(value);
        Directory.CreateDirectory(directory);
        // One short file lease coordinates GUI instances; the persisted file is always replaced atomically.
        await using var lease = await AcquireWriterAsync(ct).ConfigureAwait(false);
        var loaded = Load();
        var current = loaded.State.Entries.SingleOrDefault(entry => entry.Key.Canonical() == key)?.Value;
        lock (observed)
            if (observed.TryGetValue(key, out var previous) && previous != Fingerprint(current))
                throw new IOException("Настройки образа изменились в другом окне. Обновите форму.");
        var state = new State(1, loaded.State.Entries.Where(entry => entry.Key.Canonical() != key).Append(new(key, value)).ToArray());
        await WriteAsync(state, loaded.Hash, ct).ConfigureAwait(false);
        lock (observed) observed[key] = Fingerprint(value);
    }

    private static bool MatchesDeletion(LocalImageBinding binding, LocalDesktopInfo desktop, DockerImage image, bool imageIdRemoved = true) =>
        binding.EngineId == desktop.EngineId && binding.Image.Endpoint == desktop.Identity.Endpoint &&
        (DockerResourceIdentity.Key("local", binding.Image.Reference) == DockerResourceIdentity.Key("local", image.Reference) ||
            (image.Reference == image.Id || imageIdRemoved && binding.Image.Reference == binding.Image.Id) && binding.Image.Id == image.Id);

    internal IReadOnlyList<string> RemovalProjects(LocalDesktopInfo desktop, DockerImage image, bool imageIdRemoved = true) => Load().State.Entries
        .Where(entry => entry.Value.Bindings.Concat(new[]{entry.Value.WorkingImage}.OfType<LocalImageBinding>())
            .Any(binding => MatchesDeletion(binding, desktop, image, imageIdRemoved)) ||
            entry.Value.PreviousImage is {} previous && MatchesDeletion(previous, desktop, image, imageIdRemoved))
        .Select(entry => Path.GetDirectoryName(entry.Key.ConfigurationPath) ?? entry.Key.ConfigurationPath)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal bool HasPendingTargetConflict(LocalDesktopInfo desktop, string reference, Guid ownerOperationId)
    {
        var targetKey = DockerResourceIdentity.Key("local", reference);
        return Load().State.Entries.Any(entry =>
            entry.Value.PendingApply is { } pending &&
            pending.OperationId != ownerOperationId &&
            pending.Desktop.EngineId == desktop.EngineId &&
            pending.Desktop.Identity.Endpoint == desktop.Identity.Endpoint &&
            DockerResourceIdentity.Key("local", pending.FinalReference) == targetKey);
    }

    internal async Task ReplaceTagBindingsAsync(LocalDesktopInfo desktop, string reference, DockerImage replacement,
        string? replacedImageId, CancellationToken ct, LocalProjectKey? activeProject = null)
    {
        Directory.CreateDirectory(directory);
        await using var lease = await AcquireWriterAsync(ct).ConfigureAwait(false);
        var loaded = Load();
        var targetKey = DockerResourceIdentity.Key("local", reference);
        var active = activeProject?.Canonical();
        bool SameEngineAndTag(LocalImageBinding binding) =>
            binding.EngineId == desktop.EngineId &&
            binding.Image.Endpoint == desktop.Identity.Endpoint &&
            DockerResourceIdentity.Key("local", binding.Image.Reference) == targetKey;
        LocalImageBinding UpdateBinding(LocalImageBinding binding) =>
            SameEngineAndTag(binding) ? binding with { Image = replacement with { Reference = binding.Image.Reference } } : binding;
        var changed = false;
        var entries = loaded.State.Entries.Select(entry =>
        {
            var isActive = active is not null && entry.Key.Canonical() == active;
            if (entry.Value.PendingApply is not null && !isActive)
                return entry;
            var workingMatched = entry.Value.WorkingImage is { } currentWorking && SameEngineAndTag(currentWorking);
            var working = entry.Value.WorkingImage is { } w ? UpdateBinding(w) : null;
            var bindings = entry.Value.Bindings.Select(UpdateBinding).ToArray();
            var clearPrevious = !isActive && replacedImageId != replacement.Id &&
                entry.Value.PreviousImage is { } previous &&
                previous.EngineId == desktop.EngineId &&
                previous.Image.Endpoint == desktop.Identity.Endpoint &&
                (DockerResourceIdentity.Key("local", previous.Image.Reference) == targetKey ||
                    workingMatched && replacedImageId is not null && previous.Image.Id == replacedImageId);
            var nextPrevious = clearPrevious ? null : entry.Value.PreviousImage;
            if (working == entry.Value.WorkingImage &&
                nextPrevious == entry.Value.PreviousImage &&
                bindings.SequenceEqual(entry.Value.Bindings))
                return entry;
            changed = true;
            return entry with { Value = Normalize(entry.Value with { WorkingImage = working, Bindings = bindings, PreviousImage = nextPrevious }) };
        }).ToArray();
        if (changed) await WriteAsync(new State(1, entries), loaded.Hash, ct).ConfigureAwait(false);
    }

    internal async Task ClearDeletedImageAsync(LocalDesktopInfo desktop, DockerImage image, CancellationToken ct, bool imageIdRemoved = true)
    {
        Directory.CreateDirectory(directory);
        await using var lease = await AcquireWriterAsync(ct).ConfigureAwait(false);
        var loaded = Load();
        var entries = loaded.State.Entries.Select(entry => entry with { Value = entry.Value with
        {
            Bindings = entry.Value.Bindings.Where(binding => !MatchesDeletion(binding, desktop, image, imageIdRemoved)).ToArray(),
            SuppressLegacySelection = entry.Value.SuppressLegacySelection || entry.Value.WorkingImage is {} selected && MatchesDeletion(selected, desktop, image, imageIdRemoved),
            WorkingImage = entry.Value.WorkingImage is {} working && MatchesDeletion(working, desktop, image, imageIdRemoved) ? null : entry.Value.WorkingImage,
            PreviousImage = entry.Value.PreviousImage is {} previous && MatchesDeletion(previous, desktop, image, imageIdRemoved) ? null : entry.Value.PreviousImage
        }}).ToArray();
        await WriteAsync(new State(1, entries), loaded.Hash, ct).ConfigureAwait(false);
    }

    private async Task WriteAsync(State state, string? originalHash, CancellationToken ct)
    {
        var temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, state, JsonOptions, ct).ConfigureAwait(false);
                stream.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            if (Load().Hash != originalHash) throw new IOException("Файл настроек образов изменён во время сохранения.");
            if (originalHash is null) File.Move(temporary, SettingsPath);
            else File.Replace(temporary, SettingsPath, null);
        }
        finally { File.Delete(temporary); }
    }

    public async Task<LocalImagePreferences> InitializeAsync(LocalProjectKey key, DocumentSet documents, CancellationToken ct)
    {
        if (key.Canonical() != LocalProjectKey.From(documents).Canonical()) throw new ArgumentException("Конфигурация не соответствует проекту.");
        if (Read(key) is { } existing) return existing;
        var value = await ImportAsync(documents.Project.RepositoryPath, ct).ConfigureAwait(false);
        await SaveAsync(key, value, ct).ConfigureAwait(false);
        return value;
    }

    public Task SaveBasePasswordAsync(LocalProjectKey key, string? password) => secrets.SetAsync(SecretScope(key), "BASE_PASSWORD", password);
    public Task<string?> ReadBasePasswordAsync(LocalProjectKey key) => secrets.GetAsync(SecretScope(key), "BASE_PASSWORD");
    private static string SecretScope(LocalProjectKey key)
    {
        key = key.Canonical();
        return string.Join('\0', "local-image-base", key.ProjectId, key.ConfigurationPath);
    }

    private (State State, string? Hash) Load()
    {
        if (!File.Exists(SettingsPath)) return (new(1, []), null);
        try
        {
            using var stream = File.Open(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 16 * 1024 * 1024) throw new IOException("Файл настроек образов слишком велик.");
            using var bytes = new MemoryStream(); stream.CopyTo(bytes);
            var buffer = bytes.ToArray();
            var state = JsonSerializer.Deserialize<State>(buffer, JsonOptions);
            if (state is null || state.Version != 1 || state.Entries is null) throw new IOException("Неподдерживаемый формат настроек образов.");
            var keys = new HashSet<LocalProjectKey>();
            foreach (var entry in state.Entries)
            {
                if (entry is null || entry.Key is null || entry.Value is null || !keys.Add(entry.Key.Canonical()))
                    throw new IOException("Повреждена идентичность проекта в настройках образов.");
                Validate(entry.Value);
                if (entry.Value.PendingApply is { } pending && (pending.Project.Canonical() != entry.Key.Canonical() ||
                    pending.OperationId == Guid.Empty || !Enum.IsDefined(pending.Phase) || pending.ProjectSelection&&pending.ConfigurationRecoveryPath is not null)) throw new IOException("Повреждена запись применения образа.");
            }
            return (state with { Entries = state.Entries.Select(entry => entry with { Value = Normalize(entry.Value) }).ToArray() }, Convert.ToHexString(SHA256.HashData(buffer)));
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        { throw new IOException("Не удалось прочитать настройки образов. Исходный файл сохранён.", error); }
    }

    private async Task<FileStream> AcquireWriterAsync(CancellationToken ct)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return File.Open(Path.Combine(directory, "local-images.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (timer.Elapsed < TimeSpan.FromSeconds(5)) { await Task.Delay(50, ct).ConfigureAwait(false); }
        }
    }

    private static string? Fingerprint(LocalImagePreferences? value) => value is null ? null : JsonSerializer.Serialize(value, JsonOptions);
    private static void Validate(LocalImagePreferences value)
    {
        if (value.Composition is null || value.Composition.Base is null || value.Composition.Platform is null || value.Bindings is null || value.Notices is null ||
            !Enum.IsDefined(value.Composition.BaseFormat) || value.Bindings.Any(binding => binding is null || binding.Image is null || string.IsNullOrWhiteSpace(binding.EngineId)) ||
            value.Bindings.Select(binding => binding.Profile).Distinct(StringComparer.Ordinal).Count() != value.Bindings.Count)
            throw new IOException("Повреждены настройки состава или привязки образа.");
        foreach(var binding in new[]{value.WorkingImage,value.PreviousImage}.OfType<LocalImageBinding>())
            if(binding.Image is null||string.IsNullOrWhiteSpace(binding.EngineId)||string.IsNullOrWhiteSpace(binding.Image.Context)||string.IsNullOrWhiteSpace(binding.Image.Endpoint)||
                !System.Text.RegularExpressions.Regex.IsMatch(binding.Image.Id,@"\Asha256:[a-f0-9]{64}\z")||
                !System.Text.RegularExpressions.Regex.IsMatch(binding.Image.Reference,@"\A[a-zA-Z0-9][a-zA-Z0-9._/:-]*(?:@sha256:[a-fA-F0-9]{64})?\z"))
                throw new IOException("Повреждены настройки рабочего или предыдущего образа.");
    }
    private static LocalImagePreferences Normalize(LocalImagePreferences value)
    {
        Validate(value);
        static RemoteImageInput Local(RemoteImageInput input) => new(input.LocalPath);
        var inputs = value.Composition;
        var unique=value.Bindings.Select(binding=>binding with{Profile=null}).Distinct().ToArray();
        return value with { WorkingImage=value.WorkingImage??(!value.SuppressLegacySelection&&unique.Length==1?unique[0]:null),
            SuppressLegacySelection=value.WorkingImage is null&&value.SuppressLegacySelection, Composition = inputs with { Base = Local(inputs.Base), Platform = Local(inputs.Platform),
            Edt = inputs.Edt is null ? null : Local(inputs.Edt), RunnerServerPath = null, RunnerStorageScope = null,
            ServerWithoutInternet = false, ImageFilesDirectory = "" } };
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(type =>
        {
            if (type.Type != typeof(RemoteImageInputs) && type.Type != typeof(RemoteImageInput)) return;
            foreach (var property in type.Properties.Where(property => property.Name is "ExistingServerPath" or "StorageScope" or
                "RunnerServerPath" or "RunnerStorageScope" or "ServerWithoutInternet" or "ImageFilesDirectory").ToArray()) property.ShouldSerialize = (_, _) => false;
        });
        return new(V8Ci.Gui.Storage.SettingsJson.Options) { TypeInfoResolver = resolver };
    }

    private static async Task<LocalImagePreferences> ImportAsync(string repository, CancellationToken ct)
    {
        var inputs = new RemoteImageInputs { PlatformVersion = "", EdtVersion = "" };
        var notices = new List<string>();
        var legacy = Path.Combine(repository, ".v8-ci", "gui", "docker.json");
        if (!File.Exists(legacy)) return new(inputs, []);
        try
        {
            if (new FileInfo(legacy).Length > 10 * 1024 * 1024) throw new IOException("Legacy-файл слишком велик.");
            var json = JsonNode.Parse(await File.ReadAllTextAsync(legacy, ct).ConfigureAwait(false)) as JsonObject;
            if (json is null || json["version"]?.GetValue<int>() != 1) throw new JsonException();
            string Text(params string[] keys)
            {
                JsonNode? node = json;
                foreach (var part in keys) node = (node as JsonObject)?[part];
                return node is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : "";
            }
            string LocalPath(string value) => string.IsNullOrWhiteSpace(value) ? "" : Path.GetFullPath(value, repository);
            var seed = LocalPath(Text("distributions", "seed"));
            var format = Text("seed");
            if (Directory.Exists(seed)) seed = Path.Combine(seed, "1Cv8.1CD");
            var extension = Path.GetExtension(seed);
            RemoteBaseFormat? baseFormat = extension.Equals(".dt", StringComparison.OrdinalIgnoreCase) ? RemoteBaseFormat.Dump :
                extension.Equals(".1CD", StringComparison.OrdinalIgnoreCase) ? RemoteBaseFormat.File : null;
            if (seed.Length > 0 && (baseFormat is null || (format is "file" && baseFormat != RemoteBaseFormat.File) || (format is "server" && baseFormat != RemoteBaseFormat.Dump)))
            { seed = ""; notices.Add("Выберите исходную базу: формат в Legacy-настройках неоднозначен."); }
            var edt = LocalPath(Text("distributions", "edt"));
            inputs = inputs with { Base = new(seed), BaseFormat = baseFormat ?? RemoteBaseFormat.Dump,
                Platform = new(LocalPath(Text("distributions", "platform"))), PlatformVersion = Text("onecVersion"),
                Edt = edt.Length == 0 ? null : new(edt), EdtVersion = edt.Length == 0 ? "" : Text("edtVersion"),
                RunnerRepository = Text("script", "runnerRepository") is { Length: > 0 } repo ? repo : RemoteImageInputs.DefaultRunnerRepository,
                RunnerRevision = Text("script", "runnerRevision") is { Length: > 0 } revision ? revision : "develop" };
            if (edt.Length == 0) notices.Add("EDT не перенесён: проверьте выбор «Без EDT» или укажите дистрибутив.");
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        { notices.Add("Не удалось перенести Legacy-настройки; выберите исходные файлы в мастере."); }
        return new(inputs, []) { Notices = notices };
    }
}
