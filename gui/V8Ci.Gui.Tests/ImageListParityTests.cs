using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ImageListParityTests
{
    [Fact]
    public void ServerProjectFilterShowsThePreferredTagOncePerImageId()
    {
        Sta.Run(() =>
        {
            var view=new ServersView();
            var working=Image("registry.example/project:working",'a');
            var alias=Image("registry.example/acceptance/server:temporary",'a');
            var previous=Image("registry.example/project:previous",'b');
            view.RenderImageSearch("server",[working,alias,previous],
                image=>view.RenderImageRow(image,image==working,"Используется в GitLab"),
                image=>image.IsCiImage,project:_=>true,hideProjectAliases:true);
            var panel=(StackPanel)view.FindName("ContentPanel");
            bool Shows(ServerImage image)=>CurrentPcServersViewTests.Walk(panel).OfType<TextBlock>().Any(text=>text.Text==image.Reference);
            Assert.True(Shows(working));
            Assert.True(Shows(previous));
            Assert.False(Shows(alias));
            CurrentPcServersViewTests.Walk(panel).OfType<CheckBox>().Single().IsChecked=false;
            Assert.True(Shows(alias));
        });
    }

    [Fact]
    public void ProjectFilterKeepsServiceGroupAndSearchDoesNotRevealUnrelatedCiImages()
    {
        Sta.Run(()=>
        {
            var view=new ServersView();var own=Image("local/example-ci:current",'a');var other=Image("local/unrelated:latest",'b');var service=Image("postgres:latest",'c') with{IsCiImage=false};
            view.RenderImageSearch("project",[own,other,service],image=>view.RenderImageRow(image,image==own,"Используется для CI"),image=>image.IsCiImage,
                image=>ProjectImages.Matches(image,"example",[own.Reference]));
            var panel=(StackPanel)view.FindName("ContentPanel");
            bool Contains(string reference)=>CurrentPcServersViewTests.Walk(panel).OfType<TextBlock>().Any(text=>text.Text==reference);
            Assert.True(Contains(own.Reference));Assert.False(Contains(other.Reference));Assert.True(Contains(service.Reference));
            Assert.Single(CurrentPcServersViewTests.Walk(panel).OfType<Expander>());
            var query=CurrentPcServersViewTests.Walk(panel).OfType<TextBox>().Single();query.Text="unrelated";Assert.False(Contains(other.Reference));
            var filter=CurrentPcServersViewTests.Walk(panel).OfType<CheckBox>().Single();filter.IsChecked=false;Assert.True(Contains(other.Reference));
            filter.IsChecked=true;query.Clear();Assert.True(Contains(own.Reference));Assert.False(Contains(other.Reference));
        });
    }

    [Theory]
    [InlineData(1024, 500)]
    [InlineData(1366, 650)]
    [InlineData(2560, 1100)]
    public void ImageListScrollsIndependentlyAndBackIsCompact(int width,int height)
    {
        Sta.Run(()=>
        {
            var view=new ServersView();
            view.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
            view.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
            var wentBack=false;
            view.RenderImageNavigation(()=>{wentBack=true;return Task.CompletedTask;},new Button{Content="Обновить список"},new Button{Content="Получить из registry"});
            var images=Enumerable.Range(0,60).Select(index=>Image("local/project:version-"+index,'a')).ToArray();
            view.RenderImageSearch("test",images,image=>view.RenderImageRow(image,image==images[0],"Используется для CI",new Button{Content=image==images[0]?"Удалить":"Использовать для CI"}),project:_=>true);
            var panel=(StackPanel)view.FindName("ContentPanel");
            ((Panel)panel.Parent).Children.Remove(panel);
            var outer=new ScrollViewer{Content=panel,Width=width-220,Height=height,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
            outer.Resources.MergedDictionaries.Add(view.Resources);
            var window=new Window{Content=outer,Width=width-190,Height=height+50,ShowInTaskbar=false,Left=-20000,Top=-20000,FontSize=14,FontFamily=new FontFamily("Segoe UI")};
            outer.SetResourceReference(Control.BackgroundProperty,"SurfaceBrush");window.SetResourceReference(Control.ForegroundProperty,"TextBrush");
            void Pump()=>window.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,new Action(()=>{}));
            try
            {
                window.Show();Pump();
                var list=CurrentPcServersViewTests.Walk(panel).OfType<ScrollViewer>().Single();
                Assert.Equal(ScrollBarVisibility.Visible,list.VerticalScrollBarVisibility);
                Assert.True(list.ScrollableHeight>0);
                var back=Assert.Single(CurrentPcServersViewTests.Walk(panel).OfType<Button>(),button=>Equals(button.Content,"← Назад"));
                Assert.True(back.ActualWidth<140);
                var top=back.TranslatePoint(new Point(),outer).Y;
                list.ScrollToBottom();Pump();
                Assert.True(list.VerticalOffset>0);
                Assert.Equal(top,back.TranslatePoint(new Point(),outer).Y);
                Assert.InRange(outer.ScrollableHeight,0,1);
                var query=CurrentPcServersViewTests.Walk(panel).OfType<TextBox>().Single();
                query.Text="version-59";Pump();
                Assert.Equal(0,list.VerticalOffset);
                Assert.Contains(CurrentPcServersViewTests.Walk(list).OfType<TextBlock>(),text=>text.Text=="local/project:version-59");
                query.Clear();Pump();
                if(Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is {} directory)
                {
                    Directory.CreateDirectory(directory);var bitmap=new RenderTargetBitmap(width-220,height,96,96,PixelFormats.Pbgra32);bitmap.Render(outer);
                    var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var output=File.Create(Path.Combine(directory,$"image-navigation-{width}.png"));encoder.Save(output);
                }
                back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Assert.True(wentBack);
            }
            finally{window.Close();}
        });
    }

    private static ServerImage Image(string name,char id)=>new(name,"sha256:"+new string(id,64),[],true);
    [Theory]
    [InlineData(1024)]
    [InlineData(1366)]
    [InlineData(2560)]
    public void SharedCardsShowFullIdAndSearchFiltersWithoutChangingActiveImage(int width)
    {
        Sta.Run(()=>
        {
            var view=new ServersView();
            view.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
            view.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
            var active=Image("local/project:8.5.4.2072_2026.2.2_1cd",'a');var other=Image("local/project:previous",'b');
            view.RenderImageSearch("test",new[]{active,other},image=>view.RenderImageRow(image,image==active,"Используется для CI",new Button{Content=image==active?"Удалить":"Использовать для CI"}));
            var texts=CurrentPcServersViewTests.Walk(view).OfType<TextBlock>();
            Assert.Contains(texts,text=>text.Text.Contains(active.Id));
            var panel=(StackPanel)view.FindName("ContentPanel");
            var query=CurrentPcServersViewTests.Walk(panel).OfType<TextBox>().Single();
            query.Text="PREVIOUS";
            Assert.Contains(CurrentPcServersViewTests.Walk(panel).OfType<TextBlock>(),text=>text.Text==other.Reference);
            Assert.DoesNotContain(CurrentPcServersViewTests.Walk(panel).OfType<TextBlock>(),text=>text.Text==active.Reference);
            query.Text="missing";
            Assert.Contains(CurrentPcServersViewTests.Walk(panel).OfType<TextBlock>(),text=>text.Text=="По запросу образы не найдены.");
            query.Text=new string('a',32);
            Assert.Contains(CurrentPcServersViewTests.Walk(panel).OfType<TextBlock>(),text=>text.Text==active.Reference);
            query.Clear();
            var card=CurrentPcServersViewTests.Walk(panel).OfType<Border>().Single(item=>item.BorderThickness.Left==4);
            Assert.Equal(4,card.BorderThickness.Left);
            panel.Measure(new Size(width-220,800));panel.Arrange(new Rect(0,0,width-220,800));panel.UpdateLayout();
            if(Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is {} directory)
            {
                Directory.CreateDirectory(directory);var bitmap=new RenderTargetBitmap(width-220,800,96,96,PixelFormats.Pbgra32);bitmap.Render(panel);
                var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var output=File.Create(Path.Combine(directory,$"image-list-{width}.png"));encoder.Save(output);
            }
        });
    }
}
