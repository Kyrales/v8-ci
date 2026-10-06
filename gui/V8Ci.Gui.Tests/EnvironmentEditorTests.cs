using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class EnvironmentEditorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlySelectedValueIsRevealedAndTypingImmediatelyChangesSharedDraft(bool projectBindings)
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-env-editor-" + Guid.NewGuid()); Directory.CreateDirectory(root);
            try
            {
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\ndefault_profile: server\nprofiles:\n  server:\n    infobase:\n      type: server\n      user: '${IB_USER}'\n      password: '${IB_PASSWORD}'\n      dbms: {user: '${DB_USER}', password: '${DB_PASSWORD}'}\n      cluster_auth: {user: '${CLUSTER_USER}', password: '${CLUSTER_PASSWORD}'}\npipelines: {}\n");
                File.WriteAllText(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                var workspace = EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "outside"), CancellationToken.None).GetAwaiter().GetResult();
                workspace.Set("FIRST", EnvValueKind.SecretReference, "first-canary"); workspace.Set("SECOND", EnvValueKind.SecretReference, "second-canary");
                if(!projectBindings)workspace.Set("ONEC_VERSION",EnvValueKind.Value,"8.5.1.1522");
                var editor = new EnvironmentEditor(new(workspace, documents,includeProjectBindings:projectBindings), () => Task.FromResult(true));
                try
                {
                    if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                    {
                        var content = (FrameworkElement)editor.Content;
                        content.Measure(new Size(900, 650)); content.Arrange(new Rect(0, 0, 900, 650)); content.UpdateLayout();
                        var bitmap = new RenderTargetBitmap(900, 650, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var stream = File.Create(Path.Combine(output, projectBindings ? "g4-environment-900.png" : "g13-build-parameters-900.png")); encoder.Save(stream);
                    }
                    Assert.DoesNotContain(Elements(editor).OfType<TextBlock>(), text => text.Text.Contains("canary"));
                    if(!projectBindings)Assert.All(Elements(editor).OfType<ComboBox>().Where(combo=>combo.Name is "ProfileChoice" or "SourceChoice"),combo=>Assert.Equal(Visibility.Collapsed,combo.Visibility));
                    if(!projectBindings)
                    {
                        var version=Assert.Single(Elements(editor).OfType<TextBox>(),box=>Equals(box.Tag,"value:ONEC_VERSION"));
                        Assert.Equal("8.5.1.1522",version.Text);version.Text="8.5.1.1600";Assert.Equal(version.Text,workspace.ReadValue("ONEC_VERSION"));
                    }
                    Elements(editor).OfType<Button>().Single(button => Equals(button.Tag, "reveal:FIRST")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    Assert.Single(Elements(editor).OfType<TextBlock>(), text => text.Tag is string tag && tag.StartsWith("revealed:"));
                    Elements(editor).OfType<Button>().Single(button => Equals(button.Tag, "reveal:SECOND")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    Assert.DoesNotContain(Elements(editor).OfType<TextBlock>(), text => text.Text == "first-canary");
                    var input = Elements(editor).OfType<PasswordBox>().Single(box => Equals(box.Tag, "value:FIRST")); input.Password = "changed-canary";
                    Assert.Equal("changed-canary", workspace.ReadValue("FIRST")); Assert.True(documents.IsDirty);
                }
                finally { editor.Close(); }
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public async Task PlaintextConfirmationIsRequiredByCommonSaveAndOnlyOncePerFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-env-consent-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines: {}\n");
            File.WriteAllText(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var model = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "outside"), operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid())));
            Assert.True(await model.SelectProjectAsync(ProjectCatalog.Resolve(root), CancellationToken.None));
            var env = Path.Combine(root, ".env"); await model.EnvironmentSettings!.UsePlainFileAsync(env, CancellationToken.None);
            model.EnvironmentSettings.Set("PASSWORD", EnvValueKind.Value, "canary");
            Assert.False(await model.SaveDocumentsAsync(CancellationToken.None)); Assert.False(File.Exists(env));
            var confirmations = 0;
            model.ConfirmPlaintext = paths => { Assert.Equal(env, Assert.Single(paths)); confirmations++; return Task.FromResult(true); };
            Assert.True(await model.SaveDocumentsAsync(CancellationToken.None));
            model.EnvironmentSettings.Set("PASSWORD", EnvValueKind.Value, "second");
            Assert.True(await model.SaveDocumentsAsync(CancellationToken.None)); Assert.Equal(1, confirmations);
        }
        finally { Directory.Delete(root, true); }
    }

    private static IEnumerable<DependencyObject> Elements(DependencyObject node)
    {
        yield return node;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var descendant in Elements(child)) yield return descendant;
    }
}
