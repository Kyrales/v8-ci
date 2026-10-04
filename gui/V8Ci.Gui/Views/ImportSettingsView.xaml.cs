using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace V8Ci.Gui.Views;

public partial class ImportSettingsView : Window
{
    public ImportSettingsViewModel Model { get; }
    public ImportSettingsView(ImportSettingsViewModel model)
    {
        Model = model; InitializeComponent(); DataContext = model;
        Closing += (_, args) => args.Cancel = Model.IsBusy;
    }
    private void ChooseSource(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Репозиторий-источник" };
        if (picker.ShowDialog(this) == true) Model.SourceRepository = picker.FolderName;
    }
    private void ChooseConfiguration(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "Исходная конфигурация v8-ci", Filter = "YAML|*.yaml;*.yml|Все файлы|*.*" };
        if (picker.ShowDialog(this) == true) Model.SourceConfiguration = picker.FileName;
    }
    private void AddMapping(object sender, RoutedEventArgs e) => Model.AddMapping();
    private void RemoveMapping(object sender, RoutedEventArgs e)
    { if (((FrameworkElement)sender).DataContext is ImportMappingRow row) Model.RemoveMapping(row); }
    private async void Prepare(object sender, RoutedEventArgs e)
    { await Model.PrepareAsync(CancellationToken.None); }
    private async void Apply(object sender, RoutedEventArgs e)
    { if (await Model.ApplyAsync(CancellationToken.None)) DialogResult = true; }
    private void OpenSourceFolder(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ImportReviewRow row) return;
        try
        {
            var folder = Path.GetDirectoryName(row.SourcePath)!;
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
        { MessageBox.Show(this, "Не удалось открыть исходный каталог.", "Копирование настроек"); }
    }
}
