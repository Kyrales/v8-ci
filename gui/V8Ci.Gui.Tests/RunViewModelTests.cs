using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;
using V8Ci.Gui.Shell;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace V8Ci.Gui.Tests;

public sealed class RunViewModelTests
{
    [Fact]
    public async Task FirstStructuralCatalogDoesNotRequireSavedOperationalPolicy()
    {
        await WithRun(async (fixture, documents, root) => {
            var policy = await PolicyWorkspace.LoadAsync(documents, fixture.EnvironmentSettings, Path.Combine(root, "new-policy"), CancellationToken.None);
            Assert.False(File.Exists(policy.EffectivePath));
            var id = "v8.prepare"; var step = new { type = "built-in", kind = id };
            var catalogFile = Path.Combine(root, "structural.json");
            await File.WriteAllTextAsync(catalogFile, System.Text.Json.JsonSerializer.Serialize(new {
                nodes = new[] { new { id, ordinal = 0, step, dependencies = Array.Empty<object>() } },
                selection_catalog = new { fingerprint = new string('a', 64), nodes = new[] { new { id, ordinal = 0, step, va_group = (object?)null, edges = Array.Empty<object>(), required_ids = Array.Empty<string>() } } }
            }));
            using var model = new RunViewModel(documents, fixture.EnvironmentSettings, fixture.ExecutablePath,
                inheritedEnvironment: () => new Dictionary<string, string> { ["V8CI_TEST_PLAN_FILE"] = catalogFile });
            model.IsPartialPipeline = true;
            var changes = new List<string?>();
            model.PropertyChanged += (_, args) => { if (model.StageSelection is not null) changes.Add(args.PropertyName); };
            Assert.True(await model.ShowPlanAsync(CancellationToken.None, true), model.Error);
            Assert.NotNull(model.StageSelection); Assert.False(policy.IsTrusted); Assert.False(model.CanRun);
            Assert.Contains(nameof(model.GraphSelectedIds), changes);
            Assert.Equal(new[] { id }, model.GraphSelectedIds);
            Assert.False(File.Exists(policy.EffectivePath));
        });
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatRestoresSubsetOnlyForMatchingCatalogEvenWhilePlanIsBusy(bool matches)
    {
        await WithRun(async (fixture, documents, root) => {
            var fingerprint = new string('a', 64);
            var nodes = new[] { "v8.prepare", "v8.cleanup" }.Select((id, ordinal) => new { id, ordinal, step = new { type = "built-in", kind = id }, va_group = (object?)null, dependencies = Array.Empty<object>() }).ToArray();
            var catalog = new { fingerprint, nodes = nodes.Select(node => new { node.id, node.ordinal, node.step, node.va_group, edges = Array.Empty<object>(), required_ids = Array.Empty<string>() }) };
            var catalogFile = Path.Combine(root, "catalog.json");
            await File.WriteAllTextAsync(catalogFile, System.Text.Json.JsonSerializer.Serialize(new { nodes, selection_catalog = catalog }));
            var id = Guid.NewGuid(); var runRoot = Path.Combine(root, id.ToString()); Directory.CreateDirectory(runRoot);
            var originalFingerprint = matches ? fingerprint : new string('b', 64);
            var originalCatalog = new { fingerprint = originalFingerprint, catalog.nodes };
            await File.WriteAllTextAsync(Path.Combine(runRoot, "plan.json"), System.Text.Json.JsonSerializer.Serialize(new { nodes = nodes.Take(1), selection_catalog = originalCatalog }));
            await File.WriteAllTextAsync(Path.Combine(runRoot, "run.json"), System.Text.Json.JsonSerializer.Serialize(new { version = 1, lifecycle = new { phase = "terminal", retained = true }, terminal_exit = "success", states = new Dictionary<string, object> { ["v8.prepare"] = new { state = "succeeded" } }, selection = new { mode = "subset", ids = new[] { "v8.prepare" }, catalog_fingerprint = originalFingerprint } }));
            using var model = new RunViewModel(documents, fixture.EnvironmentSettings, fixture.ExecutablePath,
                inheritedEnvironment: () => new Dictionary<string, string> { ["V8CI_TEST_PLAN_FILE"] = catalogFile });
            var entry = new HistoryEntry(id, runRoot, documents.Project, documents.ConfigurationPath, "ci", "local", null, null,
                new(id.ToString(), runRoot, "terminal", false, [], []), null);
            Assert.True(await model.PrepareRepeatAsync(entry, CancellationToken.None), model.Error);
            Assert.Equal(matches, model.IsPartialPipeline);
            Assert.Equal(matches ? 1 : 2, model.StageSelection!.SelectedIds.Count);
            Assert.False(model.CanRun);
            if (!matches) Assert.Contains("изменилась", model.Error);
        });
    }
    [Fact]
    public async Task PartialSelectionSurvivesReadinessAndModeChangesButNotYamlChanges()
    {
        await WithRun((model, documents, _) =>
        {
            model.ApplySelectionCatalog(new StageSelectionCatalog(new string('a', 64), [new("v8.prepare", 1, "Подготовка", ""), new("v8.cleanup", 2, "Очистка", "")]));
            model.IsPartialPipeline = true; model.StageSelection!.SetChecked("v8.cleanup", false);
            model.KeepFailed = true;
            Assert.Single(model.StageSelection.SelectedIds); Assert.Equal(2, model.Plan.Count);
            model.IsPartialPipeline = false; model.IsPartialPipeline = true;
            Assert.Equal(new[] { "v8.prepare" }, model.StageSelection.SelectedIds);
            documents.SetYamlValue(documents.ConfigurationPath, ["project"], "changed.yaml");
            Assert.Null(model.StageSelection); Assert.False(model.CanRun);
            return Task.CompletedTask;
        });
    }
    [Fact]
    public async Task CatalogRefreshMasksNewSecretsAndPreservesTheExactSubset()
    {
        await WithRun(async (fixture, documents, root) =>
        {
            const string gateId = "token-value";
            const string targetId = "build";
            var catalogFile = Path.Combine(root, "catalog.json");
            object[] nodes =
            [
                new { id = "prepare", ordinal = 0, step = new { type = "built-in", kind = "v8.prepare" },
                    va_group = (object?)null, edges = Array.Empty<object>(), required_ids = Array.Empty<string>() },
                new { id = gateId, ordinal = 1, step = new { type = "gateway", phase = "result", name = "Check " + gateId,
                    inputs = new[] { "prepare" }, @checked = new[] { "prepare" }, yes = new[] { targetId }, no = Array.Empty<string>() },
                    va_group = (object?)null, edges = Array.Empty<object>(), required_ids = new[] { "prepare" } },
                new { id = targetId, ordinal = 2, step = new { type = "built-in", kind = "v8.make.cf" },
                    va_group = (object?)null, edges = new[] { new { dependency = new { gateway = new { controller = gateId, branch = "yes" } } } },
                    required_ids = new[] { "prepare", gateId } },
                new { id = "cleanup", ordinal = 3, step = new { type = "built-in", kind = "v8.cleanup" },
                    va_group = (object?)null, edges = Array.Empty<object>(), required_ids = Array.Empty<string>() }
            ];
            await File.WriteAllTextAsync(catalogFile, System.Text.Json.JsonSerializer.Serialize(new
                { selection_catalog = new { fingerprint = new string('a', 64), nodes } }));
            using var model = new RunViewModel(documents, fixture.EnvironmentSettings, fixture.ExecutablePath,
                inheritedEnvironment: () => new Dictionary<string, string> { ["V8CI_TEST_PLAN_FILE"] = catalogFile });
            model.IsPartialPipeline = true;
            Assert.True(await model.ShowPlanAsync(CancellationToken.None, true), model.Error);
            Assert.Contains(gateId, model.GraphSelectedIds!);
            model.StageSelection!.SetChecked("cleanup", false);

            model.EnvironmentSettings.SetProtectedSecret("CATALOG_TEST_TOKEN", gateId);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(
                documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(await model.ShowPlanAsync(CancellationToken.None, true), model.Error);

            var gate = Assert.Single(model.GraphPlan, stage => stage.Gateway is not null);
            Assert.Equal("[скрыто]", gate.Id);
            Assert.Equal("Check [скрыто]", gate.Gateway!.Name);
            Assert.Equal(gate.Id, model.GraphPlan.Single(stage => stage.Id == targetId).Route?.Controller);
            Assert.DoesNotContain(gateId, System.Text.Json.JsonSerializer.Serialize(model.GraphPlan));
            Assert.Equal(new[] { "[скрыто]", "build", "prepare" }, model.GraphSelectedIds);
            Assert.Equal(new[] { "build", "prepare", gateId }, model.StageSelection!.SelectedSourceIds);
        });
    }

    [Fact]
    public async Task SegmentContextSourcesCannotConflict()
    {
        await WithRun((model, _, _) =>
        {
            model.IsStaged = true; model.ContextFile = "context.json"; model.CiProvider = "gitflic";
            Assert.Equal(new[] { "v8.prepare", "v8.cleanup" }, model.ThroughChoices);
            Assert.Equal("", model.ContextFile);
            model.ContextFile = "next.json"; Assert.Equal("", model.CiProvider);
            model.HandoffIn = "old"; model.IsContinuation = false;
            model.IsContinuation = true; model.IsContinuation = false;
            Assert.Equal("", model.HandoffIn);
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuationStageChoicesUsePackagePlanAndRejectTampering(bool groups)
    {
        await WithRun(async (model, _, root) =>
        {
            var handoff = Path.Combine(root, "handoff"); Directory.CreateDirectory(handoff);
            var plan = """{"nodes":[{"id":"v8.test.va","ordinal":0,"step":{"type":"built-in","kind":"v8.test.va"},"dependencies":[]}]}""";
            if (groups) plan = """
                {"nodes":[
                  {"id":"v8.test.va.1","ordinal":1,"step":{"type":"built-in","kind":"v8.test.va"},"va_group":{"index":0,"selection":{"tag":["sales"],"untag":[]},"database":null},"dependencies":[]},
                  {"id":"v8.test.va.2","ordinal":2,"step":{"type":"built-in","kind":"v8.test.va"},"va_group":{"index":1,"selection":{"tag":[],"untag":["sales"]},"database":null},"dependencies":[]},
                  {"id":"v8.test.va.barrier","ordinal":3,"step":{"type":"va-barrier"},"dependencies":[]}
                ]}
                """;
            var bytes = System.Text.Encoding.UTF8.GetBytes(plan);
            await File.WriteAllBytesAsync(Path.Combine(handoff, "plan.json"), bytes);
            await File.WriteAllTextAsync(Path.Combine(handoff, "handoff.json"), System.Text.Json.JsonSerializer.Serialize(new { version = 1, artifacts = new[] { new { path = "plan.json", size = bytes.Length, sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant() } } }));
            model.IsStaged = true; model.IsContinuation = true; model.HandoffIn = handoff;
            Assert.Equal(new[] { "v8.test.va" }, model.ThroughChoices);
            model.SelectedPipeline = "unit"; Assert.Equal(new[] { "v8.test.va" }, model.ThroughChoices);
            model.CiProvider = "gitflic"; model.Through = "v8.test.va";
            Assert.True(await model.ShowPlanAsync(CancellationToken.None));
            Assert.Equal(groups ? new[] { "v8.test.va.1", "v8.test.va.2", "v8.test.va.barrier" } : new[] { "v8.test.va" }, model.Plan.Select(stage => stage.Id));
            await File.AppendAllTextAsync(Path.Combine(handoff, "plan.json"), " ");
            Assert.Empty(model.ThroughChoices);
        });
    }

    [Fact]
    public async Task PreflightShowsPreparationInsteadOfUnknownOrStaleStatus()
    {
        await WithRun((model, _, _) =>
        {
            typeof(RunViewModel).GetProperty(nameof(RunViewModel.CurrentRun))!.SetValue(model,
                new V8Ci.Gui.Runs.RunObservation(Guid.NewGuid().ToString(), "new", "running", false, [], []));
            Assert.Equal("Подготовка к запуску", model.RunStatus);
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparingClearsPreviousResultImmediately(bool showPlan)
    {
        await WithRun(async (model, _, _) =>
        {
            typeof(RunViewModel).GetProperty(nameof(RunViewModel.CurrentRun))!.SetValue(model,
                new V8Ci.Gui.Runs.RunObservation(Guid.NewGuid().ToString(), "old", "terminal", false, [], []) { TerminalExit = "infra" });
            var oldLog = model.RunLog;
            Assert.Equal("Ошибка инфраструктуры", model.RunStatus);
            var preparation = showPlan ? model.ShowPlanAsync(CancellationToken.None) : model.CheckAsync(CancellationToken.None);
            var clearedImmediately = !model.HasCurrentRun && model.RunStatus == "";
            Assert.True(await preparation, model.Error);
            Assert.True(clearedImmediately, "The previous failure remained visible during preparation.");
            Assert.False(model.HasCurrentRun);
            Assert.NotSame(oldLog, model.RunLog);
        });
    }

    [Fact]
    public async Task StartingClearsPreviousResultBeforePreflightCompletes()
    {
        await WithRun(async (model, _, _) =>
        {
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            typeof(RunViewModel).GetProperty(nameof(RunViewModel.CurrentRun))!.SetValue(model,
                new V8Ci.Gui.Runs.RunObservation(Guid.NewGuid().ToString(), "old", "terminal", false, [], []));
            Assert.True(model.HasCurrentRun);
            var starting = model.StartAsync(CancellationToken.None);
            var clearedImmediately = !model.HasCurrentRun;
            var child = await starting;
            if (child is not null) await model.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(clearedImmediately, "The old result remained visible during launch checks.");
        });
    }

    [Fact]
    public async Task LostOwnerRestoresObservationAndOriginalSecretMaskWithoutStdin()
    {
        await WithRun(async (fixture, documents, root) =>
        {
            var operationDirectory = Path.Combine(root, "operations");
            using var originalRegistry = new OperationRegistry(operationDirectory);
            var runRoot = Path.Combine(documents.Project.RepositoryPath, "build", "v8-ci", Guid.NewGuid().ToString());
            var snapshot = new OperationSnapshot(Guid.NewGuid(), documents.Project, OperationKind.Run, fixture.ExecutablePath,
                ["run", "ci", "--wait-control"], documents.Project.RepositoryPath,
                new Dictionary<string, string> { ["V8CI_TEST_RUN_ROOT"] = runRoot, ["V8CI_TEST_ENV"] = "private-canary" },
                documents.Documents.Select(file => file.Path).ToArray(), ["private-canary"]);
            originalRegistry.Reserve(snapshot);
            var child = await new CliClient().StartAsync(snapshot, CancellationToken.None);
            originalRegistry.AttachProcess(snapshot.Id, child.Identity);
            ShellViewModel? restored = null;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (true)
                {
                    var output = await child.Output.ReadAsync(timeout.Token);
                    if (!output.Text.Contains("run-started", StringComparison.Ordinal)) continue;
                    originalRegistry.AttachRun(snapshot.Id, Guid.Parse(Path.GetFileName(runRoot)), runRoot); break;
                }
                originalRegistry.Dispose();
                using var registry = new OperationRegistry(operationDirectory);
                restored = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "environment"), Path.Combine(root, "policies"), registry);
                await restored.RefreshOperationsAsync(CancellationToken.None);
                Assert.True(await restored.SelectProjectAsync(documents.Project, CancellationToken.None));
                Assert.Equal(runRoot, restored.Run!.CurrentRun!.Root);
                Assert.True(restored.Run.IsActive);
                Assert.False(restored.Run.CanCancel);
                Assert.False(restored.Run.CanCheck);
                Assert.False(restored.Run.CanDetachRecovered);
                restored.EnvironmentSettings!.Set("V8CI_TEST_ENV", EnvValueKind.Value, "new-value");
                await File.AppendAllTextAsync(Path.Combine(runRoot, "v8_prepare.log"), "old password private-canary\nnext ordinary output line\n");
                await restored.Run.RunLog.ReadNextPageAsync(CancellationToken.None);
                Assert.DoesNotContain("private-canary", restored.Run.RunLog.CopyVisibleText());
                Assert.Contains("[скрыто]", restored.Run.RunLog.CopyVisibleText());
                await child.SendCancelAsync(); await child.Completion.WaitAsync(TimeSpan.FromSeconds(10));
                await restored.RefreshOperationsAsync(CancellationToken.None);
                Assert.False(restored.Run.IsActive);
                Assert.Empty(registry.Active);
                Assert.Equal("running", restored.Run.CurrentRun.State);
                Assert.Contains("Процесс завершён", restored.Run.Status);
            }
            finally { await child.SendCancelAsync(); await child.Completion.WaitAsync(TimeSpan.FromSeconds(10)); restored?.DisposeOperations(); }
        });
    }

    [Fact]
    public async Task ShellRunsTwoProjectsSelectsAndCancelsOnlyOne()
    {
        await Sta.RunAsync(() => WithRun(async (fixture, documents, root) =>
        {
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "environment"), Path.Combine(root, "policies"), operations: new OperationRegistry(Path.Combine(root, "operations")));
            shell.ReviewPolicy = _ => Task.FromResult(PolicyReviewChoice.Accept);
            var uiThread = Environment.CurrentManagedThreadId;
            shell.ActiveBuilds.CollectionChanged += (_, _) => Assert.Equal(uiThread, Environment.CurrentManagedThreadId);
            CliInvocation? first = null, second = null;
            try
            {
                Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
                first = await StartShellRun(shell, fixture.ExecutablePath);
                var firstModel = shell.Run!;
                var secondDirectory = Path.Combine(root, "second"); Directory.CreateDirectory(secondDirectory);
                foreach (var name in new[] { "v8ci.yaml", "v8project.yaml" }) File.Copy(Path.Combine(documents.Project.RepositoryPath, name), Path.Combine(secondDirectory, name));
                Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(secondDirectory), CancellationToken.None));
                second = await StartShellRun(shell, fixture.ExecutablePath);
                var secondModel = shell.Run!;
                Assert.Equal(2, shell.ActiveBuildCount);
                Assert.False(shell.CanSave);
                await shell.SelectBuildAsync(shell.ActiveBuilds.Single(card => card.Project.Id == documents.Project.Id), CancellationToken.None);
                Assert.Same(firstModel, shell.Run);
                Assert.True(secondModel.IsActive);
                Assert.False(shell.Run!.CanCheck);
                await shell.Run.CancelAsync(); await shell.Run.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(130, await first.Completion);
                Assert.False(second.Completion.IsCompleted);
                Assert.Single(shell.ActiveBuilds);
                await shell.CancelOwnedAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Empty(shell.ActiveBuilds);
            }
            finally
            {
                if (first is not null) { await first.SendCancelAsync(); await first.Completion.WaitAsync(TimeSpan.FromSeconds(10)); }
                if (second is not null) { await second.SendCancelAsync(); await second.Completion.WaitAsync(TimeSpan.FromSeconds(10)); }
                shell.DisposeOperations();
            }
        }));
    }

    [Fact]
    public async Task UnknownRecoveredOperationBlocksShellSaveUntilExplicitDetach()
    {
        await WithRun(async (fixture, documents, root) =>
        {
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var snapshot = new OperationSnapshot(Guid.NewGuid(), documents.Project, OperationKind.Run, fixture.ExecutablePath,
                ["run", "ci"], documents.Project.RepositoryPath, new Dictionary<string, string>(), documents.Documents.Select(file => file.Path).ToArray(), []);
            registry.Reserve(snapshot);
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "environment"), Path.Combine(root, "policies"), registry);
            try
            {
                await shell.RefreshOperationsAsync(CancellationToken.None);
                Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
                Assert.True(shell.Run!.CanDetachRecovered);
                shell.EnvironmentSettings!.Set("NAME", EnvValueKind.Value, "changed");
                Assert.False(shell.Run.CanCheck);
                Assert.False(shell.Run.CanCancel);
                Assert.False(shell.CanSave);
                Assert.False(await shell.SaveDocumentsAsync(CancellationToken.None));
                shell.DetachUnknown(snapshot.Id);
                Assert.False(shell.Run.CanDetachRecovered);
                Assert.Empty(registry.GetLockedPaths());
                Assert.True(shell.CanSave);
            }
            finally { shell.DisposeOperations(); }
        });
    }

    private static async Task<CliInvocation> StartShellRun(ShellViewModel shell, string executable)
    {
        shell.Run!.ExecutablePath = executable;
        shell.EnvironmentSettings!.Set("V8CI_TEST_RUN_WAIT_CONTROL", EnvValueKind.Value, "1");
        shell.EnvironmentSettings.Set("V8CI_TEST_RUN_ROOT", EnvValueKind.Value, Path.Combine(shell.RepositoryPath, "build", "v8-ci", Guid.NewGuid().ToString()));
        Assert.True(await shell.SaveDocumentsAsync(CancellationToken.None), shell.Error);
        Assert.True(await shell.Run.CheckAsync(CancellationToken.None), shell.Run.Error);
        return Assert.IsType<CliInvocation>(await shell.Run.StartAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ObservedSyntaxAndVaClocksReachCollapsedAndExpandedGraph()
    {
        await WithRun(async (model, documents, _) =>
        {
            var runRoot = Path.Combine(documents.Project.RepositoryPath, "build", "v8-ci", Guid.NewGuid().ToString());
            Directory.CreateDirectory(runRoot);
            var started = DateTimeOffset.UtcNow.AddSeconds(-80).ToUnixTimeMilliseconds();
            var ids = new[] { "v8.syntax", "v8.test.va.1", "v8.test.va.2", "v8.test.va.barrier" };
            var run = new {
                version = 1, lifecycle = new { phase = "running" }, artifacts = new { },
                states = ids.ToDictionary(id => id, id => new { state = id.EndsWith("barrier") ? "pending" : "running" }),
                stage_logs = ids.Select((id, index) => new { id, index }).ToDictionary(x => x.id, x => new {
                    step_id = x.id, plan_position = x.index, relative_path = $"stage-{x.index}.log", lifecycle = "active",
                    started_unix_ms = (long?)(x.index == 3 ? null : started + x.index * 20000)
                })
            };
            var json = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(run))!;
            json["stage_logs"]![ids[3]]!.AsObject().Remove("started_unix_ms");
            await File.WriteAllTextAsync(Path.Combine(runRoot, "run.json"), json.ToJsonString());
            await File.WriteAllTextAsync(Path.Combine(runRoot, "plan.json"), """
                {"nodes":[
                  {"id":"v8.syntax","ordinal":0,"step":{"type":"built-in","kind":"v8.syntax"},"dependencies":[]},
                  {"id":"v8.test.va.1","ordinal":1,"step":{"type":"built-in","kind":"v8.test.va"},"va_group":{"index":0,"selection":{"tag":["one"],"untag":[]}},"dependencies":[]},
                  {"id":"v8.test.va.2","ordinal":2,"step":{"type":"built-in","kind":"v8.test.va"},"va_group":{"index":1,"selection":{"tag":["two"],"untag":[]}},"dependencies":[]},
                  {"id":"v8.test.va.barrier","ordinal":3,"step":{"type":"va-barrier"},"dependencies":[{"all-selected-tests-terminal":{"tests":["v8.test.va.1","v8.test.va.2"]}}]}
                ]}
                """);
            var entry = Assert.Single(await new V8Ci.Gui.Runs.HistoryIndex().LoadAsync(documents.Project, CancellationToken.None));
            await model.ObserveHistoryAsync(entry, [], CancellationToken.None);
            Assert.Equal(4, model.Stages.Count);
            Assert.Equal(started, model.Stages.Single(s => s.Id == ids[0]).StartedAt?.ToUnixTimeMilliseconds());
            Assert.Equal(started + 20000, model.Stages.Single(s => s.Id == ids[1]).StartedAt?.ToUnixTimeMilliseconds());
            await model.RefreshRunAsync(CancellationToken.None);
            Sta.Run(() => {
                var graph = new PipelineGraphView { Plan = model.GraphPlan, Stages = model.Stages, Width = 1000, Height = 450 };
                graph.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                graph.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                var window = new Window { Content = graph, Width = 1024, Height = 500, ShowInTaskbar = false, ShowActivated = false, Left = -10000, Top = -10000 };
                window.Show(); window.UpdateLayout();
                string Label(string id) => System.Windows.Automation.AutomationProperties.GetName(
                    Descendants(graph).OfType<Button>().Single(b => Equals(b.Tag, id)));
                void Tick()
                {
                    var frame = new DispatcherFrame();
                    var stop = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
                    stop.Tick += (_, _) => { stop.Stop(); frame.Continue = false; };
                    try { stop.Start(); Dispatcher.PushFrame(frame); } finally { stop.Stop(); }
                }
                void Capture(string name)
                {
                    if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is not { } output) return;
                    Directory.CreateDirectory(output); graph.UpdateLayout();
                    var bitmap = new RenderTargetBitmap(1000, 450, 96, 96, PixelFormats.Pbgra32); bitmap.Render(graph);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(output, name)); encoder.Save(file);
                }
                try {
                    Assert.DoesNotContain("—", Label("v8.syntax"));
                    Assert.DoesNotContain("—", Label("v8.test.va"));
                    var syntax = Label("v8.syntax"); var va = Label("v8.test.va");
                    Tick();
                    Assert.NotEqual(syntax, Label("v8.syntax"));
                    Assert.NotEqual(va, Label("v8.test.va"));
                    Capture("clock-observation-collapsed.png");
                    Descendants(graph).OfType<Button>().Single(b => Equals(b.Tag, "toggle-va")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.DoesNotContain("—", Label("v8.test.va.1"));
                    Assert.DoesNotContain("—", Label("v8.test.va.2"));
                    var first = Label("v8.test.va.1"); var second = Label("v8.test.va.2");
                    Tick();
                    Assert.NotEqual(first, Label("v8.test.va.1"));
                    Assert.NotEqual(second, Label("v8.test.va.2"));
                    Capture("clock-observation-expanded.png");
                }
                finally { window.Close(); }
            });
        });
    }

    [Fact]
    public async Task StageCardsAndJournalBindToObservedRun()
    {
        await WithRun(async (model, documents, root) =>
        {
            var runRoot = Path.Combine(documents.Project.RepositoryPath, "build", "v8-ci", Guid.NewGuid().ToString());
            model.EnvironmentSettings.Set("V8CI_TEST_RUN_ROOT", EnvValueKind.Value, runRoot);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.NotNull(await model.StartAsync(CancellationToken.None));
            await model.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
            var planPath = Path.Combine(runRoot, "plan.json");
            var planText = await File.ReadAllTextAsync(planPath);
            await File.WriteAllTextAsync(planPath, planText.Replace("\"dependencies\":[]", "\"dependencies\":[{\"artifact\":{\"producer\":\"source-fixture\"}}]", StringComparison.Ordinal));
            var retainedCard = Assert.Single(model.Stages);
            var journalPath = Path.Combine(runRoot, "run.json");
            var journal = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(journalPath))!;
            var startedAt = DateTimeOffset.UtcNow.AddSeconds(-30);
            journal["stage_logs"]!["v8.prepare"]!["started_unix_ms"] = startedAt.ToUnixTimeMilliseconds();
            await File.WriteAllTextAsync(journalPath, journal.ToJsonString());
            await model.RunLog.ReadNextPageAsync(CancellationToken.None);
            await model.RefreshRunAsync(CancellationToken.None);
            Assert.Same(retainedCard, Assert.Single(model.Stages));
            Assert.Equal(startedAt.ToUnixTimeMilliseconds(), Assert.Single(model.Stages).StartedAt?.ToUnixTimeMilliseconds());
            Assert.Equal(1, Assert.Single(model.Stages).Attempt);
            Assert.InRange(Assert.Single(model.Stages).DurationMs!.Value, 4000, 20000);
            Assert.False(model.RunParametersExpanded);
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "environment"), Path.Combine(root, "policies"), operations: new OperationRegistry(Path.Combine(root, "operations")));
            Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
            Sta.Run(() =>
            {
                // Activation starts a Git subprocess that can hold the temporary project open during cleanup.
                var window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "projects.json"))) { Width = 1280, Height = 900, ShowActivated = false };
                try
                {
                    window.Show(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    var view = Descendants(window).OfType<RunView>().Single(); view.DataContext = model;
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    var graph = Descendants(view).OfType<PipelineGraphView>().Single();
                    var item = Assert.Single(Descendants(graph).OfType<Button>(), button => Equals(button.Tag, "v8.prepare"));
                    graph.SelectStage("v8.prepare");
                    Assert.Equal("v8.prepare", model.RunLog.SelectedStageId);
                    Assert.Contains("source-fixture", Assert.IsType<string>(item.ToolTip));
                    Assert.DoesNotContain(Descendants(item).OfType<TextBlock>(), block => block.Text == retainedCard.Id);
                    var refresh = model.RefreshRunAsync(CancellationToken.None);
                    if (!refresh.IsCompleted)
                    {
                        var frame = new DispatcherFrame();
                        _ = refresh.ContinueWith(_ => window.Dispatcher.BeginInvoke(() => frame.Continue = false));
                        Dispatcher.PushFrame(frame);
                    }
                    refresh.GetAwaiter().GetResult();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    Assert.Equal("v8.prepare", graph.SelectedStageId);
                    Assert.Same(item, Assert.Single(Descendants(graph).OfType<Button>(), button => Equals(button.Tag, "v8.prepare")));
                    Assert.Contains("source-fixture", Assert.IsType<string>(item.ToolTip));
                    var log = (ListBox)view.FindName("StageLogList");
                    Assert.Equal(2, log.Items.Count);
                    if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                    {
                        Directory.CreateDirectory(output);
                        PlannedStage Node(string id, int order, string name, params string[] predecessors) => new(id, order, name, "") { PredecessorIds = predecessors };
                        graph.Plan = new[] {
                            Node("v8.prepare", 0, "Подготовка"),
                            Node("v8.syntax", 1, "Синтаксическая проверка", "v8.prepare"),
                            Node("v8.test.yaxunit", 2, "YAxUnit", "v8.prepare"),
                            Node("v8.test.va.1", 3, "VA · SmokeTest", "v8.test.yaxunit") with { VaGroupIndex = 1 },
                            Node("v8.test.va.2", 4, "VA · остальные теги", "v8.test.yaxunit") with { VaGroupIndex = 2 },
                            Node("v8.test.va.barrier", 5, "Завершение VA", "v8.test.va.1", "v8.test.va.2") with { IsVaBarrier = true },
                            Node("report.publish", 6, "Отчёт", "v8.syntax", "v8.test.yaxunit", "v8.test.va.barrier"),
                            Node("notify.send", 7, "Уведомление", "report.publish"),
                            Node("v8.cleanup", 8, "Очистка", "notify.send") };
                        graph.Stages = new[] {
                            new V8Ci.Gui.Runs.StageNode("v8.prepare", null, "Подготовка", "succeeded", 1, 30000),
                            new V8Ci.Gui.Runs.StageNode("v8.syntax", null, "Синтаксическая проверка", "running", 1, 12000),
                            new V8Ci.Gui.Runs.StageNode("v8.test.yaxunit", null, "YAxUnit", "running", 1, 12000) };
                        foreach (var size in new[] { new Size(1366, 900), new Size(1024, 720) })
                        {
                            window.Width = size.Width; window.Height = size.Height;
                            var content = (FrameworkElement)window.Content;
                            content.Measure(size); content.Arrange(new Rect(new Point(), size)); content.UpdateLayout();
                            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                            using var stream = File.Create(Path.Combine(output, $"g8-run-{size.Width}.png")); encoder.Save(stream);
                            DependencyObject? ancestor = view;
                            while (ancestor is not null && ancestor is not ScrollViewer) ancestor = VisualTreeHelper.GetParent(ancestor);
                            var scroll = Assert.IsType<ScrollViewer>(ancestor);
                            scroll.ScrollToVerticalOffset(400); content.UpdateLayout();
                            var logBitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32); logBitmap.Render(content);
                            var logEncoder = new PngBitmapEncoder(); logEncoder.Frames.Add(BitmapFrame.Create(logBitmap));
                            using var logStream = File.Create(Path.Combine(output, $"g8-log-{size.Width}.png")); logEncoder.Save(logStream);
                            scroll.ScrollToTop(); content.UpdateLayout();
                            var toggle = Assert.Single(Descendants(graph).OfType<Button>(), button => Equals(button.Tag, "toggle-va"));
                            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            content.UpdateLayout();
                            Assert.True(graph.ExpandedVa);
                            var expandedBitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32); expandedBitmap.Render(content);
                            var expandedEncoder = new PngBitmapEncoder(); expandedEncoder.Frames.Add(BitmapFrame.Create(expandedBitmap));
                            using var expandedStream = File.Create(Path.Combine(output, $"g8-expanded-{size.Width}.png")); expandedEncoder.Save(expandedStream);
                            Assert.Single(Descendants(graph).OfType<Button>(), button => Equals(button.Tag, "toggle-va")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                    }
                    graph.Width = 760;
                    graph.Plan = new[] {
                        new PlannedStage("v8.test.yaxunit", 0, "YAxUnit", ""),
                        new PlannedStage("v8.test.va", 1, "Vanessa Automation", "") };
                    graph.Stages = new[] {
                        new V8Ci.Gui.Runs.StageNode("v8.test.yaxunit", "tests", "YAxUnit", "infra-failed", 1, 3000),
                        new V8Ci.Gui.Runs.StageNode("v8.test.va", "tests", "Vanessa Automation", "running", 1, 3000) };
                    graph.UpdateLayout();
                    foreach (var name in new[] { "YAxUnit", "Vanessa Automation" })
                    {
                        var title = Descendants(graph).OfType<TextBlock>().Single(block => block.Text.EndsWith(name, StringComparison.Ordinal));
                        Assert.True(title.ActualWidth >= 120, $"Название {name} зажато до {title.ActualWidth} px.");
                    }
                }
                finally { window.Close(); }
            });
        });
    }
    [Fact]
    public async Task RunPollingReadsChangedJournalWithoutProcessOutput()
    {
        await WithRun(async (model, documents, root) =>
        {
            var runRoot = Path.Combine(documents.Project.RepositoryPath, "build", "v8-ci", Guid.NewGuid().ToString());
            model.EnvironmentSettings.Set("V8CI_TEST_RUN_ROOT", EnvValueKind.Value, runRoot);
            model.EnvironmentSettings.Set("V8CI_TEST_RUN_WAIT_CONTROL", EnvValueKind.Value, "1");
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            var child = await model.StartAsync(CancellationToken.None); Assert.NotNull(child);
            try
            {
                var limit = DateTime.UtcNow.AddSeconds(5);
                while (model.CurrentRun is null && DateTime.UtcNow < limit) await Task.Delay(20);
                Assert.NotNull(model.CurrentRun);
                await File.WriteAllTextAsync(Path.Combine(runRoot, "run.json"), "{\"version\":2,\"lifecycle\":{\"phase\":\"running\"},\"states\":{\"v8.prepare\":{\"state\":\"succeeded\"}},\"attempt_history\":{},\"artifacts\":{},\"terminal_exit\":null}");
                while (model.Stages.Single().State != "succeeded" && DateTime.UtcNow < limit) await Task.Delay(20);
                Assert.Equal("succeeded", Assert.Single(model.Stages).State);
                Assert.False(child.Completion.IsCompleted);
            }
            finally { await child.SendCancelAsync(); await model.Observation!.WaitAsync(TimeSpan.FromSeconds(10)); }
        });
    }

    [Fact]
    public async Task RunEventCannotReadAnUndeclaredRoot()
    {
        await WithRun(async (model, documents, root) =>
        {
            model.EnvironmentSettings.Set("V8CI_TEST_RUN_ROOT", EnvValueKind.Value, Path.Combine(root, "foreign", Guid.NewGuid().ToString()));
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.NotNull(await model.StartAsync(CancellationToken.None));
            await model.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(model.CurrentRun);
            Assert.Empty(model.Stages);
            Assert.Contains("неподтверждённое событие", model.Error);
        });
    }
    [Fact]
    public async Task RunStartedKeepsRecordedStateAndMarksUnfinishedStageInterruptedAfterInvocationExit()
    {
        await WithRun(async (model, documents, root) =>
        {
            var runRoot = Path.Combine(documents.Project.RepositoryPath, "build", "v8-ci", Guid.NewGuid().ToString());
            model.EnvironmentSettings.Set("V8CI_TEST_RUN_ROOT", EnvValueKind.Value, runRoot);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.NotNull(await model.StartAsync(CancellationToken.None));
            await model.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, model.InvocationExitCode);
            Assert.Equal("running", model.CurrentRun!.State);
            Assert.Equal(runRoot, model.CurrentRun.Root);
            Assert.Equal("interrupted", Assert.Single(model.Stages).State);
            Assert.Contains("В работе", model.RunStatus);
            Assert.Equal("Команда CLI завершена: код 0", model.InvocationStatus);
            var statePath = Path.Combine(runRoot, "run.json");
            var state = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(statePath))!;
            state["lifecycle"]!["phase"] = "terminal"; state["terminal_exit"] = "success";
            await File.WriteAllTextAsync(statePath, state.ToJsonString());
            await model.RefreshRunAsync(CancellationToken.None);
            Assert.Equal("", model.InvocationStatus);
            state["terminal_exit"] = "infra";
            await File.WriteAllTextAsync(statePath, state.ToJsonString());
            await model.RefreshRunAsync(CancellationToken.None);
            Assert.Equal("Команда CLI завершена: код 0", model.InvocationStatus);
        });
    }
    [Fact]
    public async Task PlanDiagnosticsHideEveryLineOfProtectedSecret()
    {
        await WithRun(async (model, documents, root) =>
        {
            model.EnvironmentSettings.Set("V8CI_TEST_ENV", EnvValueKind.SecretReference, "first-canary\nsecond-canary");
            model.EnvironmentSettings.Set("V8CI_TEST_PLAN_ECHO", EnvValueKind.Value, "1");
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(await model.ShowPlanAsync(CancellationToken.None), model.Error);
            Assert.DoesNotContain(model.Log, line => line.Text.Contains("first-canary") || line.Text.Contains("second-canary"));
            Assert.Contains(model.Log, line => line.Text.Contains("[скрыто]"));
        });
    }
    [Fact]
    public async Task CancelledPlanStopsReadonlyChildAndRestoresControls()
    {
        await WithRun(async (model, documents, root) =>
        {
            var marker = Path.Combine(root, "plan-ready");
            model.EnvironmentSettings.Set("V8CI_TEST_PLAN_WAIT", EnvValueKind.Value, marker);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var plan = model.ShowPlanAsync(CancellationToken.None);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!File.Exists(marker) && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.True(File.Exists(marker));
            Assert.True(model.CanCancel);
            await model.CancelAsync();
            Assert.False(await plan.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(model.IsBusy);
            Assert.Empty(model.Plan);
        });
    }
    [Fact]
    public async Task ReadinessRefreshDisablesRunAfterExternalFileChange()
    {
        await WithRun(async (model, documents, _) =>
        {
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.True(await model.RefreshReadinessAsync(CancellationToken.None));
            Assert.True(model.CanRun);
            await File.AppendAllTextAsync(documents.ConfigurationPath, "# external edit\n");
            Assert.False(await model.RefreshReadinessAsync(CancellationToken.None));
            Assert.False(model.CanRun);
            Assert.Contains("изменились", model.Error);
        });
    }
    [Fact]
    public async Task StartWithCheckRunsWithoutSeparateValidationClick()
    {
        await WithRun(async (model, _, _) =>
        {
            Assert.False(model.CanRun);
            Assert.True(model.CanStart);
            Assert.NotNull(await model.StartWithCheckAsync(CancellationToken.None));
            await model.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
        });
    }
    [Fact]
    public async Task StartWithCheckStopsWhenValidationFails()
    {
        await WithRun(async (model, documents, root) =>
        {
            model.EnvironmentSettings.Set("V8CI_TEST_VALIDATE_EXIT", EnvValueKind.Value, "1");
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.Null(await model.StartWithCheckAsync(CancellationToken.None));
            Assert.False(model.IsActive);
            Assert.Null(model.Observation);
            Assert.Equal("Проверка не пройдена", model.Status);
        });
    }
    [Fact]
    public async Task StagedHandoffUsesConfiguredExportRootAndPreservesManualChoice()
    {
        await WithRun((model, documents, root) =>
        {
            var policy = documents.HostPolicy!;
            var settings = policy.Settings;
            policy.SetSettings(settings with { Staged = true, Continuation = StagedPolicyDefaults.Create(documents.Project, settings.Continuation, root) });
            model.ApplyStagedPaths();
            Assert.StartsWith(policy.Settings.Continuation.CiExportRoots[0] + Path.DirectorySeparatorChar, model.HandoffOut);
            model.HandoffOut = Path.Combine(root, "manual-handoff");
            model.ApplyStagedPaths();
            Assert.Equal(Path.Combine(root, "manual-handoff"), model.HandoffOut);
            Assert.False(Directory.Exists(model.HandoffOut));
            Assert.False(model.CanRun);
            return Task.CompletedTask;
        });
    }
    [Fact]
    public async Task PlanShowsCliStagesAndClearsOnPipelineChange()
    {
        await WithRun(async (model, _, _) =>
        {
            Assert.True(await model.ShowPlanAsync(CancellationToken.None), model.Error);
            Assert.Equal(new[] { "v8.prepare", "v8.cleanup" }, model.Plan.Select(step => step.Id));
            Assert.Contains("v8.prepare", model.Plan[1].Dependencies);
            model.SelectedPipeline = "unit";
            Assert.Empty(model.Plan);
        });
    }
    [Fact]
    public async Task PipelinePickerRetainsDefaultAfterConfigurationRefresh()
    {
        await WithRun((model, documents, _) =>
        {
            Sta.Run(() =>
            {
                var view = new RunView { DataContext = model };
                var window = new Window { Content = view, Width = 1100, Height = 800, Left = -20000, Top = -20000, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
                try
                {
                    window.Show();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    documents.SetYamlValue(documents.ConfigurationPath, ["cleanup", "timeout"], "10m");
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    Assert.Equal("ci", model.SelectedPipeline);
                    Assert.Equal("ci", ((System.Windows.Controls.ComboBox)view.FindName("PipelinePicker")).SelectedItem);
                }
                finally { window.Close(); }
            });
            return Task.CompletedTask;
        });
    }
    [Fact]
    public async Task RefreshRestoresDefaultPipelineWhenSelectionIsEmpty()
    {
        await WithRun((model, documents, _) =>
        {
            model.SelectedPipeline = null;
            model.SetWorkspace(documents, model.EnvironmentSettings);
            Assert.Equal("ci", model.SelectedPipeline);
            model.SelectedPipeline = "unit";
            model.SetWorkspace(documents, model.EnvironmentSettings);
            Assert.Equal("unit", model.SelectedPipeline);
            return Task.CompletedTask;
        });
    }
    [Fact]
    public async Task PipelinePickerSelectsDefaultWhenSwitchingProjectModels()
    {
        await WithRun((first, documents, root) =>
        {
            using var second = new RunViewModel(documents, first.EnvironmentSettings);
            first.SelectedPipeline = "unit";
            Sta.Run(() =>
            {
                var view = new RunView { DataContext = first };
                var window = new Window { Content = view, Width = 1100, Height = 800, Left = -20000, Top = -20000, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
                try
                {
                    window.Show(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    var picker = (ComboBox)view.FindName("PipelinePicker");
                    first.Pipelines.Clear();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    Assert.Equal("unit", first.SelectedPipeline);
                    first.SetWorkspace(documents, first.EnvironmentSettings);
                    view.DataContext = second;
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    Assert.Equal("ci", second.SelectedPipeline);
                    Assert.Equal("ci", ((System.Windows.Controls.ComboBox)view.FindName("PipelinePicker")).SelectedItem);
                    view.DataContext = first;
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    Assert.Equal("unit", first.SelectedPipeline);
                    picker.IsDropDownOpen = true;
                    picker.SelectedItem = "ci";
                    Assert.Equal("ci", first.SelectedPipeline);
                    picker.IsDropDownOpen = false;
                }
                finally { window.Close(); }
            });
            return Task.CompletedTask;
        });
    }
    [Fact]
    public async Task PipelinePickerSelectsNonFirstDefaultFromConfiguration()
    {
        await WithRun(async (original, documents, root) =>
        {
            var source = Environment.GetEnvironmentVariable("V8CI_GUI_PIPELINE_CONFIG");
            await File.WriteAllTextAsync(documents.ConfigurationPath, source is null
                ? "version: 2\ndefault_pipeline: ci-develop\ndefault_profile: file\nprofiles: {file: {executor: {type: local}}}\npipelines: {ci: [v8.prepare], ci-develop: [v8.prepare]}\n"
                : await File.ReadAllTextAsync(source));
            var loaded = await DocumentSet.LoadAsync(documents.Project, CancellationToken.None);
            using var model = new RunViewModel(loaded, original.EnvironmentSettings);
            Assert.Equal("ci-develop", model.SelectedPipeline);
            using var registry = new OperationRegistry(Path.Combine(root, "ui-operations"));
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "ui-backups")), Path.Combine(root, "ui-environment"), Path.Combine(root, "ui-policies"), operations: registry);
            var other = Directory.CreateDirectory(Path.Combine(root, "other-project")).FullName;
            await File.WriteAllTextAsync(Path.Combine(other, "v8ci.yaml"), "version: 2\ndefault_pipeline: other\nprofiles: {file: {executor: {type: local}}}\npipelines: {other: [v8.prepare]}\n");
            Sta.Run(() =>
            {
                var window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "ui-projects.json"))) { Width = 1100, Height = 800, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
                try
                {
                    window.Show(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    var firstSelection = window.Dispatcher.Invoke(() => shell.SelectProjectAsync(ProjectCatalog.Resolve(other), CancellationToken.None));
                    while (!firstSelection.IsCompleted)
                    {
                        var frame = new DispatcherFrame();
                        window.Dispatcher.BeginInvoke(() => frame.Continue = false, DispatcherPriority.ContextIdle);
                        Dispatcher.PushFrame(frame);
                    }
                    Assert.True(firstSelection.GetAwaiter().GetResult());
                    var selecting = window.Dispatcher.Invoke(() => shell.SelectProjectAsync(documents.Project, CancellationToken.None));
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (!selecting.IsCompleted && DateTime.UtcNow < deadline)
                    {
                        var frame = new DispatcherFrame();
                        window.Dispatcher.BeginInvoke(() => frame.Continue = false, DispatcherPriority.ContextIdle);
                        Dispatcher.PushFrame(frame);
                    }
                    Assert.True(selecting.GetAwaiter().GetResult());
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    var view = Descendants(window).OfType<RunView>().Single();
                    Assert.Equal("ci-develop", shell.Run!.SelectedPipeline);
                    Assert.Equal("ci-develop", ((System.Windows.Controls.ComboBox)view.FindName("PipelinePicker")).SelectedItem);
                }
                finally { window.Close(); shell.DisposeOperations(); }
            });
        });
    }
    [Fact]
    public async Task ChangingSelectionInvalidatesReadinessWithoutEditingDocuments()
    {
        await WithRun(async (model, documents, _) =>
        {
            Assert.Equal("ci", model.SelectedPipeline);
            var before = documents.Documents.ToDictionary(file => file.Path, file => file.DraftHash);
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.True(model.CanRun);
            model.SelectedPipeline = "unit";
            Assert.False(model.CanRun);
            Assert.All(documents.Documents, file => Assert.Equal(before[file.Path], file.DraftHash));
        });
    }

    [Fact]
    public async Task ChangedDraftDuringCheckDoesNotEnableRun()
    {
        await WithRun(async (model, documents, _) =>
        {
            var checking = model.CheckAsync(CancellationToken.None);
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "password"], "${NEW_PASSWORD}");
            Assert.False(await checking);
            Assert.False(model.CanRun);
        });
    }

    [Fact]
    public async Task ExternalChangePreventsStartingPreviouslyReadyRun()
    {
        await WithRun(async (model, documents, _) =>
        {
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            await File.AppendAllTextAsync(documents.ConfigurationPath, "# outside change\n");
            Assert.Null(await model.StartAsync(CancellationToken.None));
            Assert.False(model.CanRun);
        });
    }

    [Fact]
    public async Task RecheckReloadsExternalYamlAndRefreshesPipelineChoices()
    {
        await WithRun(async (model, documents, _) =>
        {
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            var yaml = await File.ReadAllTextAsync(documents.ConfigurationPath);
            await File.WriteAllTextAsync(documents.ConfigurationPath,
                yaml.Replace("ci:", "updated:", StringComparison.Ordinal).Replace("default_pipeline: ci", "default_pipeline: updated", StringComparison.Ordinal));
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.Contains("updated", model.Pipelines);
            Assert.DoesNotContain("ci", model.Pipelines);
            Assert.Equal("updated", model.SelectedPipeline);
            Assert.False(documents.IsDirty);
            Assert.True(model.CanRun);
        });
    }

    [Fact]
    public async Task PlanReloadsExternalYamlAndRetainsExistingSelection()
    {
        await WithRun(async (model, documents, _) =>
        {
            model.SelectedPipeline = "unit";
            var yaml = await File.ReadAllTextAsync(documents.ConfigurationPath);
            await File.WriteAllTextAsync(documents.ConfigurationPath, yaml.Replace("ci:", "updated:", StringComparison.Ordinal));
            Assert.True(await model.ShowPlanAsync(CancellationToken.None), model.Error);
            Assert.Contains("updated", model.Pipelines);
            Assert.Equal("unit", model.SelectedPipeline);
            Assert.False(documents.IsDirty);
        });
    }

    [Fact]
    public async Task RecheckFollowsChangedDefaultPipeline()
    {
        await WithRun(async (model, documents, _) =>
        {
            var yaml = await File.ReadAllTextAsync(documents.ConfigurationPath);
            await File.WriteAllTextAsync(documents.ConfigurationPath, yaml.Replace("default_pipeline: ci", "default_pipeline: unit", StringComparison.Ordinal));
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.Equal("unit", model.SelectedPipeline);
        });
    }

    [Fact]
    public async Task RecheckPreservesExplicitChoiceMatchingPreviousDefault()
    {
        await WithRun(async (model, documents, _) =>
        {
            model.SelectedPipeline = "unit";
            model.SelectedPipeline = "ci";
            var yaml = await File.ReadAllTextAsync(documents.ConfigurationPath);
            await File.WriteAllTextAsync(documents.ConfigurationPath, yaml.Replace("default_pipeline: ci", "default_pipeline: unit", StringComparison.Ordinal));
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.Equal("ci", model.SelectedPipeline);
        });
    }

    [Fact]
    public async Task RecheckDiscoversNewRunnerLocalFile()
    {
        await WithRun(async (model, documents, _) =>
        {
            var runner = documents.SourceDocuments.First(document => document.Role == DocumentRole.Runner);
            var path = Path.Combine(Path.GetDirectoryName(runner.Path)!, "v8project.local.yaml");
            await File.WriteAllTextAsync(path, "# new local settings\n");
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.Contains(documents.SourceDocuments, document => document.Path == path && document.Role == DocumentRole.RunnerLocal);
        });
    }

    [Fact]
    public async Task RecheckRequiresPolicyReviewForNewExternalPermissions()
    {
        await WithRun(async (model, documents, _) =>
        {
            var yaml = await File.ReadAllTextAsync(documents.ConfigurationPath);
            await File.WriteAllTextAsync(documents.ConfigurationPath, yaml.Replace("type: file", "type: file, password: '${NEW_PERMISSION}'", StringComparison.Ordinal));
            Assert.False(await model.CheckAsync(CancellationToken.None));
            Assert.True(model.NeedsPolicyReview);
            Assert.False(model.CanRun);
            Assert.Contains("политик", model.Error);
            Assert.NotEqual(model.Error, model.Prerequisite);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedPolicyIsPreparedAutomaticallyBeforeCheckingOrStarting(bool start)
    {
        await WithRun(async (model, documents, root) =>
        {
            var policy = documents.HostPolicy!;
            policy.AutomaticallyTrustGenerated = true;
            policy.Review = _ => throw new Exception("Generated GUI policy must not request manual review");
            await File.WriteAllTextAsync(documents.ConfigurationPath,
                (await File.ReadAllTextAsync(documents.ConfigurationPath)).Replace("profiles:\n", "profiles:\n  second: {executor: {type: local}}\n"));
            // Reload updates the available profiles; then switch away from the trusted profile.
            Assert.True(await model.CheckAsync(default), model.Error);
            model.SelectedProfile = model.Profiles.Single(value => value.Name == "second");
            Assert.False(policy.IsTrusted);
            Assert.False(model.NeedsPolicyReview);
            Assert.DoesNotContain("Подтвердите", model.Prerequisite);
            var configBefore = await File.ReadAllBytesAsync(documents.ConfigurationPath);
            if (start)
            {
                var child = await model.StartWithCheckAsync(default);
                Assert.NotNull(child);
                await child.Completion.WaitAsync(TimeSpan.FromSeconds(15));
                if (model.Observation is { } observation) await observation;
            }
            else Assert.True(await model.CheckAsync(default), model.Error);
            Assert.True(policy.IsTrusted, model.Error);
            Assert.Equal(configBefore, await File.ReadAllBytesAsync(documents.ConfigurationPath));
            Assert.False(documents.IsDirty);
        });
    }

    [Fact]
    public async Task PartialCheckReusesTrustedPolicyWithoutExpandingUnselectedEnvironment()
    {
        await WithRun(async (original, documents, root) =>
        {
            var fullExpansions = 0;
            var policy = await PolicyWorkspace.LoadAsync(documents, original.EnvironmentSettings, Path.Combine(root, "policies"), default,
                () => { fullExpansions++; throw new InvalidOperationException("Environment of an unselected stage is unavailable"); });
            policy.AutomaticallyTrustGenerated = true;
            using var model = new RunViewModel(documents, original.EnvironmentSettings, original.ExecutablePath);
            model.IsPartialPipeline = true;
            fullExpansions = 0;
            var reload = typeof(RunViewModel).GetMethod("ReloadSettingsAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.True(await (Task<bool>)reload.Invoke(model, [CancellationToken.None, false])!, model.Error);
            Assert.Equal(0, fullExpansions);
            Assert.True(policy.IsTrusted);
        });
    }

    [Fact]
    public async Task LockedAutomaticPolicyDoesNotLeaveDraftAndCanBeRetried()
    {
        await WithRun(async (original, documents, root) =>
        {
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "second", "executor", "type"], "local");
            foreach (var document in documents.Documents.Where(document => document.NeedsDiffApproval))
                documents.ApproveRewrite(document.Path, document.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), default)).Success);
            var policy = documents.HostPolicy!;
            policy.AutomaticallyTrustGenerated = true;
            original.Dispose();
            using var operations = new OperationRegistry(Path.Combine(root, "locked-policy-operations"));
            using var model = new RunViewModel(documents, original.EnvironmentSettings, original.ExecutablePath, operations: operations);
            model.SelectedProfile = model.Profiles.Single(value => value.Name == "second");
            var owner = new OperationSnapshot(Guid.NewGuid(), documents.Project, OperationKind.Run, original.ExecutablePath,
                ["--config", documents.ConfigurationPath, "run", "ci"], documents.Project.RepositoryPath, new Dictionary<string, string>(), [policy.EffectivePath]);
            operations.Reserve(owner);
            try
            {
                Assert.False(await model.CheckAsync(default));
                Assert.Contains("используется", model.Error);
                Assert.False(documents.IsDirty);
                Assert.True(model.CanPrepare);
            }
            finally { operations.Release(owner.Id, 0); }
            Assert.True(await model.CheckAsync(default), model.Error);
            Assert.True(policy.IsTrusted);
        });
    }

    [Fact]
    public async Task InvalidExternalEncodingDoesNotChangeEncodingUsedByLaterSave()
    {
        await WithRun(async (model, documents, root) =>
        {
            var original = await File.ReadAllBytesAsync(documents.ConfigurationPath);
            await File.WriteAllBytesAsync(documents.ConfigurationPath, [0xff, 0xfe, 0x00, 0xd8]);
            Assert.False(await model.CheckAsync(CancellationToken.None));
            await File.WriteAllBytesAsync(documents.ConfigurationPath, original);
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            documents.SetYamlValue(documents.ConfigurationPath, ["cleanup", "enabled"], false);
            foreach (var document in documents.Documents.Where(document => document.NeedsDiffApproval))
                documents.ApproveRewrite(document.Path, document.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var saved = await File.ReadAllBytesAsync(documents.ConfigurationPath);
            Assert.False(saved.AsSpan().StartsWith(new byte[] { 0xff, 0xfe }));
            Assert.Contains("version", new System.Text.UTF8Encoding(false, true).GetString(saved));
        });
    }

    [Fact]
    public async Task StartWithCheckRecoversFromExternallyCorrectedYaml()
    {
        await WithRun(async (model, documents, _) =>
        {
            var yaml = await File.ReadAllTextAsync(documents.ConfigurationPath);
            await File.WriteAllTextAsync(documents.ConfigurationPath, "version: [\n");
            Assert.False(await model.CheckAsync(CancellationToken.None));
            await File.WriteAllTextAsync(documents.ConfigurationPath, yaml);
            Assert.True(model.CanStart);
            Assert.NotNull(await model.StartWithCheckAsync(CancellationToken.None));
            await model.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
        });
    }

    [Fact]
    public async Task RecheckFollowsChangedDefaultProfileAndRefreshesFields()
    {
        await WithRun(async (model, documents, root) =>
        {
            var yaml = await File.ReadAllTextAsync(documents.ConfigurationPath);
            await File.WriteAllTextAsync(documents.ConfigurationPath, yaml
                .Replace("default_profile: local", "default_profile: updated", StringComparison.Ordinal)
                .Replace("profiles:\n", "profiles:\n  updated:\n    executor: {type: local}\n", StringComparison.Ordinal)
                .Replace("type: file", "type: file, path: updated-base", StringComparison.Ordinal));
            Assert.False(await model.CheckAsync(CancellationToken.None));
            Assert.Equal("updated", model.SelectedProfile?.Name);
            Assert.True(model.NeedsPolicyReview);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            var form = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
            Assert.Equal("updated-base", form.ReadValue(["infobase", "path"])!.GetValue<string>());
        });
    }

    [Fact]
    public async Task RecheckReloadsRunnerFileAndRecoversAfterInvalidExternalYaml()
    {
        await WithRun(async (model, documents, _) =>
        {
            var yaml = await File.ReadAllTextAsync(documents.ConfigurationPath);
            await File.WriteAllTextAsync(documents.ConfigurationPath, "version: [\n");
            Assert.False(await model.CheckAsync(CancellationToken.None));
            Assert.NotEmpty(model.Error!);
            Assert.True(model.CanPrepare);
            await File.WriteAllTextAsync(documents.ConfigurationPath, yaml);
            var runner = documents.SourceDocuments.First(document => document.Role == DocumentRole.Runner);
            await File.AppendAllTextAsync(runner.Path, "# updated externally\n");
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.Contains("# updated externally", runner.Draft);
            Assert.False(documents.IsDirty);
        });
    }

    [Fact]
    public async Task RecheckDoesNotOverwriteUnsavedDraftWhenSameFileChangedExternally()
    {
        await WithRun(async (model, documents, _) =>
        {
            documents.SetYamlValue(documents.ConfigurationPath, ["cleanup", "enabled"], false);
            var draft = documents.Get(documents.ConfigurationPath).Draft;
            await File.AppendAllTextAsync(documents.ConfigurationPath, "# outside change\n");
            Assert.False(await model.CheckAsync(CancellationToken.None));
            Assert.Equal(draft, documents.Get(documents.ConfigurationPath).Draft);
            Assert.True(documents.Get(documents.ConfigurationPath).HasExternalChange);
            Assert.Contains("несохранён", model.Error);
        });
    }

    [Fact]
    public async Task NoPipelineIsGuessedWithoutConfiguredDefault()
    {
        await WithRun((model, documents, _) =>
        {
            documents.SetDraft(documents.ConfigurationPath, documents.Get(documents.ConfigurationPath).Draft.Replace("default_pipeline: ci\n", "", StringComparison.Ordinal));
            using var fresh = new RunViewModel(documents, model.EnvironmentSettings, model.ExecutablePath);
            Assert.Null(fresh.SelectedPipeline);
            Assert.False(fresh.CanCheck);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ActiveRunFreezesSelectionRetainsLocksAndHidesProtectedValues()
    {
        await WithRun(async (model, documents, root) =>
        {
            model.EnvironmentSettings.Set("V8CI_TEST_ENV", EnvValueKind.SecretReference, "run-private-canary");
            model.EnvironmentSettings.Set("V8CI_TEST_RUN_WAIT_CONTROL", EnvValueKind.Value, "1");
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "password"], "${V8CI_TEST_ENV}");
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            var child = await model.StartAsync(CancellationToken.None);
            Assert.NotNull(child);
            try
            {
                Assert.True(model.IsActive);
                model.SelectedPipeline = "unit"; Assert.Equal("ci", model.SelectedPipeline);
                Assert.Contains(documents.ConfigurationPath, model.ActiveLockedPaths);
                documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "password"], "${CHANGED}");
                Assert.Contains(documents.ConfigurationPath, model.ActiveLockedPaths);
                await model.CancelAsync();
                await model.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(model.IsActive); Assert.Empty(model.ActiveLockedPaths);
                Assert.DoesNotContain(model.Log, line => line.Text.Contains("run-private-canary", StringComparison.Ordinal));
                Assert.Contains(model.Log, line => line.Text.Contains("[скрыто]", StringComparison.Ordinal));
            }
            finally
            {
                if (!child.Completion.IsCompleted) await child.SendCancelAsync();
                await child.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            }
        });
    }

    [Fact]
    public async Task RunPageBindsProfilePipelineAndReadyActions()
    {
        await WithRun(async (model, documents, root) =>
        {
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "environment"), Path.Combine(root, "policies"), operations: new OperationRegistry(Path.Combine(root, "operations")));
            Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
            shell.Run!.ExecutablePath = model.ExecutablePath;
            Assert.True(await shell.Run.CheckAsync(CancellationToken.None), shell.Run.Error);
            Sta.Run(() =>
            {
                var window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "projects.json"))) { ShowActivated = false };
                window.Width = 1024; window.Height = 720;
                try
                {
                    window.Show(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    var view = Descendants(window).OfType<RunView>().Single();
                    Assert.Equal(Visibility.Visible, view.Visibility);
                    Assert.Same(shell.Run, view.DataContext);
                    Assert.Equal("ci", ((ComboBox)view.FindName("PipelinePicker")).SelectedItem);
                    Assert.Equal("local", ((RunProfileChoice)((ComboBox)view.FindName("ProfilePicker")).SelectedItem).Name);
                    Assert.True(Assert.Single(Descendants(view).OfType<Button>(), button => Equals(button.Content, "Запустить CI")).IsEnabled);
                    var content = (FrameworkElement)window.Content;
                    content.Measure(new Size(1024, 720)); content.Arrange(new Rect(0, 0, 1024, 720)); content.UpdateLayout();
                    if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                    {
                        Directory.CreateDirectory(output);
                        var bitmap = new RenderTargetBitmap(1024, 720, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var stream = File.Create(Path.Combine(output, "g7-run-1024.png")); encoder.Save(stream);
                        shell.Run.IsStaged = true;
                        content.UpdateLayout();
                        var stagedBitmap = new RenderTargetBitmap(1024, 720, 96, 96, PixelFormats.Pbgra32); stagedBitmap.Render(content);
                        var stagedEncoder = new PngBitmapEncoder(); stagedEncoder.Frames.Add(BitmapFrame.Create(stagedBitmap));
                        using var stagedStream = File.Create(Path.Combine(output, "g7-run-staged-1024.png")); stagedEncoder.Save(stagedStream);
                    }
                }
                finally { window.Close(); }
            });
        });
    }

    [Fact]
    public async Task ValidationAndPlanReserveFilesAndPersistProcessBeforeCompletion()
    {
        await WithRun(async (original, documents, root) =>
        {
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new RunViewModel(documents, original.EnvironmentSettings, original.ExecutablePath, operations: registry);
            var launched = new HashSet<OperationKind>();
            registry.Changed += () =>
            {
                foreach (var record in registry.Active)
                {
                    Assert.Contains(documents.ConfigurationPath, registry.GetLockedPaths());
                    Assert.Throws<IOException>(() => { using var writer = new FileStream(documents.ConfigurationPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); });
                    if (record.ProcessId is not null) launched.Add(record.Kind);
                }
            };
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.True(await model.ShowPlanAsync(CancellationToken.None), model.Error);
            Assert.Equal(new[] { OperationKind.Validate, OperationKind.Plan }, registry.Records.Select(record => record.Kind));
            Assert.Contains(OperationKind.Validate, launched);
            Assert.Contains(OperationKind.Plan, launched);
            Assert.All(registry.Records, record => Assert.Equal(OperationState.Succeeded, record.State));
            Assert.Empty(registry.Active);
            Assert.Empty(model.ActiveLockedPaths);
            var child = await model.StartAsync(CancellationToken.None);
            Assert.NotNull(child);
            await model.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(3, registry.Records.Select(record => record.Id).Distinct().Count());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RegistryStartupFailureKeepsWindowAvailableAndMutationsBlocked(bool locked)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-registry-startup-" + Guid.NewGuid());
        var directory = Path.Combine(root, "operations"); Directory.CreateDirectory(directory);
        FileStream? held = null;
        try
        {
            if (locked) held = new FileStream(Path.Combine(directory, ".registry.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            else File.WriteAllText(Path.Combine(directory, Guid.NewGuid() + ".json"), "{");
            using var registry = new OperationRegistry(directory);
            Assert.NotNull(registry.Diagnostic);
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "environment"), Path.Combine(root, "policies"), operations: registry);
            Sta.Run(() =>
            {
                var window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "projects.json")));
                try { window.Show(); Assert.True(window.IsVisible); Assert.NotNull(shell.Error); Assert.False(shell.CanSave); }
                finally { window.Close(); }
            });
            held?.Dispose(); held = null;
            foreach (var file in Directory.GetFiles(directory, "*.json")) File.Delete(file);
            registry.Refresh(); Assert.Null(registry.Diagnostic);
        }
        finally { held?.Dispose(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CancelledValidationKeepsReservationUntilCliCleanupEnds()
    {
        await WithRun(async (original, documents, root) =>
        {
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            var marker = Path.Combine(root, "validate-control");
            using var model = new RunViewModel(documents, original.EnvironmentSettings, original.ExecutablePath,
                inheritedEnvironment: () => new Dictionary<string, string> { ["V8CI_TEST_VALIDATE_WAIT"] = marker }, operations: registry);
            var check = model.CheckAsync(CancellationToken.None);
            async Task WaitFor(string suffix)
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!File.Exists(marker + suffix) && DateTime.UtcNow < deadline) await Task.Delay(10);
                Assert.True(File.Exists(marker + suffix));
            }
            try
            {
                await WaitFor(".ready");
                Assert.NotNull(Assert.Single(registry.Active).ProcessId);
                await model.CancelAsync(); await WaitFor(".cancel");
                Assert.False(check.IsCompleted);
                Assert.False(registry.CanUseProject(documents.Project));
                Assert.Contains(documents.ConfigurationPath, registry.GetLockedPaths());
            }
            finally { await File.WriteAllTextAsync(marker + ".release", "release"); await check.WaitAsync(TimeSpan.FromSeconds(10)); }
            Assert.Empty(registry.Active);
            Assert.Equal(130, Assert.Single(registry.Records).ExitCode);
            Assert.True(File.Exists(marker + ".closed"));
        });
    }

    [Fact]
    public async Task RepeatUsesCurrentConfigurationAndDoesNotRestoreOldSecrets()
    {
        await WithRun(async (model, documents, root) =>
        {
            var oldRoot = Path.Combine(root, "old-run"); Directory.CreateDirectory(oldRoot);
            var journal = Path.Combine(oldRoot, "run.json"); await File.WriteAllTextAsync(journal, "historical-result");
            var old = new V8Ci.Gui.Runs.HistoryEntry(Guid.NewGuid(), oldRoot, documents.Project, documents.ConfigurationPath, "ci", "local", null, null,
                new("old", oldRoot, "terminal", false, [], []), null);
            model.SelectedPipeline = "unit";
            var hashes = documents.Documents.ToDictionary(file => file.Path, file => file.DraftHash);
            Assert.True(model.PrepareRepeat(old), model.Error);
            Assert.Equal("ci", model.SelectedPipeline); Assert.Equal("local", model.SelectedProfile?.Name);
            Assert.False(model.CanRun);
            Assert.All(documents.Documents, file => Assert.Equal(hashes[file.Path], file.DraftHash));
            Assert.Equal("historical-result", await File.ReadAllTextAsync(journal));
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "password"], "${CURRENT_PASSWORD}");
            Assert.False(model.PrepareRepeat(old));
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(model.PrepareRepeat(old));
            Assert.Contains("CURRENT_PASSWORD", documents.Get(documents.ConfigurationPath).Draft);
            Assert.True(model.PrepareRepeat(old with { Pipeline = "removed", Profile = "removed" }));
            Assert.Null(model.SelectedPipeline); Assert.Null(model.SelectedProfile); Assert.False(model.CanCheck);
        });
    }

    [Fact]
    public async Task HistoryResultsUseSeparateDisplayAndReturnPreservesFiltersAndNextRun()
    {
        await WithRun(async (original, documents, root) =>
        {
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "environment"), Path.Combine(root, "policies"), operations: new OperationRegistry(Path.Combine(root, "operations")));
            try
            {
                Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
                shell.Run!.ExecutablePath = original.ExecutablePath;
                shell.Run.SelectedPipeline = "unit";
                var runId = Guid.NewGuid(); var runRoot = Path.Combine(documents.Project.RepositoryPath, "build", "v8-ci", runId.ToString()); Directory.CreateDirectory(runRoot);
                await File.WriteAllTextAsync(Path.Combine(runRoot, "run.json"), "{\"version\":1,\"lifecycle\":{\"phase\":\"terminal\"},\"terminal_exit\":\"success\",\"states\":{},\"artifacts\":{}}");
                await File.WriteAllTextAsync(Path.Combine(runRoot, "plan.json"), "{\"nodes\":[]}");
                await shell.History!.RefreshAsync(CancellationToken.None);
                var entry = Assert.Single(shell.History.Entries);
                shell.History.Search = runId.ToString()[..8]; shell.History.Selected = entry;
                Assert.True(await shell.OpenHistoryResultsAsync(entry, CancellationToken.None));
                Assert.Equal(0, shell.SelectedSection);
                Assert.NotSame(shell.Run, shell.RunDisplay);
                Assert.True(shell.RunDisplay!.IsHistoryMode);
                Assert.False(shell.RunDisplay.CanCheck);
                Assert.Equal(runId.ToString(), shell.RunDisplay.CurrentRun!.RunId);
                Assert.Equal("unit", shell.Run.SelectedPipeline);
                shell.ReturnToHistory();
                Assert.Equal(7, shell.SelectedSection); Assert.Same(entry, shell.History.Selected);
                Assert.Equal(runId.ToString()[..8], shell.History.Search);
                Assert.Same(shell.Run, shell.RunDisplay);
                Sta.Run(() =>
                {
                    var window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "projects.json"))) { ShowActivated = false };
                    try
                    {
                        window.Width = 1024; window.Height = 720; window.Show();
                        var deadline = DateTime.UtcNow.AddSeconds(5);
                        while (shell.History.IsBusy && DateTime.UtcNow < deadline)
                        {
                            var frame = new DispatcherFrame();
                            window.Dispatcher.BeginInvoke(() => frame.Continue = false, DispatcherPriority.ContextIdle);
                            Dispatcher.PushFrame(frame);
                        }
                        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                        var historyView = Descendants(window).OfType<HistoryView>().Single();
                        Assert.True(historyView.IsVisible); Assert.Same(shell.History, historyView.DataContext);
                        Assert.Single(Descendants(historyView).OfType<ListBox>(), list => System.Windows.Automation.AutomationProperties.GetName(list) == "История сборок").SelectedIndex = 0;
                        Assert.True(Assert.Single(Descendants(historyView).OfType<Button>(), button => Equals(button.Content, "Открыть результаты")).IsEnabled);
                        window.UpdateLayout();
                        var folderButton = Descendants(historyView).OfType<Button>().Single(button => Equals(button.Content, "Открыть папку"));
                        var navigationBounds = (FrameworkElement)window.FindName("NavigationTabs");
                        var folderBounds = folderButton.TransformToAncestor(navigationBounds).TransformBounds(new Rect(folderButton.RenderSize));
                        Assert.True(folderBounds.Bottom <= navigationBounds.ActualHeight, $"Кнопка папки ниже экрана: {folderBounds.Bottom} > {navigationBounds.ActualHeight}");
                        var historyList = Descendants(historyView).OfType<ListBox>().Single(list => System.Windows.Automation.AutomationProperties.GetName(list) == "История сборок");
                        DependencyObject? pageParent = VisualTreeHelper.GetParent(historyView);
                        while (pageParent is not null && pageParent is not ScrollViewer) pageParent = VisualTreeHelper.GetParent(pageParent);
                        Assert.Null(pageParent); // History owns its bounded list/detail scrolling.
                        if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                        {
                            Directory.CreateDirectory(output);
                            foreach (var size in new[] { new Size(1280, 900), new Size(1024, 720) })
                            {
                                window.Width = size.Width; window.Height = size.Height;
                                var content = (FrameworkElement)window.Content;
                                content.Measure(size); content.Arrange(new Rect(new Point(), size)); content.UpdateLayout();
                                var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                                using var stream = File.Create(Path.Combine(output, $"g10-history-{size.Width}.png")); encoder.Save(stream);
                            }
                            var previousContext = SynchronizationContext.Current;
                            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
                            var open = shell.OpenHistoryResultsAsync(shell.History.Selected!, CancellationToken.None);
                            while (!open.IsCompleted)
                            {
                                var frame = new DispatcherFrame();
                                window.Dispatcher.BeginInvoke(() => frame.Continue = false, DispatcherPriority.ContextIdle);
                                Dispatcher.PushFrame(frame);
                            }
                            Assert.True(open.GetAwaiter().GetResult());
                            SynchronizationContext.SetSynchronizationContext(previousContext);
                            var bindingFrame = new DispatcherFrame();
                            window.Dispatcher.BeginInvoke(() => bindingFrame.Continue = false, DispatcherPriority.ContextIdle);
                            Dispatcher.PushFrame(bindingFrame); window.UpdateLayout();
                            Assert.Equal(0, shell.SelectedSection);
                            var displayed = Descendants(window).OfType<RunView>().Single();
                            Assert.True(displayed.IsVisible, $"visibility={displayed.Visibility}, tab={((TabControl)window.FindName("NavigationTabs")).SelectedIndex}, context={ReferenceEquals(displayed.DataContext, shell.RunDisplay)}, section={shell.SelectedSection}");
                            foreach (var size in new[] { new Size(1280, 900), new Size(1024, 720) })
                            {
                                window.Width = size.Width; window.Height = size.Height;
                                var content = (FrameworkElement)window.Content;
                                content.Measure(size); content.Arrange(new Rect(new Point(), size)); content.UpdateLayout();
                                var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                                using var stream = File.Create(Path.Combine(output, $"g10-shell-results-{size.Width}.png")); encoder.Save(stream);
                            }
                        }
                    }
                    finally { window.Close(); }
                });
            }
            finally { shell.DisposeOperations(); }
        });
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("generated")]
    [InlineData("dockerfile")]
    [InlineData("script")]
    public async Task DockerContextIsSharedWithRunAndServersWithoutLegacyPage(string mode)
    {
        var custom = mode != "ready";
        await WithRun(async (_, documents, root) =>
        {
            await File.WriteAllTextAsync(Path.Combine(documents.Project.RepositoryPath, "v8project.yaml"), "format: EDT\nsource-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            await File.WriteAllTextAsync(documents.ConfigurationPath, (await File.ReadAllTextAsync(documents.ConfigurationPath)).Replace("executor: {type: local}", "executor: {type: docker, image: '${CI_IMAGE}'}", StringComparison.Ordinal));
            var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"), operations: new OperationRegistry(Path.Combine(root, "operations")));
            try
            {
                Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
                await shell.EnsureLegacyDockerAsync(CancellationToken.None);
                Assert.NotNull(shell.DockerSettings);
                shell.DockerSettings.Context = "desktop-linux";
                Assert.Equal("desktop-linux", shell.Run!.DockerContext);
                shell.Run.DockerContext = "another-context";
                Assert.Equal("another-context", shell.DockerSettings.Context);
                var dockerImage = new V8Ci.Gui.Docker.DockerImage("registry.gitflic.ru/project/rt-vt/onec-images/otus-jenkinsexample-edt-ci:8.5.1.1522_2026.1.2_dt",
                    "sha256:" + new string('a', 64), 3760981959, "another-context", "npipe:////./pipe/dockerDesktopLinuxEngine", "test-fingerprint");
                shell.DockerSettings.Images.Add(dockerImage); shell.DockerSettings.SelectedImage = dockerImage;
                if (custom)
                {
                    shell.DockerSettings.Mode = mode;
                    Assert.Equal(mode, shell.DockerSettings.Mode);
                    shell.DockerSettings.Build.Identity.Single(field => field.Key == "registry").Value = "registry.gitflic.ru/project/rt-vt/onec-images";
                    shell.DockerSettings.Build.Identity.Single(field => field.Key == "repository").Value = "otus-jenkinsexample-edt-ci";
                    shell.DockerSettings.Build.Identity.Single(field => field.Key == "tag").Value = "8.5.1.1522_2026.1.2_dt";
                    shell.DockerSettings.Build.Versions.Single(field => field.Key == "seed").Value = "server";
                    foreach (var field in shell.DockerSettings.Build.Inputs) field.Value = Path.Combine(root, "distributions", field.Key switch { "distributions.platform" => "setup.run", "distributions.edt" => "edt-2026.1.2.tar.gz", "distributions.runner" => "v8-runner", _ => "base.dt" });
                    if (mode == "generated") await shell.DockerSettings.GenerateAsync(CancellationToken.None);
                    else if (mode == "dockerfile")
                    {
                        var selectedRecipe = Path.Combine(root, "Dockerfile.external"); await File.WriteAllTextAsync(selectedRecipe, "FROM fixture\n");
                        var input = Path.Combine(root, "runtime.conf"); await File.WriteAllTextAsync(input, "fixture setting");
                        shell.DockerSettings.Build.RecipePaths[0].Value = selectedRecipe; shell.DockerSettings.Build.AddContextFile(input);
                        await shell.DockerSettings.LoadExistingRecipeAsync(CancellationToken.None);
                    }
                    Assert.Null(shell.DockerSettings.Error);
                    if (mode != "script") Assert.Contains(mode == "generated" ? "FROM " + DockerBuildSettings.DefaultBaseImage : "FROM fixture", shell.DockerSettings.DockerfilePreview);
                    Assert.Contains("registry.gitflic.ru/project/rt-vt/onec-images/otus-jenkinsexample-edt-ci", shell.DockerSettings.BuildReference);
                }
                Assert.True(shell.Documents!.IsDirty);
                foreach (var file in shell.Documents.Documents.Where(file => file.NeedsDiffApproval)) shell.Documents.ApproveRewrite(file.Path, file.DraftHash);
                Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(shell.Documents, new HashSet<string>(), CancellationToken.None)).Success);
                await Sta.RunAsync(async () =>
                {
                    var window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "projects.json"))) { ShowActivated = false };
                    try
                    {
                        shell.SelectedSection = 0; window.Show();
                        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle); window.UpdateLayout();
                        Assert.Empty(Descendants(window).OfType<DockerView>());
                        var runView = Assert.Single(Descendants(window).OfType<RunView>());
                        Assert.Empty(Descendants(runView).OfType<DockerOperationView>());
                        Assert.DoesNotContain(Descendants(runView).OfType<TextBox>(), field => System.Windows.Automation.AutomationProperties.GetName(field) == "Docker context для запуска");
                        var openDocker = Assert.Single(Descendants(runView).OfType<Button>(), button => Equals(button.Content, "Управление образом"));
                        Assert.True(openDocker.IsVisible);
                        openDocker.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); window.UpdateLayout();
                        Assert.Equal(ShellViewModel.ServersSection, shell.SelectedSection);
                        var servers = Assert.Single(Descendants(window).OfType<ServersView>(), item => item.IsVisible);
                        await servers.LocalCardObservation;
                        Assert.Equal("another-context", shell.DockerSettings.Context);
                        Assert.Equal("another-context", shell.Run.DockerContext);
                    }
                    finally { foreach (var file in shell.Documents!.Documents) file.Draft = file.OriginalText; window.Close(); }
                });
            }
            finally { shell.DisposeOperations(); }
        });
    }
    [Fact]
    public async Task RunImageLinkOpensServersAndPreservesProfileAndConnection()
    {
        await WithRun(async (_, documents, root) =>
        {
            var yaml = await File.ReadAllTextAsync(documents.ConfigurationPath);
            yaml = yaml.Replace("executor: {type: local}", "executor: {type: docker, image: 'registry.example/runtime:one'}");
            yaml = yaml.Replace("profiles:\n", "profiles:\n  server:\n    executor: {type: docker, image: 'registry.example/other:two'}\n");
            await File.WriteAllTextAsync(documents.ConfigurationPath, yaml);
            var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"), operations: new OperationRegistry(Path.Combine(root, "operations")));
            try
            {
                Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
                shell.Run!.DockerContext = "desktop-linux";
                Assert.Null(shell.DockerSettings);
                Sta.Run(() =>
                {
                    var window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "projects.json"))) { ShowActivated = false };
                    try
                    {
                        var rootContent=(FrameworkElement)window.Content;
                        rootContent.Measure(new Size(1366,900));rootContent.Arrange(new Rect(0,0,1366,900));
                        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle); window.UpdateLayout();
                        var runView = Descendants(rootContent).OfType<RunView>().Single();
                        Assert.Contains(Descendants(runView).OfType<TextBlock>(), block => block.Text.Contains("registry.example/runtime:one"));
                        var button = Descendants(runView).OfType<Button>().Single(item => Equals(item.Content, "Управление образом"));
                        var imageRow = Assert.IsType<WrapPanel>(button.Parent);
                        Assert.Equal(1,imageRow.Children.IndexOf(button));
                        Assert.Contains(imageRow.Children.OfType<TextBlock>(), text => text.Text.Contains("registry.example/runtime:one"));
                        if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                        {
                            Directory.CreateDirectory(output);
                            foreach (var size in new[] { new Size(1024, 720), new Size(1366, 900), new Size(2560,1440) })
                            {
                                window.Width = size.Width; window.Height = size.Height;
                                var content = (FrameworkElement)window.Content;
                                content.Measure(size); content.Arrange(new Rect(new Point(), size)); content.UpdateLayout();
                                var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                                using var stream = File.Create(Path.Combine(output, $"run-clean-{size.Width}.png")); encoder.Save(stream);
                            }
                        }
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); window.UpdateLayout();
                        Assert.Equal(ShellViewModel.ServersSection, shell.SelectedSection);
                        Assert.Null(shell.DockerSettings);
                        Assert.Equal("local",shell.Run.SelectedProfile?.Name);
                        Assert.Equal("desktop-linux", shell.Run!.DockerContext);
                        shell.OpenCurrentPcImages("server");
                        Assert.Equal("server",shell.Run.SelectedProfile?.Name);
                        Assert.Contains("registry.example/other:two",shell.Run.RunImageSummary);
                    }
                    finally { foreach (var file in shell.Documents!.Documents) file.Draft = file.OriginalText; window.Close(); }
                });
            }
            finally { shell.DisposeOperations(); }
        });
    }
    [Fact]
    public async Task EncodedSecretInLiveAllureLinkIsRejected()
    {
        await WithRun(async (original, documents, root) =>
        {
            original.EnvironmentSettings.Set("V8CI_TEST_ENV", EnvValueKind.SecretReference, "private-canary");
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new RunViewModel(documents, original.EnvironmentSettings, original.ExecutablePath,
                inheritedEnvironment: () => new Dictionary<string, string> { ["V8CI_TEST_REPORT_URL"] = "https://reports.example/private%2Dcanary" }, operations: registry);
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            Assert.NotNull(await model.StartAsync(CancellationToken.None));
            await model.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(model.AllureReport);
            Assert.Null(registry.Records.Last().AllureUrl);
        });
    }

    [Fact]
    public async Task SameProjectAdditionalRunKeepsIndependentSelectionAndCancellation()
    {
        await Sta.RunAsync(() => WithRun(async (fixture, documents, root) =>
        {
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "environment"), Path.Combine(root, "policies"), operations: new OperationRegistry(Path.Combine(root, "operations")));
            shell.ReviewPolicy = _ => Task.FromResult(PolicyReviewChoice.Accept);
            var uiThread = Environment.CurrentManagedThreadId;
            shell.ActiveBuilds.CollectionChanged += (_, _) => Assert.Equal(uiThread, Environment.CurrentManagedThreadId);
            try
            {
                Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
                shell.Run!.ExecutablePath = fixture.ExecutablePath;
                shell.EnvironmentSettings!.Set("V8CI_TEST_RUN_WAIT_CONTROL", EnvValueKind.Value, "1");
                shell.EnvironmentSettings.Set("V8CI_TEST_RUN_ROOT", EnvValueKind.Value, "__AUTO_RUN_ROOT__");
                Assert.True(await shell.SaveDocumentsAsync(CancellationToken.None), shell.Error);
                Assert.True(await shell.Run.CheckAsync(CancellationToken.None), shell.Run.Error);
                var first = Assert.IsType<CliInvocation>(await shell.Run.StartAsync(CancellationToken.None));
                var firstModel = shell.Run; var firstId = firstModel.ActiveOperationId;
                Assert.True(shell.PrepareAdditionalRun(), shell.Error);
                var secondModel = shell.Run!;
                Assert.NotSame(firstModel, secondModel);
                await shell.RefreshOperationsAsync(CancellationToken.None);
                Assert.Null(shell.SelectedOperationId);
                secondModel.SelectedPipeline = "unit";
                Assert.True(await secondModel.CheckAsync(CancellationToken.None), secondModel.Error);
                var second = Assert.IsType<CliInvocation>(await secondModel.StartAsync(CancellationToken.None));
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while ((!firstModel.HasCurrentRun || !secondModel.HasCurrentRun) && DateTime.UtcNow < deadline) await Task.Delay(25);
                Assert.NotNull(firstModel.CurrentRun); Assert.NotNull(secondModel.CurrentRun);
                Assert.NotEqual(firstModel.ResultRunId, secondModel.ResultRunId);
                Assert.Equal(2, shell.ActiveBuilds.Select(card => card.RunIdText).Distinct().Count());
                Assert.Equal(2, shell.ActiveBuildCount);
                Assert.False(shell.CanSave);
                await shell.SelectBuildAsync(shell.ActiveBuilds.Single(card => card.OperationId == firstId), CancellationToken.None);
                Assert.Same(firstModel, shell.RunDisplay);
                var other = Path.Combine(root, "other"); Directory.CreateDirectory(other);
                foreach (var name in new[] { "v8ci.yaml", "v8project.yaml" }) File.Copy(Path.Combine(documents.Project.RepositoryPath, name), Path.Combine(other, name));
                var otherProject = ProjectCatalog.Resolve(other);
                Assert.True(await shell.SelectProjectAsync(otherProject, CancellationToken.None));
                var otherRun = await StartShellRun(shell, fixture.ExecutablePath);
                var otherId = shell.Run!.ActiveOperationId;
                await shell.SelectBuildAsync(shell.ActiveBuilds.Single(card => card.OperationId == otherId), CancellationToken.None);
                Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
                Assert.Equal(firstId, shell.SelectedOperationId);
                Assert.Same(firstModel, shell.RunDisplay);
                await shell.RunDisplay!.CancelAsync(); await firstModel.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(130, await first.Completion);
                Assert.False(second.Completion.IsCompleted);
                Assert.Same(firstModel, shell.RunDisplay);
                await shell.SelectBuildAsync(shell.ActiveBuilds.Single(card => card.OperationId == secondModel.ActiveOperationId), CancellationToken.None);
                Assert.Same(secondModel, shell.RunDisplay);
            }
            finally { await shell.CancelOwnedAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(10)); shell.DisposeOperations(); }
        }));
    }

    [Fact]
    public async Task DeleteSelectedHistoryInvokesExactCliAndRefreshesSelection()
    {
        await WithRun(async (fixture, documents, root) =>
        {
            var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"), policyRoot: Path.Combine(root, "policies"), operations: new OperationRegistry(Path.Combine(root, "operations")));
            shell.ReviewPolicy = _ => Task.FromResult(PolicyReviewChoice.Accept);
            try
            {
                Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
                shell.Run!.ExecutablePath = fixture.ExecutablePath;
                shell.EnvironmentSettings!.Set("V8CI_TEST_EXACT_CLEAN", EnvValueKind.Value, "1");
                Assert.True(await shell.SaveDocumentsAsync(CancellationToken.None), shell.Error);
                var id = Guid.NewGuid(); var runRoot = Path.Combine(documents.Project.RepositoryPath, "build", "v8-ci", id.ToString()); Directory.CreateDirectory(runRoot);
                await File.WriteAllTextAsync(Path.Combine(runRoot, "run.json"), "{\"version\":1,\"lifecycle\":{\"phase\":\"terminal\"},\"terminal_exit\":\"success\",\"states\":{},\"artifacts\":{},\"cleanup\":{\"remaining\":[],\"removed\":[],\"retained\":false}}");
                await File.WriteAllTextAsync(Path.Combine(runRoot, "plan.json"), "{\"nodes\":[]}");
                await shell.History!.RefreshAsync(CancellationToken.None);
                shell.History.Selected = Assert.Single(shell.History.Entries);
                Assert.True(await shell.DeleteHistoryRunAsync(shell.History.Selected, CancellationToken.None), shell.Error);
                Assert.False(Directory.Exists(runRoot)); Assert.Null(shell.History.Selected); Assert.Empty(shell.History.Entries);
            }
            finally { shell.DisposeOperations(); }
        });
    }

    [Fact]
    public async Task ServerProfileResourcesUseExpandedHashedDatabaseIdentities()
    {
        await WithRun(async (fixture, documents, _) =>
        {
            var config = documents.Get(documents.ConfigurationPath);
            config.Draft = config.Draft.Replace("profiles:\n", "profiles:\n  server:\n    infobase:\n      type: server\n      server: ${SERVER}\n      dbms: {server: '${PG}'}\n      databases: {prepare: shared_prepare, yaxunit: shared_yaxunit, va: shared_va}\n", StringComparison.Ordinal);
            config.Draft = config.Draft.Replace("ci: [v8.prepare, v8.cleanup]", "ci: [v8.prepare, v8.test.yaxunit, v8.test.va, v8.cleanup]", StringComparison.Ordinal);
            var environment = new Dictionary<string, string> { ["SERVER"] = "private-host", ["PG"] = "private-dbms" };
            var snapshot = new CommandBuilder(fixture.ExecutablePath).Create(documents.Project, documents, new RunRequest(new("server", "ci", false)), environment);
            Assert.Contains("run-isolation|v1", snapshot.ResourceKeys);
            Assert.Equal(3, snapshot.ResourceKeys.Count(key => key.StartsWith("server-db|", StringComparison.Ordinal)));
            Assert.Equal(3, snapshot.ResourceKeys.Count(key => key.StartsWith("dbms-db|", StringComparison.Ordinal)));
            Assert.All(snapshot.ResourceKeys, key => { Assert.DoesNotContain("private", key); Assert.DoesNotContain("shared", key); });
            var repeated = new CommandBuilder(fixture.ExecutablePath).Create(documents.Project, documents, new RunRequest(new("server", "unit", false)), environment);
            Assert.Single(repeated.ResourceKeys, key => key.StartsWith("server-db|", StringComparison.Ordinal));
            Assert.All(repeated.ResourceKeys, key => Assert.Contains(key, snapshot.ResourceKeys));
            config.Draft = config.Draft.Replace("shared_prepare", "'${BASE_PREPARE}'", StringComparison.Ordinal);
            environment["BASE_PREPARE"] = "first_database";
            var first = new CommandBuilder(fixture.ExecutablePath).Create(documents.Project, documents, new RunRequest(new("server", "ci", false)), environment);
            environment["BASE_PREPARE"] = "second_database";
            var second = new CommandBuilder(fixture.ExecutablePath).Create(documents.Project, documents, new RunRequest(new("server", "ci", false)), environment);
            Assert.NotEqual(first.ResourceKeys, second.ResourceKeys);
        });
    }

    [Fact]
    public async Task ArtifactFoldersFollowSelectedPipelineOrderWithStageResultsTogether()
    {
        await WithRun((model, _, _) =>
        {
            var paths = new[] { "results/diagnostics/syntax/attempt-1/summary.json", "results/publications/report.publish/result.json",
                "results/tests/syntax/attempt-1/junit.xml", "results/tests/va/attempt-1/a.json", "results/tests/yaxunit/attempt-1/junit.xml",
                "prepared/prepared.dt", "steps/one/log.txt", "results/diagnostics/va/attempt-1/log.txt" };
            foreach (var reversed in new[] { false, true })
            {
                var ids = reversed ? new[] { "v8.prepare", "v8.test.va.1", "v8.test.yaxunit", "v8.syntax", "report.publish" }
                    : new[] { "v8.prepare", "v8.syntax", "v8.test.yaxunit", "v8.test.va.1", "report.publish" };
                var observation = new RunObservation("run", Path.GetTempPath(), "terminal", false, [],
                    ids.Select((id, index) => new PlannedStage(id, index, id, "")).ToArray())
                    { Artifacts = paths.Select(path => new ObservedArtifact(path, path, 0, "")).ToArray() };
                typeof(RunViewModel).GetProperty(nameof(RunViewModel.CurrentRun))!.SetValue(model, observation);
                var expected = reversed
                    ? new[] { "prepared", "results/tests/va", "results/diagnostics/va", "results/tests/yaxunit", "results/tests/syntax", "results/diagnostics/syntax", "results/publications/report.publish", "steps" }
                    : new[] { "prepared", "results/tests/syntax", "results/diagnostics/syntax", "results/tests/yaxunit", "results/tests/va", "results/diagnostics/va", "results/publications/report.publish", "steps" };
                Assert.Equal(expected, model.ResultArtifacts.Select(artifact => artifact.RelativePath));
            }
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArtifactsIdentifyVanessaGroupsAndKeepLegacyFilesSeparate(bool useRunnerDirectories)
    {
        await WithRun(async (model, _, root) =>
        {
            var plan = new[]
            {
                new PlannedStage("smoke", 0, "Vanessa · Продажи", "") { Kind = "v8.test.va", VaGroupIndex = 0, IncludeTags = ["Продажи"] },
                new PlannedStage("v8.test.va.procurement", 1, "Vanessa · Закупки", "") { Kind = "v8.test.va", VaGroupIndex = 1 },
                new PlannedStage("report.publish", 2, "Отчеты Allure", "")
            };
            var salesFolder = useRunnerDirectories ? "v8.test.va.1" : plan[0].Id;
            var purchasesFolder = useRunnerDirectories ? "v8.test.va.2" : plan[1].Id;
            var detailPath = $"results/tests/va/{salesFolder}/attempt-1/smoke-result.json";
            string[] paths = [detailPath,
                $"results/diagnostics/va/{salesFolder}/attempt-1/log.txt",
                $"results/tests/va/{purchasesFolder}/attempt-1/result.json",
                "results/tests/va/attempt-1/legacy.json", "results/publications/report.publish/report.html",
                "results/sonar/sonar.scan/result.json", "prepared/prepared.dt", "steps/one/log.txt"];
            var detail = Path.Combine(root, detailPath);
            Directory.CreateDirectory(Path.GetDirectoryName(detail)!);
            await File.WriteAllTextAsync(detail, """{"status":"failed","name":"Smoke test"}""");
            var observation = new RunObservation("run", root, "terminal", false,
                [new ObservedStage("smoke", "test-failed", [new StageAttempt(1, "test-failed", null)], null)], plan)
                { Artifacts = paths.Select(path => new ObservedArtifact(path, path, path == detailPath ? new FileInfo(detail).Length : 0, "")).ToArray() };
            typeof(RunViewModel).GetProperty(nameof(RunViewModel.CurrentRun))!.SetValue(model, observation);

            var sections = model.ResultArtifactSections;
            var sales = Assert.Single(sections, section => section.Name == "Vanessa · Продажи");
            Assert.Contains("Теги: Продажи", sales.Details);
            Assert.Equal(new[] { "Результаты", "Диагностика" }, sales.Folders.Select(folder => folder.Name));
            Assert.All(sales.Folders, folder => Assert.EndsWith("/" + salesFolder, folder.RelativePath));
            var purchases = Assert.Single(sections, section => section.Name == "Vanessa · Закупки");
            Assert.EndsWith("/" + purchasesFolder, Assert.Single(purchases.Folders).RelativePath);
            var legacy = Assert.Single(sections, section => section.Name == "Vanessa Automation · общие результаты");
            Assert.Equal(1, Assert.Single(legacy.Folders).FileCount);
            Assert.Contains(sections, section => section.Name == "Отчеты Allure");
            Assert.Contains(sections, section => section.Name == "SonarQube");
            Assert.Equal("Служебные файлы", sections[^1].Name);
            Assert.Equal(2, sections[^1].Folders.Count);
            Assert.Equal(new[] { "Smoke test" }, await model.ReadStageDetailAsync("smoke", "failed", default));
        });
    }

    [Fact]
    public async Task SyntaxDetailsUseResultRemarksWithoutReadingAnArtifact()
    {
        await WithRun(async (model, _, root) =>
        {
            const string remarks = "Справочник.Товары Пустой обработчик: \"ПриЗаписи\"\n";
            var stage = new ObservedStage("syntax", "test-failed",
                [new StageAttempt(2, "test-failed", null)], null)
                { Syntax = new SyntaxDiagnostics(1, 0, 1) { Remarks = remarks } };
            var plan = new PlannedStage("syntax", 0, "Синтаксис", "") { Kind = "v8.syntax" };
            typeof(RunViewModel).GetProperty(nameof(RunViewModel.CurrentRun))!.SetValue(model,
                new RunObservation("run", root, "terminal", false, [stage], [plan]));

            Assert.Equal(remarks, Assert.Single(await model.ReadStageDetailAsync("syntax", "errors", default)));
            typeof(RunViewModel).GetField("operationSecrets", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.SetValue(model, new[] { "ПриЗаписи" });
            Assert.Equal(remarks.Replace("ПриЗаписи", "[скрыто]"),
                Assert.Single(await model.ReadStageDetailAsync("syntax", "errors", default)));
        });
    }

    [Fact]
    public async Task ServiceArtifactsStayExpandedWhenResultsRefresh()
    {
        await WithRun((model, _, root) =>
        {
            Sta.Run(() =>
            {
                var observation = new RunObservation("run", root, "terminal", false, [], [])
                    { Artifacts = [new ObservedArtifact("log", "steps/one/log.txt", 1, "")] };
                typeof(RunViewModel).GetProperty(nameof(RunViewModel.CurrentRun))!.SetValue(model, observation);
                var view = new RunView { DataContext = model };
                void Layout()
                {
                    view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                    view.Measure(new System.Windows.Size(1000, 800));
                    view.Arrange(new System.Windows.Rect(0, 0, 1000, 800));
                    view.UpdateLayout();
                }
                static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject parent)
                {
                    for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
                    {
                        var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, index);
                        yield return child;
                        foreach (var descendant in Descendants(child)) yield return descendant;
                    }
                }
                System.Windows.Controls.Expander ServiceFiles() => Assert.Single(Descendants(view)
                    .OfType<System.Windows.Controls.Expander>(), item => item.Name == "ServiceArtifacts");

                Layout();
                Assert.Single(model.ResultArtifactSections);
                ((System.Windows.Controls.Expander)view.FindName("ResultDetails")).IsExpanded = true;
                ((System.Windows.Controls.Primitives.ToggleButton)view.FindName("ArtifactsToggle")).IsChecked = true;
                Layout();
                ServiceFiles().SetCurrentValue(System.Windows.Controls.Expander.IsExpandedProperty, true);
                Assert.True(model.ServiceArtifactsExpanded);

                typeof(RunViewModel).GetMethod("ResultChanged", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic)!.Invoke(model, null);
                Layout();
                Assert.True(ServiceFiles().IsExpanded);
            });
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ArtifactListShowsMainFoldersInsteadOfThousandsOfFiles()
    {
        await WithRun(async (model, documents, _) =>
        {
            var id = Guid.NewGuid();
            var runRoot = Path.Combine(documents.Project.RepositoryPath, "build", "v8-ci", id.ToString());
            var paths = Enumerable.Range(0, 1500).Select(index => $"results/tests/va/attempt-1/{index}-result.json")
                .Concat(["results/tests/yaxunit/attempt-1/report.xml", "results/diagnostics/va/attempt-1/testclient/log.txt", "results/publications/report.publish/report.html", "results/publications/report.publish/result.json"]).ToArray();
            foreach (var path in new[] { paths[0], paths[1500], paths[1501], paths[1502] })
            { var file = Path.Combine(runRoot, path); Directory.CreateDirectory(Path.GetDirectoryName(file)!); await File.WriteAllTextAsync(file, "{}"); }
            await File.WriteAllTextAsync(Path.Combine(runRoot, "run.json"), System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 2, lifecycle = new { phase = "terminal" }, terminal_exit = "success", states = new { },
                artifacts = paths.ToDictionary(path => path, path => new { relative_path = path, size = 2, sha256 = "" })
            }));
            await File.WriteAllTextAsync(Path.Combine(runRoot, "plan.json"), "{\"nodes\":[]}");
            var entry = Assert.Single(await new V8Ci.Gui.Runs.HistoryIndex().LoadAsync(documents.Project, CancellationToken.None));
            await model.ObserveHistoryAsync(entry, [], CancellationToken.None);
            Assert.Equal(4, model.ResultArtifacts.Count);
            Assert.All(model.ResultArtifacts, folder => Assert.True(folder.Available));
            Assert.All(model.ResultArtifacts, folder => Assert.Equal(Path.GetFullPath(Path.Combine(runRoot, folder.RelativePath)), model.GetArtifactFolder(folder)));
            Assert.Contains(model.ResultArtifacts, folder => folder.RelativePath == "results/tests/va");
            Assert.Equal(1500, model.ResultArtifacts.Single(folder => folder.RelativePath == "results/tests/va").FileCount);
        });
    }

    [Theory]
    [InlineData("terminal")]
    [InlineData("running")]
    public async Task RunSummaryShowsStartAndTotalDuration(string phase)
    {
        await WithRun(async (model, documents, _) =>
        {
            var started = DateTimeOffset.Now.AddMinutes(-5);
            var root = Path.Combine(documents.Project.RepositoryPath, "build", "v8-ci", Guid.NewGuid().ToString());
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 2, lifecycle = new { phase }, terminal_exit = phase == "terminal" ? "success" : null, states = new { },
                started_unix_ms = started.ToUnixTimeMilliseconds(), duration_ms = phase == "terminal" ? 90061000L : 0L
            }));
            await File.WriteAllTextAsync(Path.Combine(root, "plan.json"), "{\"nodes\":[]}");
            var entry = Assert.Single(await new V8Ci.Gui.Runs.HistoryIndex().LoadAsync(documents.Project, CancellationToken.None));
            await model.ObserveHistoryAsync(entry with { GitBranchName = "feature/build-source" }, [], CancellationToken.None);
            Assert.Equal("Ветка: feature/build-source", model.ResultBranchLabel);
            Assert.Equal("Начало: " + started.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss"), model.ResultStartedLabel);
            var duration = model.ResultDurationLabel;
            if (phase == "terminal") Assert.Equal("Длительность: 25:01:01", duration);
            else Assert.StartsWith("Длительность: 00:05:", duration);
            Sta.Run(() =>
            {
                var view = new RunView { DataContext = model };
                view.Measure(new Size(1024, 1500)); view.Arrange(new Rect(0, 0, 1024, 1500)); view.UpdateLayout();
                Assert.Contains(Descendants(view).OfType<TextBlock>(), text => text.Text == model.ResultStartedLabel);
                Assert.Contains(Descendants(view).OfType<TextBlock>(), text => text.Text == model.ResultDuration);
                Assert.Contains(Descendants(view).OfType<TextBlock>(), text => text.Text == "Ветка: feature/build-source");
            });
        });
    }

    [Theory]
    [InlineData(0, 0, false, "")]
    [InlineData(1, 0, false, "Очистка завершена · удалено: 1")]
    [InlineData(0, 1, false, "Очистка не завершена · осталось: 1")]
    [InlineData(0, 0, true, "Ресурсы сохранены")]
    public async Task SummaryOmitsEmptyDetailsButKeepsCleanupWarnings(int removed, int remaining, bool retained, string expected)
    {
        await WithRun(async (model, documents, _) =>
        {
            var root = Path.Combine(documents.Project.RepositoryPath, "build", "v8-ci", Guid.NewGuid().ToString());
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 2, lifecycle = new { phase = "terminal" }, terminal_exit = "success", states = new { },
                cleanup = new { removed = Enumerable.Range(0, removed).Select(i => $"removed-{i}").ToArray(),
                    remaining = Enumerable.Range(0, remaining).Select(i => $"remaining-{i}").ToArray(), retained }
            }));
            await File.WriteAllTextAsync(Path.Combine(root, "plan.json"), "{\"nodes\":[]}");
            var entry = Assert.Single(await new V8Ci.Gui.Runs.HistoryIndex().LoadAsync(documents.Project, CancellationToken.None));
            await model.ObserveHistoryAsync(entry, [], CancellationToken.None);
            Assert.Equal(expected, model.ResultCleanup);
            Assert.Empty(model.ResultTestCounts);
            Assert.False(model.ShowAllureControl);
            Assert.Empty(new V8Ci.Gui.Runs.StageNode("prepare", null, "Подготовка", "succeeded", 1, 10).AttemptText);
            Assert.Equal("Попытка 2", new V8Ci.Gui.Runs.StageNode("prepare", null, "Подготовка", "running", 2, 10).AttemptText);
        });
    }

    [Fact]
    public async Task ActualAllurePublicationSurvivesRestartInGuiHistory()
    {
        await WithRun(async (original, documents, root) =>
        {
            var runRoot = Path.Combine(documents.Project.RepositoryPath, "build", "v8-ci", Guid.NewGuid().ToString());
            var registryPath = Path.Combine(root, "operations");
            using (var registry = new OperationRegistry(registryPath))
            using (var model = new RunViewModel(documents, original.EnvironmentSettings, original.ExecutablePath,
                inheritedEnvironment: () => new Dictionary<string, string> { ["V8CI_TEST_RUN_ROOT"] = @"\\?\" + runRoot, ["V8CI_TEST_REPORT_URL"] = "https://reports.example/run/1" }, operations: registry))
            {
                Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
                Assert.NotNull(await model.StartAsync(CancellationToken.None));
                await model.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal("https://reports.example/run/1", model.AllureReport!.AbsoluteUri);
                Assert.Equal("https://reports.example/run/1", registry.Records.Last().AllureUrl);
                var record = registry.Records.Last();
                await File.WriteAllTextAsync(Path.Combine(runRoot, "artifact.json"), "{}");
                await File.WriteAllTextAsync(Path.Combine(runRoot, "run.json"), """
                    {"version":2,"lifecycle":{"phase":"terminal"},"terminal_exit":"test","states":{},
                     "artifacts":{"report":{"relative_path":"artifact.json","size":2,"sha256":""}},
                     "errors":[{"step":"v8.test.va","code":"failed","message":"failed check"}],
                     "cleanup":{"removed":[],"remaining":[],"retained":false}}
                    """);
                using var result = new RunViewModel(documents, original.EnvironmentSettings, original.ExecutablePath);
                var resultEntry = Assert.Single(await new V8Ci.Gui.Runs.HistoryIndex(registry).LoadAsync(documents.Project, CancellationToken.None));
                await result.ObserveHistoryAsync(resultEntry, [], CancellationToken.None);
                Assert.Equal("", result.ResultTestCounts);
                Assert.Equal("", result.ResultCleanup);
                Assert.Equal(runRoot, result.GetArtifactFolder(Assert.Single(result.ResultArtifacts)));
                File.Delete(Path.Combine(runRoot, "artifact.json"));
                Assert.Null(result.GetArtifactFolder(Assert.Single(result.ResultArtifacts)));
                Sta.Run(() =>
                {
                    var view = new RunView { DataContext = result };
                    var window = new Window { Content = view, Width = 1280, Height = 900 };
                    window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                    window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                    window.Background = (Brush)window.FindResource("BackgroundBrush"); window.Foreground = (Brush)window.FindResource("TextBrush");
                    window.FontFamily = new FontFamily("Segoe UI"); window.FontSize = 14;
                    try
                    {
                        window.Show(); view.Measure(new Size(1280, 900)); view.Arrange(new Rect(0, 0, 1280, 900)); view.UpdateLayout();
                        var details = Assert.IsType<Expander>(view.FindName("ResultDetails"));
                        Assert.False(details.IsExpanded);
                        details.IsExpanded = true;
                        view.UpdateLayout();
                        Assert.Contains(Descendants(view).OfType<Button>(), button => Equals(button.Content, "Отчёт Allure ↗") && button.IsVisible && button.IsEnabled);
                        Assert.DoesNotContain(Descendants(view).OfType<TextBlock>(), block => block.Text == "failed check");
                        Assert.Contains(result.ResultIssues, issue => issue.Message == "failed check");
                        Assert.DoesNotContain(Descendants(view).OfType<Button>(), button => Equals(button.Content, "Запустить CI") && button.IsVisible);
                        if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                        {
                            Directory.CreateDirectory(output);
                            var surface = new Border { Background = window.Background, Child = null };
                            surface.Measure(new Size(1280, 900)); surface.Arrange(new Rect(0, 0, 1280, 900));
                            var bitmap = new RenderTargetBitmap(1280, 900, 96, 96, PixelFormats.Pbgra32); bitmap.Render(surface); bitmap.Render(view);
                            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                            using var stream = File.Create(Path.Combine(output, "g10-results-1280.png")); encoder.Save(stream);
                        }
                    }
                    finally { window.Close(); }
                });
            }
            using var restarted = new OperationRegistry(registryPath);
            var entry = Assert.Single(await new V8Ci.Gui.Runs.HistoryIndex(restarted).LoadAsync(documents.Project, CancellationToken.None));
            Assert.Equal("https://reports.example/run/1", entry.AllureUrl);
            Assert.Null(new V8Ci.Gui.Runs.ResultLinks().ResolveAllure("https://reports.example/[скрыто]"));
        });
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealCliHistoryAndRepeatCreateDistinctRunsWithCurrentSettings()
    {
        var cli = Environment.GetEnvironmentVariable("V8CI_GUI_COMPANION_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_COMPANION_ACCEPTANCE to the real CLI.");
        var runnerSource = Environment.GetEnvironmentVariable("V8CI_GUI_RUNNER_FIXTURE") ?? throw new InvalidOperationException("Set V8CI_GUI_RUNNER_FIXTURE to the test runner.");
        await WithRun(async (original, documents, root) =>
        {
            var runner = Path.Combine(root, "test-runner.exe"); File.Copy(runnerSource, runner);
            await File.WriteAllTextAsync(Path.ChangeExtension(runner, ".release"), "release");
            await File.WriteAllTextAsync(Path.Combine(documents.Project.RepositoryPath, "seed.1CD"), "test-only seed");
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "seed"], "seed.1CD");
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
            environment["V8_CI_RUNNER"] = runner;
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new RunViewModel(documents, original.EnvironmentSettings, cli, inheritedEnvironment: () => environment, operations: registry);
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            var first = await model.StartAsync(CancellationToken.None); Assert.NotNull(first);
            await model.Observation!.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(await first.Completion == 0, string.Join("\n", model.Log.Select(line => line.Text)));
            Assert.NotNull(model.CurrentRun);
            Assert.NotNull(registry.Records.Last().RunRoot);
            var entry = Assert.Single(await new V8Ci.Gui.Runs.HistoryIndex(registry).LoadAsync(documents.Project, CancellationToken.None));
            Assert.Equal("terminal", entry.Observation.State); Assert.Equal("success", entry.Observation.TerminalExit);
            Assert.Equal("ci", entry.Pipeline); Assert.Equal("local", entry.Profile);
            var originalJournal = await File.ReadAllBytesAsync(Path.Combine(entry.RunRoot, "run.json"));
            await File.AppendAllTextAsync(documents.ConfigurationPath, "# current repeat config\n");
            var reloaded = await DocumentSet.LoadAsync(documents.Project, CancellationToken.None);
            var reloadedEnvironment = await EnvironmentWorkspace.LoadAsync(reloaded, Path.Combine(root, "environment"), CancellationToken.None);
            await PolicyWorkspace.LoadAsync(reloaded, reloadedEnvironment, Path.Combine(root, "policies"), CancellationToken.None);
            model.SetWorkspace(reloaded, reloadedEnvironment);
            Assert.True(model.PrepareRepeat(entry), model.Error);
            Assert.True(model.CanCheck, model.Prerequisite + "\n" + string.Join("\n", reloaded.Documents.Where(file => file.IsDirty || !file.CanSave).Select(file => file.Path + ": " + file.IsDirty)));
            Assert.True(await model.CheckAsync(CancellationToken.None), model.Error);
            var second = await model.StartAsync(CancellationToken.None); Assert.NotNull(second);
            await model.Observation!.WaitAsync(TimeSpan.FromSeconds(30)); Assert.Equal(0, await second.Completion);
            var history = await new V8Ci.Gui.Runs.HistoryIndex(registry).LoadAsync(documents.Project, CancellationToken.None);
            Assert.Equal(2, history.Count); Assert.Equal(2, history.Select(item => item.RunId).Distinct().Count());
            Assert.Equal(originalJournal, await File.ReadAllBytesAsync(Path.Combine(entry.RunRoot, "run.json")));
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Category", "Workstation")]
    public async Task RealSubsetSurvivesRegistryRestartRepeatCheckAndOrdinaryCleanup(bool docker, bool realDockerFile)
    {
        var cli = Environment.GetEnvironmentVariable("V8CI_GUI_COMPANION_ACCEPTANCE") ?? throw new InvalidOperationException("Set real CLI.");
        var runnerSource = Environment.GetEnvironmentVariable("V8CI_GUI_RUNNER_FIXTURE") ?? throw new InvalidOperationException("Set fixture runner.");
        var dockerSource = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_FIXTURE") ?? throw new InvalidOperationException("Set fixture Docker.");
        await WithRun(async (original, documents, root) =>
        {
            var runner = Path.Combine(root, "fixture-runner.exe"); File.Copy(runnerSource, runner);
            var dockerPath = realDockerFile
                ? Environment.GetEnvironmentVariable("V8CI_GUI_REAL_DOCKER") ?? throw new InvalidOperationException("Set real Docker CLI.")
                : Path.Combine(root, "docker.exe");
            if (!realDockerFile) File.Copy(dockerSource, dockerPath);
            var registryRoot = Path.Combine(root, "resources"); Directory.CreateDirectory(registryRoot);
            var project = documents.Project.RepositoryPath;
            await File.WriteAllTextAsync(Path.Combine(project, "seed.1CD"), "isolated payload");
            var yaml = docker && !realDockerFile ? """
                version: 2
                default_profile: local
                default_pipeline: ci
                project: v8project.yaml
                infobase:
                  type: server
                  seed: image:/seed/base.dt
                  server: cluster.example
                  user: Admin
                  dbms: {kind: postgresql, server: db.example, user: postgres, password: '${PG_PASSWORD}'}
                  databases: {prepare: ci_prepare, yaxunit: ci_yaxunit, va: ci_va}
                profiles:
                  local:
                    executor: {type: docker, image: fake-image}
                pipelines: {ci: [v8.prepare, v8.cleanup]}
                """ : "version: 2\ndefault_profile: local\ndefault_pipeline: ci\nproject: v8project.yaml\ninfobase: {type: file, seed: seed.1CD}\nprofiles: {local: {executor: {type: local}}}\npipelines: {ci: [v8.prepare, v8.cleanup]}\n";
            if (docker && !realDockerFile) yaml = yaml.Replace("databases: {prepare: ci_prepare, yaxunit: ci_yaxunit, va: ci_va}",
                "databases: {prepare: ci_prepare, yaxunit: ci_yaxunit, va: ci_va}\n  locks: {mode: local, root: '" + registryRoot.Replace('\\', '/') + "', timeout: 1s}");
            if (realDockerFile)
            {
                var image = Environment.GetEnvironmentVariable("V8CI_GUI_REAL_DOCKER_IMAGE") ?? throw new InvalidOperationException("Set pinned test image.");
                var linuxRunner = Environment.GetEnvironmentVariable("V8CI_GUI_LINUX_RUNNER_FIXTURE") ?? throw new InvalidOperationException("Set Linux fixture runner.");
                yaml = yaml.Replace("executor: {type: local}", "executor: {type: docker, image: '" + image + "', mounts: [{source: '" + linuxRunner.Replace('\\', '/') + "', target: /usr/local/bin/v8-runner, read_only: true}]}");
            }
            documents.SetDraft(documents.ConfigurationPath, yaml);
            var policy = documents.HostPolicy!;
            policy.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var values = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(pair => (string)pair.Key, pair => (string)pair.Value!, StringComparer.OrdinalIgnoreCase);
            values["V8_CI_RUNNER"] = runner; values["V8_CI_DOCKER"] = dockerPath;
            values["V8_CI_RAC"] = "rac"; values["V8_CI_DESIGNER"] = "1cv8"; values["PG_PASSWORD"] = "isolated-fixture-password";
            ReadinessService Checker() => new(docker ? new DockerRuntime(dockerPath) : null);
            var operationsPath = Path.Combine(root, "restart-operations");
            HistoryEntry originalEntry;
            using (var registry = new OperationRegistry(operationsPath))
            using (var first = new RunViewModel(documents, original.EnvironmentSettings, cli, Checker(), inheritedEnvironment: () => values, operations: registry))
            {
                first.IsPartialPipeline = true;
                Assert.True(await first.ShowPlanAsync(CancellationToken.None, true), first.Error + "\n" + string.Join("\n", first.Log.Select(line => line.Text)));
                first.StageSelection!.SetChecked("v8.cleanup", false);
                Assert.True(await first.CheckAsync(CancellationToken.None), first.Error);
                var invocation = await first.StartAsync(CancellationToken.None); Assert.NotNull(invocation);
                try { await first.Observation!.WaitAsync(TimeSpan.FromSeconds(realDockerFile ? 180 : 40)); }
                catch { await first.CancelAsync(); await invocation.Completion.WaitAsync(TimeSpan.FromSeconds(60)); throw; }
                Assert.True(await invocation.Completion == 0, string.Join("\n", first.Log.Select(line => line.Text)) + "\n" + string.Join("\n", Directory.EnumerateFiles(project, "*.log", SearchOption.AllDirectories).Select(path => File.ReadAllText(path)).Select(text => text.Length > 8000 ? text[^8000..] : text)));
                originalEntry = Assert.Single(await new HistoryIndex(registry).LoadAsync(documents.Project, CancellationToken.None));
                Assert.Equal(new[] { "v8.prepare" }, originalEntry.Observation.Selection!.Ids);
            }
            // New registry/model and on-disk history: no state from the original UI survives.
            using var restartedRegistry = new OperationRegistry(operationsPath);
            var history = Assert.Single(await new HistoryIndex(restartedRegistry).LoadAsync(documents.Project, CancellationToken.None));
            Assert.Equal(originalEntry.RunId, history.RunId);
            var planBytes = await File.ReadAllBytesAsync(Path.Combine(history.RunRoot, "plan.json"));
            using var repeated = new RunViewModel(documents, original.EnvironmentSettings, cli, Checker(), inheritedEnvironment: () => values, operations: restartedRegistry);
            Assert.True(await repeated.PrepareRepeatAsync(history, CancellationToken.None), repeated.Error);
            Assert.True(repeated.IsPartialPipeline);
            Assert.Equal(new[] { "v8.prepare" }, repeated.StageSelection!.SelectedIds);
            Assert.False(repeated.CanRun);
            Assert.True(await repeated.CheckAsync(CancellationToken.None), repeated.Error);
            var info = await ManagedCleanupInfo.LoadAsync(history.RunId, "local", history.RunRoot, CancellationToken.None, true);
            Assert.NotEmpty(info.Resources);
            Assert.Equal(docker, info.Request.Docker is not null);
            var payloadPath = Path.Combine(history.RunRoot, docker && !realDockerFile ? "prepared/prepared.dt" : "prepared/1Cv8.1CD");
            Assert.True(File.Exists(payloadPath));
            var service = new ManagedCleanupService(restartedRegistry);
            var cleanup = new ManagedCleanupViewModel(info, service, (request, _) => Task.FromResult(new CommandBuilder(cli).Create(documents.Project, documents, request, values, [])));
            await cleanup.ExecuteAsync(CancellationToken.None);
            Assert.Null(cleanup.Error);
            Assert.Equal("Очистка завершена", cleanup.Status);
            Assert.Equal(0, cleanup.Result!.Remaining);
            Assert.Equal(planBytes, await File.ReadAllBytesAsync(Path.Combine(history.RunRoot, "plan.json")));
            using var cleaned = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(history.RunRoot, "run.json")));
            Assert.False(File.Exists(payloadPath));
            if (docker && !realDockerFile) Assert.True(cleaned.RootElement.GetProperty("server_resources").GetProperty("released").GetBoolean());
            await cleanup.ExecuteAsync(CancellationToken.None);
            Assert.Null(cleanup.Error);
        });
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index); yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    [Fact]
    public async Task SwitchingProfileRequiresItsOwnPolicyAndRejectsMissingLockRoot()
    {
        await WithRun(async (model, documents, root) =>
        {
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "remote", "executor", "type"], "local");
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "remote", "infobase", "type"], "server");
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "remote", "infobase", "locks", "mode"], "shared");
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "remote", "infobase", "locks", "root"], "missing-locks");
            foreach (var document in documents.Documents.Where(document => document.NeedsDiffApproval))
                documents.ApproveRewrite(document.Path, document.DraftHash);
            var saver = new SaveCoordinator(Path.Combine(root, "backups"));
            var saved = await saver.SaveAsync(documents, new HashSet<string>(), CancellationToken.None);
            Assert.True(saved.Success, string.Join("\n", saved.Diagnostics));
            Assert.True(documents.HostPolicy!.IsTrusted);
            model.SelectedProfile = model.Profiles.Single(choice => choice.Name == "remote");
            Assert.True(model.NeedsPolicyReview);
            Assert.False(model.CanCheck);
            await documents.HostPolicy.RefreshSavedAsync(CancellationToken.None);
            Assert.False(documents.HostPolicy.IsTrusted);
            await documents.HostPolicy.RefreshAsync(CancellationToken.None);
            Assert.Null(documents.HostPolicy.Preview);
            Assert.Contains("profiles.remote.infobase.locks.root", documents.HostPolicy.Diagnostic);
            model.SelectedProfile = model.Profiles.Single(choice => choice.Name == "local");
            await documents.HostPolicy.RefreshAsync(CancellationToken.None);
            Assert.True(documents.HostPolicy.IsTrusted);
            Directory.CreateDirectory(Path.Combine(documents.Project.RepositoryPath, "missing-locks"));
            model.SelectedProfile = model.Profiles.Single(choice => choice.Name == "remote");
            Assert.True((await saver.SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(documents.HostPolicy.IsTrusted);
            Assert.Contains(Path.Combine(documents.Project.RepositoryPath, "missing-locks"), documents.HostPolicy.Preview!.SharedLockRoots);
            model.SelectedProfile = model.Profiles.Single(choice => choice.Name == "local");
            await documents.HostPolicy.RefreshAsync(CancellationToken.None);
            Assert.False(documents.HostPolicy.IsTrusted);
        });
    }

    private static async Task WithRun(Func<RunViewModel, DocumentSet, string, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-run-view-" + Guid.NewGuid());
        var project = Path.Combine(root, "project"); Directory.CreateDirectory(project);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(project, "v8ci.yaml"), "version: 2\ndefault_pipeline: ci\ndefault_profile: local\ninfobase: {type: file}\nprofiles:\n  local:\n    executor: {type: local}\npipelines: {ci: [v8.prepare, v8.cleanup], unit: [v8.prepare, v8.cleanup]}\n");
            await File.WriteAllTextAsync(Path.Combine(project, "v8project.yaml"), "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase: {connection: File=placeholder}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(project), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "environment"), CancellationToken.None);
            var policy = await PolicyWorkspace.LoadAsync(documents, environment, Path.Combine(root, "policies"), CancellationToken.None);
            policy.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            using var model = new RunViewModel(documents, environment, Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"));
            await action(model, documents, root);
        }
        finally { Directory.Delete(root, true); }
    }
}
