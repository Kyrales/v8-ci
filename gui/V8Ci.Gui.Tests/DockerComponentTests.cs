using System.IO;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task TargetAbsenceRequiresSuccessfulListingInSelectedContext(bool exists, bool unavailable)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-target-").FullName;
        try
        {
            var reference = "fixture-ci:target"; var id = "sha256:" + new string('b', 64);
            var state = Path.Combine(root, "docker.json");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "fixture-context", endpoint = "npipe:////./pipe/fixture", imageId = id,
                imageListExit = unavailable ? 9 : 0, images = exists ? new[] { new { reference, id, size = 123L } } : [] }));
            var client = CreateFixtureClient(root, state);
            if (unavailable) await Assert.ThrowsAsync<IOException>(() => client.FindTagAsync("fixture-context", reference, CancellationToken.None));
            else
            {
                var image = await client.FindTagAsync("fixture-context", reference, CancellationToken.None);
                Assert.Equal(exists, image is not null); if (image is not null) Assert.Equal(id, image.Id);
            }
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false, "8.3.27.1859", true)]
    [InlineData(false, "8.3.27.1860", false)]
    [InlineData(false, "", false)]
    [InlineData(true, "2026.1.2", true)]
    [InlineData(true, "24.04", false)]
    [InlineData(true, "", false)]
    public void ComponentVersionsUseSpecificMetadata(bool edt, string actualVersion, bool accepted)
    {
        var id = "sha256:" + new string('a', 64);
        var expectedVersion = edt ? "2026.1.2" : "8.3.27.1859";
        var labels = new Dictionary<string, string> { ["org.opencontainers.image.version"] = edt ? "24.04" : actualVersion };
        if (edt && actualVersion.Length != 0) labels["edt.version"] = actualVersion;
        using var metadata = JsonDocument.Parse(JsonSerializer.Serialize(new { Id = id, Os = "linux", Architecture = "amd64", Labels = labels }));
        if (accepted) DockerClient.ValidateComponentMetadata(metadata.RootElement, id, expectedVersion, edt);
        else Assert.Throws<IOException>(() => DockerClient.ValidateComponentMetadata(metadata.RootElement, id, expectedVersion, edt));
    }

    [Theory]
    [InlineData("other-id", "linux", "amd64")]
    [InlineData("expected-id", "windows", "amd64")]
    [InlineData("expected-id", "linux", "arm64")]
    public void ComponentMetadataRejectsDifferentIdentityOrPlatform(string id, string os, string architecture)
    {
        using var metadata = JsonDocument.Parse(JsonSerializer.Serialize(new { Id = id, Os = os, Architecture = architecture, Labels = new Dictionary<string, string> { ["onec.version"] = "8.3.27.1859" } }));
        Assert.Throws<IOException>(() => DockerClient.ValidateComponentMetadata(metadata.RootElement, "expected-id", "8.3.27.1859", false));
    }

    [Theory]
    [InlineData("8.3.27.1859", "wrong", true)]
    [InlineData("wrong", "8.3.27.1859", false)]
    public void ComponentSpecificVersionTakesPrecedenceOverGenericVersion(string specific, string generic, bool accepted)
    {
        using var metadata = JsonDocument.Parse(JsonSerializer.Serialize(new { Id = "expected-id", Os = "linux", Architecture = "amd64",
            Labels = new Dictionary<string, string> { ["onec.version"] = specific, ["org.opencontainers.image.version"] = generic } }));
        if (accepted) DockerClient.ValidateComponentMetadata(metadata.RootElement, "expected-id", "8.3.27.1859", false);
        else Assert.Throws<IOException>(() => DockerClient.ValidateComponentMetadata(metadata.RootElement, "expected-id", "8.3.27.1859", false));
    }

    [Fact]
    public async Task ComponentInspectionUsesImmutableIdentityInSelectedContext()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-component-metadata-").FullName;
        try
        {
            var id = "sha256:" + new string('a', 64); var reference = "fixture-platform:current";
            var expectedVersion = "8.3.27.1859";
            var labels = new Dictionary<string, string> { ["onec.version"] = expectedVersion };
            var calls = Path.Combine(root, "calls.jsonl");
            var state = Path.Combine(root, "docker.json");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "fixture-context", endpoint = "npipe:////./pipe/fixture", imageId = id,
                images = new[] { new { reference, id, size = 123L, labels } } }));
            var client = CreateFixtureClient(root, state, calls);
            var image = await client.InspectComponentAsync("fixture-context", reference, expectedVersion, false, CancellationToken.None);
            Assert.Equal(id, image.Id); Assert.Equal("fixture-context", image.Context);
            var commands = (await File.ReadAllLinesAsync(calls)).Select(line => JsonSerializer.Deserialize<JsonElement>(line).GetProperty("args").Deserialize<string[]>()!).ToArray();
            var metadataCommand = Assert.Single(commands, command => command.Contains("--format") && command.Last().Contains("Architecture", StringComparison.Ordinal));
            Assert.Equal(new[] { "--context", "fixture-context", "image", "inspect", id, "--format" }, metadataCommand[..^1]);
            var metadataIndex = Array.IndexOf(commands, metadataCommand);
            var referenceCommand = new[] { "--context", "fixture-context", "image", "inspect", reference, "--format", "{{json .Id}}" };
            Assert.Contains(commands[..metadataIndex], command => command.SequenceEqual(referenceCommand));
            Assert.Contains(commands[(metadataIndex + 1)..], command => command.SequenceEqual(referenceCommand));
        }
        finally { Directory.Delete(root, true); }
    }

    private static DockerClient CreateFixtureClient(string project, string state, string? calls = null)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
        // The fixture takes absolute paths and does not need to hold the disposable project as its working directory.
        var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(project), OperationKind.Plan,
            executable, [], AppContext.BaseDirectory, new Dictionary<string, string>(), [], []);
        var environment = new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state };
        if (calls is not null) environment["V8CI_TEST_DOCKER_CALLS"] = calls;
        return new DockerClient(executable, owner, environment, TimeSpan.FromSeconds(45));
    }

    [Fact]
    public void ComponentsRecipeMatchesRuntimeContract()
    {
        var settings = new DockerBuildSettings { Method = "components", Repository = "fixture-ci", Tag = "candidate", OnecVersion = "8.3.27.1859", EdtVersion = "2026.1.2", SeedMode = "server" };
        var recipe = new ComponentImageRecipe().Generate(settings, "local-platform:owned", "local-edt:owned");
        var dockerfile = recipe["Dockerfile"];
        Assert.Contains("FROM local-platform:owned AS platform", dockerfile);
        Assert.Contains("FROM local-edt:owned AS edt", dockerfile);
        Assert.Contains("cargo build --release --locked", dockerfile);
        Assert.Contains("COPY --from=edt /opt/1C /opt/1C", dockerfile);
        Assert.DoesNotContain("COPY --from=platform /opt/1cv8 /opt/1cv8", dockerfile);
        Assert.Contains("base.dt", dockerfile);
        Assert.Contains("600:999:999", dockerfile);
        Assert.Contains("EDT_JAVA_XMX=12g", dockerfile);
        Assert.Contains("logcfg.xml", recipe["entrypoint.sh"]);
        Assert.Contains("Xvfb", recipe["entrypoint.sh"]);
        Assert.DoesNotContain("{{", dockerfile);
        Assert.DoesNotContain("onec-images", dockerfile);
        Assert.DoesNotContain("platform.run", dockerfile);
    }

    [Theory]
    [InlineData("ubuntu:latest\nRUN echo injection")]
    [InlineData("${CI_PLATFORM_IMAGE}")]
    [InlineData("https://registry.example/platform")]
    public void ComponentReferenceMustBeLiteralDockerReference(string reference)
    {
        var settings = new DockerBuildSettings { Repository = "fixture-ci", OnecVersion = "8.3.27.1859", EdtVersion = "2026.1.2" };
        Assert.Throws<InvalidOperationException>(() => new ComponentImageRecipe().Generate(settings, reference, "edt:2026.1.2"));
    }

    [Theory]
    [InlineData("file", "1Cv8.1CD")]
    [InlineData("server", "base.dt")]
    public async Task ComponentsContextContainsOnlyRecipeAndOwnedSeed(string mode, string name)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-components-context-test-").FullName;
        string? workspace = null;
        try
        {
            var payload = Path.Combine(root, name); await File.WriteAllTextAsync(payload, "fixture seed");
            var settings = new DockerBuildSettings { Method = "components", Repository = "fixture-ci", Tag = "candidate", OnecVersion = "8.3.27.1859", EdtVersion = "2026.1.2", SeedMode = mode };
            workspace = ComponentImageRecipe.CreateWorkspace(root);
            var acl = new DirectoryInfo(workspace).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            var identities = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(rule => rule.IdentityReference.Value).ToArray();
            Assert.Equal(2, identities.Length);
            Assert.Contains(WindowsIdentity.GetCurrent().User!.Value, identities);
            Assert.Contains(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value, identities);
            Directory.CreateDirectory(Path.Combine(workspace, "payload"));
            var ownedPayload = Path.Combine(workspace, "payload", name); File.Copy(payload, ownedPayload);
            var context = await new ComponentImageRecipe().PrepareContextAsync(settings, "local-platform:owned", "local-edt:owned", new PreparedSeed(ownedPayload, new Dictionary<string, string?>()), workspace, CancellationToken.None);
            Assert.Equal(new[] { ".dockerignore", "Dockerfile", "base-ib.tar.gz", "entrypoint.sh", "v8-ci" }, Directory.GetFiles(context).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
            await using (var archive = File.OpenRead(Path.Combine(context, "base-ib.tar.gz")))
            await using (var gzip = new GZipStream(archive, CompressionMode.Decompress))
            await using (var tar = new TarReader(gzip))
            {
                var entry = await tar.GetNextEntryAsync(); Assert.NotNull(entry);
                Assert.Equal(name, entry.Name); Assert.Equal(999, entry.Uid); Assert.Equal(999, entry.Gid);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, entry.Mode);
                using var text = new StreamReader(entry.DataStream!); Assert.Equal("fixture seed", await text.ReadToEndAsync());
                Assert.Null(await tar.GetNextEntryAsync());
            }
            var request = new DockerBuildRequest("fixture-ci:candidate", context, Path.Combine(context, "Dockerfile"), BuildArguments: ComponentImageRecipe.BuildArguments(settings));
            Assert.Equal(5, (await request.FreezeFilesAsync(CancellationToken.None)).Count);
            await Assert.ThrowsAsync<IOException>(() => BuildContext.ClearPreparedAsync(workspace, new HashSet<string> { Path.Combine(context, "Dockerfile") }, CancellationToken.None));
            Assert.True(Directory.Exists(workspace));
            await BuildContext.ClearPreparedAsync(workspace, new HashSet<string>(), CancellationToken.None);
            Assert.False(Directory.Exists(workspace));
            Assert.Equal("fixture seed", await File.ReadAllTextAsync(payload));
        }
        finally
        {
            if (workspace is not null && Directory.Exists(workspace)) await BuildContext.ClearPreparedAsync(workspace, new HashSet<string>(), CancellationToken.None);
            Directory.Delete(root, true);
        }
    }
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
                Assert.DoesNotContain(Visible(view).OfType<Button>(), button => Equals(button.Content, "Собрать / пересобрать") || Equals(button.Content, "Получить / обновить из registry"));
                Assert.Equal(2, Visible(view).OfType<TextBox>().Count(input => Equals(System.Windows.Automation.AutomationProperties.GetName(input), "Образ платформы 1С") || Equals(System.Windows.Automation.AutomationProperties.GetName(input), "Образ EDT")));
                scroll.ScrollToBottom(); scroll.UpdateLayout(); Assert.True(view.ActualHeight <= scroll.ViewportHeight || scroll.ScrollableHeight > 0);
                if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                {
                    Directory.CreateDirectory(output); scroll.ScrollToTop(); scroll.UpdateLayout();
                    var bitmap = new RenderTargetBitmap(width - 220, height - 150, 96, 96, PixelFormats.Pbgra32); bitmap.Render(scroll);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using (var image = File.Create(Path.Combine(output, $"components-form-{width}.png"))) encoder.Save(image);
                    documents.SetYamlValue(documents.ConfigurationPath, ["executor", "type"], "docker");
                    documents.SetYamlValue(documents.ConfigurationPath, ["executor", "image"], "${CI_IMAGE}");
                    environment.Set("CI_IMAGE", EnvValueKind.Value, "registry2.kpkrs.ru/v8_ci_gitlab-ci:0.1.16");
                    settings.Set("registry", "registry2.kpkrs.ru"); settings.Set("repository", "v8_ci_gitlab-ci"); settings.Set("tag", "0.1.16");
                    model.Context = "desktop-linux";
                    scroll.Content = new DockerView { DataContext = model };
                    scroll.Measure(new Size(width - 220, height - 150)); scroll.Arrange(new Rect(0, 0, width - 220, height - 150)); scroll.UpdateLayout();
                    scroll.ScrollToTop(); scroll.UpdateLayout();
                    var page = new RenderTargetBitmap(width - 220, height - 150, 96, 96, PixelFormats.Pbgra32); page.Render(scroll);
                    var pageEncoder = new PngBitmapEncoder(); pageEncoder.Frames.Add(BitmapFrame.Create(page));
                    using var pageImage = File.Create(Path.Combine(output, $"docker-page-{width}.png")); pageEncoder.Save(pageImage);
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
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "format: EDT\nsource-set: [{name: main, type: CONFIGURATION, path: src}]\n");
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
