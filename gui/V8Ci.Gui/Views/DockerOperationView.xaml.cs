using System.Windows;
using System.Windows.Controls;
namespace V8Ci.Gui.Views;
public partial class DockerOperationView : UserControl
{
    public DockerOperationView() => InitializeComponent();
    private async void Build(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.BuildAsync(CancellationToken.None); }
    private async void Pull(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.PullAsync(CancellationToken.None); }
    private async void Push(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.PushAsync(CancellationToken.None); }
    private async void Cancel(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.CancelAsync(); }
}
