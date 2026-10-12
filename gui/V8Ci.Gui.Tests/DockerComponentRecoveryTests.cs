using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class DockerComponentRecoveryTests
{
    [Fact]
    public async Task RestartShowsRetainedContextButCleanupWaitsForManualDetach()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-recovery-").FullName;
        try
        {
            var project = ProjectCatalog.Resolve(root); var workspace = ComponentImageRecipe.CreateWorkspace(root);
            await File.WriteAllTextAsync(Path.Combine(workspace, "payload.txt"), "private seed");
            var id = Guid.NewGuid(); var registryPath = Path.Combine(root, "operations");
            using (var registry = new OperationRegistry(registryPath))
            {
                registry.Reserve(new OperationSnapshot(id, project, OperationKind.DockerBuild,
                    Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"), [], root, new Dictionary<string, string>(), [], [],
                    dockerEndpoint: "fixture-endpoint", dockerContext: "fixture-context", resourceKeys: ["docker-tag|fixture-endpoint|project-ci:target", "docker-tag|fixture-endpoint|v8-ci-component-build:" + id.ToString("N")]));
                registry.RecordComponentCheckpoint(id, new(workspace, "v8-ci-component-build:" + id.ToString("N"), "project-ci:target", null, null, ComponentBuildPhase.Preparing, []));
                await new OperationRecovery(registry, _ => Task.FromResult(ProcessObservation.Exited)).ReconcileAsync(CancellationToken.None);
            }
            using var reopened = new OperationRegistry(registryPath);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None); settings.Set("mode", "components");
            using var model = new DockerViewModel(documents, environment, settings, reopened);
            Assert.Contains(workspace, model.PreparedContexts); Assert.Equal(workspace, model.PreparedContextPath);
            Assert.True(model.CanOpenPreparedContext); Assert.False(model.CanClearPreparedContext);
            await model.ClearPreparedContextAsync(CancellationToken.None); Assert.True(Directory.Exists(workspace));
            reopened.Detach(id); Assert.True(model.CanClearPreparedContext);
            await model.ClearPreparedContextAsync(CancellationToken.None);
            Assert.False(Directory.Exists(workspace)); Assert.Empty(model.PreparedContexts);
        }
        finally { Directory.Delete(root, true); }
    }
}
