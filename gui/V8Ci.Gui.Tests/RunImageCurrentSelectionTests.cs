using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class RunImageCurrentSelectionTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CurrentImageIsVisibleImmediatelyWithoutDockerOrProjectReservation(bool savedImage, bool missingImage)
    {
        var root = Directory.CreateTempSubdirectory("immediate-run-image-").FullName;
        const string reference = "registry.example/team/ci:current";
        try
        {
            await Sta.RunAsync(async () =>
            {
                await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines: {ci: []}\nexecutor: {type: docker" +
                    (missingImage ? "" : ", image: '" + reference + "'") + "}\n");
                var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), default);
                var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "environment"), default);
                var store = new LocalImageSettingsStore(Path.Combine(root, "settings"));
                var key = LocalProjectKey.From(documents);
                var preferences = await store.InitializeAsync(key, documents, default);
                const string savedReference = "local/saved:current";
                if (savedImage)
                    await store.SaveAsync(key, preferences with { WorkingImage = new(null,
                        new DockerImage(savedReference, "sha256:" + new string('a', 64), 1, "desktop-linux", "endpoint", "fingerprint"), "engine") }, default);
                using var operations = new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(root, "operations"));
                using var model = new RunViewModel(documents, environment, inheritedEnvironment: () => throw new Exception("Display must not probe Docker"),
                    operations: operations, localImages: store);
                var view = new RunView { DataContext = model };
                view.Measure(new System.Windows.Size(1000, 800));
                view.Arrange(new System.Windows.Rect(0, 0, 1000, 800));
                view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);
                var display = Assert.IsType<System.Windows.Controls.TextBlock>(view.FindName("CurrentRunImageText"));
                Assert.Equal(savedImage ? savedReference : missingImage ? "Образ не выбран" : reference, display.Text);
                Assert.Equal(System.Windows.Visibility.Visible, display.Visibility);
                Assert.Empty(operations.Active);
                Assert.True(operations.CanUseProject(documents.Project));
                Assert.False(model.IsBusy);
                Assert.Null(store.Read(key)!.PendingApply);
                view.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.LoadedEvent));
                try
                {
                    documents.SetYamlValue(documents.ConfigurationPath, ["executor", "image"], "local/changed:current");
                    view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);
                    Assert.Equal(savedImage ? savedReference : "local/changed:current", display.Text);
                    Assert.Empty(operations.Active);
                }
                finally { view.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.UnloadedEvent)); }
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfiguredImageAppearsCurrentUntilAnExplicitImageIsSelected(bool profileImage)
    {
        var root = Directory.CreateTempSubdirectory("current-run-image-").FullName;
        const string reference = "registry.example/team/otus-jenkins-xml-ci:current";
        var id = "sha256:" + new string('a', 64);
        try
        {
            var executor = "executor: {type: docker, image: '" + reference + "'}\n";
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines: {ci: []}\n" +
                (profileImage ? "default_profile: server\nprofiles:\n  server:\n    " + executor : executor));
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), default);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "environment"), default);
            var store = new LocalImageSettingsStore(Path.Combine(root, "settings"));
            var key = LocalProjectKey.From(documents);
            var preferences = await store.InitializeAsync(key, documents, default);
            using var model = new RunViewModel(documents, environment, localImages: store);
            var configured = new ServerImage(reference, id, [], true);
            Assert.True(model.IsCurrentRunImage(configured));
            Assert.False(model.IsCurrentRunImage(configured with { Reference = "local/other:tag" }));

            var selected = new DockerImage("local/selected:tag", id, 1, "desktop-linux", "endpoint", "fingerprint");
            await store.SaveAsync(key, preferences with { WorkingImage = new(null, selected, "engine") }, default);
            Assert.False(model.IsCurrentRunImage(configured));
            Assert.True(model.IsCurrentRunImage(configured with { Reference = selected.Reference }));
            Assert.False(model.IsCurrentRunImage(configured with { Reference = selected.Reference, Id = "sha256:" + new string('b', 64) }));
        }
        finally { Directory.Delete(root, true); }
    }
}
