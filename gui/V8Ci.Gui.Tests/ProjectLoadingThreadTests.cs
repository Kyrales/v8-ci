using System.IO;
using System.Windows.Threading;
using System.Windows;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class ProjectLoadingThreadTests
{
    [Fact]
    public void SelectProjectWithBoundRunProfilesAndExistingDockerSettings()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-bound-project-" + Guid.NewGuid());
            Directory.CreateDirectory(Path.Combine(root, ".v8-ci", "gui"));
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            MainWindow? window = null;
            try
            {
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\ndefault_profile: server\ndefault_pipeline: ci\nprofiles:\n  server:\n    executor: {type: docker, image: example:latest}\n    infobase: {type: server}\npipelines:\n  ci: [v8.prepare]\n");
                File.WriteAllText(Path.Combine(root, ".v8-ci", "gui", "docker.json"), "{\"version\":1,\"dockerContext\":\"desktop-linux\"}");
                var model = new ShellViewModel(environmentRoot: Path.Combine(root, "state"), operations: new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(root, "operations")));
                window = new MainWindow(model, new ProjectCatalog(Path.Combine(root, "projects.json")))
                    { Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
                window.Show();
                var selected = model.SelectProjectAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
                PumpUntil(selected);
                Assert.True(selected.GetAwaiter().GetResult(), model.Error);
                PumpUntil(model.EnsureLegacyDockerAsync(CancellationToken.None));
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal("server", model.Run?.SelectedProfile?.Name);
                Assert.Equal("desktop-linux", model.DockerSettings?.Context);
                Assert.NotNull(model.Documents);
                foreach (var document in model.Documents.Documents) document.Draft = document.OriginalText;
            }
            finally { window?.Close(); SynchronizationContext.SetSynchronizationContext(previous); Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void BackgroundDocumentLoadNotifiesOnOwningUiThread()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-ui-loading-" + Guid.NewGuid());
            Directory.CreateDirectory(root);
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\n");
                File.WriteAllText(Path.Combine(root, "docker.json"), "{\"version\":1}");
                var load = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
                PumpUntil(load);
                var documents = load.GetAwaiter().GetResult();
                var uiThread = Environment.CurrentManagedThreadId;
                int? notifiedThread = null;
                documents.Changed += (_, _) => notifiedThread = Environment.CurrentManagedThreadId;
                var add = Task.Run(() => documents.AddDocumentAsync(Path.Combine(root, "docker.json"), DocumentRole.DockerPreferences, CancellationToken.None));
                PumpUntil(add);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.Equal(uiThread, notifiedThread);
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); Directory.Delete(root, true); }
        });
    }

    private static void PumpUntil(Task task)
    {
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(10))
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert.True(task.IsCompleted); task.GetAwaiter().GetResult();
    }
}
