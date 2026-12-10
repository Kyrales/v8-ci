using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using V8Ci.Gui.ProjectFiles;

namespace V8Ci.Gui.Views;

public partial class ProjectFilesDialog : Window
{
    private readonly CancellationTokenSource stop;
    private readonly Func<CancellationToken, IAsyncEnumerable<ProjectFilesSnapshot>> read;
    private ProjectFilesSnapshot snapshot;
    private bool started;
    private readonly Dictionary<string, bool> expansion = new(StringComparer.Ordinal);
    internal string TotalText => TotalLabel.Text;
    internal string NoticeText => NoticeLabel.Text;
    internal IReadOnlyList<string> ColumnTitles => ["Папка или файл", "Размер", "Дата изменения", "Автоочистка"];

    public ProjectFilesDialog(string title, string context, ProjectFilesSnapshot initial,
        Func<CancellationToken, IAsyncEnumerable<ProjectFilesSnapshot>> read, CancellationToken contextToken = default)
    {
        snapshot = initial;
        this.read = read;
        stop = CancellationTokenSource.CreateLinkedTokenSource(contextToken);
        InitializeComponent();
        Title = title;
        ContextLabel.Text = context;
        CleanupExpander.Header = title.Contains("текущем ПК", StringComparison.Ordinal)
            ? "Автоматическая очистка на текущем ПК" : "Автоматическая очистка на сервере";
        Render();
        Loaded += async (_, _) => { SearchBox.Focus(); await LoadSnapshotAsync(); };
        Closed += (_, _) => stop.Cancel();
    }

    internal async Task LoadSnapshotAsync()
    {
        if (started || stop.IsCancellationRequested) return;
        started = true;
        var dirty = false;
        var first = true;
        var refresh = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        refresh.Tick += (_, _) => { if (dirty && !stop.IsCancellationRequested) { dirty = false; Render(); } };
        refresh.Start();
        try
        {
            await foreach (var update in read(stop.Token))
            {
                if (stop.IsCancellationRequested) break;
                snapshot = update;
                dirty = true;
                if (first) { first = false; dirty = false; Render(); }
            }
            if (dirty && !stop.IsCancellationRequested) { dirty = false; Render(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { if (!stop.IsCancellationRequested) NoticeLabel.Text = "Часть данных недоступна. Закройте и снова откройте окно для повторной проверки."; }
        finally { refresh.Stop(); }
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    { if (FilesTree is not null) Render(); }

    private void Render()
    {
        var view = ProjectFilesTree.Build(snapshot, OtherProjects.IsChecked == true);
        var visible = ProjectFilesTree.Filter(view.Roots, SearchBox.Text);
        var selected = FilesTree.SelectedItem as ProjectFileNode;
        var hadFocus = FilesTree.IsKeyboardFocusWithin;
        FilesTree.ItemsSource = visible;
        if (selected is not null)
        {
            FilesTree.UpdateLayout();
            RestoreSelection(FilesTree, selected, hadFocus);
        }
        TotalLabel.Text = "Суммарный размер файлов · " + ProjectFilesTree.FormatMeasurement(view.TotalBytes, view.Measurement);
        CleanupItems.ItemsSource = snapshot.CleanupRules;
        ContentsLegendLabel.Text = "Отдельные файлы внутри папки" + (snapshot.CleanupRules.Any(rule => rule.StartsWith("4.", StringComparison.Ordinal)) ? ", например system/" : "");
        NoticeLabel.Text = snapshot.Notice;
    }

    private static bool SameRow(ProjectFileNode first, ProjectFileNode second) => first.Path == second.Path
        && first.Kind == second.Kind && first.Owner == second.Owner && first.Name == second.Name;

    private static bool ContainsRow(ProjectFileNode branch, ProjectFileNode target) =>
        SameRow(branch, target) || branch.Children.Any(child => ContainsRow(child, target));

    private static void RestoreSelection(ItemsControl parent, ProjectFileNode selected, bool focus)
    {
        foreach (var node in parent.Items.OfType<ProjectFileNode>())
        {
            if (!ContainsRow(node, selected) || parent.ItemContainerGenerator.ContainerFromItem(node) is not TreeViewItem container) continue;
            if (SameRow(node, selected))
            {
                container.IsSelected = true;
                if (focus) container.Focus();
                return;
            }
            RestoreSelection(container, selected, focus);
        }
    }

    private void RestoreExpansion(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeViewItem { DataContext: ProjectFileNode node } item) return;
        var key = node.Path ?? node.Name;
        item.IsExpanded = SearchBox.Text.Length > 0 || (expansion.TryGetValue(key, out var expanded)
            ? expanded : node.Name is not ("service" or "security" or "preferences" or "cache" or "registry-client"));
    }

    private void RememberExpansion(object sender, RoutedEventArgs e)
    {
        if (sender != e.OriginalSource || sender is not TreeViewItem { IsLoaded: true, DataContext: ProjectFileNode node } item || SearchBox.Text.Length > 0) return;
        expansion[node.Path ?? node.Name] = item.IsExpanded;
    }

    internal static string? CopyLabel(ProjectFileNode node) => node.CopyValue is null ? null : node.Kind switch
    {
        ProjectFileKind.Image => node.IsUntaggedImage ? "Копировать идентификатор образа" : "Копировать имя образа с тегом",
        _ => "Копировать полный путь"
    };

    private void SelectContextRow(object sender, MouseButtonEventArgs e)
    {
        for (DependencyObject? parent = sender as DependencyObject; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is TreeViewItem item) { item.IsSelected = true; item.Focus(); break; }
    }

    private void OpenContextMenu(object sender, ContextMenuEventArgs e)
    {
        if (!PrepareContextMenu()) e.Handled = true;
    }

    private bool PrepareContextMenu()
    {
        if (FilesTree.SelectedItem is not ProjectFileNode node || CopyLabel(node) is not { } label)
            return false;
        var menu = FilesTree.ContextMenu;
        menu.Items.Clear();
        var copy = new MenuItem { Header = label };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(node.CopyValue!); CopyStatus.Text = "Скопировано · " + node.CopyValue; }
            catch (System.Runtime.InteropServices.COMException) { CopyStatus.Text = "Буфер обмена занят. Повторите копирование."; }
        };
        menu.Items.Add(copy);
        return true;
    }

    private void TreeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Apps && !(e.Key == Key.F10 && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))) return;
        if (PrepareContextMenu()) FilesTree.ContextMenu.IsOpen = true;
        e.Handled = true;
    }

    private void CloseDialog(object sender, RoutedEventArgs e) => Close();
}
