using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using System.Reflection;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ServerImageSelectionTests
{
    [Fact]
    public void AnotherProjectSelectionDoesNotDisableDeleteButton()
    {
        Sta.Run(()=>
        {
            var project=new LocalProjectKey("deleted",Path.Combine(Path.GetTempPath(),"deleted-project","v8ci.yaml"));
            var image=new ServerImage("local/ci:old","sha256:old",[],true);
            var profile=ServerRunImages.WithSelection(new(),project,image.Reference,image.Id);
            var row=new ServersView().ImageRow(profile,image,()=>Task.CompletedTask,()=>Task.CompletedTask);
            Assert.True(Walk(row).OfType<Button>().Single(button=>Equals(button.Content,"Удалить")).IsEnabled);
        });
    }

    [Theory]
    [InlineData("GitLab")]
    [InlineData("GitFlic")]
    public void CurrentImageIsAccentedAndOtherCiImageHasProviderAction(string provider)
    {
        Sta.Run(()=>
        {
            var profile=new ServerProfile{CiProvider=provider,WorkingImage="registry.test/ci:current"};
            var image=new ServerImage(profile.WorkingImage,"sha256:"+new string('a',64),["registry.test/ci@sha256:"+new string('b',64)],true);
            var current=new ServersView().ImageRow(profile,image,()=>Task.CompletedTask,()=>Task.CompletedTask);
            Assert.Equal("Текущий CI-образ",AutomationProperties.GetName(current));
            Assert.True(current.BorderThickness.Left>=3);
            Assert.Contains(Walk(current).OfType<TextBlock>(),item=>item.Text=="Используется в "+provider);
            Assert.DoesNotContain(Walk(current).OfType<Button>(),item=>Equals(item.Content,"Использовать в "+provider));
            var other=new ServersView().ImageRow(profile,image with{Reference="registry.test/ci:other"},()=>Task.CompletedTask,()=>Task.CompletedTask);
            if(provider=="GitLab")Assert.True(Walk(other).OfType<Button>().Single(item=>Equals(item.Content,"Использовать в GitLab")).IsEnabled);
            else Assert.DoesNotContain(Walk(other).OfType<Button>(),item=>Equals(item.Content,"Использовать в GitFlic"));
            var service=new ServersView().ImageRow(profile,image with{Reference="postgres:latest",IsCiImage=false},()=>Task.CompletedTask,()=>Task.CompletedTask);
            Assert.DoesNotContain(Walk(service).OfType<Button>(),item=>Equals(item.Content,"Использовать в "+provider));
        });
    }

    [Fact]
    public void LocalUnpublishedImageDoesNotOfferAWorkingProviderSwitch()
    {
        Sta.Run(()=>
        {
            var row=new ServersView().ImageRow(new(){CiProvider="GitLab",WorkingImage="registry.test/ci:current"},
                new("local/ci:test","sha256:"+new string('a',64),[],true),()=>Task.CompletedTask,()=>Task.CompletedTask);
            Assert.False(Walk(row).OfType<Button>().Single(item=>Equals(item.Content,"Использовать в GitLab")).IsEnabled);
        });
    }

    [Fact]
    public async Task WorkingImageBlockFollowsDockerInServerCard()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            await Sta.RunAsync(async()=>
            {
                var repository=Path.Combine(root,"project");Directory.CreateDirectory(repository);
                var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"environment"));
                Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(repository),default));
                try
                {
                    var view=new ServersView();
                    void Field(string name,object value)=>typeof(ServersView).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(view,value);
                    Field("store",new ServerProfileStore(Path.Combine(root,"servers")));
                    view.DataContext=shell;
                    var profile=new ServerProfile{Name="dockerhost",Host="server.test",Username="ci",WorkingImage="registry.test/ci:current"};
                    Field("selected",profile);Field("ssh",new ServerSsh(profile));
                    Field("inspection",new ServerInspection(ServerDockerStatus.Running,"29.8.1","v8-ci 0.1.24","Linux",false,null));
                    typeof(ServersView).GetMethod("ShowCard",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(view,null);
                    var panel=(StackPanel)view.FindName("ContentPanel");
                    var titles=panel.Children.OfType<Border>().Select(row=>Walk(row).OfType<TextBlock>().First().Text).ToArray();
                    Assert.Equal(Array.IndexOf(titles,"Docker")+1,Array.IndexOf(titles,"Рабочий CI-образ"));
                }
                finally{shell.DisposeOperations();}
            });
        }
        finally{Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData(1024,"GitLab")]
    [InlineData(1380,"GitLab")]
    [InlineData(2500,"GitLab")]
    [InlineData(1024,"GitFlic")]
    public void ImageActionsFitNarrowAndWideWindows(int width,string provider)
    {
        Sta.Run(()=>
        {
            var view=new ServersView();
            var profile=new ServerProfile{CiProvider=provider,WorkingImage="registry2.example.test/project-ci:8.5.1.1621_2026.2.2_dt"};
            var panel=new StackPanel();
            panel.Children.Add(new TextBlock{Text="Образы на сервере",FontSize=22,FontWeight=FontWeights.Bold,Margin=new Thickness(0,0,0,20)});
            foreach(var reference in new[]{profile.WorkingImage,"registry2.example.test/project-ci:8.5.1.1522_2026.2.2_dt","postgres:latest"})
                panel.Children.Add(view.ImageRow(profile,new(reference,"sha256:"+new string('a',64),
                    [reference.Split(':')[0]+"@sha256:"+new string('b',64)],reference!="postgres:latest")
                    {SizeDisplay="10.6 GB",CreatedAt=DateTimeOffset.Now},()=>Task.CompletedTask,()=>Task.CompletedTask));
            var root=new Border{Child=panel,Padding=new Thickness(20),Width=width,Height=650};
            root.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
            root.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
            root.SetResourceReference(Border.BackgroundProperty,"SurfaceBrush");
            TextElement.SetForeground(root,(Brush)root.FindResource("TextBrush"));
            TextElement.SetFontFamily(root,new FontFamily("Segoe UI"));TextElement.SetFontSize(root,14);
            root.Measure(new Size(width,650));root.Arrange(new Rect(0,0,width,650));root.UpdateLayout();
            foreach(var button in Walk(root).OfType<Button>())
                Assert.True(button.TransformToAncestor(root).TransformBounds(new Rect(button.RenderSize)).Right<=width,$"Button outside viewport: {button.Content}");
            var output=Environment.GetEnvironmentVariable("V8CI_IMAGE_SELECTION_RENDER");
            if(!string.IsNullOrEmpty(output))
            {
                Directory.CreateDirectory(output);
                var bitmap=new RenderTargetBitmap(width,650,96,96,PixelFormats.Pbgra32);bitmap.Render(root);
                var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file=File.Create(Path.Combine(output,$"images-{provider}-{width}.png"));encoder.Save(file);
            }
        });
    }

    internal static IEnumerable<DependencyObject> Walk(DependencyObject node)
    {
        yield return node;
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
            foreach(var child in Walk(VisualTreeHelper.GetChild(node,i)))yield return child;
    }
}
