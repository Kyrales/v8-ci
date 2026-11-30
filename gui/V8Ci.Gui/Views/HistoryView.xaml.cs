using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace V8Ci.Gui.Views;

public partial class HistoryView : UserControl
{
    private void HistoryWheel(object sender, MouseWheelEventArgs args)
    {
        if (sender is not ListBox list || list.Template.FindName("PART_ScrollViewer", list) is not ScrollViewer scroll) return;
        if (args.Delta > 0 && scroll.VerticalOffset > 0 || args.Delta < 0 && scroll.VerticalOffset < scroll.ScrollableHeight) return;
        DependencyObject? parent = VisualTreeHelper.GetParent(list);
        while (parent is not null && parent is not ScrollViewer) parent = VisualTreeHelper.GetParent(parent);
        if (parent is not ScrollViewer page) return;
        args.Handled = true;
        page.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta) { RoutedEvent = Mouse.MouseWheelEvent });
    }
    public event EventHandler? ResultsRequested;
    public event EventHandler? RepeatRequested;
    private async void CleanManaged(object sender, RoutedEventArgs args)
    {
        if (Window.GetWindow(this) is not Shell.MainWindow owner || DataContext is not HistoryViewModel { Selected: { } entry }) return;
        try
        {
            var model = await owner.Model.CreateManagedCleanupAsync(entry, CancellationToken.None);
            var dialog = new Window { Owner = owner, Title = "Ресурсы CI", Width = 850, Height = 650,
                MinWidth = 700, MinHeight = 500, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = owner.Background, Foreground = owner.Foreground, Content = new ManagedCleanupView { DataContext = model } };
            dialog.Closing += (_, args) => { if (model.IsBusy) args.Cancel = true; }; dialog.ShowDialog();
            await RefreshAsync();
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        { MessageBox.Show(owner, "Не удалось подтвердить запуск CI. Проверьте связь CI-истории и сохранённые настройки.", "Ресурсы CI", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
    private async void CleanHistory(object sender, RoutedEventArgs args)
    {
        if (Window.GetWindow(this) is not Shell.MainWindow owner) return;
        try
        {
            using var model = owner.Model.CreateCleanPreview();
            var dialog = new Window { Owner = owner, Title = "Очистка истории", Width = 900, Height = 650,
                MinWidth = 700, MinHeight = 500, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = owner.Background, Foreground = owner.Foreground, Content = new CleanPreviewView { DataContext = model } };
            dialog.Closing += (_, args) => { if (model.IsBusy) args.Cancel = true; };
            dialog.ShowDialog();
            await RefreshAsync();
        }
        catch (InvalidOperationException error) { MessageBox.Show(owner, error.Message, "Очистка истории", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
    public HistoryView()
    {
        InitializeComponent();
        Loaded += async (_, _) => { if (IsVisible) await RefreshAsync(); };
        IsVisibleChanged += async (_, _) => { if (IsLoaded && IsVisible) await RefreshAsync(); };
        DataContextChanged += async (_, _) => { if (IsLoaded && IsVisible) await RefreshAsync(); };
    }
    private async Task RefreshAsync() { if (DataContext is HistoryViewModel model) await model.RefreshAsync(CancellationToken.None); }
    private async void Refresh(object sender, RoutedEventArgs args) => await RefreshAsync();
    private async void AddManagedBinding(object sender, RoutedEventArgs args) { if (DataContext is HistoryViewModel model) await model.SaveManagedBindingAsync(false, CancellationToken.None); }
    private async void RemoveManagedBinding(object sender, RoutedEventArgs args) { if (DataContext is HistoryViewModel model) await model.SaveManagedBindingAsync(true, CancellationToken.None); }
    private async void RemoveUnavailableBinding(object sender, RoutedEventArgs args) { if (DataContext is HistoryViewModel model) await model.RemoveUnavailableBindingAsync(CancellationToken.None); }
    private void OpenResults(object sender, RoutedEventArgs args) => ResultsRequested?.Invoke(this, EventArgs.Empty);
    private void Repeat(object sender, RoutedEventArgs args) => RepeatRequested?.Invoke(this, EventArgs.Empty);
    private void CopyId(object sender, RoutedEventArgs args)
    {
        if (DataContext is not HistoryViewModel { Selected: { } entry }) return;
        try { Clipboard.SetText(entry.RunId.ToString()); }
        catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show(Window.GetWindow(this), "Буфер обмена занят.", "История", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
    private void CopyDetail(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string text } || string.IsNullOrWhiteSpace(text)) return;
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show(Window.GetWindow(this), "Буфер обмена занят.", "История", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
    private void OpenFolder(object sender, RoutedEventArgs args)
    {
        if (DataContext is not HistoryViewModel model) return;
        var folder = model.GetSelectedFolder();
        if (folder is null) { MessageBox.Show(Window.GetWindow(this), "Каталог результатов недоступен. Обновите историю.", "История"); return; }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true }); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or System.IO.IOException) { MessageBox.Show(Window.GetWindow(this), "Не удалось открыть каталог результатов.", "История"); }
    }
    private async void DeleteSelected(object sender, RoutedEventArgs args)
    {
        if (Window.GetWindow(this) is not Shell.MainWindow owner || DataContext is not HistoryViewModel { CanDeleteSelected: true, Selected: { } entry }) return;
        if (MessageBox.Show(owner, $"Удалить каталог сборки целиком?\n\nID: {entry.RunId}\n{entry.RunRoot}\n\nБудут удалены журналы, результаты и артефакты этой сборки.", "Удалить сборку", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        if (!await owner.Model.DeleteHistoryRunAsync(entry, CancellationToken.None)) MessageBox.Show(owner, owner.Model.Error ?? "Удаление не выполнено.", "История");
        await RefreshAsync();
    }
}
