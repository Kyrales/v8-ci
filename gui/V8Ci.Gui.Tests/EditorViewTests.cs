using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Shell;

namespace V8Ci.Gui.Tests;

public sealed class EditorViewTests
{
    [Fact]
    public void TestSettingsHaveSeparateEditableYaxunitAndVanessaGroups()
    {
        Sta.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("v8-ci-test-groups-").FullName;
            try
            {
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines: {ci: []}\n");
                File.WriteAllText(Path.Combine(root, "v8project.yaml"), "tests:\n  yaxunit:\n    timeouts: {startup_ms: 300000, run_ms: 1200000, total_ms: 1200000}\n  va:\n    params_path: tools/VAParams.json\n    profile: all\n    timeouts: {total_ms: 3600000}\n");
                Directory.CreateDirectory(Path.Combine(root, "tools")); File.WriteAllText(Path.Combine(root, "tools", "VAParams.json"), "{\"Version\":\"1.2.041.1\",\"Lang\":\"ru\"}");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Тесты" };
                view.Measure(new Size(1000, double.PositiveInfinity)); view.Arrange(new Rect(0, 0, 1000, view.DesiredSize.Height)); view.UpdateLayout();
                IEnumerable<DependencyObject> All(DependencyObject node)
                { yield return node; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) foreach (var child in All(VisualTreeHelper.GetChild(node, i))) yield return child; }
                var text = All(view).OfType<TextBlock>().Select(item => item.Text).ToArray();
                Assert.Contains("YAxUnit", text); Assert.Contains("Vanessa Automation", text);
                var timeout = All(view).OfType<TextBox>().Single(item => Equals(item.Tag, "/tests/yaxunit/timeouts/startup_ms"));
                timeout.Text = "400000";
                Assert.Equal(400000L, new ConfigurationForm(documents, Path.Combine(root, "v8project.yaml"), "runner").ReadValue(["tests", "yaxunit", "timeouts", "startup_ms"])!.GetValue<long>());
                Assert.All(All(view).OfType<Expander>().Where(item => item.Tag is string tag && tag.StartsWith("source-editor:")), item => Assert.False(item.IsExpanded));
                if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                {
                    var template = new MainWindow(new ShellViewModel(environmentRoot: Path.Combine(root, "gui-state"), operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid()))), new ProjectCatalog(Path.Combine(root, "catalog.json")));
                    var scroll = new ScrollViewer { Content = view, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                    var window = new Window { Content = scroll, Resources = template.Resources };
                    scroll.SetResourceReference(Control.BackgroundProperty, "SurfaceBrush");
                    view.SetResourceReference(Control.ForegroundProperty, "TextBrush");
                    foreach (var size in new[] { new Size(1280, 900), new Size(1024, 720) })
                    {
                        scroll.Measure(size); scroll.Arrange(new Rect(new Point(), size)); scroll.UpdateLayout();
                        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(scroll);
                        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); Directory.CreateDirectory(output);
                        using var stream = File.Create(Path.Combine(output, $"test-groups-{size.Width}.png")); encoder.Save(stream);
                    }
                    template.Model.DisposeOperations();
                }
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void WpfBitmapActuallyContainsRenderedPixels()
    {
        Sta.Run(() =>
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen()) context.DrawRectangle(Brushes.Red, null, new Rect(0, 0, 10, 10));
            var bitmap = new RenderTargetBitmap(10, 10, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[400]; bitmap.CopyPixels(pixels, 40, 0);
            Assert.Equal(255, pixels[2]); Assert.Equal(255, pixels[3]);
        });
    }

    [Fact]
    public void SourceEditorAndSaveButtonFollowDraftValidity()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-editor-view-" + Guid.NewGuid());
            Directory.CreateDirectory(root);
            var config = Path.Combine(root, "v8ci.yaml");
            File.WriteAllText(config, "version: 2\ndefault_pipeline: ci\n");
            MainWindow? window = null;
            try
            {
                var model = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid())));
                window = new MainWindow(model, new ProjectCatalog(Path.Combine(root, "catalog.json")));
                model.SelectProjectAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                model.SelectedSection = 1;
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1024, 720)); content.Arrange(new Rect(0, 0, 1024, 720)); content.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                var save = (Button)window.FindName("SaveButton");
                Assert.False(save.IsEnabled);
                model.SelectedDocument!.Draft = "version: 2\ndefault_pipeline: check\n";
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Assert.True(save.IsEnabled);
                var output = Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR");
                if (output is not null)
                {
                    var bitmap = new RenderTargetBitmap(1024, 720, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(content);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(output, "g2-editor-1024.png")); encoder.Save(stream);
                }
                model.SelectedDocument.Draft = "version: [\n";
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Assert.False(save.IsEnabled);
                Assert.NotEmpty(model.SelectedDocument.Diagnostics);
                model.SelectedDocument.Draft = "version: 2\ndefault_pipeline: ci\n";
            }
            finally { window?.Close(); Directory.Delete(root, true); }
        });
    }
}
