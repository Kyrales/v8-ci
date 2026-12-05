using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class LocalTransferRecoveryTests
{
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
