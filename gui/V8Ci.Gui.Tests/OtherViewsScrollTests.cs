using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class OtherViewsScrollTests
{
    [Theory]
    [InlineData("docker")]
    [InlineData("image-progress")]
    [InlineData("history")]
    [InlineData("cleanup")]
    public async Task BackgroundUpdatesPreserveParentPagePosition(string screen)
    {
        await Sta.RunAsync(async()=>
        {
            var rows=new ObservableCollection<RunLogLine>();
            var entries=new ObservableCollection<object>();
            FrameworkElement view=screen switch
            {
                "docker"=>new DockerOperationView {DataContext=new {Log=rows}},
                "image-progress"=>new RemoteImageBuildProgressView("example/ci:current"),
                "history"=>new HistoryView {Height=500,DataContext=new {FilteredEntries=entries,HasSelection=false,HasCiHistorySettings=false}},
                _=>new ManagedCleanupView {Height=500,DataContext=new {Log=rows}}
            };
            var content=new StackPanel(); content.Children.Add(new Border {Height=600}); content.Children.Add(view); content.Children.Add(new Border {Height=400});
            var page=new ScrollViewer {Content=content,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
            var window=new Window {Content=page,Width=1024,Height=600,ShowInTaskbar=false,Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual};
            window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
            window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
            try
            {
                window.Show(); await Pump();
                foreach(var expander in Walk(view).OfType<Expander>()) expander.IsExpanded=true;
                if(screen=="cleanup") Walk(view).OfType<TabControl>().Single().SelectedIndex=1;
                for(var i=0;i<100;i++) { rows.Add(new(DateTimeOffset.Now,"fixture","line "+i)); entries.Add(Entry(i)); }
                await Pump();
                if(screen!="image-progress") Assert.Contains(Walk(view).OfType<ListBox>(),list=>list.IsVisible && list.Items.Count==100);
                page.ScrollToVerticalOffset(120); await Pump();
                Assert.Equal(120,page.VerticalOffset,1);
                for(var i=100;i<105;i++)
                {
                    rows.Add(new(DateTimeOffset.Now,"fixture","incoming line "+i)); entries.Insert(0,Entry(i));
                    if(view is RemoteImageBuildProgressView progress) progress.Transfer(new("edt.tar.gz",i,200));
                    await Pump(); Assert.Equal(120,page.VerticalOffset,1);
                }
            }
            finally {window.Close();}
        });
    }

    private static object Entry(int i)=>new {RunId=i.ToString(),PipelineLabel="ci",ProfileLabel="file",StatusLabel="Выполняется",StartedLabel="Сегодня"};
    private static async Task Pump() {await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);}
    private static IEnumerable<DependencyObject> Walk(DependencyObject parent)
    {
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child=VisualTreeHelper.GetChild(parent,i); yield return child;
            foreach(var nested in Walk(child)) yield return nested;
        }
    }
}
