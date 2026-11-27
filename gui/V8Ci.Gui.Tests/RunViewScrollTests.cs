using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Security;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class RunViewScrollTests
{
    [Theory]
    [InlineData(true,true)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(false,false)]
    public async Task IncomingLogRowsNeverMoveTheRunPage(bool cli,bool follow)
    {
        var root=Directory.CreateTempSubdirectory("v8-ci-scroll-").FullName;
        try
        {
            await Sta.RunAsync(async()=>
            {
                var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root),default);
                var environment=await EnvironmentWorkspace.LoadAsync(documents,Path.Combine(root,"settings"),default);
                using var model=new RunViewModel(documents,environment);
                model.ClearRemoteRun();
                var view=new RunView {DataContext=model};
                var content=new StackPanel();
                content.Children.Add(new Border {Height=600}); content.Children.Add(view); content.Children.Add(new Border {Height=300});
                var page=new ScrollViewer {Content=content,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
                var window=new Window {Content=page,Width=1000,Height=600,ShowInTaskbar=false,Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual};
                try
                {
                    window.Show(); await Pump();
                    if(!cli) Walk(view).OfType<Expander>().Single(item=>Equals(item.Header,"Журнал этапов")).IsExpanded=true;
                    var file=Path.Combine(root,"stage.log");
                    var text=string.Join('\n',Enumerable.Range(0,200).Select(i=>"line "+i))+"\n";
                    await File.WriteAllTextAsync(file,text);
                    model.RunLog.UpdateObservation(new RunObservation("run",root,"running",false,[],[new PlannedStage("step",0,"Step","")])
                        {StageLogs=[new("step","stage.log","active")]});
                    if(cli) model.SetRemoteConsole(text,"SSH"); else await model.RunLog.ReadNextPageAsync(default);
                    await Pump();
                    var list=(ListBox)view.FindName(cli?"CliLog":"StageLogList");
                    var inner=Walk(list).OfType<ScrollViewer>().Single();
                    inner.ScrollToTop(); await Pump();
                    if(cli) ((CheckBox)view.FindName("CliFollow")).IsChecked=follow; else model.RunLog.AutoScroll=follow;
                    page.ScrollToVerticalOffset(120); await Pump();
                    var before=page.VerticalOffset;
                    Assert.Equal(120,before,1);
                    if(cli) model.SetRemoteConsole(text+"incoming line\n","SSH");
                    else { await File.AppendAllTextAsync(file,"incoming line\n"); await model.RunLog.ReadNextPageAsync(default); }
                    await Pump();
                    Assert.Equal(before,page.VerticalOffset,1);
                    if(follow) Assert.True(inner.VerticalOffset>0,"Log should still follow its new rows.");
                    else Assert.Equal(0,inner.VerticalOffset,1);
                }
                finally {window.Close();}
            });
        }
        finally {Directory.Delete(root,true);}
    }

    private static async Task Pump()
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    private static IEnumerable<DependencyObject> Walk(DependencyObject parent)
    {
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child=VisualTreeHelper.GetChild(parent,i); yield return child;
            foreach(var nested in Walk(child)) yield return nested;
        }
    }
}
