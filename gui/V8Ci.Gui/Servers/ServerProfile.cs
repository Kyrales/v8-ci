using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Servers;

public enum ServerAuthentication { Password, PrivateKey }

public sealed record ServerProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Host { get; init; } = "";
    public int Port { get; init; } = 22;
    public string Username { get; init; } = "";
    public ServerAuthentication Authentication { get; init; }
    public string PrivateKeyPath { get; init; } = "";
    public string HostKeyFingerprint { get; init; } = "";
    public string StateRoot { get; init; } = "/srv/v8-ci";
    public string BinaryPath { get; init; } = "/usr/local/bin/v8-ci";
    public string PolicyPath { get; init; } = "/srv/v8-ci/policy.yaml";
    public bool ServerWithoutInternet { get; init; }
    public bool DoNotStoreDistributions { get; init; }
    public bool DoNotStoreSystemDistributions { get; init; }
    public string ImageFilesDirectory { get; init; } = "";
    public string LocalBinaryPath { get; init; } = "";
    public Dictionary<string,System.Text.Json.Nodes.JsonObject> ProjectBindings { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore] internal string? ProjectScope { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] internal ServerProfile? LegacyProfile { get; init; }
    public string CiProvider { get; init; } = "";
    public string? ProjectUrl { get; init; }
    public string? CiProjectId { get; init; }
    public string? WorkingImage { get; init; }
    public Dictionary<string, ServerRunImage> DirectImages { get; init; } = [];
    public Dictionary<string, ServerImageApproval[]> ImageApprovals { get; init; } = [];
    public string? LastBuiltImage { get; init; }
    public string? LastBuiltImageId { get; init; }
    public string? ImageRepository { get; init; }
    public string? RollbackImage { get; init; }
    public string? RollbackImageId { get; init; }
    public string? RollbackImageDigest { get; init; }
    public PendingImageChange? PendingImageChange { get; init; }
    public PendingServerMaintenance? PendingMaintenance { get; init; }
    public string? Registry { get; init; }
    public string? DockerConfigPath { get; init; }
    public string? GitLabActivationLockPath { get; init; }
    public string? LaunchRunnerName { get; init; }
    public Guid? ImageOperationId { get; init; }
    public RemoteImageInputs? ImageInputs { get; init; }
    public RemoteImageInputs[] DistributionCleanupInputs { get; init; } = [];
    public RemoteImageInputs? PendingImageInputs { get; init; }
    public LocalServerImageArtifact? LastLocalImage { get; init; }
    public LocalServerImageCheckpoint? LocalImageDelivery { get; init; }

    internal void ValidateConnection()
    {
        if (Uri.CheckHostName(Host) == UriHostNameType.Unknown && !IPAddress.TryParse(Host, out _))
            throw new ArgumentException("Укажите имя хоста или IP-адрес SSH-сервера.");
        if (Port is < 1 or > 65535)
            throw new ArgumentException("Порт SSH должен быть от 1 до 65535.");
        if (string.IsNullOrWhiteSpace(Username) || Username.Any(char.IsControl))
            throw new ArgumentException("Укажите имя пользователя SSH.");
        if (!Enum.IsDefined(Authentication))
            throw new ArgumentException("Укажите способ аутентификации SSH.");
    }
}

public sealed record PendingImageChange(string PreviousReference,string PreviousId,string PreviousDigest,
    string NextReference,string NextId,string NextDigest);
public sealed record PendingServerMaintenance(string Owner,long RunnerId,bool InitiallyPaused,string LockPath,bool ImageAccessOnly = false,
    string? ExpectedBinaryHash = null,string? PreviousBinaryHash = null,bool ImageSwitch = false)
{
    public Guid? LocalPublicationOperationId {get;init;}
    public Guid? RemotePublicationOperationId {get;init;}
}

public sealed partial class ServerProfileStore(string? root = null, SecretStore? secrets = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(V8Ci.Gui.Storage.SettingsJson.Options);
    private readonly string directory = Path.GetFullPath(root ?? V8Ci.Gui.Storage.UserStorage.Root);
    private readonly SecretStore secretStore = secrets ?? new SecretStore();

    public IReadOnlyList<ServerProfile> Load()
    {
        var path = Path.Combine(directory, "servers.json");
        if (!File.Exists(path)) return [];
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var profiles = JsonSerializer.Deserialize<ServerProfile[]>(stream, JsonOptions) ?? [];
        ValidateIdentities(profiles);
        return profiles;
    }

    internal IReadOnlyList<ServerProfile> Load(LocalProjectKey project) => Load().Select(profile=>ServerProjectProfiles.ForProject(profile,project)).ToArray();

    public void Save(IReadOnlyList<ServerProfile> profiles)
    {
        ValidateIdentities(profiles);
        WithWriteLock(() =>
        {
            var latest=Load();
            Write(profiles.Select(profile =>
            {
                var current = latest.FirstOrDefault(item => item.Id == profile.Id);
                if (profile.ProjectScope is null) return profile;
                var saved = ServerProjectProfiles.Persist(profile, current);
                if (current is null || !SameEndpoint(current, profile) || profile.LegacyProfile is not { } original) return saved;
                var direct = new Dictionary<string, ServerRunImage>(saved.DirectImages);
                foreach (var pair in profile.DirectImages)
                    if (original.DirectImages.GetValueOrDefault(pair.Key) != pair.Value) direct[pair.Key] = pair.Value;
                return saved with { DirectImages = direct };
            }).ToArray());
        });
    }

    internal ServerProfile UpdateConnected(ServerProfile connected, LocalProjectKey project,
        Func<ServerProfile, ServerProfile> update)
    {
        ServerProfile? result = null;
        WithWriteLock(() =>
        {
            var profiles = Load().ToArray();
            var index = Array.FindIndex(profiles, profile => profile.Id == connected.Id);
            if (index < 0 || !SameEndpoint(profiles[index], connected) ||
                profiles[index].DockerConfigPath != connected.DockerConfigPath)
                throw new IOException("Настройки подключения к серверу изменились.");
            var latest = profiles[index];
            var scoped=ServerProjectProfiles.ForProject(latest,project);
            result = update(scoped);
            if(scoped.LocalImageDelivery is not null && (result.CiProvider!=scoped.CiProvider||result.ProjectUrl!=scoped.ProjectUrl||result.CiProjectId!=scoped.CiProjectId))
                throw new IOException("Сначала завершите доставку перед изменением привязки CI-проекта.");
            profiles[index] = ServerProjectProfiles.Persist(result, latest, updateConnectedFields: true);
            Write(profiles);
        });
        return result!;
    }

    internal void SaveOne(ServerProfile profile)
    {
        WithWriteLock(() =>
        {
            var latest = Load().ToList();
            var index = latest.FindIndex(item => item.Id == profile.Id);
            var current = index < 0 ? null : latest[index];
            CheckSnapshot(profile, current);
            var saved = ServerProjectProfiles.Persist(profile, current);
            if (index < 0) latest.Add(saved);
            else latest[index] = saved;
            ValidateIdentities(latest);
            Write(latest);
        });
    }

    internal void SaveDiscoveredPaths(ServerProfile expected, ServerInstallationDiscovery.InstallationPaths paths)
    {
        foreach (var path in new[] { paths.BinaryPath, paths.PolicyPath, paths.StateRoot })
            if (ServerSsh.ValidateAbsolutePath(path) == "/")
                throw new ArgumentException("Ожидался путь внутри файловой системы.", nameof(paths));

        WithWriteLock(() =>
        {
            var profiles = Load().ToArray();
            var index = Array.FindIndex(profiles, profile => profile.Id == expected.Id);
            if (index < 0)
                throw new IOException("Профиль сервера больше не существует.");
            var current = profiles[index];
            if (!SameEndpoint(expected, current) || expected.BinaryPath != current.BinaryPath
                || expected.PolicyPath != current.PolicyPath || expected.StateRoot != current.StateRoot)
                throw new IOException("Подключение или пути изменились. Повторите поиск установки.");
            if (ServerProjectProfiles.HasOperations(current))
                throw new IOException("Сначала завершите операции проектов на этом сервере.");

            profiles[index] = current with
            {
                BinaryPath = paths.BinaryPath,
                PolicyPath = paths.PolicyPath,
                StateRoot = paths.StateRoot
            };
            Write(profiles);
        });
    }

    internal ServerProfile ClearRemovedDistributionPaths(ServerProfile connected,IReadOnlySet<string> removed)
    {
        ServerProfile? result=null;
        WithWriteLock(()=>
        {
            var profiles=Load().ToArray();
            var index=Array.FindIndex(profiles,item=>item.Id==connected.Id);
            if(index<0||!SameEndpoint(profiles[index],connected)||profiles[index].DockerConfigPath!=connected.DockerConfigPath)
                throw new IOException("Подключение к серверу изменилось во время очистки.");
            for(var i=0;i<profiles.Length;i++)
            {
                var latest=profiles[i];
                if(!ServerDistributionCleanup.SameServer(latest,connected))continue;
                var bindings=latest.ProjectBindings.ToDictionary(pair=>pair.Key,pair=>(System.Text.Json.Nodes.JsonObject)pair.Value.DeepClone());
                foreach(var binding in bindings.Values)
                {
                    if(binding[nameof(ServerProfile.ImageInputs)]?.Deserialize<RemoteImageInputs>() is {} inputs)
                        binding[nameof(ServerProfile.ImageInputs)]=JsonSerializer.SerializeToNode(ServerImageBuild.ClearRemovedDistributionPaths(inputs,removed));
                    if(binding[nameof(ServerProfile.DistributionCleanupInputs)]?.Deserialize<RemoteImageInputs[]>() is {} pending)
                        binding[nameof(ServerProfile.DistributionCleanupInputs)]=JsonSerializer.SerializeToNode(ClearPending(pending));
                }
                profiles[i]=latest with
                {
                    ImageInputs=latest.ImageInputs is {} legacy?ServerImageBuild.ClearRemovedDistributionPaths(legacy,removed):null,
                    DistributionCleanupInputs=ClearPending(latest.DistributionCleanupInputs),
                    ProjectBindings=bindings
                };
            }
            RemoteImageInputs[] ClearPending(RemoteImageInputs[] pending)=>pending
                .Select(inputs=>ServerImageBuild.ClearRemovedDistributionPaths(inputs,removed))
                .Where(inputs=>inputs.Platform.ExistingServerPath is not null||inputs.Edt?.ExistingServerPath is not null||inputs.RunnerServerPath is not null).ToArray();
            result=profiles[index];
            Write(profiles);
        });
        return result!;
    }

    private static void CheckSnapshot(ServerProfile profile, ServerProfile? current)
    {
        if(current is not null)
        {
            var scoped=profile.ProjectScope is {} key
                ?current.ProjectBindings.GetValueOrDefault(key)?.Deserialize<ServerProfile>():current;
            if(scoped?.LocalImageDelivery is {} delivery &&
                (JsonSerializer.Serialize(delivery)!=JsonSerializer.Serialize(profile.LocalImageDelivery)||
                 scoped.ProjectUrl!=profile.ProjectUrl||scoped.CiProjectId!=profile.CiProjectId||scoped.CiProvider!=profile.CiProvider))
                throw new IOException("Состояние доставки изменилось. Обновите карточку сервера.");
            if(ServerProjectProfiles.HasOperations(current)&&(!SameEndpoint(current,profile)||current.DockerConfigPath!=profile.DockerConfigPath||
                current.StateRoot!=profile.StateRoot||current.BinaryPath!=profile.BinaryPath||current.PolicyPath!=profile.PolicyPath))
                throw new IOException("Сначала завершите операции с образами перед изменением подключения или путей.");
        }
        if (profile.LegacyProfile is { } original && current is not null &&
            (!SameEndpoint(original, current) || original.DockerConfigPath != current.DockerConfigPath ||
             original.BinaryPath != current.BinaryPath || original.PolicyPath != current.PolicyPath || original.StateRoot != current.StateRoot))
            throw new IOException("Профиль был переподключён. Обновите список серверов.");
    }

    internal void UpdateLegacyRecovery(ServerProfile original, ServerProfile updated)
    {
        WithWriteLock(() =>
        {
            var latest = Load().ToArray();
            var index = Array.FindIndex(latest, profile => profile.Id == original.Id);
            if (index < 0 || updated.Id != original.Id)
                throw new IOException("Профиль сервера был удалён или изменён. Обновите список серверов.");
            var current = latest[index];
            if (!SameEndpoint(current, original) || !SameEndpoint(current, updated) ||
                current.PendingMaintenance != original.PendingMaintenance ||
                current.PendingImageChange != original.PendingImageChange ||
                current.ImageOperationId != original.ImageOperationId)
                throw new IOException("Подключение или незавершённая операция сервера изменились. Обновите список серверов.");
            latest[index] = ServerProjectProfiles.ApplyLegacyRecovery(updated, current);
            Write(latest);
        });
    }

    private static bool SameEndpoint(ServerProfile first, ServerProfile second) =>
        first.Host.Equals(second.Host, StringComparison.OrdinalIgnoreCase) && first.Port == second.Port &&
        first.Username == second.Username && first.HostKeyFingerprint == second.HostKeyFingerprint &&
        first.Authentication == second.Authentication && first.PrivateKeyPath == second.PrivateKeyPath;

    private void WithWriteLock(Action save)
    {
        var path = Path.Combine(directory, "servers.json");
        var identity = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        using var mutex = new Mutex(false, "v8-ciservers-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { acquired = true; } // The previous process exited; ownership is ours.
            if (!acquired)
                throw new IOException($"Не удалось дождаться сохранения настроек серверов другим экземпляром GUI: {path}. Повторите сохранение.");
            save();
        }
        finally { if (acquired) mutex.ReleaseMutex(); }
    }

    private void Write(IReadOnlyList<ServerProfile> profiles)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "servers.json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, profiles, JsonOptions);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    public Task SaveCredential(ServerProfile profile, string? value) =>
        secretStore.SetAsync(CredentialScope(profile), "SSH_CREDENTIAL", value);

    public Task<string?> ReadCredential(ServerProfile profile) =>
        secretStore.GetAsync(CredentialScope(profile), "SSH_CREDENTIAL");

    private static string CredentialScope(ServerProfile profile) => string.Join('\0', "ssh", profile.Id.ToString("N"),
        profile.Host.Trim().ToUpperInvariant(), profile.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        profile.Username, profile.HostKeyFingerprint.Trim(), profile.Authentication.ToString(),
        profile.Authentication == ServerAuthentication.PrivateKey ? profile.PrivateKeyPath : "");

    private static void ValidateIdentities(IReadOnlyList<ServerProfile> profiles)
    {
        var ids = new HashSet<Guid>();
        foreach (var profile in profiles)
            if (profile is null || profile.Id == Guid.Empty || !ids.Add(profile.Id))
                throw new InvalidDataException("У профилей серверов должны быть уникальные идентификаторы.");
    }
}
