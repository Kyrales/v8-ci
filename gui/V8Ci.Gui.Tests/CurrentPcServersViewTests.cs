using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class CurrentPcServersViewTests
{
    [Theory]
    [InlineData(null, "local")]
    [InlineData("local/team/project:current", "local")]
    [InlineData("registry.example:5443/team/project:current", "registry.example:5443")]
    [InlineData("registry.example/team/project@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "registry.example")]
    [InlineData("configured.example/team/project:current", "selected.example", "selected.example/team/project:chosen")]
    public async Task LocalWizardSeedsRegistryFromCurrentImageInsteadOfPreviousBuild(string? image, string expected, string? selectedImage = null)
    {
        var root = Directory.CreateTempSubdirectory("current-pc-registry-").FullName;
        try
        {
            await Sta.RunAsync(async () =>
            {
                var config = "version: 2\nexecutor: {type: docker" +
                    (image is null ? "" : ", image: '" + image + "'") + "}\npipelines: {ci: []}\n";
                await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), config);
                var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "settings"));
                try
                {
                    Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(root), default));
                    var key = LocalProjectKey.From(shell.Documents!);
                    var saved = await shell.LocalImages.InitializeAsync(key, shell.Documents!, default);
                    await shell.LocalImages.SaveAsync(key, saved with
                    {
                        Composition = saved.Composition with { TargetRepository = "previous.example/team/result" },
                        WorkingImage = selectedImage is null ? null : new(null,
                            new V8Ci.Gui.Docker.DockerImage(selectedImage, "sha256:" + new string('a', 64), 1,
                                "desktop-linux", "npipe:////./pipe/dockerDesktopLinuxEngine", new string('b', 64)), "fixture-engine")
                    }, default);
                    var view = new ServersView { DataContext = shell };
                    await view.ShowLocalImageBuildAsync(default);
                    var destination = Walk(view).OfType<ImageRegistryEditor>().Single();
                    var text = destination.Children.OfType<TextBlock>().Single(item => item.Inlines.OfType<System.Windows.Documents.Hyperlink>().Any());
                    var link = text.Inlines.OfType<System.Windows.Documents.Hyperlink>().Single();
                    Assert.Equal(expected, link.Inlines.OfType<System.Windows.Documents.Run>().Single().Text);
                    Assert.Contains("/team/result", text.Inlines.OfType<System.Windows.Documents.Run>().Single().Text);
                }
                finally { shell.DisposeOperations(); }
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(1380)]
    [InlineData(2500)]
    public async Task LocalWizardUsesAvailableWidthAndRendersWithoutServerRows(int width)
    {
        var root=Directory.CreateTempSubdirectory("current-pc-render-").FullName;
        try
        {
            await Sta.RunAsync(async()=>
            {
                await File.WriteAllTextAsync(Path.Combine(root,"v8ci.yaml"),"version: 2\nexecutor: {type: docker, image: 'local/example:old'}\npipelines: {ci: []}\n");
                var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"settings"));
                try
                {
                    Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(root),default));
                    var view=new ServersView{DataContext=shell};
                    view.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
                    view.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
                    view.SetResourceReference(Control.ForegroundProperty,"TextBrush");
                    await view.ShowLocalImageBuildAsync(default);
                    var frame=new Border{Child=view,Padding=new Thickness(20),Width=width,Background=(Brush)view.FindResource("SurfaceBrush")};
                    frame.Measure(new Size(width,double.PositiveInfinity));frame.Arrange(new Rect(0,0,width,frame.DesiredSize.Height));frame.UpdateLayout();
                    var composition=Walk(view).OfType<ImageCompositionView>().Single();
                    Assert.InRange(composition.ActualWidth,width-70,width);
                    Assert.DoesNotContain(Walk(view).OfType<TextBlock>(),text=>text.Text=="На сервере");
                    foreach(var input in Walk(composition).OfType<TextBox>().Where(input=>input.IsVisible))Assert.True(input.ActualWidth>150);
                    if(Environment.GetEnvironmentVariable("V8CI_CURRENT_PC_RENDER") is {} output)
                    {
                        Directory.CreateDirectory(output);
                        var bitmap=new RenderTargetBitmap(width,(int)Math.Ceiling(frame.ActualHeight),96,96,PixelFormats.Pbgra32);bitmap.Render(frame);
                        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));
                        using var file=File.Create(Path.Combine(output,"composition-"+width+".png"));png.Save(file);
                    }
                }
                finally{shell.DisposeOperations();}
            });
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public async Task CurrentPcIsFirstInitialTargetAndCardHasNoRemoteActions()
    {
        var root = Directory.CreateTempSubdirectory("current-pc-card-").FullName;
        try
        {
            await Sta.RunAsync(async () =>
            {
                var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "settings"));
                try
                {
                    var view = new ServersView { DataContext = shell };
                    view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    var choices = (ComboBox)view.FindName("ServerList");
                    Assert.Equal("Текущий ПК", ((ServerTargetChoice)choices.Items[0]).Name);
                    Assert.Null(((ServerTargetChoice)choices.SelectedItem).Profile);
                    await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\npipelines: {ci: []}\n");
                    Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(root), default));
                    await view.ShowLocalCardAsync(default, new(new("desktop-linux", "npipe:////./pipe/dockerDesktopLinuxEngine", new string('a',64)), "fixture-engine", "29.1.1"));
                    var texts = Walk((DependencyObject)view.FindName("ContentPanel")).OfType<TextBlock>().Select(item => item.Text).ToArray();
                    Assert.Contains("v8-ci", texts); Assert.Contains("Docker", texts); Assert.Contains("Рабочий CI-образ", texts);
                    Assert.DoesNotContain(texts, text => text.Contains("GitLab") || text.Contains("Пути на сервере"));
                    var buttons = Walk(view).OfType<Button>().Select(item => item.Content?.ToString()).ToArray();
                    Assert.Contains("Образы", buttons); Assert.Contains("Обновить CI-образ", buttons);
                    Assert.DoesNotContain("Настроить SSH", buttons); Assert.DoesNotContain("Обновить Docker", buttons);
                    Assert.False(shell.IsServerConnected);
                    var key=V8Ci.Gui.Servers.LocalProjectKey.From(shell.Documents!);
                    var session=new V8Ci.Gui.Docker.LocalImageBuildSession("local/project:fixture");
                    shell.LocalImageBuilds[key]=session;
                    await view.ShowLocalCardAsync(default,new(new("desktop-linux","npipe:////./pipe/dockerDesktopLinuxEngine",new string('a',64)),"fixture-engine","29.1.1"));
                    Assert.Contains(Walk(view).OfType<Button>(),item=>Equals(item.Content,"Открыть сборку"));
                    Assert.Contains(Walk(view).OfType<Button>(),item=>Equals(item.Content,"Обновить CI-образ"));
                    await Assert.ThrowsAsync<IOException>(()=>view.StartNewLocalImageBuildAsync(key,default));
                    Assert.Same(session,shell.LocalImageBuilds[key]);
                    session.Finish(new(null,session.Reference,true,false,null,TimeSpan.Zero));
                    await view.ShowLocalCardAsync(default,new(new("desktop-linux","npipe:////./pipe/dockerDesktopLinuxEngine",new string('a',64)),"fixture-engine","29.1.1"));
                    Assert.Contains(Walk(view).OfType<Button>(),item=>Equals(item.Content,"Открыть сборку"));
                    Assert.Contains(Walk(view).OfType<Button>(),item=>Equals(item.Content,"Обновить CI-образ")&&item.IsEnabled);
                    await view.StartNewLocalImageBuildAsync(key,default);
                    Assert.False(shell.LocalImageBuilds.ContainsKey(key));
                    var composition = Walk(view).OfType<ImageCompositionView>().Single();
                    Assert.DoesNotContain(Walk(composition).OfType<TextBlock>(), item => item.Text == "На сервере");
                    Assert.Contains(Walk(view).OfType<Button>(), item => Equals(item.Content, "Проверить состав"));
                    Assert.DoesNotContain(shell.Documents!.Documents, document => document.Role == V8Ci.Gui.Configuration.DocumentRole.DockerPreferences);
                }
                finally { shell.DisposeOperations(); }
            });
        }
        finally { Directory.Delete(root, true); }
    }
    internal static IEnumerable<DependencyObject> Walk(DependencyObject value)
    {
        yield return value;
        foreach (var child in LogicalTreeHelper.GetChildren(value).OfType<DependencyObject>())
            foreach (var nested in Walk(child)) yield return nested;
    }
}
