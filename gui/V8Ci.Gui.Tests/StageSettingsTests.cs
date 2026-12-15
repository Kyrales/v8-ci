using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class StageSettingsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("v8ci-stage-settings-").FullName;
    public void Dispose() => Directory.Delete(root, true);
    private const string Pipeline = """
        version: 2
        project: ci/config.yaml
        profiles: {server: {infobase: {type: server}}}
        pipelines:
          ci:
            steps:
              - {id: prep, step: v8.prepare}
              - {id: syntax, step: v8.syntax, needs: [prep]}
              - {id: unit, step: v8.test.yaxunit, needs: [prep]}
              - {id: stream, step: v8.test.va, block: va, needs: [unit]}
              - {id: sonar, step: sonar.scan}
              - {id: report, step: report.publish, timeout: 5m}
              - {id: cf, step: v8.make.cf}
              - {id: publish, step: release.publish}
              - {id: notify, step: notify.send}
              - {id: script, step: exec, command: tool.exe}
              - {id: cleanup, step: v8.cleanup}
        """;
    private const string Runner = """
        # Настройки сборки
        format: DESIGNER
        tests:
          execution_timeout_seconds: 42
          va:
            params_path: params.json
            timeouts:
              run_ms: 4500  # зарезервировано
              total_ms: 123000
        tools: {va: {epf_path: tools/test.epf}}
        """;
    private const string Report = """
        report:
          publish:
            allure:
              service_url: ${STAGE_TEST_SERVICE}
              project_id: ${STAGE_TEST_ID}
              request_timeout: 2m # сохранить единицы
              locks: {root: locks}
        """;

    private async Task<DocumentSet> Load(string extra = "", string? local = null)
    {
        Directory.CreateDirectory(Path.Combine(root, "ci"));
        File.WriteAllText(Path.Combine(root, "ci/config.yaml"), Runner);
        File.WriteAllText(Path.Combine(root, "ci/params.json"), "{}");
        if (local != null) File.WriteAllText(Path.Combine(root, "ci/v8project.local.yaml"), local);
        File.WriteAllText(Path.Combine(root, "v8ci.yaml"), Pipeline + "\n" + extra);
        return await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
    }

    [Fact]
    public async Task RunnerUsesEffectiveFileAndOnlyOverridesARealLimit()
    {
        var documents = await Load(local: "tests: {va: {timeouts: {total_ms: 90000}}}");
        var draft = new StageSettingsDraft(documents, null, "v8.test.va");
        Assert.Equal(["tests.va.params_path", "tests.va.fail_fast", "tests.va.timeouts.total_ms", "tools.va.epf_path"],
            draft.Fields.Select(f => f.Key));
        var timeout = draft.Fields.Single(f => f.Input == StageInput.Milliseconds);
        Assert.Equal("v8project.local.yaml", Path.GetFileName(timeout.Path));
        Assert.Equal("90000", timeout.Text);
        Assert.Contains("123000", timeout.Hint);
        draft.Save();
        Assert.False(documents.IsDirty);
        draft.Fields.Single(f => f.Input == StageInput.Flag).Text = "true";
        timeout.Text = "0";
        Assert.Throws<InvalidOperationException>(draft.Save);
        Assert.False(documents.IsDirty);
        timeout.Text = "81000";
        draft.Save();
        Assert.Equal("tests: {va: {timeouts: {total_ms: 81000}}}", documents.Get(timeout.Path).Draft);
        var primary = documents.Get("ci/config.yaml");
        Assert.Contains("    fail_fast: true", primary.Draft);
        Assert.Contains("run_ms: 4500  # зарезервировано", primary.Draft);
        Assert.Equal(Runner, File.ReadAllText(primary.Path));
        Assert.False(documents.Get("v8ci.yaml").IsDirty);
        var unit = new StageSettingsDraft(documents, null, "v8.test.yaxunit");
        var limit = Assert.Single(unit.Fields);
        Assert.Contains("42000", limit.Hint);
        limit.Text = "12000";
        unit.Save();
        Assert.Contains("total_ms: 12000", primary.Draft);
        Assert.True(primary.IsSyntaxValid);
        var reset = new StageSettingsDraft(documents, null, "v8.test.va");
        reset.Fields.Single(f => f.Input == StageInput.Milliseconds).Text = "";
        reset.Save();
        Assert.Equal("123000", new StageSettingsDraft(documents, null, "v8.test.va").Fields.Single(f => f.Input == StageInput.Milliseconds).Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BindingKeepsReferencesAndChangesEnvironmentOnlyAfterSave(bool plain)
    {
        var documents = await Load(Report);
        if (plain) File.WriteAllText(Path.Combine(root, ".env"), "STAGE_TEST_ID=11\n");
        var environment = await EnvironmentWorkspace.LoadAsync(documents, root, CancellationToken.None);
        var draft = new StageSettingsDraft(documents, environment, "report.publish");
        var url = draft.Fields.Single(f => f.Key.EndsWith(".service_url"));
        draft.EditVariable(url, "https://example.org");
        var timeout = draft.Fields.Single(f => f.Key.EndsWith(".request_timeout"));
        Assert.Equal("120", timeout.Text);
        Assert.False(documents.IsDirty);
        draft.Save();
        Assert.False(documents.Get("v8ci.yaml").IsDirty);
        Assert.Equal("https://example.org", environment.ReadValue("STAGE_TEST_SERVICE"));
        var next = new StageSettingsDraft(documents, environment, "report.publish");
        next.Bind(next.Fields.Single(f => f.Key.EndsWith(".service_url")), null);
        next.Bind(next.Fields.Single(f => f.Key.EndsWith(".project_id")), "NEW_STAGE_TEST_ID");
        next.Fields.Single(f => f.Key.EndsWith(".locks.mode")).Text = "local";
        next.Save();
        var yaml = documents.Get("v8ci.yaml").Draft;
        Assert.Contains("https://example.org", yaml);
        Assert.Contains("${NEW_STAGE_TEST_ID}", yaml);
        Assert.Contains("request_timeout: 2m # сохранить единицы", yaml);
        Assert.Contains("locks: {mode: \"local\", root: locks}", yaml);
        Assert.Contains(Pipeline, yaml);
        Assert.Null(environment.ReadValue("NEW_STAGE_TEST_ID"));
        Assert.Equal(Pipeline + "\n" + Report, File.ReadAllText(Path.Combine(root, "v8ci.yaml")));
    }

    [Fact]
    public async Task TokenStoredOnlyInEnvironmentAndProviderPreserved()
    {
        var documents = await Load("release: {publish: {gitflic: {api_url: 'https://example.org', project: ci, token: '${TEST_SECRET_TOKEN}', connect_timeout: 10s, request_timeout: 2m}}}");
        var environment = await EnvironmentWorkspace.LoadAsync(documents, root, CancellationToken.None);
        var draft = new StageSettingsDraft(documents, environment, "release.publish");
        var token = draft.Fields.Single(f => f.Key.EndsWith(".token"));
        Assert.Equal("release.publish.gitflic", token.Group);
        var project = draft.Fields.Single(f => f.Key.EndsWith(".project"));
        Assert.Throws<InvalidOperationException>(() => draft.Bind(project, token.Variable));
        draft.EditVariable(token, "dummy-value");
        Assert.Null(environment.ReadValue("TEST_SECRET_TOKEN"));
        var retention = draft.Fields.Single(f => f.Input == StageInput.Retention);
        retention.Text = "101";
        Assert.Throws<InvalidOperationException>(draft.Save);
        Assert.False(documents.IsDirty);
        retention.Text = "7";
        draft.Save();
        Assert.Equal("dummy-value", environment.ReadValue("TEST_SECRET_TOKEN"));
        Assert.DoesNotContain("dummy-value", documents.Get("v8ci.yaml").Draft);
        Assert.Contains("${TEST_SECRET_TOKEN}", documents.Get("v8ci.yaml").Draft);
        Assert.DoesNotContain("gitlab", documents.Get("v8ci.yaml").Draft);
    }

    [Fact]
    public async Task MissingSectionCreatedWithoutRewritingPipelines()
    {
        var documents = await Load();
        var syntax = new StageSettingsDraft(documents, null, "v8.syntax");
        var modes = syntax.Fields.Single(f => f.Input == StageInput.Modes);
        modes.Text = "check-use-modality";
        Assert.Throws<InvalidOperationException>(syntax.Save);
        modes.Text = "thin-client,server,web-client";
        syntax.Save();
        var notify = new StageSettingsDraft(documents, null, "notify.send");
        notify.Fields.Single(f => f.Input == StageInput.Text).Text = "Проект";
        notify.Save();
        Assert.DoesNotContain("telegram", documents.Get("v8ci.yaml").Draft);
        var report = new StageSettingsDraft(documents, null, "report.publish");
        foreach (var field in report.Fields.Where(f => f.Input == StageInput.Variable))
            field.Text = field.Key.EndsWith("_url") ? "https://example.org" : "test";
        report.Save();
        var yaml = documents.Get("v8ci.yaml");
        Assert.True(yaml.IsSyntaxValid);
        Assert.Contains(Pipeline, yaml.Draft);
        Assert.Contains("request_timeout: \"30s\"", yaml.Draft);
        Assert.Contains("web-client", yaml.Draft);
        Assert.DoesNotContain("providers", yaml.Draft);
        Assert.False(StageSettingsDraft.Supports("exec"));
        Assert.False(StageSettingsDraft.Supports("v8.cleanup"));
    }

    private static void Theme(FrameworkElement view)
    {
        foreach (var name in new[] { "Colors", "Controls" })
            view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/" + name + ".xaml", UriKind.Relative) });
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match) yield return match;
            foreach (var sub in Find<T>(child)) yield return sub;
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Review(FrameworkElement content, string name)
    {
        content.UpdateLayout();
        if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } path)
            RunDesignReviewTests.Capture(content, path, name, (int)Math.Ceiling(content.ActualWidth), 1);
    }

    [Fact]
    public async Task AllureUsesBranchDefaultAndMigrationSkipsInactiveOptions()
    {
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        File.WriteAllText(Path.Combine(root, ".git/HEAD"), "ref: refs/heads/feature/42-feature");
        var documents = await Load(Report.Replace("STAGE_TEST_ID", "ALLURE_PROJECT_ID"));
        var environment = await EnvironmentWorkspace.LoadAsync(documents, root, CancellationToken.None);
        var report = new StageSettingsDraft(documents, environment, "report.publish");
        var id = report.Fields.Single(f => f.Key.EndsWith(".project_id"));
        var inherited = new Dictionary<string, string>();
        if (Environment.GetEnvironmentVariable("ALLURE_PROJECT_ID") is { } inheritedId) inherited["ALLURE_PROJECT_ID"] = inheritedId;
        Assert.Equal((await environment.CreateSnapshotAsync(inherited))["ALLURE_PROJECT_ID"], report.Value(id));
        report.Save();
        var migration = new StageSettingsDraft(documents, environment, "v8.prepare");
        migration.Fields.Single(f => f.Input == StageInput.Minutes).Text = "60";
        migration.Save();
        Assert.False(documents.IsDirty);
        migration.Fields.Single(f => f.Input == StageInput.VariableFile).Text = "image:/tools/close.epf";
        migration.Fields.Single(f => f.Input == StageInput.Flag).Text = "true";
        migration.Save();
        Assert.Contains("use_hw_licenses: true", documents.Get(documents.ConfigurationPath).Draft);
        Assert.DoesNotContain("timeout: \"60m\"", documents.Get(documents.ConfigurationPath).Draft);
    }

    [Fact]
    public async Task SaveRoundTripPreservesRealYamlAndProtectedEnvironment()
    {
        var documents = await Load("""
            syntax:
              modes:
                - thin-client
                - server
            # Настройки публикации
            notify:
              send:
                title: Проект
            """);
        var environment = await EnvironmentWorkspace.LoadAsync(documents, root, CancellationToken.None);
        var syntax = new StageSettingsDraft(documents, environment, "v8.syntax");
        syntax.Fields.Single(f => f.Input == StageInput.Modes).Text = "thin-client,web-client";
        syntax.Save();
        var notify = new StageSettingsDraft(documents, environment, "notify.send");
        var token = notify.Fields.Single(f => f.Input == StageInput.Secret);
        notify.Bind(token, "STAGE_TEST_TOKEN");
        notify.EditVariable(token, "example-not-a-real-token");
        notify.Fields.Single(f => f.Key.EndsWith(".chat_id")).Text = "123";
        notify.Save();
        var document = documents.Get(documents.ConfigurationPath);
        Assert.Contains("# Настройки публикации", document.Draft);
        Assert.Contains(Pipeline, document.Draft);
        if (document.NeedsDiffApproval) documents.ApproveRewrite(document.Path, document.DraftHash);
        var result = await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None);
        Assert.True(result.Success, string.Join(" / ", result.Diagnostics));
        var saved = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
        var reopened = await EnvironmentWorkspace.LoadAsync(saved, root, CancellationToken.None);
        Assert.Equal("example-not-a-real-token", reopened.ReadValue("STAGE_TEST_TOKEN"));
        Assert.DoesNotContain("example-not-a-real-token", File.ReadAllText(document.Path));
        Assert.Equal("${STAGE_TEST_TOKEN}", saved.ReadYamlScalar(document.Path, ["notify", "send", "telegram", "token"]));
        Assert.Contains("web-client", new StageSettingsDraft(saved, reopened, "v8.syntax").Fields.Last().Text);
    }

    [Fact]
    public async Task DefaultRunnerNameAndInheritedTimeoutAreShownWithoutCreatingAFile()
    {
        var path = Path.Combine(root, "v8ci.yaml");
        File.WriteAllText(path, "version: 2\npipelines:\n  ci-local:\n    - v8.prepare\n    - step: v8.test.yaxunit\n      timeout: 4m\n");
        File.WriteAllText(Path.Combine(root, "v8project.yaml"), "tests:\n  execution_timeout_seconds: 3600\n");
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
        var settings = new StageSettingsDraft(documents, null, "v8.test.yaxunit");
        var field = Assert.Single(settings.Fields);
        Assert.Equal("v8project.yaml", Path.GetFileName(field.Path));
        Assert.Contains("3600000", field.Hint);
        Sta.Run(() =>
        {
            var view = new PipelineDesigner(new ConfigurationForm(documents, path, "orchestrator"));
            var owner = new Window { Width = 1350, Height = 750, Content = view, Left = -10000, Top = -10000, ShowInTaskbar = false };
            Theme(owner);
            owner.Show();
            try
            {
                Click(Find<Button>(view).Single(b => Equals(b.Tag, "unit")));
                owner.Dispatcher.BeginInvoke(() =>
                {
                    var modal = owner.OwnedWindows.OfType<StageSettingsWindow>().Single();
                    try
                    {
                        Theme(modal);
                        Review((FrameworkElement)modal.Content, "yaxunit-v8project");
                    }
                    finally { modal.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                Click(Find<Button>(view).Single(b => Equals(b.ToolTip, "Общие настройки")));
            }
            finally { owner.Close(); }
        });
        Assert.False(documents.IsDirty);
        Assert.False(File.Exists(Path.Combine(root, "config.yaml")));
    }

    [Fact]
    public async Task ActualGearOpensModalWithFilePickerAndSavesToDraft()
    {
        var documents = await Load();
        Sta.Run(() =>
        {
            var form = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
            var view = new PipelineDesigner(form)
            {
                PathPicker = (file, current, folder) => Path.Combine(root, "ci/tools/changed.json")
            };
            var owner = new Window { Width = 1670, Height = 940, Content = view, Left = -10000, Top = -10000, ShowInTaskbar = false };
            Theme(owner);
            owner.Show();
            try
            {
                Click(Find<Button>(view).Single(b => Equals(b.Tag, "va")));
                Exception? error = null;
                owner.Dispatcher.BeginInvoke(() =>
                {
                    var modal = owner.OwnedWindows.OfType<StageSettingsWindow>().Single();
                    try
                    {
                        Theme(modal);
                        modal.UpdateLayout();
                        Click(Find<Button>(modal).First(b => Equals(b.ToolTip, "Выбрать файл")));
                        var limit = Find<TextBox>(modal).Single(b => AutomationProperties.GetName(b) == "Общий таймаут, мс");
                        limit.Text = "100000";
                        Review((FrameworkElement)modal.Content, "gear-va");
                        Click(Find<Button>(modal).Single(b => Equals(b.Content, "Сохранить")));
                        Assert.False(modal.IsVisible);
                    }
                    catch (Exception ex) { error = ex; }
                    finally { if (modal.IsVisible) modal.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                Click(Find<Button>(view).Single(b => Equals(b.ToolTip, "Общие настройки")));
                Assert.Null(error);
                Assert.Contains("tools/changed.json", documents.Get("ci/config.yaml").Draft);
                Assert.Contains("total_ms: 100000", documents.Get("ci/config.yaml").Draft);
                Assert.False(documents.Get("v8ci.yaml").IsDirty);
                Assert.Equal(Runner, File.ReadAllText(Path.Combine(root, "ci/config.yaml")));
            }
            finally { owner.Close(); }
        });
    }

    [Fact]
    public async Task ThemedDialogsAndDesignerRespectAvailableSpaceAndCloseWithoutChanges()
    {
        var documents = await Load(Report, "tests: {va: {timeouts: {total_ms: 95000}}}");
        var environment = await EnvironmentWorkspace.LoadAsync(documents, root, CancellationToken.None);
        Sta.Run(() =>
        {
            var form = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
            var view = new PipelineDesigner(form) { EnvironmentSettings = environment, FontSize = 14, FontFamily = new FontFamily("Segoe UI") };
            var window = new Window { Width = 1130, Height = 620, Content = view, Left = -10000, Top = -10000, ShowInTaskbar = false };
            Theme(window);
            view.Background = (Brush)window.FindResource("SurfaceBrush");
            view.Foreground = (Brush)window.FindResource("TextBrush");
            window.Show();
            try
            {
                foreach (var group in new PipelineDraft(form, "ci").Steps.GroupBy(s => s.Block ?? s.Id))
                {
                    var kind = group.First().Kind;
                    Click(Find<Button>(view).Single(b => Equals(b.Tag, group.Key)));
                    var gear = Find<Button>(view).SingleOrDefault(b => Equals(b.ToolTip, "Общие настройки"));
                    Assert.Equal(StageSettingsDraft.Supports(kind), gear is not null);
                    var combo = Find<ComboBox>(view).SingleOrDefault(c => AutomationProperties.GetName(c) == "Запускать блок после");
                    Assert.Equal(PipelineDraft.Phase(kind) == 1, combo != null);
                    if (kind == "v8.test.va") Assert.Equal("unit", combo!.SelectedValue);
                    if (kind == "sonar.scan") Assert.Equal(PipelineDraft.CloneRoot, combo!.SelectedValue);
                    if (kind is "v8.test.va" or "exec" or "report.publish") Review(view, "panel-" + kind);
                    if (gear is null) continue;
                    var draft = new StageSettingsDraft(documents, environment, kind);
                    var dialog = new StageSettingsWindow(draft, new Border { Width = 27 }, null)
                        { Owner = window, WindowStartupLocation = WindowStartupLocation.Manual, Top = -10000, Left = -10000 };
                    Theme(dialog);
                    dialog.Show();
                    try
                    {
                        dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                        Review((FrameworkElement)dialog.Content, "dialog-" + kind);
                        var scroll = Find<ScrollViewer>(dialog).First();
                        Assert.True(dialog.ActualHeight <= SystemParameters.WorkArea.Height);
                        Assert.Equal(scroll.ScrollableHeight > 0, scroll.ComputedVerticalScrollBarVisibility == Visibility.Visible);
                        Assert.Equal(draft.Fields.Count, Find<FrameworkElement>(dialog).Count(el => draft.Fields.Any(field => field.Key == AutomationProperties.GetAutomationId(el))));
                        if (kind == "report.publish")
                            Find<TextBox>(dialog).Single(b => AutomationProperties.GetName(b) == "Адрес сервиса").Text = "https://changed.example.org";
                    }
                    finally { dialog.Close(); }
                }
                Assert.False(documents.IsDirty);
                Click(Find<Button>(view).Single(b => Equals(b.Tag, "syntax")));
                Find<ComboBox>(view).Single(c => AutomationProperties.GetName(c) == "Запускать блок после").SelectedValue = "unit";
                Assert.Equal("unit", new PipelineDraft(form, "ci").Predecessor("syntax"));
            }
            finally { window.Close(); }
        });
    }
}
