using System.IO;
using System.Net;
using System.Net.Http;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class LocalTransferRecoveryTests
{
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
