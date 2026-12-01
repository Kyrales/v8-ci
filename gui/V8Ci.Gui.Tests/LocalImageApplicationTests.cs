using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class LocalImageApplicationTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("local-image-apply-").FullName;
    private static DockerImage Image => new("local/project:8.5.4.2072_no-edt_dt", "sha256:" + new string('a', 64), 10,
        "desktop-linux", "npipe:////./pipe/dockerDesktopLinuxEngine", "fingerprint");

    [Fact]
    public async Task InheritedExecutorKeepsTypeMountsEnvAndOtherProfiles()
    {
        var docs = await Documents("""
        version: 2
        executor:
          type: docker
          image: ${CI_IMAGE}
          env: [ONEC_HASP_SERVER]
          extra_hosts: {license: 192.168.1.103}
          mounts: [{source: C:/work, target: /work, read_only: true}]
        profiles:
          selected: {}
          other: {}
        """);
        var form = new ConfigurationForm(docs, docs.ConfigurationPath, "orchestrator");
        var original = form.ReadValue(["executor"]);
        LocalImageApplication.PrepareProfile(docs, "selected", Image);
        var changed = (JsonObject)form.ReadValue(["profiles", "selected", "executor"])!;
        Assert.Equal("docker", changed["type"]!.GetValue<string>());
        Assert.Equal(Image.Reference, changed["image"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(original!["mounts"], changed["mounts"]));
        Assert.True(JsonNode.DeepEquals(original["extra_hosts"], changed["extra_hosts"]));
        Assert.True(JsonNode.DeepEquals(original["env"], changed["env"]));
        Assert.True(JsonNode.DeepEquals(original, form.ReadValue(["executor"])));
        Assert.Null(form.ReadValue(["profiles", "other", "executor"]));
        Assert.True(docs.Get(docs.ConfigurationPath).CanSave);
    }

    [Fact]
    public async Task ExistingExecutorChangesOnlyImageAndDoesNotSaveDraft()
    {
        var docs = await Documents("version: 2\nprofiles:\n  selected:\n    executor:\n      type: docker\n      image: local/old:tag\n      env: [TEST]\n");
        var before = await File.ReadAllTextAsync(docs.ConfigurationPath);
        LocalImageApplication.PrepareProfile(docs, "selected", Image);
        Assert.Equal(before, await File.ReadAllTextAsync(docs.ConfigurationPath));
        Assert.Equal(Image.Reference, docs.ReadYamlScalar(docs.ConfigurationPath, ["profiles", "selected", "executor", "image"]));
        Assert.Contains("TEST", docs.Get(docs.ConfigurationPath).Draft);
    }

    [Theory]
    [InlineData("version: 2\nexecutor: {type: local}\n", false)]
    [InlineData("version: 2\nexecutor: {type: docker, image: 'local/old:tag'}\n", true)]
    public async Task NativeExecutorAndExistingUserDraftAreNotChanged(string yaml, bool dirty)
    {
        var docs = await Documents(yaml);
        if (dirty) docs.SetDraft(docs.ConfigurationPath, yaml + "# user draft\n");
        var before = docs.Get(docs.ConfigurationPath).Draft;
        Assert.ThrowsAny<InvalidOperationException>(() => LocalImageApplication.PrepareProfile(docs, null, Image));
        Assert.Equal(before, docs.Get(docs.ConfigurationPath).Draft);
    }

    private async Task<DocumentSet> Documents(string yaml)
    {
        var config = Path.Combine(root, "v8ci.yaml");
        await File.WriteAllTextAsync(config, yaml);
        return await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, default, recoveryRoot: Path.Combine(root, "recovery"));
    }
    public void Dispose() => Directory.Delete(root, true);
}
