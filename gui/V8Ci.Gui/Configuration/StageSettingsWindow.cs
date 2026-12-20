using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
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
            var dialog = new StageSettingsWindow(settings, Icon(icon), PathPicker, RunContext?.ExecutablePath);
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
    private readonly List<FrameworkElement> allureCredentials = [];
    private readonly TextBlock probeMessage = LabelText("");
    private CancellationTokenSource? activeProbe;

    internal StageSettingsWindow(StageSettingsDraft settings, FrameworkElement icon, Func<string, string?, bool, string?>? picker,
        string? executable = null)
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
        if (settings.IsAllure)
        {
            var title = LabelText("Публикация в ", 19, "TextBrush", true);
            title.Inlines.Add(Link("Allure Docker Service", "https://github.com/fescobar/allure-docker-service"));
            heading.Children.Add(title);
        }
        else heading.Children.Add(LabelText(settings.Title, 19, "TextBrush", true));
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
        if (settings.IsAllure)
        {
            var probe = new Button { Content = "Проверить подключение", HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 12, 0, 4) };
            probe.Click += async (_, _) =>
            {
                using var request = new CancellationTokenSource();
                activeProbe = request;
                probe.IsEnabled = false;
                probeMessage.Text = "Проверяем подключение…";
                probeMessage.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                try
                {
                    var result = await settings.CheckAllureAsync(executable ?? Path.Combine(AppContext.BaseDirectory, "v8-ci.exe"), request.Token);
                    if (!request.IsCancellationRequested)
                    {
                        probeMessage.Text = result.Message;
                        probeMessage.SetResourceReference(TextBlock.ForegroundProperty, result.Success ? "TextBrush" : "ErrorBrush");
                    }
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                {
                    if (!request.IsCancellationRequested)
                    {
                        probeMessage.Text = ex is InvalidOperationException ? ex.Message : "Не удалось выполнить проверку Allure.";
                        probeMessage.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
                    }
                }
                finally
                {
                    activeProbe = null;
                    probe.IsEnabled = true;
                }
            };
            body.Children.Add(probe);
            AutomationProperties.SetLiveSetting(probeMessage, AutomationLiveSetting.Polite);
            body.Children.Add(probeMessage);
            Closed += (_, _) => InvalidateAllureProbe();
            UpdateAllureCredentials();
        }
        UpdateMigration();
        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        layout.Children.Add(scroll);
    }

    private Hyperlink Link(string label, string url)
    {
        var link = new Hyperlink(new Run(label)) { NavigateUri = new Uri(url) };
        link.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");
        link.RequestNavigate += (_, args) => Attempt(() =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { throw new IOException("Не удалось открыть ссылку."); }
        });
        return link;
    }

    private void UpdateAllureCredentials()
    {
        foreach (var panel in allureCredentials)
            panel.Visibility = settings.AllureAuthEnabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InvalidateAllureProbe()
    {
        if (!settings.IsAllure) return;
        activeProbe?.Cancel();
        probeMessage.Text = "";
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
                or StageInput.Variable or StageInput.VariableFile or StageInput.TokenName or StageInput.Milliseconds ||
                field.Key == "tests.va.fail_fast" || settings.IsAllure;
            if (field.Key is "report.publish.allure.service_url" or "report.publish.allure.request_timeout")
                wide = false;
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
                if (field.Key == "report.publish.allure.auth.enabled")
                {
                    note.Inlines.Add(new Run(" "));
                    note.Inlines.Add(Link("Инструкция", "https://github.com/fescobar/allure-docker-service#security"));
                }
                panel.Children.Add(note);
            }
            Grid.SetRow(panel, grid.RowDefinitions.Count - 1);
            Grid.SetColumn(panel, column);
            Grid.SetColumnSpan(panel, wide ? 2 : 1);
            grid.Children.Add(panel);
            if (StageSettingsDraft.IsAllureCredential(field)) allureCredentials.Add(panel);
            if (field.Group == "prepare.migration" && field.Input != StageInput.VariableFile) migrationOptions.Add(panel);
            column = wide ? 0 : 1 - column;
        }
        return grid;
    }

    private static TextBlock SuggestionMarker()
    {
        var marker = LabelText("*", 16, "AccentBrush", true);
        marker.VerticalAlignment = VerticalAlignment.Center;
        marker.ToolTip = "Подставлено автоматически";
        AutomationProperties.SetName(marker, "Подставлено автоматически");
        return marker;
    }

    private FrameworkElement Editor(StageField field)
    {
        switch (field.Input)
        {
            case StageInput.Flag:
                var flag = new CheckBox { Content = field.Label, IsChecked = bool.TryParse(field.Text, out var value) && value,
                    VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 8, 0, 2) };
                flag.Click += (_, _) =>
                {
                    field.Text = flag.IsChecked == true ? "true" : "false";
                    UpdateAllureCredentials();
                    InvalidateAllureProbe();
                };
                return flag;
            case StageInput.Choice:
                var choice = new ComboBox { ItemsSource = field.Options, SelectedItem = field.Text, MinHeight = 35 };
                var marker = field.IsSuggested ? SuggestionMarker() : null;
                choice.SelectionChanged += (_, _) =>
                {
                    field.Text = choice.SelectedItem?.ToString() ?? "";
                    if (marker is not null) marker.Visibility = Visibility.Collapsed;
                };
                if (marker is null) return choice;
                return WithSuggestionMarker(choice, marker);
            case StageInput.Modes: return Modes(field);
            case StageInput.Variable or StageInput.VariableFile or StageInput.Secret or StageInput.TokenName or StageInput.File:
                return BoundEditor(field);
            default:
                var input = new TextBox { Text = field.Text, VerticalContentAlignment = VerticalAlignment.Center, MinHeight = 35 };
                var suggestion = field.IsSuggested ? SuggestionMarker() : null;
                input.TextChanged += (_, _) =>
                {
                    field.Text = input.Text;
                    InvalidateAllureProbe();
                    if (suggestion is not null) suggestion.Visibility = Visibility.Collapsed;
                };
                return suggestion is null ? input : WithSuggestionMarker(input, suggestion);
        }
    }

    private static DockPanel WithSuggestionMarker(FrameworkElement editor, TextBlock marker)
    {
        marker.Margin = new Thickness(0, 0, 6, 0);
        return new DockPanel { Children = { marker, editor } };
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
            var caption = LabelText(label, 13, "TextBrush");
            var marker = field.IsSuggested && selected.Contains(mode) ? SuggestionMarker() : null;
            var box = new CheckBox { IsChecked = selected.Contains(mode),
                ToolTip = mode, Margin = new Thickness(0, 5, 9, 5), VerticalContentAlignment = VerticalAlignment.Center };
            if (marker is not null)
            {
                var captionRow = new StackPanel { Orientation = Orientation.Horizontal };
                marker.Margin = new Thickness(0, 0, 4, 0);
                captionRow.Children.Add(marker);
                captionRow.Children.Add(caption);
                box.Content = captionRow;
            }
            else box.Content = caption;
            AutomationProperties.SetName(box, label);
            if (grid.Children.Count % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(box, grid.Children.Count / 2);
            Grid.SetColumn(box, grid.Children.Count % 2);
            box.Click += (_, _) =>
            {
                if (box.IsChecked == true) selected.Add(mode);
                else selected.Remove(mode);
                field.Text = string.Join(",", selected);
                if (marker is not null) marker.Visibility = Visibility.Collapsed;
            };
            grid.Children.Add(box);
        }
        return grid;
    }
}
