using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class PolicyViewTests
{
    [Fact]
    public void PolicyViewShowsNamesAndDirectoriesWithoutSecretValues()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-policy-view-" + Guid.NewGuid()); Directory.CreateDirectory(root);
            try
            {
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\ninfobase: {type: file, password: '${IB_PASSWORD}'}\npipelines: {}\n");
                File.WriteAllText(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                var env = EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "env"), CancellationToken.None).GetAwaiter().GetResult();
                env.Set("IB_PASSWORD", EnvValueKind.SecretReference, "policy-view-secret-canary");
                var workspace = PolicyWorkspace.LoadAsync(documents, env, Path.Combine(root, "policies"), CancellationToken.None).GetAwaiter().GetResult();
                var view = new PolicyView { Workspace = workspace };
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                view.RefreshAsync().GetAwaiter().GetResult();
                var names = (ItemsControl)view.FindName("EnvironmentPermissions");
                Assert.Equal(new[] { "IB_PASSWORD" }, names.ItemsSource.Cast<string>().ToArray());
                Assert.DoesNotContain("policy-view-secret-canary", workspace.Preview!.Text);
                Assert.Contains("Настроено автоматически", ((TextBlock)view.FindName("Status")).Text);
                var canvas = new Border { Background = (Brush)view.FindResource("SurfaceBrush"), Padding = new Thickness(24), Child = view };
                canvas.Measure(new Size(1000, 650)); canvas.Arrange(new Rect(0, 0, 1000, 650)); canvas.UpdateLayout();
                Assert.True(names.ActualWidth > 0);
                if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                {
                    Directory.CreateDirectory(output); var bitmap = new RenderTargetBitmap(1000, 650, 96, 96, PixelFormats.Pbgra32); bitmap.Render(canvas);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(output, "g5-policy-1000.png")); encoder.Save(file);
                }
                documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "password"], "${NEW_PASSWORD}");
                workspace.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
                var save = new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None).GetAwaiter().GetResult();
                Assert.True(save.Success, string.Join("\n", save.Diagnostics));
                var frame = new System.Windows.Threading.DispatcherFrame();
                _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                Assert.Equal(new[] { "NEW_PASSWORD" }, names.ItemsSource.Cast<string>().ToArray());
                Assert.Contains("Доступы подтверждены", ((TextBlock)view.FindName("Status")).Text);
                var replacementRoot = Path.Combine(root, "replacement"); Directory.CreateDirectory(replacementRoot);
                File.WriteAllText(Path.Combine(replacementRoot, "v8ci.yaml"), "version: 2\ninfobase: {type: file, password: '${OTHER_PROJECT}'}\npipelines: {}\n");
                File.WriteAllText(Path.Combine(replacementRoot, "v8project.yaml"), "workPath: work\n");
                var replacement = DocumentSet.LoadAsync(ProjectCatalog.Resolve(replacementRoot), CancellationToken.None).GetAwaiter().GetResult();
                var replacementEnv = EnvironmentWorkspace.LoadAsync(replacement, Path.Combine(root, "env"), CancellationToken.None).GetAwaiter().GetResult();
                var replacementPolicy = PolicyWorkspace.LoadAsync(replacement, replacementEnv, Path.Combine(root, "policies"), CancellationToken.None).GetAwaiter().GetResult();
                view.Workspace = replacementPolicy; view.RefreshAsync().GetAwaiter().GetResult();
                workspace.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
                Assert.Equal(new[] { "OTHER_PROJECT" }, names.ItemsSource.Cast<string>().ToArray());
            }
            finally { Directory.Delete(root, true); }
        });
    }
}
