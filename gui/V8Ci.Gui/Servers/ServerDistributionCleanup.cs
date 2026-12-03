using System.IO;
using System.Text.Json;

namespace V8Ci.Gui.Servers;

internal static class ServerDistributionCleanup
{
    // The caller holds the endpoint input lease and the verified image's tag lease.
    internal static async Task<ServerProfile> RunAsync(IServerSsh ssh,ServerProfileStore store,ServerProfile connected,
        string reference,string imageId,CancellationToken ct)
    {
        var root=store.Load().Single(item=>item.Id==connected.Id);
        if(root.Host!=connected.Host||root.Port!=connected.Port||root.HostKeyFingerprint!=connected.HostKeyFingerprint||
            root.Username!=connected.Username||root.DockerConfigPath!=connected.DockerConfigPath)
            throw new IOException("Подключение к серверу изменилось во время очистки.");
        var configurations=new List<ServerProfile>{root with{ProjectBindings=[]}};
        foreach(var pair in root.ProjectBindings)
        {
            var key=JsonSerializer.Deserialize<string[]>(pair.Key)??throw new IOException("Некорректная привязка проекта сервера.");
            if(key.Length!=2)throw new IOException("Некорректная привязка проекта сервера.");
            configurations.Add(ServerProjectProfiles.ForProject(root,new(key[0],key[1])));
        }
        // A retained checkpoint may describe a completed operation. A live or uncertain one delays the server sweep.
        foreach(var configuration in configurations)
        {
            if(configuration.PendingMaintenance is not null||configuration.PendingImageChange is not null)return root;
            if((configuration.ImageOperationId??configuration.LocalImageDelivery?.DeliveryId) is {} operation)
            {
                var builder=new ServerImageBuild(ssh,configuration);
                var result=await builder.GetStatusAsync(operation,ct);
                if(result?.Status is not ("succeeded" or "failed" or "ready"))return root;
                try { await builder.RequireFinalizationIdleAsync(operation,ct); }
                catch(IOException) { return root; }
            }
        }
        configurations=[..configurations.SelectMany(configuration=>new[]{configuration}
            .Concat(configuration.DistributionCleanupInputs.Select(inputs=>configuration with{ImageInputs=inputs})))];
        var service=new ServerImageBuild(ssh,root);
        await service.CleanUnusedUploadsAsync(ct,reference,imageId);
        if(!root.DoNotStoreDistributions)return root;
        foreach(var configuration in configurations)
        {
            if(configuration.ImageInputs is not {} inputs)continue;
            var isolated=configuration with{ProjectBindings=[],LegacyProfile=null,PendingImageInputs=null,LocalImageDelivery=null};
            var remaining=await new ServerImageBuild(ssh,isolated).RemoveStoredDistributionsAsync(inputs,reference,imageId,ct);
            var removed=new HashSet<string>(StringComparer.Ordinal);
            if(inputs.Platform.ExistingServerPath is {} platform&&remaining.Platform.ExistingServerPath is null)removed.Add(platform);
            if(inputs.Edt?.ExistingServerPath is {} edt&&remaining.Edt?.ExistingServerPath is null)removed.Add(edt);
            if(inputs.RunnerServerPath is {} runner&&remaining.RunnerServerPath is null)removed.Add(runner);
            if(removed.Count>0)root=store.ClearRemovedDistributionPaths(connected,removed);
        }
        return root;
    }
}
