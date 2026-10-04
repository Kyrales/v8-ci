using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Shell;

public partial class MainWindow : Window
{
    private readonly ProjectCatalog catalog;
    public ObservableCollection<ProjectIdentity> Projects => catalog.Projects;
    public ShellViewModel Model { get; }

    public MainWindow() : this(new ShellViewModel(), new ProjectCatalog()) { }
    public MainWindow(ShellViewModel model, ProjectCatalog catalog)
    {
        this.catalog = catalog;
        Model = model;
        Model.Error = catalog.LoadDiagnostic;
        InitializeComponent();
        DataContext = model;
    }

    private async void ChooseProject(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Локальный репозиторий", Multiselect = false };
        if (Model.SelectedProject is { } current) picker.InitialDirectory = current.RepositoryPath;
        if (picker.ShowDialog(this) != true) return;
        try { await Model.SelectProjectAsync(catalog.Open(picker.FolderName), CancellationToken.None); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Model.Error = "Не удалось открыть проект: " + error.Message; }
    }

    private async void RecentProjectChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RecentProjects.SelectedItem is not ProjectIdentity project || Model.SelectedProject?.Id == project.Id) return;
        await Model.SelectProjectAsync(project, CancellationToken.None);
    }

    private void OpenRepository(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://github.com/Kyrales/v8-ci") { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { Model.Error = "Не удалось открыть браузер."; }
    }

    private async void SelectBuild(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BuildCardViewModel build)
            await Model.SelectBuildAsync(build, CancellationToken.None);
    }

    private void ShowAllBuilds(object sender, RoutedEventArgs e)
    {
        if (Model.ActiveBuildCount == 0) return;
        var list = new ListBox { ItemsSource = Model.ActiveBuilds, DisplayMemberPath = nameof(BuildCardViewModel.FullDescription), Margin = new Thickness(16) };
        var dialog = new Window { Owner = this, Title = "Сборки проектов", Width = 720, Height = 420, Content = list, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        async void Select()
        {
            if (list.SelectedItem is not BuildCardViewModel build) return;
            await Model.SelectBuildAsync(build, CancellationToken.None);
            dialog.Close();
        }
        list.MouseDoubleClick += (_, _) => Select();
        list.KeyDown += (_, e) => { if (e.Key == Key.Enter) Select(); };
        dialog.ShowDialog();
    }
}
