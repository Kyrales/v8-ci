"""Real Linux regression for readable image operation names and lock inode continuity."""
import base64,hashlib,json,os,pathlib,subprocess,sys,tempfile
repo=pathlib.Path(__file__).resolve().parents[2]
assets=repo/'gui/V8Ci.Gui/Assets/Docker'
permissions=(assets/'storage-permissions.py.template').read_text(encoding='utf-8-sig')
def template(name):
 return (assets/(name+'.template')).read_text(encoding='utf-8-sig').replace('# {{STORAGE_PERMISSIONS}}',permissions)
allocator=template('readable-image-operation.py')
lock_script=template('readable-storage-locks.py')
def run(script,payload):
 p=subprocess.run([sys.executable,'-c',script,base64.b64encode(json.dumps(payload).encode()).decode()],text=True,capture_output=True)
 assert p.returncode==0,p.stderr
 return p.stdout.strip()
with tempfile.TemporaryDirectory(prefix='readable-image-') as tmp:
 root=pathlib.Path(tmp)
 def request(operation,scope='server/project',create=True):
  return dict(Root=str(root),Legacy=str(root/'ci-image-builds'/scope/operation),Scope=scope,Label='v8_ci_gitlab',Id=operation,Create=create)
 first=pathlib.Path(run(allocator,request('a'*32)))
 assert first.parent.name=='v8_ci_gitlab' and len(first.name)>=19 and 'a'*32 not in str(first)
 assert run(allocator,request('a'*32,create=False))==str(first)
 second=pathlib.Path(run(allocator,request('b'*32)))
 assert second!=first
 peer=pathlib.Path(run(allocator,request('c'*32,'another/scope')))
 assert peer.parent.name=='v8_ci_gitlab-2'
 legacy=root/'ci-image-builds/server/project'/('d'*32)
 legacy.mkdir(parents=True)
 assert run(allocator,request('d'*32))==str(legacy)
 absent=request('e'*32,create=False)
 assert run(allocator,absent)==absent['Legacy'] and not pathlib.Path(absent['Legacy']).exists()
 assert run(allocator,dict(absent,ConfirmAbsence=True))==absent['Legacy']
 assert run(allocator,dict(request('a'*32,create=False),ConfirmAbsence=True))==str(first)
 broken=root/'ci-image-builds/server/project'/('e'*32)
 broken.symlink_to(root/'missing')
 encoded=base64.b64encode(json.dumps(dict(absent,ConfirmAbsence=True)).encode()).decode()
 assert subprocess.run([sys.executable,'-c',allocator,encoded],capture_output=True).returncode!=0
 broken.unlink()
 record=first/'operation.json'
 valid=record.read_text()
 record.write_text('{invalid')
 assert subprocess.run([sys.executable,'-c',allocator,encoded],capture_output=True).returncode!=0
 record.write_text(valid)
 old=root/'.input-store.lock';old.touch();inode=old.stat().st_ino
 run(lock_script,dict(Root=str(root),Locks=[['.input-store.lock','locks/inputs.lock']]))
 assert (root/'locks/inputs.lock').stat().st_ino==inode
 old.unlink()
 run(lock_script,dict(Root=str(root),Locks=[['.input-store.lock','locks/inputs.lock']]))
 assert (root/'locks/inputs.lock').stat().st_ino==inode and not old.exists()
 print('PASS readable image allocation, collision, recovery, legacy history, lock inode continuity')

# Run this matrix as root in Linux, dropping to an ordinary SSH uid for each operation.
if os.geteuid()==0:
 with tempfile.TemporaryDirectory(prefix='ssh-storage-') as tmp:
  parent=pathlib.Path(tmp)
  parent.chmod(0o755)
  ssh_uid=65534
  root=parent/'managed'
  root.mkdir(mode=0o755)
  for directory in ('locks','ci-image-builds'):
   path=root/directory
   path.mkdir(mode=0o700)
   os.chown(path,ssh_uid,ssh_uid)
  def check(script,payload,error_path=None,extra=()):
   encoded=base64.b64encode(json.dumps(payload).encode()).decode()
   command=[sys.executable,'-c',script,*extra,encoded]
   result=subprocess.run(command,user=ssh_uid,group=ssh_uid,extra_groups=[],capture_output=True,text=True)
   if error_path is None:
    assert result.returncode==0,result.stderr
   else:
    assert result.returncode!=0 and str(error_path) in result.stderr,result
   return result.stdout.strip()
  def lock_request(path):
   return dict(Root=str(path),Locks=[['.input-store.lock','locks/inputs.lock']])
  check(lock_script,lock_request(root))
  operation=dict(Root=str(root),Legacy=str(root/'ci-image-builds/legacy'),Scope='test',Label='test',Id='a'*32,Create=True)
  published=pathlib.Path(check(allocator,operation))
  assert published.is_relative_to(root/'ci-image-builds/test')
  inputs=root/'inputs'
  inputs.mkdir()
  os.chown(inputs,ssh_uid,ssh_uid)
  offline_source=published/'system/02_SystemPackages/test.deb'
  offline_source.parent.mkdir(parents=True)
  data=b'package'
  offline_source.write_bytes(data)
  for path in (published/'system',offline_source.parent,offline_source):
   os.chown(path,ssh_uid,ssh_uid)
  entries=[dict(path='02_SystemPackages/test.deb',bytes=len(data),sha256=hashlib.sha256(data).hexdigest())]
  publish_args=(str(root),str(published),'a'*64,'publish')
  check(template('remote-system-storage.py'),entries,extra=publish_args)
  assert (inputs/'software/system'/entries[0]['path']).read_bytes()==data
  scanner=published/'scanner.tar'
  scanner.touch()
  os.chown(scanner,ssh_uid,ssh_uid)
  status=published/'status'
  status.write_text('succeeded\t-\t-\n')
  os.chown(status,ssh_uid,ssh_uid)
  check(template('remote-upload-cleanup.py'),None,extra=(str(root),))
  assert not scanner.exists()
  root.chmod(0o775)
  check(lock_script,lock_request(root),root)
  root.chmod(0o755)
  alias=parent/'alias'
  alias.symlink_to(root,target_is_directory=True)
  check(lock_script,lock_request(alias),alias)
  check(lock_script,lock_request(alias/'missing'),alias/'missing')
  assert not (root/'missing').exists()
  locks=root/'locks'
  os.chown(locks,0,0)
  check(lock_script,lock_request(root),locks)
  os.chown(locks,ssh_uid,ssh_uid)
  locks.chmod(0o500)
  check(lock_script,lock_request(root),locks)
  locks.chmod(0o700)
  lock=locks/'inputs.lock'
  os.chown(lock,0,0)
  check(lock_script,lock_request(root),lock)
  check(lock_script,{**lock_request(root),'Directories':['offline-cache']},root/'offline-cache')
  own=parent/'ssh-owned'
  own.mkdir(mode=0o750)
  os.chown(own,ssh_uid,ssh_uid)
  check(lock_script,lock_request(own))
  print('PASS unprivileged SSH storage permissions for both root types and path-specific refusals')
