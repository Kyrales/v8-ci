using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Docker;

internal static class LocalBuildStorage
{
    internal static long InputBytes(RemoteImageInputs inputs) => new[]{inputs.Base,inputs.Platform,inputs.Edt}.OfType<RemoteImageInput>()
        .Aggregate(0L,(sum,input)=>checked(sum+new FileInfo(input.LocalPath).Length));

    internal static long AvailableFromDf(string output)
    {
        var fields=(output.Split('\n',StringSplitOptions.RemoveEmptyEntries).LastOrDefault()??"").Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        if(fields.Length<4||!long.TryParse(fields[3],out var blocks)||blocks<0||blocks>long.MaxValue/1024)throw new IOException("Docker не вернул свободное место файловой системы.");
        return checked(blocks*1024);
    }

    internal static void RequireHostSpace(string path,long required)
    {
        var drive=new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!);
        if(drive.AvailableFreeSpace<required)throw new IOException($"Недостаточно места на ПК: {drive.Name}, нужно ориентировочно {required/(double)(1L<<30):F1} ГиБ.");
    }

    internal static void RequireContextSpace(RemoteImageInputs inputs)
        =>RequireHostSpace(V8Ci.Gui.Storage.UserStorage.TemporaryRoot,checked(InputBytes(inputs)*2+(512L<<20)));

    internal static async Task RequireDockerSpaceAsync(string executable,OperationRegistry registry,OperationSnapshot owner,
        LocalDesktopInfo desktop,RemoteImageInputs inputs,Action<ComponentBuildCheckpoint> save,ComponentBuildCheckpoint checkpoint,
        CancellationToken ct,IReadOnlyDictionary<string,string>? probeEnvironment=null)
    {
        var required=checked(InputBytes(inputs)*4+(2L<<30));
        // The host disk backing a growing VM may fill before the VM's virtual filesystem does.
        var backing=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Docker");
        var settings=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Docker","settings-store.json");
        if(File.Exists(settings))
        {
            using var document=JsonDocument.Parse(await File.ReadAllTextAsync(settings,ct));
            foreach(var setting in new[]{"CustomWslDistroDir","DataFolder","DiskImageLocation"})
                if(document.RootElement.TryGetProperty(setting,out var value)&&value.ValueKind==JsonValueKind.String&&
                    value.GetString() is {Length:>0} configured&&Path.IsPathFullyQualified(configured))
                {backing=configured;break;}
        }
        RequireHostSpace(backing,required);
        // Use the actual pinned build base, never a new helper image. This works with WSL and Hyper-V.
        var client=new DockerClient(executable,owner,probeEnvironment);
        try{await client.InspectAsync(desktop.Identity.Context,DockerBuildSettings.DefaultBaseImage,ct);}
        catch(IOException)
        {await LocalDockerCommand.RunAsync(executable,registry,owner,desktop,["image","pull",DockerBuildSettings.DefaultBaseImage],ct,probeEnvironment);}
        var name="v8-ci-component-"+owner.Id.ToString("N")+"-"+Guid.NewGuid().ToString("N")[..8];
        var lines=new List<string>();
        save(checkpoint with{Phase=ComponentBuildPhase.Checking,RuntimeContainerName=name});
        try
        {
            await LocalDockerCommand.RunAsync(executable,registry,owner,desktop,
                ["run","--rm","--pull=never","--name",name,"--network","none","--read-only","--cap-drop","ALL",
                 "--security-opt","no-new-privileges","--entrypoint","/bin/df",DockerBuildSettings.DefaultBaseImage,"-Pk","/"],
                ct,probeEnvironment,line=>{if(line.Stream==CliOutputStream.StandardOutput&&lines.Count<8)lines.Add(line.Text);},TimeSpan.FromMinutes(2));
        }
        catch(LocalDockerCommandException error)when(!error.Uncertain)
        {save(checkpoint with{Phase=ComponentBuildPhase.Preparing,RuntimeContainerName=null});throw;}
        save(checkpoint with{Phase=ComponentBuildPhase.Preparing,RuntimeContainerName=null});
        if(AvailableFromDf(string.Join('\n',lines))<required)
            throw new IOException($"Недостаточно места внутри Docker на ПК: нужно ориентировочно {required/(double)(1L<<30):F1} ГиБ.");
    }
}
