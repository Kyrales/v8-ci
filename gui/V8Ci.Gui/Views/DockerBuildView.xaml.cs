using System.Windows;
using System.Windows.Controls;
using System.IO;
using System.Diagnostics;

namespace V8Ci.Gui.Views;
public partial class DockerBuildView : UserControl
{
    public DockerBuildView() => InitializeComponent();
    private async void Generate(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.GenerateAsync(CancellationToken.None); }
    private async void LoadRecipe(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.LoadExistingRecipeAsync(CancellationToken.None); }
    private async void ClearContext(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.ClearPreparedContextAsync(CancellationToken.None); }
    private void AddInputs(object sender, RoutedEventArgs args)
    {
        if (DataContext is not DockerViewModel { InputsEditable: true } model) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Файлы контекста Docker", CheckFileExists = true, Multiselect = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) foreach (var path in dialog.FileNames) model.Build.AddContextFile(path);
    }
    private void RemoveInput(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model && (sender as FrameworkElement)?.DataContext is DockerContextInputRow row) model.Build.RemoveContextFile(row); }
    private void Browse(object sender, RoutedEventArgs args)
    {
        if ((sender as FrameworkElement)?.DataContext is not DockerBuildField field) return;
        if (field.Key == "contextPath")
        {
            var folder = new Microsoft.Win32.OpenFolderDialog { Title = field.Label, Multiselect = false };
            if (folder.ShowDialog(Window.GetWindow(this)) == true) field.Value = folder.FolderName;
            return;
        }
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = field.Label, CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) field.Value = dialog.FileName;
    }
    private void OpenContext(object sender, RoutedEventArgs args)
    {
        if (DataContext is not DockerViewModel { PreparedContextPath: { } path } || !Directory.Exists(path)) return;
        try { var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false }; start.ArgumentList.Add(path); Process.Start(start); }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { MessageBox.Show(Window.GetWindow(this), "Не удалось открыть каталог контекста.", "Docker", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
}
