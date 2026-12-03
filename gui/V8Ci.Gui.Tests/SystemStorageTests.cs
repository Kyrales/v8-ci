using System.Diagnostics;
using System.IO;
using System.Text;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class SystemStorageTests
{
    [Fact]
    public async Task BuildUsesVerifiedInstalledSystemBeforeCallingLocalOfflinePreparation()
    {
        var folder=System.IO.Directory.CreateTempSubdirectory("v8ci-system-first-");
        try
        {
            var platform=System.IO.Path.Combine(folder.FullName,"platform.run");
            var seed=System.IO.Path.Combine(folder.FullName,"base.dt");
            var runner=System.IO.Path.Combine(folder.FullName,"v8-runner");
            await System.IO.File.WriteAllTextAsync(platform,"platform");await System.IO.File.WriteAllTextAsync(seed,"seed");
            await System.IO.File.WriteAllTextAsync(runner,"runner");
            var ssh=new InstalledSystemSsh();
            var builder=new ServerImageBuild(ssh,new ServerProfile{Host="test.example"},
                _=>Task.FromResult<Stream>(new MemoryStream("runtime"u8.ToArray())),
                (_,_)=>Task.FromResult(new RunnerDownload(runner,new string('a',40),"1.2.3",new string('b',64))),
                (_,_)=>throw new InvalidOperationException("Local offline preparation must not run"),
                prepareScanner:(_,_,_)=>Task.FromResult<RegistryImageBundle?>(null));
            var result=await builder.BuildAsync(InstalledSystemSsh.Operation,new RemoteImageInputs
                {Base=new(seed),Platform=new(platform),ServerWithoutInternet=true,ImageFilesDirectory="missing-on-pc"},null,default);
            Assert.Equal("running",result.Status);
            Assert.Contains(ssh.Commands,item=>item.StartsWith("# v8-ci-offline-probe system"));
            Assert.DoesNotContain(ssh.Uploads,item=>item.Contains("/system/",StringComparison.Ordinal));
        }
        finally{folder.Delete(true);}
    }

    private sealed class InstalledSystemSsh:IServerSsh
    {
        internal static readonly Guid Operation=Guid.Parse("947e8b38-b518-4108-8804-236d194e8ad3");
        private bool launched;
        internal List<string> Commands=[];
        internal List<string> Uploads=[];
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            Commands.Add(command);
            ServerCommandResult result=new(0,"","");
            if(command.StartsWith("# v8-ci-cache-probe"))result=new(44,"","");
            else if(command.StartsWith("# v8-ci-offline-probe"))result=new(0,"sha256:"+new string('e',64)+"\n","");
            else if(command.StartsWith("# v8-ci-storage-image"))result=new(1,"","");
            else if(command.Contains("v8-ci-storage-probe"))result=new(0,"/srv\t1099511627776\n/var/lib/docker\t1099511627776\n","");
            else if(command.Contains("stat -c %s"))result=new(0,"123","");
            else if(command.Contains("tail -c"))result=launched?new(0,$"v8-ci-remote:{Operation:N}\nrunning\trunner\t-\t-\t-\t-\nbuild log",""):new(44,"","");
            if(command.Contains("nohup timeout"))launched=true;
            return Task.FromResult(result);
        }
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct){Uploads.Add(remotePath);return Task.CompletedTask;}
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }

    [Fact]
    public void StorageUsesSharedLockAndExcludesTransientBaseArchive()
    {
        var script=ServerImageBuild.SystemStorageScript("/srv/v8-ci","/srv/v8-ci/ci-image-builds/a",new string('a',64),"reuse",
            [new("01_AstraLinux","base-image.tar","01_AstraLinux/base-image.tar",new string('b',64),1)]);
        Assert.Contains(".system-inputs.lock",script);
        Assert.Contains("fcntl.LOCK_EX",script);
        Assert.Contains("hashlib.file_digest",script);
        Assert.Contains("Operation is closed",script);
        Assert.Contains("os.link",script);
        Assert.Contains("describe",script); // Stored sets also support recovery after Docker image loss.
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task LinuxStorageDeduplicatesConcurrentProjectsAndRejectsCorruptionAndForeignTrees()
    {
        var template=DockerRecipeTemplate.Render("remote-system-storage.py",new Dictionary<string,string>(),false);
        var cleanup=DockerRecipeTemplate.Render("remote-upload-cleanup.py",new Dictionary<string,string>(),false).Split("\n\ndef process(op):",StringSplitOptions.None)[0];
        var script="storage_script="+System.Text.Json.JsonSerializer.Serialize(template)+"\ncleanup_script="+System.Text.Json.JsonSerializer.Serialize(cleanup)+"\n"+"""
import base64, hashlib, json, os, pathlib, subprocess, sys, tempfile
with tempfile.TemporaryDirectory(prefix='v8ci-system-storage-') as temporary:
    root = pathlib.Path(temporary)
    data = b'verified package contents'
    sha = hashlib.sha256(data).hexdigest()
    manifest = [{'path':'02_SystemPackages/test.deb','sha256':sha,'bytes':len(data)}]
    payload = base64.b64encode(json.dumps(manifest).encode()).decode()
    def operation(name, populate=True):
        path = root / 'ci-image-builds' / name
        (path / 'system' / '02_SystemPackages').mkdir(parents=True)
        if populate:
            (path / 'system' / manifest[0]['path']).write_bytes(data)
        return path
    def command(op, mode, revision='a'*64):
        return [sys.executable, '-c', storage_script, str(root), str(op), revision, mode, payload]
    first, second = operation('one'), operation('two')
    # Concurrent publishers of the same hash serialize on the shared server lock.
    publishers = [subprocess.Popen(command(first,'publish'),stderr=subprocess.PIPE),
                  subprocess.Popen(command(second,'publish','b'*64),stderr=subprocess.PIPE)]
    for process in publishers:
        _, error = process.communicate()
        assert process.returncode == 0, error
    storage = root / 'inputs/software/system'
    obj = storage / 'objects' / sha
    assert list((storage / 'objects').iterdir()) == [obj]
    sets = list((storage / 'astra').glob('*/*/02_SystemPackages/test.deb'))
    assert len(sets) == 2 and all(path.stat().st_ino == obj.stat().st_ino for path in sets)
    third = operation('three',False)
    result = subprocess.run(command(third,'reuse'),capture_output=True,text=True)
    assert result.returncode == 0, result.stderr
    assert result.stdout.strip() == manifest[0]['path']
    copied = third / 'system' / manifest[0]['path']
    assert copied.read_bytes() == data and copied.stat().st_ino != obj.stat().st_ino
    # An interrupted publisher may leave only tightly named temporary paths.
    partial = storage / 'objects' / '.publish-abcdefgh'
    partial.write_bytes(b'interrupted')
    incomplete = storage / 'astra' / ('c'*64) / '.publish-abcdefgh'
    incomplete.mkdir(parents=True)
    (incomplete / 'temporary').write_bytes(b'interrupted')
    assert subprocess.run(command(first,'publish'),capture_output=True).returncode == 0
    assert not partial.exists() and not incomplete.exists()
    # Persist base import + metadata and recover a verified complete bundle without a PC.
    base = {'path':'01_AstraLinux/base-image.tar','sha256':sha,'bytes':len(data)}
    complete = manifest + [base]
    (first / 'system/01_AstraLinux').mkdir()
    (first / 'system' / base['path']).write_bytes(data)
    metadata = {'BaseLayers':['sha256:'+'f'*64],'RecipeRevision':'a'*64,
                'SourceManifestDigest':'sha256:'+'e'*64,'LocalReference':'local/v8-ci-offline-astra:'+'e'*12}
    saved_payload = payload
    payload = base64.b64encode(json.dumps({'entries':complete,'metadata':metadata}).encode()).decode()
    result = subprocess.run(command(first,'publish'),capture_output=True,text=True)
    assert result.returncode == 0, result.stderr
    result = subprocess.run(command(root,'describe'),capture_output=True,text=True)
    assert result.returncode == 0, result.stderr
    description = json.loads(result.stdout)
    assert description['metadata'] == metadata and description['entries'] == complete
    payload = saved_payload
    # Same version, different bytes is a different object and set.
    manifest[0]['sha256'] = hashlib.sha256(b'different').hexdigest()
    manifest[0]['bytes'] = len(b'different')
    payload = base64.b64encode(json.dumps(manifest).encode()).decode()
    fourth = operation('four')
    (fourth / 'system' / manifest[0]['path']).write_bytes(b'different')
    result = subprocess.run(command(fourth,'publish'),capture_output=True,text=True)
    assert result.returncode == 0, result.stderr
    assert len(list((storage / 'objects').iterdir())) == 2
    # Corruption must never silently overwrite a published source.
    manifest[0]['sha256'], manifest[0]['bytes'] = sha, len(data)
    payload = base64.b64encode(json.dumps(manifest).encode()).decode()
    obj.write_bytes(b'corrupt')
    fifth = operation('five',False)
    assert subprocess.run(command(fifth,'reuse'),capture_output=True).returncode != 0
    assert not (fifth / 'system' / manifest[0]['path']).exists()
    # A closed operation and an unregistered tree are rejected without mutation.
    (fifth / 'launch').mkdir()
    assert subprocess.run(command(fifth,'publish'),capture_output=True).returncode != 0
    marker = storage / '.v8-ci-managed'
    marker.unlink()
    foreign = storage / 'foreign.txt'
    foreign.write_text('keep')
    assert subprocess.run(command(first,'publish'),capture_output=True).returncode != 0
    assert foreign.read_text() == 'keep' and not marker.exists()
    marker.write_text('v8-ci-system-inputs-v1\n')
    obj.write_bytes(data)
    docker = root / 'fake-docker.py'
    docker.write_text("print('sha256:' + 'd'*64)")
    cleanup_code = cleanup_script + '''
fd = os.open(root / '.system-inputs.lock', os.O_CREAT | os.O_RDWR, 0o600)
with os.fdopen(fd, 'r+') as gate:
    fcntl.flock(gate, fcntl.LOCK_EX)
    remove_system_inputs()
'''
    def clean(expected='sha256:'+'d'*64):
        result = subprocess.run([sys.executable,'-c',cleanup_code,str(root),sys.executable+' '+str(docker),'local/test:latest',expected],capture_output=True,text=True)
        assert result.returncode == 0, result.stderr
    clean()
    assert foreign.read_text() == 'keep' and storage.exists()
    foreign.unlink()
    # Foreign nested files are preserved, too; root marker alone is insufficient.
    nested = sets[0].parent / 'foreign.txt'
    nested.write_text('keep nested')
    clean()
    assert nested.read_text() == 'keep nested'
    nested.unlink()
    clean('sha256:'+'e'*64)
    assert storage.exists(), 'An image ID mismatch must defer cleanup'
    clean()
    assert not storage.exists()
    clean()  # Repeated successful cleanup is harmless.
print('System storage behavior passed')
""";
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","--exec python3 -")
            {RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true})!;
        await process.StandardInput.WriteAsync(script);process.StandardInput.Close();
        var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode==0,(await output)+(await error));
    }
}
