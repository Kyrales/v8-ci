using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class ConfigurationFormTests
{
    [Fact]
    public async Task SwitchingExecutorToLocalRemovesDockerOnlyFields()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-executor-form-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\nprofiles:\n  ci:\n    executor:\n      type: docker\n      image: ci:latest\n      env: [TOKEN]\n      mounts: []\n      extra_hosts: {}\n      custom: retained\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var form = new ConfigurationForm(documents, config, "orchestrator");
            form.SetValue(["profiles", "ci", "executor", "type"], JsonValue.Create("local"));
            var executor = Assert.IsType<JsonObject>(form.ReadValue(["profiles", "ci", "executor"]));
            Assert.False(executor.ContainsKey("image")); Assert.False(executor.ContainsKey("mounts")); Assert.False(executor.ContainsKey("extra_hosts"));
            Assert.Equal("TOKEN", executor["env"]![0]!.GetValue<string>());
            Assert.Equal("retained", executor["custom"]!.GetValue<string>());
            Assert.True(documents.Get(config).NeedsDiffApproval);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CollectionEditsPreserveUnknownStepFieldsAndOrder()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-form-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\n# keep outside\npipelines:\n  ci:\n    - step: v8.test.va\n      custom_key: untouched\n    - v8.cleanup\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var form = new ConfigurationForm(documents, config, "orchestrator");
            form.SetValue(["pipelines", "ci", "0", "retry"], JsonValue.Create(2));
            Assert.Contains("custom_key", documents.Get(config).Draft);
            Assert.True(documents.Get(config).NeedsDiffApproval);
            Assert.True(documents.Get(config).IsSyntaxValid, documents.Get(config).Draft);
            form.Move(["pipelines", "ci"], 0, 1);
            var steps = Assert.IsType<JsonArray>(form.ReadValue(["pipelines", "ci"]));
            Assert.Equal("v8.cleanup", steps[0]!.GetValue<string>());
            Assert.Equal("untouched", steps[1]!["custom_key"]!.GetValue<string>());
            form.Append(["pipelines", "ci"], JsonValue.Create("v8.make.cf"));
            Assert.True(documents.Get(config).IsSyntaxValid, documents.Get(config).Draft);
            form.Remove(["pipelines", "ci", "0"]);
            Assert.Equal(2, Assert.IsType<JsonArray>(form.ReadValue(["pipelines", "ci"])).Count);
            Assert.Contains("# keep outside", documents.Get(config).Draft);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ScalarFormAndSourceUseSameDraft()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-form-sync-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\ndefault_pipeline: ci # retained\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var form = new ConfigurationForm(documents, config, "orchestrator");
            form.SetValue(["default_pipeline"], JsonValue.Create("check"));
            Assert.Contains("# retained", documents.Get(config).Draft);
            Assert.False(documents.Get(config).NeedsDiffApproval);
            documents.SetDraft(config, "version: 2\ndefault_pipeline: other\n");
            Assert.Equal("other", form.ReadValue(["default_pipeline"])!.GetValue<string>());
        }
        finally { Directory.Delete(root, true); }
    }
}
