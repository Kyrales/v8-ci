using System.Diagnostics;
using System.Text.Json;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class SimpleSoftwareStorageTests
{
    [Fact]
    [Trait("Category","Workstation")]
    public async Task LinuxMigrationKeepsBytesAndReplayAndPublisherReplacesOneVersion()
    {
        var migration=DockerRecipeTemplate.Render("software-input-migration.py",new Dictionary<string,string>(),false);
        var template=DockerRecipeTemplate.Render("remote-image-build",new Dictionary<string,string>(),false);
        var functions=template[template.IndexOf("copy_file()",StringComparison.Ordinal)..template.IndexOf("state()",StringComparison.Ordinal)]+template[template.IndexOf("physical_directory()",StringComparison.Ordinal)..template.IndexOf("stage=save-inputs",StringComparison.Ordinal)];
        var script="migration="+JsonSerializer.Serialize(migration)+"\nfunctions="+JsonSerializer.Serialize(functions)+"\n"+"""
import base64,hashlib,json,pathlib,subprocess,sys,tempfile
with tempfile.TemporaryDirectory(prefix='simple-software-') as tmp:
    root=pathlib.Path(tmp)
    store=root/'inputs/software'
    store.mkdir(parents=True)
    (store/'.v8-ci-owner').write_text('v8-ci-software-v1\n')
    publication=root/'ci-image-builds'/('1'*32)/('2'*64)/('3'*32)
    publication.mkdir(parents=True)
    (publication/'publication').write_text('warning\n')
    (publication/'finalize.lock').touch()
    content=b'platform selected by user'
    sha=hashlib.sha256(content).hexdigest()
    old=store/'platform/8_5_1_1522'/sha/'platform.run'
    old.parent.mkdir(parents=True);old.write_bytes(content)
    flat=old.parent.parent/'platform.run'
    candidate=dict(Source=str(old),Template=str(flat),ExpectedHash=sha,Marker=str(store/'.v8-ci-owner'),Scope='v8-ci-software-v1')
    script=migration.replace('/srv/v8-ci',str(root))
    def run(mode,payload):
        encoded=base64.b64encode(json.dumps(dict(ClientIdentity='a'*64,Payload=payload)).encode()).decode()
        result=subprocess.run([sys.executable,'-c',script,mode,encoded],capture_output=True,text=True)
        assert result.returncode==0,result.stderr
        return result.stdout
    records=json.loads(run('publish',dict(Candidates=[candidate])))
    assert flat.read_bytes()==content and flat.stat().st_ino==old.stat().st_ino
    assert 'Migrations' in json.loads((store/'.manifest.json').read_text())
    run('cleanup',dict(Migrations=records))
    assert not old.exists() and not old.parent.exists()
    assert 'Migrations' not in json.loads((store/'.manifest.json').read_text())
    inode=flat.stat().st_ino
    assert json.loads(run('publish',dict(Candidates=[])))==[]
    run('cleanup',dict(Migrations=[]))
    assert flat.stat().st_ino==inode and flat.read_bytes()==content
    assert not list(store.glob('.migration*'))
    # Two historical payloads of one version become the one currently selected variant.
    candidates=[]
    for data,preferred in [(b'historical installer',False),(b'currently selected installer',True)]:
        digest=hashlib.sha256(data).hexdigest()
        path=store/'platform/8_3'/digest/'platform.run'
        path.parent.mkdir(parents=True);path.write_bytes(data)
        candidates.append(dict(Source=str(path),Template=str(path.parent.parent/'platform.run'),ExpectedHash=digest,
            Marker=str(store/'.v8-ci-owner'),Scope='v8-ci-software-v1',Preferred=preferred))
    records=json.loads(run('publish',dict(Candidates=candidates)))
    selected_version=store/'platform/8_3/platform.run'
    assert selected_version.read_bytes()==b'currently selected installer'
    assert len({r['Sha256'] for r in records})==1 and len({r['SourceSha256'] for r in records})==2
    selected_version.unlink()
    records=json.loads(run('publish',dict(Candidates=[])))
    assert selected_version.read_bytes()==b'currently selected installer'
    run('cleanup',dict(Migrations=records))
    assert list(selected_version.parent.rglob('platform.run'))==[selected_version]
    # A historical source must not replace the current registered direct selection.
    saved=json.loads((store/'.manifest.json').read_text())
    saved['Files']['platform/8_3/platform.run']=dict(Component='platform',Version='8.3',
        Sha256=hashlib.sha256(selected_version.read_bytes()).hexdigest(),Bytes=selected_version.stat().st_size)
    (store/'.manifest.json').write_text(json.dumps(saved))
    orphan=pathlib.Path(candidates[0]['Source'])
    orphan.parent.mkdir(parents=True);orphan.write_bytes(b'historical installer')
    records=json.loads(run('publish',dict(Candidates=[candidates[0]])))
    assert selected_version.read_bytes()==b'currently selected installer'
    run('cleanup',dict(Migrations=records))
    assert not orphan.exists()
    document=json.loads((store/'.manifest.json').read_text())
    document['Files'][str(flat.relative_to(store))]=dict(Component='platform',Version='8.5.1.1522',Sha256=sha,Bytes=len(content))
    document['System']=dict(entries=[],metadata=dict(retain='system'))
    (store/'.manifest.json').write_text(json.dumps(document))
    (root/'context/inputs').mkdir(parents=True)
    selected=root/'selected.run';selected.write_bytes(b'new selected installer')
    shell='set -euo pipefail\ninputs_base='+str(root/'inputs')+'\ninput_owner='+('a'*64)+'\nprepared=();backups=();promoted=()\n'+functions
    shell+='\npromote '+str(selected)+' '+str(flat)+'\npromote '+str(selected)+' '+str(flat)+'\n'
    shell+='for backup in "${backups[@]}"; do if [[ -n $backup ]]; then rm -f -- "$backup"; fi; done\n'
    subprocess.run(['bash','-c',shell],cwd=root,check=True)
    assert flat.read_bytes()==selected.read_bytes()
    assert list(flat.parent.rglob('platform.run'))==[flat]
    assert not list(flat.parent.glob('.input*'))
    assert json.loads((store/'.manifest.json').read_text())['System']==document['System']
    foreign=flat.parent/'foreign'/ 'platform.run'
    foreign.parent.mkdir();foreign.write_bytes(b'unknown')
    negative=shell[:shell.index('\npromote ')]+'\npromote '+str(selected)+' '+str(foreign)+'\n'
    result=subprocess.run(['bash','-c',negative],cwd=root,capture_output=True,text=True)
    assert result.returncode!=0 and foreign.read_bytes()==b'unknown',result.stderr
    # A registered file whose checksum changed is equally unsafe to replace.
    flat.unlink();flat.write_bytes(b'modified outside v8-ci')
    negative=shell[:shell.index('\npromote ')]+'\npromote '+str(selected)+' '+str(flat)+'\n'
    result=subprocess.run(['bash','-c',negative],cwd=root,capture_output=True,text=True)
    assert result.returncode!=0 and flat.read_bytes()==b'modified outside v8-ci',result.stderr
    # Identical unregistered bytes can be reused without changing their inode.
    foreign.write_bytes(selected.read_bytes());inode=foreign.stat().st_ino
    negative=shell[:shell.index('\npromote ')]+'\npromote '+str(selected)+' '+str(foreign)+'\n'
    subprocess.run(['bash','-c',negative],cwd=root,check=True)
    assert foreign.stat().st_ino==inode
    # Bind mounts pass realpath checks, so simulate the kernel mountinfo record.
    mounts=root/'mountinfo';mounts.write_text('1 0 0:1 / '+str(foreign.parent)+' rw - ext4 /dev/x rw\n')
    mounted=negative.replace("open('/proc/self/mountinfo')",'open('+repr(str(mounts))+')')
    result=subprocess.run(['bash','-c',mounted],cwd=root,capture_output=True,text=True)
    assert result.returncode!=0 and foreign.stat().st_ino==inode,result.stderr
""";
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","--exec python3 -")
            {RedirectStandardInput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true})!;
        await process.StandardInput.WriteAsync(script);process.StandardInput.Close();
        var error=process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();
        Assert.True(process.ExitCode==0,await error);
    }
}
