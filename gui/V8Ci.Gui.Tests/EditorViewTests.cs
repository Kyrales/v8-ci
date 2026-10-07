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
    public void ProfilesUseSingleCompactFormAndRunnerFilesNeverGenerateFields()
    {
        Sta.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("v8-ci-simple-profiles-").FullName;
            try
            {
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\ndefault_profile: file\ninfobase: {type: file, user: Admin}\nprofiles:\n  file: {}\n  server:\n    infobase: {type: server, server: host, user: Admin, seed: base.dt}\npipelines: {ci: []}\n");
                File.WriteAllText(Path.Combine(root, "v8project.yaml"), "workPath: runner-work\ntests: {execution_timeout_seconds: 3600}\ninfobase: {connection: File=runner}\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Базы и профили" };
                void Layout() { view.Measure(new Size(820, double.PositiveInfinity)); view.Arrange(new Rect(0, 0, 820, view.DesiredSize.Height)); view.UpdateLayout(); }
                IEnumerable<DependencyObject> All(DependencyObject node)
                { yield return node; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) foreach (var child in All(VisualTreeHelper.GetChild(node, i))) yield return child; }
                Layout();
                Assert.Contains(All(view).OfType<TextBlock>(), text => text.Text == "База");
                Assert.Contains(All(view).OfType<TextBlock>(), text => text.Text == "Подключение");
                Assert.Contains(All(view).OfType<TextBlock>(), text => text.Text == "Выполнение");
                Assert.Contains(All(view).OfType<Expander>(), item => item.Header?.ToString() == "Дополнительно" && !item.IsExpanded);
                Assert.DoesNotContain(All(view).OfType<TextBox>(), input => input.Text.Contains("runner"));
                var inherit = All(view).OfType<Button>().Single(button => Equals(button.Content, "Изменить для профиля"));
                inherit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout();
                var user = All(view).OfType<TextBox>().Single(input => Equals(input.Tag, "/profiles/file/infobase/user"));
                user.Text = "CI";
                var form = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
                Assert.Equal("CI", form.ReadValue(["profiles", "file", "infobase", "user"])!.ToString());
                Assert.Equal("Admin", form.ReadValue(["infobase", "user"])!.ToString());
                var selector = All(view).OfType<ComboBox>().Single(item => Equals(item.Tag, "profile-selector")); selector.SelectedValue = "server"; Layout();
                var kind = All(view).OfType<ComboBox>().Single(item => Equals(item.Tag, "/profiles/server/infobase/type")); kind.SelectedValue = "file"; Layout();
                kind = All(view).OfType<ComboBox>().Single(item => Equals(item.Tag, "/profiles/server/infobase/type")); kind.SelectedValue = "server"; Layout();
                Assert.Equal("host", form.ReadValue(["profiles", "server", "infobase", "server"])!.ToString());

                foreach (var section in new[] { "Проект", "Тесты", "Базы и профили" })
                {
                    view.Section = section; Layout();
                    Assert.DoesNotContain(All(view).OfType<TextBlock>(), text => text.Text == "v8project.yaml");
                    Assert.DoesNotContain(All(view).OfType<TextBox>(), input => Equals(input.Tag, "/workPath"));
                }
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void CompactProfileToolbarStaysVisibleWhenAdvancedBodyScrolls()
    {
        Sta.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("v8-ci-profile-layout-").FullName;
            MainWindow? window = null;
            try
            {
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\ndefault_profile: server\nexecutor: {type: docker, image: test:latest}\nprofiles:\n  server:\n    infobase:\n      type: server\n      seed: image:/opt/base.dt\n      server: srv-1c\n      user: Admin\n      password: ${PASS_1C}\n      dbms: {kind: postgresql, server: srv-db, user: ci, password: '${PASS_DB}'}\n      databases: {prepare: ci_prepare, yaxunit: ci_yaxunit, va: ci_va}\n      locks: {mode: local, root: build/locks, timeout: 30m}\npipelines: {ci: []}\n");
                var model = new ShellViewModel(operations: new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(root, "operations")), environmentRoot: Path.Combine(root, "env"));
                window = new MainWindow(model, new ProjectCatalog(Path.Combine(root, "catalog.json")));
                model.SelectProjectAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult(); model.SelectedSection = 2;
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1024, 720)); content.Arrange(new Rect(0, 0, 1024, 720)); content.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                IEnumerable<DependencyObject> All(DependencyObject node)
                { yield return node; for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) foreach (var child in All(VisualTreeHelper.GetChild(node, i))) yield return child; }
                var view = All(content).OfType<ConfigurationFormView>().Single(item => item.Section == "Базы и профили" && item.Parent is Grid);
                var toolbar = All(view).OfType<DockPanel>().Single(item => Equals(item.Tag, "profiles-toolbar"));
                var before = toolbar.TranslatePoint(new Point(), content);
                var advanced = All(view).OfType<Expander>().Single(item => Equals(item.Header, "Дополнительно")); advanced.IsExpanded = true; content.UpdateLayout();
                var scroll = (ScrollViewer)((Grid)view.Content).Children[1]; scroll.ScrollToBottom(); content.UpdateLayout();
                Assert.Equal(before, toolbar.TranslatePoint(new Point(), content)); Assert.True(scroll.ScrollableHeight > 0);
                if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                {
                    scroll.ScrollToTop(); advanced.IsExpanded = false; content.UpdateLayout(); Directory.CreateDirectory(output);
                    var bitmap = new RenderTargetBitmap(1024, 720, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(Path.Combine(output, "profiles-actual-1024.png")); encoder.Save(stream);
                }
            }
            finally { window?.Close(); Directory.Delete(root, true); }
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
