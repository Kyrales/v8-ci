using System.IO;
using System.Threading.Channels;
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
    private readonly Action<string> copyText;
    private readonly Func<CancellationToken, IAsyncEnumerable<ProjectFilesSnapshot>> refreshAll;
    private readonly Func<ProjectFileNode, CancellationToken, IAsyncEnumerable<ProjectFilesSnapshot>>? refreshDirectory;
    private ProjectFilesSnapshot snapshot;
    private bool started;
    private bool loading;
    private readonly bool showInitialProgress;
    private readonly Dictionary<string, bool> expansion = new(StringComparer.Ordinal);
    internal string TotalText => TotalLabel.Text;
    internal string NoticeText => NoticeLabel.Text;
    internal IReadOnlyList<string> ColumnTitles => ["Папка или файл", "Размер", "Дата изменения", "Автоочистка"];

    public ProjectFilesDialog(string title, string context, ProjectFilesSnapshot initial,
        Func<CancellationToken, IAsyncEnumerable<ProjectFilesSnapshot>> read, CancellationToken contextToken = default,
        Action<string>? copyText = null,
        Func<CancellationToken, IAsyncEnumerable<ProjectFilesSnapshot>>? refreshAll = null,
        Func<ProjectFileNode, CancellationToken, IAsyncEnumerable<ProjectFilesSnapshot>>? refreshDirectory = null,
        bool showInitialProgress = true)
    {
        snapshot = initial;
        this.read = read;
        this.copyText = copyText ?? Clipboard.SetText;
        this.refreshAll = refreshAll ?? read;
        this.refreshDirectory = refreshDirectory;
        this.showInitialProgress = showInitialProgress;
        stop = CancellationTokenSource.CreateLinkedTokenSource(contextToken);
        InitializeComponent();
        LoadingPanel.Visibility = showInitialProgress ? Visibility.Visible : Visibility.Collapsed;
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
        await ReadSnapshotAsync(read, showInitialProgress);
    }

    private async Task ReadSnapshotAsync(Func<CancellationToken, IAsyncEnumerable<ProjectFilesSnapshot>> reader, bool progress = true)
    {
        if (loading || stop.IsCancellationRequested) return;
        loading = true;
        RefreshButton.IsEnabled = false;
        LoadingPanel.Visibility = progress ? Visibility.Visible : Visibility.Collapsed;
        // Let the known paths and progress indicator paint before starting any reader.
        await Dispatcher.Yield(DispatcherPriority.Background);
        var updates = Channel.CreateBounded<ProjectFilesSnapshot>(new BoundedChannelOptions(1)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var update in reader(stop.Token).WithCancellation(stop.Token).ConfigureAwait(false))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    updates.Writer.TryWrite(update);
                }
                updates.Writer.TryComplete();
            }
            catch (Exception error) { updates.Writer.TryComplete(error); }
        });
        var dirty = false;
        var first = true;
        var refresh = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        refresh.Tick += (_, _) => { if (dirty && !stop.IsCancellationRequested) { dirty = false; Render(); } };
        refresh.Start();
        try
        {
            await foreach (var update in updates.Reader.ReadAllAsync(stop.Token))
            {
                if (stop.IsCancellationRequested) break;
                snapshot = update;
                dirty = true;
                if (first) { first = false; dirty = false; Render(); }
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            if (dirty && !stop.IsCancellationRequested) { dirty = false; Render(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { if (!stop.IsCancellationRequested) NoticeLabel.Text = "Часть данных недоступна. Нажмите «Обновить» для повторной проверки."; }
        finally { refresh.Stop(); loading = false; RefreshButton.IsEnabled = true; LoadingPanel.Visibility = Visibility.Collapsed; }
    }

    private async void RefreshAll(object sender, RoutedEventArgs e) => await ReadSnapshotAsync(refreshAll);

    private void FilterChanged(object sender, RoutedEventArgs e)
    { if (FilesTree is not null) Render(sender is CheckBox); }

    private void Render(bool preserveView = true)
    {
        var view = ProjectFilesTree.Build(snapshot, OtherProjects.IsChecked == true);
        var visible = ProjectFilesTree.Filter(view.Roots, SearchBox.Text);
        var selected = preserveView ? FilesTree.SelectedItem as ProjectFileNode : null;
        var hadFocus = FilesTree.IsKeyboardFocusWithin;
        var scroll = preserveView ? FindVisual<ScrollViewer>(FilesTree) : null;
        var offset = scroll?.VerticalOffset ?? 0;
        FilesTree.ItemsSource = visible;
        if (selected is not null)
        {
            FilesTree.UpdateLayout();
            RestoreSelection(FilesTree, selected, hadFocus);
        }
        scroll?.ScrollToVerticalOffset(offset);
        TotalLabel.Text = "Суммарный размер файлов · " + ProjectFilesTree.FormatMeasurement(view.TotalBytes, view.Measurement);
        CleanupItems.ItemsSource = snapshot.CleanupRules;
        CleanupPathItems.ItemsSource = snapshot.CleanupPaths;
        ContentsLegendLabel.Text = "Отдельные файлы внутри папки" + (snapshot.CleanupRules.Any(rule => rule.StartsWith("4.", StringComparison.Ordinal)) ? ", например system/" : "");
        NoticeLabel.Text = snapshot.Notice;
    }

    private static bool SameRow(ProjectFileNode first, ProjectFileNode second) => first.Path == second.Path
        && first.Kind == second.Kind && first.Owner == second.Owner && first.Name == second.Name;

    private static bool ContainsRow(ProjectFileNode branch, ProjectFileNode target) =>
        SameRow(branch, target) || branch.Children.Any(child => ContainsRow(child, target));

    private static void RestoreSelection(ItemsControl parent, ProjectFileNode selected, bool focus)
    {
        for (var index = 0; index < parent.Items.Count; index++)
        {
            if (parent.Items[index] is not ProjectFileNode node || !ContainsRow(node, selected)) continue;
            var container = parent.ItemContainerGenerator.ContainerFromIndex(index) as TreeViewItem;
            if (container is null)
            {
                var presenter = parent is TreeViewItem item
                    ? item.Template.FindName("ChildrenPresenter", item) as ItemsPresenter : FindVisual<ItemsPresenter>(parent);
                if (presenter is not null) FindVisual<ProjectFilesTreePanel>(presenter)?.Reveal(index);
                parent.UpdateLayout();
                container = parent.ItemContainerGenerator.ContainerFromIndex(index) as TreeViewItem;
            }
            if (container is null) return;
            if (SameRow(node, selected))
            {
                container.IsSelected = true;
                if (focus) container.Focus();
                return;
            }
            container.IsExpanded = true;
            container.UpdateLayout();
            RestoreSelection(container, selected, focus);
        }
    }

    private static T? FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindVisual<T>(VisualTreeHelper.GetChild(root, index)) is { } child) return child;
        return null;
    }

    private void RestoreExpansion(object sender, RoutedEventArgs e)
    {
        if (sender is not TreeViewItem { DataContext: ProjectFileNode node } item) return;
        var key = node.Path ?? node.Name;
        item.IsExpanded = SearchBox.Text.Length > 0 || expansion.TryGetValue(key, out var expanded) && expanded;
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
        FilesTree.ContextMenu.Items.Clear();
        if (FilesTree.SelectedItem is not ProjectFileNode node || CopyLabel(node) is not { } label)
            return false;
        var menu = FilesTree.ContextMenu;
        var copy = new MenuItem { Header = label };
        copy.Click += (_, _) =>
        {
            CopyPath(node.CopyValue!);
        };
        menu.Items.Add(copy);
        if (node.Kind == ProjectFileKind.Directory && refreshDirectory is not null)
        {
            var refresh = new MenuItem { Header = "Обновить", IsEnabled = !loading };
            refresh.Click += async (_, _) => await ReadSnapshotAsync(ct => refreshDirectory(node, ct));
            menu.Items.Add(refresh);
        }
        return true;
    }

    private void CopyCleanupPath(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Documents.Hyperlink { DataContext: ProjectCleanupPath path }) CopyPath(path.Path);
        e.Handled = true;
    }

    private void CopyPath(string path)
    {
        try { copyText(path); CopyStatus.Text = "Скопировано · " + path; }
        catch (System.Runtime.InteropServices.COMException) { CopyStatus.Text = "Буфер обмена занят. Повторите копирование."; }
    }

    private void TreeKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsContextMenuKey(e.Key, Keyboard.Modifiers)) return;
        if (PrepareContextMenu()) FilesTree.ContextMenu.IsOpen = true;
        e.Handled = true;
    }

    internal static bool IsContextMenuKey(Key key, ModifierKeys modifiers) => key == Key.Apps
        || key == Key.F10 && modifiers.HasFlag(ModifierKeys.Shift);

    private void CloseDialog(object sender, RoutedEventArgs e) => Close();
}
