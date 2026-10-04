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
                var model = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")));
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
