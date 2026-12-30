using System.Diagnostics;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class UninstallApplyTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ReplacedFileAndRedirectedParentArePreserved()
    {
        var source = DockerRecipeTemplate.Render("uninstall-files.py", new Dictionary<string, string>(), false);
        var harness = "source=" + JsonSerializer.Serialize(source) + "\n" + """
import hashlib, json, os, pathlib, subprocess, sys, tempfile, uuid
api={}
exec(source, api)
with tempfile.TemporaryDirectory(dir=pathlib.Path.home()) as location:
 root=pathlib.Path(location)
 api['RUN_RECOVERY']=str(root/'recovery')
 with api['storage_gate']() as fd:
  assert os.fstat(fd).st_ino==os.stat('/srv').st_ino
  assert subprocess.check_output([sys.executable,'-c','import os,sys; print(os.fstat(int(sys.argv[1])).st_ino)',
      str(fd)],pass_fds=(fd,),text=True).strip()==str(os.stat('/srv').st_ino)
 assert list(api['walk_tree'](str(root/'absent')))==[]
 gate=root/'layout.lock'
 gate.touch()
 gates={str(gate):api['file_identity'](str(gate))}
 with subprocess.Popen([sys.executable,'-c',
                        'import sys; handle=open(sys.argv[1]); print("ready",flush=True); sys.stdin.read()',str(gate)],
                       stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True) as worker:
  assert worker.stdout.readline().strip()=='ready'
  try:
   api['assert_no_legacy_lock_users'](gates)
  except ValueError:
   pass
  else:
   raise AssertionError('open lock was accepted')
  finally:
   worker.stdin.close()
 api['assert_no_legacy_lock_users'](gates)
 parent=root/'directories'; parent.mkdir()
 mounted=parent/'bound'; mounted.mkdir()
 unmounted=parent/'ordinary'; unmounted.mkdir()
 api['remove_empty_folders']({str(p):str(parent) for p in (mounted,unmounted)},[str(mounted)])
 assert mounted.is_dir() and not unmounted.exists()
 installed=root/'install'; installed.mkdir(mode=0o700)
 binary=installed/'v8-ci'; binary.write_bytes(b'\x7fELFv8-ci 0.2.3'); binary.chmod(0o755)
 policy=installed/'policy.yaml'; policy.write_bytes(b'policy created by v8-ci')
 expected_policy=hashlib.sha256(policy.read_bytes()).hexdigest()
 api['systemctl']=lambda *args: ''
 installed_files=api['installation_inventory'](str(binary),str(policy),expected_policy,set())
 assert set(installed_files)=={str(binary),str(policy)},installed_files
 policy.write_bytes(b'user policy')
 installed_files=api['installation_inventory'](str(binary),str(policy),expected_policy,{'v8-ci-clean.service'})
 assert set(installed_files)=={str(binary)},installed_files
 def other_service(*args):
  return 'external-worker.service enabled' if args[0]=='list-unit-files' else f'ExecStart={binary} --policy other.yaml clean'
 api['systemctl']=other_service
 assert api['has_other_service'](str(binary),str(policy),{'v8-ci-clean.service'})
 direct=root/'direct'
 project=direct/('c'*64)
 run=project/str(uuid.uuid4())
 workspace=run/'workspace'; workspace.mkdir(parents=True)
 (workspace/'config.yaml').write_text('config')
 (run/'policy.yaml').write_text('policy')
 (run/'exit.txt').write_text('0')
 (run/'submission.json').write_text(json.dumps(dict(Version=1,Id=run.name,Root=str(run),
     ConfigurationPath=str(workspace/'config.yaml'),PolicyPath=str(run/'policy.yaml'))))
 assert list(api['direct_runs'](str(direct)))==[str(run)]
 custom_state=root/'custom'
 custom_run=custom_state/'direct'/project.name/str(uuid.uuid4())
 custom_workspace=custom_run/'workspace'; custom_workspace.mkdir(parents=True)
 (custom_workspace/'config.yaml').write_text('config')
 (custom_run/'policy.yaml').write_text('policy')
 (custom_run/'exit.txt').write_text('0')
 (custom_run/'submission.json').write_text(json.dumps(dict(Version=1,Id=custom_run.name,Root=str(custom_run),
     ConfigurationPath=str(custom_workspace/'config.yaml'),PolicyPath=str(custom_run/'policy.yaml'))))
 assert set(api['run_inventory'](dict(StateRoot=str(root),EngineId='engine')))=={str(run)}
 assert set(api['run_inventory'](dict(StateRoot=str(custom_state),EngineId='engine')))=={str(custom_run)}
 snapshot=api['run_tree'](str(run))
 (run/'unexpected').write_text('new')
 def docker_query(*args):
  if args[0]=='info': return 'engine'
  if args[:2]==('volume','ls'): return 'external'
  if args[:2]==('volume','inspect'):
   return json.dumps([dict(Name='external',Driver='local',Options=dict(o='bind',device=str(run)))])
  if args[:2]==('container','ls'): return ''
  raise AssertionError(args)
 api['local_docker']=docker_query
 assert api['docker_sources']('engine')=={str(run)+'/'}
 try:
  api['assert_not_mounted']([str(run)],'engine')
 except ValueError:
  pass
 else:
  raise AssertionError('detached bind volume data could be deleted')
 api['docker_sources']=lambda engine, removing=(), include_containers=True: set()
 try:
  list(api['remove_runs']({str(run):snapshot},'engine'))
 except ValueError:
  assert run.exists()
 else:
  raise AssertionError('changed run accepted')
 (run/'unexpected').unlink()
 original_prune=api['remove_empty_folders']
 def interrupt_prune(*args):
  (run/'late').write_text('external')
 api['remove_empty_folders']=interrupt_prune
 try:
  list(api['remove_runs']({str(run):snapshot},'engine'))
 except ValueError:
  assert not (run/'submission.json').exists()
 else:
  raise AssertionError('unexpected successful cleanup')
 finally:
  api['remove_empty_folders']=original_prune
 saved=api['read_recoveries']('engine')
 assert saved=={str(run):snapshot}
 assert api['run_inventory'](dict(StateRoot=str(root),EngineId='engine'))=={str(run):None}
 assert api['run_inventory'](dict(StateRoot=str(root/'other'),EngineId='engine'))=={}
 assert (run/'late').read_text()=='external'
 (run/'late').unlink()
 assert list(api['remove_runs']({str(run):snapshot},'engine',saved))==[str(run)]
 assert not run.exists()
 pipeline=root/'managed-ci'/('b'*64)/'42'
 run=pipeline/str(uuid.uuid4()); run.mkdir(parents=True)
 (pipeline/'.index').mkdir()
 (pipeline/'.leases').mkdir()
 index=pipeline/'.index'/(run.name+'.json'); index.write_text('index')
 lease=pipeline/'.leases'/(run.name+'.lock'); lease.touch()
 (run/'run.json').write_text('{"lifecycle":{"phase":"terminal"}}')
 managed=root/'managed-ci'
 original=api['subprocess'].check_output
 def clean_preview(args, **kwargs):
  assert args[-6:]==['--root-id','primary','--older-than','1s','--dry-run','--json']
  return json.dumps(dict(protocol=1,command='clean',dry_run=True,complete=True,
      roots=[dict(root_id='primary',path=str(managed),kind='managed')],
      actions=[dict(path=str(run),root_id='primary',outcome='would-remove')]))
 api['subprocess'].check_output=clean_preview
 try:
  assert list(api['managed_runs'](dict(ManagedRoots={'primary':str(managed)},
      BinaryPath=str(binary),PolicyPath=str(policy))))==[str(run)]
 finally:
  api['subprocess'].check_output=original
 snapshot=api['run_tree'](str(run),True)
 assert set(snapshot['Ancillary'])=={str(index),str(lease)}
 assert api['run_evidence'](snapshot)['Managed']
 original_remove=api['remove_file']
 api['remove_file']=lambda path,*args,**kwargs: path!=str(index) and original_remove(path,*args,**kwargs)
 try:
  list(api['remove_runs']({str(run):snapshot},'engine'))
 except ValueError:
  assert not run.exists() and index.exists()
 else:
  raise AssertionError('unexpected successful cleanup')
 finally:
  api['remove_file']=original_remove
 saved=api['read_recoveries']('engine')
 assert list(api['remove_runs']({str(run):snapshot},'engine',saved))==[str(run)]
 assert not (run.exists() or index.exists() or lease.exists())
 alias=root/'legacy.lock'
 os.link(gate,alias)
 gate_paths=(str(gate),str(alias))
 api['DISTRIBUTION_GATES']={gate_paths[0]:gate_paths[1]}
 confirmed={path:api['file_identity'](path,allow_shared=True) for path in gate_paths}
 with api['distribution_locks']():
  removed=[]
  api['remove_distributions'](confirmed,removed)
 assert set(removed)==set(gate_paths)
 assert not gate.exists() and not alias.exists()
 scope=root/'managed'; scope.mkdir()
 external=root/'foreign'; external.mkdir()
 path=scope/'a'; path.write_text('owned')
 sentinel=external/'a'; sentinel.write_text('outside')
 expected=api['file_identity'](str(path))
 old=scope/'old'; path.rename(old)
 path.write_text('replacement')
 assert not api['remove_file'](str(path),expected)
 assert path.read_text()=='replacement'
 path.unlink(); old.rename(path)
 scope.rename(root/'old-managed')
 scope.symlink_to(external, target_is_directory=True)
 assert not api['remove_file'](str(path),expected)
 assert sentinel.read_text()=='outside'
 try:
  list(api['walk_tree'](str(scope)))
 except OSError:
  pass
 else:
  raise AssertionError('redirected root was accepted')
 project=root/'project'; project.mkdir()
 operation=project/'2026-12-29_01-02-03'; operation.mkdir()
 (project/'.project.json').write_text(json.dumps({'Scope':'project'}))
 receipt=operation/'operation.json'
 receipt.write_text(json.dumps({'Version':1,'Id':'a'*32,'Scope':'external'}))
 assert not api['readable_operation'](str(operation),'project/'+operation.name)
 receipt.write_text(json.dumps({'Version':1,'Id':'a'*32,'Scope':'project'}))
 assert api['readable_operation'](str(operation),'project/'+operation.name)
 software=root/'software'; software.mkdir()
 (software/'.v8-ci-owner').write_text('v8-ci-software-v1')
 (software/'v8-runner').mkdir()
 runner=software/'v8-runner/v8-runner'
 runner.write_bytes(b'runner contents')
 other=software/'foreign'; other.write_bytes(b'foreign contents')
 (software/'.manifest.json').write_text(json.dumps({'Version':1,'Files':{
  'v8-runner/v8-runner':{'Component':'v8-runner','Sha256':hashlib.sha256(runner.read_bytes()).hexdigest()},
  'foreign':{'Component':'v8-runner','Sha256':hashlib.sha256(other.read_bytes()).hexdigest()}
 }}))
 candidates=api['software_inventory'](str(software))
 assert set(candidates)=={str(runner)},candidates
 runner.write_bytes(b'changed runner contents')
 kept={}
 assert api['software_inventory'](str(software),preserved=kept)=={}
 assert set(kept)=={str(runner)} and runner.read_bytes()==b'changed runner contents'
 runner.unlink()
 assert api['software_inventory'](str(software))=={}
 assert other.read_bytes()==b'foreign contents'
 inputs=root/'inputs'; builds=root/'ci-image-builds'
 api['INPUT_ROOT']=str(inputs); api['BUILD_ROOT']=str(builds)
 scope_id='b'*64
 base=inputs/'project/base/user.dt'; base.parent.mkdir(parents=True)
 base.write_bytes(b'pre-existing base')
 checksum=hashlib.sha256(base.read_bytes()).hexdigest()
 operation=builds/'project'/'2026-12-29_01-02-03'
 operation.mkdir(parents=True)
 (operation.parent/'.project.json').write_text(json.dumps({'Scope':'project'}))
 (operation/'operation.json').write_text(json.dumps(dict(Version=1,Id='a'*32,Scope='project')))
 (operation/'input-hashes.json').write_text(json.dumps(dict(BasePath=str(base),BaseStorageScope=scope_id)))
 (operation/'inputs.sha256').write_text(checksum+'  context/inputs/base.dt\n')
 (operation/'status').write_text('succeeded\tready\t-\t-\t-\t-\n')
 (operation/'reference').write_text('-\n')
 saved_base=[dict(Path=str(base),Scope=scope_id,Sha256=checksum)]
 kept={}
 assert api['project_input_inventory'](kept)=={}
 assert api['saved_base_inventory'](saved_base,kept)=={}
 assert set(kept)=={str(base)}
 legacy_digest='f'*64
 legacy=builds/('1'*32)/legacy_digest/('2'*32)
 legacy.mkdir(parents=True)
 (legacy/'worker.lock').touch()
 (legacy/'status').write_text('succeeded\tready\t-\t-\t-\t-\n')
 (legacy/'inputs.sha256').write_text(checksum+'  context/inputs/base.dt\n')
 legacy_base=inputs/'sample-abcdef123456'/('2'*12)/'base.dt'
 legacy_base.parent.mkdir(parents=True)
 legacy_base.write_bytes(base.read_bytes())
 assert api['project_input_inventory'](kept)=={}
 assert legacy_base.as_posix() in kept
 (base.parent.parent/'.v8-ci-owner').write_text(scope_id)
 assert api['project_input_inventory']()=={}
 assert api['saved_base_inventory'](saved_base)=={}
 info=base.stat()
 os.setxattr(base,'user.v8-ci.base',json.dumps([str(base),scope_id,info.st_dev,info.st_ino,checksum]).encode())
 assert set(api['project_input_inventory']())=={str(base)}
 assert set(api['saved_base_inventory'](saved_base))=={str(base)}
 assert set(api['published_bases']())=={str(base)}
 paths=api['build_artifacts']([])
 assert {str(operation/'operation.json'),str(operation/'reference'),str(operation/'status')}<=paths.keys()
 request=dict(EngineId='engine',StateRoot=str(root),BinaryPath=str(binary),PolicyPath=str(policy))
 journal=api['build_recovery_path'](request)
 api['write_recovery'](journal,paths)
 (operation/'operation.json').unlink()
 assert not any(path.startswith(str(operation)+'/') for path in api['build_artifacts']([]))
 assert api['recover_build_files'](request,{})=={p:i for p,i in paths.items() if os.path.exists(p)}
 assert api['recover_build_files'](dict(request,StateRoot=str(root/'other')),{})=={}
 api['RUNTIME_GATE']=str(root/'no-runtime-lock')
 assert 'Блокировка' in api['maintenance_issue'](str(binary))
 with api['storage_gate']() as fd:
  try:
   with api['maintenance_gate'](fd,str(binary)):
    raise AssertionError('custom binary was accepted with no gate')
  except ValueError:
   pass
 registry=root/'installations'; registry.mkdir(mode=0o755)
 api['GATE_REGISTRY']=str(registry)
 definition=root/'maintenance.conf'
 definition.write_text('f /run/v8-ci-maintenance.lock 0644 root root -')
 api['GATE_DEFINITION']=str(definition)
 registered=registry/hashlib.sha256(str(binary).encode()).hexdigest()
 registered.write_text(str(binary)+'\n'); registered.chmod(0o600)
 assert str(definition) not in api['installation_inventory']('/usr/local/bin/v8-ci',str(root/'missing'),None,set())
 assert str(definition) in api['installation_inventory'](str(binary),str(policy),None,set())
 scope.unlink(); (root/'old-managed').rename(scope)
 fresh=api['file_identity'](str(path))
 assert api['remove_file'](str(path),fresh)
 assert not path.exists()
 assert sentinel.read_text()=='outside'
""";
        using var process = Process.Start(new ProcessStartInfo("wsl.exe", "-d Ubuntu -u root --exec python3 -")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false)
        })!;
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(harness);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
    }
}
