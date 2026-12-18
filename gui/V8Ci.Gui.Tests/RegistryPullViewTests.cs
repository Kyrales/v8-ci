using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class RegistryPullViewTests
{
    [Fact]
    public async Task ChangingRegistryRestoresItsLoginAndFailedLoginDoesNotReplaceHistory()
    {
        var root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        try
        {
            var history=new RegistryLoginHistory(root);
            history.Remember("pc","one.example","one");
            history.Remember("pc","two.example","two");
            await Sta.RunAsync(async()=>
            {
                var view=new RegistryPullView("",null,default,_=>Task.CompletedTask,()=>Task.CompletedTask,
                    (_,_)=>Task.FromResult<IReadOnlyList<string>>([]),
                    (_,_,_)=>Task.FromResult<IReadOnlyList<string>>([]),
                    (_,_,_,_)=>throw new IOException("Registry отклонил вход."),
                    history:history,connectionKey:"pc");
                view.Address.Text="one.example";
                Assert.Equal("one",view.Username.Text);
                view.Username.Text="failed";view.Password.Password="secret";
                await view.LoginAsync();
                Assert.Equal("one",history.List("pc").Single(entry=>entry.Host=="one.example").Username);
                view.Address.Text="unknown.example";
                Assert.Empty(view.Username.Text);
                Assert.Empty(view.Password.Password);
            });
        }
        finally {if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    [Fact]
    public async Task ReopenUsesLastSuccessfulLoginAndLoadsCatalog()
    {
        var root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        try
        {
            await Sta.RunAsync(async()=>
            {
                var requests=new List<string>();
                RegistryPullView Open()=>new("",null,default,_=>Task.CompletedTask,()=>Task.CompletedTask,
                    (host,_)=>{requests.Add(host);return Task.FromResult<IReadOnlyList<string>>(["project"]);},
                    (_,_,_)=>Task.FromResult<IReadOnlyList<string>>([]),
                    (_,_,_,_)=>Task.CompletedTask,history:new RegistryLoginHistory(root),connectionKey:"pc");
                var first=Open();
                first.Address.Text="registry2.kpkrs.ru";
                first.Username.Text="v8-ci";first.Password.Password="secret";
                await first.LoginAsync();
                requests.Clear();
                var reopened=Open();
                await reopened.InitializeAsync();
                Assert.Equal("registry2.kpkrs.ru",reopened.Address.Text);
                Assert.Equal("v8-ci",reopened.Username.Text);
                Assert.Empty(reopened.Password.Password);
                var panel=Assert.IsType<StackPanel>(reopened.Content);
                Assert.False(Assert.Single(panel.Children.OfType<Expander>()).IsExpanded);
                Assert.Contains(panel.Children.OfType<TextBlock>(),text=>text.Text.Contains("Последний вход: v8-ci"));
                Assert.Equal(new[]{"registry2.kpkrs.ru"},requests);
            });
        }
        finally {if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    [Fact]
    public async Task LocalCatalogUsesCallbacksAndHasNoServerWording()
    {
        await Sta.RunAsync(async()=>
        {
            var logins=0;
            var view=new RegistryPullView("registry.example","registry.example/project:one",default,_=>Task.CompletedTask,()=>Task.CompletedTask,
                (_,_)=>Task.FromResult<IReadOnlyList<string>>(["project"]),(_,_,_)=>Task.FromResult<IReadOnlyList<string>>(["one","two"]),
                (_,_,_,_)=>{logins++;return Task.CompletedTask;});
            await view.InitializeAsync();
            Assert.Equal("project",Assert.Single(view.Repository.ItemsSource.Cast<string>()));
            Assert.Equal(new[]{"one","two"},view.TagSelector.ItemsSource.Cast<string>());
            await view.LoginAsync();Assert.Equal(1,logins);
            Assert.DoesNotContain(Walk(view).OfType<TextBlock>(),item=>item.Text.Contains("на сервере"));
        });
    }
    [Fact]
    public async Task LoginLoadsCatalogAndSelectingAnImageLoadsItsTags()
    {
        await Sta.RunAsync(async()=>
        {
            var ssh=new RegistrySsh();string? pulled=null;
            var view=new RegistryPullView(ssh,new ServerProfile {Registry="registry.example",WorkingImage="registry.example/one:latest"},default,
                reference=>{pulled=reference;return Task.CompletedTask;},()=>Task.CompletedTask);
            var window=Window(view);
            try
            {
                window.Show();await view.InitializeAsync();await Pump();
                Assert.Contains("вход",view.Status.Text);
                Assert.True(view.Username.IsVisible);Assert.True(view.Password.IsVisible);
                view.Username.Text="user";view.Password.Password="private-canary";
                await view.LoginAsync();Assert.Equal("",view.Password.Password);
                Assert.False(Assert.Single(Walk(view).OfType<Expander>()).IsExpanded);
                Assert.Equal(new[]{"one","two"},view.Repository.ItemsSource.Cast<string>());
                Assert.Contains("latest",view.TagSelector.ItemsSource.Cast<string>());
                view.Repository.SelectedItem="two";await Pump();
                Assert.Equal("two",view.Repository.Text);
                Assert.Equal(new[]{"v2","v3"},view.TagSelector.ItemsSource.Cast<string>());
                view.Pull.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Pump();
                Assert.Equal("registry.example/two:v2",pulled);
                Assert.DoesNotContain(ssh.Commands,text=>text.Contains("private-canary",StringComparison.Ordinal));
                Assert.Equal("private-canary\n",ssh.LoginInput);
            }
            finally {window.Close();}
        });
    }

    [Fact]
    public async Task DeniedCatalogStillAllowsManualRepositoryAndTagSelection()
    {
        await Sta.RunAsync(async()=>
        {
            var ssh=new RegistrySsh {LoggedIn=true,DenyCatalog=true};string? pulled=null;
            var view=new RegistryPullView(ssh,new ServerProfile {Registry="registry.example"},default,
                reference=>{pulled=reference;return Task.CompletedTask;},()=>Task.CompletedTask);
            var window=Window(view);
            try
            {
                window.Show();await view.InitializeAsync();
                view.Repository.Text="manual/project";await view.LoadTagsAsync();
                Assert.NotEmpty(view.TagSelector.ItemsSource.Cast<string>());
                var panel=Assert.IsType<StackPanel>(view.Content);
                var signIn=Assert.Single(panel.Children.OfType<Expander>());
                Assert.False(signIn.IsExpanded);
                Assert.Equal("Войти в registry",signIn.Header);
                Assert.Contains(panel.Children.OfType<TextBlock>(),text=>text.Text.Contains("Теги доступны"));
                Assert.DoesNotContain("выполните вход",view.Status.Text);
                view.TagSelector.Text="custom";await view.LoadTagsAsync();Assert.Equal("custom",view.TagSelector.Text);
                view.Pull.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Pump();
                Assert.Equal("registry.example/manual/project:custom",pulled);
                var buttons=Walk(view).OfType<Button>().Select(button=>button.Content?.ToString()).ToArray();
                Assert.DoesNotContain("Обновить каталог",buttons);Assert.DoesNotContain("Получить теги",buttons);
            }
            finally {window.Close();}
        });
    }

    [Fact]
    public async Task AccessibleTagsClearThePreviousRepositoryLoginError()
    {
        await Sta.RunAsync(async()=>
        {
            var view=new RegistryPullView("registry.example",null,default,_=>Task.CompletedTask,()=>Task.CompletedTask,
                (_,_)=>Task.FromResult<IReadOnlyList<string>>(["private","public"]),
                (_,repo,_)=>repo=="private"
                    ? Task.FromException<IReadOnlyList<string>>(new ServerRegistryException("Forbidden",403))
                    : Task.FromResult<IReadOnlyList<string>>(["latest"]),
                (_,_,_,_)=>Task.CompletedTask);
            await view.InitializeAsync();
            view.Repository.Text="private";
            await view.LoadTagsAsync();
            Assert.Contains("выполните вход",view.Status.Text);
            view.Repository.Text="public";
            await view.LoadTagsAsync();
            Assert.DoesNotContain("выполните вход",view.Status.Text);
            var panel=Assert.IsType<StackPanel>(view.Content);
            Assert.False(Assert.Single(panel.Children.OfType<Expander>()).IsExpanded);
        });
    }

    [Fact]
    public async Task NewServerDoesNotMakeRegistryRequestsUntilAddressIsEntered()
    {
        await Sta.RunAsync(async()=>
        {
            var ssh=new RegistrySsh();
            var view=new RegistryPullView(ssh,new ServerProfile(),default,_=>Task.CompletedTask,()=>Task.CompletedTask);
            await view.InitializeAsync();Assert.Empty(ssh.Commands);Assert.Equal("",view.Address.Text);
        });
    }

    [Fact]
    public async Task BackShowsConnectionFailureWithoutEscapingTheClickHandler()
    {
        await Sta.RunAsync(async()=>
        {
            var view=new RegistryPullView(new RegistrySsh(),new ServerProfile(),default,_=>Task.CompletedTask,
                ()=>Task.FromException(new IOException("Сервер недоступен")));
            var window=Window(view);
            try
            {
                window.Show();await Pump();
                Walk(view).OfType<Button>().Single(button=>Equals(button.Content,"Назад")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Pump();Assert.Equal("Сервер недоступен",view.Status.Text);
            }
            finally {window.Close();}
        });
    }

    [Fact]
    public async Task WorkingReferenceWithPortTagAndDigestKeepsItsRepositoryAndExactDigest()
    {
        await Sta.RunAsync(()=>
        {
            var digest="sha256:"+new string('a',64);
            var view=new RegistryPullView(new RegistrySsh(),new ServerProfile
                {Registry="registry.example:5443",WorkingImage="registry.example:5443/team/image:tag@"+digest},default,_=>Task.CompletedTask,()=>Task.CompletedTask);
            Assert.Equal("team/image",view.Repository.Text);Assert.Equal(digest,view.TagSelector.Text);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task AnonymousResponseCannotReplaceTheCatalogLoadedAfterLogin()
    {
        await Sta.RunAsync(async()=>
        {
            var delayed=new TaskCompletionSource<ServerCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ssh=new RegistrySsh {CatalogDelay=delayed};
            var view=new RegistryPullView(ssh,new ServerProfile {Registry="registry.example"},default,_=>Task.CompletedTask,()=>Task.CompletedTask);
            var first=view.InitializeAsync();ssh.CatalogDelay=null;
            view.Username.Text="user";view.Password.Password="private-canary";await view.LoginAsync();
            delayed.SetResult(new(0,"[\"anonymous\"]",""));await first;
            Assert.Equal(new[]{"one","two"},view.Repository.ItemsSource.Cast<string>());
        });
    }

    [Fact]
    public async Task PreviousRepositoryTagsCannotReplaceTheNewSelection()
    {
        await Sta.RunAsync(async()=>
        {
            var delayed=new TaskCompletionSource<ServerCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ssh=new RegistrySsh {LoggedIn=true,TagDelay=delayed};
            var view=new RegistryPullView(ssh,new ServerProfile {Registry="registry.example",WorkingImage="registry.example/one:latest"},default,_=>Task.CompletedTask,()=>Task.CompletedTask);
            var first=view.InitializeAsync();view.Repository.Text="two";await view.LoadTagsAsync();
            delayed.SetResult(new(0,"[\"old-tag\"]",""));await first;
            Assert.Equal(new[]{"v2","v3"},view.TagSelector.ItemsSource.Cast<string>());
            Assert.Equal("v2",view.TagSelector.Text);
        });
    }

    private static Window Window(FrameworkElement view)
    {
        var window=new Window {Content=view,Width=900,Height=700,ShowInTaskbar=false,Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual};
        window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
        window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
        return window;
    }
    private static async Task Pump(){await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);}
    private static IEnumerable<DependencyObject> Walk(DependencyObject parent)
    {
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child=VisualTreeHelper.GetChild(parent,i);yield return child;
            foreach(var nested in Walk(child))yield return nested;
        }
    }
    private sealed class RegistrySsh : IServerSsh
    {
        internal bool LoggedIn,DenyCatalog;internal string? LoginInput;
        internal TaskCompletionSource<ServerCommandResult>? CatalogDelay,TagDelay;
        internal readonly List<string> Commands=[];
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            Commands.Add(command);
            if(command.Contains(" login ",StringComparison.Ordinal)){LoggedIn=true;LoginInput=standardInput;return Task.FromResult(new ServerCommandResult(0,"",""));}
            if(command.Contains("_catalog",StringComparison.Ordinal) && CatalogDelay is not null)return CatalogDelay.Task;
            if(command.Contains("/one/tags/",StringComparison.Ordinal) && TagDelay is not null)return TagDelay.Task;
            if(!LoggedIn)return Task.FromResult(new ServerCommandResult(1,"","registry-http:401"));
            if(command.Contains("_catalog",StringComparison.Ordinal))return Task.FromResult(DenyCatalog?new ServerCommandResult(1,"","registry-http:403"):new(0,"[\"one\",\"two\"]",""));
            return Task.FromResult(new ServerCommandResult(0,command.Contains("/two/",StringComparison.Ordinal)?"[\"v2\",\"v3\"]":"[\"latest\",\"v1\"]",""));
        }
        public Task UploadAsync(Stream source,string path,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string path,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
