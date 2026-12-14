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
    public void RunModeSwitchKeepsConnectionAndCurrentSection()
    {
        var shell = new ShellViewModel { SelectedSection = 1 };
        var workspace = new RemoteWorkspace(new ServerProfile { Host = "example.test" }, new UnusedSsh(), default);
        shell.SetConnectedWorkspace(workspace);
        shell.SelectedSection = 0;
        shell.ShowLocalRunMode();
        Assert.Equal(0, shell.SelectedSection);
        Assert.True(shell.CanEnterServerRun);
        Assert.Null(shell.RemoteWorkspace);
        var updated = workspace.Profile with { CiProvider = "GitLab" };
        shell.RefreshConnectedProfile(updated);
        shell.ShowServerRunMode();
        Assert.Same(workspace.Ssh, shell.RemoteWorkspace!.Ssh);
        Assert.Equal(updated, shell.RemoteWorkspace.Profile);
        shell.SetConnectedServer(null);
        shell.NotifyServerDisconnected(updated.Id);
        Assert.Equal(0, shell.SelectedSection);
        Assert.False(shell.CanEnterServerRun);
        Assert.False(shell.ShowRemoteRun);
    }

    [Fact]
    public async Task RunModeButtonsWorkWithAnActiveConnectionAndNoLocalProject()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await Sta.RunAsync(async () =>
            {
                var shell = new ShellViewModel(environmentRoot: root.FullName);
                var workspace = new RemoteWorkspace(new ServerProfile { Host = "example.test" }, new UnusedSsh(), default);
                shell.SetConnectedWorkspace(workspace);
                var window = new MainWindow(shell, new ProjectCatalog(Path.Combine(root.FullName, "projects.json")))
                { ShowInTaskbar = false, Left = -20000, Top = -20000, WindowStartupLocation = WindowStartupLocation.Manual };
                try
                {
                    window.Show();
                    await System.Windows.Threading.Dispatcher.Yield();
                    Button("Локальный режим").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    Assert.False(shell.HasProject);
                    await System.Windows.Threading.Dispatcher.Yield();
                    Button("Серверный режим").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    Assert.Same(workspace, shell.RemoteWorkspace);
                    Assert.True(shell.ShowRemoteRun);
                }
                finally { window.Close(); }

                System.Windows.Controls.Button Button(string label) => Assert.Single(Walk(window)
                    .OfType<System.Windows.Controls.Button>(), button => button.IsVisible && Equals(button.Content, label));
            });
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ConnectingInServersMakesSidebarRunAndHistoryRemoteUntilExplicitLocalMode()
    {
        var shell=new ShellViewModel();
        shell.SelectedSection=1;
        shell.SelectedSection=ShellViewModel.ServersSection;
        var profile=new ServerProfile {Host="example.test"};
        var workspace=new RemoteWorkspace(profile,new UnusedSsh(),default);
        shell.SetConnectedWorkspace(workspace);
        Assert.Equal(ShellViewModel.ServersSection,shell.SelectedSection);
        Assert.True(shell.IsServerConnected);
        shell.SelectedSection=7;
        Assert.True(shell.ShowRemoteHistory);
        Assert.False(shell.ShowLocalHistory);
        Assert.Same(workspace,shell.RemoteWorkspace);
        shell.SelectedSection=0;
        Assert.True(shell.ShowRemoteRun);
        shell.ReturnToLocal();
        Assert.Null(shell.RemoteWorkspace);
        Assert.Null(shell.RemoteServer);
        Assert.True(shell.IsServerConnected);
        shell.SelectedSection=7;
        Assert.False(shell.ShowRemoteHistory);
    }

    [Fact]
    public void ConnectedSidebarUsesUpdatedCiSettingsWithoutLeavingExplicitLocalMode()
    {
        var shell=new ShellViewModel();
        shell.SelectedSection=ShellViewModel.ServersSection;
        var profile=new ServerProfile {Host="example.test"};
        var workspace=new RemoteWorkspace(profile,new UnusedSsh(),default);
        shell.SetConnectedWorkspace(workspace);
        var updated=profile with {CiProvider="GitLab",ProjectUrl="https://gitlab.example/team/project"};
        shell.RefreshConnectedProfile(updated);
        Assert.Equal(updated,shell.RemoteWorkspace!.Profile);
        Assert.Same(workspace.Ssh,shell.RemoteWorkspace.Ssh);
        shell.ReturnToLocal();
        shell.RefreshConnectedProfile(updated with {CiProvider="GitFlic"});
        Assert.Null(shell.RemoteWorkspace);
        Assert.Null(shell.RemoteServer);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoteHistoryOpensTheSelectedResultInRunWithoutLoadingDetailsInHistory(bool direct)
    {
        Sta.Run(()=>
        {
            var shell=new ShellViewModel();
            var workspace=new RemoteWorkspace(new ServerProfile {Name="test",Host="example.test"},new UnusedSsh(),default);
            shell.OpenRemoteSection(workspace,7);
            var flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance;
            const string id="selected-older-run";
            if(direct)
            {
                var view=new DirectRunsView {DataContext=shell,HistoryMode=true};
                typeof(DirectRunsView).GetField("workspace",flags)!.SetValue(view,workspace);
                var grid=(System.Windows.Controls.ListBox)view.FindName("History");
                var run=new DirectRunSubmission(id,"/srv/test","/srv/test/config","ci","file");
                grid.ItemsSource=new[]{run};grid.SelectedItem=run;
                Assert.Equal(Visibility.Collapsed,((System.Windows.Controls.ContentControl)view.FindName("RunHost")).Visibility);
                Assert.True(((System.Windows.Controls.Button)view.FindName("OpenHistoryResult")).IsEnabled);
                view.OpenSelectedHistoryResult();
            }
            else
            {
                var view=new RemoteRunsView {DataContext=shell,HistoryMode=true};
                typeof(RemoteRunsView).GetField("workspace",flags)!.SetValue(view,workspace);
                var grid=(System.Windows.Controls.ListBox)view.FindName("ProviderHistory");
                var run=new CiPipeline(id,"54","54","develop","success",null,null,null);
                grid.ItemsSource=new[]{run};grid.SelectedItem=run;
                Assert.Equal(Visibility.Collapsed,((System.Windows.Controls.StackPanel)view.FindName("RunDetailsPanel")).Visibility);
                Assert.True(((System.Windows.Controls.Button)view.FindName("OpenHistoryResult")).IsEnabled);
                view.OpenSelectedHistoryResult();
            }
            Assert.True(shell.ShowRemoteRun);
            Assert.Same(workspace,shell.RemoteWorkspace);
            Assert.Null(shell.TakeRemoteResult(!direct));
            Assert.Equal(id,shell.TakeRemoteResult(direct));
            Assert.Null(shell.TakeRemoteResult(direct));
        });
    }

    [Fact]
    public void SwitchingRemoteWorkspaceDiscardsPendingHistorySelection()
    {
        var shell=new ShellViewModel();
        var first=new RemoteWorkspace(new ServerProfile(),new UnusedSsh(),default);
        var second=new RemoteWorkspace(new ServerProfile(),new UnusedSsh(),default);
        shell.OpenRemoteSection(first,7);
        shell.OpenRemoteResults(first,"54",false);
        shell.OpenRemoteSection(second,0);
        Assert.Null(shell.TakeRemoteResult(false));
        shell.OpenRemoteResults(first,"55",false);
        Assert.Null(shell.TakeRemoteResult(false));
    }
    [Fact]
    public void DirectLaunchParametersAreCollapsedByDefault()
    {
        Sta.Run(()=>
        {
            var view=new DirectRunsView();
            var parameters=Assert.IsType<System.Windows.Controls.Expander>(view.FindName("LaunchParameters"));
            Assert.False(parameters.IsExpanded);
            Assert.Equal("Параметры запуска",parameters.Header);
            Assert.NotNull(view.FindName("Images"));
            parameters.IsExpanded=true;
            Assert.True(parameters.IsExpanded);
        });
    }
    [Fact]
    public void ServerResultsUseInlineTextWithoutBannersOrPopups()
    {
        Sta.Run(() =>
        {
            var view=new ServersView();
            view.Resources["SuccessBrush"]=Brushes.Green;
            view.Resources["ErrorBrush"]=Brushes.Red;
            var banner=Assert.IsType<System.Windows.Controls.Border>(view.FindName("StatusBanner"));
            var icon=Assert.IsType<System.Windows.Controls.TextBlock>(view.FindName("StatusIcon"));
            var text=Assert.IsType<System.Windows.Controls.TextBlock>(view.FindName("StatusText"));
            view.ShowResult("Настройки сохранены.");
            Assert.Equal("Настройки сохранены.",text.Text);
            Assert.Equal(new Thickness(0),banner.BorderThickness);
            Assert.Null(banner.Background);
            view.ShowResult("Нет доступа к проекту.",false);
            Assert.Equal("Нет доступа к проекту.",text.Text);
            Assert.Equal(Brushes.Red,text.Foreground);
            Assert.Equal(Visibility.Collapsed,icon.Visibility);
            Assert.DoesNotContain(typeof(ServersView).GetFields(System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic),field=>field.FieldType==typeof(System.Windows.Controls.Primitives.Popup));
        });
    }

    [Fact]
    public void ImageBuildAutoScrollOnlyMovesTheLogAndCanBeDisabled()
    {
        Sta.Run(() =>
        {
            var log=new System.Windows.Controls.TextBox { Height=100,Text=string.Join("\n",Enumerable.Range(0,100)),VerticalScrollBarVisibility=System.Windows.Controls.ScrollBarVisibility.Auto };
            var panel=new System.Windows.Controls.StackPanel();
            panel.Children.Add(log);
            panel.Children.Add(new System.Windows.Controls.Border { Height=1000 });
            var outer=new System.Windows.Controls.ScrollViewer { Content=panel };
            var window=new Window { Content=outer,Width=600,Height=400,ShowInTaskbar=false,Left=-20000,Top=-20000 };
            void Pump()=>window.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,new Action(()=>{}));
            try
            {
                window.Show();Pump();
                ServersView.UpdateImageBuildLog(log,log.Text+"\nlast",true);Pump();
                Assert.True(log.VerticalOffset>0);
                Assert.Equal(0,outer.VerticalOffset);
                log.ScrollToVerticalOffset(0);Pump();
                ServersView.UpdateImageBuildLog(log,log.Text+"\nnext",false);Pump();
                Assert.Equal(0,log.VerticalOffset);
                Assert.Equal(0,outer.VerticalOffset);
            }
            finally { window.Close(); }
        });
    }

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
            // Test a fixed logical viewport, independent of native window/monitor limits.
            var viewport = new System.Windows.Controls.ScrollViewer { Content = panel, Width=2500, Height=1100, VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto };
            var window = new Window { Content = viewport, Width = 900, Height = 700, ShowInTaskbar = false, Left = -20000, Top = -20000 };
            void Pump() => window.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() => { }));
            try
            {
                window.Show(); Pump();
                Assert.True(log.ActualWidth > 2400);
                Assert.True(log.Height > 650, $"Height: {log.Height}");
                var large = log.Height;
                viewport.Height = 850; Pump();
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
        shell.SelectedSection = 1;
        shell.SelectedSection = ShellViewModel.ServersSection;
        var profile = new ServerProfile { Name = "Test", Host = "example.test", Username = "ci" };
        shell.OpenRemoteSection(profile, 7);
        Assert.Equal(profile.Id, shell.RemoteServer?.Id);
        Assert.Equal("История", shell.SectionTitle);
        shell.ReturnToLocal();
        Assert.Null(shell.RemoteServer);
        Assert.Equal("Проект", shell.SectionTitle);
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
                    Assert.True(selector.IsEnabled);
                    Assert.Equal("Текущий ПК", Assert.IsType<ServerTargetChoice>(selector.SelectedItem).Name);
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
                    await view.LocalCardObservation;
                    typeof(ServersView).GetField("store",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!
                        .SetValue(view,new ServerProfileStore(serverSettings));
                    var profile = new ServerProfile { Name="dockerhost",Host="192.0.2.59",ProjectUrl="https://gitlab.example.test/otus/v8_ci_gitlab" };
                    var platformInput=Path.Combine(root,"server64_8_5_1_1522.zip");
                    var edtInput=Path.Combine(root,"1c_edt_distr_offline_2026.2.2_21_linux_x86_64.tar.gz");
                    if(!uploaded)
                    {
                        File.WriteAllText(platformInput,"platform fixture");
                        File.WriteAllText(edtInput,"EDT fixture");
                    }
                    var inputs = new RemoteImageInputs { Base=new(@"C:\Projects\v8_ci_gitlab\build\seed\base.dt"),
                        Platform=new(platformInput),Edt=new(edtInput),EdtVersion="2026.2.2" };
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
                        item=>item.Text=="/srv/v8-ci/inputs/"+(suffix.StartsWith("base/",StringComparison.Ordinal)?"v8_ci_gitlab/":"software/")+suffix);
                    HasPath("v8-runner/v8-runner");
                    foreach (var selector in selectors) selector.SelectedIndex=1;
                    var localBase=Walk((DependencyObject)selectors[0].Parent).OfType<System.Windows.Controls.TextBox>()
                        .Single(item=>System.Windows.Automation.AutomationProperties.GetName(item)=="Путь на ПК");
                    localBase.Text=@"F:\exports\new seed.dt";
                    HasPath(uploaded?"base/base.dt":"base/new_seed.dt");
                    selectors[0].SelectedIndex=2;
                    localBase.Text=@"F:\databases\daily-base\1Cv8.1CD";
                    HasPath("base/daily-base/1Cv8.1CD");
                    Field("Версия платформы 1С").Text="8.5.4.2072";
                    HasPath("platform/8_5_4_2072/platform.run");
                    Field("Версия EDT").Text="2026.2.3";
                    HasPath("edt/2026_2_3/edt.tar.gz");
                    Field("Версия / ветка").Text="release/next";
                    HasPath("v8-runner/v8-runner");
                    Field("Репозиторий").Text="https://github.com/example/another-runner";
                    HasPath("v8-runner/v8-runner");
                    foreach (var selector in selectors) selector.SelectedIndex=0;
                    HasPath("v8-runner/v8-runner");
                    source.SelectedIndex=2;
                    var check = Walk(view).OfType<System.Windows.Controls.Button>().Single(button=>Equals(button.Content,"Проверить состав"));
                    check.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    Assert.Contains(Walk(view).OfType<System.Windows.Controls.TextBlock>(),item=>item.Text=="Без EDT");
                    HasPath("v8-runner/v8-runner");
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
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null) =>
            command.StartsWith("# v8-ci-storage-locks",StringComparison.Ordinal)?Task.FromResult(new ServerCommandResult(0,"","")):command.Contains("\nprint(json.dumps(read_entries()))",StringComparison.Ordinal)?Task.FromResult(new ServerCommandResult(0,"[]","")):throw new InvalidOperationException("Wizard layout must not access SSH.");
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
