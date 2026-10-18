using System.Windows;
using System.Windows.Controls;
namespace V8Ci.Gui.Views;
public partial class DockerOperationView : UserControl
{
    public DockerOperationView() => InitializeComponent();
    private async void Build(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.BuildAsync(CancellationToken.None); }
    private async void Pull(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.PullAsync(CancellationToken.None); }
    private async void Push(object sender, RoutedEventArgs args)
    {
        if (DataContext is not DockerViewModel model) return;
        model.ConfirmPostPush = message => Task.FromResult(MessageBox.Show(Window.GetWindow(this), message,
            "Обновление сервера после отправки", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes);
        await model.PushAsync(CancellationToken.None);
    }
    private async void Cancel(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.CancelAsync(); }
}
