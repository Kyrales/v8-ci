using System.IO;
using System.Diagnostics;
using System.Text.Json;
using V8Ci.Gui.Servers;
namespace V8Ci.Gui.Tests;
[Trait("Category","Workstation")]
public sealed class ServerDirectCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false,true)]
    public async Task MatchingLegacyInstallationMigratesOnlyAfterFixedTimerVerified(bool failure,bool differentUser=false)
    {
        string? launcher=null;
        await ServerDirectCleanup.EnsureAsync(new CaptureSsh(input=>launcher=input),new(){Username="runner"},3,default);
        var worker=JsonSerializer.Deserialize<string>(launcher!.Split('\n')[0]["worker=".Length..])!;
        var transaction=JsonSerializer.Deserialize<string>(worker.Split('\n')[0]["transaction=".Length..])!;
        var harness="source="+JsonSerializer.Serialize(transaction)+"\nfailure="+(failure?"True":"False")+"\ndifferent="+(differentUser?"True":"False")+"\n"+"""
import tempfile,pathlib,subprocess,types,os
with tempfile.TemporaryDirectory() as temp:
 root=pathlib.Path(temp); (root/'etc/v8-ci').mkdir(parents=True); (root/'etc/systemd/system').mkdir(parents=True); (root/'run/lock').mkdir(parents=True)
 source=source.replace('/etc/',str(root/'etc')+'/').replace('/run/lock/',str(root/'run/lock')+'/')
 # Extract actual payload before applying installation, simulating a previous hashed installation.
 boundary=source.index('import os,pathlib,subprocess,tempfile')
 namespace={}; exec(source[:boundary],namespace); p=namespace['p']
 assert p['unit']=='v8-ci-direct-clean',p['unit']
 assert pathlib.Path(p['scriptPath']).name=='direct-clean.py',p['scriptPath']
 old='v8-ci-direct-clean-'+'a'*16
 oldscript=root/'etc/v8-ci'/(old+'.py'); oldscript.write_text(p['script'])
 oldservice=p['service'].replace('direct-clean.py',old+'.py')
 if different:oldservice=oldservice.replace('User=runner','User=another')
 calls=[]
 def run(args,**kwargs):
  calls.append(tuple(args))
  if 'list-unit-files' in args: output=old+'.timer enabled enabled'
  elif '--property=Triggers' in args: output=old+'.service'
  elif 'cat' in args: output=oldservice if args[2].endswith('.service') else p['timer'].replace(p['unit'],old)
  elif 'is-active' in args and args[-1]=='v8-ci-direct-clean.timer' and failure: return types.SimpleNamespace(returncode=1,stdout='',stderr='activation failed')
  elif 'is-active' in args and args[-1]==old+'.service': output='inactive'
  else: output='active'
  return types.SimpleNamespace(returncode=0,stdout=output,stderr='')
 subprocess.run=run
 try: exec(source[boundary:],namespace)
 except RuntimeError as error:
  assert (failure and 'activation failed' in str(error)) or (different and 'Conflicting' in str(error)),str(error)
 else: assert not failure and not different,'Failure did not propagate'
 disabled=[call for call in calls if 'disable' in call and call[-1]==old+'.timer']
 if failure or different:
  assert not disabled,'Old timer disabled before replacement verified'
  assert not pathlib.Path(p['scriptPath']).exists(),'Failed replacement not rolled back'
 else:
  assert disabled,'Matching old timer remains enabled'
  verify=next(i for i,call in enumerate(calls) if 'is-active' in call and call[-1]=='v8-ci-direct-clean.timer')
  disable=next(i for i,call in enumerate(calls) if 'disable' in call and call[-1]==old+'.timer')
  assert verify<disable,'Old timer disabled before verification'
  assert pathlib.Path(p['scriptPath']).read_text()==p['script']
  try:exec(source[boundary:],namespace)
  except SystemExit as result:assert result.code==0
 assert oldscript.exists(),'Rollback helper removed'
 print('passed')
""";
        await RunLinux(harness);
    }

    private sealed class CaptureSsh(Action<string> capture):IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {capture(standardInput!); return Task.FromResult(new ServerCommandResult(0,"",""));}
        public Task UploadAsync(Stream source,string path,CancellationToken ct)=>throw new NotSupportedException();
        public Task DownloadAsync(string path,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
    private static async Task RunLinux(string harness)
    {
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","--user root --exec python3 -"){RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false})!;
        await process.StandardInput.WriteAsync(harness); process.StandardInput.Close();
        var output=await process.StandardOutput.ReadToEndAsync(); var error=await process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync();
        Assert.True(process.ExitCode==0,error+output); Assert.Contains("passed",output);
    }

    [Fact]
    public async Task SweepRetiresReadableAndLegacyTerminalSubmissionsButPreservesUnconfirmedFolders()
    {
        var harness="sweep="+JsonSerializer.Serialize(ServerDirectCleanup.Sweep)+"\n"+"""
import tempfile,pathlib,json,uuid,time,subprocess,sys,types,os,fcntl
with tempfile.TemporaryDirectory() as temp:
 root=pathlib.Path(temp).resolve()/'direct'; root.mkdir()
 def submission(project,name,valid=True,exact=True):
  folder=root/project/name; (folder/'workspace').mkdir(parents=True)
  config=folder/'workspace'/'v8ci.yaml'; config.write_text('')
  policy=folder/'policy.yaml'; policy.write_text('')
  (folder/'exit.txt').write_text('0')
  (folder/'submission.json').write_text(json.dumps(dict(Version=1,Id=str(uuid.uuid4()) if valid else 'invalid',Root=str(folder) if exact else str(root),SubmittedUnixMs=0,ConfigurationPath=str(config),PolicyPath=str(policy))))
  return folder
 readable=submission('Example-project','2026-12-04_12-30-10')
 (readable.parent/'.project.json').write_text(json.dumps({'identity':'C:/Projects/example'}))
 foreign=submission('000-foreign','2026-12-04_12-30-10')
 (foreign.parent/'.project.json').write_text(json.dumps({'identity':'C:/Projects/foreign'}))
 os.chown(foreign.parent,65534,65534)
 unrecognized=submission('001-unknown','2026-12-04_12-30-10');unrecognized.parent.chmod(0o555)
 malformed=submission('002-malformed','2026-12-04_12-30-10');(malformed.parent/'.project.json').write_text('{"identity":42}')
 denied=submission('003-denied','2026-12-04_12-30-10');(denied.parent/'.project.json').write_text(json.dumps({'identity':'C:/Projects/denied'}))
 redirected=submission('004-redirected','2026-12-04_12-30-10');(redirected.parent/'.project.json').write_text(json.dumps({'identity':'C:/Projects/redirected'}))
 target=root/'unrelated';target.write_text('preserve');os.symlink(target,redirected.parent/'.launch.lock')
 legacy=submission('a'*64,str(uuid.uuid4()))
 # Legacy folder ID must match its metadata; readable folders carry the UUID separately.
 data=json.loads((legacy/'submission.json').read_text()); data['Id']=legacy.name; (legacy/'submission.json').write_text(json.dumps(data))
 invalid=submission('Example-project','2026-12-04_12-30-11',False)
 wrong=submission('Example-project','2026-12-04_12-30-12',exact=False)
 unknown=submission('Example-project','unknown')
 active=submission('Example-project','2026-12-04_12-30-13')
 active_lock=open(active/'worker.lock','a');fcntl.flock(active_lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
 linked=submission('Example-project','2026-12-04_12-30-14');os.symlink(root,linked/'link')
 mismatched=submission('b'*64,str(uuid.uuid4()))
 os.getuid=lambda:root.stat().st_uid
 original_open=os.open
 def opening(path,*args,**kwargs):
  if pathlib.Path(path)==denied.parent/'.launch.lock':raise PermissionError('fixture denied')
  return original_open(path,*args,**kwargs)
 os.open=opening
 original=subprocess.run
 subprocess.run=lambda *args,**kwargs:types.SimpleNamespace(returncode=0)
 try: exec(sweep,dict(ROOT=str(root),BINARY='unused',DAYS=1))
 finally: subprocess.run=original;os.open=original_open
 assert not readable.exists(),'Readable terminal folder was not retired'
 assert not legacy.exists(),'Legacy terminal folder was not retired'
 assert all(path.exists() for path in (invalid,wrong,unknown,active,linked,mismatched)),'Unconfirmed or active folder removed'
 active_lock.close()
 for folder in (foreign,unrecognized,malformed,denied):
  assert folder.exists(),'Unconfirmed project submission removed: '+str(folder)
  assert not (folder.parent/'.launch.lock').exists(),'Unconfirmed project was mutated: '+str(folder)
 assert redirected.exists() and target.read_text()=='preserve','Redirected project lock followed'
 print('passed')
""";
        using var process=Process.Start(new ProcessStartInfo("wsl.exe","--user root --exec python3 -"){RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false})!;
        await process.StandardInput.WriteAsync(harness); process.StandardInput.Close();
        var output=await process.StandardOutput.ReadToEndAsync(); var error=await process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync();
        Assert.True(process.ExitCode==0,error+output); Assert.Contains("passed",output);
    }
}
