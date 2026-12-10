using System.Runtime.CompilerServices;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.ProjectFiles;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ProjectFilesDialogTests
{
    private static ProjectFilesSnapshot Snapshot => new("current", [new("root", "/srv", ProjectFileKind.Directory)
    { Children = [new("file", "/srv/file", ProjectFileKind.File) { Bytes = 2_000_000, Measurement = ProjectFileMeasurement.Complete },
        new("foreign", "/srv/foreign", ProjectFileKind.File) { Owner = "other", Bytes = 3_000_000, Measurement = ProjectFileMeasurement.Complete }] },
        new("Образы", null, ProjectFileKind.Images)]) { CleanupRules = ["1. Реальное расписание"] };
    private static async IAsyncEnumerable<ProjectFilesSnapshot> Empty([EnumeratorCancellation] CancellationToken ct)
    { await Task.CompletedTask; ct.ThrowIfCancellationRequested(); yield break; }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BothModesHaveFourColumnsCollapsedCleanupAndScopedSearch(bool server) => Sta.Run(() =>
    {
        var title = server ? "Менеджер файлов на сервере по проекту" : "Менеджер файлов на текущем ПК по проекту";
        var dialog = new ProjectFilesDialog(title, "Проект · current", Snapshot, Empty);
        Assert.Equal(title, dialog.Title);
        Assert.False(((Expander)dialog.FindName("CleanupExpander")).IsExpanded);
        Assert.False(((CheckBox)dialog.FindName("OtherProjects")).IsChecked);
        Assert.Contains("2 МБ", dialog.TotalText);
        ((TextBox)dialog.FindName("SearchBox")).Text = "file";
        Assert.Contains("2 МБ", dialog.TotalText);
        ((CheckBox)dialog.FindName("OtherProjects")).IsChecked = true;
        Assert.Contains("5 МБ", dialog.TotalText);
        Assert.Equal(new[] { "Папка или файл", "Размер", "Дата изменения", "Автоочистка" }, dialog.ColumnTitles);
        Assert.Equal("Копировать полный путь", ProjectFilesDialog.CopyLabel(new("file", "/path", ProjectFileKind.File)));
        Assert.Equal("Копировать имя образа с тегом", ProjectFilesDialog.CopyLabel(new("repo:tag", "repo:tag", ProjectFileKind.Image)));
        Assert.Equal("Копировать идентификатор образа", ProjectFilesDialog.CopyLabel(new("sha256:a", "sha256:a", ProjectFileKind.Image) { IsUntaggedImage = true }));
        dialog.Close();
    });

    [Fact]
    public Task CancelledContextDiscardsLateSnapshot() => Sta.RunAsync(async () =>
    {
        var release = new TaskCompletionSource();
        async IAsyncEnumerable<ProjectFilesSnapshot> Late([EnumeratorCancellation] CancellationToken ct)
        {
            await release.Task;
            yield return Snapshot with { Notice = "stale" };
        }
        using var context = new CancellationTokenSource();
        var dialog = new ProjectFilesDialog("Менеджер файлов на сервере по проекту", "project", Snapshot, Late, context.Token);
        var load = dialog.LoadSnapshotAsync();
        context.Cancel(); release.SetResult(); await load;
        Assert.DoesNotContain("stale", dialog.NoticeText);
        dialog.Close();
    });

    [Fact]
    public Task BackgroundMetadataUpdatePreservesSelectedKeyboardRow() => Sta.RunAsync(async () =>
    {
        var release=new TaskCompletionSource();
        async IAsyncEnumerable<ProjectFilesSnapshot> Update([EnumeratorCancellation] CancellationToken ct)
        { await release.Task; yield return Snapshot with{Notice="updated"}; }
        var dialog=new ProjectFilesDialog("Менеджер файлов на сервере по проекту","project",Snapshot,Update)
        {Left=-20000,Top=-20000,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            var load=dialog.LoadSnapshotAsync();dialog.Show();dialog.UpdateLayout();
            var tree=(TreeView)dialog.FindName("FilesTree");
            var parent=(TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
            var row=(TreeViewItem)parent.ItemContainerGenerator.ContainerFromIndex(0);row.IsSelected=true;
            release.SetResult();await load;dialog.UpdateLayout();
            Assert.Equal("/srv/file",(tree.SelectedItem as ProjectFileNode)?.Path);
        }
        finally{dialog.Close();}
    });

    [Fact]
    public Task CardEntryButtonsUseApprovedLocationsAndFullLabels() => Sta.RunAsync(async () =>
    {
        var root = Directory.CreateTempSubdirectory("project-files-card-").FullName;
        var shell = new ShellViewModel(environmentRoot: Path.Combine(root,"settings"), projectCopyRoot: Path.Combine(root,"state"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root,"v8ci.yaml"), "version: 2\npipelines: {ci: []}\n");
            Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(root), default));
            var view = new ServersView { DataContext = shell };
            await view.ShowLocalCardAsync(default, new(new("desktop-linux", "npipe:////./pipe/dockerDesktopLinuxEngine", new string('a',64)), "fixture", "29.1"));
            var panel = (StackPanel)view.FindName("ContentPanel");
            var local = Assert.Single(panel.Children.OfType<Button>(), button => AutomationProperties.GetName(button) == "Менеджер файлов на текущем ПК по проекту");
            var index = panel.Children.IndexOf(local);
            Assert.Contains(Walk(panel.Children[index-1]).OfType<TextBlock>(), text => text.Text == "Рабочий CI-образ");
            var profile = ServerProjectProfiles.ForProject(new ServerProfile { Host = "test.invalid" }, LocalProjectKey.From(shell.Documents!));
            typeof(ServersView).GetField("selected", BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(view, profile);
            typeof(ServersView).GetField("ssh", BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(view, new ServerSsh(profile));
            typeof(ServersView).GetField("inspection", BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(view, new ServerInspection(ServerDockerStatus.Missing,null,"0.1.26",null,false,null));
            typeof(ServersView).GetMethod("ShowCard", BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(view, null);
            var expander = Assert.Single(panel.Children.OfType<Expander>(), value => Equals(value.Header,"Пути на сервере"));
            var paths = (StackPanel)expander.Content;
            Assert.Equal("Менеджер файлов на сервере по проекту", AutomationProperties.GetName(paths.Children[0]));
            Assert.Equal("Путь к состоянию", ((TextBlock)paths.Children[1]).Text);
        }
        finally { shell.DisposeOperations(); Directory.Delete(root,true); }
    });

    [Theory]
    [InlineData(true,1160,790)]
    [InlineData(false,1160,790)]
    [InlineData(false,850,540)]
    public void RenderNativeWindowAtSupportedSizes(bool server, int width, int height) => Sta.Run(() =>
    {
        var date = new DateTimeOffset(2026,12,10,9,30,0,TimeSpan.Zero);
        ProjectFileNode File(string name, string path, long bytes, ProjectFileCleanup cleanup = ProjectFileCleanup.None) => new(name,path,ProjectFileKind.File)
        { Bytes=bytes, Measurement=ProjectFileMeasurement.Complete, Modified=date, Cleanup=cleanup, CleanupRule=cleanup==ProjectFileCleanup.None?"":"3. Очистка после подтверждённой сборки" };
        var rootPath = server ? "/srv/v8-ci" : "C:\\Projects\\v8_ci_gitlab";
        var data = new ProjectFilesSnapshot("current", [new(rootPath,rootPath,ProjectFileKind.Directory)
        { Children=[new("inputs",rootPath+"/inputs",ProjectFileKind.Directory)
          { Children=[new("software",rootPath+"/inputs/software",ProjectFileKind.Directory)
            { Cleanup=ProjectFileCleanup.Contents, CleanupRule="3. Неиспользуемые дистрибутивы", Children=[File("v8-runner",rootPath+"/inputs/software/v8-runner",18_900_000),File("platform.run",rootPath+"/inputs/software/platform.run",1_240_000_000,ProjectFileCleanup.File)] },
            File("v8_ci_gitlab.dt",rootPath+"/inputs/v8_ci_gitlab.dt",250_000_000)] },
          File("policy.yaml",rootPath+"/policy.yaml",7000),new("other-project",rootPath+"/other",ProjectFileKind.Directory)
          { Owner="other", Children=[File("data",rootPath+"/other/data",55_000_000)] }] },
          new("Образы",null,ProjectFileKind.Images) { Measurement=ProjectFileMeasurement.Complete,Children=[
            new("registry.example/v8_ci_gitlab:current","registry.example/v8_ci_gitlab:current",ProjectFileKind.Image)
            { Description="Рабочий CI-образ проекта",Owner="current",IsWorkingImage=true,Bytes=5_200_000_000,Modified=date,Measurement=ProjectFileMeasurement.Complete },
            new("sonarsource/sonar-scanner-cli:latest","sonarsource/sonar-scanner-cli:latest",ProjectFileKind.Image)
            { Description="Общий образ v8-ci",Bytes=650_000_000,Modified=date,Measurement=ProjectFileMeasurement.Complete }] }])
        { CleanupRules=["1. Автоматически очищать старые данные v8-ci. Срок хранения 3 дня. Расписание *-*-* 06,18:00:00 Europe/Moscow.","4. Не хранить системные дистрибутивы для образа на сервере"] };
        var dialog = new ProjectFilesDialog(server?"Менеджер файлов на сервере по проекту":"Менеджер файлов на текущем ПК по проекту", "Сервер · Ubuntu · 192.168.1.88     Проект · v8_ci_gitlab",data,Empty)
        { Width=width,Height=height,Left=-20000,Top=-20000,ShowInTaskbar=false };
        try
        {
            dialog.Show(); dialog.UpdateLayout();
            var content=(FrameworkElement)dialog.Content;
            Assert.True(content.ActualWidth>0);
            var bitmap=new RenderTargetBitmap((int)dialog.ActualWidth,(int)dialog.ActualHeight,96,96,PixelFormats.Pbgra32);
            bitmap.Render(dialog);
            var output=Environment.GetEnvironmentVariable("V8CI_PROJECT_FILES_SCREENSHOTS");
            if(output is not null)
            {
                Directory.CreateDirectory(output);
                var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
                using var file=System.IO.File.Create(Path.Combine(output,$"{(server?"server":"local")}-{width}.png"));png.Save(file);
            }
            Assert.Contains(Walk(dialog).OfType<TextBlock>(),text=>text.Text.Contains("Дата изменения"));
        }
        finally { dialog.Close(); }
    });

    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        yield return root;
        for(var index=0;index<VisualTreeHelper.GetChildrenCount(root);index++)
            foreach(var child in Walk(VisualTreeHelper.GetChild(root,index)))yield return child;
    }
}
