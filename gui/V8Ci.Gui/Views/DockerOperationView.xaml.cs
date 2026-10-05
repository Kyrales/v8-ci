using System.Windows;
using System.Windows.Controls;
namespace V8Ci.Gui.Views;
public partial class DockerOperationView : UserControl
{
    public DockerOperationView() => InitializeComponent();
    private async void Pull(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.PullAsync(CancellationToken.None); }
    private async void Cancel(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.CancelAsync(); }
}
