using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class PipelineEditorTests
{
    [Fact]
    public async Task DetailedStepPreservesUnknownFieldsAndCannotBeSilentlyCollapsed()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-pipeline-editor-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\npipelines:\n  ci:\n    - v8.test.va\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var form = new ConfigurationForm(documents, config, "orchestrator");
            PipelineEditor.Expand(form, ["pipelines", "ci", "0"]);
            form.SetValue(["pipelines", "ci", "0", "custom_key"], JsonValue.Create("untouched"));
            PipelineEditor.SetKind(form, ["pipelines", "ci", "0"], "v8.test.yaxunit");
            Assert.Equal("untouched", form.ReadValue(["pipelines", "ci", "0", "custom_key"])!.GetValue<string>());
            Assert.Throws<InvalidOperationException>(() => PipelineEditor.Collapse(form, ["pipelines", "ci", "0"]));
            Assert.True(PipelineEditor.CanRetry("v8.test.yaxunit"));
            Assert.False(PipelineEditor.CanRetry("v8.make.cf"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ParallelFieldsRequireCapability()
    {
        Assert.False(PipelineEditor.CanEnableParallel);
        Assert.DoesNotContain(FieldCatalog.All, f => f.Document == "orchestrator" && f.JsonPath.Contains("parallel", StringComparison.OrdinalIgnoreCase));
    }
}
