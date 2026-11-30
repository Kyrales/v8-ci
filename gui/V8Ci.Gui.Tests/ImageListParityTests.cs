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
