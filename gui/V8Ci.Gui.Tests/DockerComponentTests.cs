using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class DockerComponentTests
{
    [Theory]
    [InlineData(1024, 720)]
    [InlineData(1366, 768)]
    public void ComponentsFormShowsOnlyItsFieldsAndAllowsScrolling(int width, int height)
    {
        Sta.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("v8-ci-components-ui-").FullName;
            try
            {
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines: {ci: [v8.prepare]}\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                var settings = ImageSettings.LoadAsync(documents, CancellationToken.None).GetAwaiter().GetResult();
                var environment = EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None).GetAwaiter().GetResult();
                using var registry = new OperationRegistry(Path.Combine(root, "operations"));
                using var model = new DockerViewModel(documents, environment, settings, registry);
                model.Mode = "components";
                var view = new DockerBuildView { DataContext = model };
                var scroll = new ScrollViewer { Content = view, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                scroll.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                scroll.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                scroll.Background = (Brush)scroll.FindResource("SurfaceBrush"); scroll.Foreground = (Brush)scroll.FindResource("TextBrush");
                scroll.FontFamily = new FontFamily("Segoe UI"); scroll.FontSize = 13;
                scroll.Measure(new Size(width - 220, height - 150)); scroll.Arrange(new Rect(0, 0, width - 220, height - 150)); scroll.UpdateLayout();
                IEnumerable<DependencyObject> Visible(DependencyObject node)
                {
                    if (node is UIElement { Visibility: not Visibility.Visible }) yield break;
                    yield return node;
                    for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
                        foreach (var child in Visible(VisualTreeHelper.GetChild(node, index))) yield return child;
                }
                var labels = Visible(view).OfType<TextBlock>().Select(text => text.Text).ToArray();
                Assert.Contains("Образ платформы 1С", labels);
                Assert.Contains("Образ EDT", labels);
                Assert.DoesNotContain("Скрипт сборки", labels);
                Assert.DoesNotContain("Параметры образа", labels);
                Assert.Contains(Visible(view).OfType<Button>(), button => Equals(button.Content, "Выбрать каталог базы…"));
                Assert.Equal(2, Visible(view).OfType<TextBox>().Count(input => Equals(System.Windows.Automation.AutomationProperties.GetName(input), "Образ платформы 1С") || Equals(System.Windows.Automation.AutomationProperties.GetName(input), "Образ EDT")));
                scroll.ScrollToBottom(); scroll.UpdateLayout(); Assert.True(scroll.ScrollableHeight > 0);
                if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                {
                    Directory.CreateDirectory(output); scroll.ScrollToTop(); scroll.UpdateLayout();
                    var bitmap = new RenderTargetBitmap(width - 220, height - 150, 96, 96, PixelFormats.Pbgra32); bitmap.Render(scroll);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var image = File.Create(Path.Combine(output, $"components-form-{width}.png")); encoder.Save(image);
                }
            }
            finally { Directory.Delete(root, true); }
        });
    }
    [Fact]
    public async Task ComponentsVersionsDoNotInheritLegacyDefaults()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-components-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines: {ci: [v8.prepare]}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            var form = new DockerBuildForm(settings, () => true, value => value, () => { });
            Assert.Equal("", form.Snapshot("desktop-linux", "components").OnecVersion);
            Assert.Equal("", form.Snapshot("desktop-linux", "components").EdtVersion);
            Assert.Equal("8.5.1.1522", form.Snapshot("desktop-linux", "generated").OnecVersion);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ComponentsSettingsRoundTrip()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-components-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines: {ci: [v8.prepare]}\n");
            var project = ProjectCatalog.Resolve(root);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("components.platformImage", "registry.example/platform:8.3.27.1859");
            settings.Set("components.edtImage", "registry.example/edt:2026.1.2");
            settings.Set("components.onecVersion", "8.3.27.1859");
            settings.Set("components.edtVersion", "2026.1.2");
            settings.Set("components.designerPath", @"C:\Program Files\1cv8\8.3.27.1859\bin\1cv8.exe");
            settings.Set("mode", "components");
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), CancellationToken.None)).Success);
            var loaded = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var saved = await ImageSettings.LoadAsync(loaded, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(loaded, Path.Combine(root, "protected"), CancellationToken.None);
            using var model = new DockerViewModel(loaded, environment, saved, registry);
            Assert.Equal("components", model.Mode);
            Assert.True(model.IsOwnMode);
            Assert.Contains(model.BuildMethods, choice => choice.Id == "components");
            var snapshot = model.Build.Snapshot("desktop-linux", model.Mode);
            Assert.Equal("8.3.27.1859", snapshot.OnecVersion);
            Assert.Equal("2026.1.2", snapshot.EdtVersion);
            Assert.Contains("registry.example/platform:8.3.27.1859", JsonSerializer.Serialize(snapshot));
            Assert.Contains("registry.example/edt:2026.1.2", JsonSerializer.Serialize(snapshot));
            Assert.DoesNotContain("Password", saved.Document.Draft);
        }
        finally { Directory.Delete(root, true); }
    }
}
