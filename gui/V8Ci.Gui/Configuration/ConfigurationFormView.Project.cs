using System.Windows.Documents;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Configuration;

public sealed partial class ConfigurationFormView
{
    public static readonly DependencyProperty EnvironmentSettingsProperty = DependencyProperty.Register(
        nameof(EnvironmentSettings), typeof(EnvironmentWorkspace), typeof(ConfigurationFormView), new PropertyMetadata(null, Changed));

    public EnvironmentWorkspace? EnvironmentSettings
    {
        get => (EnvironmentWorkspace?)GetValue(EnvironmentSettingsProperty);
        set => SetValue(EnvironmentSettingsProperty, value);
    }

    public event RoutedEventHandler? SettingsRequested;
    private ToggleButton? revealedProjectPassword;

    private void AddProjectWorkspace(StackPanel panel, ConfigurationForm form)
    {
        revealedProjectPassword = null;
        var profiles = form.ReadValue(["profiles"]) as JsonObject;
        var names = profiles?.Select(profile => profile.Key).ToArray() ?? [];
        var defaultProfile = form.ReadValue(["default_profile"])?.ToString();
        if (profileDocument != form.Document.Path)
        {
            profileDocument = form.Document.Path;
            editingProfile = defaultProfile is not null && names.Contains(defaultProfile)
                ? defaultProfile : names.FirstOrDefault();
        }
        if (editingProfile is not null && !names.Contains(editingProfile))
            editingProfile = names.FirstOrDefault();

        var title = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var settingsLabel = new StackPanel { Orientation = Orientation.Horizontal };
        settingsLabel.Children.Add(ProjectFieldIcon("settings"));
        settingsLabel.Children.Add(new TextBlock { Text = "Файлы настроек", Margin = new Thickness(6, 0, 0, 0) });
        var settings = new Button { Content = settingsLabel, Margin = new Thickness(10, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(settings, "Файлы настроек");
        settings.Click += (sender, args) => SettingsRequested?.Invoke(sender, args);
        DockPanel.SetDock(settings, Dock.Right);
        title.Children.Add(settings);
        var selectedDefault = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        selectedDefault.Inlines.Add(new Run("По умолчанию   "));
        if (defaultProfile is not null) selectedDefault.Inlines.Add(DefaultStar());
        selectedDefault.Inlines.Add(new Run(defaultProfile ?? "Не задан"));
        selectedDefault.SetResourceReference(ForegroundProperty, "MutedBrush");
        DockPanel.SetDock(selectedDefault, Dock.Right);
        title.Children.Add(selectedDefault);
        title.Children.Add(new TextBlock { Text = "Проект", FontSize = 20, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(title);
        panel.Children.Add(ProjectDivider());

        var workspace = new Grid { Margin = new Thickness(0, 12, 0, 8) };
        workspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(176) });
        workspace.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var list = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        AddHeading(list, "Профили");
        if (names.Length != 0)
        {
            var common = new Button
            {
                Content = new TextBlock { Text = "Подключение проекта", TextWrapping = TextWrapping.Wrap },
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 3, 0, 3),
                Padding = new Thickness(9)
            };
            System.Windows.Automation.AutomationProperties.SetName(common, "Подключение проекта");
            common.BorderBrush = editingProfile is null
                ? (Brush)new BrushConverter().ConvertFromString("#77B6E9")! : Brushes.Transparent;
            if (editingProfile is not null) common.Background = Brushes.Transparent;
            common.Click += (_, _) => { editingProfile = null; Rebuild(); };
            list.Children.Add(common);
        }
        foreach (var name in names)
        {
            var profile = new StackPanel();
            var profileName = new TextBlock { FontWeight = FontWeights.SemiBold };
            profileName.Inlines.Add(new Run(name));
            if (name == defaultProfile)
            {
                profileName.Inlines.Add(new Run("  "));
                profileName.Inlines.Add(DefaultStar());
            }
            profile.Children.Add(profileName);
            var summary = new TextBlock { Text = ProfileSummary(form, name), Margin = new Thickness(0, 4, 0, 0), FontSize = 12,
                TextWrapping = TextWrapping.Wrap };
            summary.SetResourceReference(ForegroundProperty, "MutedBrush");
            profile.Children.Add(summary);
            var row = new Button { Content = profile, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 3, 0, 3), Padding = new Thickness(9) };
            System.Windows.Automation.AutomationProperties.SetName(row, "Профиль " + name);
            if (name == editingProfile)
                row.BorderBrush = (Brush)new BrushConverter().ConvertFromString("#77B6E9")!;
            else
            {
                row.BorderBrush = Brushes.Transparent;
                row.Background = Brushes.Transparent;
            }
            row.Click += (_, _) => { editingProfile = name; Rebuild(); };
            var actions = new ContextMenu();
            foreach (var (label, action) in new (string, Action)[]
            {
                ("Копировать…", () => ProfileNameDialog(form, true, false, name)),
                ("Переименовать…", () => ProfileNameDialog(form, false, true, name)),
                ("Удалить…", () => DeleteProfile(form, name)),
            })
            {
                var item = new MenuItem { Header = label };
                item.Click += (_, _) => action();
                actions.Items.Add(item);
            }
            row.ContextMenu = actions;
            list.Children.Add(row);
        }
        var add = new Button { Content = "+ Добавить", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        add.Click += (_, _) => ProfileNameDialog(form, false, false);
        list.Children.Add(add);
        if (defaultProfile is null)
        {
            var root = form.ReadValue(["infobase"]) is JsonObject
                ? $"Без выбора — {ProfileSummary(form, null)}"
                : "Без выбора укажите профиль на запуске";
            list.Children.Add(new TextBlock { Text = root, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });
        }
        workspace.Children.Add(list);

        var fields = new StackPanel();
        Grid.SetColumn(fields, 1);
        workspace.Children.Add(fields);
        panel.Children.Add(workspace);
        var nameHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        if (editingProfile is { } selected)
        {
            FrameworkElement defaultAction;
            if (selected == defaultProfile)
            {
                var current = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
                current.SetResourceReference(ForegroundProperty, "MutedBrush");
                current.Inlines.Add(DefaultStar());
                current.Inlines.Add(new Run("По умолчанию"));
                defaultAction = current;
            }
            else
            {
                var makeDefault = new Button { Content = "Сделать по умолчанию" };
                makeDefault.Click += (_, _) => Apply(() => form.SetValue(["default_profile"], JsonValue.Create(selected)), true);
                defaultAction = makeDefault;
            }
            DockPanel.SetDock(defaultAction, Dock.Right);
            nameHeader.Children.Add(defaultAction);
        }
        nameHeader.Children.Add(new TextBlock { Text = editingProfile is null ? "Подключение проекта" : $"Профиль {editingProfile}", FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        fields.Children.Add(nameHeader);

        var baseConfig = Effective(form, editingProfile, "infobase");
        var executor = Effective(form, editingProfile, "executor");
        var server = baseConfig?["type"]?.ToString() == "server";
        var docker = executor?["type"]?.ToString() == "docker";
        var type = new UniformGrid { Columns = 2 };
        type.Children.Add(ProjectChoice("Тип базы", server ? "server" : "file", [("file", "Файловая"), ("server", "Серверная")],
            value => Apply(() => ChangeProjectType(form, "infobase", value), true)));
        type.Children.Add(ProjectChoice("Среда выполнения", docker ? "docker" : "local", [("local", "На компьютере"), ("docker", "Docker")],
            value => Apply(() => ChangeProjectType(form, "executor", value), true)));
        fields.Children.Add(type);
        if (!docker)
            fields.Children.Add(ProjectSeedInput(form, server));

        ProjectFieldBinding? binding = Documents is { } documents && EnvironmentSettings is { } environment
            ? new ProjectFieldBinding(documents, environment) : null;
        FrameworkElement Input(string key, string label) =>
            binding is null ? CompactField(form, ProfilePath(form, "infobase", key), label)
                : ProjectBoundInput(binding, key, label);

        AddHeading(fields, "Подключение к 1С");
        if (server) fields.Children.Add(Input("server", "Сервер 1С"));
        var credentials = new UniformGrid { Columns = 2 };
        credentials.Children.Add(Input("user", "Пользователь 1С"));
        credentials.Children.Add(Input("password", "Пароль 1С"));
        fields.Children.Add(credentials);

        if (server)
        {
            AddHeading(fields, "Подключение к СУБД");
            var database = new UniformGrid { Columns = 2 };
            database.Children.Add(ProjectChoice("СУБД", baseConfig?["dbms"]?["kind"]?.ToString() ?? "postgresql",
                [("postgresql", "PostgreSQL"), ("mssql", "Microsoft SQL Server")],
                value => Apply(() => WriteProjectField(form, "infobase", "dbms.kind", value), false)));
            database.Children.Add(Input("dbms.server", "Сервер СУБД"));
            database.Children.Add(Input("dbms.user", "Пользователь"));
            database.Children.Add(Input("dbms.password", "Пароль"));
            fields.Children.Add(database);
        }

        if (docker && EnvironmentSettings is { } workspaceEnvironment)
        {
            fields.Children.Add(ProjectDivider());
            fields.Children.Add(ProjectHaspInput(form, executor, workspaceEnvironment));
        }
    }

    private FrameworkElement ProjectSeedInput(ConfigurationForm form, bool server)
    {
        var row = ProjectFieldLabel("Исходная база");
        var dock = new DockPanel();
        var initial = Effective(form, editingProfile, "infobase")?["seed"]?.ToString() ?? "";
        var box = new TextBox { Text = initial, MinHeight = 34 };
        System.Windows.Automation.AutomationProperties.SetName(box, "Исходная база");
        var browse = new Button { Content = "…", Width = 36, Margin = new Thickness(6, 0, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right);
        dock.Children.Add(browse);
        dock.Children.Add(box);
        row.Children.Add(dock);
        void Commit(string value) => Apply(() =>
        {
            if (value.Length > 0 && !value.Contains("${", StringComparison.Ordinal) &&
                !value.EndsWith(".dt", StringComparison.OrdinalIgnoreCase) &&
                (server || !value.EndsWith(".1cd", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Проверьте расширение исходной базы.");
            var keys = EnsureProfileObject(form, "infobase");
            if (value.Length == 0) form.Remove([.. keys, "seed"]);
            else form.SetValue([.. keys, "seed"], JsonValue.Create(value));
        }, true);
        box.LostKeyboardFocus += (_, _) => { if (box.Text != initial) Commit(box.Text.Trim()); };
        browse.Click += (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                CheckFileExists = true,
                Filter = server ? "Резервная копия 1С (*.dt)|*.dt" : "Файловая база 1С (*.1cd;*.dt)|*.1cd;*.dt",
            };
            if (picker.ShowDialog(Window.GetWindow(this)) == true) Commit(picker.FileName);
        };
        return row;
    }

    private static Run DefaultStar()
    {
        var star = new Run("★  ");
        star.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");
        return star;
    }

    internal static FrameworkElement ProjectFieldIcon(string name)
    {
        var geometry = name switch
        {
            "chevron" => "M 3,6 L 8,11 13,6",
            "settings" => "M 8,14 L 2,14 2,2 8,2 11,5 11,7 M 8,2 L 8,5 11,5 M 8,12 L 13,7 15,9 10,14 7,15 Z",
            "eye-off" => "M 1,8 Q 8,1 15,8 Q 8,15 1,8 M 3,3 L 13,13",
            _ => "M 1,8 Q 8,1 15,8 Q 8,15 1,8 M 8,5.5 A 2.5,2.5 0 1 1 7.99,5.5",
        };
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometry), Width = 16, Height = 16, Stretch = Stretch.None,
            StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        };
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, name == "chevron" ? "AccentBrush" : "MutedBrush");
        return icon;
    }

    internal static void StyleFieldEditor(Control editor)
    {
        editor.BorderThickness = new Thickness(0);
        editor.Background = Brushes.Transparent;
    }

    internal static void StyleFieldAction(ButtonBase action)
    {
        action.Width = 34;
        action.MinHeight = 34;
        action.Padding = new Thickness(0);
        action.SetResourceReference(TemplateProperty, "ProjectFieldActionTemplate");
    }

    private FrameworkElement ProjectBoundInput(ProjectFieldBinding binding, string key, string label)
    {
        var profile = editingProfile ?? "";
        var bound = binding.Read(profile, key);
        var body = ProjectFieldLabel(label);
        var input = new DockPanel();
        var choose = new Button { Content = ProjectFieldIcon("chevron"), ToolTip = "Выбрать переменную" };
        StyleFieldAction(choose);
        System.Windows.Automation.AutomationProperties.SetName(choose, "Выбрать переменную");
        DockPanel.SetDock(choose, Dock.Right);
        input.Children.Add(choose);
        choose.Click += (_, _) =>
        {
            var current = binding.Read(profile, key);
            var menu = new ContextMenu { PlacementTarget = choose };
            if (current.Variable is not null && !current.IsSecret)
            {
                var unlink = new MenuItem { Header = "Отвязать переменную", IsEnabled = current.IsDefined };
                unlink.Click += (_, _) => Apply(() => binding.Bind(profile, key, null), true);
                menu.Items.Add(unlink);
            }
            foreach (var name in binding.VariablesFor(key))
            {
                var item = new MenuItem { Header = new TextBlock { Text = "${" + name + "}" }, IsChecked = name == current.Variable };
                item.Click += (_, _) => Apply(() => binding.Bind(profile, key, name), true);
                menu.Items.Add(item);
            }
            var entry = new TextBox { MinWidth = 200, ToolTip = "Имя переменной без скобок. Нажмите Enter." };
            System.Windows.Automation.AutomationProperties.SetName(entry, "Имя переменной");
            entry.PreviewKeyDown += (_, args) =>
            {
                if (args.Key != System.Windows.Input.Key.Enter) return;
                args.Handled = true;
                Apply(() => binding.Bind(profile, key, entry.Text.Trim()), true);
                menu.IsOpen = false;
            };
            menu.Items.Add(new MenuItem { Header = "Указать имя переменной", Items = { new MenuItem { Header = entry, StaysOpenOnClick = true } } });
            choose.ContextMenu = menu;
            menu.IsOpen = true;
        };
        var reference = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 5, 0) };
        reference.SetResourceReference(ForegroundProperty, "MutedBrush");
        DockPanel.SetDock(reference, Dock.Right);
        input.Children.Add(reference);
        UpdateReference(bound);
        var savedValue = bound.Value ?? "";

        void UpdateReference(BoundField field)
        {
            reference.Text = field.Variable is { } variable ? "${" + variable + "}" : "";
            reference.Visibility = field.Variable is null ? Visibility.Collapsed : Visibility.Visible;
        }

        void CommitValue(Control editor, string value)
        {
            if (value == savedValue) return;
            Apply(() =>
            {
                binding.Edit(profile, key, value);
                var current = binding.Read(profile, key);
                savedValue = value;
                UpdateReference(current);
                editor.ToolTip = current.IsDefined ? null : "Не задан";
            }, false);
        }

        if (bound.IsSecret)
        {
            var password = new PasswordBox { Password = bound.Value ?? "", MinHeight = 34, ToolTip = bound.IsDefined ? null : "Не задан" };
            var plain = new TextBox { Visibility = Visibility.Collapsed, MinHeight = 34 };
            StyleFieldEditor(password);
            StyleFieldEditor(plain);
            var reveal = new ToggleButton { Content = ProjectFieldIcon("eye"), ToolTip = "Показать пароль" };
            StyleFieldAction(reveal);
            System.Windows.Automation.AutomationProperties.SetName(reveal, "Показать пароль");
            System.Windows.Automation.AutomationProperties.SetName(password, label);
            System.Windows.Automation.AutomationProperties.SetName(plain, label);
            reveal.Checked += (_, _) =>
            {
                if (revealedProjectPassword is { } revealed && !ReferenceEquals(revealed, reveal))
                    revealed.IsChecked = false;
                revealedProjectPassword = reveal;
                reveal.Content = ProjectFieldIcon("eye-off");
                reveal.ToolTip = "Скрыть пароль";
                System.Windows.Automation.AutomationProperties.SetName(reveal, "Скрыть пароль");
                plain.Text = password.Password;
                plain.Visibility = Visibility.Visible;
                password.Visibility = Visibility.Collapsed;
            };
            reveal.Unchecked += (_, _) =>
            {
                if (ReferenceEquals(revealedProjectPassword, reveal)) revealedProjectPassword = null;
                reveal.Content = ProjectFieldIcon("eye");
                reveal.ToolTip = "Показать пароль";
                System.Windows.Automation.AutomationProperties.SetName(reveal, "Показать пароль");
                password.Password = plain.Text;
                plain.Text = "";
                plain.Visibility = Visibility.Collapsed;
                password.Visibility = Visibility.Visible;
            };
            password.LostKeyboardFocus += (_, _) =>
            {
                if (password.Visibility == Visibility.Visible) CommitValue(password, password.Password);
            };
            plain.LostKeyboardFocus += (_, _) =>
            {
                if (plain.Visibility == Visibility.Visible) CommitValue(plain, plain.Text);
            };
            DockPanel.SetDock(reveal, Dock.Right);
            input.Children.Insert(0, reveal);
            var editors = new Grid();
            editors.Children.Add(password);
            editors.Children.Add(plain);
            input.Children.Add(editors);
        }
        else
        {
            var box = new TextBox { Text = bound.Value ?? "", MinHeight = 34, ToolTip = bound.IsDefined ? null : "Не задан" };
            StyleFieldEditor(box);
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            box.LostKeyboardFocus += (_, _) => CommitValue(box, box.Text);
            input.Children.Add(box);
        }
        body.Children.Add(ProjectFieldChrome(input));
        AddProfileImpact(body, input, bound.Variable is { } linked ? binding.AffectedProfiles(linked) : []);
        return body;
    }

    private static void AddProfileImpact(StackPanel body, FrameworkElement input, IReadOnlyList<string> profiles)
    {
        if (profiles.Count == 0) return;
        var hint = new TextBlock
        {
            Text = "Используют значение: " + string.Join(", ", profiles),
            TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, FontSize = 12,
            Margin = new Thickness(0, 3, 0, 0),
        };
        hint.SetResourceReference(ForegroundProperty, "MutedBrush");
        input.IsKeyboardFocusWithinChanged += (_, _) =>
            hint.Visibility = input.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
        body.Children.Add(hint);
    }

    private FrameworkElement ProjectHaspInput(ConfigurationForm form, JsonObject? executor, EnvironmentWorkspace environment)
    {
        const string variable = "ONEC_HASP_SERVER";
        var body = ProjectFieldLabel("HASP-сервер (необязательно)");
        if (Documents is { } documents && new ProjectFieldBinding(documents, environment).IsSecretVariable(variable))
        {
            body.Children.Add(new TextBox
            {
                IsReadOnly = true,
                Text = "Скрыто",
                ToolTip = "Эта переменная также используется для секрета.",
            });
            return body;
        }
        var enabled = (executor?["env"] as JsonArray)?.Any(value => value?.ToString() == variable) == true;
        var initial = enabled ? environment.ReadValue(variable) ?? Environment.GetEnvironmentVariable(variable) ?? "" : "";
        var row = new DockPanel();
        var reference = new TextBlock { Text = "${ONEC_HASP_SERVER}", Visibility = enabled ? Visibility.Visible : Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 9, 0) };
        reference.SetResourceReference(ForegroundProperty, "MutedBrush");
        var choose = new Button { Content = ProjectFieldIcon("chevron"), ToolTip = "Выбрать переменную HASP-сервера" };
        StyleFieldAction(choose);
        System.Windows.Automation.AutomationProperties.SetName(choose, "Выбрать переменную HASP-сервера");
        DockPanel.SetDock(choose, Dock.Right);
        var menu = new ContextMenu { PlacementTarget = choose };
        var choice = new MenuItem { Header = new TextBlock { Text = "${ONEC_HASP_SERVER}" }, IsChecked = enabled };
        choice.Click += (_, _) => Apply(() => SetForwarding(true), true);
        menu.Items.Add(choice);
        if (enabled)
        {
            var unlink = new MenuItem { Header = "Отвязать переменную" };
            unlink.Click += (_, _) => Apply(() => SetForwarding(false), true);
            menu.Items.Add(unlink);
        }
        choose.ContextMenu = menu;
        choose.Click += (_, _) => menu.IsOpen = true;
        row.Children.Add(choose);
        DockPanel.SetDock(reference, Dock.Right);
        row.Children.Add(reference);
        var input = new TextBox { Text = initial, MinHeight = 34 };
        StyleFieldEditor(input);
        System.Windows.Automation.AutomationProperties.SetName(input, "HASP-сервер (необязательно)");
        input.LostKeyboardFocus += (_, _) =>
        {
            if (input.Text == initial) return;
            Apply(() =>
            {
                SetForwarding(!string.IsNullOrWhiteSpace(input.Text));
                if (input.Text.Trim() is { Length: > 0 } next && Documents is { } documents)
                {
                    environment.TrackAffectedProfiles(variable, new ProjectFieldBinding(documents, environment).AffectedProfiles(variable));
                    environment.Set(variable, EnvValueKind.Value, next);
                }
            }, true);
        };
        void SetForwarding(bool forward)
        {
            var settings = EnsureProfileObject(form, "executor");
            var names = (form.ReadValue([.. settings, "env"]) as JsonArray)?
                .Select(entry => entry?.GetValue<string>()).Where(name => name != variable).ToList() ?? [];
            if (forward) names.Add(variable);
            form.SetValue([.. settings, "env"], new JsonArray(names.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()));
        }
        row.Children.Add(input);
        body.Children.Add(ProjectFieldChrome(row));
        if (Documents is { } current)
            AddProfileImpact(body, row, new ProjectFieldBinding(current, environment).AffectedProfiles(variable));
        return body;
    }

    private void ChangeProjectType(ConfigurationForm form, string root, string value)
    {
        var keys = EnsureProfileObject(form, root);
        ChangeProfileType(form, [.. keys, "type"], value);
    }

    private void WriteProjectField(ConfigurationForm form, string root, string path, string value)
        => form.SetValue([.. EnsureProfileObject(form, root), .. path.Split('.')], JsonValue.Create(value));

    private string[] EnsureProfileObject(ConfigurationForm form, string root)
    {
        if (editingProfile is null)
        {
            if (root == "infobase" && form.ReadValue([root]) is null)
                form.SetValue([root], new JsonObject { ["type"] = "file" });
            return [root];
        }
        string[] keys = ["profiles", editingProfile, root];
        if (form.ReadValue(keys) is null && form.ReadValue([root]) is JsonObject inherited)
            form.SetValue(keys, inherited);
        return keys;
    }

    private string[] ProfilePath(ConfigurationForm form, string root, string key) =>
        editingProfile is not null && form.ReadValue(["profiles", editingProfile, root]) is not null
            ? ["profiles", editingProfile, root, .. key.Split('.')]
            : [root, .. key.Split('.')];

    private static JsonObject? Effective(ConfigurationForm form, string? name, string root) =>
        ((name is null ? null : form.ReadValue(["profiles", name, root])) ?? form.ReadValue([root])) as JsonObject;

    private static string ProfileSummary(ConfigurationForm form, string? name)
    {
        var type = Effective(form, name, "infobase")?["type"]?.ToString() switch
        { "server" => "Серверная", "file" => "Файловая", _ => "База не настроена" };
        var executor = Effective(form, name, "executor")?["type"]?.ToString() == "docker" ? "Docker" : "На компьютере";
        return $"{type} · {executor}";
    }

    private static StackPanel ProjectFieldLabel(string label)
    {
        var body = new StackPanel { Margin = new Thickness(0, 0, 8, 8) };
        body.Children.Add(new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        return body;
    }

    private static StackPanel ProjectChoice(string label, string value, (string Key, string Label)[] options, Action<string> change)
    {
        var body = ProjectFieldLabel(label);
        var combo = new ComboBox { SelectedValuePath = "Tag", MinHeight = 34 };
        System.Windows.Automation.AutomationProperties.SetName(combo, label);
        foreach (var option in options)
            combo.Items.Add(new ComboBoxItem { Tag = option.Key, Content = option.Label });
        combo.SelectedValue = value;
        combo.SelectionChanged += (_, _) => { if (combo.SelectedValue is string selected) change(selected); };
        body.Children.Add(combo);
        return body;
    }

    private static Border ProjectDivider()
    {
        var divider = new Border { Height = 1, Margin = new Thickness(0, 5, 0, 10) };
        divider.SetResourceReference(BackgroundProperty, "BorderBrush");
        return divider;
    }

    internal static Border ProjectFieldChrome(FrameworkElement input)
    {
        var chrome = new Border { Child = input, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1) };
        chrome.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        chrome.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        input.IsKeyboardFocusWithinChanged += (_, args) =>
            chrome.SetResourceReference(Border.BorderBrushProperty, args.NewValue is true ? "AccentBrush" : "BorderBrush");
        return chrome;
    }
}
