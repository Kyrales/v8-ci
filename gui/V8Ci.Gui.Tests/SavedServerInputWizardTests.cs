using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;
namespace V8Ci.Gui.Tests;
public sealed class SavedServerInputWizardTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false,true)]
    public async Task WizardReloadsSavedServerInputsInsteadOfCapturedCardProfile(bool invalidScope,bool invalidBaseName=false)
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            await Sta.RunAsync(async()=>
            {
                var project=Path.Combine(root,"project");Directory.CreateDirectory(project);
                var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"environment"));
                Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(project),default));
                try
                {
                    var stale=ServerProjectProfiles.ForProject(new ServerProfile{Name="test",Host="test",ServerWithoutInternet=true},LocalProjectKey.From(shell.Documents!)) with{ImageRepository="project"};
                    var original=new RemoteImageInputs{Base=new("C:/base.dt"),Platform=new("C:/platform.zip"),Edt=new("C:/edt.tar.gz"),PlatformVersion="8.5.1.1621",EdtVersion="2026.2.2"};
                    var layout=new ServerImageBuild(new NoSsh(),stale).Preview(Guid.NewGuid(),original);
                    var saved=layout.Promote(original);
                    if(invalidScope)saved=saved with{Platform=saved.Platform with{StorageScope="wrong-owner"}};
                    if(invalidBaseName)saved=saved with{BaseName="../invalid.dt"};
                    var store=new ServerProfileStore(Path.Combine(root,"servers"));store.Save([stale with{ImageInputs=saved}]);
                    var view=new ServersView{DataContext=shell};
                    typeof(ServersView).GetField("store",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(view,store);
                    var registryLookup = new TaskCompletionSource<ServerCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var opening = (Task)typeof(ServersView).GetMethod("ShowImageBuild",BindingFlags.Instance|BindingFlags.NonPublic)!
                        .Invoke(view, [stale, new NoSsh(registryLookup.Task), CancellationToken.None])!;
                    var panel=(StackPanel)view.FindName("ContentPanel");
                    try
                    {
                        Assert.True(Assert.Single(Walk(panel).OfType<ProgressBar>()).IsIndeterminate);
                        Assert.Empty(Walk(panel).OfType<ImageCompositionView>());
                    }
                    finally
                    {
                        registryLookup.SetResult(new ServerCommandResult(0, "/home/test/.docker\n", ""));
                        await opening;
                    }
                    Assert.Empty(Walk(panel).OfType<ProgressBar>());
                    var localBuild = Walk(panel).OfType<CheckBox>().Single(value => Equals(value.Content, "Собирать образ на текущем ПК"));
                    Assert.False(localBuild.IsChecked);
                    var text=string.Join("\n",Walk(panel).OfType<TextBlock>().Select(value=>new System.Windows.Documents.TextRange(value.ContentStart,value.ContentEnd).Text));
                    if(invalidScope||invalidBaseName)
                    {
                        Assert.Contains(invalidScope?"Сохранённый вход не принадлежит":"Укажите имя файла",text);
                        Assert.DoesNotContain(": укажите версии",text);
                        Assert.False(Walk(panel).OfType<Button>().Single(value=>Equals(value.Content,"Проверить состав")).IsEnabled);
                    }
                    else
                    {
                        Assert.Contains(saved.Platform.ExistingServerPath!,text);Assert.Contains(saved.Edt!.ExistingServerPath!,text);
                        Assert.Contains("8.5.1.1621_2026.2.2_dt",text);
                        Assert.True(Walk(panel).OfType<Button>().Single(value=>Equals(value.Content,"Проверить состав")).IsEnabled);
                    }
                }
                finally{shell.DisposeOperations();}
            });
        }
        finally{Directory.Delete(root,true);}
    }
    private static IEnumerable<DependencyObject> Walk(DependencyObject value)
    {
        yield return value;
        foreach(var child in LogicalTreeHelper.GetChildren(value).OfType<DependencyObject>())foreach(var item in Walk(child))yield return item;
    }
    private sealed class NoSsh(Task<ServerCommandResult>? registryLookup = null):IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            if(command.StartsWith("# v8-ci-storage-locks",StringComparison.Ordinal))return Task.FromResult(new ServerCommandResult(0,"",""));
            if(command.Contains("\nprint(json.dumps(read_entries()))",StringComparison.Ordinal))return Task.FromResult(new ServerCommandResult(0,"[]",""));
            // Defer migration, preserving the saved project inputs exercised by this test.
            if(command.Contains("'publish'",StringComparison.Ordinal))return Task.FromResult(new ServerCommandResult(75,"",""));
            if(command.StartsWith("python3 -c 'import os;",StringComparison.Ordinal))
                return registryLookup ?? Task.FromResult(new ServerCommandResult(0,"/home/test/.docker\n",""));
            throw new InvalidOperationException("No SSH expected");
        }
        public Task UploadAsync(Stream source,string path,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string path,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}

