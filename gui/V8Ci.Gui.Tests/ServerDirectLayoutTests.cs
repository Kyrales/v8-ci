using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerDirectLayoutTests
{
    [Fact]
    [Trait("Category","Workstation")]
    public async Task HistoryLimitSelectsNewestMetadataAcrossLegacyAndReadableProjects()
    {
        var history=(string)typeof(ServerDirectRun).GetField("List",BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!;
        var script="history="+JsonSerializer.Serialize(history)+"\n"+"""
import json,pathlib,subprocess,sys,tempfile,uuid
with tempfile.TemporaryDirectory(prefix='v8ci-direct-history-limit-') as temporary:
 home=pathlib.Path(temporary)/'direct';legacy=home/('f'*64);readable=home/'a-project'
 legacy.mkdir(parents=True);readable.mkdir()
 (readable/'.project.json').write_text(json.dumps({'identity':'C:/PROJECT'}))
 def create(project,name,submitted):
  folder=project/name;folder.mkdir();config=folder/'workspace/v8ci.json'
  entry={'Version':1,'Id':str(uuid.uuid4()),'Root':str(folder),'ConfigurationPath':str(config),
   'Pipeline':'ci','Profile':'file','PolicyPath':str(folder/'policy.json'),'SubmittedUnixMs':submitted}
  (folder/'submission.json').write_text(json.dumps(entry));return folder
 for index in range(128): create(legacy,str(uuid.uuid4()),index+1)
 newest=create(readable,'2026-12-04_12-00-00',1000)
 run=newest/'workspace/build/v8-ci'/str(uuid.uuid4());run.mkdir(parents=True)
 (run/'run.json').write_text(json.dumps({'lifecycle':{'phase':'terminal'},'terminal_exit':'success'}))
 p={'project':str(legacy),'home':str(home),'identity':'C:/PROJECT'}
 result=subprocess.run([sys.executable,'-c','import json\np='+repr(p)+'\n'+history],capture_output=True,text=True)
 assert result.returncode==0,result.stderr
 entries=json.loads(result.stdout)
 assert len(entries)==128
 assert entries[0]['Root']==str(newest),'Newest readable run omitted by legacy directory ordering'
 assert entries[0]['Summary']['Terminal']=='success'
 assert [entry['SubmittedUnixMs'] for entry in entries]==[1000]+list(range(128,1,-1))
""";
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","--exec python3 -")
            {RedirectStandardInput=true,RedirectStandardError=true,RedirectStandardOutput=true,UseShellExecute=false,CreateNoWindow=true})!;
        await process.StandardInput.WriteAsync(script);process.StandardInput.Close();
        var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(process.ExitCode==0,await error);await output;
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task LegacyResourceRequiresMigrationBeforeReadableRootCanBeUsed()
    {
        string Script(string name)=>(string)typeof(ServerDirectRun).GetField(name,BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!;
        var script="allocation="+JsonSerializer.Serialize(Script("AllocateDirectory")+"\n"+Script("AllocateLockDirectories"))+"\n"+"""
import hashlib,json,pathlib,subprocess,sys,tempfile
with tempfile.TemporaryDirectory(prefix='v8ci-direct-lock-transition-') as temporary:
 root=pathlib.Path(temporary); home=root/'locks/direct'; legacy=root/'direct-locks'
 identity='C:/PROJECT/SHARED-LOCKS'
 old=legacy/hashlib.sha256(identity.encode()).hexdigest(); old.mkdir(parents=True)
 (old/'resource.lock').write_text('preserve inode')
 inode=(old/'resource.lock').stat().st_ino
 p={'home':str(home),'legacyHome':str(legacy),'identities':[identity]}
 def invoke():
  return subprocess.run([sys.executable,'-c','import json\np='+repr(p)+'\n'+allocation],capture_output=True,text=True)
 blocked=invoke()
 assert blocked.returncode!=0 and 'legacy direct locks require migration' in blocked.stderr,blocked.stderr
 assert not home.exists() or not list(home.glob('*/.resource.json')), 'Allocated a split resource identity'
 # Idle migration retains the old directory and lock inode under its new name.
 new=home/'shared-locks';new.parent.mkdir(parents=True,exist_ok=True);old.rename(new)
 (new/'.resource.json').write_text(json.dumps({'identity':identity}))
 accepted=invoke();assert accepted.returncode==0,accepted.stderr
 assert json.loads(accepted.stdout)[identity]==str(new)
 assert (new/'resource.lock').stat().st_ino==inode
 # Even an already allocated new path must not bypass a reappearing legacy root.
 old.mkdir()
 assert invoke().returncode!=0
 old.rmdir();old.symlink_to(root/'missing',target_is_directory=True)
 assert invoke().returncode!=0
""";
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","--exec python3 -")
            {RedirectStandardInput=true,RedirectStandardError=true,RedirectStandardOutput=true,UseShellExecute=false,CreateNoWindow=true})!;
        await process.StandardInput.WriteAsync(script);process.StandardInput.Close();
        var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(process.ExitCode==0,await error);await output;
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task LinuxReservationSeparatesCollisionsAndPreservesLegacyHistoryAndGate()
    {
        string Script(string name)=>(string)typeof(ServerDirectRun).GetField(name,BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!;
        var script="prepare="+JsonSerializer.Serialize(Script("Prepare").Replace("datetime.datetime.now(datetime.timezone.utc)","datetime.datetime(2026,12,4,12,0,0)"))+"\n"+
            "allocate="+JsonSerializer.Serialize(Script("AllocateDirectory"))+"\n"+
            "history="+JsonSerializer.Serialize(Script("List"))+"\n"+
            "read_script="+JsonSerializer.Serialize(Script("Read"))+"\n"+
            "cancel_script="+JsonSerializer.Serialize(Script("Cancel"))+"\n"+"""
import os,json,pathlib,subprocess,sys,tempfile,uuid,concurrent.futures,fcntl
with tempfile.TemporaryDirectory(prefix='v8ci-direct-readable-') as temporary:
 home=pathlib.Path(temporary)/'direct'; legacy=home/('a'*64)
 legacy.mkdir(parents=True)
 parameters={'home':str(home),'name':'Same project','identity':'C:/A/PROJECT','legacy':str(legacy)}
 def invoke(code,p,check=True):
  result=subprocess.run([sys.executable,'-c','import json\np='+repr(p)+'\n'+code],capture_output=True,text=True)
  if check: assert result.returncode==0,result.stderr
  return result
 def reserve(p):return pathlib.Path(json.loads(invoke(prepare,p).stdout))
 fresh_legacy=home/('d'*64)
 fresh=reserve(dict(parameters,name='Fresh project',identity='C:/FRESH',legacy=str(fresh_legacy)))
 assert (fresh.parent/'.launch.lock').is_file()
 assert not fresh_legacy.exists(),'Fresh project created an opaque hash directory'
 with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
  roots=list(pool.map(lambda _:reserve(parameters),range(12)))
 assert len(set(roots))==12
 assert {root.parent.name for root in roots}=={'Same-project'}
 assert roots[0].name.startswith('2026-12-04_12-00-00')
 project=roots[0].parent
 assert os.path.samefile(project/'.launch.lock',legacy/'.launch.lock')
 # A prior GUI's old gate must block the new launcher before reservation.
 with open(legacy/'.launch.lock','a') as gate:
  fcntl.flock(gate,fcntl.LOCK_EX)
  blocked=invoke(prepare,parameters,False)
  assert blocked.returncode!=0 and 'BlockingIOError' in blocked.stderr
 other=reserve(dict(parameters,identity='D:/B/PROJECT',legacy=str(home/('b'*64))))
 assert other.parent.name=='Same-project-2'
 renamed=reserve(dict(parameters,name='Renamed project'))
 assert renamed.parent==project
 lock_code=allocate+"\nprint(json.dumps(str(allocate(pathlib.Path(p['home']),p['name'],p['identity'],'.resource.json'))))\n"
 lock_home=pathlib.Path(temporary)/'locks/direct'
 a={'home':str(lock_home),'name':'locks','identity':'C:/ONE/locks'}
 first=json.loads(invoke(lock_code,a).stdout)
 second=json.loads(invoke(lock_code,dict(a,identity='C:/TWO/locks')).stdout)
 assert first!=second and second.endswith('/locks-2')
 assert json.loads(invoke(lock_code,dict(a,name='other label')).stdout)==first
 def submission(root):
  (root/'workspace').mkdir()
  config=root/'workspace/v8ci.json'; config.write_text('{}')
  item={'Version':1,'Id':str(uuid.uuid4()),'Root':str(root),'ConfigurationPath':str(config),'Pipeline':'ci','Profile':'file','PolicyPath':str(root/'policy.json')}
  (root/'submission.json').write_text(json.dumps(item))
  return item
 new=submission(roots[0]); old_root=legacy/str(uuid.uuid4());old_root.mkdir();old=submission(old_root)
 unrelated=submission(other)
 items=json.loads(invoke(history,dict(parameters,project=str(legacy))).stdout)
 assert {item['Root'] for item in items}=={str(roots[0]),str(old_root)}
 stat=pathlib.Path('/proc',str(os.getpid()),'stat').read_text().split(') ',1)[1].split()[19]
 for item in [new,old]:
  root=pathlib.Path(item['Root']);(root/'process.json').write_text(json.dumps({'pid':os.getpid(),'start':stat}))
  p={'root':str(root),'config':item['ConfigurationPath'],'project':str(legacy),'identity':parameters['identity']}
  assert json.loads(invoke(read_script,p).stdout)['active']
  invoke(cancel_script,p); assert (root/'cancel').is_file()
 foreign={'root':unrelated['Root'],'config':unrelated['ConfigurationPath'],'project':str(legacy),'identity':parameters['identity']}
 assert invoke(read_script,foreign,False).returncode!=0
 assert invoke(cancel_script,foreign,False).returncode!=0
 # Symlink names and stale unidentified directories cannot be adopted.
 (home/'redirect').symlink_to(project,target_is_directory=True)
 assert reserve(dict(parameters,name='redirect',identity='third',legacy=str(home/('c'*64)))).parent.name=='redirect-2'
print('direct fixture passed')
""";
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","--exec python3 -")
            {RedirectStandardInput=true,RedirectStandardError=true,RedirectStandardOutput=true,UseShellExecute=false,CreateNoWindow=true})!;
        await process.StandardInput.WriteAsync(script);process.StandardInput.Close();
        var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(process.ExitCode==0,await error);
        Assert.Contains("direct fixture passed",await output);
    }
}
