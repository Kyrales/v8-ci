using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class ConfigurationRoundtripTests
{
    public static IEnumerable<object[]> ConfigFixtures() => Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Config"), "*.yaml")
        .Select(file => new object[] { Path.GetFileName(file) });

    [Theory]
    [MemberData(nameof(ConfigFixtures))]
    public async Task ExistingFixtureRetainsSemanticsAndV1IsReadOnly(string fixture)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Config", fixture);
        var sourceHash = SHA256.HashData(await File.ReadAllBytesAsync(source));
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-roundtrip-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            File.Copy(source, config);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, Path.Combine(root, "recovery"));
            var document = documents.Get(config);
            if (document.SchemaVersion == 1)
            {
                Assert.True(document.IsReadOnly);
                Assert.False(document.CanSave);
                Assert.Throws<InvalidOperationException>(() => document.Draft += "\n# edit");
                Assert.Equal(sourceHash, SHA256.HashData(await File.ReadAllBytesAsync(config)));
                return;
            }
            Assert.Equal(2, document.SchemaVersion);
            var form = new ConfigurationForm(documents, config, "orchestrator");
            var before = form.ReadValue([]);
            var original = form.ReadValue(["cleanup", "timeout"]);
            form.SetValue(["cleanup", "timeout"], JsonValue.Create("20m"));
            var coordinator = new SaveCoordinator(Path.Combine(root, "backups"));
            Assert.True((await coordinator.SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var reload = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, Path.Combine(root, "recovery"));
            var reloadedForm = new ConfigurationForm(reload, config, "orchestrator");
            Assert.Equal("20m", reloadedForm.ReadValue(["cleanup", "timeout"])!.GetValue<string>());
            reloadedForm.SetValue(["cleanup", "timeout"], original);
            Assert.True((await coordinator.SaveAsync(reload, new HashSet<string>(), CancellationToken.None)).Success);
            var final = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, Path.Combine(root, "recovery"));
            Assert.True(JsonNode.DeepEquals(before, new ConfigurationForm(final, config, "orchestrator").ReadValue([])), "Roundtrip changed unrelated settings.");
        }
        finally
        {
            Assert.Equal(sourceHash, SHA256.HashData(await File.ReadAllBytesAsync(source)));
            Directory.Delete(root, true);
        }
    }
}
