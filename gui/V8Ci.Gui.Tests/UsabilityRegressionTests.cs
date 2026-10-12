using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class UsabilityRegressionTests
{
    [Fact]
    public void TooltipPopupHasContrastingDarkColors()
    {
        Sta.Run(() =>
        {
            var dictionary = new ResourceDictionary();
            dictionary.MergedDictionaries.Add(new() { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
            dictionary.MergedDictionaries.Add(new() { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
            var box = new TextBox { Text = "desktop-linux" };
            var window = new Window { Left = -20000, Top = -20000, Width = 500, Height = 100, Content = box, ShowInTaskbar = false, Resources = dictionary };
            var tip = new ToolTip { Content = "Пустое значение использует текущий context Docker.", PlacementTarget = box, Resources = dictionary,
                Style = (Style)dictionary[typeof(ToolTip)] };
            try
            {
                window.Show(); tip.IsOpen = true;
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(tip.IsOpen); Assert.True(tip.ActualWidth > 100);
                Assert.Equal(Color.FromRgb(35, 48, 61), Assert.IsType<SolidColorBrush>(tip.Background).Color);
                Assert.Equal(Color.FromRgb(237, 242, 248), Assert.IsType<SolidColorBrush>(tip.Foreground).Color);
                if (Environment.GetEnvironmentVariable("V8CI_GUI_TOOLTIP_REPORT") is { } report)
                {
                    var bitmap = new RenderTargetBitmap((int)Math.Ceiling(tip.ActualWidth), (int)Math.Ceiling(tip.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(tip); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = File.Create(report); encoder.Save(stream);
                }
            }
            finally { tip.IsOpen = false; window.Close(); }
        });
    }

    [Fact]
    public async Task ExistingProjectEnvironmentIsReadWithoutCreatingDrafts()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-usability-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\n");
            await File.WriteAllTextAsync(Path.Combine(root, ".env"), "CI_IMAGE=example:latest\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "env-state"), CancellationToken.None);
            Assert.Equal(EnvironmentSource.PlainFile, environment.Source);
            Assert.Equal("example:latest", environment.ReadValue("CI_IMAGE"));
            Assert.False(documents.IsDirty);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ProtectedEnvironmentCreatedThroughRequestedAliasCanReopen()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci-alias-test-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\n");
            var project = ProjectCatalog.Resolve(root);
            var path = Path.Combine(root, "environment.bin");
            var entropy = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes("{\"Version\":1}"), entropy, DataProtectionScope.CurrentUser);
            await File.WriteAllBytesAsync(path, encrypted);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var file = await documents.AddDocumentAsync(path, DocumentRole.ProtectedEnvironment, CancellationToken.None);
            Assert.Equal("{\"Version\":1}", file.Draft);
            file.Draft = "{\"Version\":2}";
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            Assert.Equal("{\"Version\":2}", (await documents.AddDocumentAsync(path, DocumentRole.ProtectedEnvironment, CancellationToken.None)).Draft);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task TestParametersUseCompactFieldsAndAnOnDemandFileEditor()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-test-form-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var file = Path.Combine(root, "VAParams.json");
            File.WriteAllText(file, "{\"Version\":\"1.2.041.1\",\"Lang\":\"ru\",\"SikuliXServer\":{\"Unused\":\"keep\"}}");
            var document = await documents.AddDocumentAsync(file, DocumentRole.TestSettings, CancellationToken.None);
            Sta.Run(() =>
            {
                var view = new ConfigurationFormView { Documents = documents, Section = "Тесты" };
                var children = Descendants(view).ToArray();
                Assert.Contains(children.OfType<TextBox>(), item => Equals(item.Tag, "/Lang"));
                Assert.DoesNotContain(children.OfType<Expander>(), item => Equals(item.Header, "SikuliXServer"));
                var source = Assert.Single(children.OfType<TextBox>(), item => Equals(item.Tag, "source:" + file));
                var language = Assert.Single(children.OfType<TextBox>(), item => Equals(item.Tag, "/Lang"));
                language.Text = "en";
                Assert.Contains("\"en\"", source.Text);
                source.Text = source.Text.Replace("keep", "retained");
                Assert.Contains("\"en\"", document.Draft);
                Assert.Contains("\"Unused\":\"retained\"", document.Draft);
                var editor = Assert.Single(children.OfType<Expander>(), item => Equals(item.Tag, "source-editor:" + file));
                editor.RaiseEvent(new RoutedEventArgs(Expander.CollapsedEvent));
                var refreshed = Assert.Single(Descendants(view).OfType<TextBox>(), item => Equals(item.Tag, "/Lang"));
                Assert.Equal("en", refreshed.Text);
                refreshed.Text = "de";
                Assert.Contains("\"de\"", document.Draft);
            });
        }
        finally { Directory.Delete(root, true); }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index); yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
        if (parent is ContentControl control && control.Content is DependencyObject content && VisualTreeHelper.GetChildrenCount(parent) == 0)
        { yield return content; foreach (var child in Descendants(content)) yield return child; }
        if (parent is Panel panel && VisualTreeHelper.GetChildrenCount(parent) == 0)
            foreach (UIElement child in panel.Children) { yield return child; foreach (var descendant in Descendants(child)) yield return descendant; }
    }
}
