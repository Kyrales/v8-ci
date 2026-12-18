using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Projects;
using System.IO;

namespace V8Ci.Gui.Tests;

public sealed class DirectRunScreenTests
{
    [Fact]
    public void FinishedPartialRunKeepsItsResultUntilParametersAreReopened()
    {
        Sta.Run(() =>
        {
            var view = new DirectRunsView();
            var parameters = Assert.IsType<Expander>(view.FindName("LaunchParameters"));
            var selector = Assert.IsType<CheckBox>(view.FindName("PartialPipeline"));
            var host = Assert.IsType<ContentControl>(view.FindName("RunHost"));
            var run = new RunView();
            host.Content = run;
            parameters.IsExpanded = true;
            selector.IsChecked = true;

            var apply = typeof(DirectRunsView).GetMethod("UpdateRunActivity", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(apply);
            apply.Invoke(view, [true]);
            apply.Invoke(view, [false]);

            var resultGraph = Assert.IsType<Border>(run.FindName("RunGraphHost"));
            Assert.True(selector.IsChecked);
            Assert.False(parameters.IsExpanded);
            Assert.Equal(Visibility.Visible, resultGraph.Visibility);
            parameters.IsExpanded = true;
            Assert.Equal(Visibility.Collapsed, resultGraph.Visibility);
        });
    }

    [Fact]
    public void LaunchParametersShowPartialPipelineAndHideDuplicatePaths()
    {
        Sta.Run(() =>
        {
            var view = new DirectRunsView();
            var selector = Assert.IsType<System.Windows.Controls.CheckBox>(view.FindName("PartialPipeline"));
            Assert.Equal("Выполнить часть pipeline", selector.Content);
            Assert.Null(view.FindName("ProjectPath"));
            Assert.Null(view.FindName("ConfigurationPath"));
            Assert.Null(view.FindName("ProjectLabel"));
            Assert.Equal(Visibility.Collapsed, Assert.IsType<System.Windows.Controls.Button>(view.FindName("CancelButton")).Visibility);
        });
    }

    [Fact]
    public void TransferShowsTotalRemainingSpeedAndPreparationWithoutInventedSize()
    {
        Sta.Run(()=>
        {
            var view=new DirectRunsView();
            var bar=Assert.IsType<ProgressBar>(view.FindName("ProjectTransferBar"));
            var status=Assert.IsType<TextBlock>(view.FindName("Status"));
            Assert.Equal(Visibility.Collapsed,bar.Visibility);
            view.UpdateLaunchProgress(new("Упаковка файлов проекта…",0,0),TimeSpan.Zero);
            Assert.True(bar.IsIndeterminate);
            Assert.Contains("Упаковка",status.Text);
            view.UpdateLaunchProgress(new("Передача проекта",120_000_000,300_000_000),TimeSpan.FromSeconds(4));
            Assert.False(bar.IsIndeterminate);
            Assert.Equal(40d,bar.Value);
            Assert.Equal($"Передача проекта: {120m:N1} / {300m:N1} МБ · осталось {180m:N1} МБ · {30d:N1} МБ/с",status.Text);
        });
    }

    [Theory]
    [InlineData(null,"",true)]
    [InlineData("https://gitlab.example/a/b","",true)]
    [InlineData(null,"GitLab",false)]
    [InlineData("https://gitlab.example/a/b","GitLab",false)]
    [InlineData("https://gitflic.ru/project/a/b","GitFlic",false)]
    public void ProviderlessServerUsesDirectSsh(string? url,string provider,bool direct)=>
        Assert.Equal(direct,RemoteRunsView.UsesDirectSsh(new ServerProfile {ProjectUrl=url,CiProvider=provider}));

    [Fact]
    public void DirectScreenIsLazyAndHistoryOnlyAppearsInHistoryMode()
    {
        Sta.Run(()=>
        {
            var router=new RemoteRunsView();
            Assert.Null(Assert.IsType<ContentControl>(router.FindName("DirectHost")).Content);
            var view=new DirectRunsView();
            Assert.Null(Assert.IsType<ContentControl>(view.FindName("RunHost")).Content);
            Assert.Equal(Visibility.Collapsed,Assert.IsType<ContentControl>(view.FindName("RunHost")).Visibility);
            Assert.Equal(Visibility.Collapsed,Assert.IsType<ListBox>(view.FindName("History")).Visibility);
            Assert.False(Assert.IsType<Button>(view.FindName("StartButton")).IsEnabled);
            view.HistoryMode=true;
            Assert.Equal(Visibility.Visible,Assert.IsType<ListBox>(view.FindName("History")).Visibility);
            Assert.Equal(Visibility.Collapsed,Assert.IsType<StackPanel>(view.FindName("Parameters")).Visibility);
            Assert.Equal(Visibility.Collapsed,Assert.IsType<Button>(view.FindName("StartButton")).Visibility);
            Assert.Equal(Visibility.Collapsed,Assert.IsType<Button>(view.FindName("CancelButton")).Visibility);
            Assert.Equal(Visibility.Collapsed,Assert.IsType<ContentControl>(view.FindName("RunHost")).Visibility);
            var historyRouter=new RemoteRunsView {HistoryMode=true};
            Assert.Equal(Visibility.Collapsed,Assert.IsType<StackPanel>(historyRouter.FindName("RunDetailsPanel")).Visibility);
            var timer=(DispatcherTimer)typeof(DirectRunsView).GetField("timer",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view)!;
            Assert.Equal(TimeSpan.FromSeconds(5),timer.Interval);
            Assert.False(timer.IsEnabled);
        });
    }

    [Fact]
    public void HistorySummaryShowsActualExecutionMetadataAndUnknownLegacyValues()
    {
        var row=new DirectRunSubmission("submission","/root","/root/config","ci","file")
        { ImageReference="local/project:tag", Summary=new("terminal","infra",1796038651044,2656,1250000,"actual-run","/root/results","sha256:actual") };
        Assert.Equal("Ошибка",row.StatusLabel);
        Assert.Equal("00:00:02",row.DurationLabel);
        Assert.Equal("actual-run",row.RunIdLabel);
        Assert.Equal("local/project:tag",row.ImageLabel);
        Assert.Contains("1",row.ArtifactsSizeLabel);
        Assert.Equal("/root/results",row.ResultsPath);
        Assert.Equal("Нет данных",(row with {Summary=null}).DurationLabel);
        Assert.Equal("Не зафиксирован",(row with {Summary=null,ImageReference=null}).ImageLabel);
    }
    [Fact]
    public void DefaultImageRequiresExplicitSelectionAndNeverFallsBackToLatest()
    {
        var first=new ServerImage("registry/ci:old","1",[],true);
        var latest=first with {Reference="registry/ci:latest",Id="2"};
        var other=first with {Reference="postgres:latest",Id="3",IsCiImage=false};
        var eligible=DirectRunsView.EligibleImages([first,latest,other],null);
        Assert.Equal([first,latest],eligible);
        Assert.Same(first,DirectRunsView.DefaultImage(eligible,first.Reference));
        Assert.Null(DirectRunsView.DefaultImage(eligible,null));
        Assert.Null(DirectRunsView.DefaultImage([first],null));
        Assert.Null(DirectRunsView.DefaultImage([latest,latest with {Reference="another/ci:latest"}],null));
        Assert.Same(other,Assert.Single(DirectRunsView.EligibleImages([other],other.Reference)));
    }

    [Fact]
    public async Task ConcurrentRefreshesShareOnePollAndUnloadedViewRejectsItsResponse()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            await Sta.RunAsync(async()=>
            {
                var project=Path.Combine(root,"project"); Directory.CreateDirectory(project);
                var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"settings"));
                Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(project),default));
                var ssh=new DelayedSsh();
                shell.OpenRemoteSection(new RemoteWorkspace(new ServerProfile {Host="example.test"},ssh,default),7);
                var view=new DirectRunsView {DataContext=shell,HistoryMode=true};
                var window=new Window {Content=view,ShowInTaskbar=false,Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual};
                window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
                window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
                try
                {
                    window.Show();
                    await ssh.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(Assert.IsType<StackPanel>(view.FindName("Parameters")).IsEnabled);
                    var refresh=typeof(DirectRunsView).GetMethod("ObserveAsync",BindingFlags.Instance|BindingFlags.NonPublic)!;
                    await (Task)refresh.Invoke(view,[false])!;
                    await (Task)refresh.Invoke(view,[true])!;
                    Assert.Equal(1,ssh.Calls);
                    var timer=(DispatcherTimer)typeof(DirectRunsView).GetField("timer",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(view)!;
                    window.Close();
                    ssh.Complete.SetResult(new(0,"[]",""));
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Assert.False(timer.IsEnabled);
                    Assert.Null(Assert.IsType<ContentControl>(view.FindName("RunHost")).Content);
                    Assert.Equal("",Assert.IsType<TextBlock>(view.FindName("Status")).Text);
                }
                finally { ssh.Complete.TrySetResult(new(0,"[]","")); window.Close(); }
            });
        }
        finally { Directory.Delete(root,true); }
    }

    [Fact]
    public async Task LaunchFailureSurvivesObservationUntilLaunchParametersChange()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await Sta.RunAsync(async () =>
            {
                var project = Path.Combine(root, "project");
                Directory.CreateDirectory(project);
                await File.WriteAllTextAsync(Path.Combine(project, "v8ci.yaml"), """
                    version: 2
                    default_profile: server
                    default_pipeline: ci
                    profiles: {server: {executor: {type: docker}}}
                    pipelines: {ci: [v8.prepare]}
                    """);
                await File.WriteAllTextAsync(Path.Combine(project, "v8project.yaml"),
                    "source-set: [{name: main, type: CONFIGURATION, path: missing-source}]");
                var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "settings"));
                Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(project), default));
                var ssh = new LaunchStatusSsh();
                var profile = ServerRunImages.WithSelection(new ServerProfile { Host = "example.test", StateRoot = "/srv/state" },
                    LocalProjectKey.From(shell.Documents!), "test/ci:ready", LaunchStatusSsh.ImageId);
                shell.OpenRemoteSection(new RemoteWorkspace(profile, ssh, default), 0);
                var view = new DirectRunsView { DataContext = shell };
                var window = new Window { Content = view, ShowInTaskbar = false, Left = -20000, Top = -20000 };
                window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                try
                {
                    window.Show();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var start = Assert.IsType<Button>(view.FindName("StartButton"));
                    var status = Assert.IsType<TextBlock>(view.FindName("Status"));
                    Assert.True(start.IsEnabled);
                    Assert.Contains("Выберите профиль", status.Text);

                    var launchFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    start.IsEnabledChanged += (_, _) => { if (start.IsEnabled) launchFinished.TrySetResult(); };
                    start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await launchFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    var failure = status.Text;
                    Assert.Contains("missing-source", failure);

                    const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
                    var timer = (DispatcherTimer)typeof(DirectRunsView).GetField("timer", privateInstance)!.GetValue(view)!;
                    Assert.True(timer.IsEnabled);
                    var polls = ssh.HistoryReads;
                    var observe = typeof(DirectRunsView).GetMethod("ObserveAsync", privateInstance)!;
                    await (Task)observe.Invoke(view, [false])!;
                    Assert.True(ssh.HistoryReads > polls);
                    Assert.Equal(failure, status.Text);

                    Assert.IsType<CheckBox>(view.FindName("PartialPipeline")).IsChecked = true;
                    Assert.Contains("Выберите профиль", status.Text);
                }
                finally { window.Close(); shell.DisposeOperations(); }
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void HistoryFiltersAndSelectionUseBoundedScrollableList()
    {
        Sta.Run(()=>
        {
            var view=new DirectRunsView {HistoryMode=true};
            var rows=Enumerable.Range(0,30).Select(i=>new DirectRunSubmission(i.ToString(),"/root","/root/config","ci","file")
                {ImageReference=i==12?"local/wanted:tag":"local/other:tag",Summary=new("terminal",i==12?"infra":"success",0,1000,0,"run-"+i,"/results/"+i,null)}).ToArray();
            typeof(DirectRunsView).GetField("historyRows",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(view,rows);
            var window=new Window {Content=view,Width=1100,Height=650,ShowInTaskbar=false,Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual};
            window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
            window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
            try
            {
                window.Show();
                typeof(DirectRunsView).GetMethod("ApplyHistoryFilter",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,null);
                window.UpdateLayout();
                var list=Assert.IsType<ListBox>(view.FindName("History"));
                Assert.True(list.ActualHeight>100 && list.ActualHeight<650);
                var scroll=(ScrollViewer)list.Template.FindName("PART_ScrollViewer",list);
                Assert.True(scroll.ScrollableHeight>0);
                Assert.Equal(Visibility.Visible,((FrameworkElement)view.FindName("HistoryDetails")).Visibility);
                ((TextBox)view.FindName("HistorySearch")).Text="wanted";
                Assert.Same(rows[12],Assert.Single(list.Items.Cast<DirectRunSubmission>()));
                ((ComboBox)view.FindName("HistoryStatus")).SelectedItem="Успешно";
                Assert.Empty(list.Items);
                Assert.Equal(Visibility.Collapsed,((FrameworkElement)view.FindName("HistoryDetails")).Visibility);
            }
            finally {window.Close();}
        });
    }
    [Fact]
    public void ConnectedDotAppearsOnServersRunAndHistoryAndClearsOnDisconnect()
    {
        Sta.Run(()=>
        {
            var shell=new ShellViewModel();
            var window=new MainWindow(shell,new ProjectCatalog(Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json")));
            window.ShowInTaskbar=false; window.Left=-20000; window.Top=-20000;
            window.WindowStartupLocation=WindowStartupLocation.Manual;
            IEnumerable<TextBlock> Labels(DependencyObject root)
            {
                if(root is TextBlock {Text:"●"} dot) yield return dot;
                for(var i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);i++)
                    foreach(var item in Labels(System.Windows.Media.VisualTreeHelper.GetChild(root,i))) yield return item;
            }
            try
            {
                window.Show(); window.UpdateLayout();
                Assert.DoesNotContain(Labels(window),dot=>dot.Visibility==Visibility.Visible);
                shell.SetConnectedWorkspace(new RemoteWorkspace(new ServerProfile {Host="example.test",Name="test"},new DelayedSsh(),default));
                window.UpdateLayout();
                Assert.Equal(3,Labels(window).Count(dot=>dot.Visibility==Visibility.Visible));
                shell.SetConnectedServer(null);window.UpdateLayout();
                Assert.DoesNotContain(Labels(window),dot=>dot.Visibility==Visibility.Visible);
            }
            finally {window.Close();shell.DisposeOperations();}
        });
    }
    private sealed class DelayedSsh : IServerSsh
    {
        public int Calls;
        public readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<ServerCommandResult> Complete=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        { Calls++; Entered.TrySetResult(); return Complete.Task; }
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }

    private sealed class LaunchStatusSsh : IServerSsh
    {
        internal const string ImageId = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        internal int HistoryReads { get; private set; }

        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
        {
            if (command == "python3 -")
            {
                HistoryReads++;
                return Task.FromResult(new ServerCommandResult(0, "[]", ""));
            }
            if (command.Contains("--filter label=v8-ci.runtime", StringComparison.Ordinal))
                return Task.FromResult(new ServerCommandResult(0, ImageId, ""));
            if (command.Contains("image ls --digests", StringComparison.Ordinal))
                return Task.FromResult(new ServerCommandResult(0, $"test/ci\tready\t{ImageId}\t<none>", ""));
            return Task.FromResult(new ServerCommandResult(0, "", ""));
        }

        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task VisibleRemoteScreensWithoutShellContextDoNotStartPolling()
    {
        await Sta.RunAsync(async()=>
        {
            var remote=new RemoteRunsView();
            var direct=new DirectRunsView();
            var content=new StackPanel(); content.Children.Add(remote); content.Children.Add(direct);
            var window=new Window {Content=content,ShowInTaskbar=false,Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual};
            try
            {
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                content.DataContext=new object();
                content.DataContext=null;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                foreach(var view in new UserControl[]{remote,direct})
                {
                    var timer=(DispatcherTimer)view.GetType().GetField("timer",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view)!;
                    Assert.False(timer.IsEnabled);
                }
            }
            finally { window.Close(); }
        });
    }
}
