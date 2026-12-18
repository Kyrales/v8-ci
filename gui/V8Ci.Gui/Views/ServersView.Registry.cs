using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private async Task<RegistryPublicationResult> PublishLocalImageAsync(OperationSnapshot owner,LocalDesktopInfo desktop,
        RemoteImageInputs inputs,string reference,string imageId,Guid buildOperation,CancellationToken ct,ServerProfile? server=null)
    {
        var pushAttempted=false;
        try
        {
            var config=inputs.RegistryDockerConfigDirectory??throw new IOException("Повторите проверку registry.");
            if(config!=RegistryDockerConfig.ForDesktop(owner))
                throw new IOException("Каталог авторизации Docker изменился.");
            var current=await new LocalDesktop(DockerExecutable(),Shell.Operations).ProbeAsync(owner,ct);
            if(current.Identity!=desktop.Identity||current.EngineId!=desktop.EngineId)
                throw new IOException("Docker на ПК изменился после сборки.");
            var environment=owner.Environment.ToDictionary(pair=>pair.Key,pair=>pair.Value,StringComparer.OrdinalIgnoreCase);
            environment["DOCKER_CONFIG"]=config;
            owner=new OperationSnapshot(owner.Id,owner.Project,owner.Kind,owner.Executable,owner.Arguments,owner.WorkingDirectory,
                environment,owner.LockedPaths,owner.SensitiveValues,owner.FileHashes);
            using var operation=new DockerOperation(DockerExecutable(),Shell.Operations);
            if(server?.CiProvider=="GitLab")
                operation.Changed+=()=>
                {
                    if(operation.ActiveOperationId is not {} id)return;
                    var currentProfile=CurrentProfile(server);
                    if(currentProfile.PendingMaintenance is {} pending)
                        SaveProfile(currentProfile with{PendingMaintenance=pending with{LocalPublicationOperationId=id}});
                };
            pushAttempted=true;
            var result=await operation.PushAsync(owner,desktop.Identity.Context,reference,ct,imageId,buildOperation);
            if(!result.Succeeded)
                return new(result.Uncertain?RegistryPublicationStatus.Unconfirmed:RegistryPublicationStatus.Warning,
                    Warning:result.FailureMessage??"Не удалось отправить образ в registry. Собранный образ сохранён.");
            var digest=(await new DockerRuntime(DockerExecutable()).ProbeAsync(owner,
                ["--context",desktop.Identity.Context,"buildx","imagetools","inspect","--format","{{.Manifest.Digest}}",reference],ct)).Trim();
            if(!System.Text.RegularExpressions.Regex.IsMatch(digest,@"\Asha256:[a-f0-9]{64}\z")||digest!=result.PublishedDigest)
                return new(RegistryPublicationStatus.Unconfirmed);
            if(result.OperationId is {} id)Shell.Operations.RecordPublishedDigest(id,digest);
            return new(RegistryPublicationStatus.Published,digest);
        }
        catch(Exception error) when(TransferError(error))
        { return pushAttempted?new(RegistryPublicationStatus.Unconfirmed):
            new(RegistryPublicationStatus.Warning,Warning:"Отправка не запущена. Собранный образ сохранён."); }
    }

    private RegistryPublicationResult? ReadLocalPublication(Guid buildOperation,string reference)
    {
        Shell.Operations.Refresh();
        var record=Shell.Operations.Records.LastOrDefault(item=>item.Kind==OperationKind.DockerPush&&
            item.BuildOperationId==buildOperation&&item.DockerImageReference==reference);
        if(record is null)return null;
        if(record?.State==OperationState.Succeeded&&record.PublishedDigest is {} digest)
            return new(RegistryPublicationStatus.Published,digest);
        if(record?.State==OperationState.Failed)
            return new(RegistryPublicationStatus.Warning,Warning:"Не удалось отправить образ в registry. Собранный образ сохранён.");
        return new(RegistryPublicationStatus.Unconfirmed);
    }

    private async Task<RegistryPublicationResult> WithProtectedRegistryPushAsync(ServerProfile profile,IServerSsh transport,
        string reference,Func<CancellationToken,Task<RegistryPublicationResult>> publish,CancellationToken ct)
    {
        RegistryPublicationResult? result=null;
        try
        {
            if(profile.CiProvider!="GitLab")
            {
                ServerProjectProfiles.RequireUnsharedBuildTarget(CurrentProfile(profile),reference);
                return await publish(ct);
            }
            await WithCurrentImages(profile,transport,async current=>
            {
                if(current.CiProvider=="GitLab"&&SameImageTag(current.WorkingImage,reference))
                    throw new InvalidOperationException("Этот тег уже используется GitLab. Собранный образ сохранён.");
                ServerProjectProfiles.RequireUnsharedBuildTarget(current,reference);
                result=await publish(ct);
                if(result.Status==RegistryPublicationStatus.Unconfirmed)
                {
                    var pending=CurrentProfile(profile).PendingMaintenance;
                    if(pending?.LocalPublicationOperationId is {} local)
                    {
                        Shell.Operations.Refresh();
                        var record=Shell.Operations.Records.SingleOrDefault(item=>item.Id==local)
                            ??throw new IOException("Запись отправки недоступна. Завершение команды не подтверждено.");
                        if(record.State!=OperationState.Failed &&
                            await OperationRecovery.InspectAsync(record)!=ProcessObservation.Exited)
                            throw new IOException("Завершение отправки не подтверждено.");
                    }
                    else if(pending?.RemotePublicationOperationId is {} remote)
                        await new ServerImageBuild(transport,current).RequireFinalizationIdleAsync(remote,ct);
                    else throw new IOException("Публикация не подтверждена. Проверьте завершение обслуживания.");
                }
            },ct);
            return result??new(RegistryPublicationStatus.Unconfirmed);
        }
        catch(Exception error) when(TransferError(error))
        {
            return result??new(RegistryPublicationStatus.Warning,Warning:"Не удалось проверить доступность публикации. Собранный образ сохранён.");
        }
    }

    private static string DesktopRegistryKey(LocalDesktopInfo desktop,string config) =>
        JsonSerializer.Serialize(new[]{desktop.Identity.Endpoint,config});

    private static IReadOnlyList<string> KnownRegistries(string key) =>
        new RegistryLoginHistory().List(key).Select(entry=>entry.Host).ToArray();

    private async Task<RemoteImageInputs> CheckRegistryPublicationAsync(RemoteImageInputs inputs,
        ServerProfile? profile,IServerSsh? transport,LocalDesktopInfo? desktop,CancellationToken ct)
    {
        if(inputs.UpdateRegistry!=true)return inputs;
        var repository=inputs.TargetRepository??throw new IOException("Укажите итоговый образ.");
        var slash=repository.IndexOf('/');
        if(slash<1||repository.StartsWith("local/",StringComparison.Ordinal))
            throw new IOException("Выберите registry для публикации образа.");
        var registry=repository[..slash];
        if(profile?.CiProvider=="GitLab")
        {
            var(project,token)=await OpenProviderAsync(provider,profile,ct);
            var working=await provider.ReadImageVariableAsync(project,token,"*",ct);
            var reference=new ServerImageBuild(transport!,profile).Preview(Guid.NewGuid(),inputs).Reference;
            var replacesWorkingTag=IsGitLabWorkingTag(profile,reference);
            if(SameImageTag(working.Value,reference)!=replacesWorkingTag)
                throw new IOException("Рабочий тег GitLab изменился. Обновите подключение и проверьте состав повторно.");
            if(replacesWorkingTag)
            {
                inputs=inputs with{PublishWorkingTag=true};
                desktop=null;
            }
        }
        string config;
        if(desktop is not null)
        {
            var owner=LocalOwner(Shell.Documents??throw new IOException("Откройте проект."));
            config=RegistryDockerConfig.ForDesktop(owner);
            await new LocalRegistryCatalog(config).VerifyPushAccessAsync(registry,repository[(slash+1)..],ct);
        }
        else
        {
            config=await RegistryDockerConfig.ForServerAsync(transport!,profile!,ct);
            await new ServerRegistry(transport!,registry,null,config).VerifyPushAccessAsync(repository[(slash+1)..],ct);
        }
        return inputs with{RegistryDockerConfigDirectory=config,RegistryDockerEndpoint=desktop?.Identity.Endpoint,
            RegistryDockerEngineId=desktop?.EngineId??await new ServerImageBuild(transport!,profile!).ProbeTransferEngineAsync(ct)};
    }

    private async Task RequirePublicationConnectionAsync(RemoteImageInputs inputs,ServerProfile? profile,
        IServerSsh? transport,LocalDesktopInfo? desktop,CancellationToken ct)
    {
        if(inputs.UpdateRegistry!=true)return;
        if(inputs.PublishWorkingTag)desktop=null;
        if(desktop is not null)
        {
            var owner=LocalOwner(Shell.Documents!);
            var actual=await new LocalDesktop(DockerExecutable(),Shell.Operations).ProbeAsync(owner,ct);
            if(actual.Identity!=desktop.Identity||actual.EngineId!=inputs.RegistryDockerEngineId||
                actual.Identity.Endpoint!=inputs.RegistryDockerEndpoint||
                RegistryDockerConfig.ForDesktop(owner)!=inputs.RegistryDockerConfigDirectory)
                throw new IOException("Подключение Docker изменилось. Проверьте состав повторно.");
        }
        else
        {
            if(await RegistryDockerConfig.ForServerAsync(transport!,CurrentProfile(profile!),ct)!=inputs.RegistryDockerConfigDirectory||
                await new ServerImageBuild(transport!,profile!).ProbeTransferEngineAsync(ct)!=inputs.RegistryDockerEngineId)
                throw new IOException("Подключение Docker изменилось. Проверьте состав повторно.");
        }
    }
}
