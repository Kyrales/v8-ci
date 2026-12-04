using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class LocalServerImageViewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingLocalSourceFailsWithoutDownloadingAndRejectsStalePreview(bool stale)
    {
        var root=Directory.CreateTempSubdirectory("local-transfer-view-").FullName;
        try
        {
            await Sta.RunAsync(async()=>
            {
                var project=Directory.CreateDirectory(Path.Combine(root,"project")).FullName;
                var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"environment"));
                Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(project),default));
                try
                {
                    var key=LocalProjectKey.From(shell.Documents!);
                    var store=new ServerProfileStore(Path.Combine(root,"servers"));
                    var profile=ServerProjectProfiles.ForProject(new(){Name="server",Host="server.test",Registry="local",ImageRepository="project"},key);
                    store.Save([profile]);
                    profile=store.Load(key).Single();
                    var transport=new WaitingSsh();
                    var service=new ServerImageBuild(transport,profile);
                    var inputs=new RemoteImageInputs {Base=new("C:/base.dt"),Platform=new("C:/platform.run"),TargetRepository="local/project"};
                    var plan=service.Describe(Guid.NewGuid(),inputs);
                    inputs=inputs with{Base=inputs.Base with{ExistingServerPath=plan.BasePath,StorageScope=plan.StorageScope}};
                    var view=new ServersView{DataContext=shell,
                        LocalTransferDesktopProbe=_=>Task.FromResult(new LocalDesktopInfo(new("desktop-linux","endpoint",new string('a',64)),"engine","version"))};
                    typeof(ServersView).GetField("store",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(view,store);
                    typeof(ServersView).GetField("selected",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(view,profile);
                    var preview=typeof(ServersView).GetMethod("ShowLocalTransferPreviewAsync",BindingFlags.Instance|BindingFlags.NonPublic)!;
                    var preparation=(Task)preview.Invoke(view,[profile,transport,inputs,new PasswordBox(),Array.Empty<UIElement>(),CancellationToken.None,(Func<bool>)(()=>!stale)])!;
                    if(stale)
                    {
                        await Assert.ThrowsAsync<IOException>(()=>preparation);
                        Assert.Null(store.Load(key).Single().LocalImageDelivery);
                        Assert.Empty(shell.LocalImageTransfers);
                        return;
                    }
                    await preparation;
                    var panel=(StackPanel)view.FindName("ContentPanel");
                    Walk(panel).OfType<Button>().Single(button=>Equals(button.Content,"Собрать на ПК и передать"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var session=Assert.Single(shell.LocalImageTransfers).Value;
                    await session.Observation!.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.NotNull(session.Result);
                    Assert.False(session.Result.Uncertain);
                    Assert.Contains("локальный путь",session.Result.Error);
                    Assert.Null(store.Load(key).Single().LocalImageDelivery);
                    Assert.False(Directory.Exists(Path.Combine(root,"cache")));
                }
                finally{shell.DisposeOperations();}
            });
        }
        finally{Directory.Delete(root,true);}
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject value)
    {
        yield return value;
        foreach(var child in LogicalTreeHelper.GetChildren(value).OfType<DependencyObject>())
            foreach(var item in Walk(child))yield return item;
    }
    private sealed class WaitingSsh:IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            if(command.Contains("v8-ci-transfer-engine"))return Task.FromResult(new ServerCommandResult(0,"{\"ID\":\"remote-engine\",\"OSType\":\"linux\",\"Architecture\":\"amd64\"}",""));
            return Task.FromResult(new ServerCommandResult(44,"",""));
        }
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct)
            =>throw new InvalidOperationException("Local builds must not download server inputs");
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct)=>throw new InvalidOperationException("No remote changes during preparation");
    }
}
