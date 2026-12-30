using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerAutoCleanTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(3651)]
    public async Task InvalidRetentionNeverContactsServer(int days)
    {
        var ssh = new FakeSsh((_, _) => throw new Exception("Unexpected SSH"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => new ServerAutoClean(ssh, new()).EnsureAsync(days, default));
    }

    [Fact]
    public async Task ExistingTimerIsPreservedWithoutPolicyOrInstallCalls()
    {
        var calls = 0;
        var ssh = new FakeSsh((_, _) => { calls++; return new(0, """[{"Unit":"v8-ci-state-retention.timer","Enabled":true,"Active":true,"Retention":"24h","Calendar":"06,18:00:00","Next":"tomorrow"}]""", ""); });
        var result = await new ServerAutoClean(ssh, new()).EnsureAsync(3, default);
        Assert.Equal(1, calls);
        Assert.Equal("24h", result.Retention);
        Assert.Equal("v8-ci-state-retention.timer", result.Unit);
        Assert.Contains("Срок хранения: 1 дн.", result.Description);
    }

    [Fact]
    public async Task ExistingInactiveTimerBlocksDuplicateInstallation()
    {
        var ssh = new FakeSsh((_, _) => new(0, """[{"Unit":"v8-ci-state-retention.timer","Enabled":false,"Active":false,"Retention":"24h","Calendar":"06,18:00:00","Next":""}]""", ""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ServerAutoClean(ssh, new()).EnsureAsync(3, default));
    }

    [Fact]
    public async Task InstallationUsesExistingPolicyRootsWithoutOverwritingPolicy()
    {
        string? script = null;
        var ssh = new FakeSsh((_, input) =>
        {
            if (input!.Contains("# inspect-auto-clean")) return new(0, "[]", "");
            if (input.Contains("# read-auto-clean-policy")) return new(0, "continuation:\n  managed_state_roots: {one: /srv/one, two: /srv/two}\n", "");
            script = input;
            return new(0, """{"Unit":"new.timer","Enabled":true,"Active":true,"Retention":"72h","Calendar":"06,18:00:00 Europe/Moscow","Next":"tomorrow"}""", "");
        });
        await new ServerAutoClean(ssh, new()).EnsureAsync(3, default);
        Assert.Contains("--root-id", script);
        Assert.Contains("one", script);
        Assert.Contains("two", script);
        Assert.Contains("--dry-run", script);
        Assert.Contains("Europe/Moscow", script);
        Assert.Contains("flock", script);
        Assert.Contains("os.O_EXCL", script);
        Assert.DoesNotContain("docker", script);
    }

    [Fact]
    public async Task MissingPolicyIsBootstrappedWithExplicitContinuationLimits()
    {
        string? script = null;
        var ssh = new FakeSsh((_, input) =>
        {
            if (input!.Contains("# inspect-auto-clean")) return new(0, "[]", "");
            if (input.Contains("# read-auto-clean-policy")) return new(44, "", "");
            script = input;
            return new(1, "", "unit validation failed");
        });
        await Assert.ThrowsAsync<IOException>(() => new ServerAutoClean(ssh, new()).EnsureAsync(3, default));
        Assert.Contains("/auto-clean/exports", Transaction(script!));
        Assert.DoesNotContain("/.v8-ci-auto-clean/", Transaction(script!));
        Assert.Contains("Unit=v8-ci-clean.service", Transaction(script!));
        Assert.Contains("runner_instance_id", script);
        Assert.Contains("process_lease", script);
        Assert.Contains("trusted_tool_roots", script);
        Assert.Contains("max_handoff_file_bytes", script);
        Assert.Contains("systemd-analyze", script);
        Assert.Contains("os.unlink", script);
    }

    [Theory]
    [InlineData(false,"Fri 2026-11-27 18:00:00 MSK",true)]
    [InlineData(true,"Fri 2026-11-27 18:00:00 MSK",false)]
    [InlineData(false,"",false)]
    [InlineData(false,"n/a",false)]
    [InlineData(false,"0",false)]
    [InlineData(false,"garbage",false)]
    [InlineData(false,"Fri 2026-11-27 18:00:00 MSK",true,true)]
    public async Task RealProbeRecognizesEffectiveCleanupAndRejectsAnotherPolicy(bool preview,string next,bool active,bool conflict=false)
    {
        string? probe = null;
        var ssh = new FakeSsh((_, input) => { probe = input; return new(0,"[]",""); });
        await new ServerAutoClean(ssh,new()).InspectAsync(default);
        var shim = """
            def managed_roots(policy_path,root_id=None,retention='24h'):
                return [os.path.realpath('/another/state' if not CONFLICT and policy_path.startswith('/another/') else '/srv/v8-ci')]
            def checked(*args):
                if 'list-unit-files' in args: return 'v8-ci-state-retention.timer enabled enabled\nother.timer enabled enabled'
                name=args[2]
                if '--property=Triggers' in args: return name.replace('.timer','.service')
                if '--property=NextElapseUSecRealtime' in args: return NEXT
                if name.endswith('.service'):
                    policy_path=policy if name.startswith('v8-ci-state') else '/another/policy.yaml'
                    return 'ExecStart='+binary+' --policy '+policy_path+' clean --older-than 24h'+PREVIEW
                return 'OnCalendar=06,18:00:00'
            def run(*args):
                class Result: pass
                result=Result(); result.stdout='enabled' if 'is-enabled' in args else 'active'
                return result
            """;
        shim=shim.Replace("NEXT",System.Text.Json.JsonSerializer.Serialize(next)).Replace("PREVIEW",preview ? "' --dry-run'" : "''")
            .Replace("CONFLICT",conflict ? "True" : "False");
        var executable = probe!.Replace("# inspect-auto-clean",shim + "\n# inspect-auto-clean");
        if (conflict)
        {
            Assert.Contains("Conflicting cleanup schedule", Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => RunPython(executable)).Message);
            return;
        }
        var result = System.Text.Json.JsonSerializer.Deserialize<ServerAutoCleanStatus[]>(RunPython(executable));
        var status = Assert.Single(result!);
        Assert.Equal("v8-ci-state-retention.timer",status.Unit);
        Assert.Equal("24h",status.Retention);
        Assert.Equal(active,status.Active);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealInstallRollsBackNewFilesWhenUnitValidationOrActivationFails(bool activation)
    {
        string? install = null;
        var ssh = new FakeSsh((_,input) =>
        {
            if (input!.Contains("# inspect-auto-clean")) return new(0,"[]","");
            if (input.Contains("# read-auto-clean-policy")) return new(44,"","");
            install=input; return new(1,"","expected failure");
        });
        await Assert.ThrowsAsync<IOException>(() => new ServerAutoClean(ssh,new()).EnsureAsync(3,default));
        var harness = """
            import tempfile,sys,types,os,json,hashlib
            sys.modules['fcntl']=types.SimpleNamespace(LOCK_EX=1,LOCK_NB=2,flock=lambda *args:None)
            with tempfile.TemporaryDirectory() as root:
                root=root.replace('\\','/')
                script=SCRIPT.replace('/srv/v8-ci',root+'/state').replace('/run/lock',root+'/lock').replace('/etc/systemd/system/',root+'/units/')
                os.makedirs(root+'/units')
                cutoff=script.index('import fcntl,hashlib,tempfile')
                namespace={}
                exec(script[:cutoff],namespace)
                namespace['payload']['policyHash']=hashlib.sha256(namespace['payload']['policyText'].encode()).hexdigest()
                calls=[]
                def checked(*args):
                    calls.append(args)
                    if args[0]=='systemd-analyze' and not ACTIVATION: raise RuntimeError('verify failed')
                    if args[0]=='systemctl' and 'enable' in args: raise RuntimeError('activation failed')
                    return ''
                namespace['checked']=checked
                namespace['inspect']=lambda:[]
                namespace['run']=lambda *args:None
                try: exec(script[cutoff:],namespace)
                except RuntimeError as e:
                    assert 'failed' in str(e),str(e)
                else: raise AssertionError('failure was not propagated')
                assert not os.path.exists(root+'/state/policy.yaml')
                assert not os.listdir(root+'/units')
                assert any('--dry-run' in args for args in calls)
                assert any('systemd-analyze' in args for args in calls)
                if ACTIVATION: assert any('enable' in args for args in calls)
                print('passed')
            """;
        harness=harness.Replace("SCRIPT",System.Text.Json.JsonSerializer.Serialize(Transaction(install!))).Replace("ACTIVATION",activation ? "True" : "False");
        Assert.Equal("passed",RunPython(harness).Trim());
    }

    [Fact]
    public async Task RealInstallRechecksTimerUnderLockBeforeCreatingPolicy()
    {
        string? install = null;
        var ssh = new FakeSsh((_,input) =>
        {
            if (input!.Contains("# inspect-auto-clean")) return new(0,"[]","");
            if (input.Contains("# read-auto-clean-policy")) return new(44,"","");
            install=input; return new(1,"","captured");
        });
        await Assert.ThrowsAsync<IOException>(() => new ServerAutoClean(ssh,new()).EnsureAsync(3,default));
        var harness = """
            import tempfile,sys,types,os,json
            sys.modules['fcntl']=types.SimpleNamespace(LOCK_EX=1,LOCK_NB=2,flock=lambda *args:None)
            with tempfile.TemporaryDirectory() as root:
                root=root.replace('\\','/')
                script=SCRIPT.replace('/srv/v8-ci',root+'/state').replace('/run/lock',root+'/lock')
                cutoff=script.index('import fcntl,hashlib,tempfile')
                namespace={}
                exec(script[:cutoff],namespace)
                namespace['inspect']=lambda:[dict(Unit='legacy.timer',Enabled=True,Active=True,Retention='24h',Calendar='06,18:00:00',Next='tomorrow')]
                try: exec(script[cutoff:],namespace)
                except SystemExit as e: assert e.code==0
                else: raise AssertionError('existing timer was not returned')
                assert not os.path.exists(root+'/state/policy.yaml')
            """;
        var result=RunPython(harness.Replace("SCRIPT",System.Text.Json.JsonSerializer.Serialize(Transaction(install!))));
        Assert.Contains("legacy.timer",result);
        Assert.Contains("24h",result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTimerMigrationPreservesPolicyAndRollsBackBeforeDisablingLegacy(bool fail)
    {
        string? install=null;
        var ssh=new FakeSsh((_,input)=>
        {
            if(input!.Contains("# inspect-auto-clean")) return new(0,"[]","");
            if(input.Contains("# read-auto-clean-policy")) return new(0,"continuation:\n  managed_state_roots: {primary: /srv/v8-ci}\n","");
            install=input; return new(1,"","captured");
        });
        await Assert.ThrowsAsync<IOException>(()=>new ServerAutoClean(ssh,new()).EnsureAsync(3,default));
        var harness="""
import tempfile,sys,types,os,json,hashlib
sys.modules['fcntl']=types.SimpleNamespace(LOCK_EX=1,LOCK_NB=2,flock=lambda *args:None)
with tempfile.TemporaryDirectory() as root:
 root=root.replace('\\','/')
 script=SCRIPT.replace('/srv/v8-ci',root+'/state').replace('/run/lock',root+'/lock').replace('/etc/systemd/system/',root+'/units/')
 os.makedirs(root+'/units');os.makedirs(root+'/state')
 boundary=script.index('import fcntl,hashlib,tempfile'); ns={};exec(script[:boundary],ns)
 payload=ns['payload']; assert payload['unit']=='v8-ci-clean'
 with open(ns['policy'],'w',newline='') as f:f.write(payload['policyText'])
 payload['policyHash']=hashlib.sha256(payload['policyText'].encode()).hexdigest()
 old=ns['legacy_unit']+'.timer'; calls=[]; enabled=False
 def status(unit):return dict(Unit=unit,Enabled=True,Active=True,Retention='24h',Calendar='custom',Next='tomorrow')
 def inspect():return [status(old)]+([status('v8-ci-clean.timer')] if enabled else [])
 def checked(*args):
  global enabled
  calls.append(args)
  if 'cat' in args:return payload['service'] if args[2].endswith('.service') else payload['timer'].replace('v8-ci-clean',ns['legacy_unit'])
  if 'is-active' in args:return 'inactive'
  if 'enable' in args:
   if FAIL:raise RuntimeError('activation failed')
   enabled=True
  return ''
 ns['inspect']=inspect;ns['checked']=checked;ns['run']=lambda *args:types.SimpleNamespace(stdout='inactive')
 try:exec(script[boundary:],ns)
 except RuntimeError as error:assert FAIL and 'activation failed' in str(error),str(error)
 else:assert not FAIL,'Expected activation failure'
 assert open(ns['policy']).read()==payload['policyText'],'Policy changed during migration'
 disabled=[call for call in calls if 'disable' in call and old in call]
 if FAIL:
  assert not disabled,'Old timer disabled before replacement verified'
  assert not os.listdir(root+'/units'),'New units not rolled back'
 else:assert disabled,'Matching previous timer remains enabled'
 print('passed')
""";
        Assert.Contains("passed",RunPython(harness.Replace("SCRIPT",System.Text.Json.JsonSerializer.Serialize(Transaction(install!))).Replace("FAIL",fail?"True":"False")));
    }

    private static string Transaction(string launcher)
    {
        var worker=System.Text.Json.JsonSerializer.Deserialize<string>(launcher.Split('\n')[0]["worker=".Length..])!;
        return System.Text.Json.JsonSerializer.Deserialize<string>(worker.Split('\n')[0]["transaction=".Length..])!;
    }

    [Theory]
    [InlineData("24h","1")]
    [InlineData("72h","3")]
    [InlineData("25h","25h")]
    public void ExistingRetentionDisplaysActualDaysOrActualDuration(string retention,string display) =>
        Assert.Equal(display,new ServerAutoCleanStatus("unit",true,true,retention,"","next").RetentionDaysDisplay);

    [Fact]
    public async Task PolicyReadPreservesCrLfBytes()
    {
        string? read=null;
        var ssh=new FakeSsh((_,input) =>
        {
            if (input!.Contains("# inspect-auto-clean")) return new(0,"[]","");
            read=input; return new(45,"","");
        });
        await Assert.ThrowsAsync<IOException>(()=>new ServerAutoClean(ssh,new()).EnsureAsync(3,default));
        var script="import tempfile,os,sys\nsys.stdout.reconfigure(newline='')\nfd,path=tempfile.mkstemp()\nos.write(fd,b'line1\\r\\nline2\\r\\n')\nos.close(fd)\n"+
            "source="+System.Text.Json.JsonSerializer.Serialize(read)+"\nsource=source.replace('policy=','unused=',1)\npolicy=path\ntry: exec(source)\nfinally: os.unlink(path)\n";
        Assert.Equal("line1\r\nline2\r\n",RunPython(script));
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task SystemdWorkerCompletesAndWritesReceiptAfterLauncherLosesConnection()
    {
        string? launcher=null;
        var ssh=new FakeSsh((_,input) =>
        {
            if (input!.Contains("# inspect-auto-clean")) return new(0,"[]","");
            if (input.Contains("# read-auto-clean-policy")) return new(44,"","");
            launcher=input; return new(1,"","captured");
        });
        await Assert.ThrowsAsync<IOException>(()=>new ServerAutoClean(ssh,new()).EnsureAsync(3,default));
        var harness="""
            import tempfile,os,sys,subprocess,json,types
            with tempfile.TemporaryDirectory() as root:
                root=root.replace('\\','/')
                script=SCRIPT.replace("path='/run/'","path="+repr(root+'/'))
                split=script.rindex('\nimport os,sys,json,subprocess')+1
                namespace={}
                exec(script[:split],namespace)
                worker=namespace['worker']
                boundary=worker.index('import os,sys,json,io,contextlib,signal')
                namespace['worker']='transaction='+repr("import time\ntime.sleep(0.1)\nprint('committed')")+'\n'+worker[boundary:]
                children=[]
                original=subprocess.run
                def dispatch(args,**kwargs):
                    if args[0]=='systemd-run':
                        assert '--wait' in args and '--collect' in args
                        assert '--property=RuntimeMaxSec=180' in args
                        assert '--property=TimeoutStopSec=60' in args
                        assert not os.path.exists(root+'/state/policy.yaml')
                        children.append(subprocess.Popen(args[-2:],stdout=subprocess.DEVNULL,stderr=subprocess.PIPE))
                        raise ConnectionResetError('SSH disconnected')
                    return types.SimpleNamespace(stdout='active')
                subprocess.run=dispatch
                try:
                    try: exec(script[split:],namespace)
                    except ConnectionResetError: pass
                    else: raise AssertionError('disconnect did not propagate')
                finally: subprocess.run=original
                child=children[0]
                _,error=child.communicate(timeout=10)
                assert child.returncode==0,error
                path=root+'/'+namespace['job']+'.py'
                assert not os.path.exists(path)
                with open(path+'.result') as f: receipt=json.load(f)
                assert receipt['Succeeded'],receipt
                assert receipt['Output']=='committed\n'
                print('passed')
            """;
        Assert.Equal("passed",RunPython(harness.Replace("SCRIPT",System.Text.Json.JsonSerializer.Serialize(launcher)),
            runOnLinux: true).Trim());
    }

    private static string RunPython(string script, bool runOnLinux = false)
    {
        var start = runOnLinux && OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo("wsl.exe", "-d Ubuntu --exec python3 -")
            : new System.Diagnostics.ProcessStartInfo("python", "-");
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        using var process=System.Diagnostics.Process.Start(start)!;
        process.StandardInput.Write(script);
        process.StandardInput.Close();
        var output=process.StandardOutput.ReadToEnd();
        var error=process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30000),"Python test timed out");
        Assert.True(process.ExitCode==0,error);
        return output;
    }

    private sealed class FakeSsh(Func<string, string?, ServerCommandResult> run) : IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null) => Task.FromResult(run(command, standardInput));
        public Task UploadAsync(Stream source, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string path, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }
}
