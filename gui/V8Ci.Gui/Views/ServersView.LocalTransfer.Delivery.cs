using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private async Task<RemoteImageBuildState> WithLocalTransferReservationAsync(ServerProfile profile,LocalProjectKey key,
        LocalServerImageCheckpoint checkpoint,Func<OperationSnapshot,Task<RemoteImageBuildState>> action,CancellationToken ct)
    {
        var artifact=checkpoint.Artifact!;
        // Cross-GUI ownership, also between Docker child processes; released by the OS on a crash.
        await using var lease=AcquireTransferLease(checkpoint.DeliveryId);
        var registry=Shell.Operations;
        registry.Refresh();
        var staleId=store.Load(key).Single(item=>item.Id==profile.Id).LocalImageDelivery?.LocalReservationId;
        if(staleId is {} previousId && registry.Active.FirstOrDefault(item=>item.Id==previousId) is {} previous)
        {
            if(previous.ProcessId is not null && await OperationRecovery.InspectAsync(previous)!=ProcessObservation.Exited)
                throw new IOException("Предыдущая команда Docker ещё не завершена. Повторите проверку позже.");
            // The exclusive delivery lease proves no other GUI is between its local child processes.
            registry.SetRecovered(previous with{State=OperationState.Failed});
            if(previous.ComponentBuild is {} old && Directory.Exists(old.WorkspaceDirectory))
                await BuildContext.ClearPreparedAsync(old.WorkspaceDirectory,registry.GetLockedPaths(),ct);
        }
        var source=LocalOwnerForArtifact(artifact,key,checkpoint.RepositoryPath);
        return await ReserveAndSend();

        async Task<RemoteImageBuildState> ReserveAndSend()
        {
            var tag=(artifact.Inputs.TargetRepository??ServerImageTarget.QualifiedRepository(profile))+":"+checkpoint.DeliveryId.ToString("N");
            var owner=new OperationSnapshot(source.Id,source.Project,OperationKind.DockerBuild,source.Executable,[],source.WorkingDirectory,
                source.Environment,[],[],dockerEndpoint:artifact.Desktop.Identity.Endpoint,dockerContext:artifact.Desktop.Identity.Context,
                resourceKeys:new[]{tag,artifact.Image.Reference,artifact.Image.Id}.Select(value=>DockerResourceIdentity.Key(artifact.Desktop.Identity.Endpoint,value)).ToArray());
            UpdateTransfer(profile,key,checkpoint.DeliveryId,current=>current with
                {LocalImageDelivery=current.LocalImageDelivery! with{LocalReservationId=owner.Id,Stage="transfer"}});
            await registry.ReserveAsync(owner,ct);
            Shell.LocalImageOperations.Add(owner.Id);
            try
            {
            var workspace=ComponentImageRecipe.CreateWorkspace();
            var component=new ComponentBuildCheckpoint(workspace,tag,artifact.Image.Reference,artifact.Image.Id,artifact.Image.Id,ComponentBuildPhase.Checking,[])
                {ContextFingerprint=artifact.Desktop.Identity.Fingerprint};
            registry.RecordComponentCheckpoint(owner.Id,component);
            var uncertain=false;
            try
            {
                var client=new DockerClient(DockerExecutable(),owner);
                if((await client.InspectAsync(artifact.Desktop.Identity.Context,artifact.Image.Reference,ct)).Id!=artifact.Image.Id)
                    throw new IOException("Локальный итоговый тег изменился после сборки.");
                return await action(owner);
            }
            finally
            {
                using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    var desktop=await new LocalDesktop(DockerExecutable(),registry).ProbeAsync(owner,cleanup.Token);
                    if(desktop.Identity!=artifact.Desktop.Identity||desktop.EngineId!=artifact.Desktop.EngineId)throw new IOException("Docker изменился.");
                    var client=new DockerClient(DockerExecutable(),owner);
                    if((await client.FindTagAsync(desktop.Identity.Context,tag,cleanup.Token)) is {} temporary)
                    {
                        if(temporary.Id!=artifact.Image.Id)throw new IOException("Временный тег изменился.");
                        await LocalDockerCommand.RunAsync(DockerExecutable(),registry,owner,desktop,["image","rm","--no-prune",tag],cleanup.Token);
                    }
                }
                catch(Exception error) when(TransferError(error)){uncertain=true;}
                registry.RecordDockerImage(owner.Id,artifact.Image);
                registry.RecordComponentCheckpoint(owner.Id,component with{Phase=ComponentBuildPhase.Promoted});
                registry.FinishComponentOperation(owner.Id,uncertain?1:0,uncertain);
                if(!uncertain)await BuildContext.ClearPreparedAsync(workspace,registry.GetLockedPaths(),CancellationToken.None);
                if(uncertain)throw new IOException("Очистка локального временного тега не подтверждена. Повторите проверку доставки.");
            }
            }
            finally{Shell.LocalImageOperations.Remove(owner.Id);}
        }
    }

    private async Task<RemoteImageBuildState> FinalizeTransferredImageAsync(ServerProfile profile,IServerSsh transport,LocalProjectKey key,
        LocalServerImageCheckpoint checkpoint,RemoteImageBuildState before,CancellationToken ct)
    {
        profile=UpdateTransfer(profile,key,checkpoint.DeliveryId,current=>current);
        ServerProfile Update(Func<ServerProfile,ServerProfile> change)=>profile=UpdateTransfer(profile,key,checkpoint.DeliveryId,change);
        var composition=checkpoint.Artifact!.Inputs;
        var finalizer=new ServerImageBuild(transport,profile);
        var plan=finalizer.Preview(checkpoint.DeliveryId,composition);
        var result=before;
        if(string.IsNullOrWhiteSpace(profile.CiProvider)&&ServerRunImages.Direct(profile,key) is {} active &&
            DockerResourceIdentity.Key("server",active.Reference)==DockerResourceIdentity.Key("server",plan.Reference)&&active.Id!=before.ImageId)
            throw new IOException("Итоговый тег выбран для прямого запуска другого образа. Сначала выберите другой образ для запуска либо измените итоговый тег; прежняя привязка сохранена.");
        if(profile.PendingMaintenance is {} maintenance)
        {
            await finalizer.RestoreInterruptedImportTargetAsync(checkpoint,before,ct);
            var(project,token)=await OpenProviderAsync(provider,profile,ct);
            async Task Verify(CancellationToken cancel)
            {
                await finalizer.RequireFinalizationIdleAsync(checkpoint.DeliveryId,cancel);
                if(profile.PendingImageChange is null)
                {
                    await VerifyUnchangedWorkingImageAsync(provider,project,token,profile.WorkingImage,cancel);
                    return;
                }
                var variable=await provider.ReadImageVariableAsync(project,token,"*",cancel);
                if(variable.Value!=profile.WorkingImage)throw new IOException("Рабочий образ GitLab изменился. Нужна сверка обслуживания.");
                var actual=(await Registry(profile,transport).ListImagesAsync(cancel)).SingleOrDefault(image=>SameImageTag(image.Reference,variable.Value))
                    ??throw new IOException("Рабочий образ отсутствует на сервере.");
                if(profile.PendingImageChange is {} pending &&
                    !(actual.Id==pending.PreviousId&&DigestFor(actual)==pending.PreviousDigest ||
                      actual.Id==pending.NextId&&(pending.NextDigest.Length==0||DigestFor(actual)==pending.NextDigest)))
                    throw new IOException("Рабочий образ не соответствует незавершённой замене.");
                var registryReference=DockerResourceIdentity.NormalizeReference(actual.Reference);
                if(await new ServerRegistry(transport,null,registryReference,profile.DockerConfigPath).GetManifestDigestAsync(registryReference,cancel)!=DigestFor(actual))
                    throw new IOException("Digest рабочего образа не подтверждён.");
            }
            await new GitLabMaintenance(provider,project,token,transport,MaintenanceLock(profile)).RecoverAsync(maintenance,Verify,ct);
            Update(current=>current with{PendingMaintenance=null});
        }
        (_,result)=await FinalizeImageCandidateAsync(profile,transport,composition,before,Update,ct);
        if(!result.Verified||result.Reference!=plan.Reference)
            throw new IOException("Итоговый образ не подтверждён. Прежний тег восстановлен либо требуется проверка.");
        return result;
    }
}
