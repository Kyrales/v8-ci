using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ProviderHistoryRefreshTests
{
    private const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    private static void Set(RemoteRunsView view,string name,object value)=>typeof(RemoteRunsView).GetField(name,Private)!.SetValue(view,value);
    private static Task Observe(RemoteRunsView view)=>(Task)typeof(RemoteRunsView).GetMethod("ObserveAsync",Private)!.Invoke(view,[false])!;
    private static (RemoteRunsView View,ShellViewModel Shell,RemoteWorkspace Workspace,SlowSsh Ssh,CiPipeline[] Rows) Create()
    {
        var ssh=new SlowSsh();
        var connected=new RemoteWorkspace(new ServerProfile {CiProvider="GitLab",ProjectUrl="https://gitlab.example/team/project",StateRoot="/srv/results"},ssh,default);
        var shell=new ShellViewModel();shell.SetConnectedWorkspace(connected);
        var view=new RemoteRunsView {HistoryMode=true,DataContext=shell};
        Set(view,"workspace",connected);
        Set(view,"source",new RemoteRunSource(ssh,"/srv/results","https://gitlab.example/team/project","gitlab"));
        var rows=new[]{new CiPipeline("54","54","1","develop","success",null,null,null),new CiPipeline("55","55","1","other","success",null,null,null)};
        Set(view,"historyRows",rows);
        var list=(ListBox)view.FindName("ProviderHistory");list.ItemsSource=rows;list.SelectedItem=rows[0];
        return(view,shell,connected,ssh,rows);
    }

    [Fact]
    public async Task SearchKeepingSelectionDoesNotRepeatSshMetadataRead()
    {
        await Sta.RunAsync(async()=>
        {
            var (view,_,_,ssh,_)=Create();
            try
            {
                Assert.Single(ssh.Tokens);
                ((TextBox)view.FindName("ProviderHistorySearch")).Text="de";
                ((TextBox)view.FindName("ProviderHistorySearch")).Text="dev";
                Assert.Single(ssh.Tokens);
            }
            finally {ssh.Complete();await Task.Yield();}
        });
    }

    [Theory]
    [InlineData("selection")]
    [InlineData("workspace")]
    [InlineData("unload")]
    [InlineData("empty-filter")]
    public async Task ObsoleteHistoryReadIsCanceled(string change)
    {
        await Sta.RunAsync(async()=>
        {
            var (view,shell,_,ssh,rows)=Create();
            try
            {
                var old=Assert.Single(ssh.Tokens);
                switch(change)
                {
                    case "selection": ((ListBox)view.FindName("ProviderHistory")).SelectedItem=rows[1];break;
                    case "workspace": shell.SetConnectedWorkspace(new(new ServerProfile(),ssh,default));break;
                    case "unload": view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));break;
                    case "empty-filter": ((TextBox)view.FindName("ProviderHistorySearch")).Text="missing";break;
                }
                Assert.True(old.IsCancellationRequested,"The superseded SSH read must receive cancellation.");
            }
            finally {ssh.Complete();await Task.Yield();}
        });
    }

    [Fact]
    public async Task SlowHistoryMetadataDoesNotBlockNextProviderPoll()
    {
        await Sta.RunAsync(async()=>
        {
            var (view,_,_,ssh,_)=Create();
            var handler=new ProviderHandler();using var client=new CiProviderClient(handler);
            Set(view,"client",client);
            Set(view,"project",CiProjectLink.Resolve("https://gitlab.example/team/project",CiProvider.GitLab).Verify("1","develop","test-token"));
            Set(view,"token","test-token");Set(view,"working",true);
            var window=new Window {Content=view,Width=1000,Height=650,ShowInTaskbar=false,Left=-20000,Top=-20000};
            window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
            window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
            Task? first=null;
            try
            {
                window.Show();
                await view.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Set(view,"working",false);
                first=Observe(view);
                await Observe(view);
                Assert.Equal(2,handler.Polls);
                Assert.Single(ssh.Tokens);
                Assert.Equal("failed",((CiPipeline)((ListBox)view.FindName("ProviderHistory")).SelectedItem).Status);
            }
            finally {ssh.Complete();if(first is not null)await first;window.Close();}
        });
    }

    private sealed class SlowSsh : IServerSsh
    {
        private readonly TaskCompletionSource<ServerCommandResult> completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<CancellationToken> Tokens {get;}=[];
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {Tokens.Add(ct);return completion.Task.WaitAsync(ct);}
        public void Complete()=>completion.TrySetResult(new(0,"",""));
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
    private sealed class ProviderHandler : HttpMessageHandler
    {
        public int Polls {get;private set;}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            Polls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {Content=new StringContent("[{\"project_id\":1,\"id\":54,\"ref\":\"develop\",\"status\":\""+(Polls==1?"success":"failed")+"\"}]")});
        }
    }
}



