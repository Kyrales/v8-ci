using System.Diagnostics;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class DistributionCachePolicyTests
{
    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    [InlineData(true,true)]
    public void FlagsOnlyRemoveCurrentDistributionsAfterBuild(bool removeSoftware,bool removeSystem)
    {
        var builder=new ServerImageBuild(new NoSsh(),new(){DoNotStoreDistributions=removeSoftware,DoNotStoreSystemDistributions=removeSystem});
        var inputs=new RemoteImageInputs{ServerWithoutInternet=true,Base=new("base.dt"),Platform=new("platform.run"){ContentSha256=new('a',64)},
            Edt=new("edt.tar.gz"){ContentSha256=new('b',64)},RunnerSha256=new('c',64)};
        var plan=builder.Preview(Guid.NewGuid(),inputs);
        JsonDocument Payload(bool after)
        {
            var command=builder.CachePruneCommand(inputs,plan,null,after);
            var encoded=System.Text.RegularExpressions.Regex.Match(command,"python3 - '([^']+)'").Groups[1].Value;
            return JsonDocument.Parse(Convert.FromBase64String(encoded));
        }
        using var before=Payload(false);using var after=Payload(true);
        Assert.Equal(3,before.RootElement.GetProperty("Keep").EnumerateObject().Count());
        Assert.Equal(removeSoftware?0:3,after.RootElement.GetProperty("Keep").EnumerateObject().Count());
        Assert.Equal(JsonValueKind.Null,before.RootElement.GetProperty("SystemKeep").ValueKind);
        Assert.Equal(removeSystem?JsonValueKind.Object:JsonValueKind.Null,after.RootElement.GetProperty("SystemKeep").ValueKind);
    }

    private sealed class NoSsh:IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)=>throw new NotSupportedException();
        public Task UploadAsync(System.IO.Stream source,string remotePath,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string remotePath,System.IO.Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
    [Fact]
    [Trait("Category","Workstation")]
    public async Task LinuxCacheKeepsOnlySelectedContentAndDeletionFlagsClearCurrentDistributions()
    {
        var python="source="+JsonSerializer.Serialize(ServerImageBuild.CachePruneSource)+"\n"+"""
import base64, fcntl, hashlib, json, os, pathlib, subprocess, sys, tempfile, time
with tempfile.TemporaryDirectory(prefix='v8ci-cache-policy-') as tmp:
    root=pathlib.Path(tmp); cache=root/'inputs/software'
    (root/'locks').mkdir(); cache.mkdir(parents=True)
    for name in ['inputs.lock','system-inputs.lock','software-manifest.lock']: (root/'locks'/name).touch()
    def put(relative,data):
        path=cache/relative;path.parent.mkdir(parents=True,exist_ok=True);path.write_bytes(data);return path
    old=put('platform/old/platform.run',b'old platform')
    current=put('platform/current/platform.run',b'current platform')
    edt_old=put('edt/old/edt.tar.gz',b'old edt')
    edt=put('edt/current/edt.tar.gz',b'current edt')
    runner=put('v8-runner/v8-runner',b'runner')
    system_old=put('system/02_SystemPackages/old.deb',b'old package')
    system=put('system/02_SystemPackages/current.deb',b'current package')
    marker=put('system/.v8-ci-managed',b'v8-ci-system-inputs-v1\n')
    base=root/'inputs/project/base/1Cv8.1CD';base.parent.mkdir(parents=True);base.write_bytes(b'user base')
    image=root/'offline-cache/images/receipt.image';image.parent.mkdir(parents=True);image.write_bytes(b'installed image receipt')
    def digest(path): return hashlib.sha256(path.read_bytes()).hexdigest()
    unrelated={'Migrations':[{'Source':str(base),'Destination':str(base)}],'Confirmed':[]}
    obsolete={'Migrations':[{'Source':str(old),'Destination':str(old)}],'Confirmed':[]}
    manifest=cache/'.manifest.json'
    manifest.write_text(json.dumps({'Version':1,'Files':{},'Migrations':{'unrelated':unrelated,'obsolete':obsolete},
        'System':{'entries':[{'path':str(system.relative_to(cache/'system'))}]}}))
    unrelated_receipt=put('.migration-unrelated.json',json.dumps(unrelated).encode())
    obsolete_receipt=put('.migration-obsolete.json',json.dumps(obsolete).encode())
    def run(keep,system_keep,**extra):
        payload=base64.b64encode(json.dumps(dict(Root=str(root),Keep=keep,SystemKeep=system_keep,SystemRevision=None,**extra)).encode()).decode()
        result=subprocess.run([sys.executable,'-c',source,payload],capture_output=True,text=True)
        assert result.returncode==0,result.stderr
        return json.loads(result.stdout)
    keep={str(p):digest(p) for p in (current,edt,runner)}
    # A second build must not remove the selected sources of a registered build.
    status=root/'ci-image-builds/server/project/other/status'
    status.parent.mkdir(parents=True);status.write_text('staging\ttransfer')
    report=run(keep,{str(system):digest(system)})
    assert report['Removed']==[] and old.exists() and edt_old.exists()
    # Expired uploads and interrupted workers must not disable cleanup forever.
    status.write_text('staging\ttransfer')
    os.utime(status,(time.time()-4*3600,)*2)
    report=run(keep,{str(system):digest(system)})
    assert not old.exists() and not edt_old.exists() and not system_old.exists()
    assert current.exists() and edt.exists() and runner.exists() and system.exists()
    assert len(report['Removed'])==4
    assert unrelated_receipt.exists() and not obsolete_receipt.exists()
    assert set(json.loads(manifest.read_text())['Migrations'])=={'unrelated'}
    status.write_text('succeeded\tcomplete')
    with (status.parent/'worker.lock').open('w') as worker:
        fcntl.flock(worker,fcntl.LOCK_EX)
        disposable=put('platform/terminal/platform.run',b'terminal cache')
        run(keep,{str(system):digest(system)})
        assert not disposable.exists(), 'Terminal workers only finishing cleanup do not block it'
    # Interrupted cache publication is disposable too. No stale System record survives.
    partial=put('system/.system-publish/.ready',b'ready')
    partial_payload=put('system/.system-publish/02_SystemPackages/new.deb',b'incomplete cache')
    run(keep,{str(system):digest(system)})
    assert not partial.exists() and not partial_payload.exists()
    # Same version and size, different bytes: remove BEFORE the replacement is uploaded.
    expected=hashlib.sha256(b'new platform!!!!').hexdigest()
    keep[str(current)]=expected
    run(keep,{str(system):digest(system)})
    assert not current.exists()
    current.parent.mkdir(parents=True,exist_ok=True);current.write_bytes(b'new platform!!!!')
    # First checkbox clears platform/EDT/runner, independently of the system checkbox.
    run({}, {str(system):digest(system)})
    assert not current.exists() and not edt.exists() and not runner.exists() and system.exists()
    # Second checkbox clears system distributions too; sources and installed images are untouched.
    run({}, {})
    assert not system.exists() and base.read_bytes()==b'user base' and image.exists()
    assert 'System' not in json.loads(manifest.read_text())
    assert marker.exists()
    # Concurrent terminal workers must agree that the newest completion owns Keep.
    own=root/'ci-image-builds/server/project/own/status';own.parent.mkdir();own.write_text('succeeded\tcomplete')
    disposable=put('platform/newest/platform.run',b'newest cache')
    os.utime(own,(time.time()-10,)*2);os.utime(status,None)
    # Image delivery does not run cache cleanup and cannot elect itself owner.
    run({}, {},OperationId='own',After=True)
    assert not disposable.exists()
    disposable=put('platform/newest/platform.run',b'newest cache')
    (status.parent/'build.sh').touch()
    run({}, {},OperationId='own',After=True)
    assert disposable.exists(), 'Older completion cannot remove newer selected cache'
    status.write_text('failed\ttransfer')
    run({}, {},OperationId='own',After=True)
    assert not disposable.exists(), 'Abandoned staging with build.sh does not own cleanup'
    disposable=put('platform/newest/platform.run',b'newest cache')
    status.write_text('succeeded\tcomplete')
    os.utime(status,(time.time()-20,)*2)
    run({}, {},OperationId='own',After=True)
    assert not disposable.exists()
""";
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","--exec python3 -")
            {UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardError=true})!;
        var errors=process.StandardError.ReadToEndAsync();await process.StandardInput.WriteAsync(python);process.StandardInput.Close();
        await process.WaitForExitAsync();Assert.True(process.ExitCode==0,await errors);
    }
}
