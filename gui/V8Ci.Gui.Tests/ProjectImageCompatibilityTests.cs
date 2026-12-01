using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ProjectImageCompatibilityTests
{
    private const string Id="sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompatibilityScriptUsesUnixLineEndings(bool edt)
    {
        var script = ImageCompatibility.Script(edt);
        Assert.DoesNotContain("\r", script);
        Assert.Contains("\necho V8CI_COMPATIBLE", script);
    }

    [Theory]
    [InlineData("local/example-ci:old",null,true)]
    [InlineData("registry.test/team/example-ci:old",null,true)]
    [InlineData("local/example-other:old",null,true)]
    [InlineData("local/other:old","example",true)]
    [InlineData("local/example-ci:old","other",false)]
    public void ProjectMatchIsBoundedAndPrefersExplicitLabel(string reference,string? label,bool matches)
        =>Assert.Equal(matches,ProjectImages.Matches(new(reference,Id,[],true){ProjectName=label is null?null:ProjectImages.Identity(label)},"example",[]));

    [Theory]
    [InlineData("registry.example/team/otus-jenkinsexample-xml-ci:tag", true)]
    [InlineData("registry.example/team/otus_JenkinsExample-edt-ci:tag", true)]
    [InlineData("registry.example/team/otus-jenkinsexample:tag", true)]
    [InlineData("local/prefix-otus-jenkinsexample-ci:tag", true)]
    [InlineData("local/otus-jenkinsexample2-ci:tag", false)]
    [InlineData("local/nototus-jenkinsexample-ci:tag", false)]
    [InlineData("registry.example/otus-jenkinsexample/another-project:tag", false)]
    public void ProjectNameFilterMatchesBoundedNamesWithEquivalentSeparators(string reference, bool matches)
        => Assert.Equal(matches, ProjectImages.Matches(new(reference, Id, [], true), "otus_JenkinsExample", []));

    [Fact]
    public void PortableProjectLabelsPreserveUnicodeAndAvoidSlugCollisions()
    {
        Assert.NotEqual(ProjectImages.Identity("Проект"),ProjectImages.Identity("Тест"));
        Assert.NotEqual(ProjectImages.Identity("a b"),ProjectImages.Identity("a-b"));
        var image=new ServerImage("arbitrary/repository:tag",Id,[],true){ProjectName=ProjectImages.Identity("Проект")};
        Assert.True(ProjectImages.Matches(image,"Проект",[]));Assert.False(ProjectImages.Matches(image,"Тест",[]));
    }

    [Fact]
    public void ExplicitCurrentImageAlwaysRemainsVisibleAndRegistryPortsArePreserved()
    {
        var image=new ServerImage("registry.test:5000/team/other:current",Id,[],true){ProjectName="other"};
        Assert.True(ProjectImages.Matches(image,"example",[image.Reference]));
        Assert.Equal("registry.test:5000/team/other",ProjectImages.Repository(image.Reference));
    }
    [Theory]
    [InlineData("runner-missing","отсутствует v8-runner")]
    [InlineData("runner-broken","v8-runner не запускается")]
    [InlineData("platform-missing","отсутствует платформа")]
    [InlineData("edt-missing","требуется EDT")]
    public void IncompatibilityReportsSpecificReason(string code,string message)
        =>Assert.Contains(message,Assert.Throws<InvalidOperationException>(()=>ImageCompatibility.ValidateOutput("V8CI_INCOMPATIBLE:"+code)).Message);

    [Fact]
    public void MissingResultIsAnOperationalFailureNotIncompatibility()
        =>Assert.Contains("Не удалось проверить",Assert.Throws<IOException>(()=>ImageCompatibility.ValidateOutput("daemon output")).Message);

    [Theory]
    [InlineData("windows","amd64")]
    [InlineData("linux","arm64")]
    public void RejectsUnsupportedOperatingSystemOrArchitecture(string os,string architecture)
        =>Assert.Throws<InvalidOperationException>(()=>ImageCompatibility.ValidateMetadata(JsonSerializer.Serialize(new{Id,Os=os,Architecture=architecture}),Id));

    [Fact]
    public async Task RemoteCheckUsesImmutableImageNoNetworkAndCleansUpOnRejection()
    {
        var ssh=new ProbeSsh("V8CI_INCOMPATIBLE:edt-missing");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>ImageCompatibility.CheckRemoteAsync(ssh,Id,true,default));
        Assert.Equal(3,ssh.Commands.Count);
        Assert.Contains("--network none --read-only",ssh.Commands[1]);Assert.Contains(Id,ssh.Commands[1]);
        Assert.Contains("edt-missing",ssh.Commands[1]);Assert.StartsWith("docker rm -f",ssh.Commands[2]);
        Assert.DoesNotContain("--mount",ssh.Commands[1]);
    }
    [Fact]
    public async Task RemoteTransportFailureDoesNotClaimImageIsIncompatible()
    {
        var ssh=new ProbeSsh("",true);
        var error=await Assert.ThrowsAsync<IOException>(()=>ImageCompatibility.CheckRemoteAsync(ssh,Id,false,default));
        Assert.StartsWith("Не удалось",error.Message);Assert.Equal(3,ssh.Commands.Count);
    }
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealSshImagePassesSameQuickCheck()
    {
        if(Environment.GetEnvironmentVariable("V8CI_LIVE_SSH_IMAGE_CHECK")!="1")
            throw new InvalidOperationException("Set V8CI_LIVE_SSH_IMAGE_CHECK=1 and configure the SSH image check target.");
        var host=Environment.GetEnvironmentVariable("V8CI_LIVE_SSH_IMAGE_HOST")??"192.168.1.43";
        var store=new ServerProfileStore();var profile=store.Load().Single(item=>item.Host==host);
        var ssh=new ServerSsh(profile,store);
        var images=await new ServerRegistry(ssh,profile.Registry,profile.WorkingImage,profile.DockerConfigPath).ListImagesAsync(default);
        var image=images.First(item=>item.Reference==profile.WorkingImage||item.Reference.StartsWith("local/v8_ci_gitlab:",StringComparison.Ordinal));
        await ImageCompatibility.CheckRemoteAsync(ssh,image.Id,true,default);
        var containers=await ssh.RunAsync("docker ps -aq --filter name=v8-ci-image-check-",default);
        Assert.Equal(0,containers.ExitCode);Assert.Empty(containers.Output.Trim());
    }
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealCurrentProjectImagePassesQuickCheckWithoutContainersLeftBehind()
    {
        if(Environment.GetEnvironmentVariable("V8CI_LIVE_IMAGE_CHECK")!="1")
            throw new InvalidOperationException("Set V8CI_LIVE_IMAGE_CHECK=1 and prepare the Docker Desktop acceptance images.");
        var root=Directory.CreateTempSubdirectory("v8-ci-image-check-").FullName;
        try
        {
            var project=ProjectCatalog.Resolve(root);var executable=DockerRuntime.LocateExecutable(new Dictionary<string,string>{{"PATH",Environment.GetEnvironmentVariable("PATH")??""}});
            var environment=Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(pair=>(string)pair.Key,pair=>(string)pair.Value!);
            var owner=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,executable,[],root,environment,[],[]);
            var image=await new DockerClient(executable,owner).InspectAsync("desktop-linux","local/v8_ci_gitlab-ci:8.5.1.1621_2026.2.2_1cd",default);
            await ImageCompatibility.CheckLocalAsync(executable,owner,"desktop-linux",image.Id,true,default);
            var unrelated=await new DockerClient(executable,owner).InspectAsync("desktop-linux","postgres:17",default);
            var rejected=await Assert.ThrowsAsync<InvalidOperationException>(()=>ImageCompatibility.CheckLocalAsync(executable,owner,"desktop-linux",unrelated.Id,true,default));
            Assert.Contains("отсутствует v8-runner",rejected.Message);
            var runtime=new DockerRuntime(executable);
            Assert.Empty((await runtime.ProbeAsync(owner,["--context","desktop-linux","ps","-aq","--filter","name=v8-ci-image-check-"],default)).Trim());
        }
        finally{Directory.Delete(root,true);}
    }
    private sealed class ProbeSsh(string output,bool failed=false):IServerSsh
    {
        public List<string> Commands { get; }=[];
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            Commands.Add(command);
            return Task.FromResult(command.Contains("image inspect")?new ServerCommandResult(0,JsonSerializer.Serialize(new{Id,Os="linux",Architecture="amd64"}),""):
                command.StartsWith("docker rm")?new(0,"",""):new(failed?1:0,output,"daemon failed"));
        }
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
