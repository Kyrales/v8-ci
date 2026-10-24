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
            form.SetValue(["pipelines", "ci", "0", "tag"], JsonValue.Create("sales"));
            form.SetValue(["pipelines", "ci", "0", "untag"], JsonValue.Create("slow"));
            PipelineEditor.SetKind(form, ["pipelines", "ci", "0"], "v8.test.yaxunit");
            Assert.Null(form.ReadValue(["pipelines", "ci", "0", "tag"]));
            Assert.Null(form.ReadValue(["pipelines", "ci", "0", "untag"]));
            Assert.Equal("untouched", form.ReadValue(["pipelines", "ci", "0", "custom_key"])!.GetValue<string>());
            Assert.Throws<InvalidOperationException>(() => PipelineEditor.Collapse(form, ["pipelines", "ci", "0"]));
            Assert.True(PipelineEditor.CanRetry("v8.test.yaxunit"));
            Assert.False(PipelineEditor.CanRetry("v8.make.cf"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void VaTagFieldsHaveTypedEditorsAndCannotBeNull()
    {
        foreach (var name in new[] {"tag", "untag"})
        {
            var field = Assert.Single(FieldCatalog.All, f => f.Document == "orchestrator" && f.JsonPath == "pipelines.*.*." + name);
            Assert.Equal("Text", field.Editor);
            Assert.Equal("va-tag-csv", field.ValidationRule);
            Assert.False(field.AllowsNull);
        }
    }

    [Fact]
    public void SyntaxAndGraphFieldsHaveTypedEditors()
    {
        Assert.True(PipelineEditor.CanEnableParallel);
        Assert.Contains("v8.syntax", PipelineEditor.Kinds);
        Assert.True(PipelineEditor.CanRetry("v8.syntax"));
        foreach (var path in new[] { "syntax.exception_file", "syntax.modes", "scheduling.max_parallel", "pipelines.*.*.needs", "infobase.databases.syntax", "profiles.*.infobase.databases.syntax" })
            Assert.Contains(FieldCatalog.All, f => f.Document == "orchestrator" && f.JsonPath == path);
    }
}
