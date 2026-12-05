using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class LocalTransferRecoveryTests
{
    [Fact]
    public void PublicationRecoveryDistinguishesMissingAttemptFromUnknownResult()
    {
        var root = Directory.CreateTempSubdirectory("publication-attempt-").FullName;
        try { Sta.Run(() =>
        {
            var operations = new OperationRegistry(Path.Combine(root, "operations"));
            var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"), operations: operations);
            try
            {
                var view = new ServersView { DataContext = shell };
                var read = typeof(ServersView).GetMethod("ReadLocalPublication", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var delivery = Guid.NewGuid();
                const string reference = "registry.example/project:test";
                RegistryPublicationResult? Read() => (RegistryPublicationResult?)read.Invoke(view, [delivery, reference]);
                Assert.Null(Read());
                var attempt = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.DockerPush,
                    "docker", [], root, new Dictionary<string, string>(), [], []);
                operations.Reserve(attempt);
                operations.LinkDockerPush(attempt.Id, delivery, reference);
                Assert.Equal(RegistryPublicationStatus.Unconfirmed, Read()?.Status);
                var digest = "sha256:" + new string('a',64);
                operations.RecordPublishedDigest(attempt.Id,digest);
                operations.Release(attempt.Id,0);
                Assert.Equal(digest,Read()?.Digest);
            }
            finally { shell.DisposeOperations(); }
        }); }
        finally { Directory.Delete(root,true); }
    }

    [Fact]
    public async Task PublicationPreparationFailureStillFinishesDeliverySession()
    {
        var root = Directory.CreateTempSubdirectory("transfer-publication-").FullName;
        try
        {
            await Sta.RunAsync(async () =>
            {
                const string reference = "registry.example/project:test";
                var key = new LocalProjectKey(ProjectCatalog.Resolve(root).Id + "-changed", Path.Combine(root, "v8ci.yaml"));
                var desktop = new LocalDesktopInfo(new("desktop-linux", "endpoint", "fingerprint"), "engine", "version");
                var image = new DockerImage(reference, "sha256:" + new string('a', 64), 1,
                    desktop.Identity.Context, desktop.Identity.Endpoint, desktop.Identity.Fingerprint);
                var artifact = new LocalServerImageArtifact(Guid.NewGuid(), desktop, image,
                    new RemoteImageInputs { UpdateRegistry = true }, "inputs");
                var profile = new ServerProfile { Host = "test" };
                profile = profile with
                {
                    LocalImageDelivery = new(Guid.NewGuid(), key, profile.Host, profile.Port, profile.Username,
                        profile.HostKeyFingerprint, null, null, artifact, "ready") { RepositoryPath = root }
                };
                var local = new LocalImageBuildResult(image, reference, true, false, null, TimeSpan.Zero);
                var session = new LocalImageBuildSession(reference) { ServerTarget = profile, LocalReadyResult = local };
                var deliver = typeof(ServersView).GetMethod("DeliverLocalForServerAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

                var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "environment"));
                try
                {
                    await (Task)deliver.Invoke(new ServersView { DataContext = shell }, [session, profile, key, local])!;
                }
                finally { shell.DisposeOperations(); }

                Assert.NotNull(session.DeliveryError);
                Assert.True(session.DeliveryUncertain);
                Assert.Equal(RegistryPublicationStatus.Warning, session.Publication?.Status);
                Assert.Equal(image, session.Result?.Candidate);
                Assert.False(session.Clock.IsRunning);
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AlreadyDeliveredImageRecoversPublicationWithoutTransferringAgain()
    {
        var root=Directory.CreateTempSubdirectory("delivered-publication-").FullName;
        try { await Sta.RunAsync(async () =>
        {
            const string reference="registry.example/project:test";
            var key=new LocalProjectKey(ProjectCatalog.Resolve(root).Id,Path.Combine(root,"v8ci.yaml"));
            var desktop=new LocalDesktopInfo(new("desktop-linux","endpoint","fingerprint"),"engine","version");
            var image=new DockerImage(reference,"sha256:"+new string('a',64),1,"desktop-linux","endpoint","fingerprint");
            var artifact=new LocalServerImageArtifact(Guid.NewGuid(),desktop,image,new() {UpdateRegistry=true},"inputs");
            var profile=new ServerProfile { Host="test",ProjectScope=ServerProjectProfiles.Key(key) };
            var delivery=Guid.NewGuid();
            var delivered=new RemoteImageBuildState(delivery,"succeeded","complete",reference,image.Id,null,null,null,"",true);
            profile=profile with { LocalImageDelivery=new(delivery,key,profile.Host,profile.Port,profile.Username,
                profile.HostKeyFingerprint,null,null,artifact,"delivered") {DeliveredImage=delivered,Inputs=artifact.Inputs,RepositoryPath=root} };
            var store=new ServerProfileStore(Path.Combine(root,"servers"));
            store.Save([profile]);
            profile=store.Load(key).Single();
            var operations=new OperationRegistry(Path.Combine(root,"operations"));
            var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"environment"),operations:operations);
            try
            {
                var attempt=new OperationSnapshot(Guid.NewGuid(),ProjectCatalog.Resolve(root),OperationKind.DockerPush,
                    "docker",[],root,new Dictionary<string,string>(),[],[]);
                operations.Reserve(attempt);
                operations.LinkDockerPush(attempt.Id,delivery,reference);
                var view=new ServersView {DataContext=shell};
                var flags=BindingFlags.Instance|BindingFlags.NonPublic;
                typeof(ServersView).GetField("store",flags)!.SetValue(view,store);
                var deliver=typeof(ServersView).GetMethod("DeliverLocalForServerAsync",flags)!;
                var local=new LocalImageBuildResult(image,reference,true,false,null,TimeSpan.Zero);
                var session=new LocalImageBuildSession(reference);
                await (Task)deliver.Invoke(view,[session,profile,key,local])!;
                Assert.Null(session.DeliveryError);
                Assert.Equal(image.Id,session.DeliveryResult?.ImageId);
                Assert.Equal(RegistryPublicationStatus.Unconfirmed,session.Publication?.Status);
                Assert.NotNull(store.Load(key).Single().LocalImageDelivery?.DeliveredImage);

                operations.RecordPublishedDigest(attempt.Id,"sha256:"+new string('b',64));
                operations.Release(attempt.Id,0);
                session=new LocalImageBuildSession(reference);
                await (Task)deliver.Invoke(view,[session,profile,key,local])!;
                Assert.Equal(RegistryPublicationStatus.Published,session.Publication?.Status);
                Assert.Null(store.Load(key).Single().LocalImageDelivery);
            }
            finally { shell.DisposeOperations(); }
        }); }
        finally { Directory.Delete(root,true); }
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task RecoveryRestoresRunnerOnlyAfterIdleAndUnchangedVariable(bool busy,bool variableChanged)
    {
        using var handler=new Handler(variableChanged);
        using var client=new CiProviderClient(handler);
        var project=await client.VerifyAsync(CiProjectLink.Resolve("https://ci.example.test/team/project",CiProvider.GitLab),"token",default);
        var ssh=new RecoverySsh(busy);
        var profile=new ServerProfile{Host="test",Registry="local"};
        var maintenance=new GitLabMaintenance(client,project,"token",ssh,"/srv/v8-ci/locks/image.lock");
        var pending=new PendingServerMaintenance(Guid.NewGuid().ToString("N"),1,false,"/srv/v8-ci/locks/image.lock"){ImageSwitch=true};
        async Task Verify(CancellationToken ct)
        {
            await new ServerImageBuild(ssh,profile).RequireFinalizationIdleAsync(Guid.NewGuid(),ct);
            await ServersView.VerifyUnchangedWorkingImageAsync(client,project,"token",null,ct);
        }
        if(busy||variableChanged)
        {
            await Assert.ThrowsAsync<IOException>(()=>maintenance.RecoverAsync(pending,Verify,default));
            Assert.True(handler.Paused);
            Assert.False(ssh.Released);
        }
        else
        {
            await maintenance.RecoverAsync(pending,Verify,default);
            Assert.False(handler.Paused);
            Assert.True(ssh.Released);
        }
    }

    private sealed class RecoverySsh(bool busy):IServerSsh
    {
        internal bool Released;
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            if(command.Contains("finalize.lock"))return Task.FromResult(new ServerCommandResult(busy?75:0,"",""));
            Released|=command.Contains("mv -T -n");
            return Task.FromResult(new ServerCommandResult(0,"",""));
        }
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct)=>throw new InvalidOperationException();
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct)=>throw new InvalidOperationException();
    }
    private sealed class Handler(bool changed):HttpMessageHandler
    {
        internal bool Paused=true;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var path=request.RequestUri!.AbsolutePath;
            if(path.Contains("/variables/"))return changed?Json("""{"key":"V8_CI_IMAGE","value":"local/other:tag","environment_scope":"*","variable_type":"env_var","masked":false,"protected":false,"raw":false}"""):new(HttpStatusCode.NotFound);
            if(path.EndsWith("/jobs"))return Json("[]");
            if(path.EndsWith("/runners/all"))return Json("[]");
            if(path.EndsWith("/projects/10/runners"))return Json("""[{"id":1,"paused":true,"runner_type":"project_type"}]""");
            if(path.EndsWith("/runners/1"))
            {
                if(request.Method==HttpMethod.Put)
                {
                    var body=await request.Content!.ReadAsStringAsync(ct);
                    Paused=!body.Contains("false");
                }
                return Json($$"""{"id":1,"paused":{{Paused.ToString().ToLowerInvariant()}},"runner_type":"project_type","projects":[{"id":10}]}""");
            }
            if(path.Contains("/projects/"))return Json("""{"id":10,"path_with_namespace":"team/project","web_url":"https://ci.example.test/team/project"}""");
            throw new InvalidOperationException(request.ToString());
        }
        private static HttpResponseMessage Json(string body)=>new(HttpStatusCode.OK){Content=new StringContent(body)};
    }
}
