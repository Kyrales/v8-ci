using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class DockerPushTests
{
    [Fact]
    public void TwoBuildsOfTheSameTagKeepSeparatePublicationResults()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-push-builds-").FullName;
        var builds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        try
        {
            using (var registry = new OperationRegistry(root))
            {
                for (var index = 0; index < builds.Length; index++)
                {
                    var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.DockerPush,
                        "docker", [], root, new Dictionary<string, string>(), [], []);
                    registry.Reserve(owner);
                    registry.LinkDockerPush(owner.Id, builds[index], Reference);
                    if (index == 0) registry.RecordPublishedDigest(owner.Id, "sha256:" + new string('a', 64));
                    registry.Release(owner.Id, index);
                }
            }
            using var reopened = new OperationRegistry(root);
            var successful = Assert.Single(reopened.Records, record => record.BuildOperationId == builds[0]);
            var failed = Assert.Single(reopened.Records, record => record.BuildOperationId == builds[1]);
            Assert.Equal(Reference, successful.DockerImageReference);
            Assert.Equal(Reference, failed.DockerImageReference);
            Assert.Equal(OperationState.Succeeded, successful.State);
            Assert.Equal(OperationState.Unknown, failed.State);
            Assert.NotNull(successful.PublishedDigest);
            Assert.Null(failed.PublishedDigest);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void PublicationRecordRetainsBuildIdentityAndDigest()
    {
        var root=Directory.CreateTempSubdirectory("v8-ci-push-link-").FullName;
        try
        {
            var build=Guid.NewGuid();
            var id=Guid.NewGuid();
            var digest="sha256:"+new string('a',64);
            using(var registry=new OperationRegistry(Path.Combine(root,"operations")))
            {
                var owner=new OperationSnapshot(id,ProjectCatalog.Resolve(root),OperationKind.DockerPush,
                    "docker",[],root,new Dictionary<string,string>(),[],[],resourceKeys:["docker-tag|endpoint|"+Reference]);
                registry.Reserve(owner);
                registry.LinkDockerPush(id,build);
                registry.RecordPublishedDigest(id,digest);
                registry.Release(id,0);
            }
            using var reopened=new OperationRegistry(Path.Combine(root,"operations"));
            var record=Assert.Single(reopened.Records);
            Assert.Equal(build,record.BuildOperationId);
            Assert.Equal(digest,record.PublishedDigest);
        }
        finally {Directory.Delete(root,true);}
    }

    private const string Reference = "registry2.kpkrs.ru/project-ci:0.1.16";
    [Fact]
    public async Task ExitedPushIsRecoveredAsUnknownAndKeepsResourceLock()
    {
        Assert.Equal(6, (int)OperationKind.DockerPull);
        Assert.Equal(7, (int)OperationKind.DockerBuild);
        Assert.Equal(8, (int)OperationKind.SeedPreparation);
        var root = Directory.CreateTempSubdirectory("v8-ci-push-recovery-").FullName;
        try
        {
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var snapshot = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.DockerPush,
                executable, ["--context", "desktop-linux", "image", "push", Reference], root, new Dictionary<string, string>(), [], [],
                dockerImageReference: Reference, resourceKeys: ["docker-tag|endpoint|" + Reference], dockerEndpoint: "endpoint", dockerContext: "desktop-linux");
            using (var registry = new OperationRegistry(Path.Combine(root, "operations"))) registry.Reserve(snapshot);
            using var reopened = new OperationRegistry(Path.Combine(root, "operations"));
            var record = Assert.Single(await new OperationRecovery(reopened, _ => Task.FromResult(ProcessObservation.Exited)).ReconcileAsync(CancellationToken.None));
            Assert.Equal(OperationState.Unknown, record.State);
            Assert.Equal(OperationKind.DockerPush, record.Kind);
            Assert.Equal("desktop-linux", record.DockerContext);
            Assert.False(reopened.CanUseProject(snapshot.Project));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("registry2.kpkrs.ru/project-ci:0.1.16", true)]
    [InlineData("localhost:5051/team/project:tag", true)]
    [InlineData("docker.io/team/project:tag", true)]
    [InlineData("project-ci:latest", false)]
    [InlineData("registry2.kpkrs.ru/project-ci", false)]
    [InlineData("registry2.kpkrs.ru/project-ci@sha256:abc", false)]
    [InlineData("https://registry2.kpkrs.ru/project-ci:tag", false)]
    public void PushRequiresExplicitRegistryAndTag(string reference, bool valid) =>
        Assert.Equal(valid, DockerOperation.IsPushReference(reference));

    [Fact]
    public async Task GuiPushButtonUsesSavedContextAndDoesNotApplyImage() => await Sta.RunAsync(async () =>
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-gui-push-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '${CI_IMAGE}'}\n");
            var documents = await V8Ci.Gui.Configuration.DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("dockerContext", "desktop-linux"); settings.Set("imageReference", Reference); settings.Set("applyAfterPull", true);
            var state = Path.Combine(root, "docker.json"); var id = "sha256:" + new string('a', 64);
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id,
                images = new[] { new { reference = Reference, id, size = 123L } } }));
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new V8Ci.Gui.Views.DockerViewModel(documents, environment, settings, registry,
                Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"), inheritedEnvironment: () => new Dictionary<string, string>(),
                probeEnvironment: new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            model.ResolveBeforeOperation = _ => Task.FromResult(true);
            model.SaveAfterSuccess = _ => throw new InvalidOperationException("Push must not apply settings");
            var view = new V8Ci.Gui.Views.DockerOperationView { DataContext = model };
            var panel = Assert.IsType<System.Windows.Controls.StackPanel>(view.Content);
            var buttons = panel.Children.OfType<System.Windows.Controls.WrapPanel>().Single().Children.OfType<System.Windows.Controls.Button>();
            var button = Assert.Single(buttons, item => Equals(item.Content, "Отправить в registry"));
            view.Measure(new System.Windows.Size(900, 600)); view.Arrange(new System.Windows.Rect(0, 0, 900, 600));
            Assert.True(button.IsEnabled);
            var drafts = documents.Documents.ToDictionary(file => file.Path, file => file.DraftHash);
            button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await model.WaitForIdleAsync();
            Assert.Equal("Образ отправлен в registry", model.Status);
            Assert.False(model.EnvironmentApplied);
            Assert.All(documents.Documents, file => Assert.Equal(drafts[file.Path], file.DraftHash));
            Assert.Null(environment.ReadValue("CI_IMAGE"));
            Assert.NotEmpty(model.Log);
            model.Reference = "local-only:latest";
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);
            Assert.False(button.IsEnabled);
        }
        finally { Directory.Delete(root, true); }
    });

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("unauthorized")]
    [InlineData("forbidden")]
    [InlineData("denied")]
    [InlineData("quota")]
    [InlineData("auth-transport")]
    [InlineData("auth-reset")]
    [InlineData("auth-eof")]
    [InlineData("auth-timeout")]
    [InlineData("tag")]
    [InlineData("context")]
    [InlineData("cancel")]
    [InlineData("invalid")]
    [InlineData("before-launch")]
    [InlineData("expected-id")]
    [InlineData("missing")]
    public async Task PushUsesContextAndTracksOnlyConfirmedSuccess(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-push-").FullName;
        try
        {
            var state = Path.Combine(root, "docker.json");
            var calls = Path.Combine(root, "calls.jsonl");
            var marker = Path.Combine(root, "started");
            var id = "sha256:" + new string('a', 64);
            void Write(bool changed = false) => File.WriteAllText(state, JsonSerializer.Serialize(new {
                context = "desktop-linux", endpoint = changed && scenario == "context" ? "tcp://changed:2376" : "npipe:////./pipe/dockerDesktopLinuxEngine",
                imageId = changed && scenario is "tag" or "before-launch" ? "sha256:" + new string('b', 64) : id,
                images = new[] { new { reference = Reference, id, size = 123L } },
                imageMissing = scenario == "missing", pushExit = scenario is "failure" or "unauthorized" or "forbidden" or "denied" or "quota" || scenario.StartsWith("auth-") ? 1 : 0,
                pushError = scenario switch {
                    "unauthorized" => "unknown: unexpected status from POST request to https://registry.example/v2/project/blobs/uploads/: 401",
                    "forbidden" => "unexpected status from PUT request to https://registry.example/v2/project/manifests/latest: 403 Forbidden",
                    "denied" => "denied: requested access to the resource is denied",
                    "quota" => "error from registry: Превышены лимиты занимаемого места - Превышены лимиты занимаемого места",
                    "auth-transport" => "unauthorized: authentication required\nrpc error: code = Unavailable",
                    "auth-reset" => "unauthorized: authentication required\nconnection reset by peer",
                    "auth-eof" => "unauthorized: authentication required\nunexpected EOF",
                    "auth-timeout" => "unauthorized: authentication required\ni/o timeout",
                    _ => "" }, pushWait = scenario == "cancel" ? marker : null }));
            Write();
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan,
                executable, [], root, new Dictionary<string, string> { ["IB_PASSWORD"] = "private-project-canary" }, [], sensitiveValues: ["private-project-canary"]);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new DockerOperation(executable, registry, new Dictionary<string, string> {
                ["V8CI_TEST_DOCKER_STATE"] = state, ["V8CI_TEST_DOCKER_CALLS"] = calls });
            var output = new List<string>();
            operation.Output += line => { output.Add(line.Text); if (line.Text.StartsWith("push output") && scenario is "tag" or "context") Write(true); };
            operation.Changed += () => { if (scenario == "before-launch" && operation.ActiveOperationId is not null) Write(true); };
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var pending = operation.PushAsync(owner, "desktop-linux", scenario == "invalid" ? "local-image:latest" : Reference, timeout.Token,
                expectedImageId:scenario=="expected-id"?"sha256:"+new string('b',64):null);
            DockerOperationResult result;
            try
            {
                if (scenario == "cancel")
                {
                    while (!File.Exists(marker)) await Task.Delay(10, timeout.Token);
                    Assert.True(operation.IsBusy);
                    await operation.CancelAsync();
                }
                result = await pending;
                timeout.Token.ThrowIfCancellationRequested();
            }
            finally
            {
                // Docker processes use the temporary directory as their working directory.
                if (!pending.IsCompleted)
                {
                    await timeout.CancelAsync();
                    await pending;
                }
            }
            Assert.Equal(scenario == "success", result.Succeeded);
            Assert.False(operation.IsBusy);
            Assert.DoesNotContain(output, line => line.Contains("private-project-canary"));
            if (scenario is "invalid" or "missing") { Assert.Empty(registry.Records);
                if (File.Exists(calls)) Assert.DoesNotContain(File.ReadAllLines(calls), line => line.Contains("\"push\""));
                return; }
            var record = Assert.Single(registry.Records);
            Assert.Equal(OperationKind.DockerPush, record.Kind);
            var rejected = scenario is "unauthorized" or "forbidden" or "denied" or "quota" or "before-launch" or "expected-id";
            Assert.Equal(scenario == "success" ? OperationState.Succeeded : rejected ? OperationState.Failed : OperationState.Unknown, record.State);
            if (rejected)
            {
                Assert.False(result.Uncertain);
                if(scenario is not("before-launch" or "expected-id")) Assert.Equal(1, result.ExitCode);
                Assert.Empty(registry.Active);
                Assert.True(registry.CanUseProject(owner.Project));
                using var reopened = new OperationRegistry(Path.Combine(root, "operations"));
                Assert.Empty(reopened.Active);
            }
            Assert.Equal(scenario == "success" ? id : null, record.DockerImageId);
            var entries = File.ReadAllLines(calls).Select(line => JsonDocument.Parse(line)).ToArray();
            try
            {
                Assert.Equal(scenario is not("before-launch" or "expected-id"), entries.Any(entry => entry.RootElement.GetProperty("args").EnumerateArray().Select(value => value.GetString()).SequenceEqual(new[] { "--context", "desktop-linux", "image", "push", Reference })));
                Assert.All(entries, entry => Assert.False(entry.RootElement.GetProperty("hasProjectPassword").GetBoolean()));
            }
            finally { foreach (var entry in entries) entry.Dispose(); }
        }
        finally { Directory.Delete(root, true); }
    }
}
