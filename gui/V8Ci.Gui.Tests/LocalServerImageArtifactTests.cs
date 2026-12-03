using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class LocalServerImageArtifactTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("artifact-fingerprint-").FullName;
    [Fact]
    public async Task FingerprintUsesStagedContentAndRecipeNotDirectoryOrTimestamp()
    {
        var first = Directory.CreateDirectory(Path.Combine(root, "a")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(root, "b")).FullName;
        foreach (var folder in new[] { first, second })
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "Dockerfile"), "FROM image\n");
            await File.WriteAllTextAsync(Path.Combine(folder, "base.dt"), "base contents");
        }
        var expected = await LocalServerImageArtifact.FingerprintAsync(first, default);
        Assert.Equal(expected, await LocalServerImageArtifact.FingerprintAsync(second, default));
        await File.WriteAllTextAsync(Path.Combine(second, "base.dt"), "changed base");
        Assert.NotEqual(expected, await LocalServerImageArtifact.FingerprintAsync(second, default));
        await File.WriteAllTextAsync(Path.Combine(first, "Dockerfile"), "FROM newer-runtime\n");
        Assert.NotEqual(expected, await LocalServerImageArtifact.FingerprintAsync(first, default));
    }

    [Fact]
    public void TagOnlySaveProtectsExistingLocalBindings()
    {
        var image = new DockerImage("local/project:tag", "sha256:" + new string('a',64), 1, "desktop-linux", "endpoint", "fingerprint");
        var binding = new LocalImageBinding(null, image, "engine");
        Assert.Throws<IOException>(() => LocalImageApplication.RequireUnboundTarget([binding], "engine", image.Reference, "sha256:"+new string('b',64)));
        LocalImageApplication.RequireUnboundTarget([binding], "other-engine", image.Reference, "sha256:"+new string('b',64));
        LocalImageApplication.RequireUnboundTarget([binding], "engine", image.Reference, image.Id);
    }

    [Fact]
    public void DeliveryAndVerifiedArtifactSurviveProjectScopedPersistenceIndependently()
    {
        var target = new ServerProfile { Name = "server", Host = "192.0.2.1", HostKeyFingerprint = "key" };
        var project = new LocalProjectKey("project", Path.Combine(root, "v8ci.yaml"));
        var image = new DockerImage("local/project:tag", "sha256:"+new string('a',64), 1, "desktop-linux", "endpoint", "fingerprint");
        var artifact = new LocalServerImageArtifact(Guid.NewGuid(), new(new("desktop-linux","endpoint","fingerprint"), "engine", "version"),
            image, new(), "composition-fingerprint");
        var profile = target with { LastLocalImage = artifact, LocalImageDelivery = new(Guid.NewGuid(), project, target.Host, target.Port,
            target.Username, target.HostKeyFingerprint, target.DockerConfigPath, null, artifact, "ready") };
        var store = new ServerProfileStore(Path.Combine(root, "profiles"));
        store.Save([profile]);
        var loaded = store.Load().Single();
        Assert.Equal(artifact.Image.Id, loaded.LastLocalImage!.Image.Id);
        Assert.NotNull(loaded.LocalImageDelivery);
        store.Save([loaded with { LocalImageDelivery = null }]);
        Assert.Equal(artifact.Fingerprint, store.Load().Single().LastLocalImage!.Fingerprint);
    }
    public void Dispose() => Directory.Delete(root, true);
}
