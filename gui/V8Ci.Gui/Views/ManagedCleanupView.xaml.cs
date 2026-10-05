using System.Windows;
using System.Windows.Controls;

namespace V8Ci.Gui.Views;

public partial class ManagedCleanupView : UserControl
{
    public ManagedCleanupView() => InitializeComponent();
    private async void Execute(object sender, RoutedEventArgs args)
    {
        if (DataContext is not ManagedCleanupViewModel { CanStart: true } model) return;
        if (MessageBox.Show(Window.GetWindow(this), "Очистить ресурсы выбранного managed запуска?", "Managed ресурсы",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK) await model.ExecuteAsync(CancellationToken.None);
    }
    private async void Cancel(object sender, RoutedEventArgs args)
    { if (DataContext is ManagedCleanupViewModel model) await model.CancelAsync(); }
}
