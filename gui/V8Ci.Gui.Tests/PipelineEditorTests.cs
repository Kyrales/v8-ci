using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class PipelineEditorTests
{
    [Fact]
    public void DatabaseErrorsUseBlockNamesAndListAllConflictingAssignments()
    {
        PipelineDraftStep[] steps =
        [
            new("prep", "v8.prepare", null, [], null, null, null),
            new("stream", "v8.test.va", "sales", [], null, null, null),
            new("stream-2", "v8.test.va", "sales", [], null, null, null),
            new("other", "v8.test.va", "other-block", [], null, null, null),
        ];
        var databases = new Dictionary<string, string?> { ["prep"] = " Base ", ["stream"] = "base",
            ["stream-2"] = "base", ["other"] = "base" };
        var missing = PipelineSchemeChecks.ReadFailure("stage stream-2: database is missing for the selected profile", "ci", steps, databases);
        Assert.Equal("sales", missing.Issue?.Stage);
        Assert.Contains("«Vanessa 1», поток VA 2", missing.Issue!.Message);
        Assert.DoesNotContain("stream-2", missing.Issue.Message);
        var duplicate = PipelineSchemeChecks.ReadFailure("stage stream-2: database is assigned to more than one stage", "ci", steps, databases);
        Assert.Contains("«base»", duplicate.Issue!.Message);
        Assert.Contains("«Подготовка базы»", duplicate.Issue.Message);
        Assert.Contains("«Vanessa 1», поток VA 1", duplicate.Issue.Message);
        Assert.Contains("«Vanessa 1», поток VA 2", duplicate.Issue.Message);
        Assert.Contains("«Vanessa 2», поток VA 1", duplicate.Issue.Message);
    }

    [Fact]
    public async Task MakeCfeRoundTripsExtensionNamesAndTimeout()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-cfe-editor-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            Assert.Contains("v8.make.cfe", PipelineEditor.Kinds);
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\npipelines:\n  ci:\n    - v8.make.cfe\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var form = new ConfigurationForm(documents, config, "orchestrator");
            string[] extensions = ["pipelines", "ci", "0", "extensions"];
            string[] timeout = ["pipelines", "ci", "0", "timeout"];
            Assert.Equal("Collection", form.Descriptor(extensions)?.Editor);
            form.SetValue(extensions, new JsonArray(JsonValue.Create("Колонтитулы")));
            form.SetValue(timeout, JsonValue.Create("6m"));
            var updated = new ConfigurationForm(documents, config, "orchestrator");
            Assert.Equal("Колонтитулы", updated.ReadValue([.. extensions, "0"])!.GetValue<string>());
            Assert.Equal("6m", updated.ReadValue(timeout)!.GetValue<string>());
            Assert.DoesNotContain(FieldValidation.ValidateDetailed(documents), issue => issue.Pointer.EndsWith("/extensions", StringComparison.Ordinal));
            updated.Remove(extensions);
            Assert.Null(updated.ReadValue(extensions));
            Assert.Equal("6m", updated.ReadValue(timeout)!.GetValue<string>());
        }
        finally { Directory.Delete(root, true); }
    }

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

public sealed class PipelineDraftTests
{
    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task LegacyTimeoutEditKeepsCommentsAndStructuralEditsStayMultiline(string newline)
    {
        var root = Directory.CreateTempSubdirectory("v8ci-pipeline-yaml-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            var original = """
                version: 2
                pipelines:
                  ci: # selected
                    - step: v8.prepare
                      timeout: 20m # preparation
                    - v8.cleanup

                  other: # keep
                    - v8.make.cf
                """.ReplaceLineEndings(newline) + newline;
            await File.WriteAllTextAsync(path, original);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), default);
            var form = new ConfigurationForm(documents, path, "orchestrator");
            var draft = new PipelineDraft(form, "ci");
            draft.SetSetting(draft.Steps[0].Id, "timeout", JsonValue.Create("21m"));
            Assert.Equal(original.Replace("20m", "\"21m\""), form.Document.Draft);
            draft.Insert("v8.syntax", PipelineDraft.BranchBefore);
            Assert.True(form.Document.IsSyntaxValid, form.Document.Draft + string.Join(" / ", form.Document.Diagnostics));
            Assert.Contains(newline + "    steps:" + newline, form.Document.Draft);
            Assert.Contains("  other: # keep" + newline + "    - v8.make.cf", form.Document.Draft);
            Assert.Equal(new[] { "v8.prepare", "v8.syntax", "v8.cleanup" }, draft.Steps.Select(step => step.Kind));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PipelineDraftInsertsOnOneBranchAndRestoresStreams()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8ci-draft-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(path, "version: 2\npipelines:\n  ci:\n    steps:\n      - {id: prep, step: v8.prepare}\n      - {id: syntax, step: v8.syntax, needs: [prep]}\n      - {id: unit, step: v8.test.yaxunit, needs: [prep]}\n      - {id: sonar, step: sonar.scan, needs: [syntax]}\n      - {id: finish, step: v8.cleanup}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var form = new ConfigurationForm(documents, path, "orchestrator");
            var draft = new PipelineDraft(form, "ci");
            var va = draft.Insert("v8.test.va", "syntax");
            Assert.Equal("syntax", draft.Predecessor(va));
            Assert.Equal(va, draft.Predecessor("sonar"));
            Assert.Equal("prep", draft.Predecessor("unit"));
            draft.Undo();
            Assert.False(draft.Contains(va));
            draft.Redo();
            Assert.True(draft.Contains(va));
            var stream = draft.AddStream(va);
            draft.SetDatabase(stream, "sales");
            draft.Remove(va);
            Assert.Equal("syntax", draft.Predecessor("sonar"));
            draft.Undo();
            Assert.Contains(draft.Steps, item => item.Id == stream && item.Database == "sales");
            draft.SetDescription("Проверки");
            Assert.False(draft.CanRedo);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PipelineDraftReadsLegacySlotAndKeepsNewAssignmentsEmpty()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8ci-draft-databases-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(path, """
                version: 2
                infobase: {type: server, databases: {prepare: previous, va: 'smoke, sales'}}
                profiles:
                  second: {infobase: {type: server, databases: {va: 'smoke'}}}
                  third: {infobase: {type: server, databases: {va: 'third_smoke, third_sales'}}}
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: sales, step: v8.test.va, block: checks, needs: [prep], legacy_va_index: 2}
                      - {id: finish, step: v8.cleanup}
                  new: {steps: []}
                """);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var form = new ConfigurationForm(documents, path, "orchestrator");
            var existing = new PipelineDraft(form, "ci");
            var sales = existing.Steps.Single(step => step.Id == "sales");
            Assert.Equal("sales", existing.DatabaseForProfile(sales, ""));
            Assert.DoesNotContain(PipelineSchemeChecks.Inspect(form, existing), issue => issue.Message.Contains("без тегов"));
            Assert.Null(existing.DatabaseForProfile(sales, "second"));
            Assert.Contains("third_sales", existing.KnownDatabases());
            existing.SetProfileDatabase(sales.Id, "second", "third_sales");
            Assert.Equal("third_sales", existing.DatabaseForProfile(sales, "second"));
            Assert.Equal("sales", existing.DatabaseForProfile(sales, ""));
            existing.Undo();
            Assert.Null(existing.DatabaseForProfile(sales, "second"));
            var stream = existing.AddStream("checks");
            Assert.Contains(PipelineSchemeChecks.Inspect(form, existing), issue => issue.Message.Contains("без тегов"));
            Assert.Null(existing.EffectiveDatabase(existing.Steps.Single(step => step.Id == stream)).Value);
            Assert.Equal("sales", existing.DatabaseForProfile(sales, ""));
            var next = new PipelineDraft(form, "new");
            var prepare = next.Insert("v8.prepare", null);
            Assert.Equal((null, null), next.EffectiveDatabase(next.Steps.Single(step => step.Id == prepare)));
            var storedStep = Assert.IsType<System.Text.Json.Nodes.JsonObject>(form.ReadValue(["pipelines", "new", "steps", "0"]));
            Assert.True(storedStep.ContainsKey("database"));
            Assert.Null(storedStep["database"]);
        }
        finally { Directory.Delete(root, true); }
    }
}
