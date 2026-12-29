using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows.Controls.Primitives;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class PipelineViewTests
{
    [Fact]
    public async Task TypingWithAnotherDispatcherContextKeepsSelectedStageAndInput()
    {
        await Sta.RunAsync(async () =>
        {
            var root = Directory.CreateTempSubdirectory("v8-ci-edit-context-").FullName;
            try
            {
                var config = Path.Combine(root, "v8ci.yaml");
                File.WriteAllText(config, "version: 2\npipelines:\n  ci:\n    - step: v8.test.va\n      timeout: 6m\n");
                var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
                var view = new ConfigurationFormView { Documents = documents, Section = "Конвейер" };
                var input = Editor(view, "VA 1 · Таймаут, мин");
                var before = SynchronizationContext.Current;
                try
                {
                    SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(view.Dispatcher));
                    input.Text = "29m3";
                }
                finally { SynchronizationContext.SetSynchronizationContext(before); }
                await view.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Assert.Same(input, Editor(view, "VA 1 · Таймаут, мин"));
                Assert.Equal("29m3", input.Text);
                Commit(input, "29");
                Assert.Equal("29m", new ConfigurationForm(documents, config, "orchestrator").ReadValue(["pipelines", "ci", "0", "timeout"])!.GetValue<string>());
                Assert.Equal("29", Editor(view, "VA 1 · Таймаут, мин").Text);
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void ScalarStepEditsParametersWithoutRepresentationButtons()
    {
        Sta.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("v8-ci-step-fields-").FullName;
            try
            {
                var config = Path.Combine(root, "v8ci.yaml");
                File.WriteAllText(config, "version: 2\npipelines:\n  ci:\n    - v8.test.va\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Конвейер" };
                Assert.False(documents.IsDirty);
                Assert.DoesNotContain(Descendants(view).OfType<Button>(), b => b.Content is string label &&
                    label is "Подробные настройки" or "Подробная запись" or "Краткая запись");
                Commit(Editor(view, "VA 1 · Включить теги"), "sales");
                var form = new ConfigurationForm(documents, config, "orchestrator");
                Assert.Equal("v8.test.va", form.ReadValue(["pipelines", "ci", "0", "step"])!.GetValue<string>());
                Assert.Equal("sales", form.ReadValue(["pipelines", "ci", "0", "tag"])!.GetValue<string>());
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void TestFileEditorPreservesOpenObjectTypes()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-open-fields-" + Guid.NewGuid()); Directory.CreateDirectory(root);
            try
            {
                var config = Path.Combine(root, "v8ci.yaml"); File.WriteAllText(config, "version: 2\n");
                var parameters = Path.Combine(root, "params.json");
                File.WriteAllText(parameters, "{\"Version\":\"1.2.041.1\",\"ОтчетJUnit\":{\"CustomFlag\":true,\"CustomCount\":3}}");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                documents.AddDocumentAsync(parameters, DocumentRole.TestSettings, CancellationToken.None).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Тесты" };
                var source = Descendants(view).OfType<TextBox>().Single(t => Equals(t.Tag, "source:" + parameters));
                source.Text = "{\"Version\":\"1.2.041.1\",\"ОтчетJUnit\":{\"CustomFlag\":false,\"CustomCount\":7,\"AnotherFlag\":false},\"CustomRoot\":\"\"}";
                var form = new ConfigurationForm(documents, parameters, "vanessa");
                Assert.False(form.ReadValue(["ОтчетJUnit", "CustomFlag"])!.GetValue<bool>());
                Assert.Equal(7m, form.ReadValue(["ОтчетJUnit", "CustomCount"])!.GetValue<decimal>());
                Assert.False(form.ReadValue(["ОтчетJUnit", "AnotherFlag"])!.GetValue<bool>());
                Assert.Equal("", form.ReadValue(["CustomRoot"])!.GetValue<string>());
                Assert.True(documents.Get(parameters).IsDirty);
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void TypedValueReachesDraftBeforeFocusIsLost()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-live-input-" + Guid.NewGuid()); Directory.CreateDirectory(root);
            try
            {
                var config = Path.Combine(root, "v8ci.yaml"); File.WriteAllText(config, "version: 2\nsonar: {scanner: {timeout: 30s}}\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Интеграции" };
                var input = Descendants(view).OfType<TextBox>().Single(t => Equals(t.Tag, "/sonar/scanner/timeout"));
                input.Text = "45s";
                Assert.True(documents.IsDirty);
                Assert.Equal("45s", new ConfigurationForm(documents, config, "orchestrator").ReadValue(["sonar", "scanner", "timeout"])!.GetValue<string>());
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void RunnerSourceEditorEditsDraftAndPreservesUnknownFields()
    {
        Sta.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("v8-ci-runner-source-").FullName;
            SourceEditorWindow? window = null;
            try
            {
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\nproject: v8project.yaml\n");
                var runner = Path.Combine(root, "v8project.yaml");
                var original = "workPath: old\n# retained\ncustom: retained\n"; File.WriteAllText(runner, original);
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                window = new SourceEditorWindow(documents, () => Task.FromResult(false));
                var select = Descendants(window).OfType<ComboBox>().Single();
                select.SelectedItem = documents.Get(runner);
                var source = Descendants(window).OfType<TextBox>().Single(input => input.AcceptsReturn);
                source.Text = original.Replace("old", "changed-before-close");
                Assert.Contains("changed-before-close", documents.Get(runner).Draft);
                Assert.Contains("# retained\ncustom: retained", documents.Get(runner).Draft);
                Assert.Equal(original, File.ReadAllText(runner));
                select.SelectedItem = documents.Get(documents.ConfigurationPath); select.SelectedItem = documents.Get(runner);
                Assert.Contains("changed-before-close", source.Text);
                source.Text = "tests: [\n";
                Assert.False(Descendants(window).OfType<Button>().Single(button => Equals(button.Content, "Сохранить")).IsEnabled);
            }
            finally { window?.Close(); Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void SourceEditorFindsMatchesInBothDirectionsAndWraps()
    {
        Sta.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("v8-ci-source-search-").FullName;
            SourceEditorWindow? window = null;
            try
            {
                const string yaml = "version: 2\nfirst: PIPELINE\nsecond: pipeline\nthird: banana\n";
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), yaml);
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                window = new SourceEditorWindow(documents, () => Task.FromResult(false));
                window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                window.Show();
                var source = Descendants(window).OfType<TextBox>().Single(input => input.AcceptsReturn);
                var query = Descendants(window).OfType<TextBox>().Single(input => System.Windows.Automation.AutomationProperties.GetName(input) == "Найти в текущем файле");
                Assert.False(query.IsVisible);
                System.Windows.Input.ApplicationCommands.Find.Execute(null, source);
                Assert.True(query.IsVisible);
                query.Text = "pipeline";
                Assert.Equal("PIPELINE", source.SelectedText);
                if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } output)
                {
                    window.UpdateLayout();
                    var content = (FrameworkElement)window.Content;
                    RunDesignReviewTests.Capture(content, output, "source-editor-find", (int)content.ActualWidth, 1);
                }
                var next = Descendants(window).OfType<Button>().Single(button => Equals(button.Content, "↓"));
                var previous = Descendants(window).OfType<Button>().Single(button => Equals(button.Content, "↑"));
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("pipeline", source.SelectedText);
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("PIPELINE", source.SelectedText);
                previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("pipeline", source.SelectedText);
                query.Text = "ana";
                var firstOverlap = yaml.IndexOf("banana", StringComparison.Ordinal) + 1;
                Assert.Equal(firstOverlap, source.SelectionStart);
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(firstOverlap + 2, source.SelectionStart);
                previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(firstOverlap, source.SelectionStart);
                query.Text = "missing";
                Assert.Contains(Descendants(window).OfType<TextBlock>(), text => text.Text == "Нет совпадений");
                Assert.False(documents.IsDirty);
            }
            finally { window?.Close(); Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void UnknownTestFormatStillOffersSourceWithoutChangingJson()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-format-view-" + Guid.NewGuid());
            Directory.CreateDirectory(root);
            try
            {
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\n");
                var parameters = Path.Combine(root, "params.json");
                File.WriteAllText(parameters, "{\"ДелатьОтчетВФорматеjUnit\":true}");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var document = documents.AddDocumentAsync(parameters, DocumentRole.TestSettings, CancellationToken.None).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Тесты" };
                Assert.Single(Descendants(view).OfType<TextBox>(), c => Equals(c.Tag, "source:" + parameters));
                Assert.False(document.IsDirty);
                Assert.Equal("{\"ДелатьОтчетВФорматеjUnit\":true}", document.Draft);
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void PathPickerCancelKeepsDraftAndSelectionOnlyEditsDraft()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-path-view-" + Guid.NewGuid());
            Directory.CreateDirectory(root);
            try
            {
                var config = Path.Combine(root, "v8ci.yaml");
                var runner = Path.Combine(root, "v8project.yaml");
                File.WriteAllText(config, "version: 2\nsonar: {properties_file: old}\n");
                File.WriteAllText(runner, "workPath: old\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var calls = new List<(string Path, string? Value, bool Folder)>();
                var view = new ConfigurationFormView { Documents = documents, Section = "Интеграции" };
                view.PathPicker = (path, value, folder) => { calls.Add((path, value, folder)); return calls.Count == 1 ? null : Path.Combine(root, "Новая папка"); };
                var browse = Descendants(view).OfType<Button>().Single(b => Equals(b.Tag, "browse:/sonar/properties_file"));
                var folderItem = Assert.IsType<MenuItem>(browse.ContextMenu.Items[1]);
                var before = documents.Get(config).Draft;
                folderItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(before, documents.Get(config).Draft);
                folderItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal((config, "old", true), calls[1]);
                var form = new ConfigurationForm(documents, config, "orchestrator");
                Assert.Equal("Новая папка", form.ReadValue(["sonar", "properties_file"])!.GetValue<string>());
                Assert.Equal("workPath: old\n", File.ReadAllText(runner));
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void InlineValidationClearsAfterEditingActualField()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-inline-view-" + Guid.NewGuid());
            Directory.CreateDirectory(root);
            try
            {
                var config = Path.Combine(root, "v8ci.yaml");
                File.WriteAllText(config, "version: 2\nsonar:\n  scanner:\n    timeout: bad\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Интеграции" };
                var message = Descendants(view).OfType<TextBlock>().Single(t => Equals(t.Tag, "validation:/sonar/scanner/timeout"));
                Assert.Equal("некорректное значение.", message.Text);
                var input = Descendants(view).OfType<TextBox>().Single(t => Equals(t.Tag, "/sonar/scanner/timeout"));
                input.Text = "30s";
                input.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, 0, input, null)
                    { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });
                Assert.Equal("", message.Text);
                Assert.Equal(Visibility.Collapsed, message.Visibility);
                Assert.Contains("30s", documents.Get(config).Draft);
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void BooleanUnsetRemovesFieldRatherThanWritingFalse()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-unset-view-" + Guid.NewGuid());
            Directory.CreateDirectory(root);
            try
            {
                var config = Path.Combine(root, "v8ci.yaml");
                File.WriteAllText(config, "version: 2\nrelease: {publish: {gitlab: {insecure_skip_tls_verify: true, request_timeout: 30s}}}\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Интеграции" };
                var checkbox = Descendants(view).OfType<CheckBox>().Single();
                checkbox.IsChecked = null;
                checkbox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var form = new ConfigurationForm(documents, config, "orchestrator");
                var gitlab = Assert.IsType<System.Text.Json.Nodes.JsonObject>(form.ReadValue(["release", "publish", "gitlab"]));
                Assert.False(gitlab.ContainsKey("insecure_skip_tls_verify"));
                Assert.Equal("30s", gitlab["request_timeout"]!.GetValue<string>());
                Assert.True(documents.Get(config).NeedsDiffApproval);
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void SelectingExecInActualFormCreatesDetailedStepAndParallelIsDisabled()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-pipeline-view-" + Guid.NewGuid());
            Directory.CreateDirectory(root);
            try
            {
                var config = Path.Combine(root, "v8ci.yaml");
                File.WriteAllText(config, "version: 2\npipelines:\n  ci:\n    - v8.prepare\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Конвейер" };
                view.Measure(new Size(800, 900)); view.Arrange(new Rect(0, 0, 800, 900));
                Assert.DoesNotContain(Descendants(view).OfType<CheckBox>(), c => Equals(c.Content, "Параллельное выполнение тестов"));
                Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, "exec")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "В начало результата")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var form = new ConfigurationForm(documents, config, "orchestrator");
                Assert.Equal(new[] { "v8.prepare", "exec" }, new PipelineDraft(form, "ci").Steps.Select(step => step.Kind));
                Assert.Contains(Descendants(view).OfType<TextBlock>(), t => t.Text == "Программа");
                Assert.DoesNotContain(Descendants(view).OfType<TextBlock>(), t => t.Text == "Повторы");
            }
            finally { Directory.Delete(root, true); }
        });
    }
    [Fact]
    public void VaStepDisplaysBothTagEditorsAndWritesDraft()
    {
        Sta.Run(() =>
        {
            var root = Directory.CreateTempSubdirectory("v8-ci-va-editors-").FullName;
            try
            {
                var config = Path.Combine(root, "v8ci.yaml");
                File.WriteAllText(config, "version: 2\npipelines: {ci: [{step: v8.test.va}]}\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var view = new ConfigurationFormView {Documents = documents, Section = "Конвейер"};
                Commit(Editor(view, "VA 1 · Включить теги"), "sales,stock");
                Commit(Editor(view, "VA 1 · Исключить теги"), "slow");
                var form = new ConfigurationForm(documents, config, "orchestrator");
                Assert.Equal("sales,stock", form.ReadValue(["pipelines", "ci", "0", "tag"])!.GetValue<string>());
                Assert.Equal("slow", form.ReadValue(["pipelines", "ci", "0", "untag"])!.GetValue<string>());
                Assert.DoesNotContain(Descendants(view).OfType<CheckBox>(), input => Equals(input.Content, "Параллельное выполнение тестов"));
            }
            finally {Directory.Delete(root, true);}
        });
    }

    [Fact]
    public async Task EditingVanessaDoesNotReplacePressedAddStreamButton()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-va-click-").FullName;
        try
        {
            await Sta.RunAsync(async () =>
            {
                var config = Path.Combine(root, "v8ci.yaml");
                File.WriteAllText(config, """
                    version: 2
                    pipelines:
                      ci:
                        steps:
                          - { id: prepare, step: v8.prepare }
                          - { id: vanessa-1, step: v8.test.va, needs: [prepare] }
                    """);
                var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), config, CancellationToken.None,
                    preferencesRoot: Path.Combine(root, "preferences"));
                var view = new ConfigurationFormView { Documents = documents, Section = "Конвейер" };
                var designer = Descendants(view).OfType<PipelineDesigner>().Single();
                designer.SelectStage("vanessa-1");
                var pressed = true;
                designer.IsPointerPressed = () => pressed;
                Button AddStream() => Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "+ Добавить поток"));
                var target = AddStream();

                Commit(Editor(view, "VA 1 · Включить теги"), "sales");
                await Task.Delay(70);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);

                var form = new ConfigurationForm(documents, config, "orchestrator");
                Assert.Equal("sales", form.ReadValue(["pipelines", "ci", "steps", "1", "tag"])!.GetValue<string>());
                Assert.Same(target, AddStream());
                pressed = false;
                target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(70);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Assert.Equal(2, new PipelineDraft(form, "ci").Steps.Count(step => step.Kind == "v8.test.va"));
                Assert.Equal("sales", Editor(view, "VA 1 · Включить теги").Text);
            });
        }
        finally { Directory.Delete(root, true); }
    }

    private static TextBox Editor(DependencyObject view, string name) =>
        Descendants(view).OfType<TextBox>().Single(input => System.Windows.Automation.AutomationProperties.GetName(input) == name);

    private static void Commit(TextBox input, string value)
    {
        input.Text = value;
        input.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, 0, input, null)
            { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        yield return node;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var item in Descendants(child)) yield return item;
    }
}

public sealed class PipelineDesignerViewTests
{
    [Theory]
    [InlineData("{step: v8.prepare}", "должен быть указан идентификатор id")]
    [InlineData("{id: '', step: v8.prepare}", "должен быть указан идентификатор id")]
    [InlineData("{id: same, step: v8.prepare}, {id: same, step: v8.syntax}", "должны быть уникальны")]
    public async Task ExpandedPipelineWithInvalidStageIdShowsDiagnostic(string step, string diagnostic)
    {
        var root = Directory.CreateTempSubdirectory("v8ci-designer-invalid-id-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(path, $"version: 2\npipelines:\n  ci:\n    steps: [{step}]\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Sta.Run(() =>
            {
                var view = new PipelineDesigner(new ConfigurationForm(documents, path, "orchestrator"));
                Assert.Contains(Descendants(view).OfType<TextBlock>(), text =>
                    text.Text.Contains(diagnostic, StringComparison.Ordinal));
                Assert.False(documents.IsDirty);
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    [Trait("Category", "Packaging")]
    public async Task SchemeCheckUsesTheDraftAndResetsAfterAnEdit()
    {
        var binary = Path.Combine(Environment.GetEnvironmentVariable("V8CI_GUI_PUBLISH_DIR")
            ?? throw new InvalidOperationException("Set V8CI_GUI_PUBLISH_DIR."), "v8-ci.exe");
        var root = Directory.CreateTempSubdirectory("v8ci-designer-check-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            const string yaml = """
                version: 2
                infobase: {type: file}
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: syntax, step: v8.syntax, needs: [prep]}
                      - {id: cleanup, step: v8.cleanup}
                """;
            await File.WriteAllTextAsync(path, yaml);
            await Sta.RunAsync(async () =>
            {
                var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
                var environment = await V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(documents, root, CancellationToken.None);
                using var run = new V8Ci.Gui.Views.RunViewModel(documents, environment, binary);
                var view = new ConfigurationFormView { RunContext = run, Documents = documents, Section = "Конвейер" };
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                var window = new Window { Content = view, Width = 1280, Height = 880, ShowInTaskbar = false };
                try
                {
                    window.Show();
                    await Check("Схема корректна. План выполнения построен");
                    var designer = Descendants(view).OfType<PipelineDesigner>().Single();
                    var pointerPressed = true;
                    designer.IsPointerPressed = () => pointerPressed;
                    environment.Set("SCHEME_TEST_VALUE", V8Ci.Gui.Security.EnvValueKind.Value, "first");
                    await WaitFor(() => HasText("Схема изменена. Проверьте ещё раз"));
                    pointerPressed = false;
                    await Check("Схема корректна. План выполнения построен");
                    FindButton("Проверить схему").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    environment.Set("SCHEME_TEST_VALUE", V8Ci.Gui.Security.EnvValueKind.Value, "second");
                    await WaitFor(() => HasText("Схема изменена. Проверьте ещё раз"));
                    await Check("Схема корректна. План выполнения построен");
                    if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } output)
                        RunDesignReviewTests.Capture(view, output, "scheme-check-success", (int)view.ActualWidth, 1);
                    documents.SetDraft(path, yaml.Replace("needs: [prep]", "needs: [unknown]"));
                    await WaitFor(() => HasText("Схема изменена. Проверьте ещё раз"));
                    await Check("Схема требует исправлений");
                    var go = FindButton("Перейти к этапу Синтаксис");
                    Assert.NotNull(go);
                    var canvas = Descendants(view).OfType<Canvas>().Single(item => item.Children.OfType<Button>().Any());
                    Assert.Equal(new Thickness(2), canvas.Children.OfType<Button>().Single(button => Equals(button.Tag, "syntax")).BorderThickness);
                    if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } errorsOutput)
                        RunDesignReviewTests.Capture(view, errorsOutput, "scheme-check-errors", (int)view.ActualWidth, 1);
                    go.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.NotNull(FindButton("Копировать v8.syntax"));
                    window.Width = 940;
                    window.UpdateLayout();
                    Assert.True(FindButton("Проверить схему").IsVisible);
                    FindButton("Закрыть результаты проверки").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.False(HasText("Схема требует исправлений"));

                    documents.SetDraft(path, yaml.Replace("version: 2", ""));
                    await Check("добавьте version: 2 в начало v8ci.yaml");

                    documents.SetDraft(path, yaml.Replace("infobase: {type: file}", ""));
                    await Check("Настройте подключение к информационной базе в разделе «Проект»");
                    Assert.False(HasText("configuration requires an infobase"));
                    if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } profileOutput)
                        RunDesignReviewTests.Capture(view, profileOutput, "scheme-check-missing-infobase", (int)view.ActualWidth, 1);

                    documents.SetDraft(path, """
                        version: 2
                        infobase: {type: file}
                        pipelines:
                          ci:
                            steps:
                              - {id: prep, step: v8.prepare}
                              - {id: unit, step: v8.test.yaxunit, needs: [prep]}
                              - {id: report, step: report.publish}
                              - {id: gate, step: gateway, phase: result, name: "Допуск к сборке", needs: [unit, report], then: [build]}
                              - {id: build, step: v8.make.cf}
                              - {id: cleanup, step: v8.cleanup}
                        """);
                    await Check("У этапа «YAxUnit» несколько выходов");
                    Assert.True(HasText("«Допуск к сборке», «Отчёты Allure»"));
                    Assert.NotNull(FindButton("Перейти к этапу YAxUnit"));
                    pointerPressed = true;
                    documents.SetDraft(path, "pipelines: [");
                    await WaitFor(() => HasText("Схема изменена. Проверьте ещё раз"));
                    pointerPressed = false;
                    await WaitFor(() => HasText("Исправьте YAML в редакторе файла"));
                    Assert.Equal(yaml, File.ReadAllText(path));
                }
                finally { window.Close(); }

                async Task Check(string expected)
                {
                    FindButton("Проверить схему").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitFor(() => HasText(expected));
                }

                bool HasText(string text) => Descendants(view).OfType<TextBlock>().Any(label => label.Text.Contains(text, StringComparison.Ordinal));
                Button FindButton(string name) => Descendants(view).OfType<Button>().Single(button =>
                    System.Windows.Automation.AutomationProperties.GetName(button) == name);
                async Task WaitFor(Func<bool> condition)
                {
                    for (var attempt = 0; attempt < 120 && !condition(); attempt++) await Task.Delay(50);
                    Assert.True(condition(), string.Join(" · ", Descendants(view).OfType<TextBlock>().Select(block => block.Text)));
                }
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ExternalCommandCanPickProgramAndWorkingDirectory()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-designer-exec-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            const string yaml = """
                version: 2
                default_pipeline: ci
                pipelines:
                  ci:
                    steps:
                      - {id: script, step: exec, command: old.exe}
                """;
            await File.WriteAllTextAsync(path, yaml);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Sta.Run(() =>
            {
                var form = new ConfigurationForm(documents, path, "orchestrator");
                var calls = new List<(string? Value, bool Folder)>();
                var view = new PipelineDesigner(form)
                {
                    PathPicker = (document, current, folder) =>
                    {
                        Assert.Equal(path, document);
                        calls.Add((current, folder));
                        return calls.Count == 1 ? null : Path.Combine(root, folder ? "data" : "tool.exe");
                    }
                };
                Button Browse(string caption) => Descendants(view).OfType<Button>().Single(button => Equals(button.ToolTip, caption));
                Click(Browse("Выбрать программу"));
                Assert.False(documents.IsDirty);
                Click(Browse("Выбрать программу"));
                Click(Browse("Выбрать рабочую папку"));
                var draft = new PipelineDraft(form, "ci");
                Assert.Equal(new (string?, bool)[] { ("old.exe", false), ("old.exe", false), ("", true) }, calls);
                Assert.Equal("tool.exe", draft.ReadSetting("script", "command")?.ToString());
                Assert.Equal("data", draft.ReadSetting("script", "cwd")?.ToString());
                Assert.Contains(Descendants(view).OfType<TextBlock>(), hint => hint.Text.Contains("--output", StringComparison.Ordinal));
                var arguments = Descendants(view).OfType<TextBox>().Single(box =>
                    System.Windows.Automation.AutomationProperties.GetName(box) == "Аргументы");
                Assert.Equal(3, arguments.MinLines);
                arguments.Text = "  padded  \r\n\r\nlast\r\n";
                arguments.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(
                    System.Windows.Input.Keyboard.PrimaryDevice, 0, arguments, null)
                    { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });
                Assert.Equal(new[] { "  padded  ", "", "last", "" },
                    Assert.IsType<System.Text.Json.Nodes.JsonArray>(draft.ReadSetting("script", "args"))
                        .Select(value => value!.GetValue<string>()));
                TextBox Input(string field) => Descendants(view).OfType<TextBox>().Single(box =>
                    System.Windows.Automation.AutomationProperties.GetAutomationId(box) == $"exec-script-{field}");
                var window = new Window { Content = view, Width = 900, Height = 750, ShowInTaskbar = false };
                try
                {
                    window.Show();
                    var command = Input("command");
                    var oldFolder = Input("cwd");
                    command.Text = "changed.exe";
                    command.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(
                        System.Windows.Input.Keyboard.PrimaryDevice, 0, command, oldFolder)
                        { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });
                    view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Assert.NotSame(oldFolder, Input("cwd"));
                    Assert.True(Input("cwd").IsFocused);
                    Assert.Equal("changed.exe", draft.ReadSetting("script", "command")?.ToString());
                }
                finally { window.Close(); }
                Assert.Equal(yaml, File.ReadAllText(path));
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LegacyParallelPipelineDrawsChecksAndFollowUpStagesBelowPreparation()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-designer-layout-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            const string yaml = """
                version: 2
                default_pipeline: ci-linux
                pipelines:
                  ci-linux:
                    - v8.prepare
                    - {step: v8.syntax, needs: [v8.prepare], timeout: 20m}
                    - {step: v8.test.yaxunit, needs: [v8.prepare]}
                    - {step: v8.test.va, needs: [v8.test.yaxunit], tag: Поступление1}
                    - {step: v8.test.va, needs: [v8.test.yaxunit], tag: Поступление2}
                    - sonar.scan
                    - report.publish
                    - v8.make.cf
                    - v8.make.cfe
                    - release.publish
                    - notify.send
                    - v8.cleanup
                  sonar-first:
                    - sonar.scan
                    - v8.prepare
                    - v8.syntax
                    - v8.cleanup
                """;
            await File.WriteAllTextAsync(path, yaml);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Sta.Run(() =>
            {
                var form = new ConfigurationForm(documents, path, "orchestrator");
                var view = new PipelineDesigner(form);
                var canvas = Assert.IsType<Canvas>(Descendants(view).OfType<ScrollViewer>().Single(scroll => scroll.Content is Canvas).Content);
                Point Position(string label)
                {
                    var card = canvas.Children.OfType<Button>().Single(button =>
                        System.Windows.Automation.AutomationProperties.GetName(button) == label);
                    return new Point(Canvas.GetLeft(card) + card.Width / 2, Canvas.GetTop(card));
                }
                var start = Position("Подготовка базы");
                var syntax = Position("Синтаксис");
                var unit = Position("YAxUnit");
                var vanessa = Position("Vanessa 1");
                var sonar = Position("SonarQube");
                var report = Position("Отчеты Allure");
                var cf = Position("Сборка CF");
                var cfe = Position("Сборка CFE");
                var publication = Position("Публикация");
                var notification = Position("Уведомление");
                var cleanup = Position("Очистка после сборки");
                Assert.True(start.Y < syntax.Y && syntax.Y == unit.Y && sonar.Y == unit.Y);
                Assert.True(unit.Y < vanessa.Y && vanessa.Y < report.Y && report.Y < cf.Y && cf.Y < cfe.Y &&
                    cfe.Y < publication.Y && publication.Y < notification.Y && notification.Y < cleanup.Y);
                Assert.All(new[] { cf, cfe, publication, notification }, position => Assert.Equal(report.X, position.X));
                Assert.Equal(start.X, report.X);
                Assert.Equal(new[] { "Подготовка", "Проверки", "Результат", "Завершение" },
                    canvas.Children.OfType<TextBlock>().Where(text => text.Text != "Нет блоков").Select(text => text.Text));
                var gateway = Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, "gateway"));
                var palette = Assert.IsType<StackPanel>(gateway.Parent);
                var preparation = palette.Children.OfType<TextBlock>().Single(text => text.Text == "Подготовка");
                Assert.True(palette.Children.IndexOf(gateway) < palette.Children.IndexOf(preparation));
                var gatewayIcon = Assert.Single(Descendants(gateway).OfType<Viewbox>());
                Assert.Equal(19d, gatewayIcon.Width);
                Assert.Equal(2, Assert.IsType<Grid>(gatewayIcon.Child).Children.OfType<System.Windows.Shapes.Path>().Count());
                Assert.Contains(Descendants(view).OfType<TextBlock>(), text => text.Text == "Клонирование репозитория");
                Assert.DoesNotContain(canvas.Children.OfType<System.Windows.Shapes.Polyline>(),
                    line => line.Points.Any(point => point.Y > cleanup.Y + 54));
                Assert.False(documents.IsDirty);
                Assert.Equal(yaml, File.ReadAllText(path));

                form.SetValue(["scheduling", "max_parallel"], System.Text.Json.Nodes.JsonValue.Create(1));
                view.Open(form);
                canvas = Assert.IsType<Canvas>(Descendants(view).OfType<ScrollViewer>().Single(scroll => scroll.Content is Canvas).Content);
                Assert.True(Position("Синтаксис").Y < Position("YAxUnit").Y);
                Assert.True(Position("YAxUnit").Y < Position("Vanessa 1").Y);
                Assert.True(Position("Vanessa 1").Y < Position("SonarQube").Y);
                form.Remove(["scheduling"]);
                view.Open(form);
                canvas = Assert.IsType<Canvas>(Descendants(view).OfType<ScrollViewer>().Single(scroll => scroll.Content is Canvas).Content);

                if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } output)
                {
                    view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                    view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                    view.Background = (Brush)view.FindResource("SurfaceBrush");
                    view.Foreground = (Brush)view.FindResource("TextBrush");
                    view.FontFamily = new FontFamily("Segoe UI");
                    foreach (var width in new[] { 1170, 1700 })
                    {
                        view.Measure(new(width, double.PositiveInfinity));
                        view.Arrange(new(0, 0, width, view.DesiredSize.Height));
                        view.UpdateLayout();
                        RunDesignReviewTests.Capture(view, output, $"pipeline-ci-linux-{width}", width, 1);
                    }
                }
                var legacyCleanup = new PipelineDraft(form, "ci-linux").Steps.Single(step => step.Kind == "v8.cleanup");
                view.SelectStage(legacyCleanup.Id);
                var delete = Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "Удалить этап"));
                Assert.True(delete.IsEnabled);
                Click(delete);
                Assert.DoesNotContain(new PipelineDraft(form, "ci-linux").Steps, step => step.Kind == "v8.cleanup");
                Assert.Null(form.ReadValue(["cleanup", "enabled"]));
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, "v8.cleanup")));
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "Очистка после сборки")));
                Assert.Equal("v8.cleanup", new PipelineDraft(form, "ci-linux").Steps.Last().Kind);
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "↶")));
                Assert.DoesNotContain(new PipelineDraft(form, "ci-linux").Steps, step => step.Kind == "v8.cleanup");
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "↶")));
                Assert.Contains(new PipelineDraft(form, "ci-linux").Steps, step => step.Kind == "v8.cleanup");
                view.ChoosePipeline("sonar-first");
                canvas = Assert.IsType<Canvas>(Descendants(view).OfType<ScrollViewer>().Single(scroll => scroll.Content is Canvas).Content);
                Assert.True(Position("Подготовка базы").Y < Position("SonarQube").Y);
                var legacy = new PipelineDraft(form, "sonar-first").Steps;
                Assert.Contains(legacy[0].Id, legacy[1].Needs);
                Assert.Equal(yaml, File.ReadAllText(path));
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("pipelines: {}\n")]
    [InlineData("syntax: {}\n")]
    [InlineData("version: 2\npipelines: {}\n")]
    public async Task TemplateAndRemovalKeepDefaultAndAllowAnEmptyList(string? initialConfig)
    {
        var root = Directory.CreateTempSubdirectory("v8ci-designer-template-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            if (initialConfig is not null) await File.WriteAllTextAsync(path, initialConfig);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Sta.Run(() =>
            {
                var form = new ConfigurationForm(documents, path, "orchestrator");
                var view = new PipelineDesigner(form);
                view.CreatePipelineFromTemplate("ci-template");
                Assert.Equal(2, form.Document.SchemaVersion);
                Assert.StartsWith("version: 2", form.Document.Draft);
                if (initialConfig is null) Assert.False(File.Exists(path));
                view.CreatePipelineFromTemplate("another");
                view.CopyPipeline("ci-template", "copy");
                Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
                    form.ReadValue(["pipelines", "ci-template"]), form.ReadValue(["pipelines", "copy"])));
                form.SetValue(["pipelines", "copy", "description"], System.Text.Json.Nodes.JsonValue.Create("Независимая копия"));
                Assert.NotEqual("Независимая копия", form.ReadValue(["pipelines", "ci-template", "description"])?.ToString());
                view.RemovePipeline("copy");
                view.ChoosePipeline("ci-template");
                Assert.Equal("ci-template", form.ReadValue(["default_pipeline"])?.ToString());
                var template = new PipelineDraft(form, "ci-template");
                Assert.Equal(new[] { "v8.prepare", "v8.test.va", "v8.syntax", "v8.test.yaxunit", "report.publish", "v8.cleanup" },
                    template.Steps.Select(step => step.Kind));
                Assert.All(template.Steps.Skip(1).Take(3), step => Assert.Equal("prepare", Assert.Single(step.Needs)));
                Assert.Contains(Descendants(view).OfType<Button>(), button =>
                    System.Windows.Automation.AutomationProperties.GetName(button) == "Копировать v8.prepare");
                var stage = Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, "v8.make.cf"));
                Click(stage);
                Assert.DoesNotContain(Descendants(view).OfType<Button>(), button => Equals(button.Content, "↓ После Синтаксис"));
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "В начало результата")));
                var build = template.Steps.Single(step => step.Kind == "v8.make.cf");
                Assert.Contains(build.Id, template.Steps.Single(step => step.Kind == "report.publish").Needs);
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, "release.publish")));
                Assert.DoesNotContain(Descendants(view).OfType<Button>(), button => Equals(button.Content, "В начало результата"));
                Assert.Throws<InvalidOperationException>(() => template.Insert("release.publish", PipelineDraft.ResultStart));
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "↓ После Сборка CF")));
                var publication = template.Steps.Single(step => step.Kind == "release.publish");
                Assert.Throws<InvalidOperationException>(() => template.Move(build.Id, publication.Id));
                Assert.Throws<InvalidOperationException>(() => template.Insert("v8.make.cfe", publication.Id));
                var cfe = template.Insert("v8.make.cfe", build.Id);
                Assert.Throws<InvalidOperationException>(() => template.Move(publication.Id, build.Id));
                Assert.Throws<InvalidOperationException>(() => template.Move(cfe, publication.Id));
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, "sonar.scan")));
                var branch = Descendants(view).OfType<Button>().First(button =>
                    System.Windows.Automation.AutomationProperties.GetName(button) == "Вставить рядом как параллельную проверку");
                Click(branch);
                Assert.Equal("sonar.scan", template.Steps[1].Kind);
                Assert.Equal("prepare", Assert.Single(template.Steps[1].Needs));
                view.SelectStage("vanessa-1");
                var dependencies = Descendants(view).OfType<ComboBox>().Single(box =>
                    System.Windows.Automation.AutomationProperties.GetName(box) == "Запускать блок после");
                Assert.DoesNotContain(dependencies.Items.Cast<KeyValuePair<string, string>>(), option => option.Key == "report-publish");
                dependencies.SelectedValue = "syntax";
                Assert.Equal("syntax", template.Predecessor("vanessa-1"));
                dependencies = Descendants(view).OfType<ComboBox>().Single(box =>
                    System.Windows.Automation.AutomationProperties.GetName(box) == "Запускать блок после");
                dependencies.SelectedValue = "prepare";
                Assert.Equal("prepare", template.Predecessor("vanessa-1"));
                Assert.Equal("prepare", template.Predecessor("syntax"));
                Assert.Equal("prepare", template.Predecessor("yaxunit"));
                var window = new Window { Content = view, Width = 1170, Height = 940,
                    Left = -10000, Top = -10000, ShowInTaskbar = false };
                try
                {
                    window.Show();
                    view.UpdateLayout();
                    var picker = Descendants(view).OfType<Button>().Single(button =>
                        System.Windows.Automation.AutomationProperties.GetName(button) == "Выбрать конвейер");
                    Click(picker);
                    var popup = Descendants(view).OfType<Popup>().Single();
                    Assert.True(popup.IsOpen);
                    var options = Descendants(popup.Child).OfType<Button>().ToArray();
                    Assert.Contains(options, button => System.Windows.Automation.AutomationProperties.GetName(button) == "ci-template · по умолчанию");
                    Assert.Equal("＋ По шаблону", options[^1].Content);
                    Click(options.Single(button => Equals(button.Content, "⋯")));
                    var remove = options.Single(button => Equals(button.Content, "Удалить конвейер…"));
                    Assert.True(remove.IsVisible);
                    _ = view.Dispatcher.BeginInvoke(() =>
                    {
                        var confirmation = window.OwnedWindows.Cast<Window>().Single();
                        Assert.Contains(Descendants(confirmation).OfType<TextBlock>(), text => text.Text == "Удалить конвейер «ci-template»?");
                        Assert.Contains(Descendants(confirmation).OfType<TextBlock>(), text => text.Text == "«another» станет конвейером по умолчанию.");
                        Click(Descendants(confirmation).OfType<Button>().Single(button => Equals(button.Content, "Удалить")));
                    }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Click(remove);
                }
                finally { window.Close(); }
                Assert.Equal("another", form.ReadValue(["default_pipeline"])?.ToString());
                view.RemovePipeline("another");
                Assert.Null(form.ReadValue(["default_pipeline"]));
                Assert.Empty(Assert.IsType<System.Text.Json.Nodes.JsonObject>(form.ReadValue(["pipelines"])));
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task DesignerInteractionsTargetOneBranchAndUseAllTwelveIcons()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8ci-designer-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(path, "version: 2\ndefault_pipeline: ci\ninfobase: {type: server}\npipelines:\n  ci:\n    description: Проверки\n    steps:\n      - {id: prep, step: v8.prepare}\n      - {id: syntax, step: v8.syntax, needs: [prep]}\n      - {id: unit, step: v8.test.yaxunit, needs: [prep]}\n      - {id: report, step: report.publish, needs: [syntax, unit]}\n      - {id: cleanup, step: v8.cleanup}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Sta.Run(() =>
            {
                var form = new ConfigurationForm(documents, path, "orchestrator");
                var view = new PipelineDesigner(form);
                Assert.Equal(12, Descendants(view).OfType<Button>().Count(button => button.Tag is string kind && PipelineEditor.Kinds.Contains(kind)));
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, "v8.test.va")));
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "↓ После Синтаксис")));
                var draft = new PipelineDraft(form, "ci");
                var stream = Assert.Single(draft.Steps, step => step.Kind == "v8.test.va");
                Assert.Equal("syntax", draft.Predecessor(stream.Id));
                Assert.Equal("prep", draft.Predecessor("unit"));
                Assert.Contains(stream.Block!, draft.Steps.Single(step => step.Id == "report").Needs);
                Assert.All(Descendants(view).OfType<Image>(), image => Assert.NotNull(image.Source));
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "↶")));
                Assert.DoesNotContain(new PipelineDraft(form, "ci").Steps, step => step.Kind == "v8.test.va");
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "↷")));
                Assert.Equal("syntax", new PipelineDraft(form, "ci").Predecessor(stream.Id));
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, "v8.test.va")));
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "↓ После YAxUnit")));
                var secondBlock = new PipelineDraft(form, "ci").Steps.Single(step => step.Kind == "v8.test.va" && step.Id != stream.Id).Block!;
                view.SelectStage(secondBlock);
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "+ Добавить поток")));
                var secondStreams = new PipelineDraft(form, "ci").Steps.Where(step => step.Block == secondBlock).ToArray();
                Assert.Equal(2, secondStreams.Length);
                var configured = new PipelineDraft(form, "ci");
                configured.SetSetting(secondStreams[0].Id, "tag", System.Text.Json.Nodes.JsonValue.Create("Продажи"));
                configured.SetProfileDatabase(secondStreams[0].Id, "", "otus_va_sales");
                configured.SetSetting(secondStreams[1].Id, "tag", System.Text.Json.Nodes.JsonValue.Create("Закупки"));
                configured.SetProfileDatabase(secondStreams[1].Id, "", "otus_va_buy");
                view.SelectStage(secondBlock);
                Assert.Contains(Descendants(view).OfType<ComboBox>(), combo => Equals(combo.SelectedValue, "unit"));
                Assert.Contains(Descendants(view).OfType<TextBox>(), input =>
                    System.Windows.Automation.AutomationProperties.GetName(input) == "VA 2 · Включить теги");
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                view.Background = (Brush)view.FindResource("SurfaceBrush");
                view.Foreground = (Brush)view.FindResource("TextBrush");
                view.FontFamily = new FontFamily("Segoe UI");
                view.FontSize = 14;
                var scroll = Descendants(view).OfType<ScrollViewer>().Single(candidate => candidate.Content is Canvas);
                var drawing = Assert.IsType<Canvas>(scroll.Content);
                var baseline = 0d;
                foreach (var width in new[] { 840, 1170, 1920 })
                {
                    view.Measure(new(width, double.PositiveInfinity));
                    view.Arrange(new(0, 0, width, view.DesiredSize.Height));
                    view.UpdateLayout();
                    var renderedWidth = drawing.TransformToAncestor(view).TransformBounds(new Rect(drawing.RenderSize)).Width;
                    if (width == 1170) baseline = renderedWidth;
                    if (width == 1920) Assert.InRange(renderedWidth, baseline - 1, drawing.Width + 1);
                    Assert.InRange(scroll.ScrollableWidth, 0, 1);
                    Assert.InRange(scroll.ScrollableHeight, 0, 1);
                    if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } folder)
                    {
                        foreach (var scale in new[] { 1d, 1.25, 1.5 })
                            RunDesignReviewTests.Capture(view, folder, $"pipeline-{width}", width, scale);
                    }
                }
                if (Environment.GetEnvironmentVariable("V8CI_TEST_PIPELINE_RENDER") is { } output)
                {
                    view.SelectStage(stream.Block!);
                    view.Measure(new Size(1170, 1000));
                    view.Arrange(new Rect(0, 0, 1170, 1000));
                    view.UpdateLayout();
                    var bitmap = new RenderTargetBitmap(1170, 1000, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(view);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(output);
                    encoder.Save(file);
                }
                var page = new ScrollViewer { Content = view, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                // Size the WPF viewport independently of the CI desktop's window limits.
                page.Width = 1170;
                page.Height = 940;
                var window = new Window { Content = new Canvas { Children = { page } }, Width = 800, Height = 600,
                    Left = -10000, Top = -10000, ShowInTaskbar = false };
                try
                {
                    window.Show();
                    view.SelectStage(secondBlock);
                    Pump();
                    form.SetValue(["profiles", "alternate"], System.Text.Json.Nodes.JsonNode.Parse("""{"infobase":{"type":"server"}}"""));
                    view.Open(form);
                    Pump();
                    var originalSplitter = Assert.Single(Descendants(view).OfType<GridSplitter>());
                    var splitterY = originalSplitter.TranslatePoint(new Point(), page).Y;
                    Descendants(view).OfType<ComboBox>().Single(item =>
                        System.Windows.Automation.AutomationProperties.GetName(item) == "Серверный профиль").SelectedValue = "alternate";
                    Pump();
                    Assert.Same(originalSplitter, Assert.Single(Descendants(view).OfType<GridSplitter>()));
                    Assert.Equal(splitterY, originalSplitter.TranslatePoint(new Point(), page).Y, 2);
                    var graph = Descendants(view).OfType<ScrollViewer>().Single(candidate => candidate.Content is Canvas);
                    Assert.DoesNotContain(Descendants(view).OfType<CheckBox>(),
                        item => item.Content?.ToString()?.Contains("Очистка после сборки", StringComparison.Ordinal) == true);
                    var footer = Descendants(view).OfType<TextBox>().Single(item =>
                        System.Windows.Automation.AutomationProperties.GetName(item) == "Лимит параллельных задач");
                    var shortTop = footer.TranslatePoint(new Point(), page).Y;
                    page.Height = 1250;
                    Pump();
                    Assert.True(footer.TranslatePoint(new Point(), page).Y > shortTop + 220);
                    Assert.InRange(footer.TranslatePoint(new Point(0, footer.ActualHeight), page).Y, 0, page.ViewportHeight);
                    if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } tallOutput)
                        RunDesignReviewTests.Capture(page, tallOutput, "pipeline-tall-window", (int)page.ActualWidth, 1);
                    var canvas = Assert.IsType<Canvas>(graph.Content);
                    var initialScale = ((ScaleTransform)canvas.LayoutTransform).ScaleX;
                    Click(Descendants(view).OfType<Button>().Single(button => Equals(button.ToolTip, "Увеличить масштаб")));
                    Pump();
                    var zoom = ((ScaleTransform)canvas.LayoutTransform).ScaleX;
                    Assert.True(zoom > initialScale);
                    view.SelectStage(secondBlock);
                    Pump();
                    canvas = Assert.IsType<Canvas>(graph.Content);
                    Assert.Equal(zoom, ((ScaleTransform)canvas.LayoutTransform).ScaleX, 3);
                    Click(Descendants(view).OfType<Button>().Single(button => Equals(button.ToolTip, "Уменьшить масштаб")));
                    Pump();
                    Assert.Equal(initialScale, ((ScaleTransform)canvas.LayoutTransform).ScaleX, 3);
                    Click(Descendants(view).OfType<Button>().Single(button => Equals(button.ToolTip, "Вписать схему")));
                    Pump();
                    Assert.InRange(graph.ScrollableWidth, 0, 1);
                    Assert.InRange(graph.ScrollableHeight, 0, 1);
                    TextBox Input(string caption) => Descendants(view).OfType<TextBox>().Single(input =>
                        System.Windows.Automation.AutomationProperties.GetName(input) == caption);
                    var tags = Input("VA 1 · Включить теги");
                    Assert.True(tags.Focus());
                    tags.Text = "Продажи и склад";
                    Assert.True(tags.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next)));
                    Pump();
                    Assert.Equal("Продажи и склад", new PipelineDraft(form, "ci").ReadSetting(secondStreams[0].Id, "tag")?.ToString());
                    Assert.True(Input("VA 1 · Исключить теги").IsKeyboardFocused);

                    for (var index = 0; index < 7; index++)
                        Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "+ Добавить поток")));
                    page.Height = 720;
                    Pump();
                    var properties = PropertiesScroll();
                    Assert.Equal(Visibility.Visible, properties.ComputedVerticalScrollBarVisibility);
                    var header = StageHeader("Vanessa 2");
                    var headerTop = header.TranslatePoint(new Point(), page).Y;
                    properties.ScrollToBottom();
                    Pump();
                    Assert.True(properties.VerticalOffset > 0);
                    Assert.Equal(headerTop, header.TranslatePoint(new Point(), page).Y, 2);
                    var splitter = Descendants(view).OfType<GridSplitter>().Single();
                    var priorHeight = properties.ActualHeight;
                    splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                    splitter.RaiseEvent(new DragDeltaEventArgs(0, -100) { RoutedEvent = Thumb.DragDeltaEvent });
                    splitter.RaiseEvent(new DragCompletedEventArgs(0, -100, false) { RoutedEvent = Thumb.DragCompletedEvent });
                    Pump();
                    Assert.InRange(properties.ActualHeight, priorHeight + 99, priorHeight + 101);
                    Assert.InRange(header.TranslatePoint(new Point(), page).Y, headerTop - 101, headerTop - 99);
                    Assert.True(header.TranslatePoint(new Point(0, header.ActualHeight), properties).Y <= 0);
                    var resizedHeight = properties.ActualHeight;
                    if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } splitOutput)
                        RunDesignReviewTests.Capture(page, splitOutput, "pipeline-properties-nine-streams", (int)page.ActualWidth, 1);
                    view.SelectStage("syntax");
                    Pump();
                    Assert.Equal(Visibility.Collapsed, PropertiesScroll().ComputedVerticalScrollBarVisibility);
                    Assert.InRange(PropertiesScroll().ActualHeight, resizedHeight - 1, resizedHeight + 1);
                    StageHeader("Синтаксис");
                    Assert.InRange(Descendants(view).OfType<TextBox>().Single(item =>
                        System.Windows.Automation.AutomationProperties.GetName(item) == "Лимит параллельных задач")
                        .TranslatePoint(new Point(), page).Y, 0, page.ViewportHeight);

                    ScrollViewer PropertiesScroll() => Descendants(view).OfType<ScrollViewer>().Single(item =>
                        System.Windows.Automation.AutomationProperties.GetName(item) == "Свойства этапа");

                    DockPanel StageHeader(string name)
                    {
                        var stageHeader = Descendants(view).OfType<DockPanel>().Single(item =>
                            System.Windows.Automation.AutomationProperties.GetAutomationId(item) == "PipelineStageHeader");
                        Assert.Contains(Descendants(stageHeader).OfType<TextBlock>(), item => item.Text == name && item.ActualHeight > 0);
                        return stageHeader;
                    }
                }
                finally { window.Close(); }

                void Pump() => view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task GatewayLinksStaySeparateAndInputsStayCompact()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-layout-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(path, """
                version: 2
                infobase: {type: file}
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: syntax, step: v8.syntax, needs: [prep]}
                      - {id: check, step: gateway, phase: checks, name: "Проверка синтаксиса", needs: [syntax], then: [unit], else: [va]}
                      - {id: unit, step: v8.test.yaxunit}
                      - {id: va1, step: v8.test.va, block: va}
                      - {id: va2, step: v8.test.va, block: va}
                      - {id: sonar, step: sonar.scan}
                      - {id: report, step: report.publish}
                      - {id: build-gate, step: gateway, phase: result, name: "Допуск к сборке CF", needs: [report], then: [build]}
                      - {id: build, step: v8.make.cf, needs: [report]}
                      - {id: cleanup, step: v8.cleanup}
                """);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Sta.Run(() =>
            {
                var view = new PipelineDesigner(new ConfigurationForm(documents, path, "orchestrator"));
                var window = new Window { Content = view, Width = 1280, Height = 1200, Left = -10000, Top = -10000, ShowInTaskbar = false };
                foreach (var theme in new[] { "Colors", "Controls" })
                    window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"/v8-ci_gui;component/Theme/{theme}.xaml", UriKind.Relative) });
                window.SetResourceReference(Control.ForegroundProperty, "TextBrush");
                try
                {
                    window.Show();
                    var canvas = Descendants(view).OfType<Canvas>().Single(item => item.Children.OfType<Button>().Any());
                    var gate = canvas.Children.OfType<Button>().Single(button => Equals(button.Tag, "build-gate"));
                    gate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    foreach (var width in new[] { 1280, 1920 })
                    {
                        window.Width = width;
                        window.UpdateLayout();
                        canvas = Descendants(view).OfType<Canvas>().Single(item => item.Children.OfType<Button>().Any());
                        var lines = canvas.Children.OfType<System.Windows.Shapes.Polyline>().Select(line => line.Points.ToArray()).ToArray();
                        Assert.True(lines.Length >= 10);
                        var tiles = canvas.Children.OfType<Button>().Where(button => button.Tag is string)
                            .Select(button => new Rect(Canvas.GetLeft(button), Canvas.GetTop(button), button.Width, button.Height)).ToArray();
                        for (var index = 0; index < lines.Length; index++)
                        {
                            foreach (var (a, b) in Segments(lines[index]))
                            {
                                Assert.DoesNotContain(tiles, rect => a.X == b.X
                                    ? a.X > rect.Left && a.X < rect.Right && Overlap(a.Y, b.Y, rect.Top, rect.Bottom)
                                    : a.Y > rect.Top && a.Y < rect.Bottom && Overlap(a.X, b.X, rect.Left, rect.Right));
                                Assert.DoesNotContain(lines.Skip(index + 1).SelectMany(Segments), other =>
                                    (a.X == b.X && other.A.X == other.B.X && a.X == other.A.X && Overlap(a.Y, b.Y, other.A.Y, other.B.Y)) ||
                                    (a.Y == b.Y && other.A.Y == other.B.Y && a.Y == other.A.Y && Overlap(a.X, b.X, other.A.X, other.B.X)));
                            }
                        }
                        var checkbox = Descendants(view).OfType<CheckBox>().Single(box =>
                            System.Windows.Automation.AutomationProperties.GetName(box) == "Дождаться — Подготовка базы");
                        var row = Assert.IsType<Grid>(checkbox.Parent);
                        Assert.InRange(row.ColumnDefinitions[0].ActualWidth, 60, 300);
                        if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } output)
                            RunDesignReviewTests.Capture(view, output, $"gateway-designer-links-{width}", (int)view.ActualWidth, 1);
                    }

                    var draft = new PipelineDraft(new ConfigurationForm(documents, path, "orchestrator"), "ci");
                    draft.SetGatewayTarget("check", false, "report");
                    view.SelectStage("build-gate");
                    canvas = Descendants(view).OfType<Canvas>().Single(item => item.Children.OfType<Button>().Any());
                    gate = canvas.Children.OfType<Button>().Single(button => Equals(button.Tag, "build-gate"));
                    var move = gate.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Переместить…"));
                    move.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    var start = Descendants(view).OfType<Button>().Single(button =>
                        System.Windows.Automation.AutomationProperties.GetName(button) == "В начало группы");
                    var moveLink = new DataObject("V8Ci.Pipeline.Stage", "build-gate");
                    Assert.Equal(DragDropEffects.Move, RaiseDrag(start, moveLink, DragDrop.DragOverEvent).Effects);
                    Assert.True(RaiseDrag(start, moveLink, DragDrop.DropEvent).Handled);
                    Assert.Empty(draft.ReadGateway("build-gate").Needs);
                    Assert.Empty(draft.ReadGateway("build-gate").Checked);
                    Assert.Equal(["build"], draft.ReadGateway("build-gate").Yes);
                    Assert.True(Array.FindIndex(draft.Steps.ToArray(), step => step.Id == "build-gate") <
                        Array.FindIndex(draft.Steps.ToArray(), step => step.Id == "report"));

                    canvas = Descendants(view).OfType<Canvas>().Single(item => item.Children.OfType<Button>().Any());
                    var report = canvas.Children.OfType<Button>().Single(button => Equals(button.Tag, "report"));
                    var link = new DataObject("V8Ci.Pipeline.GatewayPort", ("build-gate", false));
                    var drop = RaiseDrag(report, link, DragDrop.DropEvent);
                    Assert.True(drop.Handled);
                    Assert.Equal(DragDropEffects.Link, drop.Effects);
                    Assert.Equal(["report"], draft.ReadGateway("build-gate").No);
                    Assert.Equal(["va"], draft.ReadGateway("check").No);

                    // The same target transfer must work through the property panel.
                    draft.SetGatewayTarget("check", false, "report");
                    view.SelectStage("build-gate");
                    var requireUnit = Descendants(view).OfType<CheckBox>().Single(box =>
                        System.Windows.Automation.AutomationProperties.GetName(box) == "Дождаться — YAxUnit");
                    requireUnit.IsChecked = true;
                    var requireVa = Descendants(view).OfType<CheckBox>().Single(box =>
                        System.Windows.Automation.AutomationProperties.GetName(box) == "Дождаться — Vanessa 1");
                    requireVa.IsChecked = true;
                    var noReport = Descendants(view).OfType<CheckBox>().Single(box =>
                        System.Windows.Automation.AutomationProperties.GetName(box) == "Нет → Отчеты Allure");
                    noReport.IsChecked = true;
                    Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Content, "Применить")));
                    Assert.Equal(["unit", "va"], draft.ReadGateway("build-gate").Checked);
                    Assert.Equal(["report"], draft.ReadGateway("build-gate").No);
                    Assert.Equal(["va"], draft.ReadGateway("check").No);
                    canvas = Descendants(view).OfType<Canvas>().Single(item => item.Children.OfType<Button>().Any());
                    report = canvas.Children.OfType<Button>().Single(button => Equals(button.Tag, "report"));
                    report.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Переместить…"))
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    var afterBuild = Descendants(view).OfType<Button>().Single(button =>
                        System.Windows.Automation.AutomationProperties.GetName(button) == "↓ После Сборка CF");
                    var reportDrag = new DataObject("V8Ci.Pipeline.Stage", "report");
                    Assert.Equal(DragDropEffects.Move, RaiseDrag(afterBuild, reportDrag, DragDrop.DragOverEvent).Effects);
                    Assert.True(RaiseDrag(afterBuild, reportDrag, DragDrop.DropEvent).Handled);
                    Assert.Contains("build", draft.Steps.Single(step => step.Id == "report").Needs);
                    Assert.DoesNotContain("report", draft.Steps.Single(step => step.Id == "build").Needs);
                    if (Environment.GetEnvironmentVariable("V8CI_RUN_DESIGN_REVIEW") is { } resultOutput)
                    {
                        view.SelectStage("build-gate");
                        window.UpdateLayout();
                        RunDesignReviewTests.Capture(view, resultOutput, "gateway-cf-then-allure", (int)view.ActualWidth, 1);
                    }
                    canvas = Descendants(view).OfType<Canvas>().Single(item => item.Children.OfType<Button>().Any());
                    report = canvas.Children.OfType<Button>().Single(button => Equals(button.Tag, "report"));
                    report.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Переместить…"))
                        .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    var resultStart = Descendants(view).OfType<Button>().Single(button =>
                        System.Windows.Automation.AutomationProperties.GetName(button) == "В начало результата");
                    Assert.True(RaiseDrag(resultStart, reportDrag, DragDrop.DropEvent).Handled);
                    Assert.DoesNotContain("build", draft.Steps.Single(step => step.Id == "report").Needs);
                    Assert.Equal(["report"], draft.ReadGateway("build-gate").No);
                }
                finally { window.Close(); }
            });
        }
        finally { Directory.Delete(root, true); }

        static IEnumerable<(Point A, Point B)> Segments(Point[] points) => points.Zip(points.Skip(1)).Where(pair => pair.First != pair.Second);
        static bool Overlap(double a, double b, double c, double d) =>
            Math.Max(Math.Min(a, b), Math.Min(c, d)) < Math.Min(Math.Max(a, b), Math.Max(c, d));
    }

    [Fact]
    public async Task GatewayCanBeAddedRenamedConnectedMovedDeletedAndRestored()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-editor-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(path, """
                version: 2
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: unit, step: v8.test.yaxunit, needs: [prep]}
                      - {id: cf, step: v8.make.cf, needs: [unit]}
                      - {id: cfe, step: v8.make.cfe, needs: [unit]}
                      - {id: notify, step: notify.send}
                      - {id: cleanup, step: v8.cleanup}
                """);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Sta.Run(() =>
            {
                var form = new ConfigurationForm(documents, path, "orchestrator");
                var draft = new PipelineDraft(form, "ci");
                var view = new PipelineDesigner(form);
                var window = new Window { Content = view, Width = 1170, Height = 930, Left = -10000, Top = -10000, ShowInTaskbar = false };
                try
                {
                    window.Show();
                    Click(GatewayInPalette());
                    Assert.Empty(window.OwnedWindows);
                    Assert.DoesNotContain(draft.Steps, item => item.Kind == "gateway");
                    Named<Button>(view, "↓ После Подготовка базы");
                    Named<Button>(view, "↓ После YAxUnit");
                    Assert.DoesNotContain(Descendants(view).OfType<Button>(), button =>
                        System.Windows.Automation.AutomationProperties.GetName(button) == "↓ После Очистка после сборки");

                    var target = Named<Button>(view, "↓ После Сборка CF");
                    var drag = new DataObject("V8Ci.Pipeline.Kind", "gateway");
                    Assert.Equal(DragDropEffects.Move, RaiseDrag(target, drag, DragDrop.DragOverEvent).Effects);
                    Assert.True(RaiseDrag(target, drag, DragDrop.DropEvent).Handled);

                    var gate = draft.Steps.Single(stage => stage.Kind == "gateway").Id;
                    var initial = draft.ReadGateway(gate);
                    Assert.Equal(["cf"], initial.Needs);
                    Assert.Equal(["cf"], initial.Checked);
                    Assert.Empty(initial.Yes);
                    Assert.Empty(initial.No);
                    var wait = Named<CheckBox>(view, "Дождаться — Сборка CF");
                    var requireSuccess = Named<CheckBox>(view, "Требовать успеха — Сборка CF");
                    Assert.True(wait.IsChecked);
                    Assert.True(requireSuccess.IsChecked);
                    requireSuccess.IsChecked = false;
                    Assert.True(wait.IsChecked);
                    requireSuccess.IsChecked = true;
                    Assert.False(Named<CheckBox>(view, "Да → Сборка CF").IsEnabled);
                    Assert.Contains(FieldValidation.Validate(documents), error => error.ToString().Contains("цель хотя бы для одного выхода"));
                    Assert.Contains(PipelineSchemeChecks.Inspect(form, draft), issue => issue.Stage == gate && !issue.Warning);

                    const string renamed = "Успешность сборки CF";
                    Named<TextBox>(view, "Название шлюза").Text = renamed;
                    Named<CheckBox>(view, "Да → Уведомление").IsChecked = true;
                    Click(Labeled(view, "Применить"));
                    Assert.Equal(renamed, draft.ReadGateway(gate).Name);
                    Assert.Equal(initial.Checked, draft.ReadGateway(gate).Checked);
                    Assert.Equal(["notify"], draft.ReadGateway(gate).Yes);
                    var card = StageCard(gate);
                    Assert.Equal(renamed, System.Windows.Automation.AutomationProperties.GetName(card));
                    var paletteIcon = Assert.Single(Descendants(GatewayInPalette()).OfType<Viewbox>());
                    var cardIcon = Assert.Single(Descendants(card).OfType<Viewbox>());
                    var palettePaths = Assert.IsType<Grid>(paletteIcon.Child).Children.Cast<System.Windows.Shapes.Path>();
                    var cardPaths = Assert.IsType<Grid>(cardIcon.Child).Children.Cast<System.Windows.Shapes.Path>();
                    Assert.Equal(palettePaths.Select(path => path.Data), cardPaths.Select(path => path.Data));
                    Click(Labeled(card, "Нет"));
                    Click(StageCard("notify"));
                    Assert.Equal(["notify"], draft.ReadGateway(gate).Yes);
                    Assert.Empty(draft.ReadGateway(gate).No);
                    var noLink = new DataObject("V8Ci.Pipeline.GatewayPort", (gate, false));
                    Assert.Equal(DragDropEffects.None, RaiseDrag(StageCard("prep"), noLink, DragDrop.DragOverEvent).Effects);
                    Assert.Equal(DragDropEffects.Link, RaiseDrag(StageCard("notify"), noLink, DragDrop.DragOverEvent).Effects);
                    Assert.True(RaiseDrag(StageCard("notify"), noLink, DragDrop.DropEvent).Handled);
                    Assert.Empty(draft.ReadGateway(gate).Yes);
                    Assert.Equal(["notify"], draft.ReadGateway(gate).No);

                    card = StageCard(gate);
                    var move = card.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Переместить…"));
                    move.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.DoesNotContain(Descendants(view).OfType<Button>(), button =>
                        System.Windows.Automation.AutomationProperties.GetName(button) == "↓ После Уведомление");
                    Click(Named<Button>(view, "↓ После Сборка CFE"));
                    Assert.Equal(["cf", "cfe"], draft.ReadGateway(gate).Needs);
                    Assert.Equal(["cf", "cfe"], draft.ReadGateway(gate).Checked);
                    Assert.Equal(["notify"], draft.ReadGateway(gate).No);

                    Click(StageCard(gate));
                    var remove = Labeled(view, "Удалить этап");
                    Assert.Equal(Dock.Right, DockPanel.GetDock(remove));
                    Assert.Equal("PipelineStageHeader", System.Windows.Automation.AutomationProperties.GetAutomationId(remove.Parent));
                    Click(remove);
                    Assert.DoesNotContain(draft.Steps, stage => stage.Id == gate);
                    Assert.Contains("cf", draft.Steps.Single(stage => stage.Id == "notify").Needs);
                    Assert.Contains("cfe", draft.Steps.Single(stage => stage.Id == "notify").Needs);
                    Click(StageCard("notify"));
                    Assert.DoesNotContain(Descendants(view).OfType<TextBlock>(), text => text.Text == "Этап не найден.");
                    Click(Labeled(view, "↶"));
                    Assert.Equal(renamed, draft.ReadGateway(gate).Name);
                    Assert.Equal(["notify"], draft.ReadGateway(gate).No);

                    Click(GatewayInPalette());
                    Click(Named<Button>(view, "↓ После YAxUnit"));
                    var added = draft.Steps.Single(stage => stage.Kind == "gateway" && stage.Id != gate).Gateway!;
                    Assert.Equal("checks", added.Phase);
                    Assert.Equal(["unit"], added.Needs);
                    Assert.Empty(added.Yes);
                    Assert.Empty(added.No);
                }
                finally { window.Close(); }

                Button StageCard(string id) => Descendants(view).OfType<Canvas>()
                    .SelectMany(canvas => canvas.Children.OfType<Button>()).Single(button => Equals(button.Tag, id));

                Button GatewayInPalette() => Descendants(view).OfType<Button>()
                    .Single(button => Equals(button.Tag, "gateway") && button.Parent is StackPanel);
            });
        }
        finally { Directory.Delete(root, true); }

        static Button Labeled(DependencyObject root, string caption) =>
            Descendants(root).OfType<Button>().Single(button => Equals(button.Content, caption));

        static T Named<T>(DependencyObject root, string caption) where T : DependencyObject =>
            Descendants(root).OfType<T>().Single(item => System.Windows.Automation.AutomationProperties.GetName(item) == caption);

    }

    [Fact]
    public async Task GatewayInputIsUnavailableInThePaletteAndDependencySelector()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-stage-placement-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(path, """
                version: 2
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: syntax, step: v8.syntax, needs: [prep]}
                      - {id: gate, step: gateway, phase: checks, needs: [syntax], then: [unit]}
                      - {id: unit, step: v8.test.yaxunit}
                      - {id: sonar, step: sonar.scan}
                      - {id: cleanup, step: v8.cleanup}
                """);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Sta.Run(() =>
            {
                var form = new ConfigurationForm(documents, path, "orchestrator");
                var view = new PipelineDesigner(form);
                var stage = Descendants(view).OfType<Canvas>().SelectMany(canvas => canvas.Children.OfType<Button>())
                    .Single(button => Equals(button.Tag, "sonar"));
                Click(stage);
                var parentSelector = Descendants(view).OfType<ComboBox>().Single(box =>
                    System.Windows.Automation.AutomationProperties.GetName(box) == "Запускать блок после");
                var choices = parentSelector.Items.Cast<KeyValuePair<string, string>>().Select(choice => choice.Key).ToArray();
                Assert.DoesNotContain("syntax", choices);
                Assert.DoesNotContain("gate", choices);
                Assert.Contains("unit", choices);

                var paletteItem = Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, "v8.test.va"));
                Click(paletteItem);
                var targets = Descendants(view).OfType<Button>().ToArray();
                Assert.Contains(targets, button => Equals(button.ToolTip, "Вставить рядом как параллельную проверку"));
                Assert.DoesNotContain(targets, button => Equals(button.Content, "↓ После Синтаксис"));
                Assert.DoesNotContain(targets, button => Equals(button.Content, "↓ После gate"));
                var allowed = Assert.Single(targets, button => Equals(button.Content, "↓ После YAxUnit"));
                var data = new DataObject("V8Ci.Pipeline.Kind", "v8.test.va");
                Assert.Equal(DragDropEffects.Move, RaiseDrag(allowed, data, DragDrop.DragOverEvent).Effects);
                Click(allowed);
                var draft = new PipelineDraft(form, "ci");
                Assert.Equal("unit", draft.Predecessor(draft.Steps.Single(step => step.Kind == "v8.test.va").Id));
                Assert.Equal(["syntax"], draft.ReadGateway("gate").Needs);
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ParallelInsertionCannotSplitPreparationThatFeedsAGateway()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-preparation-placement-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            var original = """
                version: 2
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: gate, step: gateway, phase: checks, needs: [prep], then: [unit]}
                      - {id: unit, step: v8.test.yaxunit}
                      - {id: cleanup, step: v8.cleanup}
                """;
            await File.WriteAllTextAsync(path, original);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Sta.Run(() =>
            {
                var form = new ConfigurationForm(documents, path, "orchestrator");
                var draft = new PipelineDraft(form, "ci");
                foreach (var target in new[] { null, PipelineDraft.BranchBefore, PipelineDraft.BranchBefore + "unit" })
                    Assert.Throws<InvalidOperationException>(() => draft.Insert("v8.test.va", target));
                Assert.Equal(original, form.Document.Draft);
                Assert.False(draft.CanUndo);

                var view = new PipelineDesigner(form);
                Click(Descendants(view).OfType<Button>().Single(button => Equals(button.Tag, "v8.test.va")));
                var targets = Descendants(view).OfType<Button>().ToArray();
                Assert.DoesNotContain(targets, button => Equals(button.ToolTip, "Вставить рядом как параллельную проверку"));
                Assert.Contains(targets, button => Equals(button.Content, "↓ После YAxUnit"));
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task MovingAParallelCheckKeepsThePreparationRouteThroughTheGateway()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-check-move-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            var original = """
                version: 2
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: gate, step: gateway, phase: checks, needs: [prep], then: [unit]}
                      - {id: unit, step: v8.test.yaxunit}
                      - {id: syntax, step: v8.syntax, needs: [unit]}
                      - {id: cleanup, step: v8.cleanup}
                """;
            await File.WriteAllTextAsync(path, original);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Sta.Run(() =>
            {
                var form = new ConfigurationForm(documents, path, "orchestrator");
                var draft = new PipelineDraft(form, "ci");
                Assert.Throws<InvalidOperationException>(() => draft.Move("syntax", PipelineDraft.BranchBefore));
                Assert.Throws<InvalidOperationException>(() => draft.Move("syntax", PipelineDraft.BranchBefore + "unit"));
                Assert.Equal(original, form.Document.Draft);
                Assert.False(draft.CanUndo);

                var view = new PipelineDesigner(form);
                PreviewMove("syntax");
                Assert.Empty(ParallelTargets());
                PreviewMove("unit");
                var target = ParallelTargets().First();
                var data = new DataObject("V8Ci.Pipeline.Stage", "unit");
                Assert.Equal(DragDropEffects.Move, RaiseDrag(target, data, DragDrop.DragOverEvent).Effects);
                Click(target);
                Assert.True(form.Document.IsDirty);
                Assert.Equal(["prep"], draft.ReadGateway("gate").Needs);
                Assert.Equal(["unit"], draft.ReadGateway("gate").Yes);
                Assert.Equal("unit", draft.Predecessor("syntax"));

                void PreviewMove(string id)
                {
                    var stage = Descendants(view).OfType<Canvas>().SelectMany(canvas => canvas.Children.OfType<Button>())
                        .Single(button => Equals(button.Tag, id));
                    var move = stage.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Переместить…"));
                    move.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }

                IEnumerable<Button> ParallelTargets() => Descendants(view).OfType<Button>()
                    .Where(button => Equals(button.ToolTip, "Вставить рядом как параллельную проверку"));
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("success_of", "[null]")]
    [InlineData("then", "[42]")]
    [InlineData("else", "[{wrong: target}]")]
    [InlineData("needs", "[false]")]
    [InlineData("phase", "42")]
    [InlineData("name", "false")]
    [InlineData("name", "{wrong: label}")]
    public async Task InvalidGatewayFieldKeepsTheDraftAndShowsTheDiagnostic(string field, string invalid)
    {
        var root = Directory.CreateTempSubdirectory("v8ci-gateway-invalid-references-").FullName;
        try
        {
            var path = Path.Combine(root, "v8ci.yaml");
            var extra = field switch { "needs" => "then: [unit]", "then" => "needs: [prep]", _ => "needs: [prep], then: [unit]" };
            if (field != "phase") extra = "phase: checks, " + extra;
            var original = $$"""
                version: 2
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare}
                      - {id: gate, step: gateway, {{extra}}, {{field}}: {{invalid}}}
                      - {id: unit, step: v8.test.yaxunit}
                      - {id: cleanup, step: v8.cleanup}
                """;
            await File.WriteAllTextAsync(path, original);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            Sta.Run(() =>
            {
                var form = new ConfigurationForm(documents, path, "orchestrator");
                var draft = new PipelineDraft(form, "ci");
                Assert.Equal([field], draft.Steps.Single(step => step.Id == "gate").InvalidFields);
                Assert.Contains(PipelineSchemeChecks.Inspect(form, draft),
                    issue => issue.Stage == "gate" && !issue.Warning && issue.Message.Contains(field));

                var view = new PipelineDesigner(form);
                var gate = Descendants(view).OfType<Canvas>().SelectMany(canvas => canvas.Children.OfType<Button>())
                    .Single(button => Equals(button.Tag, "gate"));
                Click(gate);
                Assert.Contains(Descendants(view).OfType<TextBlock>(),
                    text => text.Text == PipelineDraft.InvalidFieldMessage(field));
                Assert.Throws<InvalidOperationException>(() => draft.SetDescription("Другая схема"));
                Assert.Equal(original, form.Document.Draft);
                Assert.Equal(original, File.ReadAllText(path));
            });
        }
        finally { Directory.Delete(root, true); }
    }

    private static DragEventArgs RaiseDrag(Button target, IDataObject data, RoutedEvent routedEvent)
    {
        var constructor = typeof(DragEventArgs).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
            [typeof(IDataObject), typeof(DragDropKeyStates), typeof(DragDropEffects), typeof(DependencyObject), typeof(Point)], null)!;
        var args = (DragEventArgs)constructor.Invoke([data, DragDropKeyStates.LeftMouseButton, DragDropEffects.Move, target, new Point()]);
        args.RoutedEvent = routedEvent;
        target.RaiseEvent(args);
        return args;
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
