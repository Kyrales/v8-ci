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
    public async Task RunnerWritesPrimaryAndReportsManualLocalOverrides()
    {
        var documents = await Load(local: "tests: {va: {timeouts: {total_ms: 90000}}}");
        var draft = new StageSettingsDraft(documents, null, "v8.test.va");
        Assert.Equal(["tests.va.params_path", "tests.va.fail_fast", "tests.va.timeouts.total_ms", "tools.va.epf_path"],
            draft.Fields.Select(f => f.Key));
        var timeout = draft.Fields.Single(f => f.Input == StageInput.Milliseconds);
        Assert.Equal("config.yaml", Path.GetFileName(timeout.Path));
        Assert.Equal("123000", timeout.Text);
        Assert.Contains("v8project.local.yaml", timeout.Hint);
        draft.Save();
        Assert.False(documents.IsDirty);
        draft.Fields.Single(f => f.Input == StageInput.Flag).Text = "true";
        timeout.Text = "0";
        Assert.Throws<InvalidOperationException>(draft.Save);
        Assert.False(documents.IsDirty);
        timeout.Text = "81000";
        draft.Save();
        Assert.Equal("tests: {va: {timeouts: {total_ms: 90000}}}", documents.Get("ci/v8project.local.yaml").Draft);
        Assert.Contains("total_ms: 81000", documents.Get(timeout.Path).Draft);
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
        Assert.Equal("", new StageSettingsDraft(documents, null, "v8.test.va").Fields.Single(f => f.Input == StageInput.Milliseconds).Text);
    }

    [Fact]
    public async Task ManualOverlayIsNotCopiedIntoPrimaryWhenSavingCommonSettings()
    {
        var documents = await Load(local: "tools: {va: {epf_path: tools/manual.epf}}\n");
        var primary = documents.Get("ci/config.yaml");
        documents.SetDraft(primary.Path, Runner.Replace("tools: {va: {epf_path: tools/test.epf}}", ""));
        var before = primary.Draft;
        var overlay = documents.Get("ci/v8project.local.yaml");
        var draft = new StageSettingsDraft(documents, null, "v8.test.va");
        var field = draft.Fields.Single(f => f.Key == "tools.va.epf_path");
        Assert.Equal(primary.Path, field.Path);
        Assert.Equal("", field.Text);
        Assert.False(field.IsSuggested);
        Assert.Contains("v8project.local.yaml", field.Hint);
        Assert.Equal(before, primary.Draft);
        draft.Save();
        Assert.Equal(before, primary.Draft);
        draft.Fields.Single(f => f.Input == StageInput.Flag).Text = "true";
        draft.Save();
        Assert.Null(documents.ReadYamlScalar(primary.Path, ["tools", "va", "epf_path"]));
        Assert.False(overlay.IsDirty);
        Assert.Equal(Runner, File.ReadAllText(primary.Path));
        var reopened = new StageSettingsDraft(documents, null, "v8.test.va");
        reopened.Fields.Single(f => f.Key == "tools.va.epf_path").Text = "tools/another.epf";
        reopened.Save();
        Assert.Equal("tools/another.epf", documents.ReadYamlScalar(primary.Path, ["tools", "va", "epf_path"]));
        Assert.False(overlay.IsDirty);
    }

    [Fact]
    public async Task EditingFlagDoesNotCopyOrRequireManualLocalParamsPath()
    {
        var documents = await Load(local: "tests: {va: {params_path: personal.json}}\n");
        var primary = documents.Get("ci/config.yaml");
        documents.SetDraft(primary.Path, Runner.ReplaceLineEndings("\n").Replace("    params_path: params.json\n", ""));
        var draft = new StageSettingsDraft(documents, null, "v8.test.va");
        draft.Fields.Single(f => f.Input == StageInput.Flag).Text = "true";
        draft.Save();
        Assert.Null(documents.ReadYamlScalar(primary.Path, ["tests", "va", "params_path"]));
        Assert.True(new ConfigurationForm(documents, primary.Path, "runner").ReadValue(["tests", "va", "fail_fast"])!.GetValue<bool>());
        Assert.False(documents.Get("ci/v8project.local.yaml").IsDirty);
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
        next.Save();
        var yaml = documents.Get("v8ci.yaml").Draft;
        Assert.Contains("https://example.org", yaml);
        Assert.Contains("${STAGE_TEST_ID}", yaml);
        Assert.Contains("request_timeout: 2m # сохранить единицы", yaml);
        Assert.Contains("locks: {root: locks}", yaml);
        Assert.Contains(Pipeline, yaml);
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
        report.Fields.Single(f => f.Key.EndsWith("_url")).Text = "https://example.org";
        report.Save();
        var yaml = documents.Get("v8ci.yaml");
        Assert.True(yaml.IsSyntaxValid);
        Assert.Contains(Pipeline, yaml.Draft);
        Assert.Contains("request_timeout: \"300s\"", yaml.Draft);
        Assert.Contains("live", yaml.Draft);
        Assert.DoesNotContain("auth:", yaml.Draft);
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
    public async Task MissingProjectSettingsCanBeFilledInAndSavedFromVanessa()
    {
        var path = Path.Combine(root, "v8ci.yaml");
        var settingsPath = Path.Combine(root, "v8project.yaml");
        await File.WriteAllTextAsync(path, "version: 2\npipelines: {ci: [v8.prepare, v8.test.va]}\n");
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
        var unit = new StageSettingsDraft(documents, null, "v8.test.yaxunit");
        Assert.Equal(settingsPath, Assert.Single(unit.Fields).Path);
        var va = new StageSettingsDraft(documents, null, "v8.test.va");
        va.Save();
        Assert.False(documents.IsDirty);
        va.Fields.Single(field => field.Key == "tests.va.params_path").Text = "tools/params.json";
        va.Fields.Single(field => field.Key == "tools.va.epf_path").Text = "tools/vanessa.epf";
        va.Fields.Single(field => field.Key == "tests.va.fail_fast").Text = "true";
        va.Save();
        Assert.False(File.Exists(settingsPath));
        Assert.Equal("tools/params.json", documents.ReadYamlScalar(settingsPath, ["tests", "va", "params_path"]));
        Assert.Equal("tools/vanessa.epf", documents.ReadYamlScalar(settingsPath, ["tools", "va", "epf_path"]));
        var document = documents.Get(settingsPath);
        if (document.NeedsDiffApproval) documents.ApproveRewrite(settingsPath, document.DraftHash);
        var result = await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None);
        Assert.True(result.Success, string.Join(" / ", result.Diagnostics));
        Assert.True(File.Exists(settingsPath));
    }

    [Fact]
    public async Task NewPipelineOffersVariablesBeforeTheyHaveValues()
    {
        var documents = await Load();
        var settings = new StageSettingsDraft(documents, null, "report.publish");
        var url = settings.Fields.Single(field => field.Key == "report.publish.allure.service_url");
        Assert.Contains("ALLURE_SERVICE_URL", settings.Variables(url));
        settings.Bind(url, "ALLURE_SERVICE_URL");
        Assert.Equal("${ALLURE_SERVICE_URL}", url.Text);
        Assert.DoesNotContain("GITLAB_API_TOKEN", settings.Variables(url));
    }

    [Fact]
    public async Task AllureUsesCurrentBranchWithoutSavingPathsOrBranchInEnvironment()
    {
        var documents = await Load();
        var git = Directory.CreateDirectory(Path.Combine(root, ".git"));
        await File.WriteAllTextAsync(Path.Combine(git.FullName, "HEAD"), "ref: refs/heads/coverage\n");
        var envPath = Path.Combine(root, ".env");
        await File.WriteAllTextAsync(envPath, "ALLURE_LOCK_ROOT=F:/old/path\n");
        var environment = await EnvironmentWorkspace.LoadAsync(documents, root, CancellationToken.None);
        var settings = new StageSettingsDraft(documents, environment, "report.publish");
        settings.Save();
        Assert.False(documents.IsDirty);
        Assert.Equal(["Адрес сервиса", "Таймаут публикации, с", "Включена авторизация", "Логин", "Пароль"], settings.Fields.Select(f => f.Label));
        var url = settings.Fields.Single(field => field.Key.EndsWith(".service_url"));
        Assert.DoesNotContain("ALLURE_LOCK_ROOT", settings.Variables(url));
        settings.EditVariable(url, "https://allure.example.org");
        settings.Save();
        var yaml = documents.Get("v8ci.yaml").Draft;
        Assert.Contains("${ALLURE_PROJECT_ID}", yaml);
        Assert.DoesNotContain("locks:", yaml);
        Assert.Equal("coverage", (await environment.CreateSnapshotAsync(new Dictionary<string,string>()))["ALLURE_PROJECT_ID"]);
        await File.WriteAllTextAsync(Path.Combine(git.FullName, "HEAD"), "ref: refs/heads/feature/42\n");
        Assert.Equal("feature-42", (await environment.CreateSnapshotAsync(new Dictionary<string,string>()))["ALLURE_PROJECT_ID"]);
        Assert.Null(environment.ReadValue("ALLURE_PROJECT_ID"));
        Assert.Equal("F:/old/path", environment.ReadValue("ALLURE_LOCK_ROOT"));
        Assert.Equal("ALLURE_LOCK_ROOT=F:/old/path\n", await File.ReadAllTextAsync(envPath));
    }

    [Fact]
    public async Task AllureAuthPreservesExplicitModeAndDoesNotSaveDisabledDefaults()
    {
        var documents = await Load(Report.Replace("request_timeout:", "publish_mode: dry-run\n      request_timeout:"));
        var environment = await EnvironmentWorkspace.LoadAsync(documents, root, CancellationToken.None);
        var settings = new StageSettingsDraft(documents, environment, "report.publish");
        Assert.DoesNotContain(settings.Fields, f => f.Key.EndsWith("publish_mode"));
        settings.Fields.Single(f => f.Input == StageInput.Seconds).Text = "60";
        settings.Save();
        var yaml = documents.Get("v8ci.yaml").Draft;
        Assert.Contains("publish_mode: dry-run", yaml);
        Assert.DoesNotContain("auth:", yaml);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AllureAuthDraftProtectsCredentialsIncludingCustomParameters(bool plain)
    {
        var documents = await Load();
        if (plain) File.WriteAllText(Path.Combine(root, ".env"), "EXISTING=ok\n");
        var env = await EnvironmentWorkspace.LoadAsync(documents, root, CancellationToken.None);
        var settings = new StageSettingsDraft(documents, env, "report.publish");
        StageField Field(string key) => settings.Fields.Single(f => f.Key.EndsWith("." + key));
        settings.EditVariable(Field("service_url"), "http://localhost:5050/");
        Assert.Equal("ALLURE_USERNAME", Field("username").Variable);
        Assert.Equal("ALLURE_PASSWORD", Field("password").Variable);
        Assert.Throws<InvalidOperationException>(() => settings.Bind(Field("password"), null));
        Assert.Equal("ALLURE_PASSWORD", Field("password").Variable);
        Field("enabled").Text = "true";
        Assert.Throws<InvalidOperationException>(settings.Save);
        settings.Bind(Field("password"), "CUSTOM_ACCESS");
        settings.EditVariable(Field("username"), "admin");
        settings.EditVariable(Field("password"), "never-in-plaintext");
        Assert.False(documents.IsDirty);
        settings.Save();
        var yaml = documents.Get("v8ci.yaml").Draft;
        Assert.Contains("enabled: true", yaml);
        Assert.Contains("${CUSTOM_ACCESS}", yaml);
        Assert.Contains("${ALLURE_USERNAME}", yaml);
        Assert.DoesNotContain("never-in-plaintext", yaml);
        Assert.Equal("never-in-plaintext", env.ReadValue("CUSTOM_ACCESS"));
        Assert.Equal("never-in-plaintext", (await env.CreateSnapshotAsync(new Dictionary<string,string>()))["CUSTOM_ACCESS"]);
        Assert.Equal(EnvValueKind.SecretReference, env.Current.Entries.Single(e => e.Name == "CUSTOM_ACCESS").Kind);
        if (plain) Assert.DoesNotContain("never-in-plaintext", documents.Get(".env").Draft);
        PolicyDraft Policy() => new PolicyBuilder(root).Build(documents.Project, documents, false);
        Assert.Contains("CUSTOM_ACCESS", Policy().AllowedEnv);
        settings = new StageSettingsDraft(documents, env, "report.publish");
        Field("enabled").Text = "false";
        settings.Save();
        Assert.DoesNotContain("CUSTOM_ACCESS", Policy().AllowedEnv);
        Assert.DoesNotContain("CUSTOM_ACCESS", (await env.CreateSnapshotAsync(new Dictionary<string,string>())).Keys);
        settings = new StageSettingsDraft(documents, env, "report.publish");
        Assert.Equal("never-in-plaintext", settings.Value(Field("password")));
        Field("enabled").Text = "true";
        settings.EditVariable(Field("password"), "replacement");
        settings.Save();
        Assert.Equal("replacement", env.ReadValue("CUSTOM_ACCESS"));
        settings = new StageSettingsDraft(documents, env, "report.publish");
        settings.EditVariable(Field("password"), "");
        Field("enabled").Text = "false";
        settings.Save();
        Assert.True(string.IsNullOrEmpty(env.ReadValue("CUSTOM_ACCESS")));
        env.Remove("CUSTOM_ACCESS");
        env.Set("CUSTOM_ACCESS", EnvValueKind.Value, "environment-edit");
        Assert.Equal(EnvValueKind.SecretReference, env.Current.Entries.Single(e => e.Name == "CUSTOM_ACCESS").Kind);
        Assert.Equal("environment-edit", env.ReadValue("CUSTOM_ACCESS"));
        if (plain) Assert.DoesNotContain("environment-edit", documents.Get(".env").Draft);
    }

    [Fact]
    public void AllureBranchSlugMatchesCliForNonAsciiLetters() =>
        Assert.Equal("feature-demo", EnvironmentWorkspace.AllureProjectIdFromBranch("feature/K/demo"));

    [Fact]
    public async Task AllureFirstDisablePreservesEnteredCredentialsWithoutForwardingThem()
    {
        var documents = await Load();
        File.WriteAllText(Path.Combine(root, ".env"), "EXISTING=ok\n");
        var env = await EnvironmentWorkspace.LoadAsync(documents, root, CancellationToken.None);
        var settings = new StageSettingsDraft(documents, env, "report.publish");
        StageField Field(string key) => settings.Fields.Single(f => f.Key.EndsWith("." + key));
        settings.EditVariable(Field("service_url"), "http://localhost:5050/");
        Field("enabled").Text = "true";
        settings.EditVariable(Field("username"), "admin");
        settings.Bind(Field("password"), "CUSTOM_ACCESS");
        settings.EditVariable(Field("password"), "secret-canary");
        Field("enabled").Text = "false";
        settings.Save();
        Assert.Contains("enabled: false", documents.Get("v8ci.yaml").Draft);
        Assert.Contains("${CUSTOM_ACCESS}", documents.Get("v8ci.yaml").Draft);
        Assert.DoesNotContain("secret-canary", documents.Get(".env").Draft);
        Assert.DoesNotContain("CUSTOM_ACCESS", (await env.CreateSnapshotAsync(new Dictionary<string, string>())).Keys);
        settings = new StageSettingsDraft(documents, env, "report.publish");
        Assert.Equal("secret-canary", settings.Value(Field("password")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllureProbeUsesUncommittedDraftAndClearsDisabledCredentials(bool literalLogin)
    {
        var documents = await Load();
        File.WriteAllText(Path.Combine(root, ".env"), "EXISTING=ok\n");
        var environment = await EnvironmentWorkspace.LoadAsync(documents, root, CancellationToken.None);
        var draft = new StageSettingsDraft(documents, environment, "report.publish");
        StageField Field(string key) => draft.Fields.Single(f => f.Key.EndsWith("." + key));
        draft.EditVariable(Field("service_url"), "http://localhost:5050/new");
        Field("enabled").Text = "true";
        if (literalLogin)
        {
            draft.EditVariable(Field("username"), "unsaved-admin");
            draft.Bind(Field("username"), null);
            Assert.Equal("unsaved-admin", Field("username").Text);
        }
        else draft.EditVariable(Field("username"), "unsaved-admin");
        draft.EditVariable(Field("password"), "unsaved-password");
        var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
        var result = await draft.CheckAllureAsync(executable, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("Allure with credentials", result.Message);
        Assert.DoesNotContain("unsaved-password", result.Message);
        Field("enabled").Text = "false";
        result = await draft.CheckAllureAsync(executable, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("Allure without credentials", result.Message);
        Assert.False(documents.IsDirty);
        Assert.Null(environment.ReadValue("ALLURE_PASSWORD"));
        Field("enabled").Text = "true";
        draft.Save();
        Assert.Contains(literalLogin ? "unsaved-admin" : "${ALLURE_USERNAME}", documents.Get("v8ci.yaml").Draft);
        Assert.DoesNotContain("unsaved-password", documents.Get("v8ci.yaml").Draft);
        var reopened = new StageSettingsDraft(documents, environment, "report.publish");
        var login = reopened.Fields.Single(f => f.Key.EndsWith(".username"));
        Assert.Equal(literalLogin ? null : "ALLURE_USERNAME", login.Variable);
        Assert.Equal("unsaved-admin", reopened.Value(login));
        Assert.True((await reopened.CheckAllureAsync(executable, CancellationToken.None)).Success);
    }

    [Fact]
    public async Task SyntaxAndMigrationPreselectExistingStandardFiles()
    {
        var documents = await Load();
        var tools = Directory.CreateDirectory(Path.Combine(root, "tools"));
        await File.WriteAllTextAsync(Path.Combine(tools.FullName, "syntax-check-exception-file.txt"), "");
        await File.WriteAllTextAsync(Path.Combine(tools.FullName, "ЗакрытьПредприятие.epf"), "");
        var syntax = new StageSettingsDraft(documents, null, "v8.syntax");
        var migration = new StageSettingsDraft(documents, null, "v8.prepare");
        Assert.Equal("tools/syntax-check-exception-file.txt", syntax.Fields.Single(field => field.Input == StageInput.File).Text);
        Assert.Equal("tools/ЗакрытьПредприятие.epf", migration.Fields.Single(field => field.Input == StageInput.VariableFile).Text);
        Assert.Contains("tools/epf/ЗакрытьПредприятие.epf", PathEditor.StandardPaths("prepare.migration.close_epf"));
        Assert.False(documents.IsDirty);
        Sta.Run(() =>
        {
            var modal = new StageSettingsWindow(syntax, new TextBlock(), null);
            Theme(modal);
            modal.Show();
            try
            {
                Assert.Equal(7, Find<TextBlock>(modal).Count(text => text.IsVisible && Equals(text.ToolTip, "Подставлено автоматически")));
                Review((FrameworkElement)modal.Content, "syntax-autofill");
            }
            finally { modal.Close(); }
        });
        syntax.Save();
        var config = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
        Assert.Equal(6, Assert.IsType<System.Text.Json.Nodes.JsonArray>(config.ReadValue(["syntax", "modes"])).Count);
        migration = new StageSettingsDraft(documents, null, "v8.prepare");
        migration.Save();
        Assert.Equal("tools/ЗакрытьПредприятие.epf", config.ReadValue(["prepare", "migration", "close_epf"])?.ToString());
    }

    [Fact]
    public async Task VanessaShowsFoundPathAndOffersMissingFileInTheModal()
    {
        var config = Path.Combine(root, "v8ci.yaml");
        await File.WriteAllTextAsync(config, "version: 2\npipelines: {ci: [v8.prepare, v8.test.va]}\n");
        Directory.CreateDirectory(Path.Combine(root, "tools"));
        await File.WriteAllTextAsync(Path.Combine(root, "tools", "VAParams.json"), "{}");
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
        var settings = new StageSettingsDraft(documents, null, "v8.test.va");
        Sta.Run(() =>
        {
            var modal = new StageSettingsWindow(settings, new TextBlock(), null);
            Theme(modal);
            modal.Show();
            try
            {
                Assert.Equal("tools/VAParams.json", Find<TextBox>(modal).Single(box => AutomationProperties.GetName(box) == "Файл параметров JSON").Text);
                var epf = Find<TextBox>(modal).Single(box => AutomationProperties.GetName(box) == "Путь к обработке Vanessa");
                Assert.Empty(epf.Text);
                Assert.Single(Find<TextBlock>(modal), text => text.IsVisible && Equals(text.ToolTip, "Подставлено автоматически"));
                var choose = Find<Button>(modal).Single(button => Equals(button.ToolTip, "Стандартные пути: Путь к обработке Vanessa"));
                Click(choose);
                Assert.True(choose.ContextMenu.IsOpen);
                Review((FrameworkElement)modal.Content, "vanessa-standard-paths");
                var option = Assert.IsType<MenuItem>(Assert.Single(choose.ContextMenu.Items));
                option.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                choose.ContextMenu.IsOpen = false;
                Assert.Equal("tools/vanessa-automation-single.epf", epf.Text);
                Assert.False(documents.IsDirty);
            }
            finally { modal.Close(); }
        });
        settings.Save();
        Assert.False(File.Exists(Path.Combine(root, "v8project.yaml")));
        Assert.Equal("tools/VAParams.json", documents.ReadYamlScalar(Path.Combine(root, "v8project.yaml"), ["tests", "va", "params_path"]));
        Assert.Equal("tools/vanessa-automation-single.epf", documents.ReadYamlScalar(Path.Combine(root, "v8project.yaml"), ["tools", "va", "epf_path"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProjectSettingsDialogOpensEvenBeforeTheFileExists(bool existing)
    {
        var path = Path.Combine(root, "v8ci.yaml");
        File.WriteAllText(path, "version: 2\npipelines:\n  ci-local:\n    - v8.prepare\n    - step: v8.test.yaxunit\n      timeout: 4m\n");
        var settingsPath = Path.Combine(root, "v8project.yaml");
        if (existing) File.WriteAllText(settingsPath, "tests:\n  execution_timeout_seconds: 3600\n");
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
        var settings = new StageSettingsDraft(documents, null, "v8.test.yaxunit");
        var field = Assert.Single(settings.Fields);
        Assert.Equal("v8project.yaml", Path.GetFileName(field.Path));
        Assert.Contains(existing ? "3600000" : "300000", field.Hint);
        Sta.Run(() =>
        {
            var view = new PipelineDesigner(new ConfigurationForm(documents, path, "orchestrator"));
            var owner = new Window { Width = 1350, Height = 750, Content = view, Left = -10000, Top = -10000, ShowInTaskbar = false };
            Theme(owner);
            owner.Show();
            try
            {
                Click(Find<Button>(view).Single(b => Equals(b.Tag, "yaxunit")));
                owner.Dispatcher.BeginInvoke(() =>
                {
                    var modal = owner.OwnedWindows.OfType<StageSettingsWindow>().Single();
                    try
                    {
                        Theme(modal);
                        Review((FrameworkElement)modal.Content, existing ? "yaxunit-v8project" : "yaxunit-new-v8project");
                    }
                    finally { modal.Close(); }
                }, DispatcherPriority.ApplicationIdle);
                Click(Find<Button>(view).Single(b => Equals(b.ToolTip, "Общие настройки")));
            }
            finally { owner.Close(); }
        });
        Assert.False(documents.IsDirty);
        Assert.Equal(existing, File.Exists(settingsPath));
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
