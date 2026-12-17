using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace V8Ci.Gui.Configuration;

public sealed partial class ConfigurationFormView
{
    private bool compactFields;
    private readonly Dictionary<(string Document, string Pointer, string Kind), JsonObject> typeDrafts = [];
    private string? editingProfile;
    private string? profileDocument;
    public string? EditingProfile => editingProfile;
    public string? RequestedEnvironmentVariable { get; private set; }
    public event EventHandler? EnvironmentRequested;
    public event EventHandler? DockerRequested;

    private void AddProject(StackPanel panel, ConfigurationForm form)
    {
        var pairs = new UniformGrid { Columns = 2 };
        foreach (var key in new[] { "default_pipeline", "default_profile" })
        {
            var cell = new StackPanel { Margin = new Thickness(0, 0, 12, 6) };
            cell.Children.Add(new TextBlock { Text = key == "default_pipeline" ? "Pipeline по умолчанию" : "Профиль по умолчанию", Margin = new Thickness(0, 0, 0, 3) });
            var source = form.ReadValue([key == "default_pipeline" ? "pipelines" : "profiles"]) as JsonObject;
            var values = (source?.Select(entry => entry.Key) ?? []).Prepend("Не задан").ToList();
            var current = form.ReadValue([key])?.ToString();
            if (current is not null && !values.Contains(current)) values.Add(current);
            var choice = new ComboBox { ItemsSource = values, SelectedItem = current ?? "Не задан", Tag = "/" + key };
            System.Windows.Automation.AutomationProperties.SetName(choice, Label(key));
            choice.SelectionChanged += (_, _) => Apply(() => { if (choice.SelectedItem is string next && next != "Не задан") form.SetValue([key], JsonValue.Create(next)); else form.Remove([key]); }, false);
            cell.Children.Add(choice); pairs.Children.Add(cell);
        }
        panel.Children.Add(pairs);
        AddHeading(panel, "Очистка после сборки");
        var cleanup = new UniformGrid { Columns = 2 };
        cleanup.Children.Add(CompactField(form, ["cleanup", "enabled"], "Включена"));
        cleanup.Children.Add(CompactField(form, ["cleanup", "timeout"], "Таймаут очистки")); panel.Children.Add(cleanup);
        panel.Children.Add(new Expander { Header = "Подготовка базы", IsExpanded = false, Content = Row(form, ["prepare"], 1), Margin = new Thickness(0, 6, 0, 0) });
    }

    private void AddProfiles(StackPanel panel, ConfigurationForm form)
    {
        var profiles = form.ReadValue(["profiles"]) as JsonObject;
        var names = profiles?.Select(entry => entry.Key).ToArray() ?? [];
        if (profileDocument != form.Document.Path)
        { profileDocument = form.Document.Path; editingProfile = form.ReadValue(["default_profile"])?.ToString() ?? names.FirstOrDefault(); }
        if (editingProfile is not null && !names.Contains(editingProfile)) editingProfile = names.FirstOrDefault();
        var toolbar = new DockPanel { Tag = "profiles-toolbar", Margin = new Thickness(0, 0, 0, 8) };
        var env = new Button { Content = "Переменные и пароли…", Margin = new Thickness(8, 0, 0, 0) };
        env.Click += (_, _) => EnvironmentRequested?.Invoke(this, EventArgs.Empty);
        DockPanel.SetDock(env, Dock.Right); toolbar.Children.Add(env);
        var actions = new Button { Content = "Действия ⌄", Margin = new Thickness(8, 0, 0, 0) };
        var menu = new ContextMenu(); actions.ContextMenu = menu;
        void Action(string label, Action action, bool enabled = true)
        { var item = new MenuItem { Header = label, IsEnabled = enabled }; item.Click += (_, _) => action(); menu.Items.Add(item); }
        Action("Добавить профиль…", () => ProfileNameDialog(form, false, false));
        Action("Копировать профиль…", () => ProfileNameDialog(form, true, false), editingProfile is not null);
        Action("Переименовать…", () => ProfileNameDialog(form, false, true), editingProfile is not null);
        Action("Удалить профиль…", () => DeleteProfile(form), editingProfile is not null);
        actions.Click += (_, _) => { menu.PlacementTarget = actions; menu.IsOpen = true; };
        DockPanel.SetDock(actions, Dock.Right); toolbar.Children.Add(actions);
        var selection = new ComboBox { Tag = "profile-selector", SelectedValuePath = "Tag",  };
        selection.Items.Add(new ComboBoxItem { Content = "Общие настройки", Tag = "" });
        foreach (var name in names) selection.Items.Add(new ComboBoxItem { Content = name, Tag = name });
        selection.SelectedValue = editingProfile ?? "";
        System.Windows.Automation.AutomationProperties.SetName(selection, "Редактируемый профиль");
        selection.SelectionChanged += (_, _) => { editingProfile = selection.SelectedValue as string; if (editingProfile == "") editingProfile = null; Rebuild(); };
        toolbar.Children.Add(selection); panel.Children.Add(toolbar);

        var basePath = editingProfile is null ? new[] { "infobase" } : new[] { "profiles", editingProfile, "infobase" };
        var executorPath = editingProfile is null ? new[] { "executor" } : new[] { "profiles", editingProfile, "executor" };
        var inheritedBase = editingProfile is not null && form.ReadValue(basePath) is null;
        var inheritedExecutor = editingProfile is not null && form.ReadValue(executorPath) is null;
        var effectiveBase = inheritedBase ? new[] { "infobase" } : basePath;
        var effectiveExecutor = inheritedExecutor ? new[] { "executor" } : executorPath;
        var ib = form.ReadValue(effectiveBase) as JsonObject;
        var executor = form.ReadValue(effectiveExecutor) as JsonObject;
        var baseBody = new StackPanel();
        ObjectHeading(panel, "База", form, basePath, inheritedBase, new JsonObject { ["type"] = "file" });
        var pair = new UniformGrid { Columns = 2 };
        pair.Children.Add(CompactField(form, [.. effectiveBase, "type"], "Тип"));
        pair.Children.Add(CompactField(form, [.. effectiveBase, "seed"], "Исходная база")); baseBody.Children.Add(pair);
        if (ib?["seed"]?.ToString() is { } seed)
        {
            var issue = seed.StartsWith("image:", StringComparison.OrdinalIgnoreCase) && executor?["type"]?.ToString() != "docker"
                ? "Исходная база image: требует выполнения в Docker."
                : ib?["type"]?.ToString() == "server" && !seed.Contains("${", StringComparison.Ordinal) && !seed.EndsWith(".dt", StringComparison.OrdinalIgnoreCase)
                    ? "Для серверной базы укажите исходный файл .dt." : null;
            if (issue is not null) { var warning = new TextBlock { Text = issue, TextWrapping = TextWrapping.Wrap }; warning.SetResourceReference(ForegroundProperty, "ErrorBrush"); baseBody.Children.Add(warning); }
        }

        AddHeading(baseBody, "Подключение");
        var connection = new UniformGrid { Columns = 2 };
        if (ib?["type"]?.ToString() == "server")
        {
            foreach (var (path, label) in new[] { ("server", "Сервер 1С"), ("dbms.kind", "СУБД"), ("user", "Пользователь 1С"), ("dbms.server", "Сервер СУБД"), ("password", "Пароль 1С · переменная"), ("dbms.user", "Пользователь СУБД"), ("dbms.password", "Пароль СУБД · переменная") })
                connection.Children.Add(CompactField(form, [.. effectiveBase, .. path.Split('.')], label));
        }
        else
        {
            connection.Children.Add(CompactField(form, [.. effectiveBase, "user"], "Пользователь 1С"));
            connection.Children.Add(CompactField(form, [.. effectiveBase, "password"], "Пароль 1С · переменная"));
        }
        baseBody.Children.Add(connection); baseBody.IsEnabled = !inheritedBase; panel.Children.Add(baseBody);
        ObjectHeading(panel, "Выполнение", form, executorPath, inheritedExecutor, new JsonObject { ["type"] = "local" });
        var execution = new UniformGrid { Columns = 2 };
        execution.Children.Add(CompactField(form, [.. effectiveExecutor, "type"], "Где выполнять"));
        if (executor?["type"]?.ToString() == "docker" && editingProfile is null)
            execution.Children.Add(CompactField(form, [.. effectiveExecutor, "image"], "Образ Docker"));
        else if (executor?["type"]?.ToString() == "docker")
        { var docker = new Button { Content = "Управление образом →", ToolTip = "Открыть раздел «Серверы»", Margin = new Thickness(6, 18, 0, 4) }; docker.Click += (_, _) => DockerRequested?.Invoke(this, EventArgs.Empty); execution.Children.Add(docker); }
        ((FrameworkElement)execution.Children[0]).IsEnabled = !inheritedExecutor; panel.Children.Add(execution);
        if (executor?["type"]?.ToString() == "docker")
        {
            AddHeading(panel, "Лицензирование 1С");
            var licensing = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            var enabled = new CheckBox { Content = "Использовать сервер лицензирования 1С", IsChecked = (executor["env"] as JsonArray)?.Any(value => value?.ToString() == "ONEC_HASP_SERVER") == true, IsEnabled = !inheritedExecutor };
            System.Windows.Automation.AutomationProperties.SetName(enabled, "Использовать сервер лицензирования 1С");
            void SetLicensing(bool use) => Apply(() =>
            {
                var names = (form.ReadValue([.. effectiveExecutor, "env"]) as JsonArray)?.Select(value => value?.ToString() ?? "").Where(name => name != "ONEC_HASP_SERVER").ToList() ?? [];
                if (use) names.Add("ONEC_HASP_SERVER");
                form.SetValue([.. effectiveExecutor, "env"], new JsonArray(names.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()));
            }, false);
            enabled.Checked += (_, _) => SetLicensing(true);
            enabled.Unchecked += (_, _) => SetLicensing(false);
            licensing.Children.Add(enabled);
            licensing.Children.Add(new TextBlock { Text = "Адрес хранится в окружении проекта и передаётся в Docker как ONEC_HASP_SERVER. При выключении сохранённое значение остаётся в окружении.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 6) });
            var configure = new Button { Content = "Сервер лицензирования 1С…", HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = inheritedExecutor ? "Сначала нажмите «Настроить выполнение» для этого профиля; значение переменной хранится в окружении проекта." : "Задать значение ONEC_HASP_SERVER в окружении проекта." };
            System.Windows.Automation.AutomationProperties.SetName(configure, "Настроить сервер лицензирования 1С");
            configure.Click += (_, _) =>
            {
                RequestedEnvironmentVariable = "ONEC_HASP_SERVER";
                try { EnvironmentRequested?.Invoke(this, EventArgs.Empty); }
                finally { RequestedEnvironmentVariable = null; }
            };
            licensing.Children.Add(configure); panel.Children.Add(licensing);
        }
        var advanced = new StackPanel();
        if (ib?["type"]?.ToString() == "server")
        {
            var bases = new UniformGrid { Columns = 2 };
            foreach (var (key, label) in new[] { ("prepare", "База подготовки"), ("syntax", "База синтаксической проверки"), ("yaxunit", "База YAxUnit"), ("va", "База Vanessa") }) bases.Children.Add(CompactField(form, [.. effectiveBase, "databases", key], label));
            bases.IsEnabled = !inheritedBase; advanced.Children.Add(bases);
            var options = new StackPanel { IsEnabled = !inheritedBase };
            foreach (var key in new[] { "cluster_host", "ras_port", "cluster_auth", "locks" }) options.Children.Add(Row(form, [.. effectiveBase, key], 1)); advanced.Children.Add(options);
        }
        if (executor?["type"]?.ToString() == "docker" && editingProfile is null)
            foreach (var key in new[] { "extra_hosts", "mounts" }) advanced.Children.Add(Row(form, [.. effectiveExecutor, key], 1));
        var envList = Row(form, [.. effectiveExecutor, "env"], 1); envList.IsEnabled = !inheritedExecutor; advanced.Children.Add(envList);
        var expander = new Expander { Header = "Дополнительно", IsExpanded = false, Content = advanced, Margin = new Thickness(0, 6, 0, 0) };
        // Keep validation for hidden advanced fields discoverable without duplicating diagnostics.
        var advancedErrors = diagnostics.Where(issue => issue.DocumentPath == form.Document.Path &&
            (issue.Pointer.StartsWith(FieldValidation.Pointer(effectiveBase) + "/locks", StringComparison.Ordinal) || issue.Pointer.StartsWith(FieldValidation.Pointer(effectiveBase) + "/databases", StringComparison.Ordinal))).ToArray();
        if (advancedErrors.Length > 0) { expander.Header = "Дополнительно · есть ошибки"; expander.IsExpanded = true; }
        panel.Children.Add(expander);
    }

    private FrameworkElement CompactField(ConfigurationForm form, string[] keys, string label)
    {
        var result = Row(form, keys, 1); result.Margin = new Thickness(0, 0, 10, 3);
        if (result is StackPanel { Children.Count: > 0 } stack && stack.Children[0] is Grid grid && grid.Children[0] is TextBlock caption)
        {
            caption.Text = label; caption.FontSize = 12; caption.Margin = new Thickness(0, 0, 0, 2); grid.Margin = new Thickness(0);
            if (grid.Children[1] is Control input) input.Padding = new Thickness(6, 2, 6, 2);
            if (grid.Children[1] is ComboBox && form.Descriptor(keys) is { } descriptor)
            {
                var choice = new ComboBox { SelectedValuePath = "Tag", Tag = FieldValidation.Pointer(keys), Padding = new Thickness(6, 2, 6, 2) };
                System.Windows.Automation.AutomationProperties.SetName(choice, label);
                foreach (var value in descriptor.Options)
                    choice.Items.Add(new ComboBoxItem { Tag = value, Content = value switch { "file" => "Файловая", "server" => "Серверная", "local" => "На компьютере", "docker" => "Docker", "postgresql" => "PostgreSQL", "mssql" => "Microsoft SQL Server", _ => value } });
                choice.SelectedValue = form.ReadValue(keys)?.ToString();
                choice.SelectionChanged += (_, _) => { if (choice.SelectedValue is string value) Apply(() => { if (keys[^1] == "type") ChangeProfileType(form, keys, value); else form.SetValue(keys, JsonValue.Create(value)); }, keys[^1] == "type"); };
                grid.Children.RemoveAt(1); Grid.SetRow(choice, 1); grid.Children.Add(choice);
            }
        }
        return result;
    }
    private void ChangeProfileType(ConfigurationForm form, string[] keys, string kind)
    {
        var parent = keys[..^1]; var current = form.ReadValue(parent) as JsonObject;
        var pointer = FieldValidation.Pointer(parent);
        if (current?["type"]?.ToString() is { } previous)
        {
            if (previous == kind) return;
            typeDrafts[(form.Document.Path, pointer, previous)] = current;
        }
        if (typeDrafts.TryGetValue((form.Document.Path, pointer, kind), out var draft))
        { form.SetValue(parent, draft); form.Document.ProposeRewrite(form.Document.Draft); }
        else form.SetValue(keys, JsonValue.Create(kind));
    }
    private static void AddHeading(StackPanel panel, string label) => panel.Children.Add(new TextBlock { Text = label, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 5) });
    private void ObjectHeading(StackPanel panel, string label, ConfigurationForm form, string[] keys, bool inherited, JsonObject initial)
    {
        var header = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        if (editingProfile is not null)
        {
            var action = Button(inherited ? (form.ReadValue([keys[^1]]) is null ? "Настроить " + label.ToLowerInvariant() : "Изменить для профиля") : "Использовать общие", () =>
            {
                if (inherited) form.SetValue(keys, form.ReadValue([keys[^1]]) ?? initial);
                else if (Confirm("Убрать настройки «" + label + "» профиля и использовать общие?")) form.Remove(keys);
            });
            action.Margin = new Thickness(4, 0, 0, 0); action.Padding = new Thickness(6, 3, 6, 3); action.FontSize = 12;
            DockPanel.SetDock(action, Dock.Right); header.Children.Add(action);
        }
        header.Children.Add(new TextBlock { Text = label, FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (inherited && form.ReadValue([keys[^1]]) is not null) header.Children.Add(new TextBlock { Text = "Общие настройки", Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(header);
    }
    private bool Confirm(string text) => MessageBox.Show(Window.GetWindow(this), text, "Профили", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
    private void ProfileNameDialog(ConfigurationForm form, bool copy, bool rename, string? targetProfile = null)
    {
        var sourceProfile = targetProfile ?? editingProfile;
        var name = new TextBox { Text = rename ? sourceProfile ?? "" : "", Margin = new Thickness(12) };
        var accept = new Button { Content = "Применить", Margin = new Thickness(12), IsDefault = true };
        var body = new StackPanel(); body.Children.Add(name); body.Children.Add(accept);
        var dialog = new Window { Owner = Window.GetWindow(this), Title = rename ? "Имя профиля" : "Новый профиль", Content = body, Width = 380, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Resources = Window.GetWindow(this)?.Resources ?? new ResourceDictionary() };
        accept.Click += (_, _) =>
        {
            var next = name.Text.Trim(); var profiles = form.ReadValue(["profiles"]) as JsonObject ?? new JsonObject();
            if (next.Length == 0 || profiles.ContainsKey(next)) { name.ToolTip = "Укажите уникальное имя профиля"; return; }
            var value = copy || rename ? form.ReadValue(["profiles", sourceProfile!]) : new JsonObject
            {
                ["infobase"] = new JsonObject { ["type"] = "file" },
                ["executor"] = new JsonObject { ["type"] = "local" },
            };
            Apply(() =>
            {
                profiles[next] = value; if (rename) profiles.Remove(sourceProfile!);
                form.SetValue(["profiles"], profiles);
                if ((copy || rename) && sourceProfile is not null)
                    UpdatePipelineDatabaseProfiles(form, sourceProfile, next, rename);
                if (rename && form.ReadValue(["default_profile"])?.ToString() == sourceProfile) form.SetValue(["default_profile"], JsonValue.Create(next));
                editingProfile = next;
            }, true);
            dialog.Close();
        };
        dialog.ShowDialog();
    }
    private void DeleteProfile(ConfigurationForm form, string? targetProfile = null)
    {
        var profile = targetProfile ?? editingProfile;
        if (profile is null || !Confirm("Удалить профиль «" + profile + "»? Если он выбран по умолчанию, выбор будет сброшен. Файлы баз и результаты сборок не удаляются.")) return;
        Apply(() =>
        {
            if (form.ReadValue(["default_profile"])?.ToString() == profile) form.Remove(["default_profile"]);
            form.Remove(["profiles", profile]);
            UpdatePipelineDatabaseProfiles(form, profile, null, true);
            if (editingProfile == profile) editingProfile = null;
        }, true);
    }

    private static void UpdatePipelineDatabaseProfiles(ConfigurationForm form, string source, string? target, bool remove)
    {
        if (form.ReadValue(["pipelines"]) is not JsonObject pipelines) return;
        foreach (var (pipeline, definition) in pipelines)
        {
            if (definition is not JsonObject expanded || expanded["steps"] is not JsonArray steps) continue;
            for (var index = 0; index < steps.Count; index++)
            {
                if (steps[index] is not JsonObject step || step["databases_by_profile"] is not JsonObject assignments ||
                    !assignments.TryGetPropertyValue(source, out var value)) continue;
                if (target is not null) assignments[target] = value?.DeepClone();
                if (remove) assignments.Remove(source);
                string[] path = ["pipelines", pipeline, "steps", index.ToString(System.Globalization.CultureInfo.InvariantCulture), "databases_by_profile"];
                if (assignments.Count == 0) form.Remove(path);
                else form.SetValue(path, assignments);
            }
        }
    }
}
