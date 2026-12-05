using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using V8Ci.Gui.Views;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Projects;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace V8Ci.Gui.Tests;

public sealed class RemoteRunScreenTests
{
    [Fact]
    public async Task MissingHistoricalStageLogsAreExplainedWithoutClearingTheCiConsole()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            await Sta.RunAsync(async()=>
            {
                var project=Path.Combine(root,"project");Directory.CreateDirectory(project);
                var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"settings"));
                Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(project),default));
                using var display=new RunViewModel(shell.Documents!,shell.EnvironmentSettings!);
                display.SetRemoteConsole("Job succeeded","v8_ci");
                display.RemoteStageLogsUnavailable(true);
                Assert.False(display.HasStageLogData);
                Assert.Contains("не найдены",display.StageLogUnavailableMessage);
                Assert.Contains(display.Log,line=>line.Text=="Job succeeded");
                display.RemoteStageLogsUnavailable(false);
                Assert.Contains("ещё не появились",display.StageLogUnavailableMessage);
                display.ClearRemoteRun(true);
                Assert.True(display.HasStageLogData);
                Assert.Null(display.StageLogUnavailableMessage);
                Assert.Contains(display.Log,line=>line.Text=="Job succeeded");
                shell.DisposeOperations();
            });
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    public void RunDoesNotShowHistoryAndHasSeparateCliConsole()
    {
        Sta.Run(() =>
        {
            var view = new RemoteRunsView();
            Assert.Equal(Visibility.Collapsed,Assert.IsType<DataGrid>(view.FindName("Pipelines")).Visibility);
            var result=Assert.IsType<RunView>(typeof(RemoteRunsView).GetProperty("RunDisplay",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view));
            Assert.NotNull(result.FindName("CliLog"));
            Assert.NotSame(result.FindName("StageLogList"),result.FindName("CliLog"));
            var timer = (DispatcherTimer)typeof(RemoteRunsView).GetField("timer",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(view)!;
            Assert.Equal(TimeSpan.FromSeconds(5),timer.Interval);
        });
    }

    [Fact]
    public void CurrentRunExcludesHistoryButKeepsPinnedResultAndUnknownCandidates()
    {
        var completed=new CiPipeline("1","1","p","develop","success",null,null,DateTimeOffset.UtcNow.AddDays(-1));
        var active=completed with {Id="2",LocalId="2",Status="running",CreatedAt=DateTimeOffset.UtcNow};
        Assert.Equal(["2"],RemoteRunSelection.Visible([completed,active],false,false,null).Select(p=>p.Id));
        Assert.Equal(["2","1"],RemoteRunSelection.Visible([completed,active],false,false,"1").Select(p=>p.Id));
        Assert.Equal(["1"],RemoteRunSelection.Visible([completed,active],true,false,null).Select(p=>p.Id));
        Assert.Equal(2,RemoteRunSelection.Visible([completed,active],false,true,null).Count);
    }

    [Fact]
    public void CiJobsUseStartTimeInsteadOfApiOrderAndConsoleStaysIndependent()
    {
        var start=DateTimeOffset.UtcNow;
        var first=new CiJob("1","1","10","bootstrap","bootstrap","success",null,null) {StartedAt=start};
        var second=first with {Id="2",LocalId="2",Name="v8_ci",Status="running",StartedAt=start.AddSeconds(1)};
        var pending=first with {Id="3",LocalId="3",Name="cleanup",Status="created",StartedAt=null};
        Assert.Equal(["1","2","3"],RemoteRunSelection.Chronological([pending,second,first]).Select(j=>j.Id));
        Assert.Equal(second,RemoteRunSelection.ConsoleJob([pending,second,first],null));
        Assert.Equal(first,RemoteRunSelection.ConsoleJob([pending,second,first],"1"));
    }

    [Fact]
    public async Task HistoryAndCurrentRunUseIdenticalResultsAndUnknownDoesNotKeepOldDetails()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            await Sta.RunAsync(async()=>
            {
                var project=Path.Combine(root,"project");Directory.CreateDirectory(project);
                var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"settings"));
                Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(project),default));
                var ssh=new RemoteSnapshotTests.Fixture();
                var profile=new ServerProfile{Host="example.test",Name="dockerhost"};
                var workspace=new RemoteWorkspace(profile,ssh,default);
                shell.OpenRemoteSection(workspace,0);
                var view=new RemoteRunsView{DataContext=shell};
                var window=new Window{Content=new ScrollViewer{Content=view},Width=1380,Height=1000,
                    ShowInTaskbar=false,Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual,FontSize=14};
                window.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
                window.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
                window.SetResourceReference(Window.BackgroundProperty,"BackgroundBrush");
                try
                {
                    window.Show();
                    var flags=BindingFlags.NonPublic|BindingFlags.Instance;
                    void Set(string name,object? value)=>typeof(RemoteRunsView).GetField(name,flags)!.SetValue(view,value);
                    // Exercise CI rendering directly; a providerless profile now opens the SSH screen.
                    var ciDisplay=new RunViewModel(shell.Documents!,shell.EnvironmentSettings!);
                    ciDisplay.ClearRemoteRun();
                    Set("display",ciDisplay);
                    ((RunView)typeof(RemoteRunsView).GetProperty("RunDisplay",flags)!.GetValue(view)!).DataContext=ciDisplay;
                    Set("source",new RemoteRunSource(ssh,"/srv/state","https://example.test/group/project","gitlab"));
                    Set("snapshot",new RemoteRunSnapshot(ssh,Path.Combine(root,"cache")));
                    Set("pinnedPipeline","53");
                    var method=typeof(RemoteRunsView).GetMethod("DisplayAsync",flags)!;
                    var pipeline=new CiPipeline("53","53","p","develop","failed",null,null,DateTimeOffset.Now);
                    async Task Refresh()=>await (Task)method.Invoke(view,[workspace,new[]{pipeline},workspace.Connection,new[]{ssh.Run()}])!;
                    await Refresh();
                    var common=Assert.IsType<RunView>(view.FindName("RunDisplay"));
                    var model=Assert.IsType<RunViewModel>(common.DataContext);
                    Assert.Contains("99",model.ResultTestCounts);
                    var id=model.ResultRunId;
                    Assert.Equal(Visibility.Collapsed,Assert.IsType<DataGrid>(view.FindName("Pipelines")).Visibility);
                    view.HistoryMode=true;
                    await Refresh();
                    Assert.Same(common,view.FindName("RunDisplay"));
                    Assert.Equal(id,model.ResultRunId);
                    Assert.Equal(Visibility.Visible,Assert.IsType<Grid>(view.FindName("ProviderHistoryLayout")).Visibility);
                    Assert.True(model.HasAllureReport);

                    var output=Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR");
                    if(output is not null)
                    {
                        Directory.CreateDirectory(output);
                        foreach(var history in new[]{false,true})
                        {
                            view.HistoryMode=history;
                            foreach(var width in new[]{1024,1380})
                            {
                                window.Width=width;window.UpdateLayout();
                                foreach(var bottom in new[]{false,true})
                                {
                                    var scroll=(ScrollViewer)window.Content;
                                    if(bottom)scroll.ScrollToEnd();else scroll.ScrollToHome();window.UpdateLayout();
                                    var bitmap=new RenderTargetBitmap((int)scroll.ActualWidth,(int)scroll.ActualHeight,96,96,PixelFormats.Pbgra32);
                                    bitmap.Render(scroll);
                                    var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
                                    using var file=File.Create(Path.Combine(output,$"remote-{(history?"history":"run")}-{width}-{(bottom?"bottom":"top")}.png"));
                                    encoder.Save(file);
                                }
                            }
                        }
                    }
                    view.HistoryMode=false;
                    Set("launchUnknown",true);
                    await Refresh();
                    Assert.Null(model.CurrentRun);
                    Assert.Empty(model.Log);
                    var table=Assert.IsType<DataGrid>(view.FindName("Pipelines"));
                    table.SelectedItem=pipeline;
                    await Refresh();await Refresh();
                    Assert.Equal(pipeline,table.SelectedItem);
                    Assert.True(Assert.IsType<Button>(view.FindName("ResolveUnknown")).IsEnabled);
                }
                finally { window.Close(); shell.DisposeOperations(); }
            });
        }
        finally { Directory.Delete(root,true); }
    }
}
