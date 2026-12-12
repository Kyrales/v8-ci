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
    public Task ReopenUsesCacheAndBothRefreshActionsUseTheirOwnReader(bool server) => Sta.RunAsync(async () =>
    {
        var full=0;var folders=0;
        async IAsyncEnumerable<ProjectFilesSnapshot> Read([EnumeratorCancellation] CancellationToken ct)
        { await Task.Yield();ct.ThrowIfCancellationRequested();full++;yield return Snapshot with{Notice="read "+full}; }
        var session=new ProjectFilesSession(Snapshot,Read,(value,node,ct)=>
        { ct.ThrowIfCancellationRequested();folders++;Assert.Equal("/srv",node.Path);return Task.FromResult(value with{Notice="folder"}); });
        ProjectFilesDialog Create()=>new(server?"Менеджер файлов на сервере по проекту":"Менеджер файлов на текущем ПК по проекту","project",
            session.Snapshot,session.Observe,refreshAll:session.Refresh,refreshDirectory:session.RefreshDirectory,showInitialProgress:session.NeedsRead)
            {Left=-20000,Top=-20000,ShowInTaskbar=false,ShowActivated=false};
        var first=Create();await first.LoadSnapshotAsync();first.Close();
        Assert.Equal(1,full);
        var dialog=Create();
        try
        {
            Assert.Equal(Visibility.Collapsed,((StackPanel)dialog.FindName("LoadingPanel")).Visibility);
            await dialog.LoadSnapshotAsync();dialog.Show();dialog.UpdateLayout();Assert.Equal(1,full);
            var refresh=(Button)dialog.FindName("RefreshButton");
            var buttons=((StackPanel)refresh.Parent).Children.OfType<Button>().ToArray();
            Assert.Equal("Обновить",buttons[0].Content);Assert.Equal("Закрыть",buttons[1].Content);
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while(!refresh.IsEnabled)await System.Windows.Threading.Dispatcher.Yield();
            Assert.Equal(2,full);
            dialog.UpdateLayout();var tree=(TreeView)dialog.FindName("FilesTree");
            ((TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0)).IsSelected=true;
            typeof(ProjectFilesDialog).GetMethod("PrepareContextMenu",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(dialog,null);
            var actions=tree.ContextMenu.Items.OfType<MenuItem>().ToArray();
            Assert.Equal(2,actions.Length);Assert.Equal("Обновить",actions[1].Header);
            actions[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            while(!refresh.IsEnabled)await System.Windows.Threading.Dispatcher.Yield();
            Assert.Equal(1,folders);Assert.Equal(2,full);Assert.Equal("folder",dialog.NoticeText);
        }
        finally{dialog.Close();session.Dispose();}
    });

    [Fact]
    public Task OpeningKeepsDispatcherResponsiveDuringSynchronousMetadataRead() => Sta.RunAsync(async () =>
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var readerThread = uiThread;
        using var release = new ManualResetEventSlim();
        async IAsyncEnumerable<ProjectFilesSnapshot> Read([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            readerThread = Environment.CurrentManagedThreadId;
            release.Wait(TimeSpan.FromSeconds(1), ct);
            yield return Snapshot with { Notice = "finished" };
        }
        var dialog = new ProjectFilesDialog("Менеджер файлов на текущем ПК по проекту", "project", Snapshot, Read);
        try
        {
            Assert.Equal(Visibility.Visible, ((StackPanel)dialog.FindName("LoadingPanel")).Visibility);
            var heartbeat = dialog.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => release.Set()));
            await dialog.LoadSnapshotAsync();
            Assert.NotEqual(uiThread, readerThread);
            Assert.Equal(System.Windows.Threading.DispatcherOperationStatus.Completed, heartbeat.Status);
            Assert.Equal("finished", dialog.NoticeText);
            Assert.Equal(Visibility.Collapsed, ((StackPanel)dialog.FindName("LoadingPanel")).Visibility);
        }
        finally { release.Set(); dialog.Close(); }
    });

    [Fact]
    [Trait("Category", "Workstation")]
    public Task ActualLocalProjectCalculatesWithResponsiveWindow() => Sta.RunAsync(async () =>
    {
        var repository = Environment.GetEnvironmentVariable("V8CI_GUI_FILE_MANAGER_PROJECT") ?? throw new InvalidOperationException("Set project path");
        var store = Environment.GetEnvironmentVariable("V8CI_GUI_FILE_MANAGER_STORE") ?? throw new InvalidOperationException("Set user store path");
        var source = new LocalProjectFiles(new(new("current", repository), Path.Combine(repository, "v8ci.yaml")), [], store, []);
        var dialog = new ProjectFilesDialog("Менеджер файлов на текущем ПК по проекту", "project", source.KnownPaths(), source.ReadAsync)
            { Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
        var heartbeats = 0;
        var responsiveness = System.Diagnostics.Stopwatch.StartNew();
        var lastHeartbeat = 0d;
        var maximumDelay = 0d;
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input)
            { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            var now = responsiveness.Elapsed.TotalMilliseconds;
            maximumDelay = Math.Max(maximumDelay, now - lastHeartbeat);
            lastHeartbeat = now;
            heartbeats++;
        };
        try
        {
            timer.Start();
            var load = dialog.LoadSnapshotAsync();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            dialog.Show(); dialog.UpdateLayout();
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), "Opening blocked on metadata");
            var openingMilliseconds = clock.Elapsed.TotalMilliseconds;
            await load;
            Assert.True(heartbeats > 0, "Dispatcher did not process input while calculating");
            maximumDelay = Math.Max(maximumDelay, responsiveness.Elapsed.TotalMilliseconds - lastHeartbeat);
            Assert.True(maximumDelay < 2000, $"UI blocked for {maximumDelay:F0} ms");
            Assert.DoesNotContain("проверка неполная", dialog.TotalText);
            Assert.Equal(Visibility.Collapsed, ((StackPanel)dialog.FindName("LoadingPanel")).Visibility);
            var tree = (TreeView)dialog.FindName("FilesTree");
            dialog.UpdateLayout();
            Assert.False(((TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0)).IsExpanded);
            var evidence = Environment.GetEnvironmentVariable("V8CI_PROJECT_FILES_SCREENSHOTS");
            if (evidence is not null)
            {
                Directory.CreateDirectory(evidence);
                File.WriteAllText(Path.Combine(evidence, "live-timings.txt"), $"Opening: {openingMilliseconds:F0} ms; full read: {clock.Elapsed.TotalSeconds:F2} s; maximum UI delay: {maximumDelay:F0} ms; {dialog.TotalText}");
            }
        }
        finally { timer.Stop(); dialog.Close(); }
    });

    [Fact]
    public void FoldersStartCollapsedAndExpanderHasFullHitArea() => Sta.Run(() =>
    {
        var dialog = new ProjectFilesDialog("Менеджер файлов на текущем ПК по проекту", "project", Snapshot, Empty)
            { Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            dialog.Show(); dialog.UpdateLayout();
            var tree = (TreeView)dialog.FindName("FilesTree");
            var row = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
            Assert.False(row.IsExpanded);
            var toggle = (System.Windows.Controls.Primitives.ToggleButton)row.Template.FindName("Expand", row);
            Assert.True(toggle.ActualWidth >= 28 && toggle.ActualHeight >= 28);
            Assert.IsType<Border>(VisualTreeHelper.GetChild(toggle, 0));
        }
        finally { dialog.Close(); }
    });

    [Fact]
    public void CleanupLinkDisplaysRelativePathAndCopiesAbsolutePath() => Sta.Run(() =>
    {
        const string relative = ".v8-ci\\cache\\downloads\\05_v8-runner\\runner";
        const string absolute = "C:\\Users\\Example\\.v8-ci\\cache\\downloads\\05_v8-runner\\runner";
        string? copied = null;
        var dialog = new ProjectFilesDialog("Менеджер файлов на текущем ПК по проекту", "project",
            Snapshot with { CleanupPaths = [new(relative, absolute, "Удаляется после замены комплекта")] }, Empty, copyText: text => copied = text)
            { Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            ((Expander)dialog.FindName("CleanupExpander")).IsExpanded = true;
            dialog.Show(); dialog.UpdateLayout();
            var link = Assert.Single(Walk(dialog).OfType<TextBlock>().SelectMany(text => text.Inlines.OfType<System.Windows.Documents.Hyperlink>()));
            Assert.Equal(relative, Assert.Single(link.Inlines.OfType<System.Windows.Documents.Run>()).Text);
            link.RaiseEvent(new RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
            Assert.Equal(absolute, copied);
        }
        finally { dialog.Close(); }
    });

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
            parent.IsExpanded=true;dialog.UpdateLayout();
            var row=(TreeViewItem)parent.ItemContainerGenerator.ContainerFromIndex(0);row.IsSelected=true;
            release.SetResult();await load;dialog.UpdateLayout();
            Assert.Equal("/srv/file",(tree.SelectedItem as ProjectFileNode)?.Path);
        }
        finally{dialog.Close();}
    });

    [Fact]
    public void LargeTreeCreatesOnlyViewportContainers() => Sta.Run(() =>
    {
        var files=Enumerable.Range(0,2000).Select(index=>new ProjectFileNode("file-"+index,"/build/file-"+index,ProjectFileKind.File)
            {Bytes=100,Measurement=ProjectFileMeasurement.Complete}).ToArray();
        var dialog=new ProjectFilesDialog("Менеджер файлов на сервере по проекту","project",new("current",files),Empty)
            {Width=1000,Height=600,Left=-20000,Top=-20000,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            dialog.Show();dialog.UpdateLayout();
            var tree=(TreeView)dialog.FindName("FilesTree");
            Assert.Equal(2000,tree.Items.Count);
            Assert.InRange(Walk(tree).OfType<TreeViewItem>().Count(),1,199);
        }
        finally{dialog.Close();}
    });

    [Fact]
    public Task VirtualizedSelectionAndScrollSurviveMetadataRefresh() => Sta.RunAsync(async () =>
    {
        var files=Enumerable.Range(0,2000).Select(index=>new ProjectFileNode("file-"+index,"/build/file-"+index,ProjectFileKind.File)
            {Bytes=100,Measurement=ProjectFileMeasurement.Complete}).ToArray();
        var data=new ProjectFilesSnapshot("current",files);
        var release=new TaskCompletionSource();
        async IAsyncEnumerable<ProjectFilesSnapshot> Update([EnumeratorCancellation] CancellationToken ct)
        {await release.Task;yield return data;}
        var dialog=new ProjectFilesDialog("Менеджер файлов на сервере по проекту","project",data,Update)
            {Width=1000,Height=600,Left=-20000,Top=-20000,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            var load=dialog.LoadSnapshotAsync();dialog.Show();dialog.UpdateLayout();
            var tree=(TreeView)dialog.FindName("FilesTree");
            Walk(tree).OfType<ProjectFilesTreePanel>().First().Reveal(1500);dialog.UpdateLayout();
            ((TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(1500)).IsSelected=true;
            var scroll=Walk(tree).OfType<ScrollViewer>().First();scroll.ScrollToVerticalOffset(1600);dialog.UpdateLayout();
            var offset=scroll.VerticalOffset;release.SetResult();await load;dialog.UpdateLayout();
            Assert.Equal("/build/file-1500",(tree.SelectedItem as ProjectFileNode)?.Path);
            Assert.Equal(offset,scroll.VerticalOffset,1);
        }
        finally{dialog.Close();}
    });

    [Fact]
    public Task LocalOpenSearchAndOtherProjectsDoNotChangeFixtureFiles() => Sta.RunAsync(async () =>
    {
        var root=Directory.CreateTempSubdirectory("project-files-readonly-ui-").FullName;
        Directory.CreateDirectory(System.IO.Path.Combine(root,"current"));Directory.CreateDirectory(System.IO.Path.Combine(root,"other"));
        System.IO.File.WriteAllText(System.IO.Path.Combine(root,"current/v8ci.yaml"),"project: v8project.yaml\n");
        System.IO.File.WriteAllText(System.IO.Path.Combine(root,"other/v8ci.yaml"),"project: v8project.yaml\n");
        var before=Directory.GetFiles(root,"*",SearchOption.AllDirectories).ToDictionary(path=>path,System.IO.File.ReadAllBytes);
        var source=new LocalProjectFiles(new(new("current",System.IO.Path.Combine(root,"current")),System.IO.Path.Combine(root,"current/v8ci.yaml")),
            [new(new("other",System.IO.Path.Combine(root,"other")),System.IO.Path.Combine(root,"other/v8ci.yaml"))],System.IO.Path.Combine(root,"user/.v8-ci"),[]);
        var dialog=new ProjectFilesDialog("Менеджер файлов на текущем ПК по проекту","current",source.KnownPaths(),source.ReadAsync);
        try
        {
            await dialog.LoadSnapshotAsync();
            ((TextBox)dialog.FindName("SearchBox")).Text="v8ci";
            ((CheckBox)dialog.FindName("OtherProjects")).IsChecked=true;
            Assert.Equal(before.Keys.Order(),Directory.GetFiles(root,"*",SearchOption.AllDirectories).Order());
            Assert.All(before,pair=>Assert.Equal(pair.Value,System.IO.File.ReadAllBytes(pair.Key)));
            Assert.False(Directory.Exists(System.IO.Path.Combine(root,"user")));
        }
        finally{dialog.Close();Directory.Delete(root,true);}
    });

    [Fact]
    public Task SavedPathNoticeAndKnownRowsSurviveUnavailableMetadata() => Sta.RunAsync(async () =>
    {
        var initial=Snapshot with{Notice="Показаны сохранённые пути сервера"};
        async IAsyncEnumerable<ProjectFilesSnapshot> Read([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return initial with{Roots=initial.Roots.Select(node=>node.Kind==ProjectFileKind.Images
                ?node with{Measurement=ProjectFileMeasurement.Unavailable}:node).ToArray()};
        }
        var dialog=new ProjectFilesDialog("Менеджер файлов на сервере по проекту","current",initial,Read);
        try
        {
            await dialog.LoadSnapshotAsync();
            Assert.Equal(initial.Notice,dialog.NoticeText);
            var tree=(TreeView)dialog.FindName("FilesTree");
            Assert.Contains(tree.Items.OfType<ProjectFileNode>(),node=>node.Kind==ProjectFileKind.Images&&node.Measurement==ProjectFileMeasurement.Unavailable);
            Assert.Contains(tree.Items.OfType<ProjectFileNode>(),node=>node.Path=="/srv");
        }
        finally{dialog.Close();}
    });

    [Theory]
    [InlineData(ProjectFileKind.File,false,"C:\\project with spaces\\config.yaml","Копировать полный путь")]
    [InlineData(ProjectFileKind.Image,false,"registry.example/project:tag","Копировать имя образа с тегом")]
    [InlineData(ProjectFileKind.Image,true,"sha256:0123456789","Копировать идентификатор образа")]
    public void KeyboardMenuCopiesExactNodeValue(ProjectFileKind kind,bool untagged,string value,string label) => Sta.Run(() =>
    {
        string? copied=null;
        var node=new ProjectFileNode("row",value,kind){IsUntaggedImage=untagged,Measurement=ProjectFileMeasurement.Complete,Bytes=1};
        var dialog=new ProjectFilesDialog("Менеджер файлов на сервере по проекту","project",new("current",[node]),Empty,copyText:text=>copied=text)
            {Left=-20000,Top=-20000,ShowInTaskbar=false,ShowActivated=false};
        try
        {
            dialog.Show();dialog.UpdateLayout();
            var tree=(TreeView)dialog.FindName("FilesTree");
            ((TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0)).IsSelected=true;
            Assert.True(ProjectFilesDialog.IsContextMenuKey(System.Windows.Input.Key.F10,System.Windows.Input.ModifierKeys.Shift));
            Assert.False(ProjectFilesDialog.IsContextMenuKey(System.Windows.Input.Key.F10,System.Windows.Input.ModifierKeys.None));
            var key=new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,PresentationSource.FromVisual(dialog),0,System.Windows.Input.Key.Apps)
                {RoutedEvent=System.Windows.Input.Keyboard.PreviewKeyDownEvent};
            tree.RaiseEvent(key);
            Assert.True(key.Handled);
            var action=Assert.Single(tree.ContextMenu.Items.OfType<MenuItem>());
            Assert.Equal(label,action.Header);
            action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(value,copied);
            tree.ContextMenu.IsOpen=false;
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
            view.Resources["TextBrush"] = Brushes.White;
            await view.ShowLocalCardAsync(default, new(new("desktop-linux", "npipe:////./pipe/dockerDesktopLinuxEngine", new string('a',64)), "fixture", "29.1"));
            var panel = (StackPanel)view.FindName("ContentPanel");
            var local = Assert.Single(Walk(panel).OfType<Button>(), button => AutomationProperties.GetName(button) == "Файлы проекта");
            var row = Assert.IsAssignableFrom<Panel>(local.Parent);
            var buttons = row.Children.OfType<Button>().ToArray();
            Assert.Equal(3, buttons.Length);
            Assert.Same(local, buttons[0]);
            Assert.Equal("История", buttons[1].Content);Assert.Equal("Запуск", buttons[2].Content);
            var content = Assert.IsType<StackPanel>(local.Content);
            Assert.Contains(content.Children.OfType<TextBlock>(), text => text.Text == "Файлы проекта");
            var icon = Assert.Single(content.Children.OfType<System.Windows.Shapes.Path>());
            Assert.Equal(16, icon.Width);Assert.Equal(16, icon.Height);
            Assert.Equal(local.FindResource("TextBrush"), icon.Stroke);
            var index = panel.Children.IndexOf(row);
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
        if(!server)
        {
            const string userRoot="C:\\Users\\Oleg\\.v8-ci";
            data=data with{Roots=[new(rootPath,rootPath,ProjectFileKind.Directory){Owner="current",Children=[
                new("build",rootPath+"\\build",ProjectFileKind.Directory){Children=[File("results.xml",rootPath+"\\build\\results.xml",25_000_000)]},
                File("v8ci.yaml",rootPath+"\\v8ci.yaml",7000) with{Description="Настройки v8-ci"},
                File("v8project.yaml",rootPath+"\\v8project.yaml",12000) with{Description="Настройки v8-runner-rust и YAxUnit"},
                File("v8project.local.yaml",rootPath+"\\v8project.local.yaml",4000),
                new("tools",rootPath+"\\tools",ProjectFileKind.Directory){Children=[File("VAParams.json",rootPath+"\\tools\\VAParams.json",1200)]}]},
                new(userRoot,userRoot,ProjectFileKind.Directory){Description="Настройки текущего пользователя Windows",Children=[
                    File("projects.json",userRoot+"\\projects.json",2000) with{Description="Каталог проектов"},
                    File("servers.json",userRoot+"\\servers.json",7000) with{Description="Серверы и привязки проектов"},
                    new("cache",userRoot+"\\cache",ProjectFileKind.Directory){Bytes=190_000_000,HasDirectMeasurement=true,Measurement=ProjectFileMeasurement.Complete,Description="Скачанные компоненты и временные файлы"},
                    new("security",userRoot+"\\security",ProjectFileKind.Directory){Bytes=8000,HasDirectMeasurement=true,Measurement=ProjectFileMeasurement.Complete,Description="Политики и защищённое хранилище"}]},data.Roots[^1]],
                CleanupRules=["1. Временные файлы удаляет создавшая их операция, включая обработанный сбой.","2. Прежние управляемые файлы компонентов удаляются после проверки нового комплекта."]};
        }
        var context=server?"Сервер · Ubuntu · 192.168.1.88     Проект · v8_ci_gitlab":"Текущий ПК     Проект · v8_ci_gitlab";
        var dialog = new ProjectFilesDialog(server?"Менеджер файлов на сервере по проекту":"Менеджер файлов на текущем ПК по проекту",context,data,Empty)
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
