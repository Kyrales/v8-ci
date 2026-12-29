using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Configuration;

public sealed partial class ConfigurationFormView : UserControl
{
    public static readonly DependencyProperty DocumentsProperty = DependencyProperty.Register(nameof(Documents), typeof(DocumentSet), typeof(ConfigurationFormView), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty SectionProperty = DependencyProperty.Register(nameof(Section), typeof(string), typeof(ConfigurationFormView), new PropertyMetadata("Проект", Changed));
    public static readonly DependencyProperty RunContextProperty = DependencyProperty.Register(nameof(RunContext), typeof(RunViewModel), typeof(ConfigurationFormView), new PropertyMetadata(null, Changed));
    public DocumentSet? Documents { get => (DocumentSet?)GetValue(DocumentsProperty); set => SetValue(DocumentsProperty, value); }
    public string Section { get => (string)GetValue(SectionProperty); set => SetValue(SectionProperty, value); }
    public RunViewModel? RunContext { get => (RunViewModel?)GetValue(RunContextProperty); set => SetValue(RunContextProperty, value); }
    public Func<string, string?, bool, string?>? PathPicker { get; set; }
    private DocumentSet? subscribed;
    private bool mutating;
    private readonly TextBlock error = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly List<(string DocumentPath, string Pointer, TextBlock Message)> validationLabels = [];
    private IReadOnlyList<FieldDiagnostic> diagnostics = [];
    private DocumentSet? renderedDocuments;
    private string? renderedSection;
    private PipelineDesigner? pipelineDesigner;

    private static IEnumerable<(string Key, Expander Control)> Expanders(DependencyObject root, string path = "")
    {
        if (root is Expander expander)
        {
            path += "/" + (expander.Tag?.ToString() ?? expander.Header?.ToString());
            yield return (path, expander);
        }
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var item in Expanders(child, path)) yield return item;
    }

    public ConfigurationFormView()
    {
        Loaded += (_, _) => { Subscribe(); Rebuild(); };
        Unloaded += (_, _) => { if (subscribed is not null) subscribed.Changed -= SourceChanged; subscribed = null; };
    }
    private static void Changed(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    { var view = (ConfigurationFormView)owner; view.Subscribe(); view.Rebuild(); }
    private void Subscribe()
    {
        if (subscribed == Documents) return;
        if (subscribed is not null) subscribed.Changed -= SourceChanged;
        subscribed = Documents;
        if (subscribed is not null) subscribed.Changed += SourceChanged;
    }
    private void SourceChanged(object? sender, EventArgs args)
    {
        if (mutating) return;
        typeDrafts.Clear();
        if (Section == "Конвейер" && pipelineDesigner is { } designer && designer.IsPointerPressed())
        {
            designer.InvalidateSchemeCheckIfChanged();
            designer.AfterPointerRelease(Rebuild);
        }
        else
            _ = Dispatcher.BeginInvoke(new Action(Rebuild));
    }

    private void Rebuild()
    {
        var expanded = ReferenceEquals(renderedDocuments, Documents) && renderedSection == Section
            ? Expanders(this).GroupBy(item => item.Key).ToDictionary(items => items.Key, items => items.First().Control.IsExpanded)
            : [];
        BuildContent();
        renderedDocuments = Documents; renderedSection = Section;
        foreach (var (key, control) in Expanders(this))
            if (expanded.TryGetValue(key, out var value)) control.IsExpanded = value;
    }

    private void BuildContent()
    {
        validationLabels.Clear();
        diagnostics = Documents is null ? [] : FieldValidation.ValidateDetailed(Documents);
        if (error.Parent is Panel previous) previous.Children.Remove(error);
        var panel = new StackPanel(); Content = panel;
        error.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush"); panel.Children.Add(error);
        if (Documents is null) return;
        if (Section == "Конвейер")
        {
            var document = Documents.Get(Documents.ConfigurationPath);
            if (!document.IsSyntaxValid || document.IsReadOnly)
            {
                panel.Children.Add(new TextBlock { Text = "Исправьте YAML в редакторе файла." });
                return;
            }
            pipelineDesigner ??= new PipelineDesigner();
            pipelineDesigner.RunContext = RunContext;
            pipelineDesigner.PathPicker = PathPicker;
            pipelineDesigner.EnvironmentSettings = EnvironmentSettings ?? RunContext?.EnvironmentSettings;
            if (pipelineDesigner.Parent is Panel old) old.Children.Remove(pipelineDesigner);
            pipelineDesigner.Open(new ConfigurationForm(Documents, document.Path, "orchestrator"));
            panel.Children.Add(pipelineDesigner);
            return;
        }
        if (Section is "Интеграции" or "Тесты")
        {
            var environment = new Button { Content = "Переменные и пароли…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
            environment.Click += (_, _) => EnvironmentRequested?.Invoke(this, EventArgs.Empty);
            panel.Children.Add(environment);
        }
        compactFields = Section is "Базы и профили" or "Проект";
        foreach (var document in Documents.Documents)
        {
            var format = Documents.GetFormat(document);
            if (document.Role == DocumentRole.TestSettings)
            {
                if (Section != "Тесты") continue;
                AddTestFile(panel, document, format);
                continue;
            }
            if (format is null) continue;
            var form = new ConfigurationForm(Documents, document.Path, format);
            // Runner configuration is edited only in the standalone source editor.
            if (document.Role is DocumentRole.Runner or DocumentRole.RunnerLocal) continue;
            if (document.Role == DocumentRole.Orchestrator && Section is "Базы и профили" or "Проект")
            {
                if (!document.IsSyntaxValid || document.IsReadOnly)
                    panel.Children.Add(new TextBlock { Text = "Исправьте YAML в редакторе файла.", TextWrapping = TextWrapping.Wrap });
                else if (Section == "Базы и профили") AddProfiles(panel, form);
                else AddProjectWorkspace(panel, form);
                continue;
            }
            var roots = form.Fields.Where(f => !f.JsonPath.Contains('.') && (f.Section == Section || form.Fields.Any(child => child.JsonPath.StartsWith(f.JsonPath + ".", StringComparison.Ordinal) && child.Section == Section))).OrderBy(f => Order(f.JsonPath)).ToArray();
            var runnerBases = Section == "Базы и профили" && document.Role is DocumentRole.Runner or DocumentRole.RunnerLocal;
            if (runnerBases && document.IsSyntaxValid && !document.IsReadOnly) roots = roots.Where(field => form.ReadValue([field.JsonPath]) is not null).ToArray();
            if (roots.Length == 0) continue;
            var target = panel;
            if (runnerBases)
            {
                target = new StackPanel { Margin = new Thickness(12, 8, 0, 0) };
                panel.Children.Add(new Expander { Header = "Дополнительно: базы v8-runner · " + System.IO.Path.GetFileName(document.Path), Content = target, IsExpanded = false, Margin = new Thickness(0, 12, 0, 0), ToolTip = document.Path });
            }
            else if (document.Role != DocumentRole.TestSettings)
                panel.Children.Add(new TextBlock { Text = System.IO.Path.GetFileName(document.Path), ToolTip = document.Path, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 8) });
            if (document.IsReadOnly || !document.IsSyntaxValid)
            { panel.Children.Add(new TextBlock { Text = document.IsReadOnly ? "Файл доступен только для просмотра." : "Исправьте исходный текст файла.", TextWrapping = TextWrapping.Wrap }); continue; }
            try
            {
                foreach (var field in roots) target.Children.Add(Row(form, [field.JsonPath], 0));
                if (FieldCatalog.AllowsAdditionalRootFields(format) && Section == "Тесты")
                {
                    if (form.ReadValue([]) is JsonObject root)
                        foreach (var key in root.Select(pair => pair.Key).Except(roots.Select(field => field.JsonPath), StringComparer.Ordinal))
                            panel.Children.Add(Row(form, [key], 0));
                    AddKeyEditor(panel, form, [], true);
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or InvalidCastException or ArgumentException)
            { error.Text = "Не удалось построить форму для структуры файла."; error.Visibility = Visibility.Visible; }
        }
        if (Section == "Базы и профили" && panel.Children.OfType<DockPanel>().FirstOrDefault(item => Equals(item.Tag, "profiles-toolbar")) is { } toolbar)
        {
            panel.Children.Remove(toolbar);
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition()); grid.Children.Add(toolbar);
            var scroll = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            Grid.SetRow(scroll, 1); grid.Children.Add(scroll); Content = grid;
        }

    }

    private void AddTestFile(StackPanel panel, ConfigurationDocument document, string? format)
    {
        panel.Children.Add(new TextBlock { Text = "Vanessa Automation · " + System.IO.Path.GetFileName(document.Path), ToolTip = document.Path, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 8) });
        if (format is not null && document.IsSyntaxValid && !document.IsReadOnly)
        {
            var form = new ConfigurationForm(Documents!, document.Path, format);
            foreach (var key in format == "vanessa" ? new[] { "Lang", "КаталогФич", "ДелатьОтчетВФорматеАллюр", "ОтчетAllure.КаталогВыгрузкиAllure" } : new[] { "КаталогФич", "КаталогOutputAllure", "КаталогOutputJUnit" })
                if (form.Descriptor(key.Split('.')) is { } field && field.Editor is not ("Object" or "NamedCollection" or "Collection" or "Variant"))
                    panel.Children.Add(Row(form, key.Split('.'), 1));
        }
        AddSourceEditor(panel, document);
        var issues = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
        issues.SetResourceReference(ForegroundProperty, "ErrorBrush");
        validationLabels.Add((document.Path, "*", issues)); UpdateValidationLabel(document.Path, "*", issues); panel.Children.Add(issues);
    }

    private void AddSourceEditor(StackPanel panel, ConfigurationDocument document)
    {
        var text = new TextBox { DataContext = document, Tag = "source:" + document.Path, IsReadOnly = document.IsReadOnly,
            AcceptsReturn = true, AcceptsTab = true, FontFamily = new FontFamily("Consolas"), MinHeight = 240, MaxHeight = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        text.SetBinding(TextBox.TextProperty, new System.Windows.Data.Binding(nameof(ConfigurationDocument.Draft)) { Source = document, Mode = System.Windows.Data.BindingMode.OneWay });
        text.TextChanged += (_, _) => { if (text.Text != document.Draft) Apply(() => document.Draft = text.Text, false); };
        System.Windows.Automation.AutomationProperties.SetName(text, "Редактор файла " + System.IO.Path.GetFileName(document.Path));
        var body = new StackPanel(); body.Children.Add(text);
        var messages = new ItemsControl { ItemsSource = document.Diagnostics };
        messages.SetBinding(ItemsControl.ItemsSourceProperty, new System.Windows.Data.Binding(nameof(ConfigurationDocument.Diagnostics)) { Source = document });
        messages.DisplayMemberPath = nameof(DocumentDiagnostic.DisplayMessage);
        messages.SetResourceReference(ForegroundProperty, "ErrorBrush"); body.Children.Add(messages);
        var path = new TextBlock { Text = document.Path, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
        path.SetResourceReference(ForegroundProperty, "MutedBrush"); body.Children.Add(path);
        var editor = new Expander { Tag = "source-editor:" + document.Path, Header = "Открыть и редактировать файл", IsExpanded = false, Content = body, Margin = new Thickness(0, 8, 0, 12) };
        var before = document.Draft;
        editor.Collapsed += (_, _) => { if (before != document.Draft) Rebuild(); };
        panel.Children.Add(editor);
    }

    private FrameworkElement Row(ConfigurationForm form, string[] keys, int depth)
    {
        var panel = new StackPanel();
        panel.Children.Add(BuildRow(form, keys, depth));
        var pointer = FieldValidation.Pointer(keys);
        var message = new TextBlock { Tag = "validation:" + pointer, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4) };
        message.SetResourceReference(ForegroundProperty, "ErrorBrush");
        validationLabels.Add((form.Document.Path, pointer, message));
        UpdateValidationLabel(form.Document.Path, pointer, message);
        panel.Children.Add(message);
        return panel;
    }

    private void UpdateValidationLabel(string documentPath, string pointer, TextBlock label)
    {
        label.Text = string.Join("\n", diagnostics.Where(issue => issue.DocumentPath == documentPath && (pointer == "*" || issue.Pointer == pointer)).Select(issue => issue.Message).Distinct());
        label.Visibility = label.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshValidation()
    {
        diagnostics = Documents is null ? [] : FieldValidation.ValidateDetailed(Documents);
        foreach (var (documentPath, pointer, label) in validationLabels) UpdateValidationLabel(documentPath, pointer, label);
    }

    private FrameworkElement BuildRow(ConfigurationForm form, string[] keys, int depth, string? forcedEditor = null)
    {
        if (depth > 32) return new TextBlock { Text = "Вложенность превышает ограничение формы." };
        var field = form.Descriptor(keys);
        var value = form.ReadValue(keys);
        var editor = forcedEditor ?? field?.Editor ?? (value is JsonObject ? "Object" : value is JsonArray ? "Collection" :
            value is JsonValue scalarValue && scalarValue.TryGetValue<bool>(out _) ? "Boolean" :
            value is JsonValue numericValue && numericValue.GetValueKind() == System.Text.Json.JsonValueKind.Number ? "Number" : "Text");
        if (editor == "Extension") return ExtensionRow(form, keys, depth, value);
        if (editor == "Variant" && field is not null) return VariantRow(form, keys, depth, value, field);
        if (editor == "Step") return StepRow(form, keys, value, depth);
        if (value is JsonObject or JsonArray || editor is "Object" or "Collection" or "NamedCollection")
        {
            var children = new StackPanel { Margin = new Thickness(10, 4, 0, 4) };
            var expander = new Expander { Tag = form.Document.Path + ":" + FieldValidation.Pointer(keys), Header = Label(keys[^1]), Content = children, Margin = new Thickness(0, 5, 0, 5), IsExpanded = depth == 0 && value is not null, ToolTip = field?.Tooltip };
            expander.SetResourceReference(ForegroundProperty, "TextBrush");
            if (value is null)
            {
                var create = Button("Добавить", () => form.SetValue(keys, editor == "Collection" ? new JsonArray() : new JsonObject()));
                children.Children.Add(create); return expander;
            }
            if (value is JsonArray array)
            {
                for (var index = 0; index < array.Count; index++)
                {
                    var captured = index;
                    var entry = new StackPanel();
                    var actions = new StackPanel { Orientation = Orientation.Horizontal };
                    actions.Children.Add(Button("↑", () => form.Move(keys, captured, captured - 1), captured > 0));
                    actions.Children.Add(Button("↓", () => form.Move(keys, captured, captured + 1), captured + 1 < array.Count));
                    actions.Children.Add(Button("Удалить", () =>
                    {
                        if (keys is ["pipelines", _, _, "extensions"] && array.Count == 1)
                            form.Remove(keys);
                        else
                            form.Remove([.. keys, captured.ToString(CultureInfo.InvariantCulture)]);
                    }));
                    entry.Children.Add(actions); entry.Children.Add(Row(form, [.. keys, index.ToString(CultureInfo.InvariantCulture)], depth + 1)); children.Children.Add(entry);
                }
                children.Children.Add(Button("Добавить элемент", () => form.Append(keys, Default(form.Descriptor([.. keys, "0"])))));
            }
            else if (value is JsonObject mapping)
            {
                var childNames = mapping.Select(p => p.Key).Concat(form.Fields.Select(f => f.JsonPath.Split('.')).Where(parts => parts.Length == keys.Length + 1 && parts[^1] != "*" && Matches(parts[..^1], keys)).Select(parts => parts[^1])).Distinct(StringComparer.Ordinal);
                foreach (var name in childNames.Where(name => Relevant(form, keys, name, mapping)))
                {
                    var entry = new StackPanel(); entry.Children.Add(Row(form, [.. keys, name], depth + 1));
                    if (mapping.ContainsKey(name) && mapping[name] is not JsonValue)
                        entry.Children.Add(Button("Удалить", () => form.Remove([.. keys, name])));
                    children.Children.Add(entry);
                }
                if (editor == "NamedCollection" || field?.CanAddFields == true)
                    AddKeyEditor(children, form, keys, field?.CanAddFields == true);
            }
            return expander;
        }
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) }); grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(new TextBlock { Text = form.Format == "orchestrator" && keys.Length == 1 && keys[0] == "version" ? "Версия схемы" : Label(keys[^1]), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0), ToolTip = field?.Tooltip });
        FrameworkElement input;
        if (form.Format == "orchestrator" && keys.Length == 1 && keys[0] == "version")
        { input = new TextBlock { Text = value?.ToString(), VerticalAlignment = VerticalAlignment.Center }; }
        else if (editor == "Boolean")
        {
            var checkbox = new CheckBox { IsChecked = value is JsonValue boolean && boolean.TryGetValue<bool>(out var selected) ? selected : null, IsThreeState = true, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Включено / выключено / не задано. Не задано удаляет поле из файла." };
            checkbox.SetResourceReference(ForegroundProperty, "TextBrush");
            checkbox.Click += (_, _) => Apply(() =>
            {
                if (checkbox.IsChecked is bool state) form.SetValue(keys, JsonValue.Create(state));
                else form.Remove(keys);
            }, false); input = checkbox;
        }
        else if (editor == "Choice" && field?.Options.Count > 0)
        {
            var choice = new ComboBox { ItemsSource = field.Options, SelectedItem = value?.ToString() };
            choice.SelectionChanged += (_, _) => { if (choice.SelectedItem is string selected) Apply(() => form.SetValue(keys, JsonValue.Create(selected)), keys[^1] == "type"); }; input = choice;
        }
        else
        {
            var original = value?.ToJsonString();
            var initial = value?.ToString() ?? "";
            var hiddenLiteral = (field?.SecretReference == true || FieldCatalog.IsSecret(string.Join(".", keys))) && initial.Length > 0 && !initial.StartsWith("${", StringComparison.Ordinal);
            if (hiddenLiteral) initial = "";
            var text = new TextBox { Text = initial, ToolTip = field?.Tooltip };
            if (hiddenLiteral)
                text.ToolTip = "В файле задано буквальное секретное значение; оно скрыто. Укажите ссылку ${ИМЯ_ПЕРЕМЕННОЙ}, затем задайте значение через «Переменные и пароли…».";
            text.TextChanged += (_, _) =>
            {
                if (text.Text == initial) return;
                Apply(() =>
                {
                    if (form.ReadValue(keys)?.ToJsonString() != original) throw new InvalidOperationException();
                    // Keep incomplete numeric input in the draft as text; validation shows
                    // the type error, and closing/switching still sees unsaved input.
                    var next = editor == "Number" && decimal.TryParse(text.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                        ? JsonValue.Create(number) : JsonValue.Create(text.Text);
                    form.SetValue(keys, next); original = next?.ToJsonString(); initial = text.Text;
                }, false);
            };
            input = text;
        }
        input.Tag = FieldValidation.Pointer(keys);
        input.ToolTip ??= field?.Tooltip ?? Label(keys[^1]);
        ToolTipService.SetShowOnDisabled(input, true);
        System.Windows.Automation.AutomationProperties.SetName(input, Label(keys[^1]));
        if (editor == "Path" && input is TextBox pathInput && !pathInput.Text.StartsWith("image:", StringComparison.OrdinalIgnoreCase))
        {
            var group = new DockPanel();
            var browse = new Button { Content = "…", ToolTip = "Выбрать файл или каталог", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0), Tag = "browse:" + FieldValidation.Pointer(keys) };
            System.Windows.Automation.AutomationProperties.SetName(browse, "Выбрать путь: " + Label(keys[^1]));
            var menu = new ContextMenu(); browse.ContextMenu = menu;
            foreach (var folder in new[] { false, true })
            {
                var item = new MenuItem { Header = folder ? "Каталог…" : "Файл…" };
                item.Click += (_, _) =>
                {
                    var original = form.ReadValue(keys)?.ToJsonString();
                    var current = form.ReadValue(keys) is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
                    var selected = PathPicker is { } picker ? picker(form.Document.Path, current, folder) : PathEditor.Pick(Window.GetWindow(this), form.Document.Path, current, folder);
                    if (selected is null) return;
                    Apply(() =>
                    {
                        if (form.ReadValue(keys)?.ToJsonString() != original) throw new InvalidOperationException();
                        PathEditor.ApplySelection(form, keys, selected);
                    }, true);
                };
                menu.Items.Add(item);
            }
            browse.Click += (_, _) => { menu.PlacementTarget = browse; menu.IsOpen = true; };
            DockPanel.SetDock(browse, Dock.Right); group.Children.Add(browse);
            var paths = PathEditor.StandardPaths(field?.JsonPath ?? string.Join('.', keys));
            if (paths.Count != 0)
            {
                var choose = new Button { Content = ProjectFieldIcon("chevron"), ToolTip = "Стандартные пути" };
                System.Windows.Automation.AutomationProperties.SetName(choose, "Стандартные пути: " + Label(keys[^1]));
                DockPanel.SetDock(choose, Dock.Right);
                group.Children.Add(choose);
                var choices = new ContextMenu { PlacementTarget = choose };
                foreach (var path in paths)
                {
                    var option = new MenuItem { Header = new TextBlock { Text = path } };
                    option.Click += (_, _) => Apply(() => form.SetValue(keys, JsonValue.Create(path)), true);
                    choices.Items.Add(option);
                }
                choose.ContextMenu = choices;
                choose.Click += (_, _) => choices.IsOpen = true;
            }
            group.Children.Add(pathInput);
            input = group;
        }
        Grid.SetColumn(input, 1); grid.Children.Add(input);
        if (compactFields)
        {
            grid.ColumnDefinitions.Clear(); grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(input, 0); Grid.SetRow(input, 1);
            ((FrameworkElement)grid.Children[0]).Margin = new Thickness(0, 0, 0, 3);
            if (value is not null && keys[^1] != "type")
            {
                var menu = input.ContextMenu ?? new ContextMenu();
                var reset = new MenuItem { Header = "Убрать явное значение" };
                reset.Click += (_, _) => Apply(() => form.Remove(keys), true);
                menu.Items.Add(reset); input.ContextMenu = menu;
            }
        }
        else
        {
        if (value is not null && !int.TryParse(keys[^1], out _) &&
            !(form.Format == "orchestrator" && keys.Length == 1 && keys[0] == "version"))
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var remove = Button("Удалить", () => form.Remove(keys));
            remove.Margin = new Thickness(8, 0, 0, 0);
            remove.VerticalAlignment = VerticalAlignment.Center;
            remove.ToolTip = "Удалить поле из файла";
            Grid.SetColumn(remove, 2); grid.Children.Add(remove);
        }
        }
        return grid;
    }

    private FrameworkElement VariantRow(ConfigurationForm form, string[] keys, int depth, JsonNode? value, FieldDescriptor field)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = Label(keys[^1]), ToolTip = field.Tooltip, Margin = new Thickness(0, 2, 0, 2) });
        var kind = value switch
        {
            JsonObject => field.ShapeEditors.Contains("NamedCollection") ? "NamedCollection" : "Object",
            JsonArray => "Collection",
            JsonValue scalar when scalar.TryGetValue<bool>(out _) => "Boolean",
            JsonValue scalar when scalar.GetValueKind() == System.Text.Json.JsonValueKind.Number => "Number",
            JsonValue => field.ShapeEditors.Contains("Choice") ? "Choice" : "Text",
            _ => null
        };
        var choice = new ComboBox { Tag = "shape:" + FieldValidation.Pointer(keys), SelectedValuePath = "Tag", ToolTip = "Форма значения. Смена заменяет текущее значение; перед сохранением будет показана разница." };
        System.Windows.Automation.AutomationProperties.SetName(choice, "Форма значения: " + Label(keys[^1]));
        foreach (var shape in field.ShapeEditors)
            choice.Items.Add(new ComboBoxItem { Tag = shape, Content = shape switch { "Object" => "Подробные настройки", "NamedCollection" => "Именованные настройки", "Collection" => "Список", "Choice" => "Готовый вариант", "Boolean" => "Да / нет", "Number" => "Число", _ => "Строка" } });
        choice.SelectedValue = kind;
        choice.SelectionChanged += (_, _) =>
        {
            if (choice.SelectedValue is not string selected || selected == kind) return;
            Apply(() =>
            {
                var next = selected == "Choice" ? JsonValue.Create(field.Options.FirstOrDefault() ?? "")! : Default(field with { Editor = selected });
                form.SetValue(keys, next);
                form.Document.ProposeRewrite(form.Document.Draft);
            }, true);
        };
        panel.Children.Add(choice);
        if (kind is not null) panel.Children.Add(BuildRow(form, keys, depth, field.ShapeEditors.Contains(kind) ? kind : "Text"));
        return panel;
    }

    private static string? ExtensionMode(JsonObject? value) => value is null ? null :
        value["source"] is JsonObject && value["artifact"] is null ? "source" :
        value["artifact"] is JsonObject && value["source"] is null ? "artifact" : null;

    private FrameworkElement ExtensionRow(ConfigurationForm form, string[] keys, int depth, JsonNode? value)
    {
        var panel = new StackPanel();
        var mode = ExtensionMode(value as JsonObject);
        var selector = new ComboBox { SelectedValuePath = "Tag", Tag = "extension-mode:" + FieldValidation.Pointer(keys), ToolTip = "Источник расширения MCP" };
        System.Windows.Automation.AutomationProperties.SetName(selector, "Источник расширения MCP");
        selector.Items.Add(new ComboBoxItem { Tag = "source", Content = "Исходники расширения" });
        selector.Items.Add(new ComboBoxItem { Tag = "artifact", Content = "Готовое расширение .cfe" });
        selector.SelectedValue = mode;
        selector.SelectionChanged += (_, _) =>
        {
            if (selector.SelectedValue is not string selected || selected == mode) return;
            Apply(() =>
            {
                var extension = form.ReadValue(keys) as JsonObject ?? new JsonObject();
                extension.Remove(selected == "source" ? "artifact" : "source");
                if (extension[selected] is not JsonObject) extension[selected] = new JsonObject();
                form.SetValue(keys, extension);
                form.Document.ProposeRewrite(form.Document.Draft);
            }, true);
        };
        panel.Children.Add(selector);
        panel.Children.Add(BuildRow(form, keys, depth, "Object"));
        return panel;
    }
    private FrameworkElement StepRow(ConfigurationForm form, string[] keys, JsonNode? value, int depth)
    {
        var panel = new StackPanel { Margin = new Thickness(8, 8, 8, 12) };
        var mapping = value as JsonObject;
        var scalar = (mapping?["step"] ?? value) as JsonValue;
        var kind = scalar is not null && scalar.TryGetValue<string>(out var name) ? name : "";
        if (kind == "gateway")
        {
            panel.Children.Add(new TextBlock { Text = "Шлюз" });
            foreach (var key in new[] { "phase", "name", "needs", "success_of", "then", "else" })
                panel.Children.Add(Row(form, [.. keys, key], depth + 1));
            return panel;
        }
        var choice = new ComboBox { ItemsSource = PipelineEditor.Kinds, SelectedItem = kind, ToolTip = "Этап pipeline" };
        System.Windows.Automation.AutomationProperties.SetName(choice, "Этап pipeline: " + FieldValidation.Pointer(keys));
        choice.SelectionChanged += (_, _) => { if (choice.SelectedItem is string selected) Apply(() => PipelineEditor.SetKind(form, keys, selected), true); };
        panel.Children.Add(choice);
        mapping ??= new JsonObject { ["step"] = kind };
        {
            var names = mapping.Select(p => p.Key).Concat(new[] { "timeout" }).Concat(kind != "exec" ? ["needs"] : Array.Empty<string>()).Concat(PipelineEditor.CanRetry(kind) ? ["retry"] : Array.Empty<string>())
                 .Concat(kind == "v8.test.va" ? ["tag", "untag"] : Array.Empty<string>())
                 .Concat(kind == "v8.make.cfe" ? ["extensions"] : Array.Empty<string>())
                .Concat(kind == "exec" ? ["command", "args", "cwd", "env"] : Array.Empty<string>()).Where(p => p != "step").Distinct(StringComparer.Ordinal);
            foreach (var key in names)
            {
                var row = Row(form, [.. keys, key], depth + 1);
                if (key == "retry" && !PipelineEditor.CanRetry(kind)) row.IsEnabled = false;
                panel.Children.Add(row);
                if (mapping.ContainsKey(key) && mapping[key] is not JsonValue)
                    panel.Children.Add(Button("Удалить настройку", () => form.Remove([.. keys, key])));
            }
        }
        return panel;
    }

    private static bool Relevant(ConfigurationForm form, string[] keys, string name, JsonObject value)
    {
        if (form.Format is "runner" or "runner-local" && keys.SequenceEqual(new[] { "tools", "client_mcp", "extension" }) &&
            name is "source" or "artifact" && ExtensionMode(value) is { } mode && name != mode && value[name] is null) return false;
        if (form.Format == "orchestrator" && keys is ["report", "publish", "allure"] && name is "project_id" or "locks") return false;
        if (form.Format != "orchestrator" || value.ContainsKey(name)) return true;
        var kind = value["type"] is JsonValue scalar && scalar.TryGetValue<string>(out var selected) ? selected : null;
        if (keys[^1] == "executor" && kind == "local" && name is "image" or "extra_hosts" or "mounts") return false;
        if (keys[^1] == "infobase" && kind == "file" && name is "server" or "cluster_host" or "ras_port" or "dbms" or "cluster_auth" or "databases" or "locks") return false;
        return true;
    }
    private Button Button(string text, Action action, bool enabled = true)
    {
        var button = new Button { Content = text, IsEnabled = enabled, Margin = new Thickness(0, 4, 8, 4), Padding = new Thickness(10, 5, 10, 5), HorizontalAlignment = HorizontalAlignment.Left };
        button.Click += (_, _) => Apply(action, true); return button;
    }
    private void AddKeyEditor(Panel panel, ConfigurationForm form, string[] keys, bool chooseType)
    {
        var pointer = FieldValidation.Pointer(keys);
        var name = new TextBox { MinWidth = 160, Tag = "new-key:" + pointer, ToolTip = "Имя новой записи", Margin = new Thickness(0, 5, 0, 5) };
        System.Windows.Automation.AutomationProperties.SetName(name, "Имя новой записи");
        panel.Children.Add(name);
        var type = new ComboBox { Tag = "new-type:" + pointer, SelectedValuePath = "Tag" };
        if (chooseType)
        {
            foreach (var (id, label) in new[] { ("Text", "Строка"), ("Boolean", "Да / нет"), ("Number", "Число"), ("Object", "Объект"), ("Collection", "Список") })
                type.Items.Add(new ComboBoxItem { Tag = id, Content = label });
            type.SelectedValue = "Text";
            System.Windows.Automation.AutomationProperties.SetName(type, "Тип новой записи");
            panel.Children.Add(type);
        }
        var add = Button("Добавить запись", () =>
        {
            var descriptor = form.Descriptor([.. keys, name.Text]);
            var next = chooseType ? Default(new FieldDescriptor(form.Format, "", "", (string)type.SelectedValue, "", false)) : Default(descriptor);
            form.AddNamed(keys, name.Text, next);
        });
        add.Tag = "add-key:" + pointer; panel.Children.Add(add);
    }
    private void Apply(Action action, bool rebuild)
    {
        mutating = true;
        try { action(); error.Text = ""; error.Visibility = Visibility.Collapsed; if (rebuild) Rebuild(); else RefreshValidation(); }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or FormatException or OverflowException or System.IO.IOException or UnauthorizedAccessException)
        { error.Text = "Изменение не применено. Проверьте значение и исходный текст."; error.Visibility = Visibility.Visible; }
        finally { mutating = false; }
    }
    private static bool Matches(string[] pattern, string[] keys) => pattern.Length == keys.Length && pattern.Select((part, index) => part == "*" || part == keys[index]).All(match => match);
    private static JsonNode Default(FieldDescriptor? field) => field?.Editor switch { "Object" or "NamedCollection" => new JsonObject(), "Collection" => new JsonArray(), "Step" => JsonValue.Create("v8.prepare")!, "Boolean" => JsonValue.Create(false)!, "Number" => JsonValue.Create(0)!, _ => JsonValue.Create("")! };
    private static int Order(string path) => path switch { "version" => 0, "project" => 1, "workPath" => 2, "tools" => 3, "source-set" => 4, "executor" => 5, "prepare" => 6, "tests" => 7, "profiles" => 8, "pipelines" => 9, "cleanup" => 900, _ => 100 };
    private static string Label(string key) => FieldLabels.Get(key);
}
