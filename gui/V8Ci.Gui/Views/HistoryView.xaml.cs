using System.Windows;
using System.Windows.Controls;

namespace V8Ci.Gui.Views;

public partial class HistoryView : UserControl
{
    public event EventHandler? ResultsRequested;
    public event EventHandler? RepeatRequested;
    private async void CleanManaged(object sender, RoutedEventArgs args)
    {
        if (Window.GetWindow(this) is not Shell.MainWindow owner || DataContext is not HistoryViewModel { Selected: { } entry }) return;
        try
        {
            var model = await owner.Model.CreateManagedCleanupAsync(entry, CancellationToken.None);
            var dialog = new Window { Owner = owner, Title = "Managed ресурсы", Width = 850, Height = 650,
                MinWidth = 700, MinHeight = 500, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = owner.Background, Foreground = owner.Foreground, Content = new ManagedCleanupView { DataContext = model } };
            dialog.Closing += (_, args) => { if (model.IsBusy) args.Cancel = true; }; dialog.ShowDialog();
            await RefreshAsync();
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        { MessageBox.Show(owner, "Не удалось подтвердить managed запуск. Проверьте связь CI-истории и сохранённые настройки.", "Managed ресурсы", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
    private void CleanHistory(object sender, RoutedEventArgs args)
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
    private void OpenResults(object sender, RoutedEventArgs args) => ResultsRequested?.Invoke(this, EventArgs.Empty);
    private void Repeat(object sender, RoutedEventArgs args) => RepeatRequested?.Invoke(this, EventArgs.Empty);
    private void CopyId(object sender, RoutedEventArgs args)
    {
        if (DataContext is not HistoryViewModel { Selected: { } entry }) return;
        try { Clipboard.SetText(entry.RunId.ToString()); }
        catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show(Window.GetWindow(this), "Буфер обмена занят.", "История", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
}
