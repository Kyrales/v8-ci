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
    [Theory]
    [InlineData(null,"",true)]
    [InlineData("https://gitlab.example/a/b","",true)]
    [InlineData(null,"GitLab",true)]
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
            Assert.Equal(Visibility.Collapsed,Assert.IsType<DataGrid>(view.FindName("History")).Visibility);
            Assert.False(Assert.IsType<Button>(view.FindName("StartButton")).IsEnabled);
            view.HistoryMode=true;
            Assert.Equal(Visibility.Visible,Assert.IsType<DataGrid>(view.FindName("History")).Visibility);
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
    public void DefaultImageUsesWorkingImageOrUniqueLatestAndNeverAnArbitraryImage()
    {
        var first=new ServerImage("registry/ci:old","1",[],true);
        var latest=first with {Reference="registry/ci:latest",Id="2"};
        var other=first with {Reference="postgres:latest",Id="3",IsCiImage=false};
        var eligible=DirectRunsView.EligibleImages([first,latest,other],null);
        Assert.Equal([first,latest],eligible);
        Assert.Same(first,DirectRunsView.DefaultImage(eligible,first.Reference));
        Assert.Same(latest,DirectRunsView.DefaultImage(eligible,null));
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
