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

public sealed class RemoteRunPollingTests
{
    [Fact]
    public async Task PollPreservesLaunchButtonAndRejectsResponseAfterUserOperation()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            await Sta.RunAsync(async()=>
            {
                var shell=new ShellViewModel(environmentRoot:root);
                var profile=new ServerProfile { Host="example.test",CiProvider="GitLab",ProjectUrl="https://example.test/team/project" };
                var workspace=new RemoteWorkspace(profile,new RemoteSnapshotTests.Fixture(),default);
                shell.OpenRemoteSection(workspace,0);
                var view=new RemoteRunsView {DataContext=shell};
                var flags=BindingFlags.NonPublic|BindingFlags.Instance;
                void Set(string name,object? value)=>typeof(RemoteRunsView).GetField(name,flags)!.SetValue(view,value);
                Set("working",true);
                using var handler=new DelayedHandler();
                using var client=new CiProviderClient(handler);
                Set("client",client);
                var window=new Window {Content=view,ShowInTaskbar=false,Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual};
                window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
                window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
                try
                {
                    window.Show();
                    Set("workspace",workspace);
                    Set("project",CiProjectLink.Resolve(profile.ProjectUrl,CiProvider.GitLab).Verify("1","main","token"));
                    Set("token","token");
                    var refs=Assert.IsType<ComboBox>(view.FindName("References"));
                    refs.ItemsSource=new[]{new CiRef("main",false)}; refs.SelectedIndex=0;
                    var launch=Assert.IsType<Button>(view.FindName("LaunchButton")); launch.IsEnabled=true;
                    Set("working",false);
                    var observe=typeof(RemoteRunsView).GetMethod("ObserveAsync",flags)!;
                    var pending=(Task)observe.Invoke(view,[false])!;
                    await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(launch.IsEnabled);
                    await (Task)observe.Invoke(view,[false])!;
                    Assert.Equal(1,handler.Calls);
                    Set("working",true);
                    var generation=typeof(RemoteRunsView).GetField("observationVersion",flags)!;
                    generation.SetValue(view,(long)generation.GetValue(view)!+1);
                    launch.IsEnabled=false;
                    var status=Assert.IsType<TextBlock>(view.FindName("Status")); status.Text="Пользовательская операция";
                    handler.Complete.SetResult(new HttpResponseMessage(HttpStatusCode.OK) {Content=new StringContent("[]")});
                    await pending;
                    Assert.False(launch.IsEnabled);
                    Assert.Equal("Пользовательская операция",status.Text);
                }
                finally { handler.Complete.TrySetCanceled(); window.Close(); shell.DisposeOperations(); }
            });
        }
        finally { Directory.Delete(root,true); }
    }

    private sealed class DelayedHandler : HttpMessageHandler
    {
        internal int Calls;
        internal readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<HttpResponseMessage> Complete=new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        { Calls++; Entered.TrySetResult(); return Complete.Task; }
    }
}
