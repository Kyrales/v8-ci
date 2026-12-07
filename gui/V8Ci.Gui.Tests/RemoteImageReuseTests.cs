using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteImageReuseTests
{
    [Fact]
    public async Task UnchangedInputsOnlyPrepareScannerAtNineteenGiBWithoutCopyingOrBuildingCiImage()
    {
        var ssh=new ReuseSsh();var (profile,inputs)=Profile();
        var builder=new ServerImageBuild(ssh,profile,_=>throw new Exception("Must not open embedded runtime"),
            (_,_)=>throw new Exception("Must not download runner"),(_,_)=>throw new Exception("Must not prepare system"));
        await builder.BuildAsync(Guid.NewGuid(),inputs,null,default);
        Assert.DoesNotContain(ssh.Commands,item=>item.Contains("v8-ci-storage-probe"));
        Assert.DoesNotContain(ssh.Commands,item=>item.Contains("v8-ci-component-storage-probe"));
        Assert.DoesNotContain(ssh.Uploads.Keys,item=>item.Contains("/context/"));
        var worker=ssh.Uploads.Single(item=>item.Key.EndsWith("/build.sh")).Value;
        Assert.Contains("scanner.py",worker);Assert.DoesNotContain("docker_cmd build",worker);
        Assert.Contains("reused",worker);
    }
    [Fact]
    public async Task ChangedBaseIsNotReusedAndStillRequiresRealBuildSpace()
    {
        var ssh=new ReuseSsh {Match=false,AvailableBytes=0};var (profile,inputs)=Profile();
        var builder=new ServerImageBuild(ssh,profile,_=>Task.FromResult<Stream>(new MemoryStream("runtime"u8.ToArray())));
        var error=await Assert.ThrowsAsync<IOException>(()=>builder.BuildAsync(Guid.NewGuid(),inputs,null,default));
        Assert.Contains("Недостаточно места",error.Message);Assert.Empty(ssh.Uploads);
    }
    [Fact]
    public async Task SameNameLocalBaseIsHashedAndItsChangePreventsReuse()
    {
        var directory=Directory.CreateTempSubdirectory();
        try
        {
            var local=Path.Combine(directory.FullName,"seed.dt");await File.WriteAllTextAsync(local,"changed base");
            var ssh=new ReuseSsh();var (profile,inputs)=Profile();
            inputs=inputs with {Base=new(local)};
            await new ServerImageBuild(ssh,profile).FindReusableImageAsync(inputs,default);
            Assert.Contains(Convert.ToHexStringLower(SHA256.HashData("changed base"u8)),ssh.ProbePayload);
        }
        finally {directory.Delete(true);}
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectedReuseIsVerifiedAgainstOriginalImageOperation(bool changed)
    {
        var ssh=new ReuseSsh {Completed=true,ChangedImage=changed};var (profile,inputs)=Profile();
        var state=await new ServerImageBuild(ssh,profile).GetStatusAsync(Guid.NewGuid(),default);
        Assert.NotNull(state);Assert.Equal(!changed,state.Verified);
        Assert.Contains(ssh.Commands,command=>command.Contains(new string('1',32))&&command.Contains("image inspect"));
    }
    [Fact]
    public async Task ReuseRetainsRegistryDigestAndSupportsRunnerWithoutCommit()
    {
        var ssh=new ReuseSsh {NoCommit=true,RegistryDigest="sha256:"+new string('e',64)};
        var (profile,inputs)=Profile();
        var receipt=await new ServerImageBuild(ssh,profile).FindReusableImageAsync(inputs,default);
        Assert.NotNull(receipt);Assert.Null(receipt.RunnerCommit);Assert.Equal(ssh.RegistryDigest,receipt.Digest);
    }
    [Fact]
    public async Task ReselectingIdenticalRunnerVersionResolvesHashBeforeFullStorageGate()
    {
        var directory=Directory.CreateTempSubdirectory();
        try
        {
            var path=Path.Combine(directory.FullName,"runner");await File.WriteAllTextAsync(path,"same runner");
            var hash=Convert.ToHexStringLower(SHA256.HashData("same runner"u8));
            var ssh=new ReuseSsh {RunnerHash=hash};var (profile,inputs)=Profile();
            profile=profile with {ImageInputs=inputs with {RunnerSha256=hash,RunnerServerPath=ServerImageBuild.SharedSoftwarePath("v8-runner",inputs.RunnerRevision,hash)}};
            inputs=inputs with {RunnerServerPath=null,RunnerSha256=null};
            var builder=new ServerImageBuild(ssh,profile,_=>throw new Exception("Must not rebuild"),
                (_,_)=>Task.FromResult(new RunnerDownload(path,new string('c',40),"0.11.3",hash)));
            await builder.BuildAsync(Guid.NewGuid(),inputs,null,default);
            Assert.DoesNotContain(ssh.Commands,item=>item.Contains("v8-ci-storage-probe"));
            Assert.DoesNotContain(ssh.Uploads.Keys,item=>item.Contains("/context/"));
        }
        finally {directory.Delete(true);}
    }
    internal static (ServerProfile,RemoteImageInputs) Profile()
    {
        var raw=new ServerProfile {Host="reuse.test",ImageRepository="project",LastBuiltImage="local/project:8.5.1.1522_no-edt_dt"};
        var inputs=new RemoteImageInputs {Base=new("C:/seed.dt"),Platform=new("C:/platform.run"){ContentSha256=new string('b',64)},TargetRepository="local/project",RunnerCommit=new string('c',40),RunnerVersion="0.11.3",RunnerSha256=new string('d',64)};
        inputs=new ServerImageBuild(new ReuseSsh(),raw).Preview(Guid.NewGuid(),inputs).Promote(inputs);
        return(raw with {ImageInputs=inputs},inputs);
    }
    internal sealed class ReuseSsh:IServerSsh
    {
        internal bool Match=true;internal string ProbePayload="";
        internal bool Completed,ChangedImage;
        internal bool NoCommit;internal string? RegistryDigest;
        internal string RunnerHash=new('d',64);
        internal long AvailableBytes=20508409856;
        private bool launched;
        internal List<string> Commands=[];internal Dictionary<string,string> Uploads=[];
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            Commands.Add(command);
            if(standardInput?.Contains("# v8-ci-reuse-probe")==true)
            {
                ProbePayload=standardInput;
                return Task.FromResult(Match?new ServerCommandResult(0,JsonSerializer.Serialize(new {OperationId=Guid.Parse("11111111-1111-1111-1111-111111111111"),ImageId="sha256:"+new string('a',64),RunnerCommit=NoCommit?null:new string('c',40),RunnerVersion="0.11.3",RunnerSha256=RunnerHash,Digest=RegistryDigest,Checksums=new Dictionary<string,string>{{"base.dt",new string('b',64)},{"platform.run",new string('b',64)},{"v8-runner",RunnerHash}}}),""):new(44,"",""));
            }
            if(command.Contains("v8-ci-storage-image"))return Task.FromResult(new ServerCommandResult(44,"",""));
            if(command.StartsWith("# v8-ci-storage-file"))return Task.FromResult(new ServerCommandResult(0,"123\t1\t600",""));
            if(command.Contains("v8-ci-storage-probe"))return Task.FromResult(new ServerCommandResult(0,$"state\t/srv\t1\t{AvailableBytes}\n",""));
            if(command.Contains("tail -c"))return Task.FromResult(Completed?new ServerCommandResult(0,"local/project:8.5.1.1522_no-edt_dt\nsucceeded\treused\tsha256:"+new string('a',64)+"\t-\t"+new string('c',40)+"\t0.11.3\t"+new string('d',64)+"\n",""):launched?new ServerCommandResult(0,"local/project:8.5.1.1522_no-edt_dt\nrunning\tsonar-scanner\t-\t-\t-\t-\n",""):new(44,"",""));
            if(command.Contains("/reuse.json"))return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(new ReusableCiImage(Guid.Parse("11111111-1111-1111-1111-111111111111"),"sha256:"+new string('a',64),new string('c',40),"0.11.3",new string('d',64),new())),""));
            if(command.Contains("image inspect"))return Task.FromResult(new ServerCommandResult(ChangedImage?1:0,"",""));
            if(command.Contains("nohup timeout"))launched=true;
            if(command.Contains("stat -c %s"))return Task.FromResult(new ServerCommandResult(0,"123",""));
            return Task.FromResult(new ServerCommandResult(0,"",""));
        }
        public async Task UploadAsync(Stream source,string remotePath,CancellationToken ct)
        {using var reader=new StreamReader(source,leaveOpen:true);Uploads[remotePath]=await reader.ReadToEndAsync(ct);}
        public Task DownloadAsync(string path,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
