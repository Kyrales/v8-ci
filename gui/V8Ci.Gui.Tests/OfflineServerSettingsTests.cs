using System.IO;
using System.Text.Json;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class OfflineServerSettingsTests
{
    [Fact]
    public void OldProfilesKeepOnlineMode()
    {
        var profile=JsonSerializer.Deserialize<ServerProfile>("{\"Name\":\"legacy\"}")!;
        Assert.False(profile.ServerWithoutInternet);
        Assert.Equal("",profile.ImageFilesDirectory);
    }

    [Fact]
    public void OfflineModeEnablesDirectoryAndRetainsItWhenDisabled()
    {
        Sta.Run(()=>
        {
            var control=new OfflineServerSettings(new(){ImageFilesDirectory=@"Z:\not-created\offline"});
            Assert.False(control.DirectoryRow.IsEnabled);
            Assert.True(control.DoNotStoreDistributions.IsEnabled);
            Assert.False(control.DoNotStoreSystemDistributions.IsEnabled);
            Assert.Same(control.DoNotStoreDistributions,control.Children[0]);
            Assert.Same(control.Mode.Parent,control.DoNotStoreSystemDistributions.Parent);
            Assert.Contains("/srv/v8-ci/inputs/software/system/",Assert.IsType<string>(control.DoNotStoreSystemDistributions.ToolTip));
            control.Mode.IsChecked=true;
            Assert.True(control.DirectoryRow.IsEnabled);
            Assert.True(control.DoNotStoreSystemDistributions.IsEnabled);
            control.DoNotStoreSystemDistributions.IsChecked=true;
            Assert.True(control.Apply(new()).DoNotStoreSystemDistributions);
            control.Mode.IsChecked=false;
            Assert.False(control.DoNotStoreSystemDistributions.IsEnabled);
            Assert.False(control.Apply(new()).DoNotStoreSystemDistributions);
            Assert.Equal(@"Z:\not-created\offline",control.Apply(new()).ImageFilesDirectory);
            Assert.False(control.Apply(new()).ServerWithoutInternet);
        });
    }

    [Fact]
    public void EachServerRetainsItsOwnDirectoryAndOperationSnapshot()
    {
        var directory=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store=new ServerProfileStore(directory);
            var first=new ServerProfile{Name="first",Host="first.test",ServerWithoutInternet=true,ImageFilesDirectory=@"C:\offline-one"};
            var second=new ServerProfile{Name="second",Host="second.test",ImageFilesDirectory=@"D:\offline-two"};
            store.Save([first,second]);
            Assert.Equal(JsonSerializer.Serialize(new[]{first,second}),JsonSerializer.Serialize(store.Load()));
            var snapshot=new RemoteImageInputs().WithServerPreparation(first);
            first=first with{ServerWithoutInternet=false,ImageFilesDirectory=@"E:\another"};
            Assert.True(snapshot.ServerWithoutInternet);
            Assert.Equal(@"C:\offline-one",snapshot.ImageFilesDirectory);
            var old=JsonSerializer.Deserialize<RemoteImageInputs>("{}")!;
            Assert.False(old.ServerWithoutInternet);
        }
        finally{Directory.Delete(directory,true);}
    }
}
