using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using V8Ci.Gui.Security;
using static V8Ci.Gui.Configuration.ConfigurationFormView;

namespace V8Ci.Gui.Configuration;

public partial class PipelineDesigner
{
    private void OpenCommonSettings(string kind, string icon)
    {
        try
        {
            var settings = new StageSettingsDraft(form!.Documents, EnvironmentSettings, kind);
            var dialog = new StageSettingsWindow(settings, Icon(icon), PathPicker);
            if (Window.GetWindow(this) is { } owner) dialog.Owner = owner;
            if (dialog.ShowDialog() == true)
            {
                error = null;
                schemeCheck = null;
                Render();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            Render();
        }
    }
}

internal sealed partial class StageSettingsWindow : Window
{
    private readonly StageSettingsDraft settings;
    private readonly Func<string, string?, bool, string?>? picker;
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
    private readonly List<FrameworkElement> migrationOptions = [];
    private readonly List<Action> refreshBindings = [];

    internal StageSettingsWindow(StageSettingsDraft settings, FrameworkElement icon, Func<string, string?, bool, string?>? picker)
    {
        this.settings = settings;
        this.picker = picker;
        Title = "Общие настройки";
        FontSize = 14;
        FontFamily = new FontFamily("Segoe UI");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Width = Math.Min(740, SystemParameters.WorkArea.Width - 24);
        MaxHeight = SystemParameters.WorkArea.Height - 36;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        SetResourceReference(BackgroundProperty, "SurfaceBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        var layout = new DockPanel();
        layout.SetResourceReference(Panel.BackgroundProperty, "SurfaceBrush");
        Content = layout;
        var heading = new StackPanel { Orientation = Orientation.Horizontal };
        heading.Children.Add(icon);
        heading.Children.Add(LabelText(settings.Title, 19, "TextBrush", true));
        var top = Divider(heading, true);
        DockPanel.SetDock(top, Dock.Top);
        layout.Children.Add(top);

        var actions = new DockPanel();
        var close = new Button { Content = "Закрыть", IsCancel = true, MinWidth = 92, Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(close, Dock.Right);
        actions.Children.Add(close);
        var save = new Button { Content = "Сохранить", IsDefault = true, MinWidth = 112, Margin = new Thickness(10, 0, 0, 0) };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        save.Click += (_, _) => Attempt(() =>
        {
            settings.Save();
            DialogResult = true;
        });
        DockPanel.SetDock(save, Dock.Right);
        actions.Children.Add(save);
        message.Text = "Изменения останутся в черновике проекта";
        message.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        actions.Children.Add(message);
        var bottom = Divider(actions, false);
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(bottom);
        var body = new StackPanel { Margin = new Thickness(22, 16, 22, 20) };
        var info = new StackPanel { Orientation = Orientation.Horizontal };
        info.Children.Add(new TextBlock { Text = "\uE946", FontFamily = new FontFamily("Segoe MDL2 Assets"), Margin = new Thickness(0, 2, 10, 0) });
        info.Children.Add(LabelText("Настройки действуют во всех конвейерах проекта", 13, "TextBrush"));
        body.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(32, 54, 72)),
            CornerRadius = new CornerRadius(5), Padding = new Thickness(12, 9, 12, 9), Child = info });
        foreach (var file in settings.Fields.GroupBy(field => field.Path))
        {
            var row = new DockPanel { Margin = new Thickness(0, 16, 0, 0), ToolTip = file.Key };
            row.Children.Add(LabelText(Path.GetFileName(file.Key), 15, "TextBrush", true));
            var rule = new Border { Height = 1, Margin = new Thickness(12, 0, 0, 0) };
            rule.SetResourceReference(BackgroundProperty, "BorderBrush");
            row.Children.Add(rule);
            body.Children.Add(row);
            foreach (var group in file.GroupBy(field => field.Group))
            {
                body.Children.Add(YamlHeading(group.Key));
                body.Children.Add(Editors(group));
            }
        }
        UpdateMigration();
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        layout.Children.Add(scroll);
    }

    private static Border Divider(UIElement content, bool top)
    {
        var border = new Border { Child = content, Padding = new Thickness(20, 14, 20, 14),
            BorderThickness = top ? new Thickness(0, 0, 0, 1) : new Thickness(0, 1, 0, 0) };
        border.SetResourceReference(BorderBrushProperty, "BorderBrush");
        return border;
    }

    private static TextBlock LabelText(string title, double size = 13, string brush = "MutedBrush", bool bold = false)
    {
        var text = new TextBlock { Text = title, FontSize = size, TextWrapping = TextWrapping.Wrap,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
        text.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return text;
    }

    private static FrameworkElement YamlHeading(string key)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
        var name = LabelText(key);
        name.FontFamily = new FontFamily("Consolas");
        row.Children.Add(name);
        var feedback = LabelText("", 12);
        var glyph = new System.Windows.Shapes.Path { Data = Geometry.Parse("M5,5 H13 V13 H5 Z M10,3 V2 H2 V10 H3"), StrokeThickness = 1.2 };
        glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "MutedBrush");
        var copy = new Button { Content = glyph, Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
            Padding = new Thickness(8, 4, 8, 4), ToolTip = "Копировать имя настройки" };
        AutomationProperties.SetName(copy, "Копировать " + key);
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(key); feedback.Text = "Скопировано"; }
            catch (ExternalException) { feedback.Text = "Не удалось скопировать"; }
        };
        row.Children.Add(copy);
        row.Children.Add(feedback);
        return row;
    }

    private void Attempt(Action edit)
    {
        try { edit(); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or
            UnauthorizedAccessException or FormatException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            message.Text = ex.Message;
            message.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        }
    }

    private void UpdateMigration()
    {
        if (migrationOptions.Count == 0) return;
        var enabled = !string.IsNullOrWhiteSpace(settings.Fields[0].Text);
        foreach (var option in migrationOptions)
        {
            option.IsEnabled = enabled;
            option.Opacity = enabled ? 1 : .55;
        }
    }

    private FrameworkElement Editors(IEnumerable<StageField> fields)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var column = 0;
        foreach (var field in fields)
        {
            var wide = field.Input is StageInput.Text or StageInput.File or StageInput.Modes or StageInput.Secret
                or StageInput.Variable or StageInput.VariableFile or StageInput.TokenName or StageInput.Milliseconds || field.Key == "tests.va.fail_fast";
            if (wide) column = 0;
            if (column == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var panel = new StackPanel { Margin = new Thickness(column == 0 ? 0 : 7, 9, wide || column == 1 ? 0 : 7, 2),
                VerticalAlignment = VerticalAlignment.Center, ToolTip = field.Key };
            if (field.Input != StageInput.Flag)
            {
                var label = LabelText(field.Label);
                label.Margin = new Thickness(0, 0, 0, 4);
                panel.Children.Add(label);
            }
            var editor = Editor(field);
            AutomationProperties.SetAutomationId(editor, field.Key);
            AutomationProperties.SetName(editor, field.Label);
            panel.Children.Add(editor);
            if (field.Hint is { } hint)
            {
                var note = LabelText(hint, 12);
                note.Margin = new Thickness(0, 5, 0, 0);
                panel.Children.Add(note);
            }
            Grid.SetRow(panel, grid.RowDefinitions.Count - 1);
            Grid.SetColumn(panel, column);
            Grid.SetColumnSpan(panel, wide ? 2 : 1);
            grid.Children.Add(panel);
            if (field.Group == "prepare.migration" && field.Input != StageInput.VariableFile) migrationOptions.Add(panel);
            column = wide ? 0 : 1 - column;
        }
        return grid;
    }

    private FrameworkElement Editor(StageField field)
    {
        switch (field.Input)
        {
            case StageInput.Flag:
                var flag = new CheckBox { Content = field.Label, IsChecked = bool.TryParse(field.Text, out var value) && value,
                    VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 8, 0, 2) };
                flag.Click += (_, _) => field.Text = flag.IsChecked == true ? "true" : "false";
                return flag;
            case StageInput.Choice:
                var choice = new ComboBox { ItemsSource = field.Options, SelectedItem = field.Text, MinHeight = 35 };
                choice.SelectionChanged += (_, _) => field.Text = choice.SelectedItem?.ToString() ?? "";
                return choice;
            case StageInput.Modes: return Modes(field);
            case StageInput.Variable or StageInput.VariableFile or StageInput.Secret or StageInput.TokenName or StageInput.File:
                return BoundEditor(field);
            default:
                var input = new TextBox { Text = field.Text, VerticalContentAlignment = VerticalAlignment.Center, MinHeight = 35 };
                input.TextChanged += (_, _) => field.Text = input.Text;
                return input;
        }
    }

    private static FrameworkElement Modes(StageField field)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var selected = field.Text.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var mode in field.Options)
        {
            var label = mode switch
            {
                "thin-client" => "Тонкий клиент", "server" => "Сервер", "web-client" => "Веб-клиент",
                "mobile-client" => "Мобильный клиент", "external-connection" => "Внешнее соединение",
                "external-connection-server" => "Сервер внешнего соединения",
                "mobile-app-client" => "Клиент мобильного приложения",
                "mobile-app-server" => "Сервер мобильного приложения",
                "thick-client-managed-application" => "Толстый клиент (управляемое приложение)",
                "thick-client-server-managed-application" => "Сервер толстого клиента (управляемое приложение)",
                "thick-client-ordinary-application" => "Толстый клиент (обычное приложение)",
                "thick-client-server-ordinary-application" => "Сервер толстого клиента (обычное приложение)",
                "mobile-client-digi-sign" => "Электронная подпись мобильного клиента",
                "distributive-modules" => "Модули поставки", "unreference-procedures" => "Неиспользуемые процедуры",
                "handlers-existence" => "Наличие обработчиков", "empty-handlers" => "Пустые обработчики",
                "extended-modules-check" => "Расширенная проверка модулей",
                "check-use-synchronous-calls" => "Синхронные вызовы", "check-use-modality" => "Модальность",
                "unsupported-functional" => "Неподдерживаемые возможности", "all-extensions" => "Все расширения",
                "config-log-integrity" => "Логическая целостность конфигурации", "incorrect-references" => "Некорректные ссылки",
                _ => mode
            };
            var box = new CheckBox { Content = LabelText(label, 13, "TextBrush"), IsChecked = selected.Contains(mode),
                ToolTip = mode, Margin = new Thickness(0, 5, 9, 5), VerticalContentAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(box, label);
            if (grid.Children.Count % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(box, grid.Children.Count / 2);
            Grid.SetColumn(box, grid.Children.Count % 2);
            box.Click += (_, _) =>
            {
                if (box.IsChecked == true) selected.Add(mode);
                else selected.Remove(mode);
                field.Text = string.Join(",", selected);
            };
            grid.Children.Add(box);
        }
        return grid;
    }
}
