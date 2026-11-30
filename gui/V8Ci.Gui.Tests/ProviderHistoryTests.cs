using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ProviderHistoryTests
{
    [Fact]
    public void MetadataIsActualAndMissingHistoricalFieldsRemainUnknown()
    {
        var pipeline=new CiPipeline("54","54","p","develop","success","sha",null,DateTimeOffset.Now);
        var missing=new ProviderHistoryEntry(pipeline);
        Assert.Equal("Не зафиксирован",missing.ImageLabel);Assert.Equal("Не зафиксирован",missing.ProfileLabel);
        Assert.Equal("Нет данных",missing.DurationLabel);
        var run=new RemoteRun("/srv/results","run-id","54","terminal","success",[])
        {StateJson="""{"profile":"file","duration_ms":2200,"docker_identity":{"image_id":"sha256:actual"},"artifacts":{"a":{"size":1500000}}}"""};
        var entry=new ProviderHistoryEntry(pipeline,run);
        Assert.Equal("file",entry.ProfileLabel);Assert.Equal("sha256:actual",entry.ImageLabel);
        Assert.Equal("run-id",entry.RunIdLabel);Assert.Equal("00:00:02",entry.DurationLabel);
        Assert.Equal("/srv/results",entry.ResultsPath);
        Assert.StartsWith("1",entry.ArtifactsSizeLabel);
        var incomplete=new ProviderHistoryEntry(pipeline,run with{StateJson="{\"duration_ms\":null,\"artifacts\":{\"a\":{\"size\":null}}}"});
        Assert.Equal("Нет данных",incomplete.DurationLabel);
        Assert.Contains("МБ",incomplete.ArtifactsSizeLabel);
    }
    [Fact]
    public void ProviderHistoryHasScrollableCardsAndFiltersByPipelineStatusAndSearch()
    {
        Sta.Run(()=>
        {
            var view=new RemoteRunsView {HistoryMode=true};
            Assert.Equal(Visibility.Collapsed,((FrameworkElement)view.FindName("ProviderImageHeader")).Visibility);
            var rows=Enumerable.Range(0,40).Select(i=>new CiPipeline(i.ToString(),i.ToString(),"p",i==12?"wanted":"develop",i==12?"failed":"success",null,null,DateTimeOffset.Now)).ToArray();
            typeof(RemoteRunsView).GetField("historyRows",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(view,rows);
            var window=new Window {Content=view,Width=1100,Height=650,ShowInTaskbar=false,Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual};
            window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
            window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
            try
            {
                window.Show();
                typeof(RemoteRunsView).GetMethod("ApplyProviderHistoryFilter",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,null);
                window.UpdateLayout();
                var list=(ListBox)view.FindName("ProviderHistory");
                Assert.InRange(list.ActualHeight,100,650);
                Assert.True(((ScrollViewer)list.Template.FindName("PART_ScrollViewer",list)).ScrollableHeight>0);
                ((TextBox)view.FindName("ProviderHistorySearch")).Text="wanted";
                Assert.Same(rows[12],Assert.Single(list.Items.Cast<CiPipeline>()));
                Assert.True(((Button)view.FindName("OpenHistoryResult")).IsEnabled);
                typeof(RemoteRunsView).GetMethod("ApplyProviderHistoryFilter",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(view,null);
                Assert.Equal("12",((CiPipeline)list.SelectedItem).Id);
                if(Environment.GetEnvironmentVariable("V8CI_HISTORY_RENDER") is {} output)
                {
                    window.UpdateLayout();var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap(1100,650,96,96,System.Windows.Media.PixelFormats.Pbgra32);bitmap.Render(window);
                    var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));using var file=File.Create(output);encoder.Save(file);
                }
                ((ComboBox)view.FindName("ProviderHistoryStatus")).SelectedItem="Успешно";
                Assert.Empty(list.Items);
                Assert.Equal(Visibility.Collapsed,((FrameworkElement)view.FindName("ProviderHistoryDetails")).Visibility);
            }
            finally {window.Close();}
        });
    }
    [Theory]
    [InlineData("null",null)]
    [InlineData("2.5",2500L)]
    [InlineData(null,null)]
    public void ProviderDurationAllowsNullMissingAndNumericValues(string? duration,long? expected)
    {
        var json="{\"project_id\":1,\"id\":54,\"ref\":\"develop\",\"status\":\"pending\""+(duration is null?"":",\"duration\":"+duration)+"}";
        using var document=System.Text.Json.JsonDocument.Parse(json);
        var link=CiProjectLink.Resolve("https://gitlab.example/team/project",CiProvider.GitLab);
        var method=typeof(CiProviderClient).GetMethod("ParsePipeline",BindingFlags.Static|BindingFlags.NonPublic)!;
        var pipeline=(CiPipeline)method.Invoke(null,new object[]{link,document.RootElement,"1"})!;
        Assert.Equal(expected,pipeline.DurationMs);
    }}



