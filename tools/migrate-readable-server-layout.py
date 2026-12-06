"""One-time idle migration of managed server lock names and empty directory remnants."""
import contextlib,fcntl,hashlib,json,os,pathlib,re,stat,sys,urllib.parse,tempfile,subprocess
p=json.load(sys.stdin);root=pathlib.Path(p['Root']);uid=os.geteuid()
def owned(path,kind=stat.S_ISREG):
 s=path.lstat()
 if path.resolve()!=path or s.st_uid!=uid or not kind(s.st_mode):raise ValueError('Unsafe managed path: '+str(path))
 return s
def directory(path):
 path.mkdir(mode=0o700,parents=True,exist_ok=True);owned(path,stat.S_ISDIR)
def write(path,value):
 temp=path.with_name(path.name+'.tmp')
 fd=os.open(temp,os.O_CREAT|os.O_EXCL|os.O_NOFOLLOW|os.O_WRONLY,0o600)
 try:
  with os.fdopen(fd,'w') as stream:json.dump(value,stream);stream.flush();os.fsync(stream.fileno())
  os.replace(temp,path)
 finally:
  temp.unlink(missing_ok=True)
def active(folder):
 process=folder/'process.json'
 if not process.exists():return False
 owned(process)
 value=json.loads(process.read_text());pid=value.get('pid',value.get('Pid'))
 if not isinstance(pid,int):raise ValueError('Unknown process receipt '+str(process))
 return pathlib.Path('/proc',str(pid)).exists() and not (folder/'exit.txt').exists()
owned(root,stat.S_ISDIR)
with contextlib.ExitStack() as held:
 # Every extant old/new lock is held for the complete inode-preserving move.
 paths=list(root.glob('.*.lock'))+list((root/'locks').rglob('*.lock'))+list((root/'direct-locks').rglob('*.lock'))
 paths+=list((root/'ci-image-builds').glob('*/*/*/worker.lock'))+list((root/'ci-image-builds').glob('*/*/*/finalize.lock'))
 paths+=list((root/'ci-image-builds').glob('*/*/worker.lock'))+list((root/'ci-image-builds').glob('*/*/finalize.lock'))
 paths+=list((root/'direct').glob('*/.launch.lock'))+list((root/'direct').glob('*/*/worker.lock'))
 seen=set()
 for path in paths:
  info=owned(path)
  if (info.st_dev,info.st_ino) in seen:continue
  seen.add((info.st_dev,info.st_ino))
  stream=held.enter_context(path.open('r+'));fcntl.flock(stream,fcntl.LOCK_EX|fcntl.LOCK_NB)
 for status in list((root/'ci-image-builds').glob('*/*/*/status'))+list((root/'ci-image-builds').glob('*/*/status')):
  owned(status)
  if status.read_text().split('\t',1)[0] in ('running','staging'):raise ValueError('Build still active: '+str(status.parent))
 for submission in (root/'direct').glob('*/*/submission.json'):
  owned(submission)
  if active(submission.parent):raise ValueError('SSH run active: '+str(submission.parent))
 directory(root/'locks')
 moved=[]
 mappings={'.input-store.lock':'locks/inputs.lock','.software-manifest.lock':'locks/software-manifest.lock','.system-inputs.lock':'locks/system-inputs.lock'}
 for reference in p['References']:
  token=hashlib.sha256(reference.encode()).hexdigest()
  repository,separator,tag=reference.rpartition(':')
  if not separator or '/' in tag:repository,tag=reference,'latest'
  if any(part in ('','.','..') for part in repository.split('/')):continue
  if not re.fullmatch('[A-Za-z0-9_.-]+',tag):continue
  mappings['.image-tag-'+token+'.lock']='locks/images/'+'/'.join(urllib.parse.quote(part,safe='') for part in repository.split('/'))+'/'+urllib.parse.quote(tag,safe='')+'.lock'
 scanner='sonarsource/sonar-scanner-cli:latest'
 mappings['.scanner-'+hashlib.sha256(scanner.encode()).hexdigest()+'.lock']='locks/scanners/sonarsource/sonar-scanner-cli/latest.lock'
 for source_name,target_name in mappings.items():
  source=root/source_name;target=root/target_name
  if not source.exists():continue
  owned(source);directory(target.parent)
  if target.exists():
   owned(target)
   if not os.path.samefile(source,target):raise ValueError('Different live lock inode: '+str(target))
   source.unlink()
  else:os.rename(source,target)
  moved.append(dict(Source=str(source),Destination=str(target)))
 # These obsolete zero-byte locks have no users after the global idle check.
 # Current references were moved above; retired tags and the old per-project
 # input-store locks are no longer opened by this application version.
 for source in root.glob('.*.lock'):
  if re.fullmatch(r'\.(?:image-tag|input-store|scanner)-[0-9a-f]{64}\.lock',source.name):
   if owned(source).st_size==0:
    source.unlink();moved.append(dict(RemovedRetiredLock=str(source)))
 # Resource directories derive readable identity from the original full local lock path.
 direct=root/'locks/direct';directory(direct)
 for identity in p['Resources']:
  old=root/'direct-locks'/hashlib.sha256(identity.encode()).hexdigest()
  if not old.exists():continue
  owned(old,stat.S_ISDIR)
  label=re.sub(r'[^\w.-]+','-',pathlib.PurePosixPath(identity).name.lower()).strip('.-')[:60] or 'resource'
  for n in range(1,10000):
   target=direct/(label if n==1 else label+'-'+str(n))
   if not target.exists():break
   marker=target/'.resource.json'
   if marker.exists() and json.loads(marker.read_text()).get('identity')==identity:break
  if target.exists():
   owned(target,stat.S_ISDIR)
   for item in old.iterdir():
    owned(item)
    destination=target/item.name
    if destination.exists():
     owned(destination)
     if not os.path.samefile(item,destination):raise ValueError('Resource lock collision')
     item.unlink()
    else:os.rename(item,destination)
   old.rmdir()
  else:os.rename(old,target)
  if not (target/'.resource.json').exists():write(target/'.resource.json',dict(identity=identity))
  moved.append(dict(Source=str(old),Destination=str(target)))
 # Empty historical component directories only. Project bases/markers/history retained.
 for project in ((root/'inputs').iterdir() if (root/'inputs').exists() else []):
  if project.name=='software' or not project.is_dir() or project.is_symlink():continue
  marker=project/'.v8-ci-owner'
  if not marker.exists():continue
  owned(marker)
  if not re.fullmatch('[0-9a-f]{64}',marker.read_text().strip()):continue
  for component in ('platform','edt','v8-runner'):
   folder=project/component
   if not folder.exists():continue
   owned(folder,stat.S_ISDIR)
   for child in sorted(folder.rglob('*'),key=lambda path:len(path.parts),reverse=True):
    if child.is_dir() and not child.is_symlink():
     try:child.rmdir()
     except OSError:pass
   try:folder.rmdir()
   except OSError:pass
 old_direct=root/'direct-locks'
 if old_direct.exists() and not any(old_direct.iterdir()):old_direct.rmdir()
 # Bootstrap cleanup paths are empty infrastructure, only move when policy references exact old prefix.
 old=root/'.v8-ci-auto-clean';new=root/'auto-clean';policy=root/'policy.yaml'
 if old.exists() and policy.exists():
  owned(old,stat.S_ISDIR);owned(policy)
  text=policy.read_text();candidates=list(old.iterdir())
  if len(candidates)==1 and re.fullmatch('[0-9a-f]{16}',candidates[0].name):
   source=candidates[0];owned(source,stat.S_ISDIR)
   if str(source) in text and not new.exists():
    leaves=list(source.rglob('*'))
    if all(path.is_dir() and not path.is_symlink() for path in leaves):
     fd,name=tempfile.mkstemp(prefix='.policy-layout-',dir=policy.parent)
     temporary=pathlib.Path(name)
     os.fchmod(fd,stat.S_IMODE(policy.stat().st_mode))
     renamed=False
     try:
      with os.fdopen(fd,'w') as f:f.write(text.replace(str(source),str(new)));f.flush();os.fsync(f.fileno())
      os.rename(source,new);renamed=True
      os.replace(temporary,policy)
     except BaseException:
      if renamed:os.rename(new,source)
      temporary.unlink(missing_ok=True);raise
     old.rmdir();moved.append(dict(Source=str(source),Destination=str(new)))
 if p.get('RetireCleanupHelpers'):
  def output(*args):
   result=subprocess.run(args,text=True,capture_output=True,timeout=60)
   if result.returncode:raise ValueError(result.stderr)
   return result.stdout.strip()
  for legacy,fixed in [('v8-ci-direct-clean-cd12419d803490e1','v8-ci-direct-clean'),('v8-ci-clean-868e45d7c76c3f20','v8-ci-clean')]:
   old_timer=pathlib.Path('/etc/systemd/system',legacy+'.timer')
   old_service=old_timer.with_suffix('.service')
   if not old_timer.exists() and not old_service.exists():continue
   owned(old_timer);owned(old_service)
   if output('systemctl','is-active',fixed+'.timer')!='active':raise ValueError('New cleanup timer inactive')
   status=subprocess.run(['systemctl','is-enabled',legacy+'.timer'],text=True,capture_output=True,timeout=60).stdout.strip()
   if status not in ('disabled','not-found'):raise ValueError('Previous cleanup timer enabled')
   if subprocess.run(['systemctl','is-active',legacy+'.service'],text=True,capture_output=True,timeout=60).stdout.strip() in ('active','activating','deactivating'):raise ValueError('Old cleanup still running')
   new_service=pathlib.Path('/etc/systemd/system',fixed+'.service');new_timer=new_service.with_suffix('.timer');owned(new_service);owned(new_timer)
   normalized=lambda text:'\n'.join(line for line in text.splitlines() if not line.startswith('#')).replace(legacy,fixed)
   if normalized(old_timer.read_text())!=normalized(new_timer.read_text()):raise ValueError('Cleanup schedules differ')
   if legacy.startswith('v8-ci-direct'):
    old_helper=pathlib.Path('/etc/v8-ci',legacy+'.py');new_helper=old_helper.with_name('direct-clean.py');owned(old_helper);owned(new_helper)
    if old_helper.read_text().splitlines()[:3]!=new_helper.read_text().splitlines()[:3]:raise ValueError('Different cleanup targets')
    expected=old_service.read_text().replace(str(old_helper),str(new_helper))
    if normalized(expected)!=normalized(new_service.read_text()):raise ValueError('Different cleanup service')
    old_helper.unlink()
   elif normalized(old_service.read_text())!=normalized(new_service.read_text()):raise ValueError('Different managed cleanup service')
   old_timer.unlink();old_service.unlink();moved.append(dict(RemovedDisabledCleanup=legacy))
  output('systemctl','daemon-reload')
 print(json.dumps(moved,indent=2))
