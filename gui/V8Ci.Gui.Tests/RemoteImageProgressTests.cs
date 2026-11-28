using System.IO;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class RemoteImageProgressTests
{
    [Fact]
    public async Task StatusPollingPreservesExistingProgressControls()
    {
        await Sta.RunAsync(async()=>
        {
            var view=new ServersView{DataContext=new V8Ci.Gui.Shell.ShellViewModel()};
            var id=Guid.NewGuid();var profile=new ServerProfile();var ssh=new RunningSsh(id);
            var method=typeof(ServersView).GetMethod("ShowBuildStatusAsync",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
            Task Poll()=>(Task)method.Invoke(view,[profile,ssh,id,CancellationToken.None])!;
            await Poll();var panel=(StackPanel)view.FindName("ContentPanel");var first=panel.Children[0];
            await Poll();Assert.Same(first,panel.Children[0]);
            ssh.Fail=true;await Poll();Assert.Same(first,panel.Children[0]);
        });
    }
    private sealed class RunningSsh(Guid id):IServerSsh
    {
        internal bool Fail;
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)=>
            Fail?throw new IOException("Temporary SSH failure"):Task.FromResult(new ServerCommandResult(0,$"local/ci:{id:N}\nrunning\timage\t-\t-\t-\t-\nlog", ""));
        public Task UploadAsync(Stream source,string target,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string source,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
    [Theory]
    [InlineData(1024)]
    [InlineData(1380)]
    [InlineData(2500)]
    public void OfflineProgressUsesAvailableWidth(int width)
    {
        Sta.Run(()=>
        {
            var view=new RemoteImageBuildProgressView("local/v8-ci:8.5.1.1621_2026.2.2_dt",true,false);
            view.Measure(new Size(width,720));view.Arrange(new Rect(0,0,width,720));view.UpdateLayout();
            Assert.Equal(width,Assert.Single(view.Children.OfType<ProgressBar>()).ActualWidth,1);
        });
    }
    [Fact]
    public void OfflinePreparationShowsRealDownloadProgressAndNoPublicationForLocalImage()
    {
        Sta.Run(()=>
        {
            var view=new RemoteImageBuildProgressView("local/ci:test",true,false);
            view.Preparation(new("04_Fonts","arial32.exe","Загружается",25,100));
            var bar=Assert.Single(view.Children.OfType<ProgressBar>());
            Assert.False(bar.IsIndeterminate);Assert.Equal(25,bar.Value);
            Assert.Contains(view.Children.OfType<TextBlock>(),item=>item.Text.Contains("Актуализация файлов на ПК"));
            view.Preparation(new("04_Fonts","arial32.exe","Готов"));
            Assert.Contains(view.Children.OfType<TextBlock>(),item=>item.Text=="▶ Актуализация файлов на ПК");
            view.Update("system","Подготовка системного образа");Assert.True(bar.IsIndeterminate);
            Assert.DoesNotContain(view.Children.OfType<TextBlock>(),item=>item.Text.Contains("Публикация"));
        });
    }
    [Fact]
    public void ViewShowsFilePercentageAndFourStagesAndNeverInventsDockerPercentage()
    {
        Sta.Run(()=>
        {
            var view=new RemoteImageBuildProgressView("example/ci:candidate");
            var bar=Assert.Single(view.Children.OfType<ProgressBar>());
            view.Transfer(new("edt.tar.gz",25,100));
            Assert.False(bar.IsIndeterminate);
            Assert.Equal(25,bar.Value);
            Assert.Contains(view.Children.OfType<TextBlock>(),item=>item.Text.Contains("25%",StringComparison.Ordinal));
            view.Update("image","Сборка Docker-образа");
            Assert.True(bar.IsIndeterminate);
            Assert.Contains(view.Children.OfType<TextBlock>(),item=>item.Text=="▶ Сборка Docker-образа");
            Assert.Contains(view.Children.OfType<TextBlock>(),item=>item.Text=="✓ Передача файлов");
            view.Update("verify","Ошибка проверки","failed");
            Assert.False(bar.IsIndeterminate);
            Assert.NotEqual(100,bar.Value);
            view.Update("complete","Готово","succeeded",true);
            Assert.Equal(100,bar.Value);
            Assert.Equal(4,view.Children.OfType<TextBlock>().Count(item=>item.Text.StartsWith("✓",StringComparison.Ordinal)));
            view.Update("complete","Проверка не подтверждена","succeeded");
            Assert.False(bar.IsIndeterminate);
            Assert.NotEqual(100,bar.Value);
            view.Update("interrupted","Состояние неизвестно");
            Assert.DoesNotContain(view.Children.OfType<TextBlock>(),item=>item.Text.StartsWith("✓",StringComparison.Ordinal));
            if(Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
            {
                Directory.CreateDirectory(output);
                var window=new Window{Content=view,Width=1024,Height=720,ShowInTaskbar=false,Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual};
                window.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
                window.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
                window.SetResourceReference(Window.BackgroundProperty,"SurfaceBrush");
                window.SetResourceReference(Window.ForegroundProperty,"TextBrush");
                view.Margin=new Thickness(20);
                try
                {
                    window.Show();
                    foreach(var transfer in new[]{true,false})
                    {
                        if(transfer)view.Transfer(new("edt.tar.gz",1024L*1024*1280,1024L*1024*4096));else view.Update("image","Сборка Docker-образа на сервере");
                        window.UpdateLayout();
                        var content=(FrameworkElement)window.Content;
                        var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap((int)content.ActualWidth,(int)content.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);
                        bitmap.Render(content);
                        var png=new System.Windows.Media.Imaging.PngBitmapEncoder();png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                        using var file=File.Create(Path.Combine(output,transfer?"image-transfer-progress.png":"image-build-progress.png"));png.Save(file);
                    }
                }
                finally {window.Close();}
            }
        });
    }

    [Fact]
    public async Task TransferWrapperPreservesContentAndDoesNotCloseSource()
    {
        var bytes=Enumerable.Range(0,200000).Select(i=>(byte)i).ToArray();
        using var input=new MemoryStream(bytes);
        var progress=new Capture();
        using(var stream=new ImageTransferStream(input,"platform.run",progress))
        {
            using var target=new MemoryStream();
            await stream.CopyToAsync(target);
            Assert.Equal(bytes,target.ToArray());
            Assert.Equal(input.Length,stream.Position);
        }
        Assert.True(input.CanRead);
    }
    private sealed class Capture : IProgress<RemoteImageTransferProgress>
    { public void Report(RemoteImageTransferProgress value) { Assert.InRange(value.BytesRead,0,value.TotalBytes); } }
}
