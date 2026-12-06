using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Tests;

[Trait("Category","Workstation")]
public sealed class RegistryPublicationAcceptanceTests
{
    [Fact]
    public async Task SelectedTemporaryTagsCanBeDeletedOnPcAndServer88()
    {
        if(Environment.GetEnvironmentVariable("V8CI_SELECTED_IMAGE_DELETE_ACCEPTANCE")!="1")return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"),timeout.Token);
        var key=LocalProjectKey.From(documents);
        var profiles=new ServerProfileStore();
        var profile=profiles.Load(key).Single(item=>item.Host=="192.168.1.88");
        var environment=Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(item=>(string)item.Key,item=>(string)item.Value!,StringComparer.OrdinalIgnoreCase);
        var executable=DockerRuntime.LocateExecutable(environment);
        var owner=new OperationSnapshot(Guid.NewGuid(),documents.Project,OperationKind.Plan,executable,[],documents.Project.RepositoryPath,environment,[],[]);
        var root=Directory.CreateTempSubdirectory("selected-delete-acceptance-").FullName;
        const string source="local/v8_ci_gitlab:8.5.1.1522_2026.2.2_1cd";
        var tag="registry2.kpkrs.ru/v8-ci-acceptance/selected-delete:"+Guid.NewGuid().ToString("N");
        try
        {
            using var operations=new OperationRegistry(Path.Combine(root,"operations"));
            var desktop=await new LocalDesktop(executable,operations).ProbeAsync(owner,timeout.Token);
            var client=new DockerClient(executable,owner);
            var image=await client.InspectAsync(desktop.Identity.Context,source,timeout.Token);
            var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true};
            foreach(var argument in new[]{"--context",desktop.Identity.Context,"image","tag",image.Id,tag})start.ArgumentList.Add(argument);
            using(var process=Process.Start(start)!){await process.WaitForExitAsync(timeout.Token);Assert.Equal(0,process.ExitCode);}
            var settings=new LocalImageSettingsStore(Path.Combine(root,"preferences"));
            await settings.SaveAsync(key,new(new(),[]){WorkingImage=new(null,image with{Reference=tag},desktop.EngineId)},timeout.Token);
            await new LocalImageCatalog(executable,operations,settings).RemoveAsync(owner,desktop,tag,image.Id,timeout.Token);
            Assert.Null(settings.Read(key)!.WorkingImage);
            Assert.Null(await client.FindTagAsync(desktop.Identity.Context,tag,timeout.Token));
            Assert.Equal(image.Id,(await client.InspectAsync(desktop.Identity.Context,source,timeout.Token)).Id);

            var ssh=new ServerSsh(profile,profiles);
            var remoteSource=await new ServerImageBuild(ssh,profile).ReadTransferTargetIdAsync(source,timeout.Token);
            Assert.NotNull(remoteSource);
            Assert.Equal(0,(await ssh.RunAsync("docker image tag "+ServerSsh.Quote(source)+" "+ServerSsh.Quote(tag),timeout.Token)).ExitCode);
            var remote=new ServerImage(tag,remoteSource,[],true);
            var isolated=ServerRunImages.WithSelection(new(){Host=profile.Host,DockerConfigPath=profile.DockerConfigPath},key,tag,remoteSource);
            await ServerRunImages.RemoveAsync(isolated,remote,ssh,timeout.Token);
            Assert.Null(ServerRunImages.Direct(ServerRunImages.WithoutDeletedImage(isolated,remote),key));
            Assert.Null(await new ServerImageBuild(ssh,profile).ReadTransferTargetIdAsync(tag,timeout.Token));
            Assert.Equal(remoteSource,await new ServerImageBuild(ssh,profile).ReadTransferTargetIdAsync(source,timeout.Token));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public async Task Server88StorageEstimateUsesTheRealPcImageLayers()
    {
        if(Environment.GetEnvironmentVariable("V8CI_IMAGE_LAYER_STORAGE_ACCEPTANCE")!="1")return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"),timeout.Token);
        var store=new ServerProfileStore();
        var profile=store.Load(LocalProjectKey.From(documents)).Single(item=>item.Host=="192.168.1.88");
        var environment=Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(item=>(string)item.Key,item=>(string)item.Value!,StringComparer.OrdinalIgnoreCase);
        var executable=DockerRuntime.LocateExecutable(environment);
        var owner=new OperationSnapshot(Guid.NewGuid(),documents.Project,OperationKind.Plan,executable,[],documents.Project.RepositoryPath,environment,[],[]);
        var root=Directory.CreateTempSubdirectory("layer-storage-acceptance-").FullName;
        try
        {
            using var operations=new OperationRegistry(root);
            var desktop=await new LocalDesktop(executable,operations).ProbeAsync(owner,timeout.Token);
            var image=await new DockerClient(executable,owner).InspectAsync(desktop.Identity.Context,"local/v8_ci_gitlab:8.5.1.1522_2026.2.2_1cd",timeout.Token);
            var layers=await LocalImageLayers.ReadAsync(desktop,image.Id,timeout.Token);
            Assert.NotNull(layers);
            Assert.NotEmpty(layers);
            var estimate=await new ServerImageBuild(new ServerSsh(profile,store),profile).CheckTransferStorageAsync(image.SizeBytes,layers,timeout.Token);
            Assert.True(estimate.RequiredBytes<image.SizeBytes*2,$"Expected shared layers: {estimate.Detail}");
            Assert.DoesNotContain("без данных",estimate.Detail);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public async Task RemovingTemporaryAliasOnServer88PreservesItsWorkingTag()
    {
        if(Environment.GetEnvironmentVariable("V8CI_IMAGE_DELETE_ALIAS_ACCEPTANCE")!="1")return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"),timeout.Token);
        var store=new ServerProfileStore();
        var profile=store.Load(LocalProjectKey.From(documents)).Single(item=>item.Host=="192.168.1.88");
        var ssh=new ServerSsh(profile,store);
        var working=ServerRunImages.Direct(profile,LocalProjectKey.From(documents))?.Reference
            ??throw new IOException("No selected working image on server .88");
        var registry=new ServerRegistry(ssh,"registry2.kpkrs.ru",working,profile.DockerConfigPath);
        var original=Assert.Single(await registry.ListImagesAsync(timeout.Token),item=>item.Reference==working);
        var alias="registry2.kpkrs.ru/v8-ci-acceptance/delete-alias-test:"+Guid.NewGuid().ToString("N");
        Assert.Equal(0,(await ssh.RunAsync("docker image tag "+ServerSsh.Quote(original.Id)+" "+ServerSsh.Quote(alias),timeout.Token)).ExitCode);
        await registry.RemoveAsync(alias,working,null,timeout.Token,original.Id);
        var remaining=await registry.ListImagesAsync(timeout.Token);
        Assert.DoesNotContain(remaining,item=>item.Reference==alias);
        Assert.Equal(original.Id,Assert.Single(remaining,item=>item.Reference==working).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwitchingBuildHostPreservesPublicationAndRefreshesChoices(bool publish)
    {
        if(Environment.GetEnvironmentVariable("V8CI_REGISTRY_WIZARD_ACCEPTANCE")!="1")return;
        var root=Directory.CreateTempSubdirectory("registry-host-switch-").FullName;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await Sta.RunAsync(async()=>
            {
                using var operations=new OperationRegistry(Path.Combine(root,"operations"));
                var shell=new V8Ci.Gui.Shell.ShellViewModel(environmentRoot:Path.Combine(root,"environment"),operations:operations);
                try
                {
                    Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"),timeout.Token));
                    var profile=new ServerProfile{Host="host-switch.invalid",Name="Test",Registry="registry.example",DockerConfigPath="/auth",ImageInputs=new()};
                    var view=new V8Ci.Gui.Views.ServersView{DataContext=shell};
                    const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                    typeof(V8Ci.Gui.Views.ServersView).GetField("store",flags)!.SetValue(view,new ServerProfileStore(Path.Combine(root,"servers")));
                    typeof(V8Ci.Gui.Views.ServersView).GetField("selected",flags)!.SetValue(view,profile);
                    await (Task)typeof(V8Ci.Gui.Views.ServersView).GetMethod("ShowImageBuild",flags)!.Invoke(view,[profile,new UnavailableSsh(),timeout.Token])!;
                    var panel=(System.Windows.Controls.StackPanel)view.FindName("ContentPanel");
                    var destination=panel.Children.OfType<V8Ci.Gui.Views.ImageRegistryEditor>().Single();
                    var choices=destination.Children.OfType<System.Windows.Controls.StackPanel>().Single().Children.OfType<System.Windows.Controls.ComboBox>().Single();
                    var original=choices.ItemsSource.Cast<string>().ToArray();
                    var buildHere=panel.Children.OfType<System.Windows.Controls.CheckBox>().Single(item=>Equals(item.Content,"Собирать образ на текущем ПК"));
                    destination.SetKnownRegistries(["stale-server.example"]);
                    destination.Publication.IsChecked=publish;
                    buildHere.IsChecked=true;
                    Assert.Equal(publish,destination.Publication.IsChecked);
                    while(!panel.Children.OfType<System.Windows.Controls.TextBlock>().Any(item=>item.Text.Contains("Сборка на ПК и передача",StringComparison.Ordinal)))
                        await Task.Delay(20,timeout.Token);
                    Assert.DoesNotContain("stale-server.example",choices.ItemsSource.Cast<string>());
                    Assert.Equal(publish,destination.Publication.IsChecked);
                    destination.SetKnownRegistries(["stale-pc.example"]);
                    buildHere.IsChecked=false;
                    Assert.Equal(publish,destination.Publication.IsChecked);
                    Assert.Equal(original,choices.ItemsSource.Cast<string>());
                }
                finally{shell.DisposeOperations();}
            });
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public async Task CurrentPcTransfersProjectImageThenPublishesFromPc()
    {
        if(Environment.GetEnvironmentVariable("V8CI_REGISTRY_TRANSFER_ACCEPTANCE")!="1")return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(45));
        var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"),timeout.Token);
        var key=LocalProjectKey.From(documents);
        var store=new ServerProfileStore();
        var profile=store.Load(key).Single(item=>item.Host=="192.168.1.88");
        var ssh=new ServerSsh(profile,store);
        var executable=Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE")??@"C:\Program Files\Docker\Docker\resources\bin\docker.exe";
        var hostEnvironment=Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(item=>(string)item.Key,item=>(string)item.Value!,StringComparer.OrdinalIgnoreCase);
        var owner=new OperationSnapshot(Guid.NewGuid(),documents.Project,OperationKind.Plan,executable,[],documents.Project.RepositoryPath,
            DockerRuntime.CreateHostEnvironment(hostEnvironment),[],[]);
        var operationRoot=Directory.CreateTempSubdirectory("registry-transfer-acceptance-").FullName;
        try
        {
            using var operations=new OperationRegistry(operationRoot);
            var desktop=await new LocalDesktop(executable,operations).ProbeAsync(owner,timeout.Token);
            var runtime=new DockerRuntime(executable);
            var client=new DockerClient(executable,owner);
            const string source="local/v8_ci_gitlab:8.5.1.1522_2026.2.2_1cd";
            var image=await client.InspectAsync(desktop.Identity.Context,source,timeout.Token);
            using var labels=System.Text.Json.JsonDocument.Parse(await runtime.ProbeAsync(owner,
                ["--context",desktop.Identity.Context,"image","inspect",source,"--format","{{json .Config.Labels}}"],timeout.Token));
            var inputs=(new LocalImageSettingsStore().Read(key)?.Composition??throw new IOException("No saved PC composition")) with
            {
                TargetRepository="registry2.kpkrs.ru/v8-ci-acceptance/pc-transfer",
                UpdateRegistry=true,
                RegistryDockerConfigDirectory=RegistryDockerConfig.ForDesktop(owner),
                RunnerSha256=labels.RootElement.GetProperty("v8-ci.runner-sha256").GetString()
            };
            var builder=new ServerImageBuild(ssh,profile);
            var delivery=Guid.NewGuid();
            var reference=builder.Preview(delivery,inputs).Reference;
            async Task Tag(string target)
            {
                var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true};
                foreach(var argument in new[]{"--context",desktop.Identity.Context,"image","tag",image.Id,target})start.ArgumentList.Add(argument);
                using var process=Process.Start(start)!;
                await process.WaitForExitAsync(timeout.Token);
                Assert.Equal(0,process.ExitCode);
            }
            await new LocalRegistryCatalog(inputs.RegistryDockerConfigDirectory).VerifyPushAccessAsync("registry2.kpkrs.ru","v8-ci-acceptance/pc-transfer",timeout.Token);
            await Tag(reference);
            var artifact=new LocalServerImageArtifact(Guid.Parse(labels.RootElement.GetProperty("v8-ci.build-operation").GetString()!),
                desktop,image with{Reference=reference},inputs,image.Id);
            var checkpoint=new LocalServerImageCheckpoint(delivery,key,profile.Host,profile.Port,profile.Username,profile.HostKeyFingerprint,
                profile.DockerConfigPath,await builder.ProbeTransferEngineAsync(timeout.Token),artifact,"ready")
                {CiProvider=profile.CiProvider,ProjectUrl=profile.ProjectUrl,CiProjectId=profile.CiProjectId};
            var imported=await builder.ImportLocalAsync(checkpoint,async(tag,command,token)=>
            {
                await Tag(tag);
                await DockerImageTransfer.SendAsync(executable,owner,desktop,tag,image.Id,ssh,command,null,token);
            },null,timeout.Token);
            Assert.True(imported.Verified,imported.Log);
            var finalized=await builder.FinalizeAsync(imported,inputs,timeout.Token);
            Assert.Equal(image.Id,finalized.ImageId);
            using var push=new DockerOperation(executable,operations);
            var publication=await push.PushAsync(owner,desktop.Identity.Context,reference,timeout.Token,image.Id,delivery);
            Assert.True(publication.Succeeded,publication.FailureMessage);
            Assert.Equal(publication.PublishedDigest,(await runtime.ProbeAsync(owner,
                ["--context",desktop.Identity.Context,"buildx","imagetools","inspect","--format","{{.Manifest.Digest}}",reference],timeout.Token)).Trim());

            // Exercise the real GUI continuation with an unavailable SSH destination and the same verified PC image.
            await Sta.RunAsync(async()=>
            {
                var failedCheckpoint=checkpoint with{DeliveryId=Guid.NewGuid(),RepositoryPath=documents.Project.RepositoryPath};
                var failedProfile=profile with{LocalImageDelivery=failedCheckpoint};
                var isolatedStore=new ServerProfileStore(Path.Combine(operationRoot,"server-profiles"));
                isolatedStore.Save([failedProfile]);
                var shell=new V8Ci.Gui.Shell.ShellViewModel(environmentRoot:Path.Combine(operationRoot,"environment"),operations:operations);
                try
                {
                    Assert.True(await shell.SelectProjectAsync(documents.Project,timeout.Token));
                    var view=new V8Ci.Gui.Views.ServersView{DataContext=shell};
                    const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                    typeof(V8Ci.Gui.Views.ServersView).GetField("store",flags)!.SetValue(view,isolatedStore);
                    typeof(V8Ci.Gui.Views.ServersView).GetField("selected",flags)!.SetValue(view,failedProfile);
                    var local=new LocalImageBuildResult(artifact.Image,reference,true,false,null,TimeSpan.Zero)
                        {Application=new(true,false,"Локальный образ готов."),Composition=inputs,BuildOperationId=artifact.BuildOperationId};
                    var session=new LocalImageBuildSession(reference){ServerTarget=failedProfile,ServerTransport=new UnavailableSsh(),LocalReadyResult=local};
                    await (Task)typeof(V8Ci.Gui.Views.ServersView).GetMethod("DeliverLocalForServerAsync",flags)!
                        .Invoke(view,[session,failedProfile,key,local])!;
                    Assert.NotNull(session.DeliveryError);
                    Assert.Equal(RegistryPublicationStatus.Published,session.Publication!.Status);
                    Assert.True(session.Result!.Verified);
                }
                finally{shell.DisposeOperations();}
            });
        }
        finally{Directory.Delete(operationRoot,true);}
    }

    private sealed class UnavailableSsh : IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
            =>throw new IOException("Acceptance: SSH unavailable");
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct)=>throw new IOException("Acceptance: SSH unavailable");
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct)=>throw new IOException("Acceptance: SSH unavailable");
    }

    [Theory]
    [InlineData("192.168.1.59")]
    [InlineData("192.168.1.88")]
    public async Task ConfiguredServerWizardChecksRegistryAndItsCiProvider(string host)
    {
        if(Environment.GetEnvironmentVariable("V8CI_REGISTRY_WIZARD_ACCEPTANCE")!="1")return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"),timeout.Token);
        var store=new ServerProfileStore();
        var profile=store.Load(LocalProjectKey.From(documents)).Single(item=>item.Host==host);
        var ssh=new ServerSsh(profile,store);
        var inputs=(profile.ImageInputs??throw new IOException("No saved project composition")) with
        {TargetRepository="registry2.kpkrs.ru/v8-ci-acceptance/wizard-"+host.Split('.').Last(),UpdateRegistry=true};
        await Sta.RunAsync(async()=>
        {
            var view=new V8Ci.Gui.Views.ServersView();
            var check=typeof(V8Ci.Gui.Views.ServersView).GetMethod("CheckRegistryPublicationAsync",
                System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
            var result=await (Task<RemoteImageInputs>)check.Invoke(view,[inputs,profile,ssh,null,timeout.Token])!;
            Assert.Equal(await RegistryDockerConfig.ForServerAsync(ssh,profile,timeout.Token),result.RegistryDockerConfigDirectory);
            Assert.Equal(await new ServerImageBuild(ssh,profile).ProbeTransferEngineAsync(timeout.Token),result.RegistryDockerEngineId);
        });
    }

    [Theory]
    [InlineData("192.168.1.59")]
    [InlineData("192.168.1.88")]
    public async Task ConfiguredServerBuildsAndPublishesSavedProjectComposition(string host)
    {
        if (Environment.GetEnvironmentVariable("V8CI_REGISTRY_BUILD_ACCEPTANCE") != "1") return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(60));
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"), timeout.Token);
        var store = new ServerProfileStore();
        var profile = store.Load(LocalProjectKey.From(documents)).Single(item => item.Host == host);
        var ssh = new ServerSsh(profile, store);
        var config = await RegistryDockerConfig.ForServerAsync(ssh, profile, timeout.Token);
        var builder = new ServerImageBuild(ssh, profile);
        var inputs = (profile.ImageInputs ?? throw new IOException("No saved project composition"))
            .WithServerPreparation(profile) with
        {
            TargetRepository = "registry2.kpkrs.ru/v8-ci-acceptance/build-" + host.Split('.').Last(),
            UpdateRegistry = true,
            RegistryDockerConfigDirectory = config,
            RegistryDockerEngineId = await builder.ProbeTransferEngineAsync(timeout.Token)
        };
        var reference = builder.Preview(Guid.NewGuid(), inputs).Reference;
        await new ServerRegistry(ssh, "registry2.kpkrs.ru", null, config)
            .VerifyPushAccessAsync(reference["registry2.kpkrs.ru/".Length..].Split(':')[0], timeout.Token);
        var operation = Guid.NewGuid();
        var state = await builder.BuildAsync(operation, inputs, null, timeout.Token);
        while (state.Status is "running" or "staging")
        {
            await Task.Delay(TimeSpan.FromSeconds(3), timeout.Token);
            state = await builder.GetStatusAsync(operation, timeout.Token) ?? throw new IOException("Build state disappeared");
        }
        Assert.True(state.Verified, state.Log);
        state = await builder.FinalizeAsync(state, inputs, timeout.Token);
        Assert.Equal(reference, state.Reference);
        var publication = await builder.PublishFinalizedAsync(state, inputs, timeout.Token);
        Assert.Equal(RegistryPublicationStatus.Published, publication.Status);
        Assert.Equal(publication.Digest, await new ServerRegistry(ssh, null, reference, config)
            .GetManifestDigestAsync(reference, timeout.Token));
        Assert.Equal(state.ImageId, (await builder.GetStatusAsync(operation, timeout.Token))!.ImageId);

    }

    [Theory]
    [InlineData("192.168.1.59")]
    [InlineData("192.168.1.88")]
    public async Task RejectedPublicationPreservesTheActualCompletedServerBuild(string host)
    {
        if(Environment.GetEnvironmentVariable("V8CI_REGISTRY_REJECTED_PUBLISH_ACCEPTANCE")!="1")return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"),timeout.Token);
        var store=new ServerProfileStore();
        var profile=store.Load(LocalProjectKey.From(documents)).Single(item=>item.Host==host);
        var ssh=new ServerSsh(profile,store);
        var builder=new ServerImageBuild(ssh,profile);
        var inputs=(profile.ImageInputs??throw new IOException("No saved project composition")) with
        {TargetRepository="registry2.kpkrs.ru/v8-ci-acceptance/build-"+host.Split('.').Last(),UpdateRegistry=true};
        var reference=builder.Preview(Guid.NewGuid(),inputs).Reference;
        var buildId=await ssh.RunAsync("docker image inspect --format "+ServerSsh.Quote("{{index .Config.Labels \"v8-ci.build-operation\"}}")+
            " -- "+ServerSsh.Quote(reference),timeout.Token);
        Assert.Equal(0,buildId.ExitCode);
        var operation=Guid.Parse(buildId.Output.Trim());
        var state=await builder.GetStatusAsync(operation,timeout.Token)??throw new IOException("Completed build not found");
        Assert.True(state.Verified);
        // Model loss of authorization after a successful build without changing the saved login.
        var failedOperation = Guid.NewGuid();
        var projectHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(profile.ProjectUrl ?? "")));
        var failedPath = $"/srv/v8-ci/ci-image-builds/{profile.Id:N}/{projectHash}/{failedOperation:N}";
        Assert.Equal(0, (await ssh.RunAsync("mkdir -m 700 -- " + ServerSsh.Quote(failedPath), timeout.Token)).ExitCode);
        Task<RegistryPublicationResult> Publish(CancellationToken token)=>builder.PublishFinalizedAsync(state with { OperationId = failedOperation },
            inputs with { RegistryDockerConfigDirectory = failedPath + "/empty-auth" }, token);
        RegistryPublicationResult? rejected=null;
        if(profile.CiProvider=="GitLab")
        {
            var isolation=Directory.CreateTempSubdirectory("registry-gitlab-warning-").FullName;
            var completed=false;
            try
            {
                await Sta.RunAsync(async()=>
                {
                    var isolatedStore=new ServerProfileStore(Path.Combine(isolation,"servers"));
                    isolatedStore.Save([profile]);
                    using var operations=new OperationRegistry(Path.Combine(isolation,"operations"));
                    var shell=new V8Ci.Gui.Shell.ShellViewModel(environmentRoot:Path.Combine(isolation,"environment"),operations:operations);
                    try
                    {
                        Assert.True(await shell.SelectProjectAsync(documents.Project,timeout.Token));
                        var view=new V8Ci.Gui.Views.ServersView{DataContext=shell};
                        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                        typeof(V8Ci.Gui.Views.ServersView).GetField("store",flags)!.SetValue(view,isolatedStore);
                        typeof(V8Ci.Gui.Views.ServersView).GetField("selected",flags)!.SetValue(view,profile);
                        rejected=await (Task<RegistryPublicationResult>)typeof(V8Ci.Gui.Views.ServersView)
                            .GetMethod("WithProtectedRegistryPushAsync",flags)!.Invoke(view,[profile,ssh,reference,(Func<CancellationToken,Task<RegistryPublicationResult>>)Publish,timeout.Token])!;
                        Assert.Null(isolatedStore.Load(LocalProjectKey.From(documents)).Single().PendingMaintenance);
                        using var provider=new CiProviderClient();
                        var (project,credential)=await V8Ci.Gui.Views.ServersView.OpenProviderAsync(provider,profile,timeout.Token);
                        var working=await provider.ReadImageVariableAsync(project,credential,"*",timeout.Token);
                        var called=false;
                        Func<CancellationToken,Task<RegistryPublicationResult>> forbiddenPush=_=>
                        {
                            called=true;
                            return Task.FromResult(new RegistryPublicationResult(RegistryPublicationStatus.Published));
                        };
                        await (Task<RegistryPublicationResult>)typeof(V8Ci.Gui.Views.ServersView)
                            .GetMethod("WithProtectedRegistryPushAsync",flags)!.Invoke(view,[profile,ssh,working.Value,forbiddenPush,timeout.Token])!;
                        Assert.False(called);
                        Assert.Null(isolatedStore.Load(LocalProjectKey.From(documents)).Single().PendingMaintenance);
                    }
                    finally{shell.DisposeOperations();}
                });
                completed=true;
            }
            finally{if(completed)Directory.Delete(isolation,true);}
        }
        else rejected=await Publish(timeout.Token);
        Assert.Equal(RegistryPublicationStatus.Warning, rejected!.Status);
        var preserved = await builder.GetStatusAsync(operation, timeout.Token);
        Assert.True(preserved!.Verified);
        Assert.Equal("succeeded", preserved.Status);
        Assert.Equal(state.ImageId, preserved.ImageId);
    }

    [Fact]
    public async Task CurrentPcPublishesExistingProjectImageThroughDockerOperation()
    {
        if(Environment.GetEnvironmentVariable("V8CI_REGISTRY_PC_PUBLISH_ACCEPTANCE")!="1")return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var executable=Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE")??@"C:\Program Files\Docker\Docker\resources\bin\docker.exe";
        const string source="local/v8_ci_gitlab:8.5.1.1522_2026.2.2_1cd";
        const string target="registry2.kpkrs.ru/v8-ci-acceptance/current-pc:registry-publication";
        var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true};
        foreach(var argument in new[]{"--context","desktop-linux","image","tag",source,target})start.ArgumentList.Add(argument);
        using var tag=Process.Start(start)!;
        await tag.WaitForExitAsync(timeout.Token);
        Assert.Equal(0,tag.ExitCode);
        var state=Path.Combine(Path.GetTempPath(),"v8-ci-pc-registry-"+Guid.NewGuid().ToString("N"));
        try
        {
            using var operations=new OperationRegistry(state);
            var environment=Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(item=>(string)item.Key,item=>(string)item.Value!,StringComparer.OrdinalIgnoreCase);
            var owner=new OperationSnapshot(Guid.NewGuid(),ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"),
                OperationKind.Plan,executable,[],@"F:\1C\Projects\v8_ci_gitlab",DockerRuntime.CreateHostEnvironment(environment),[],[]);
            var image=await new DockerClient(executable,owner).InspectAsync("desktop-linux",source,timeout.Token);
            using var operation=new DockerOperation(executable,operations);
            var result=await operation.PushAsync(owner,"desktop-linux",target,timeout.Token,image.Id,owner.Id);
            Assert.True(result.Succeeded,result.FailureMessage);
            Assert.Matches("^sha256:[a-f0-9]{64}$",result.PublishedDigest!);
            var actual=(await new DockerRuntime(executable).ProbeAsync(owner,
                ["--context","desktop-linux","buildx","imagetools","inspect","--format","{{.Manifest.Digest}}",target],timeout.Token)).Trim();
            Assert.Equal(result.PublishedDigest,actual);
            Assert.Equal(image.Id,(await new DockerClient(executable,owner).InspectAsync("desktop-linux",source,timeout.Token)).Id);
        }
        finally {if(Directory.Exists(state))Directory.Delete(state,true);}
    }

    [Theory]
    [InlineData("192.168.1.59")]
    [InlineData("192.168.1.88")]
    public async Task ConfiguredServerPublishesExistingVerifiedCiImage(string host)
    {
        if(Environment.GetEnvironmentVariable("V8CI_REGISTRY_PUBLISH_ACCEPTANCE")!="1")return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(25));
        var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"),timeout.Token);
        var store=new ServerProfileStore();
        var profile=store.Load(LocalProjectKey.From(documents)).Single(item=>item.Host==host);
        var ssh=new ServerSsh(profile,store);
        var config=await RegistryDockerConfig.ForServerAsync(ssh,profile,timeout.Token);
        var images=await new ServerRegistry(ssh,"local",null,config).ListImagesAsync(timeout.Token);
        var source=images.First(image=>image.Reference.Contains("v8_ci_gitlab",StringComparison.Ordinal)&&
            !image.Reference.Contains("acceptance",StringComparison.Ordinal)&&image.IsCiImage);
        var operation=Guid.NewGuid();
        var inputs=new RemoteImageInputs
        {
            Base=new("acceptance.dt"),Platform=new("acceptance.run"),
            TargetRepository="registry2.kpkrs.ru/v8-ci-acceptance/server-"+host.Split('.').Last(),
            UpdateRegistry=true,RegistryDockerConfigDirectory=config
        };
        var builder=new ServerImageBuild(ssh,profile);
        var target=builder.Preview(operation,inputs).Reference;
        var projectHash=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(profile.ProjectUrl??"")));
        var path=$"/srv/v8-ci/ci-image-builds/{profile.Id:N}/{projectHash}/{operation:N}";
        var setup=await ssh.RunAsync($"mkdir -p {ServerSsh.Quote(path)} && docker image tag {ServerSsh.Quote(source.Id)} {ServerSsh.Quote(target)}",timeout.Token);
        Assert.Equal(0,setup.ExitCode);
        var state=new RemoteImageBuildState(operation,"succeeded","complete",target,source.Id,null,null,"0.1.0","",true);
        var publication=await builder.PublishFinalizedAsync(state,inputs,timeout.Token);
        Assert.Equal(RegistryPublicationStatus.Published,publication.Status);
        Assert.Equal(publication.Digest,await new ServerRegistry(ssh,null,target,config).GetManifestDigestAsync(target,timeout.Token));
        Assert.Equal(publication,await builder.ReadPublicationAsync(operation,timeout.Token));
        var unchanged=await ssh.RunAsync($"docker image inspect --format '{{{{.Id}}}}' {ServerSsh.Quote(source.Reference)}",timeout.Token);
        Assert.Equal(source.Id,unchanged.Output.Trim());
    }

    [Theory]
    [InlineData("192.168.1.59")]
    [InlineData("192.168.1.88")]
    public async Task ConfiguredServerCanStartAndCancelAnEmptyUpload(string host)
    {
        if(Environment.GetEnvironmentVariable("V8CI_REGISTRY_WRITE_ACCEPTANCE")!="1")return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"),timeout.Token);
        var profiles=new ServerProfileStore();
        var profile=profiles.Load(LocalProjectKey.From(documents)).Single(item=>item.Host==host);
        var ssh=new ServerSsh(profile,profiles);
        var config=await RegistryDockerConfig.ForServerAsync(ssh,profile,timeout.Token);
        await new ServerRegistry(ssh,"registry2.kpkrs.ru",null,config)
            .VerifyPushAccessAsync("v8-ci-acceptance/registry-publication",timeout.Token);
    }

    [Theory]
    [InlineData("192.168.1.59","GitLab")]
    [InlineData("192.168.1.88","")]
    public async Task ConfiguredServerCanReadRegistryWithItsSavedDockerLogin(string host,string provider)
    {
        if(Environment.GetEnvironmentVariable("V8CI_REGISTRY_ACCEPTANCE")!="1")return;
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(@"F:\1C\Projects\v8_ci_gitlab"),timeout.Token);
        var profiles=new ServerProfileStore();
        var profile=profiles.Load(LocalProjectKey.From(documents)).Single(item=>item.Host==host);
        Assert.Equal(provider,profile.CiProvider);
        var ssh=new ServerSsh(profile,profiles);
        var config=await RegistryDockerConfig.ForServerAsync(ssh,profile,timeout.Token);
        var registry=new ServerRegistry(ssh,"registry2.kpkrs.ru",null,config);
        var repositories=await registry.ListRepositoriesAsync(timeout.Token);
        Assert.Contains("v8_ci_gitlab-ci",repositories);
        Assert.NotEmpty(await registry.ListTagsAsync("v8_ci_gitlab-ci",timeout.Token));
    }
}
