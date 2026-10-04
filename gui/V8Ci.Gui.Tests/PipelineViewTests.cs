using System.IO;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class PipelineViewTests
{
    [Fact]
    public void OpenObjectFieldsCanBeEditedAndAddedWithoutLosingTypes()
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
                var flag = Descendants(view).OfType<CheckBox>().Single(c => Equals(c.Tag, "/ОтчетJUnit/CustomFlag"));
                flag.IsChecked = false; flag.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var count = Descendants(view).OfType<TextBox>().Single(t => Equals(t.Tag, "/ОтчетJUnit/CustomCount")); count.Text = "7";
                var name = Descendants(view).OfType<TextBox>().Single(t => Equals(t.Tag, "new-key:/ОтчетJUnit")); name.Text = "AnotherFlag";
                var type = Descendants(view).OfType<ComboBox>().Single(t => Equals(t.Tag, "new-type:/ОтчетJUnit")); type.SelectedValue = "Boolean";
                Descendants(view).OfType<Button>().Single(b => Equals(b.Tag, "add-key:/ОтчетJUnit")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var form = new ConfigurationForm(documents, parameters, "vanessa");
                Assert.False(form.ReadValue(["ОтчетJUnit", "CustomFlag"])!.GetValue<bool>());
                Assert.Equal(7m, form.ReadValue(["ОтчетJUnit", "CustomCount"])!.GetValue<decimal>());
                Assert.False(form.ReadValue(["ОтчетJUnit", "AnotherFlag"])!.GetValue<bool>());
                var rootName = Descendants(view).OfType<TextBox>().Single(t => Equals(t.Tag, "new-key:/")); rootName.Text = "CustomRoot";
                Descendants(view).OfType<Button>().Single(b => Equals(b.Tag, "add-key:/")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Equal("", form.ReadValue(["CustomRoot"])!.GetValue<string>());
                Assert.Contains(Descendants(view).OfType<TextBox>(), t => Equals(t.Tag, "/CustomRoot"));
                Assert.True(documents.Get(parameters).NeedsDiffApproval);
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
                var config = Path.Combine(root, "v8ci.yaml"); File.WriteAllText(config, "version: 2\ndefault_pipeline: ci\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Проект" };
                var input = Descendants(view).OfType<TextBox>().Single(t => Equals(t.Tag, "/default_pipeline"));
                input.Text = "changed-before-close";
                Assert.True(documents.IsDirty);
                Assert.Equal("changed-before-close", new ConfigurationForm(documents, config, "orchestrator").ReadValue(["default_pipeline"])!.GetValue<string>());
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void ExtensionModeSwitchKeepsNameAndUnknownFieldsAndHidesInactiveInput()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-extension-view-" + Guid.NewGuid());
            Directory.CreateDirectory(root);
            try
            {
                var runner = Path.Combine(root, "v8project.yaml");
                File.WriteAllText(Path.Combine(root, "v8ci.yaml"), "version: 2\nproject: v8project.yaml\n");
                File.WriteAllText(runner, "workPath: work\ntools:\n  client_mcp:\n    extension:\n      name: helper\n      custom: retained\n      source:\n        path: src\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Проект" };
                var selector = Descendants(view).OfType<ComboBox>().Single(c => Equals(c.Tag, "extension-mode:/tools/client_mcp/extension"));
                Assert.Equal("source", selector.SelectedValue);
                Assert.DoesNotContain(Descendants(view).OfType<TextBox>(), t => Equals(t.Tag, "/tools/client_mcp/extension/artifact/path"));
                selector.SelectedValue = "artifact";
                var form = new ConfigurationForm(documents, runner, "runner");
                var extension = Assert.IsType<System.Text.Json.Nodes.JsonObject>(form.ReadValue(["tools", "client_mcp", "extension"]));
                Assert.False(extension.ContainsKey("source"));
                Assert.Equal("helper", extension["name"]!.GetValue<string>());
                Assert.Equal("retained", extension["custom"]!.GetValue<string>());
                Assert.True(documents.Get(runner).NeedsDiffApproval);
                Assert.DoesNotContain(Descendants(view).OfType<TextBox>(), t => Equals(t.Tag, "/tools/client_mcp/extension/source/path"));
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void TestFormatChoiceChangesEditorWithoutChangingJsonValue()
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
                var selector = Descendants(view).OfType<ComboBox>().Single(c => Equals(c.Tag, "format:" + parameters));
                Assert.Null(selector.SelectedValue);
                selector.SelectedValue = "vanessa";
                Assert.Contains(Descendants(view).OfType<CheckBox>(), c => Equals(c.Tag, "/ДелатьОтчетВФорматеjUnit") && c.IsChecked == true);
                selector = Descendants(view).OfType<ComboBox>().Single(c => Equals(c.Tag, "format:" + parameters));
                selector.SelectedValue = "vanessa-runner";
                Assert.Contains(Descendants(view).OfType<TextBox>(), c => Equals(c.Tag, "/ДелатьОтчетВФорматеjUnit"));
                Assert.Contains(FieldValidation.ValidateDetailed(documents), d => d.Pointer == "/ДелатьОтчетВФорматеjUnit");
                Assert.False(document.IsDirty);
                Assert.Equal("{\"ДелатьОтчетВФорматеjUnit\":true}", document.Draft);
            }
            finally { Directory.Delete(root, true); }
        });
    }

    [Fact]
    public void SchemaVariantCanSwitchFromChannelToDirectoryWithReviewedDiff()
    {
        Sta.Run(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), "v8-ci-variant-view-" + Guid.NewGuid());
            Directory.CreateDirectory(root);
            try
            {
                var config = Path.Combine(root, "v8ci.yaml");
                var runner = Path.Combine(root, "v8project.yaml");
                File.WriteAllText(config, "version: 2\nproject: v8project.yaml\n");
                File.WriteAllText(runner, "workPath: work\ninfobase:\n  standalone:\n    exchange: sftp # retained\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Базы и профили" };
                var selector = Descendants(view).OfType<ComboBox>().Single(c => Equals(c.Tag, "shape:/infobase/standalone/exchange"));
                Assert.Equal("Choice", selector.SelectedValue);
                selector.SelectedValue = "Object";
                var form = new ConfigurationForm(documents, runner, "runner");
                Assert.IsType<System.Text.Json.Nodes.JsonObject>(form.ReadValue(["infobase", "standalone", "exchange"]));
                Assert.True(documents.Get(runner).NeedsDiffApproval);
                Assert.Contains("# retained", documents.Get(runner).Draft);
                Assert.Contains(Descendants(view).OfType<TextBox>(), c => Equals(c.Tag, "/infobase/standalone/exchange/dir"));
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
                File.WriteAllText(config, "version: 2\nproject: v8project.yaml\n");
                File.WriteAllText(runner, "workPath: old\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var calls = new List<(string Path, string? Value, bool Folder)>();
                var view = new ConfigurationFormView { Documents = documents, Section = "Проект" };
                view.PathPicker = (path, value, folder) => { calls.Add((path, value, folder)); return calls.Count == 1 ? null : Path.Combine(root, "Новая папка"); };
                var browse = Descendants(view).OfType<Button>().Single(b => Equals(b.Tag, "browse:/workPath"));
                var folderItem = Assert.IsType<MenuItem>(browse.ContextMenu.Items[1]);
                var before = documents.Get(runner).Draft;
                folderItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(before, documents.Get(runner).Draft);
                folderItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal((runner, "old", true), calls[1]);
                var form = new ConfigurationForm(documents, runner, "runner");
                Assert.Equal("Новая папка", form.ReadValue(["workPath"])!.GetValue<string>());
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
                File.WriteAllText(config, "version: 2\ncleanup:\n  timeout: bad\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Проект" };
                var message = Descendants(view).OfType<TextBlock>().Single(t => Equals(t.Tag, "validation:/cleanup/timeout"));
                Assert.Equal("некорректное значение.", message.Text);
                var input = Descendants(view).OfType<TextBox>().Single(t => Equals(t.Tag, "/cleanup/timeout"));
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
                File.WriteAllText(config, "version: 2\ncleanup:\n  enabled: true\n  timeout: 30s\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Проект" };
                var checkbox = Descendants(view).OfType<CheckBox>().Single();
                checkbox.IsChecked = null;
                checkbox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var form = new ConfigurationForm(documents, config, "orchestrator");
                var cleanup = Assert.IsType<System.Text.Json.Nodes.JsonObject>(form.ReadValue(["cleanup"]));
                Assert.False(cleanup.ContainsKey("enabled"));
                Assert.Equal("30s", cleanup["timeout"]!.GetValue<string>());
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
                File.WriteAllText(config, "version: 2\npipelines:\n  ci:\n    - v8.test.va\n");
                var documents = DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), Path.Combine(root, "v8ci.yaml"), CancellationToken.None, preferencesRoot: Path.Combine(root, "preferences")).GetAwaiter().GetResult();
                var view = new ConfigurationFormView { Documents = documents, Section = "Конвейер" };
                view.Measure(new Size(800, 900)); view.Arrange(new Rect(0, 0, 800, 900));
                var parallel = Descendants(view).OfType<CheckBox>().Single(c => Equals(c.Content, "Параллельное выполнение тестов"));
                Assert.False(parallel.IsEnabled);
                var choice = Descendants(view).OfType<ComboBox>().Single(c => ReferenceEquals(c.ItemsSource, PipelineEditor.Kinds));
                choice.SelectedItem = "exec";
                var form = new ConfigurationForm(documents, config, "orchestrator");
                Assert.Equal("exec", form.ReadValue(["pipelines", "ci", "0", "step"])!.GetValue<string>());
                Assert.Contains(Descendants(view).OfType<TextBlock>(), t => t.Text == "Команда");
                Assert.DoesNotContain(Descendants(view).OfType<TextBlock>(), t => t.Text == "Повторы");
            }
            finally { Directory.Delete(root, true); }
        });
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        yield return node;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var item in Descendants(child)) yield return item;
    }
}
