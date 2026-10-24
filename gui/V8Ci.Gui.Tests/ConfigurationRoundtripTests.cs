using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class ConfigurationRoundtripTests
{
    [Fact]
    public async Task SyntaxAndNeedsRoundtripPreservesOtherSettings()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-syntax-form-").FullName;
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: build/runner\n");
            await File.WriteAllTextAsync(config, "version: 2\nsyntax:\n  exception_file: tools/exceptions.txt\n  modes: [thin-client, server]\nscheduling: { max_parallel: 4 }\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.syntax\n      needs: [v8.prepare]\n    - v8.cleanup\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, Path.Combine(root, "recovery"));
            var form = new ConfigurationForm(documents, config, "orchestrator");
            form.SetValue(["syntax", "exception_file"], JsonValue.Create("tools/known.txt"));
            form.SetValue(["scheduling", "max_parallel"], JsonValue.Create(3));
            form.SetValue(["pipelines", "ci", "1", "needs"], new JsonArray("v8.prepare"));
            Assert.True(FieldValidation.Validate(documents).Count == 0, string.Join("\n", FieldValidation.Validate(documents)));
            documents.ApproveRewrite(config, documents.Get(config).DraftHash);
            var saved = await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None);
            Assert.True(saved.Success, string.Join("\n", saved.Diagnostics));
            var reloaded = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, Path.Combine(root, "recovery"));
            var final = new ConfigurationForm(reloaded, config, "orchestrator");
            Assert.Equal("tools/known.txt", final.ReadValue(["syntax", "exception_file"])!.GetValue<string>());
            Assert.Equal(3L, final.ReadValue(["scheduling", "max_parallel"])!.GetValue<long>());
            Assert.True(JsonNode.DeepEquals(new JsonArray("thin-client", "server"), final.ReadValue(["syntax", "modes"])));
            Assert.True(JsonNode.DeepEquals(new JsonArray("v8.prepare"), final.ReadValue(["pipelines", "ci", "1", "needs"])));
        }
        finally { Directory.Delete(root, true); }
    }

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
            var cleanupBefore = form.ReadValue(["cleanup"]);
            var original = form.ReadValue(["cleanup", "timeout"]);
            form.SetValue(["cleanup", "timeout"], JsonValue.Create("20m"));
            if (document.NeedsDiffApproval) documents.ApproveRewrite(config, document.DraftHash);
            var coordinator = new SaveCoordinator(Path.Combine(root, "backups"));
            var initialSave = await coordinator.SaveAsync(documents, new HashSet<string>(), CancellationToken.None);
            Assert.True(initialSave.Success, string.Join("\n", initialSave.Diagnostics));
            var reload = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, Path.Combine(root, "recovery"));
            var reloadedForm = new ConfigurationForm(reload, config, "orchestrator");
            Assert.Equal("20m", reloadedForm.ReadValue(["cleanup", "timeout"])!.GetValue<string>());
            if (cleanupBefore is null) reloadedForm.Remove(["cleanup"]);
            else if (original is null) reloadedForm.Remove(["cleanup", "timeout"]);
            else reloadedForm.SetValue(["cleanup", "timeout"], original);
            if (reload.Get(config).NeedsDiffApproval) reload.ApproveRewrite(config, reload.Get(config).DraftHash);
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
