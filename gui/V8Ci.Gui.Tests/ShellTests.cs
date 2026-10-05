using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Shell;

namespace V8Ci.Gui.Tests;

public sealed class ShellTests
{
    [Fact]
    public void RegistryCardsRemainVisibleAcrossTabsAndSelectTheirProject()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-gui-cards-" + Guid.NewGuid()); Directory.CreateDirectory(root);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            MainWindow? window = null;
            try
            {
                var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"), operations: registry);
                foreach (var name in new[] { "first", "second" })
                {
                    var path = Path.Combine(root, name); Directory.CreateDirectory(path);
                    var project = ProjectCatalog.Resolve(path);
                    registry.Reserve(new(Guid.NewGuid(), project, OperationKind.Run, Path.Combine(root, "v8-ci.exe"), ["run", "ci"], path, new Dictionary<string, string>(), [], []));
                }
                Assert.Equal(2, shell.ActiveBuilds.Count);
                var selected = shell.ActiveBuilds[1];
                shell.SelectBuildAsync(selected, CancellationToken.None).GetAwaiter().GetResult();
                Assert.Equal(selected.Project, shell.SelectedProject);
                Assert.Equal(selected.OperationId, shell.SelectedOperationId);
                window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "projects.json")));
                var content = (FrameworkElement)window.Content;
                foreach (var size in new[] { new Size(1280, 900), new Size(1024, 720) })
                {
                    window.Width = size.Width; window.Height = size.Height;
                    shell.SelectedSection = 5;
                    content.Measure(size); content.Arrange(new Rect(new Point(), size)); Pump(); content.UpdateLayout();
                    Assert.True(selected.IsSelected);
                    Assert.Equal(2, shell.VisibleBuilds.Count());
                    if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                    {
                        Directory.CreateDirectory(output);
                        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var stream = File.Create(Path.Combine(output, $"g9-active-{size.Width}.png")); encoder.Save(stream);
                    }
                }
            }
            finally
            {
                foreach (var record in registry.Active) registry.Release(record.Id);
                window?.Close(); registry.Dispose(); Directory.Delete(root, true);
            }
        });
    }

    [Fact]
    public async Task ReturningToProjectRestoresItsTabAndOperation()
    {
        var first = new ProjectIdentity("first", "C:\\first");
        var second = new ProjectIdentity("second", "C:\\second");
        var model = new ShellViewModel();
        var build = new BuildCardViewModel(first, Guid.NewGuid(), "ci", "Выполняется", "Тесты", "00:05");
        model.ActiveBuilds.Add(build);
        await model.SelectBuildAsync(build, CancellationToken.None);
        model.SelectedSection = 5;
        await model.SelectProjectAsync(second, CancellationToken.None);
        Assert.Null(model.SelectedOperationId);
        Assert.False(build.IsSelected);
        Assert.Equal(0, model.SelectedSection);
        model.SelectedSection = 8;
        await model.SelectProjectAsync(first, CancellationToken.None);
        Assert.Equal(5, model.SelectedSection);
        Assert.Equal(build.OperationId, model.SelectedOperationId);
        Assert.True(build.IsSelected);
        await model.SelectProjectAsync(second, CancellationToken.None);
        Assert.Equal(8, model.SelectedSection);
        Assert.Null(model.SelectedOperationId);
    }

    [Fact]
    public void NineTabsShareProjectAndSelectingBuildOpensItsProject()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-gui-shell-" + Guid.NewGuid());
            Directory.CreateDirectory(Path.Combine(root, "first"));
            Directory.CreateDirectory(Path.Combine(root, "second"));
            MainWindow? window = null;
            try
            {
                var catalog = new ProjectCatalog(Path.Combine(root, "projects.json"));
                var first = catalog.Open(Path.Combine(root, "first"));
                var second = catalog.Open(Path.Combine(root, "second"));
                var model = new ShellViewModel();
                window = new MainWindow(model, catalog) { Width = 1024, Height = 720 };
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1024, 720));
                content.Arrange(new Rect(0, 0, 1024, 720));
                Pump();
                var pathBox = (TextBox)window.FindName("ProjectPathBox");
                var tabs = (TabControl)window.FindName("NavigationTabs");
                Assert.Equal(9, tabs.Items.Count);
                Assert.Equal("Запуск", tabs.Items[0]);
                model.SelectProjectAsync(first, CancellationToken.None).GetAwaiter().GetResult();
                for (var i = 0; i < 9; i++)
                {
                    tabs.SelectedIndex = i;
                    Pump();
                    Assert.Equal(first.RepositoryPath, pathBox.Text);
                    Assert.Equal(first, model.SelectedProject);
                }
                model.SelectProjectAsync(second, CancellationToken.None).GetAwaiter().GetResult();
                Pump();
                Assert.Equal(0, tabs.SelectedIndex);
                Assert.Equal(second.RepositoryPath, pathBox.Text);
                for (var i = 0; i < 3; i++) model.ActiveBuilds.Add(new(first, Guid.NewGuid(), "ci", "Выполняется", "Тесты", "00:42"));
                Assert.Equal(2, model.VisibleBuilds.Count());
                Assert.Equal("Все 3", model.AllBuildsLabel);
                model.SelectBuildAsync(model.ActiveBuilds[2], CancellationToken.None).GetAwaiter().GetResult();
                Pump();
                Assert.Equal(0, tabs.SelectedIndex);
                Assert.Equal(first.RepositoryPath, pathBox.Text);
                Assert.Equal(model.ActiveBuilds[2].OperationId, model.SelectedOperationId);
                Assert.True(model.ActiveBuilds[2].IsSelected);
                Assert.False(model.ActiveBuilds[0].IsSelected);
                content.Measure(new Size(1024, 720));
                content.Arrange(new Rect(0, 0, 1024, 720));
                content.UpdateLayout();
                Assert.True(pathBox.ActualWidth > 200);
                var output = Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR");
                if (output is not null)
                {
                    Directory.CreateDirectory(output);
                    var bitmap = new RenderTargetBitmap(1024, 720, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(content);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(output, "g1-shell-1024.png"));
                    encoder.Save(stream);
                }
                var reloaded = new ProjectCatalog(Path.Combine(root, "projects.json"));
                Assert.Equal(2, reloaded.Projects.Count);
            }
            finally { window?.Close(); Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void OperationSnapshotCopiesInputsAndDoesNotSerializeEnvironment()
    {
        var args = new List<string> { "run", "--gui-events" };
        var env = new Dictionary<string, string> { ["PASSWORD"] = "snapshot-secret-canary" };
        var paths = new List<string> { "v8ci.yaml" };
        var snapshot = new OperationSnapshot(Guid.NewGuid(), new("id", "C:\\project"), OperationKind.Run,
            "v8-ci.exe", args, "C:\\project", env, paths);
        args[0] = "clean"; env["PASSWORD"] = "changed"; paths.Clear();
        Assert.Equal("run", snapshot.Arguments[0]);
        Assert.Equal("snapshot-secret-canary", snapshot.Environment["PASSWORD"]);
        Assert.Single(snapshot.LockedPaths);
        var serialized = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain("snapshot-secret-canary", serialized);
        Assert.DoesNotContain("PASSWORD", serialized);
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
}
