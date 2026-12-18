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
    public async Task GuiEnablesAutomaticGeneratedPolicyOnOpenAndReload()
    {
        var root = Directory.CreateTempSubdirectory("shell-auto-policy-").FullName;
        var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "settings"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"),
                "version: 2\ninfobase: {type: file, password: '${TEST_PERMISSION}'}\npipelines: {ci: [v8.prepare, v8.cleanup]}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: build\n");
            shell.ReviewPolicy = _ => throw new Exception("Generated GUI policy must not open a confirmation dialog");
            Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(root), default), shell.Error);
            Assert.True(shell.PolicySettings!.AutomaticallyTrustGenerated);
            Assert.False(shell.Run!.NeedsPolicyReview);
            Assert.True(await shell.SaveDocumentsAsync(default), shell.Error);
            Assert.True(shell.PolicySettings.IsTrusted);
            Assert.True(await shell.ReloadDocumentsAsync(default), shell.Error);
            Assert.True(shell.PolicySettings!.AutomaticallyTrustGenerated);
            Assert.True(shell.PolicySettings.IsTrusted);
        }
        finally { shell.DisposeOperations(); Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OperationRefreshSurvivesNavigationChangingRunModels(bool retainedRun)
    {
        var root=Directory.CreateTempSubdirectory("shell-navigation-refresh-").FullName;
        var registry=new OperationRegistry(Path.Combine(root,"operations"));
        var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"settings"),operations:registry);
        try
        {
            var project=ProjectCatalog.Resolve(root);
            Assert.True(await shell.SelectProjectAsync(project,default));
            var id=Guid.NewGuid();
            registry.Reserve(new(id,project,OperationKind.Run,Path.Combine(root,"v8-ci.exe"),["run","ci"],root,new Dictionary<string,string>(),[],[]));
            registry.Release(id,0);
            var current=shell.Run!;
            await current.ObserveRecoveredAsync(Assert.Single(registry.Records),default);
            var added=new V8Ci.Gui.Views.RunViewModel(shell.Documents!,shell.EnvironmentSettings!,operations:registry,localImages:shell.LocalImages);
            const System.Reflection.BindingFlags modelFields=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance;
            if(retainedRun)
            {
                ((Dictionary<string,V8Ci.Gui.Views.RunViewModel>)typeof(ShellViewModel).GetField("runModels",modelFields)!.GetValue(shell)!).Clear();
                ((List<V8Ci.Gui.Views.RunViewModel>)typeof(ShellViewModel).GetField("retainedRuns",modelFields)!.GetValue(shell)!).Add(current);
            }
            var registered=false;
            // Reproduce navigation registration at the exact observation notification, without
            // relying on disk speed or a timer to land between two MoveNext calls.
            System.ComponentModel.PropertyChangedEventHandler change=(_,args)=>
            {
                if(registered || args.PropertyName!=nameof(V8Ci.Gui.Views.RunViewModel.AllureReport))return;
                registered=true;
                const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance;
                if(retainedRun)
                    ((List<V8Ci.Gui.Views.RunViewModel>)typeof(ShellViewModel).GetField("retainedRuns",flags)!.GetValue(shell)!).Add(added);
                else
                    ((Dictionary<string,V8Ci.Gui.Views.RunViewModel>)typeof(ShellViewModel).GetField("runModels",flags)!.GetValue(shell)!).Add("newly-opened-project",added);
                shell.SelectedSection=7;
            };
            current.PropertyChanged+=change;
            try
            {
                await shell.RefreshOperationsAsync(default);
                Assert.True(registered);
                Assert.Equal(id,current.RecoveredOperationId);
                for(var repeat=0;repeat<50;repeat++)
                {
                    shell.SelectedSection=repeat%shell.Sections.Count;
                    await shell.RefreshOperationsAsync(default);
                }
                Assert.Null(shell.Error);
                Assert.Single(registry.Records);
            }
            finally { current.PropertyChanged-=change; }
        }
        finally { shell.DisposeOperations();Directory.Delete(root,true); }
    }

    [Fact]
    public async Task CancelChangesReloadsSavedProfileWithoutWritingDraft()
    {
        var root=Directory.CreateTempSubdirectory("cancel-settings-").FullName;
        var config=Path.Combine(root,"v8ci.yaml");
        const string saved="version: 2\ndefault_profile: file\nprofiles: {file: {}, server: {}}\npipelines: {ci: []}\n";
        await File.WriteAllTextAsync(config,saved);
        var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"settings"),policyRoot:Path.Combine(root,"policy"),operations:new OperationRegistry(Path.Combine(root,"operations")));
        try
        {
            Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(root),default));
            Assert.False(shell.CanReviewSave);
            shell.Documents!.Get(config).Draft=saved.Replace("default_profile: file","default_profile: server");
            Assert.True(shell.CanReviewSave);
            Assert.True(await shell.ReloadDocumentsAsync(default));
            Assert.False(shell.CanReviewSave);
            Assert.Equal(saved,shell.Documents!.Get(config).Draft);
            Assert.Equal(saved,await File.ReadAllTextAsync(config));
        }
        finally { shell.DisposeOperations(); Directory.Delete(root,true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingWithUnownedOperationsRequiresConfirmationAndPreservesReservations(bool unknown)
    {
        await Sta.RunAsync(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-close-test-" + Guid.NewGuid());
            Directory.CreateDirectory(root);
            var registryPath = Path.Combine(root, "operations");
            var snapshot = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.DockerBuild,
                Path.Combine(root, "docker.exe"), [], root, new Dictionary<string, string>(), [], [],
                resourceKeys: ["docker-resource"]);
            MainWindow? window = null;
            var allowClose = false;
            try
            {
                using var registry = new OperationRegistry(registryPath);
                registry.Reserve(snapshot);
                if (unknown) registry.Release(snapshot.Id, 1);
                var original = Assert.Single(registry.Active);
                var model = new ShellViewModel(operations: registry);
                var prompts = 0;
                window = new MainWindow(model, new ProjectCatalog(Path.Combine(root, "projects.json")), () => { prompts++; return allowClose; });
                var closed = false;
                window.Closed += (_, _) => closed = true;

                window.Close();
                Assert.False(closed);
                Assert.Equal(1, prompts);
                Assert.Equal(original, Assert.Single(registry.Active));

                allowClose = true;
                window.Close();
                Assert.True(closed);
                Assert.Equal(2, prompts);
                using var reopened = new OperationRegistry(registryPath);
                var retained = Assert.Single(reopened.Active);
                Assert.Equal(snapshot.Id, retained.Id);
                Assert.Equal(original.State, retained.State);
                Assert.Equal(original.ResourceKeys, retained.ResourceKeys);
            }
            finally
            {
                allowClose = true;
                window?.Close();
                Directory.Delete(root, true);
            }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void BuildCardDisplaysRunIdentityInsteadOfOperationIdentity()
    {
        var operationId = Guid.NewGuid(); var runId = Guid.NewGuid();
        var card = new BuildCardViewModel(new ProjectIdentity("project", "F:\\project"), operationId, "ci", "В работе", "Подготовка", "00:01", runId: runId);
        Assert.Equal(runId.ToString(), card.RunIdText);
        Assert.Contains(runId.ToString(), card.FullDescription);
        Assert.DoesNotContain(operationId.ToString(), card.FullDescription);
        var pending = new BuildCardViewModel(card.Project, operationId, "ci", "Подготовка", "—", "00:00");
        Assert.False(pending.CanCopyRunId);
        Assert.DoesNotContain(operationId.ToString(), pending.FullDescription);
    }

    [Fact]
    public void DockerCardShowsItsOperationIdentityImmediately()
    {
        var operationId=Guid.NewGuid();
        var card=new BuildCardViewModel(new ProjectIdentity("project","F:\\project"),operationId,"Сборка образа","В работе","—","00:01","Docker");
        Assert.True(card.CanCopyRunId);
        Assert.Equal(operationId.ToString(),card.RunIdText);
        Assert.Equal("ID операции",card.IdCaption);
        Assert.Contains(operationId.ToString(),card.FullDescription);
        Assert.DoesNotContain("ещё не получен",card.ShortIdCaption);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DockerBuildOpensServersAndPreservesCurrentPcTarget(bool currentPc)
    {
        var root=Directory.CreateTempSubdirectory("image-card-navigation-").FullName;
        using var registry=new OperationRegistry(Path.Combine(root,"operations"));
        var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"settings"),operations:registry);
        var id=Guid.NewGuid();
        try
        {
            var project=ProjectCatalog.Resolve(root);
            var candidate=(currentPc?"v8-ci-current-pc:":"v8-ci-component-build:")+id.ToString("N");
            const string endpoint="npipe:////./pipe/dockerDesktopLinuxEngine";
            registry.Reserve(new(id,project,OperationKind.DockerBuild,Path.Combine(root,"docker.exe"),[],root,
                new Dictionary<string,string>(),[],[],dockerEndpoint:endpoint,dockerContext:"desktop-linux",
                resourceKeys:new[]{candidate,"local/project:tag"}.Select(reference=>V8Ci.Gui.Docker.DockerResourceIdentity.Key(endpoint,reference)).ToArray()));
            var workspace=Directory.CreateDirectory(Path.Combine(root,"v8-ci-docker-context-"+Guid.NewGuid().ToString("N"))).FullName;
            registry.RecordComponentCheckpoint(id,new(workspace,candidate,
                "local/project:tag",null,null,ComponentBuildPhase.Preparing,[]));
            await shell.SelectBuildAsync(Assert.Single(shell.ActiveBuilds),default);
            Assert.Equal(ShellViewModel.ServersSection,shell.SelectedSection);
            Assert.Equal(id, shell.SelectedOperationId);
            Assert.Equal(currentPc?id:(Guid?)null,shell.RequestedCurrentPcBuild);
            if(currentPc)
            {
                shell.OpenCurrentPcImages();
                Assert.Null(shell.RequestedCurrentPcBuild);
            }
        }
        finally
        {
            shell.DisposeOperations();
            registry.Dispose();
            Directory.Delete(root,true);
        }
    }

    [Fact]
    public async Task PreviouslySelectedConfigurationKeepsCliOnlyHistoryAfterRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-cli-history-config-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        var first = Path.Combine(root, "first", "v8ci.yaml"); var second = Path.Combine(root, "second", "v8ci.yaml");
        var preferences = Path.Combine(root, "preferences"); var project = ProjectCatalog.Resolve(root);
        var shell = new ShellViewModel(environmentRoot: preferences, operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid()))); ShellViewModel? reopened = null;
        try
        {
            foreach (var config in new[] { first, second })
            { Directory.CreateDirectory(Path.GetDirectoryName(config)!); await File.WriteAllTextAsync(config, "version: 2\npipelines: {ci: []}\n"); }
            Assert.True(await shell.SelectProjectAsync(project, CancellationToken.None));
            Assert.True(await shell.SelectConfigurationAsync(first, CancellationToken.None));
            var id = Guid.NewGuid(); var run = Path.Combine(root, "first", "build", "v8-ci", id.ToString()); Directory.CreateDirectory(run);
            await File.WriteAllTextAsync(Path.Combine(run, "run.json"), "{\"version\":1,\"lifecycle\":{\"phase\":\"terminal\"},\"terminal_exit\":\"success\",\"states\":{},\"artifacts\":{}}");
            await File.WriteAllTextAsync(Path.Combine(run, "plan.json"), "{\"nodes\":[]}");
            Assert.True(await shell.SelectConfigurationAsync(second, CancellationToken.None));
            reopened = new ShellViewModel(environmentRoot: preferences, operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid())));
            Assert.True(await reopened.SelectProjectAsync(project, CancellationToken.None));
            Assert.Equal(second, reopened.Documents!.ConfigurationPath);
            await reopened.History!.RefreshAsync(CancellationToken.None);
            var entry = Assert.Single(reopened.History.Entries);
            Assert.Equal(first, entry.ConfigurationPath); Assert.Null(entry.OperationId);
            Assert.True(await reopened.OpenHistoryResultsAsync(entry, CancellationToken.None));
            Assert.Equal(id.ToString(), reopened.RunDisplay!.CurrentRun!.RunId);
            Assert.Equal(second, reopened.Documents.ConfigurationPath);
            reopened.ReturnToHistory();
        }
        finally { shell.DisposeOperations(); reopened?.DisposeOperations(); Directory.Delete(root, true); }
    }

    [Fact]
    public void DockerCardOpensServersWithoutDockerCiProfile()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-docker-panel-" + Guid.NewGuid()); Directory.CreateDirectory(root);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            MainWindow? window = null;
            try
            {
                var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"), operations: registry);
                var project = ProjectCatalog.Resolve(root);
                registry.Reserve(new(Guid.NewGuid(), project, OperationKind.DockerBuild, Path.Combine(root, "docker.exe"), ["build"], root, new Dictionary<string, string>(), [], []));
                var selection = shell.SelectBuildAsync(Assert.Single(shell.ActiveBuilds), CancellationToken.None);
                var waiting = System.Diagnostics.Stopwatch.StartNew();
                while (!selection.IsCompleted && waiting.Elapsed < TimeSpan.FromSeconds(10)) Pump();
                Assert.True(selection.IsCompleted, "Project selection did not finish");
                selection.GetAwaiter().GetResult();
                Assert.False(shell.Run!.IsDocker);
                window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "projects.json")));
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1024, 720)); content.Arrange(new Rect(0, 0, 1024, 720)); Pump(); content.UpdateLayout();
                Assert.Equal(ShellViewModel.ServersSection, shell.SelectedSection);
                Assert.Null(shell.Run.RecoveredOperationId);
                Assert.Empty(VisualChildren(content).OfType<V8Ci.Gui.Views.DockerView>());
                Assert.True(shell.RecoveredDockerBlocksControls);
                Assert.Contains(VisualChildren(content).OfType<TextBlock>(), control => control.Text == shell.RecoveredDockerMessage);
                Assert.DoesNotContain(VisualChildren(content).OfType<Expander>(), control => control.Name == "DockerPreparation");
            }
            finally
            {
                foreach (var record in registry.Active)
                { window?.Model.Run?.ReleaseRecovered(record.Id); registry.Release(record.Id, 0); }
                if (window?.Model.Documents is { } documents)
                    foreach (var document in documents.Documents) document.Draft = document.OriginalText;
                window?.Close(); registry.Dispose(); Directory.Delete(root, true);
            }
        });
    }

    private static IEnumerable<DependencyObject> VisualChildren(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index); yield return child;
            foreach (var descendant in VisualChildren(child)) yield return descendant;
        }
    }

    [Fact]
    public async Task ExternalConfigurationIsRememberedWithoutChangingRepositoryIdentity()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-external-config-" + Guid.NewGuid());
        var repository = Path.Combine(root, "repository");
        var configuration = Path.Combine(root, "ci", "v8ci.yaml");
        Directory.CreateDirectory(repository); Directory.CreateDirectory(Path.GetDirectoryName(configuration)!);
        await File.WriteAllTextAsync(configuration, "schema_version: 2\nproject: ../repository/v8project.yaml\n");
        var preferences = Path.Combine(root, "preferences");
        var project = ProjectCatalog.Resolve(repository);
        var shell = new ShellViewModel(environmentRoot: preferences, operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid())));
        ShellViewModel? reopened = null;
        try
        {
            Assert.True(await shell.SelectProjectAsync(project, CancellationToken.None));
            Assert.True(await shell.SelectConfigurationAsync(configuration, CancellationToken.None));
            Assert.Equal(configuration, shell.Documents!.ConfigurationPath);
            Assert.Equal(project, shell.SelectedProject);
            Assert.Equal(repository, shell.RepositoryPath);
            reopened = new ShellViewModel(environmentRoot: preferences, operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid())));
            Assert.True(await reopened.SelectProjectAsync(project, CancellationToken.None));
            Assert.Equal(configuration, reopened.Documents!.ConfigurationPath);
            Assert.False(File.Exists(Path.Combine(repository, "v8ci.yaml")));
            reopened.Documents.Get(configuration).Draft += "# pending edit\n";
            Assert.False(await reopened.SelectConfigurationAsync(Path.Combine(repository, "v8ci.yaml"), CancellationToken.None));
            Assert.Equal(configuration, reopened.Documents.ConfigurationPath);
            reopened.Documents.Get(configuration).Draft = reopened.Documents.Get(configuration).OriginalText;
            var operation = reopened.Operations.Reserve(new(Guid.NewGuid(), project, OperationKind.Run,
                Path.Combine(root, "v8-ci.exe"), ["run", "ci"], repository, new Dictionary<string, string>(), [], []));
            Assert.False(await reopened.SelectConfigurationAsync(Path.Combine(repository, "v8ci.yaml"), CancellationToken.None));
            Assert.Equal(configuration, reopened.Documents.ConfigurationPath);
            reopened.Operations.Release(operation.Id, 0);
        }
        finally { shell.DisposeOperations(); reopened?.DisposeOperations(); Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(OperationKind.DockerBuild)]
    [InlineData(OperationKind.DockerPull)]
    [InlineData(OperationKind.DockerPush)]
    [InlineData(OperationKind.DockerUpdate)]
    public async Task SelectingDockerCardOpensServersWithoutChangingCiObservation(OperationKind kind)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-docker-card-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        using var registry = new OperationRegistry(Path.Combine(root, "operations"));
        try
        {
            var project = ProjectCatalog.Resolve(root);
            var id = Guid.NewGuid();
            registry.Reserve(new(id, project, kind, Path.Combine(root, "docker.exe"), ["build"], root, new Dictionary<string, string>(), [], []));
            var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"), operations: registry);
            var dockerCard = Assert.Single(shell.ActiveBuilds);
            await shell.SelectBuildAsync(dockerCard, CancellationToken.None);
            Assert.Equal(ShellViewModel.ServersSection, shell.SelectedSection);
            Assert.True(shell.IsDockerOperationSelected);
            Assert.Equal(id, shell.SelectedOperationId);
            Assert.Null(shell.Run!.RecoveredOperationId);
            registry.Release(id, 0);
            var ciId = Guid.NewGuid();
            registry.Reserve(new(ciId, project, OperationKind.Run, Path.Combine(root, "v8-ci.exe"), ["run", "ci"], root, new Dictionary<string, string>(), [], []));
            await shell.SelectBuildAsync(shell.ActiveBuilds.Single(card => card.OperationId == ciId), CancellationToken.None);
            Assert.Equal(ciId, shell.Run.RecoveredOperationId);
            var previousStatus = shell.Run.Status;
            await shell.SelectBuildAsync(dockerCard, CancellationToken.None);
            Assert.Equal(ShellViewModel.ServersSection, shell.SelectedSection);
            Assert.Equal(ciId, shell.Run.RecoveredOperationId);
            Assert.Equal(previousStatus, shell.Run.Status);
            shell.DisposeOperations();
        }
        finally
        {
            foreach (var record in registry.Active) registry.Release(record.Id);
            registry.Dispose(); Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(OperationKind.Plan, true)]
    [InlineData(OperationKind.Validate, true)]
    [InlineData(OperationKind.Plan, false)]
    public async Task ReopeningProjectShowsThePreviousBuildAfterAnAuxiliaryCommand(OperationKind kind, bool hasBuild)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-last-build-").FullName;
        using var registry = new OperationRegistry(Path.Combine(root, "operations"));
        var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"),
            policyRoot: Path.Combine(root, "policy"), operations: registry);
        try
        {
            var project = ProjectCatalog.Resolve(root);
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\ninfobase: {type: file}\npipelines: {ci: [v8.prepare, v8.cleanup]}\n");
            var runId = Guid.NewGuid();
            if (hasBuild)
            {
                var previous = Reserve(OperationKind.Run, "run");
                var runRoot = Directory.CreateDirectory(Path.Combine(root, "build", "v8-ci", runId.ToString())).FullName;
                await File.WriteAllTextAsync(Path.Combine(runRoot, "run.json"),
                    """{"version":1,"lifecycle":{"phase":"terminal"},"terminal_exit":"success","states":{"v8.prepare":{"state":"succeeded"}},"artifacts":{}}""");
                await File.WriteAllTextAsync(Path.Combine(runRoot, "plan.json"),
                    """{"nodes":[{"id":"v8.prepare","ordinal":0,"step":{"type":"built-in","kind":"v8.prepare"},"dependencies":[]}]}""");
                registry.AttachRun(previous.Id, runId, runRoot);
                registry.Release(previous.Id, 0);
            }
            registry.Release(Reserve(kind, kind == OperationKind.Plan ? "plan" : "validate").Id, 0);
            await shell.RefreshOperationsAsync(default);
            Assert.True(await shell.SelectProjectAsync(project, default));
            var run = shell.Run!;
            if (hasBuild)
            {
                Assert.Equal(runId.ToString(), run.ResultRunId);
                Assert.Equal("Успешно", run.RunStatus);
                Assert.Equal("v8.prepare", Assert.Single(run.GraphPlan).Id);
            }
            else
            {
                Assert.Null(run.RecoveredOperationId);
                Assert.Empty(run.GraphPlan);
            }

            OperationRecord Reserve(OperationKind operation, string command) => registry.Reserve(new(
                Guid.NewGuid(), project, operation, Path.Combine(root, "v8-ci.exe"), ["--config", config, command, "ci"],
                root, new Dictionary<string, string>(), [], []));
        }
        finally { shell.DisposeOperations(); Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(OperationKind.DockerBuild)]
    [InlineData(OperationKind.DockerPull)]
    [InlineData(OperationKind.DockerPush)]
    [InlineData(OperationKind.DockerUpdate)]
    public async Task ReopeningProjectDoesNotBindRecoveredDockerToCiRun(OperationKind kind)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-docker-recovery-").FullName;
        using var registry = new OperationRegistry(Path.Combine(root, "operations"));
        var project = ProjectCatalog.Resolve(root);
        var id = Guid.NewGuid();
        registry.Reserve(new(id, project, kind, Path.Combine(root, "docker.exe"), [], root, new Dictionary<string, string>(), [], []));
        var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"), operations: registry);
        try
        {
            await shell.RefreshOperationsAsync(CancellationToken.None);
            Assert.True(await shell.SelectProjectAsync(project, CancellationToken.None));
            Assert.Null(shell.Run!.RecoveredOperationId);
            Assert.Equal(0, shell.SelectedSection);
        }
        finally
        {
            registry.Release(id, 0);
            shell.DisposeOperations();
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(0, "Образ собран")]
    [InlineData(1, "Операция Docker")]
    public async Task CompletedDockerBuildIsNotPresentedAsUnknown(int exitCode, string expected)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-docker-completed-").FullName;
        using var registry = new OperationRegistry(Path.Combine(root, "operations"));
        var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"), operations: registry);
        try
        {
            var id = Guid.NewGuid();
            registry.Reserve(new(id, ProjectCatalog.Resolve(root), OperationKind.DockerBuild, Path.Combine(root, "docker.exe"), [], root, new Dictionary<string, string>(), [], []));
            await shell.SelectBuildAsync(Assert.Single(shell.ActiveBuilds), CancellationToken.None);
            registry.Release(id, exitCode);
            Assert.Contains(expected, shell.RecoveredDockerMessage);
            Sta.Run(() =>
            {
                var window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "projects.json")), () => true) { ShowActivated = false };
                try
                {
                    window.Show(); Pump(); window.UpdateLayout();
                    Assert.Equal(ShellViewModel.ServersSection, shell.SelectedSection);
                    Assert.Empty(VisualChildren(window).OfType<V8Ci.Gui.Views.DockerView>());
                    Assert.Contains(VisualChildren(window).OfType<TextBlock>(), control => control.IsVisible && control.Text == shell.RecoveredDockerMessage);
                }
                finally { window.Close(); }
            });
            if (exitCode == 0) Assert.DoesNotContain("отвяжите неизвестную", shell.RecoveredDockerMessage);
            else Assert.Contains("Проверьте состояние", shell.RecoveredDockerMessage);
        }
        finally
        {
            shell.DisposeOperations();
            registry.Dispose();
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Delete(root, true); break; }
                catch (IOException) when (attempt < 9) { await Task.Delay(100); }
            }
        }
    }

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
        var model = new ShellViewModel(operations: new V8Ci.Gui.Execution.OperationRegistry(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "v8-ci-shell-test-" + Guid.NewGuid())));
        var build = new BuildCardViewModel(first, Guid.NewGuid(), "ci", "Выполняется", "Тесты", "00:05");
        model.ActiveBuilds.Add(build);
        await model.SelectBuildAsync(build, CancellationToken.None);
        model.SelectedSection = 5;
        await model.SelectProjectAsync(second, CancellationToken.None);
        Assert.Null(model.SelectedOperationId);
        Assert.False(build.IsSelected);
        Assert.Equal(0, model.SelectedSection);
        model.SelectedSection = 7;
        await model.SelectProjectAsync(first, CancellationToken.None);
        Assert.Equal(7, model.SelectedSection);
        Assert.Equal(build.OperationId, model.SelectedOperationId);
        Assert.True(build.IsSelected);
        await model.SelectProjectAsync(second, CancellationToken.None);
        Assert.Equal(7, model.SelectedSection);
        Assert.Null(model.SelectedOperationId);
    }

    [Fact]
    public async Task NineTabsShareProjectAndSelectingBuildOpensItsProject()
    {
        await Sta.RunAsync(async () =>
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
                using var registry = new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(root, "operations"));
                var model = new ShellViewModel(operations: registry);
                window = new MainWindow(model, catalog) { Width = 1024, Height = 720 };
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1024, 720));
                content.Arrange(new Rect(0, 0, 1024, 720));
                Pump();
                var pathBox = (TextBox)window.FindName("ProjectPathBox");
                var tabs = (TabControl)window.FindName("NavigationTabs");
                var recent = (ComboBox)window.FindName("RecentProjects");
                Assert.Equal(9, tabs.Items.Count);
                Assert.Equal("Запуск", tabs.Items[0]);
                Assert.Equal("Серверы", tabs.Items[ShellViewModel.ServersSection]);
                await model.SelectProjectAsync(first, CancellationToken.None);
                for (var i = 0; i < 9; i++)
                {
                    tabs.SelectedIndex = i;
                    Pump();
                    Assert.Equal(first.RepositoryPath, pathBox.Text);
                    Assert.Equal(first, model.SelectedProject);
                }
                tabs.SelectedIndex = 7;
                Pump();
                await model.SelectProjectAsync(second, CancellationToken.None);
                Pump();
                Assert.Equal(7, tabs.SelectedIndex);
                Assert.Equal(second.RepositoryPath, pathBox.Text);
                Assert.Equal(new[] { second, first }, catalog.Projects);
                Assert.Equal(second, recent.SelectedItem);
                for (var i = 0; i < 3; i++) model.ActiveBuilds.Add(new(first, Guid.NewGuid(), "ci", "Выполняется", "Тесты", "00:42"));
                Assert.Equal(2, model.VisibleBuilds.Count());
                Assert.Equal("Все 3", model.AllBuildsLabel);
                await model.SelectBuildAsync(model.ActiveBuilds[2], CancellationToken.None);
                Pump();
                Assert.Equal(0, tabs.SelectedIndex);
                Assert.Equal(first.RepositoryPath, pathBox.Text);
                Assert.Equal(first, recent.SelectedItem);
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
                Assert.Equal(new[] { first, second }, reloaded.Projects);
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
    private static IEnumerable<Button> FindButtons(DependencyObject parent)
    {
        foreach (var item in LogicalTreeHelper.GetChildren(parent))
        {
            if (item is not DependencyObject child) continue;
            if (child is Button button) yield return button;
            foreach (var descendant in FindButtons(child)) yield return descendant;
        }
    }
}
