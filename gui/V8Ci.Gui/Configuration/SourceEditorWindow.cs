using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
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
        for (var i = 0; i < 6; i++) grid.RowDefinitions.Add(new RowDefinition { Height = i == 3 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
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
        text.IsInactiveSelectionHighlightEnabled = true;
        var editor = new AdornerDecorator { Child = text };
        var search = AddSearch(text, editor.AdornerLayer);
        Grid.SetRow(search, 2); grid.Children.Add(search);
        Grid.SetRow(editor, 3); grid.Children.Add(editor);
        var diagnostics = new ItemsControl { DisplayMemberPath = "DisplayMessage", Margin = new Thickness(0, 6, 0, 6), MaxHeight = 80 };
        diagnostics.SetResourceReference(ForegroundProperty, "ErrorBrush"); Grid.SetRow(diagnostics, 4); grid.Children.Add(diagnostics);
        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var saveButton = new Button { Content = "Сохранить", Margin = new Thickness(8, 0, 0, 0) };
        var close = new Button { Content = "Закрыть", Margin = new Thickness(8, 0, 0, 0) }; close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right); DockPanel.SetDock(saveButton, Dock.Right); footer.Children.Add(close); footer.Children.Add(saveButton); footer.Children.Add(status);
        Grid.SetRow(footer, 5); grid.Children.Add(footer); Content = grid;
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

    private DockPanel AddSearch(TextBox source, AdornerLayer adorners)
    {
        var bar = new DockPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
        var label = new TextBlock { Text = "Найти", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        label.SetResourceReference(ForegroundProperty, "TextBrush");
        bar.Children.Add(label);
        var query = new TextBox { MinWidth = 100, VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(query, "Найти в текущем файле");
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        status.SetResourceReference(ForegroundProperty, "MutedBrush");
        var highlight = new SearchHighlight(source) { IsHitTestVisible = false };
        adorners.Add(highlight);
        source.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => highlight.InvalidateVisual()));
        void Button(string caption, string label, Action click)
        {
            var button = new Button { Content = caption, ToolTip = label, Margin = new Thickness(6, 0, 0, 0), MinWidth = 32 };
            System.Windows.Automation.AutomationProperties.SetName(button, label);
            button.Click += (_, _) => click();
            DockPanel.SetDock(button, Dock.Right);
            bar.Children.Add(button);
        }

        void CloseSearch()
        {
            bar.Visibility = Visibility.Collapsed;
            highlight.SetMatch(-1, 0);
            source.Focus();
        }

        void Find(bool reverse = false, bool includeSelection = false)
        {
            var needle = query.Text;
            var content = source.Text;
            status.Text = "";
            highlight.SetMatch(-1, 0);
            if (needle.Length == 0) { source.Select(source.SelectionStart, 0); return; }
            var start = source.SelectionStart;
            int match;
            if (reverse)
            {
                // LastIndexOf limits the end of the match. Allow a match starting one character before the selection.
                var end = start - 1 + Math.Min(needle.Length - 1, content.Length - start);
                match = start == 0 ? -1 : content.LastIndexOf(needle, end, StringComparison.OrdinalIgnoreCase);
                if (match < 0) match = content.LastIndexOf(needle, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                if (!includeSelection && source.SelectionLength > 0) start++;
                match = content.IndexOf(needle, start, StringComparison.OrdinalIgnoreCase);
                if (match < 0) match = content.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            }
            if (match < 0)
            {
                source.Select(source.SelectionStart, 0);
                status.Text = "Нет совпадений";
                return;
            }
            source.Select(match, needle.Length);
            highlight.SetMatch(match, needle.Length);
            var line = source.GetLineIndexFromCharacterIndex(match);
            if (line < 0) return;
            source.ScrollToLine(line);
            var bounds = source.GetRectFromCharacterIndex(match);
            if (bounds.IsEmpty) return;
            if (bounds.Left < 0) source.ScrollToHorizontalOffset(Math.Max(0, source.HorizontalOffset + bounds.Left));
            else if (bounds.Right > source.ViewportWidth)
                source.ScrollToHorizontalOffset(source.HorizontalOffset + bounds.Left);
        }

        Button("×", "Закрыть поиск (Esc)", CloseSearch);
        Button("↓", "Следующее совпадение (Enter, F3)", () => Find());
        Button("↑", "Предыдущее совпадение (Shift+Enter, Shift+F3)", () => Find(reverse: true));
        DockPanel.SetDock(status, Dock.Right);
        bar.Children.Add(status);
        bar.Children.Add(query);
        query.TextChanged += (_, _) => Find(includeSelection: true);
        source.TextChanged += (_, _) =>
        {
            if (bar.Visibility != Visibility.Visible) return;
            if (source.IsKeyboardFocused) highlight.SetMatch(-1, 0);
            else Find(includeSelection: true);
        };
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Find, (_, _) =>
        {
            var selection = source.SelectedText;
            bar.Visibility = Visibility.Visible;
            if (selection.Length > 0 && !selection.Contains('\n') && !selection.Contains('\r')) query.Text = selection;
            query.Focus();
            query.SelectAll();
        }));
        InputBindings.Add(new KeyBinding(ApplicationCommands.Find, Key.F, ModifierKeys.Control));
        PreviewKeyDown += (_, args) =>
        {
            if (bar.Visibility != Visibility.Visible) return;
            if (args.Key == Key.Escape) CloseSearch();
            else if (args.Key == Key.F3 || args.Key == Key.Enter && query.IsKeyboardFocused)
                Find(reverse: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            else return;
            args.Handled = true;
        };
        return bar;
    }

    private sealed class SearchHighlight(TextBox source) : Adorner(source)
    {
        private static readonly Brush Fill = CreateFill();
        private int index = -1;
        private int length;

        internal void SetMatch(int matchIndex, int matchLength)
        {
            index = matchIndex;
            length = matchLength;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (index < 0 || index + length > source.Text.Length) return;
            var start = source.GetRectFromCharacterIndex(index);
            var end = source.GetRectFromCharacterIndex(index + length - 1, trailingEdge: true);
            if (start.IsEmpty || end.IsEmpty) return;
            var area = Rect.Intersect(new Rect(start.TopLeft, end.BottomRight), new Rect(source.RenderSize));
            if (!area.IsEmpty) drawingContext.DrawRectangle(Fill, null, area);
        }

        private static Brush CreateFill()
        {
            var fill = new SolidColorBrush(Color.FromArgb(95, 242, 197, 91));
            fill.Freeze();
            return fill;
        }
    }
}
