using System.Windows;
using System.Windows.Controls;

namespace V8Ci.Gui.Views;

public partial class CleanPreviewView : UserControl
{
    public CleanPreviewView() => InitializeComponent();
    private async void Preview(object sender, RoutedEventArgs args)
    { if (DataContext is CleanPreviewViewModel model) await model.PreviewAsync(CancellationToken.None); }
    private async void Delete(object sender, RoutedEventArgs args)
    {
        if (DataContext is not CleanPreviewViewModel { CanDelete: true } model) return;
        if (MessageBox.Show(Window.GetWindow(this), "Удалить старую историю из выбранных каталогов? CLI повторно проверит активные сборки и срок хранения.",
            "Очистка истории", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
            await model.DeleteAsync(CancellationToken.None);
    }
}
