using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Shell;

namespace V8Ci.Gui.Tests;

public sealed class DirtySwitchTests
{
    [Fact]
    public async Task RefreshReadsExternalChangesAfterResolvingDraft()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-refresh-").FullName;
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\ndefault_pipeline: ci\n");
            var model = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")),
                operations: new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(root, "operations")));
            var project = ProjectCatalog.Resolve(root);
            Assert.True(await model.SelectProjectAsync(project, CancellationToken.None), model.Error);
            model.Documents!.SetYamlValue(config, ["default_pipeline"], "draft");
            await File.WriteAllTextAsync(config, "version: 2\ndefault_pipeline: external\n");

            model.ResolveDirty = (_, _) => Task.FromResult(DirtySwitchChoice.Cancel);
            Assert.False(await model.RefreshProjectAsync(CancellationToken.None));
            Assert.Contains("draft", model.SelectedDocument!.Draft);

            model.ResolveDirty = (_, _) => Task.FromResult(DirtySwitchChoice.Discard);
            Assert.True(await model.RefreshProjectAsync(CancellationToken.None), model.Error);
            Assert.Equal(project.Id, model.SelectedProject!.Id);
            Assert.Contains("external", model.SelectedDocument!.Draft);
            Assert.False(model.Documents!.IsDirty);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PendingDirtyDecisionPreventsConcurrentSwitchAndSave()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-switch-concurrent-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
            var second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            var config = Path.Combine(first, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\ndefault_pipeline: ci\n");
            var model = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid())));
            await model.SelectProjectAsync(ProjectCatalog.Resolve(first), CancellationToken.None);
            model.Documents!.SetYamlValue(config, ["default_pipeline"], "check");
            var decision = new TaskCompletionSource<DirtySwitchChoice>();
            model.ResolveDirty = (_, _) => decision.Task;
            var switching = model.SelectProjectAsync(ProjectCatalog.Resolve(second), CancellationToken.None);
            Assert.True(model.IsBusy);
            Assert.False(model.CanReviewSave);
            Assert.False(await model.SaveDocumentsAsync(CancellationToken.None));
            Assert.False(await model.SelectProjectAsync(ProjectCatalog.Resolve(second), CancellationToken.None));
            decision.SetResult(DirtySwitchChoice.Cancel);
            Assert.False(await switching);
            Assert.False(model.IsBusy);
            Assert.Equal(first, model.RepositoryPath);
            Assert.Contains("check", model.SelectedDocument!.Draft);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(DirtySwitchChoice.Cancel, false, false)]
    [InlineData(DirtySwitchChoice.Discard, true, false)]
    [InlineData(DirtySwitchChoice.Save, true, true)]
    public async Task SwitchingDirtyProjectHonorsChoice(DirtySwitchChoice choice, bool switched, bool saved)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-switch-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
            var second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            var config = Path.Combine(first, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\ndefault_pipeline: ci\n");
            var model = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid())));
            await model.SelectProjectAsync(ProjectCatalog.Resolve(first), CancellationToken.None);
            model.Documents!.SetYamlValue(config, ["default_pipeline"], "check");
            model.ResolveDirty = (_, _) => Task.FromResult(choice);
            Assert.Equal(switched, await model.SelectProjectAsync(ProjectCatalog.Resolve(second), CancellationToken.None));
            Assert.Equal(switched ? second : first, model.RepositoryPath);
            Assert.Equal(saved, (await File.ReadAllTextAsync(config)).Contains("check"));
            if (switched)
            {
                await model.SelectProjectAsync(ProjectCatalog.Resolve(first), CancellationToken.None);
                Assert.False(model.Documents!.IsDirty);
            }
            else Assert.True(model.Documents!.IsDirty);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task FailedSaveDoesNotSwitchProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-switch-failure-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
            var second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            var config = Path.Combine(first, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\ndefault_pipeline: ci\n");
            var model = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups"), (_, _, _) => throw new IOException()), operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid())));
            await model.SelectProjectAsync(ProjectCatalog.Resolve(first), CancellationToken.None);
            model.Documents!.SetYamlValue(config, ["default_pipeline"], "check");
            model.ResolveDirty = (_, _) => Task.FromResult(DirtySwitchChoice.Save);
            Assert.False(await model.SelectProjectAsync(ProjectCatalog.Resolve(second), CancellationToken.None));
            Assert.Equal(first, model.RepositoryPath);
            Assert.True(model.Documents.IsDirty);
            Assert.NotNull(model.Error);
        }
        finally { Directory.Delete(root, true); }
    }
}
