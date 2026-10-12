using System.Windows;
using System.Windows.Controls;
using System.IO;
using System.Diagnostics;

namespace V8Ci.Gui.Views;
public partial class DockerBuildView : UserControl
{
    public DockerBuildView() => InitializeComponent();
    private void OpenRun(object sender, RoutedEventArgs args)
    { if (Window.GetWindow(this)?.DataContext is V8Ci.Gui.Shell.ShellViewModel shell) shell.SelectedSection = 0; }
    private async void Generate(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.GenerateAsync(CancellationToken.None); }
    private async void LoadRecipe(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.LoadExistingRecipeAsync(CancellationToken.None); }
    private async void ClearContext(object sender, RoutedEventArgs args) { if (DataContext is DockerViewModel model) await model.ClearPreparedContextAsync(CancellationToken.None); }
    private async void ReviewScript(object sender,RoutedEventArgs args){if(DataContext is DockerViewModel model)await model.ReviewScriptAsync(CancellationToken.None);}
    private async void EditBuildParameters(object sender,RoutedEventArgs args)
    {
        if(DataContext is not DockerViewModel model)return;
        var editor=await model.CreateBuildParametersEditorAsync(CancellationToken.None);
        if(editor is null)return;
        new EnvironmentEditor(editor,()=>model.ResolveBeforeOperation(CancellationToken.None)) {Owner=Window.GetWindow(this)}.ShowDialog();
    }
    private async void ImportComponentParameters(object sender, RoutedEventArgs args)
    {
        if (DataContext is not DockerViewModel { InputsEditable: true } model) return;
        var owner = Window.GetWindow(this);
        var file = new Microsoft.Win32.OpenFileDialog { Title = "Параметры существующей сборки (.env)", CheckFileExists = true, Filter = "Параметры сборки|*.env;.env|Все файлы|*.*" };
        if (file.ShowDialog(owner) != true) return;
        var folder = new Microsoft.Win32.OpenFolderDialog { Title = "Рабочий каталог старой сборки — для относительных путей", InitialDirectory = Path.GetDirectoryName(file.FileName)!, Multiselect = false };
        if (folder.ShowDialog(owner) != true) return;
        var draft = await model.ImportComponentParametersAsync(file.FileName, folder.FolderName, CancellationToken.None);
        if (draft is null) return;
        var message = "Настройки перенесены в форму. Проверьте их и сохраните.\n\nИсходная база: " + draft.Fields["distributions.seed"];
        if (draft.Notices.Count != 0) message += "\n\n" + string.Join("\n", draft.Notices);
        MessageBox.Show(owner, message, "Импорт параметров", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private void AddScriptArgument(object sender,RoutedEventArgs args){if(DataContext is DockerViewModel model)model.Build.AddScriptArgument();}
    private void RemoveScriptArgument(object sender,RoutedEventArgs args){if(DataContext is DockerViewModel model && (sender as FrameworkElement)?.DataContext is DockerScriptArgumentRow row)model.Build.RemoveScriptArgument(row);}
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
        if (field.Key is "contextPath" or "script.repository" or "script.cwd")
        {
            var folder = new Microsoft.Win32.OpenFolderDialog { Title = field.Label, Multiselect = false };
            if (folder.ShowDialog(Window.GetWindow(this)) == true) field.Value = folder.FolderName;
            return;
        }
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = field.Label, CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) field.Value = dialog.FileName;
    }
    private void BrowseSeedDirectory(object sender, RoutedEventArgs args)
    {
        if (DataContext is not DockerViewModel { InputsEditable: true } model) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Исходная файловая база", Multiselect = false };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            model.Build.ComponentSeedFields.Single(field => field.Key == "distributions.seed").Value = dialog.FolderName;
    }
    private void OpenContext(object sender, RoutedEventArgs args)
    {
        if (DataContext is not DockerViewModel { PreparedContextPath: { } path } || !Directory.Exists(path)) return;
        try { var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false }; start.ArgumentList.Add(path); Process.Start(start); }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { MessageBox.Show(Window.GetWindow(this), "Не удалось открыть каталог контекста.", "Docker", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
}
