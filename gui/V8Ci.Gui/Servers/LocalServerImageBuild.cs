using System.IO;
using System.Security.Cryptography;
using System.Text;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Servers;

// Artifact identity survives delivery cleanup; a later delivery never changes the image's build label.
public sealed record LocalServerImageArtifact(Guid BuildOperationId, LocalDesktopInfo Desktop, DockerImage Image,
    RemoteImageInputs Inputs, string Fingerprint)
{
    internal static async Task<string> FingerprintAsync(string preparedContext, CancellationToken ct)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Directory.EnumerateFiles(preparedContext, "*", SearchOption.AllDirectories)
                     .OrderBy(path => Path.GetRelativePath(preparedContext, path), StringComparer.Ordinal))
        {
            SeedPreparation.RequireRegular(file);
            digest.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(preparedContext, file).Replace('\\', '/') + "\0"));
            await using var stream = File.OpenRead(file);
            digest.AppendData(await SHA256.HashDataAsync(stream, ct));
        }
        return Convert.ToHexStringLower(digest.GetHashAndReset());
    }
}

public sealed record LocalServerImageCheckpoint(Guid DeliveryId, LocalProjectKey Project, string Host, int Port,
    string Username, string HostKeyFingerprint, string? DockerConfigPath, string? RemoteEngineId,
    LocalServerImageArtifact? Artifact, string Stage)
{
    public RemoteImageInputs Inputs { get; init; } = new();
    internal bool Matches(ServerProfile profile, LocalProjectKey project) => Project.Canonical() == project.Canonical() &&
        Host.Equals(profile.Host, StringComparison.OrdinalIgnoreCase) && Port == profile.Port && Username == profile.Username &&
        HostKeyFingerprint == profile.HostKeyFingerprint && DockerConfigPath == profile.DockerConfigPath;
}
