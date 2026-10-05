using System.Windows;
using System.Windows.Controls;

namespace V8Ci.Gui.Views;

public partial class HistoryView : UserControl
{
    public event EventHandler? ResultsRequested;
    public event EventHandler? RepeatRequested;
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
