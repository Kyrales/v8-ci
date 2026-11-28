using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Views;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace V8Ci.Gui.Tests;

public sealed class RemoteNavigationTests
{
    [Fact]
    public void ServersContentUsesTheFullWideViewport()
    {
        Sta.Run(() =>
        {
            var view = new ServersView { DataContext = new ShellViewModel() };
            view.Measure(new Size(2500, 1200));
            view.Arrange(new Rect(0, 0, 2500, 1200));
            view.UpdateLayout();
            var panel = Assert.IsType<System.Windows.Controls.StackPanel>(view.FindName("ContentPanel"));
            Assert.True(panel.ActualWidth > 2400, $"Content width: {panel.ActualWidth}");
        });
    }

    [Fact]
    public void BuildLogGrowsAndShrinksWithTheViewport()
    {
        Sta.Run(() =>
        {
            var log = new System.Windows.Controls.TextBox { Height = 230, Text = "build log" };
            ServersView.FillBuildLogViewport(log);
            var panel = new System.Windows.Controls.StackPanel();
            panel.Children.Add(new System.Windows.Controls.TextBlock { Height = 160, Text = "Build progress" });
            panel.Children.Add(log);
            var viewport = new System.Windows.Controls.ScrollViewer { Content = panel, VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto };
            // A CI desktop may clamp native windows to its monitor. Explicit track limits
            // keep this wide-layout regression independent of the runner's screen size.
            var window = new Window { Content = viewport, Width = 2500, Height = 1100, MaxWidth=3000, MaxHeight=1500, ShowInTaskbar = false, Left = -20000, Top = -20000 };
            void Pump() => window.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() => { }));
            try
            {
                window.Show(); Pump();
                Assert.True(log.ActualWidth > 2400);
                Assert.True(log.Height > 650, $"Height: {log.Height}");
                var large = log.Height;
                window.Height = 850; Pump();
                Assert.True(log.Height < large - 150);
                Assert.True(log.Height >= 230);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void ServersCanOpenWithoutProject()
    {
        var shell = new ShellViewModel();
        shell.SelectedSection = ShellViewModel.ServersSection;
        Assert.Equal("Серверы", shell.SectionTitle);
        Assert.False(shell.HasProject);
        Assert.False(shell.IsEmpty);
    }

    [Fact]
    public void DisconnectKeepsLocalProjectNavigation()
    {
        var shell = new ShellViewModel();
        shell.SelectedSection = 5;
        shell.SelectedSection = ShellViewModel.ServersSection;
        var profile = new ServerProfile { Name = "Test", Host = "example.test", Username = "ci" };
        shell.OpenRemoteSection(profile, 7);
        Assert.Equal(profile.Id, shell.RemoteServer?.Id);
        Assert.Equal("История", shell.SectionTitle);
        shell.ReturnToLocal();
        Assert.Null(shell.RemoteServer);
        Assert.Equal(5, shell.SelectedSection);
    }

    [Fact]
    public void MainWindowShowsServersWithoutLocalProject()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Sta.Run(() =>
            {
                var shell = new ShellViewModel(environmentRoot:root);
                var window = new MainWindow(shell,new ProjectCatalog(Path.Combine(root,"projects.json")))
                { ShowInTaskbar = false, Left = -20000,Top = -20000,WindowStartupLocation = WindowStartupLocation.Manual };
                try
                {
                    window.Show();
                    shell.SelectedSection = ShellViewModel.ServersSection;
                    window.UpdateLayout();
                    Assert.Contains(Walk(window).OfType<ServersView>(),item => item.IsVisible);
                    Assert.DoesNotContain(Walk(window).OfType<RunView>(),item => item.IsVisible);
                    var servers = Walk(window).OfType<ServersView>().Single(item => item.IsVisible);
                    var selector = Assert.IsType<System.Windows.Controls.ComboBox>(servers.FindName("ServerList"));
                    Assert.False(selector.IsEnabled);
                    Assert.Null(selector.SelectedItem);
                }
                finally { window.Close(); }
            });
        }
        finally { Directory.Delete(root,true); }
    }

    [Fact]
    public async Task ChangingProjectDisconnectsConfirmedServerAndRemoteHistory()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root,"first"));
            Directory.CreateDirectory(Path.Combine(root,"second"));
            var model = new ShellViewModel(environmentRoot:Path.Combine(root,"settings"));
            Assert.True(await model.SelectProjectAsync(ProjectCatalog.Resolve(Path.Combine(root,"first")),CancellationToken.None));
            var profile = new ServerProfile { Name = "connected", Host = "example.test" };
            model.SetConnectedServer(profile);
            model.OpenRemoteSection(profile,7);
            var disconnected = false;
            model.ServerDisconnectRequested += (_,_) => disconnected = true;
            Assert.True(await model.SelectProjectAsync(ProjectCatalog.Resolve(Path.Combine(root,"second")),CancellationToken.None));
            Assert.True(disconnected);
            Assert.False(model.IsServerConnected);
            Assert.Null(model.RemoteServer);
            model.DisposeOperations();
        }
        finally { Directory.Delete(root,true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImageWizardHasFourCurrentSourceSelectorsAndReadablePaths(bool uploaded)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var repository = Path.Combine(root,"project");
            Directory.CreateDirectory(repository);
            await Sta.RunAsync(async () =>
            {
                var shell = new ShellViewModel(environmentRoot:Path.Combine(root,"settings"));
                Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(repository),CancellationToken.None));
                var window = new MainWindow(shell,new ProjectCatalog(Path.Combine(root,"projects.json")))
                { ShowInTaskbar = false,Left = -20000,Top = -20000,WindowStartupLocation = WindowStartupLocation.Manual };
                var serverSettings = Path.Combine(root,"server-settings");
                try
                {
                    window.Show();
                    shell.SelectedSection = ShellViewModel.ServersSection;
                    window.Dispatcher.Invoke(() => {},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    var view = Walk(window).OfType<ServersView>().Single(item=>item.IsVisible);
                    typeof(ServersView).GetField("store",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!
                        .SetValue(view,new ServerProfileStore(serverSettings));
                    var profile = new ServerProfile { Name="dockerhost",Host="192.0.2.59",ProjectUrl="https://gitlab.example.test/otus/v8_ci_gitlab" };
                    var inputs = new RemoteImageInputs { Base=new(@"C:\Projects\v8_ci_gitlab\build\seed\base.dt"),
                        Platform=new(@"C:\Projects\example-org\onec-images\distr\server64_8_5_1_1522.zip"),
                        Edt=new(@"C:\Projects\example-org\onec-images\distr\1c_edt_distr_offline_2026.2.2_21_linux_x86_64.tar.gz"),EdtVersion="2026.2.2" };
                    profile = profile with { ImageInputs = uploaded ? new ServerImageBuild(new UnusedSsh(),profile).Preview(Guid.NewGuid(),inputs).Promote(inputs) : inputs };
                    var method = typeof(ServersView).GetMethod("ShowImageBuild",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!;
                    await (Task)method.Invoke(view,[profile,new UnusedSsh(),CancellationToken.None])!;
                    Assert.Equal("Обновить CI-образ",shell.SectionTitle);
                    var selectors=Walk(view).OfType<System.Windows.Controls.ComboBox>()
                        .Where(item=>System.Windows.Automation.AutomationProperties.GetName(item).StartsWith("Источник",StringComparison.Ordinal)).ToArray();
                    Assert.Equal(4,selectors.Length);
                    Assert.All(selectors,item=>Assert.Equal(0,item.SelectedIndex));
                    foreach(var selector in selectors)
                    {
                        Assert.True(Assert.IsType<System.Windows.Controls.ComboBoxItem>(selector.Items[0]).IsEnabled);
                        selector.SelectedIndex=1;
                        selector.SelectedIndex=0;
                        Assert.Equal(0,selector.SelectedIndex);
                    }
                    Assert.Equal(4,Walk(view).OfType<System.Windows.Controls.Button>().Count(item=>
                        System.Windows.Automation.AutomationProperties.GetName(item)=="Копировать путь на сервере"));
                    Assert.Equal(3,Walk(view).OfType<System.Windows.Controls.Button>().Count(item=>item.IsVisible &&
                        System.Windows.Automation.AutomationProperties.GetName(item)=="Копировать путь на ПК"));
                    var source = selectors.Single(item=>System.Windows.Automation.AutomationProperties.GetName(item)=="Источник EDT");
                    System.Windows.Controls.TextBox Field(string name) => Walk(view).OfType<System.Windows.Controls.TextBox>()
                        .Single(item=>System.Windows.Automation.AutomationProperties.GetName(item)==name);
                    void HasPath(string suffix) => Assert.Contains(Walk(view).OfType<System.Windows.Controls.TextBlock>(),
                        item=>item.Text=="/srv/v8-ci/inputs/v8_ci_gitlab/"+suffix);
                    HasPath("v8-runner/develop/v8-runner");
                    foreach (var selector in selectors) selector.SelectedIndex=1;
                    var localBase=Walk((DependencyObject)selectors[0].Parent).OfType<System.Windows.Controls.TextBox>()
                        .Single(item=>System.Windows.Automation.AutomationProperties.GetName(item)=="Путь на ПК");
                    localBase.Text=@"F:\exports\new seed.dt";
                    HasPath("base/new_seed.dt");
                    selectors[0].SelectedIndex=2;
                    localBase.Text=@"F:\databases\daily-base\1Cv8.1CD";
                    HasPath("base/daily-base/1Cv8.1CD");
                    Field("Версия платформы 1С").Text="8.5.4.2072";
                    HasPath("platform/8_5_4_2072/platform.run");
                    Field("Версия EDT").Text="2026.2.3";
                    HasPath("edt/2026_2_3/edt.tar.gz");
                    Field("Версия / ветка").Text="release/next";
                    HasPath("v8-runner/release_next/v8-runner");
                    Field("Репозиторий").Text="https://github.com/example/another-runner";
                    HasPath("v8-runner/release_next/v8-runner");
                    foreach (var selector in selectors) selector.SelectedIndex=0;
                    HasPath("v8-runner/develop/v8-runner");
                    source.SelectedIndex=2;
                    var check = Walk(view).OfType<System.Windows.Controls.Button>().Single(button=>Equals(button.Content,"Проверить состав"));
                    check.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    Assert.Contains(Walk(view).OfType<System.Windows.Controls.TextBlock>(),item=>item.Text=="Без EDT");
                    HasPath("v8-runner/develop/v8-runner");
                    Assert.Equal(3,Walk(view).OfType<System.Windows.Controls.Button>().Count(item=>
                        System.Windows.Automation.AutomationProperties.GetName(item)=="Копировать путь на сервере"));
                    Assert.Equal(2,Walk(view).OfType<System.Windows.Controls.Button>().Count(item=>item.IsVisible &&
                        System.Windows.Automation.AutomationProperties.GetName(item)=="Копировать путь на ПК"));
                    var back=Walk(view).OfType<System.Windows.Controls.Button>().Single(button=>Equals(button.Content,"Назад"));
                    back.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    Assert.Equal(2,source.SelectedIndex);
                    source.SelectedIndex=0;
                    Assert.False(File.Exists(Path.Combine(serverSettings,"servers.json")));
                    var output = Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR");
                    if (output is not null)
                    {
                        Directory.CreateDirectory(output);
                        foreach (var width in new[] { 1024,1380 })
                        {
                            window.Width=width;
                            window.Height=900;
                            window.UpdateLayout();
                            window.Dispatcher.Invoke(() => {},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                            var content=(FrameworkElement)window.Content;
                            var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap((int)content.ActualWidth,(int)content.ActualHeight,96,96,PixelFormats.Pbgra32);
                            bitmap.Render(content);
                            var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
                            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                            using var file=File.Create(Path.Combine(output,$"remote-image-{width}.png"));
                            encoder.Save(file);
                            var scroll=Walk(window).OfType<System.Windows.Controls.ScrollViewer>().First(item=>Walk(item).Contains(view));
                            for (var pass=0;pass<3;pass++)
                            {
                                scroll.ScrollToEnd();
                                window.UpdateLayout();
                                Assert.Equal(scroll.ScrollableHeight,scroll.VerticalOffset,2);
                                if (pass==2)
                                {
                                    bitmap.Clear();
                                    bitmap.Render(content);
                                    var bottom=new System.Windows.Media.Imaging.PngBitmapEncoder();
                                    bottom.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                                    using var bottomFile=File.Create(Path.Combine(output,$"remote-image-{width}-bottom.png"));
                                    bottom.Save(bottomFile);
                                }
                                scroll.ScrollToHome();
                                window.UpdateLayout();
                                Assert.Equal(0,scroll.VerticalOffset);
                            }
                        }
                    }
                }
                finally
                {
                    window.Close();
                    await shell.RefreshGitBranchAsync();
                    shell.DisposeOperations();
                }
            });
        }
        finally { Directory.Delete(root,true); }
    }

    private sealed class UnusedSsh : IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null) => throw new InvalidOperationException("Wizard layout must not access SSH.");
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct) => throw new NotSupportedException();
    }
    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Walk(VisualTreeHelper.GetChild(root,index))) yield return child;
    }
}
