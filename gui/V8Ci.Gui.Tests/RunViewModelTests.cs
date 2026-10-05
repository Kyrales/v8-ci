using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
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
        await WithRun(async (fixture, documents, root) =>
        {
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "environment"), Path.Combine(root, "policies"));
            shell.ReviewPolicy = _ => Task.FromResult(PolicyReviewChoice.Accept);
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
        });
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
            await model.RunLog.ReadNextPageAsync(CancellationToken.None);
            await model.RefreshRunAsync(CancellationToken.None);
            Assert.Same(retainedCard, Assert.Single(model.Stages));
            Assert.Equal(1, Assert.Single(model.Stages).Attempt);
            Assert.InRange(Assert.Single(model.Stages).DurationMs!.Value, 4000, 20000);
            Assert.False(model.RunParametersExpanded);
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "environment"), Path.Combine(root, "policies"));
            Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
            Sta.Run(() =>
            {
                var window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "projects.json"))) { Width = 1280, Height = 900 };
                try
                {
                    window.Show(); window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    var view = Descendants(window).OfType<RunView>().Single(); view.DataContext = model;
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    var cards = (ListBox)view.FindName("StageCards");
                    Assert.Single(cards.Items.Cast<object>());
                    cards.SelectedIndex = 0;
                    Assert.Equal("v8.prepare", model.RunLog.SelectedStageId);
                    var item = (ListBoxItem)cards.ItemContainerGenerator.ContainerFromIndex(0);
                    var dependencies = Descendants(item).OfType<Expander>().Single();
                    Assert.Equal(Visibility.Visible, dependencies.Visibility);
                    dependencies.IsExpanded = true;
                    var refresh = model.RefreshRunAsync(CancellationToken.None);
                    if (!refresh.IsCompleted)
                    {
                        var frame = new DispatcherFrame();
                        _ = refresh.ContinueWith(_ => window.Dispatcher.BeginInvoke(() => frame.Continue = false));
                        Dispatcher.PushFrame(frame);
                    }
                    refresh.GetAwaiter().GetResult();
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    Assert.Equal(0, cards.SelectedIndex);
                    Assert.Same(item, cards.ItemContainerGenerator.ContainerFromIndex(0));
                    Assert.True(dependencies.IsExpanded);
                    var log = (ListBox)view.FindName("StageLogList");
                    Assert.Equal(2, log.Items.Count);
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
                            using var stream = File.Create(Path.Combine(output, $"g8-run-{size.Width}.png")); encoder.Save(stream);
                            DependencyObject? ancestor = view;
                            while (ancestor is not null && ancestor is not ScrollViewer) ancestor = VisualTreeHelper.GetParent(ancestor);
                            var scroll = Assert.IsType<ScrollViewer>(ancestor);
                            scroll.ScrollToVerticalOffset(400); content.UpdateLayout();
                            var logBitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32); logBitmap.Render(content);
                            var logEncoder = new PngBitmapEncoder(); logEncoder.Frames.Add(BitmapFrame.Create(logBitmap));
                            using var logStream = File.Create(Path.Combine(output, $"g8-log-{size.Width}.png")); logEncoder.Save(logStream);
                            scroll.ScrollToTop(); content.UpdateLayout();
                        }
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
    public async Task RunStartedLoadsStageGraphAndKeepsRunStateAfterInvocationExit()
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
            Assert.Equal("running", Assert.Single(model.Stages).State);
            Assert.Contains("В работе", model.RunStatus);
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
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(root, "backups")), Path.Combine(root, "environment"), Path.Combine(root, "policies"));
            Assert.True(await shell.SelectProjectAsync(documents.Project, CancellationToken.None));
            shell.Run!.ExecutablePath = model.ExecutablePath;
            Assert.True(await shell.Run.CheckAsync(CancellationToken.None), shell.Run.Error);
            Sta.Run(() =>
            {
                var window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root, "projects.json")));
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

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index); yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static async Task WithRun(Func<RunViewModel, DocumentSet, string, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-run-view-" + Guid.NewGuid());
        var project = Path.Combine(root, "project"); Directory.CreateDirectory(project);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(project, "v8ci.yaml"), "version: 2\ndefault_pipeline: ci\ndefault_profile: local\ninfobase: {type: file}\nprofiles:\n  local:\n    executor: {type: local}\npipelines: {ci: [v8.prepare, v8.cleanup], unit: [v8.prepare, v8.cleanup]}\n");
            await File.WriteAllTextAsync(Path.Combine(project, "v8project.yaml"), "workPath: build\ninfobase: {connection: File=placeholder}\n");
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
