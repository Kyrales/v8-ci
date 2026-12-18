using System.IO;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    internal Func<CancellationToken,Task<LocalDesktopInfo>>? LocalTransferDesktopProbe {get;init;}
    private async Task ShowLocalTransferPreviewAsync(ServerProfile profile, IServerSsh transport, RemoteImageInputs inputs,
        PasswordBox password, UIElement[] form, CancellationToken ct,Func<bool>? stillCurrent=null)
    {
        var documents = Shell.Documents ?? throw new IOException("Откройте проект перед сборкой.");
        var environment = Shell.EnvironmentSettings ?? throw new IOException("Настройки проекта ещё не загружены.");
        var key = LocalProjectKey.From(documents);
        var desktop = LocalTransferDesktopProbe is {} probe ? await probe(ct) :
            await new LocalDesktop(DockerExecutable(), Shell.Operations).ProbeAsync(LocalOwner(documents), ct);
        var engine = await new ServerImageBuild(transport, profile).ProbeTransferEngineAsync(ct);
        var reference = LocalImageBuild.Reference(inputs, inputs.TargetRepository!);
        inputs=await CheckRegistryPublicationAsync(inputs,profile,transport,desktop,ct);
        if(Shell.Documents!=documents||selected?.Id!=profile.Id||stillCurrent?.Invoke()==false)
            throw new IOException("Проект или сервер изменился. Проверьте состав повторно.");
        ContentPanel.Children.Clear();
        ContentPanel.Children.Add(Row("Сборка", "Текущий ПК → " + profile.Name));
        ContentPanel.Children.Add(Row("Исходная база", inputs.Base.LocalPath));
        ContentPanel.Children.Add(Row("Платформа 1С", inputs.PlatformVersion));
        ContentPanel.Children.Add(Row("EDT", inputs.Edt is null ? "Без EDT" : inputs.EdtVersion));
        ContentPanel.Children.Add(Row("v8-runner", RunnerInputSummary(inputs)));
        ContentPanel.Children.Add(Row("Итоговый образ", reference));
        ContentPanel.Children.Add(Text("Готовый образ останется в Docker на ПК и будет передан на сервер по SSH. Дистрибутивы для сборки на сервер не передаются."));
        var start = Button("Собрать на ПК и передать", async () =>
        {
            if (Shell.Documents != documents || selected?.Id != profile.Id) throw new IOException("Проект или сервер изменились. Откройте мастер заново.");
            if (!Shell.Operations.CanUseProject(documents.Project)) throw new IOException("Проект занят другой операцией.");
            await RequirePublicationConnectionAsync(inputs,profile,transport,desktop,ct);
            if(inputs.UpdateRegistry==true&&!inputs.PublishWorkingTag&&RegistryDockerConfig.ForDesktop(LocalOwner(documents))!=inputs.RegistryDockerConfigDirectory)
                throw new IOException("Каталог авторизации Docker изменился. Проверьте состав повторно.");
            await using var inputLease=await AcquireServerInputLeaseAsync(profile,ct);
            var previousRemoteId=await new ServerImageBuild(transport,profile).ReadTransferTargetIdAsync(reference,ct);
            var id = Guid.NewGuid();
            var checkpoint = new LocalServerImageCheckpoint(id,key,profile.Host,profile.Port,profile.Username,
                profile.HostKeyFingerprint,profile.DockerConfigPath,engine,null,"prepare") { Inputs = inputs, RepositoryPath=documents.Project.RepositoryPath,
                    CiProvider=profile.CiProvider,ProjectUrl=profile.ProjectUrl,CiProjectId=profile.CiProjectId,
                    RemoteTargetCaptured=true,PreviousRemoteImageId=previousRemoteId };
            profile = store.UpdateConnected(profile,key,current =>
            {
                if(!checkpoint.Matches(current,key))throw new IOException("Настройки сервера или CI изменились. Откройте мастер заново.");
                if (current.LocalImageDelivery is not null || current.ImageOperationId is not null || current.PendingImageChange is not null || current.PendingMaintenance is not null)
                    throw new IOException("Сначала завершите текущую операцию с образом.");
                ServerProjectProfiles.RequireUnsharedBuildTarget(current,reference);
                return current with { LocalImageDelivery = checkpoint };
            });
            await inputLease.DisposeAsync();
            var secret = password.Password; password.Clear();
            var session = new LocalImageBuildSession(reference) { ServerTarget=profile, ServerTransport=transport };
            selected=profile;
            profiles.Clear(); profiles.AddRange(LoadProfiles());
            Shell.LocalImageTransfers[(key,profile.Id)] = session;
            ShowLocalBuildStatus(key,session);
            session.Observation = BuildLocalForServerAsync(session,profile,key,desktop,documents,environment,secret);
        });
        start.SetResourceReference(StyleProperty,"PrimaryButton");
        ContentPanel.Children.Add(Buttons(start,Button("Назад",()=>
        { ContentPanel.Children.Clear(); foreach(var item in form) ContentPanel.Children.Add(item); })));
    }

    private ServerProfile UpdateTransfer(ServerProfile original, LocalProjectKey key, Guid delivery,
        Func<ServerProfile,ServerProfile> update) => store.UpdateConnected(original,key,current =>
    {
        if (current.LocalImageDelivery?.DeliveryId != delivery || !current.LocalImageDelivery.Matches(current,key))
            throw new IOException("Операция доставки или её цель изменились. Обновите состояние.");
        return update(current);
    });

    private async Task BuildLocalForServerAsync(LocalImageBuildSession session, ServerProfile profile, LocalProjectKey key,
        LocalDesktopInfo desktop, DocumentSet documents, EnvironmentWorkspace environment, string password)
    {
        var checkpoint = profile.LocalImageDelivery!;
        var ct = session.Cancellation.Token;
        LocalImageBuildResult? local = null;
        var builderStarted=false;
        try
        {
            using var preparationLease=AcquireTransferLease(checkpoint.DeliveryId);
            session.Report(new("prepare","Подготовка выбранных файлов для сборки на ПК"));
            var prepared = await new ServerImageBuild(session.ServerTransport!,profile).PrepareLocalInputsAsync(checkpoint.Inputs,ct);
            LocalBuildStorage.RequireContextSpace(prepared);
            var host = HostEnvironment();
            var resolved = await environment.CreateSnapshotAsync(host);
            if (resolved.TryGetValue("ONEC_HASP_SERVER",out var license)) host["ONEC_HASP_SERVER"] = license;
            var owner = LocalOwner(documents);
            owner = new(owner.Id,owner.Project,owner.Kind,owner.Executable,owner.Arguments,owner.WorkingDirectory,host,
                owner.LockedPaths,SensitiveValuesCollector.Collect(documents,environment,resolved),owner.FileHashes);
            var client = new DockerClient(DockerExecutable(),owner);
            var previous = await client.FindTagAsync(desktop.Identity.Context,session.Reference,ct);
            var target = new LocalBuildTarget(key,null,desktop,owner,session.Reference,previous?.Id) { ForServer=true };
            var builder = new LocalImageBuild(DockerExecutable(),Shell.Operations);
            builder.Output += line => Dispatcher.BeginInvoke(()=>session.Append(line.Text));
            profile=UpdateTransfer(profile,key,checkpoint.DeliveryId,current=>current with
                {LocalImageDelivery=current.LocalImageDelivery! with{LocalBuildOperationId=owner.Id,Stage="building"}});
            builderStarted=true;
            Shell.LocalImageOperations.Add(owner.Id);
            try { local = await builder.BuildAndApplyAsync(target,prepared,password,new Progress<LocalBuildProgress>(session.Report),async(built,token)=>
            {
                var application = new LocalImageApplication(Shell.LocalImages,Shell.Operations,DockerExecutable());
                var applied = await application.SaveTagAsync(built.Target!,built,token);
                if (!applied.Applied || applied.Uncertain) return applied;
                _ = Dispatcher.BeginInvoke(() => { if (Shell.Documents == documents) Shell.Run?.ImageSelectionChanged(); });
                var artifact = new LocalServerImageArtifact(built.BuildOperationId ?? owner.Id,desktop,
                    built.Candidate! with { Reference=target.FinalReference },built.Composition!,built.InputFingerprint!);
                profile = UpdateTransfer(profile,key,checkpoint.DeliveryId,current=>current with
                {
                    LastLocalImage=artifact,
                    LocalImageDelivery=current.LocalImageDelivery! with { Artifact=artifact,Inputs=artifact.Inputs,Stage="ready" }
                });
                return applied;
            },ct,profile.LastLocalImage); }
            finally{Shell.LocalImageOperations.Remove(owner.Id);}
            if (local is not { Verified:true,Uncertain:false,Application.Applied:true })
            {
                if (!local.Uncertain) UpdateTransfer(profile,key,checkpoint.DeliveryId,current=>current with{LocalImageDelivery=null});
                session.Finish(local); return;
            }
            session.LocalReadyResult=local;
            preparationLease.Dispose();
            await DeliverLocalForServerAsync(session,profile,key,local);
        }
        catch (Exception error) when (TransferError(error))
        {
            if(!builderStarted)
            {
                var cleanupUncertain=false;
                var message=error.Message;
                try{UpdateTransfer(profile,key,checkpoint.DeliveryId,current=>current with{LocalImageDelivery=null});}
                catch(Exception cleanup)when(TransferError(cleanup)){cleanupUncertain=true;message+=" · "+cleanup.Message;}
                session.Finish(new(null,session.Reference,false,cleanupUncertain,message,session.Clock.Elapsed));
                return;
            }
            session.DeliveryError=local is {Verified:true} ? "Локальный образ готов. Доставка не завершена: "+error.Message : error.Message;
            session.DeliveryUncertain=true;
            session.Finish(local ?? new(null,session.Reference,false,true,error.Message,session.Clock.Elapsed));
        }
    }

    private Task ResumeLocalTransferAsync(ServerProfile profile, IServerSsh transport, LocalProjectKey key, CancellationToken ct, bool observeOnly=false)
    {
        ct.ThrowIfCancellationRequested();
        var current=store.Load(key).Single(item=>item.Id==profile.Id);
        if (Shell.LocalImageTransfers.TryGetValue((key,profile.Id),out var existing) && (existing.Result is null || observeOnly))
        { ShowLocalBuildStatus(key,existing); return Task.CompletedTask; }
        var checkpoint=current.LocalImageDelivery ?? throw new IOException("Незавершённая доставка не найдена.");
        if (!checkpoint.Matches(current,key)) throw new IOException("Подключение изменилось. Проверьте исходный сервер доставки.");
        var artifact=checkpoint.Artifact;
        using var preparationCheck=artifact is null?AcquireTransferLease(checkpoint.DeliveryId):null;
        var reference=artifact?.Image.Reference ?? LocalImageBuild.Reference(checkpoint.Inputs,checkpoint.Inputs.TargetRepository!);
        var session=new LocalImageBuildSession(reference) {ServerTarget=current,ServerTransport=transport};
        if(checkpoint.Inputs.UpdateRegistry==true&&!checkpoint.Inputs.PublishWorkingTag)
            session.Publication=ReadLocalPublication(checkpoint.DeliveryId,reference);
        Shell.LocalImageTransfers[(key,profile.Id)]=session;
        ShowLocalBuildStatus(key,session);
        if (artifact is null)
        {
            Shell.Operations.Refresh();
            if(checkpoint.LocalBuildOperationId is null ||
                !Shell.Operations.Active.Any(record=>record.Id==checkpoint.LocalBuildOperationId))
            {
                UpdateTransfer(current,key,checkpoint.DeliveryId,value=>value with{LocalImageDelivery=null});
                session.Finish(new(null,reference,false,false,"Предыдущая подготовка не завершена. Можно начать новую сборку.",TimeSpan.Zero));
                return Task.CompletedTask;
            }
            session.DeliveryError="Локальная сборка не подтверждена. Проверьте операцию в журнале сборок перед новой попыткой.";
            session.Finish(new(null,reference,false,true,session.DeliveryError,TimeSpan.Zero));
            return Task.CompletedTask;
        }
        var local=new LocalImageBuildResult(artifact.Image,reference,true,false,null,TimeSpan.Zero)
            {Application=new(true,false,"Локальный образ готов."),Composition=artifact.Inputs,InputFingerprint=artifact.Fingerprint,BuildOperationId=artifact.BuildOperationId};
        session.LocalReadyResult=local;
        if (observeOnly && checkpoint.DeliveredImage is null)
        {
            session.DeliveryError="Локальный образ готов. Проверьте и продолжите передачу на сервер.";
            session.DeliveryUncertain=true;
            session.Finish(local); return Task.CompletedTask;
        }
        session.Observation=DeliverLocalForServerAsync(session,current,key,local);
        return Task.CompletedTask;
    }

    private async Task DeliverLocalForServerAsync(LocalImageBuildSession session,ServerProfile profile,LocalProjectKey key,LocalImageBuildResult local)
    {
        var checkpoint=profile.LocalImageDelivery!;
        var artifact=checkpoint.Artifact!;
        var ct=session.Cancellation.Token;
        FileStream? deliveryLease=null;
        try
        {
            deliveryLease=AcquireTransferLease(checkpoint.DeliveryId);
            profile=UpdateTransfer(profile,key,checkpoint.DeliveryId,current=>current);
            checkpoint=profile.LocalImageDelivery!;
            if(checkpoint.DeliveredImage is {} delivered)
                session.DeliveryResult=delivered;
            else
            {
                var desktop=await new LocalDesktop(DockerExecutable(),Shell.Operations).ProbeAsync(LocalOwnerForArtifact(artifact,key,checkpoint.RepositoryPath),ct);
                if (desktop.EngineId!=artifact.Desktop.EngineId || desktop.Identity!=artifact.Desktop.Identity)
                    throw new IOException("Docker на ПК изменился после сборки.");
                session.Report(new("transfer","Проверка и передача готового образа на сервер"));
                var service=new ServerImageBuild(session.ServerTransport!,profile);
                var result=await WithLocalTransferReservationAsync(profile,key,checkpoint,async owner=>
                {
                    var imported=await service.ImportLocalAsync(checkpoint,async(tag,command,token)=>
                    {
                        var client=new DockerClient(DockerExecutable(),owner);
                        var old=await client.FindTagAsync(desktop.Identity.Context,tag,token);
                        if (old is not null && old.Id!=artifact.Image.Id) throw new IOException("Временный тег передачи занят другим образом.");
                        await LocalDockerCommand.RunAsync(DockerExecutable(),Shell.Operations,owner,desktop,["image","tag",artifact.Image.Id,tag],token);
                        await DockerImageTransfer.SendAsync(DockerExecutable(),owner,desktop,tag,artifact.Image.Id,session.ServerTransport!,command,
                            new Progress<LocalBuildProgress>(session.Report),token,Shell.Operations);
                    },new Progress<LocalBuildProgress>(session.Report),ct,
                        token=>LocalImageLayers.ReadAsync(artifact.Desktop,artifact.Image.Id,token));
                    var finalized=await FinalizeTransferredImageAsync(profile,session.ServerTransport!,key,checkpoint,imported,ct);
                    // Verify and retry owned cleanup using the latest profile snapshot so concurrent digest pins are respected.
                    var latestProfile=store.Load(key).Single(item=>item.Id==profile.Id);
                    await new ServerImageBuild(session.ServerTransport!,latestProfile).ImportLocalAsync(checkpoint,(_,_,_)=>throw new IOException("Итоговый образ уже должен быть загружен."),null,ct);
                    return finalized;
                },ct);
                await using var inputLease=await AcquireServerInputLeaseAsync(profile,ct);
                await using var tagLease=await AcquireServerTagLeaseAsync(profile,result.Reference,ct);
                profile=UpdateTransfer(profile,key,checkpoint.DeliveryId,current=>current with{LastBuiltImage=result.Reference,LastBuiltImageId=result.ImageId});
                profile=UpdateTransfer(profile,key,checkpoint.DeliveryId,current=>
                {
                    var updated=current with{ ImageInputs=artifact.Inputs,
                        DistributionCleanupInputs=current.ImageInputs is {} old&&old!=artifact.Inputs
                            ?[..current.DistributionCleanupInputs,old]:current.DistributionCleanupInputs };
                    return updated;
                });
                if(!profile.DoNotStoreDistributions)await ServerSoftwareMigration.RunAsync(session.ServerTransport!,store,profile,ct);
                try
                {
                    await ServerDistributionCleanup.RunAsync(session.ServerTransport!,store,profile,result.Reference,result.ImageId!,ct);
                }
                catch(Exception cleanupError) when(!ct.IsCancellationRequested&&cleanupError is not OperationCanceledException&&TransferError(cleanupError))
                {
                    session.DeliveryWarning="Образ доставлен и проверен. Предупреждение: не удалось завершить очистку временных файлов. "+cleanupError.Message;
                    session.Append(session.DeliveryWarning);
                }
                profile=UpdateTransfer(profile,key,checkpoint.DeliveryId,current=>current with
                {
                    LocalImageDelivery=artifact.Inputs.UpdateRegistry==true&&!artifact.Inputs.PublishWorkingTag
                        ? current.LocalImageDelivery! with { Stage="delivered",DeliveredImage=result with { Log="" } } : null
                });
                session.DeliveryResult=result;
                if(artifact.Inputs.PublishWorkingTag)session.Publication=result.Publication;
                session.Report(new("complete","CI-образ готов на ПК и на сервере"));
                if (Shell.Documents is { } documents && LocalProjectKey.From(documents)==key && selected?.Id==profile.Id)
                { profiles.Clear(); profiles.AddRange(LoadProfiles()); selected=profile; Shell.RefreshConnectedProfile(profile); }
            }
        }
        catch (Exception error) when (TransferError(error))
        { session.DeliveryError="Локальный образ сохранён. Доставка требует проверки: "+error.Message; session.DeliveryUncertain=true; }
        try
        {
            if (deliveryLease is not null && artifact.Inputs.UpdateRegistry == true && !artifact.Inputs.PublishWorkingTag && !ct.IsCancellationRequested)
            {
                profile=store.Load(key).SingleOrDefault(item=>item.Id==profile.Id)??throw new IOException("Профиль доставки недоступен.");
                if(profile.LocalImageDelivery?.DeliveryId!=checkpoint.DeliveryId) return;
                if(!checkpoint.Matches(profile,key))throw new IOException("Подключение изменилось.");
                session.Publication=ReadLocalPublication(checkpoint.DeliveryId,artifact.Image.Reference)??session.Publication;
                if(session.Publication is null && profile.PendingMaintenance is null)
                {
                    var owner = LocalOwnerForArtifact(artifact, key, checkpoint.RepositoryPath);
                    Task<RegistryPublicationResult> Publish(CancellationToken token) => PublishLocalImageAsync(owner, artifact.Desktop,
                        artifact.Inputs, artifact.Image.Reference, artifact.Image.Id, checkpoint.DeliveryId, token, profile);
                    session.Publication = profile.CiProvider == "GitLab"
                        ? await WithProtectedRegistryPushAsync(profile, session.ServerTransport!, artifact.Image.Reference, Publish, ct)
                        : await Publish(ct);
                }
                if(profile.LocalImageDelivery.DeliveredImage is not null &&
                    session.Publication?.Status is RegistryPublicationStatus.Published or RegistryPublicationStatus.Warning)
                    UpdateTransfer(profile,key,checkpoint.DeliveryId,current=>current.PendingMaintenance is null
                        ? current with{LocalImageDelivery=null} : current);
            }
        }
        catch (Exception error) when (TransferError(error))
        {
            session.Publication = new(RegistryPublicationStatus.Warning,
                Warning: "Не удалось выполнить публикацию в registry. Собранный образ сохранён.");
        }
        finally
        {
            deliveryLease?.Dispose();
            session.Finish(local with { Duration = session.Clock.Elapsed });
        }
    }

    private static bool TransferError(Exception error) => error is IOException or InvalidOperationException or ArgumentException or
        OperationCanceledException or UnauthorizedAccessException or TimeoutException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException or
        Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception;

    private static FileStream AcquireTransferLease(Guid id)
    {
        var directory=V8Ci.Gui.Storage.UserStorage.PathFor("service/local-image-deliveries");
        Directory.CreateDirectory(directory);
        return new FileStream(Path.Combine(directory,id.ToString("N")+".lock"),FileMode.OpenOrCreate,
            FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
    }

    private async Task ReviewLocalPreparationAsync(ServerProfile profile,LocalProjectKey key,CancellationToken ct)
    {
        var current=store.Load(key).Single(item=>item.Id==profile.Id);
        var checkpoint=current.LocalImageDelivery??throw new IOException("Операция больше не требует проверки.");
        using var lease=AcquireTransferLease(checkpoint.DeliveryId);
        foreach(var id in new[]{checkpoint.LocalBuildOperationId,checkpoint.LocalReservationId}.OfType<Guid>().Distinct())
        {
            if(!Shell.Operations.Active.Any(record=>record.Id==id))continue;
            await Shell.RefreshOperationsAsync(ct);
            if(!Confirm("Убедитесь, что прежняя сборка в Docker завершилась. Проверить итоговый тег и снять блокировку этой операции?","Проверить локальную сборку"))return;
            if(checkpoint.Artifact is {} artifact)
            {
                var registry=Shell.Operations;
                var record=registry.Active.Single(item=>item.Id==id);
                if(record.ProcessId is not null&&await OperationRecovery.InspectAsync(record)!=ProcessObservation.Exited)
                    throw new IOException("Процесс Docker ещё выполняется либо его завершение не подтверждено.");
                var owner=LocalOwnerForArtifact(artifact,key,checkpoint.RepositoryPath,id);
                var desktop=await new LocalDesktop(DockerExecutable(),registry).ProbeAsync(owner,ct);
                if(desktop.EngineId!=artifact.Desktop.EngineId||desktop.Identity!=artifact.Desktop.Identity)throw new IOException("Локальный Docker изменился. Блокировка сохранена.");
                var client=new DockerClient(DockerExecutable(),owner);
                if((await client.InspectAsync(desktop.Identity.Context,artifact.Image.Reference,ct)).Id!=artifact.Image.Id)
                    throw new IOException("Сохранённый итоговый тег изменился. Блокировка сохранена.");
                var component=record.ComponentBuild??throw new IOException("Нет контрольной точки сборки.");
                if(component.CandidateReference!=artifact.Image.Reference && await client.FindTagAsync(desktop.Identity.Context,component.CandidateReference,ct) is {} temporary)
                {
                    if(temporary.Id!=artifact.Image.Id)throw new IOException("Временный тег изменился. Блокировка сохранена.");
                    await LocalDockerCommand.RunAsync(DockerExecutable(),registry,owner,desktop,["image","rm","--no-prune",component.CandidateReference],ct);
                }
                registry.RecordDockerImage(id,artifact.Image);
                registry.RecordComponentCheckpoint(id,component with{Phase=ComponentBuildPhase.Promoted});
                registry.FinishComponentOperation(id,0,false);
                await BuildContext.ClearPreparedAsync(component.WorkspaceDirectory,registry.GetLockedPaths(),ct);
                continue;
            }
            if(!await new ComponentBuildRecovery(Shell.Operations).RestorePreviousTargetAsync(id,
                value=>Task.FromResult(Confirm("Восстановить прежний локальный тег "+value.TargetReference+" перед новой сборкой?","Восстановить образ")),ct))return;
            Shell.DetachUnknown(id);
        }
        if(checkpoint.Artifact is not null)
        {
            ShowResult("Локальная операция проверена. Можно повторить передачу на сервер.");
            return;
        }
        UpdateTransfer(current,key,checkpoint.DeliveryId,value=>value with{LocalImageDelivery=null});
        Shell.LocalImageTransfers.Remove((key,profile.Id));
        selected=store.Load(key).Single(item=>item.Id==profile.Id);
        ShowCard();
    }

    private async Task ChangeLocalTransferCompositionAsync(ServerProfile profile,IServerSsh transport,LocalProjectKey key,CancellationToken ct)
    {
        var current=store.Load(key).Single(item=>item.Id==profile.Id);
        var checkpoint=current.LocalImageDelivery??throw new IOException("Доставка уже завершена.");
        using var lease=AcquireTransferLease(checkpoint.DeliveryId);
        Shell.Operations.Refresh();
        if(new[]{checkpoint.LocalBuildOperationId,checkpoint.LocalReservationId}.OfType<Guid>().Any(id=>Shell.Operations.Active.Any(record=>record.Id==id)))
            throw new IOException("Сначала проверьте прежнюю локальную операцию Docker.");
        await new ServerImageBuild(transport,current).DiscardLocalTransferAsync(checkpoint,ct);
        UpdateTransfer(current,key,checkpoint.DeliveryId,value=>value with{LocalImageDelivery=null});
        imageDrafts[profile.Id]=checkpoint.Artifact?.Inputs??checkpoint.Inputs;
        Shell.LocalImageTransfers.Remove((key,profile.Id));
        await ShowImageBuild(store.Load(key).Single(item=>item.Id==profile.Id),transport,ct);
        var localOption=ContentPanel.Children.OfType<CheckBox>().FirstOrDefault(option=>Equals(option.Content,"Собирать образ на текущем ПК"));
        if(localOption is not null)localOption.IsChecked=true;
    }

    private OperationSnapshot LocalOwnerForArtifact(LocalServerImageArtifact artifact,LocalProjectKey key,string? repository=null,Guid? operationId=null)
    {
        var project=V8Ci.Gui.Projects.ProjectCatalog.Resolve(repository??Path.GetDirectoryName(key.ConfigurationPath)!);
        if(project.Id!=key.ProjectId) throw new IOException("Исходный проект доставки изменился.");
        return new(operationId??Guid.NewGuid(),project,OperationKind.DockerBuild,DockerExecutable(),[],project.RepositoryPath,HostEnvironment(),[],[],
            dockerEndpoint:artifact.Desktop.Identity.Endpoint,dockerContext:artifact.Desktop.Identity.Context);
    }
}
