using System.Windows;
using System.Windows.Controls;
namespace V8Ci.Gui.Views;
public partial class DockerView : UserControl
{
    public event EventHandler? EnvironmentRequested;
    public DockerView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => RefreshWhenVisible();
        DataContextChanged += (_, _) => RefreshWhenVisible();
    }
    private void RefreshWhenVisible()
    {
        if (Application.Current is not null && IsVisible && DataContext is DockerViewModel { Status: "Не проверено", InputsEditable: true } model)
        {
            _ = Dispatcher.InvokeAsync(async () =>
            {
                if (IsVisible && ReferenceEquals(DataContext, model) && model.InputsEditable && model.Status == "Не проверено")
                    await model.RefreshAsync(CancellationToken.None);
            });
        }
    }
    private void ReadyMode(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) model.Mode = "ready"; }
    private void GeneratedMode(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) model.Mode = model.BuildMethod; }
    private async void Refresh(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.RefreshAsync(CancellationToken.None); }
    private async void Apply(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.ApplySelectedAsync(CancellationToken.None); }
    private void OpenEnvironment(object sender, RoutedEventArgs args) => EnvironmentRequested?.Invoke(this, EventArgs.Empty);
    private void CopyImageId(object sender, RoutedEventArgs args)
    {
        if ((sender as FrameworkElement)?.DataContext is not Docker.DockerImage image) return;
        try { Clipboard.SetText(image.Id); }
        catch (System.Runtime.InteropServices.ExternalException) { MessageBox.Show(Window.GetWindow(this), "Буфер обмена занят.", "Docker", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
}
