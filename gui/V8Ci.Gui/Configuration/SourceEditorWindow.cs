using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;

namespace V8Ci.Gui.Configuration;

public sealed class SourceEditorWindow : Window
{
    public SourceEditorWindow(DocumentSet documents, Func<Task<bool>> save, Func<Window, ConfigurationDocument, Task>? compare = null)
    {
        Title = "Редактор YAML / JSON"; Width = 1050; Height = 720; MinWidth = 720; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "BackgroundBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        var grid = new Grid { Margin = new Thickness(12) };
        for (var i = 0; i < 5; i++) grid.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var select = new ComboBox { DisplayMemberPath = "Path", MinWidth = 240 };
        System.Windows.Automation.AutomationProperties.SetName(select, "Файл YAML или JSON");
        var create = new Button { Content = "Создать файл", Margin = new Thickness(8, 0, 0, 0), Visibility = Visibility.Collapsed };
        DockPanel.SetDock(create, Dock.Right); toolbar.Children.Add(create);
        if (compare is not null)
        {
            var review = new Button { Content = "Сравнить с файлом", Margin = new Thickness(8, 0, 0, 0) };
            review.Click += async (_, _) =>
            {
                if (select.SelectedItem is not ConfigurationDocument document) return;
                review.IsEnabled = false;
                try { await compare(this, document); }
                finally { review.IsEnabled = true; }
            };
            DockPanel.SetDock(review, Dock.Right); toolbar.Children.Add(review);
        }
        var choose = new Button { Content = "Выбрать файл runner…", Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(choose, Dock.Right); toolbar.Children.Add(choose); toolbar.Children.Add(select);
        grid.Children.Add(toolbar);
        var path = new TextBox { IsReadOnly = true, BorderThickness = new Thickness(0), Margin = new Thickness(0, 0, 0, 8) };
        Grid.SetRow(path, 1); grid.Children.Add(path);
        var text = new TextBox { AcceptsReturn = true, AcceptsTab = true, FontFamily = new FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        System.Windows.Automation.AutomationProperties.SetName(text, "Исходный текст настроек");
        Grid.SetRow(text, 2); grid.Children.Add(text);
        var diagnostics = new ItemsControl { DisplayMemberPath = "DisplayMessage", Margin = new Thickness(0, 6, 0, 6), MaxHeight = 80 };
        diagnostics.SetResourceReference(ForegroundProperty, "ErrorBrush"); Grid.SetRow(diagnostics, 3); grid.Children.Add(diagnostics);
        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var saveButton = new Button { Content = "Сохранить", Margin = new Thickness(8, 0, 0, 0) };
        var close = new Button { Content = "Закрыть", Margin = new Thickness(8, 0, 0, 0) }; close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right); DockPanel.SetDock(saveButton, Dock.Right); footer.Children.Add(close); footer.Children.Add(saveButton); footer.Children.Add(status);
        Grid.SetRow(footer, 4); grid.Children.Add(footer); Content = grid;
        void RefreshStatus()
        { var count = documents.Documents.Count(file => file.IsDirty); status.Text = count == 0 ? "Изменения сохранены" : $"Изменено файлов: {count}"; saveButton.IsEnabled = count > 0 && documents.Documents.Where(file => file.IsDirty).All(file => file.IsSyntaxValid && !file.IsReadOnly); }
        void Files(ConfigurationDocument? current)
        { select.ItemsSource = documents.SourceDocuments; select.SelectedItem = current is null ? documents.SourceDocuments.FirstOrDefault() : documents.SourceDocuments.FirstOrDefault(file => file.Path == current.Path) ?? documents.SourceDocuments.FirstOrDefault(); }
        select.SelectionChanged += (_, _) =>
        {
            if (select.SelectedItem is not ConfigurationDocument document) return;
            path.Text = document.Path;
            create.Visibility = document.OriginalHash is null && document.Draft.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            text.SetBinding(TextBox.IsReadOnlyProperty, new Binding(nameof(ConfigurationDocument.IsReadOnly)) { Source = document });
            text.SetBinding(TextBox.TextProperty, new Binding(nameof(ConfigurationDocument.Draft)) { Source = document, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
            diagnostics.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(ConfigurationDocument.Diagnostics)) { Source = document });
        };
        create.Click += (_, _) =>
        {
            if (select.SelectedItem is not ConfigurationDocument document || document.IsReadOnly) return;
            document.Draft = "{}\n"; create.Visibility = Visibility.Collapsed;
        };
        choose.Click += async (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "Файл проекта v8-runner", Filter = "YAML|*.yaml;*.yml" };
            if (picker.ShowDialog(this) != true) return;
            try
            {
                var form = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
                PathEditor.ApplySelection(form, ["project"], picker.FileName);
                await documents.RefreshRunnerReferencesAsync(CancellationToken.None, retainDetachedDrafts: true);
                Files(documents.SourceDocuments.FirstOrDefault(file => file.Path == picker.FileName));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            { status.Text = "Не удалось выбрать runner-файл. Проверьте YAML и путь."; }
        };
        saveButton.Click += async (_, _) => { saveButton.IsEnabled = false; try { await save(); } finally { RefreshStatus(); } };
        EventHandler changed = (_, _) => { if (Dispatcher.CheckAccess()) RefreshStatus(); else Dispatcher.BeginInvoke(RefreshStatus); };
        documents.Changed += changed; Closed += (_, _) => documents.Changed -= changed;
        Files(null); RefreshStatus();
    }
}
