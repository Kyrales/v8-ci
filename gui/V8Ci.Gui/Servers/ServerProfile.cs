using System.IO;
using System.Net;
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
    public string ImageFilesDirectory { get; init; } = "";
    public string LocalBinaryPath { get; init; } = "";
    public string CiProvider { get; init; } = "";
    public string? ProjectUrl { get; init; }
    public string? CiProjectId { get; init; }
    public string? WorkingImage { get; init; }
    public Dictionary<string, ServerRunImage> DirectImages { get; init; } = [];
    public string? LastBuiltImage { get; init; }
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
    public RemoteImageInputs? PendingImageInputs { get; init; }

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
    string? ExpectedBinaryHash = null,string? PreviousBinaryHash = null,bool ImageSwitch = false);

public sealed class ServerProfileStore(string? root = null, SecretStore? secrets = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string directory = Path.GetFullPath(root ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".v8-ci"));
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

    public void Save(IReadOnlyList<ServerProfile> profiles)
    {
        ValidateIdentities(profiles);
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
