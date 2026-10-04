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
