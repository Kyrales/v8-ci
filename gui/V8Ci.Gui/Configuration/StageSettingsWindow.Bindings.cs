using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using V8Ci.Gui.Security;
using static V8Ci.Gui.Configuration.ConfigurationFormView;

namespace V8Ci.Gui.Configuration;

internal sealed partial class StageSettingsWindow
{
    private FrameworkElement BoundEditor(StageField field)
    {
        bool secret = field.Input == StageInput.Secret;
        bool nameOnly = field.Input == StageInput.TokenName;
        var row = new DockPanel();
        var suggested = SuggestionMarker();
        suggested.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(suggested, Dock.Left);
        row.Children.Add(suggested);
        var reference = LabelText("");
        reference.MaxWidth = 265;
        reference.Margin = new Thickness(5, 0, 5, 0);
        var plain = new TextBox { MinHeight = 34, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(plain, field.Label);
        StyleFieldEditor(plain);
        var changing = false;
        PasswordBox? password = null;
        ToggleButton? reveal = null;

        void Edit(string text)
        {
            if (changing) return;
            if (nameOnly || field.Input == StageInput.File || !secret && reference.Visibility != Visibility.Visible)
            {
                field.Text = text;
                field.SuggestedText = null;
            }
            else
            {
                if (field.Variable is null)
                {
                    if (!secret || text.Length == 0) return;
                    settings.Bind(field, "V8CI_" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant());
                    ShowReference();
                }
                settings.EditVariable(field, text);
            }
            UpdateSuggestion();
            UpdateMigration();
            InvalidateAllureProbe();
        }

        void UpdateSuggestion() => suggested.Visibility = settings.ShowsSuggestedValue(field)
            ? Visibility.Visible : Visibility.Collapsed;

        void ShowReference()
        {
            reference.Text = field.Variable is { } name && !nameOnly ? "${" + name + "}" : "";
            reference.Visibility = reference.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        void Refresh()
        {
            changing = true;
            ShowReference();
            var value = nameOnly || field.Input == StageInput.File ? field.Text : settings.Value(field);
            if (password is not null)
            {
                password.Password = value;
                reveal!.IsChecked = false;
                plain.Text = "";
            }
            else plain.Text = value;
            plain.IsReadOnly = !nameOnly && (secret || field.Variable is not null) && !settings.CanEditVariables;
            UpdateSuggestion();
            changing = false;
            UpdateMigration();
        }

        void ActionButton(ButtonBase button, string name)
        {
            StyleFieldAction(button);
            button.ToolTip = name;
            AutomationProperties.SetName(button, name);
            DockPanel.SetDock(button, Dock.Right);
            row.Children.Add(button);
        }

        if (field.Input != StageInput.File)
        {
            var choose = new Button { Content = ProjectFieldIcon("chevron") };
            ActionButton(choose, "Выбрать переменную");
            choose.Click += (_, _) =>
            {
                var menu = new ContextMenu { PlacementTarget = choose, Placement = PlacementMode.Bottom };
                void Select(string? name)
                {
                    Attempt(() =>
                    {
                        settings.Bind(field, name);
                        InvalidateAllureProbe();
                        foreach (var refresh in refreshBindings) refresh();
                        menu.IsOpen = false;
                    });
                }
                if (!nameOnly && field.Variable is not null && !(secret && StageSettingsDraft.IsAllureCredential(field)))
                {
                    var unlink = new MenuItem { Header = "Отвязать переменную" };
                    unlink.Click += (_, _) => Select(null);
                    menu.Items.Add(unlink);
                }
                var enter = new TextBox { MinWidth = 200, ToolTip = "Имя переменной без скобок. Нажмите Enter." };
                AutomationProperties.SetName(enter, "Имя переменной");
                enter.PreviewKeyDown += (_, args) =>
                {
                    if (args.Key != System.Windows.Input.Key.Enter) return;
                    args.Handled = true;
                    Select(enter.Text.Trim());
                };
                menu.Items.Add(new MenuItem { Header = "Указать имя переменной", Items = { new MenuItem { Header = enter, StaysOpenOnClick = true } } });
                foreach (var name in settings.Variables(field))
                {
                    var label = nameOnly ? name : "${" + name + "}";
                    var item = new MenuItem { Header = new TextBlock { Text = label }, IsChecked = name == field.Variable };
                    item.Click += (_, _) => Select(name);
                    menu.Items.Add(item);
                }
                menu.IsOpen = true;
            };
        }
        if (field.Input is StageInput.File or StageInput.VariableFile)
        {
            var browse = new Button { Content = "…" };
            ActionButton(browse, "Выбрать файл");
            browse.Click += (_, _) => Attempt(() =>
            {
                var chosen = picker is null ? PathEditor.Pick(this, field.Path, plain.Text, false) : picker(field.Path, plain.Text, false);
                if (chosen is not null) plain.Text = PathEditor.SelectedValue(field.Path, plain.Text, chosen).Replace('\\', '/');
            });
            var paths = PathEditor.StandardPaths(field.Key);
            if (paths.Count > 0)
            {
                var choosePath = new Button { Content = ProjectFieldIcon("chevron") };
                ActionButton(choosePath, "Стандартные пути: " + field.Label);
                choosePath.Click += (_, _) =>
                {
                    var menu = new ContextMenu { PlacementTarget = choosePath, Placement = PlacementMode.Bottom };
                    foreach (var path in paths)
                    {
                        var item = new MenuItem { Header = new TextBlock { Text = path }, IsChecked = field.Text == path };
                        item.Click += (_, _) => Attempt(() =>
                        {
                            if (field.Variable is not null) settings.Bind(field, null);
                            field.Text = path;
                            field.SuggestedText = null;
                            foreach (var refresh in refreshBindings) refresh();
                        });
                        menu.Items.Add(item);
                    }
                    choosePath.ContextMenu = menu;
                    menu.IsOpen = true;
                };
            }
        }
        if (secret)
        {
            password = new PasswordBox { MinHeight = 34, VerticalContentAlignment = VerticalAlignment.Center,
                IsEnabled = settings.CanEditVariables };
            StyleFieldEditor(password);
            AutomationProperties.SetName(password, field.Label);
            password.PasswordChanged += (_, _) => Edit(password.Password);
            reveal = new ToggleButton { Content = ProjectFieldIcon("eye"), IsEnabled = settings.CanEditVariables };
            ActionButton(reveal, "Показать токен");
            plain.Visibility = Visibility.Collapsed;
            reveal.Checked += (_, _) =>
            {
                plain.Text = password.Password;
                plain.Visibility = Visibility.Visible;
                password.Visibility = Visibility.Collapsed;
                reveal.Content = ProjectFieldIcon("eye-off");
                reveal.ToolTip = "Скрыть токен";
            };
            reveal.Unchecked += (_, _) =>
            {
                if (!changing && password.Password != plain.Text) password.Password = plain.Text;
                plain.Visibility = Visibility.Collapsed;
                plain.Clear();
                password.Visibility = Visibility.Visible;
                reveal.Content = ProjectFieldIcon("eye");
                reveal.ToolTip = "Показать токен";
            };
        }
        plain.TextChanged += (_, _) => { if (plain.Visibility == Visibility.Visible) Edit(plain.Text); };
        DockPanel.SetDock(reference, Dock.Right);
        row.Children.Add(reference);
        var editors = new Grid();
        if (password is not null) editors.Children.Add(password);
        editors.Children.Add(plain);
        row.Children.Add(editors);
        Refresh();
        refreshBindings.Add(Refresh);
        return ProjectFieldChrome(row);
    }
}
