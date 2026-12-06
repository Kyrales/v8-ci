using System.IO;
using System.IO.Compression;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class IncrementalStorageTests
{
    [Theory]
    [InlineData("base.dt",true)]
    [InlineData("platform.run",false)]
    [InlineData("v8-runner",false)]
    public async Task VerifiedServerContentIsStagedWithoutSftp(string name,bool isBase)
    {
        var ssh=new CaptureSsh();var bytes="same content"u8.ToArray();
        var sha=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var path=isBase?"/srv/v8-ci/inputs/project/base/seed.dt":name=="v8-runner"?ServerImageBuild.SharedRunnerPath:"/srv/v8-ci/inputs/software/platform/current/platform.run";
        var candidate=new RemoteImageInput("",path){StorageScope=isBase?null:ServerImageBuild.SoftwareStorageScope,ContentSha256=sha};
        await new ServerImageBuild(ssh,new(){Host="test"}).StageUploadAsync(new MemoryStream(bytes),name,
            "/srv/v8-ci/ci-image-builds/project/2026-test/context/inputs/"+name,default,reuse:new(candidate,path,bytes.Length,"1",sha));
        Assert.Equal(0,ssh.Uploads);
        Assert.Contains("ln --",Assert.Single(ssh.Commands));
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task ProductionStagingUsesHardlinkAndChecksSpaceBeforeFallbackCopy()
    {
        var ssh=new CaptureSsh();var bytes="same content"u8.ToArray();
        var sha=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        const string path="/srv/v8-ci/inputs/project/base/seed.dt";
        var candidate=new RemoteImageInput("",path){ContentSha256=sha};
        await new ServerImageBuild(ssh,new(){Host="test"}).StageUploadAsync(new MemoryStream(bytes),"base.dt",
            "/srv/v8-ci/ci-image-builds/project/op/context/inputs/base.dt",default,reuse:new(candidate,path,bytes.Length,"1",sha));
        var script=Assert.Single(ssh.Commands);
        var python="script="+System.Text.Json.JsonSerializer.Serialize(script)+"\n"+"""
import pathlib, subprocess, tempfile
with tempfile.TemporaryDirectory(prefix='v8ci-stage-') as temporary:
    root=pathlib.Path(temporary)
    source=root/'inputs/project/base/seed.dt'
    target=root/'ci-image-builds/project/op/context/inputs/base.dt'
    source.parent.mkdir(parents=True); target.parent.mkdir(parents=True)
    (root/'locks').mkdir(); (root/'locks/inputs.lock').touch()
    source.write_bytes(b'same content'); source.chmod(0o600)
    command=script.replace('/srv/v8-ci',str(root))
    subprocess.run(['bash','-c',command],check=True)
    assert source.stat().st_ino==target.stat().st_ino
    target.unlink()
    no_links="ln() { return 1; }; cp() { if test \"$1\" = --reflink=always; then return 1; fi; command cp \"$@\"; };\n"
    subprocess.run(['bash','-c',no_links+command],check=True)
    assert source.stat().st_ino!=target.stat().st_ino and target.read_bytes()==source.read_bytes()
    target.unlink()
    result=subprocess.run(['bash','-c',no_links+"df() { printf '0\\n'; };\n"+command])
    assert result.returncode==46 and not target.exists()
    source.chmod(0o644)
    subprocess.run(['bash','-c',no_links+command],check=True)
    assert source.stat().st_mode & 0o777==0o644 and target.stat().st_mode & 0o777==0o600
    target.unlink()
    source.chmod(0o600)
    with tempfile.TemporaryDirectory(prefix='v8ci-cross-device-',dir='/dev/shm') as other:
        cross=pathlib.Path(other)/'base.dt'
        assert source.stat().st_dev!=cross.parent.stat().st_dev
        subprocess.run(['bash','-c',command.replace(str(target),str(cross))],check=True)
        assert cross.read_bytes()==source.read_bytes()
    source.write_bytes(b'changed data')
    result=subprocess.run(['bash','-c',command])
    assert result.returncode==44 and not target.exists()
""";
        using var process=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("wsl.exe","--exec python3 -")
            {UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardError=true})!;
        var errors=process.StandardError.ReadToEndAsync();await process.StandardInput.WriteAsync(python);process.StandardInput.Close();
        await process.WaitForExitAsync();Assert.True(process.ExitCode==0,await errors);
    }

    private sealed class CaptureSsh:IServerSsh
    {
        internal List<string> Commands=[];internal int Uploads;
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {Commands.Add(command);return Task.FromResult(new ServerCommandResult(0,"",""));}
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct){Uploads++;return Task.CompletedTask;}
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
    [Theory]
    [InlineData(true, "1", 0)]
    [InlineData(true, "2", 0)]
    [InlineData(false, "1", 12)]
    public async Task BudgetCountsOnlyNewDataAndActualCrossDeviceCopies(bool sameContent,string sourceDevice,long expected)
    {
        var folder=Directory.CreateTempSubdirectory("v8ci-incremental-");
        try
        {
            var seed=Path.Combine(folder.FullName,"seed.dt");
            var platform=Path.Combine(folder.FullName,"platform.run");
            await File.WriteAllBytesAsync(seed,new byte[5]);
            await File.WriteAllBytesAsync(platform,new byte[7]);
            var ssh=new InventorySsh{Match=sameContent,SourceDevice=sourceDevice};
            var budget=await new ServerImageBuild(ssh,new(){Host="test"}).EnsureStorageAsync(new(){Base=new(seed),Platform=new(platform)},default,0);
            Assert.Equal(expected,budget.RequiredBytes);
            Assert.Contains("Docker",budget.Detail);
            Assert.Contains("неизвест",budget.Detail);
            Assert.DoesNotContain("40",budget.Detail);
        }
        finally{folder.Delete(true);}
    }

    [Fact]
    public async Task ZipBudgetUsesInstallerBytesInsteadOfZipSize()
    {
        var folder=Directory.CreateTempSubdirectory("v8ci-incremental-zip-");
        try
        {
            var seed=Path.Combine(folder.FullName,"seed.dt");await File.WriteAllBytesAsync(seed,new byte[5]);
            var zip=Path.Combine(folder.FullName,"platform.zip");
            using(var archive=ZipFile.Open(zip,ZipArchiveMode.Create))
            using(var stream=archive.CreateEntry("installer.run").Open())stream.Write(new byte[4096]);
            var budget=await new ServerImageBuild(new InventorySsh(),new(){Host="test"}).EnsureStorageAsync(new(){Base=new(seed),Platform=new(zip)},default,0);
            Assert.Equal(4101,budget.RequiredBytes);
        }
        finally{folder.Delete(true);}
    }

    [Fact]
    public async Task ReusedFilesDoNotRequireTheirSizeOnDockerDisk()
    {
        var inputs=new RemoteImageInputs{Base=new("seed.dt","/srv/v8-ci/inputs/test/base/seed.dt"),
            Platform=new("platform.run","/srv/v8-ci/inputs/software/platform/8_5_1_1522/platform.run"){StorageScope=ServerImageBuild.SoftwareStorageScope}};
        var ssh=new InventorySsh{Match=true,SourceDevice="1"};
        var budget=await new ServerImageBuild(ssh,new(){Host="test"})
            .EnsureStorageAsync(inputs,default,0);
        Assert.Equal(0,budget.RequiredBytes);
        Assert.DoesNotContain(ssh.Commands,command=>command.Contains("docker",StringComparison.Ordinal));
    }

    private sealed class InventorySsh:IServerSsh
    {
        internal bool Match;
        internal string SourceDevice="1";
        internal List<string> Commands=[];
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            Commands.Add(command);
            if(command.Contains("v8-ci-storage-probe"))return Task.FromResult(new ServerCommandResult(0,"state\t/srv/v8-ci\t1\t1099511627776\n",""));
            if(command.StartsWith("# v8-ci-storage-reuse"))return Task.FromResult(Match?new ServerCommandResult(0,$"{(command.Contains("platform.run")?7:5)}\t{SourceDevice}\t600",""):new(44,"",""));
            if(command.StartsWith("# v8-ci-storage-file"))return Task.FromResult(new ServerCommandResult(0,$"7\t{SourceDevice}\t600",""));
            throw new InvalidOperationException(command);
        }
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
