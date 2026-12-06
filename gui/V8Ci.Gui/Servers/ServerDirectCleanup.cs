using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Servers;

internal static class ServerDirectCleanup
{
    internal static async Task EnsureAsync(IServerSsh ssh, ServerProfile profile, int days, CancellationToken ct)
    {
        if (days is < 1 or > 3650) throw new ArgumentOutOfRangeException(nameof(days));
        if (!Regex.IsMatch(profile.Username, @"\A[a-z_][a-z0-9_-]*\$?\z", RegexOptions.IgnoreCase))
            throw new ArgumentException("Недопустимое имя пользователя службы очистки.");
        var root = ServerSsh.ValidateAbsolutePath(profile.StateRoot).TrimEnd('/') + "/direct";
        var binary = ServerSsh.ValidateAbsolutePath(profile.BinaryPath);
        if (root.Contains('%') || binary.Contains('%')) throw new ArgumentException("Недопустимый путь очистки.");
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', root, binary, profile.Username))))[..16];
        var standard = root == "/srv/v8-ci/direct" && binary == "/usr/local/bin/v8-ci";
        var unit = standard ? "v8-ci-direct-clean" : "v8-ci-direct-clean-" + id;
        var scriptPath = standard ? "/etc/v8-ci/direct-clean.py" : "/etc/v8-ci/" + unit + ".py";
        var script = "ROOT=" + JsonSerializer.Serialize(root) + "\nBINARY=" + JsonSerializer.Serialize(binary) +
            "\nDAYS=" + days + "\n" + Sweep.Replace("\r\n", "\n");
        var service = $"[Unit]\nDescription=v8-ci direct SSH run retention\n[Service]\nType=oneshot\nUser={profile.Username}\n" +
            $"ExecStart=/usr/bin/python3 {scriptPath}\nTimeoutStartSec=30min\n";
        var timer = $"[Unit]\nDescription=v8-ci direct SSH run retention\n[Timer]\nOnCalendar=*-*-* 06,18:00:00 Europe/Moscow\n" +
            $"Persistent=true\nUnit={unit}.service\n[Install]\nWantedBy=timers.target\n";
        var payload = JsonSerializer.Serialize(new { unit, scriptPath, script, service, timer, root });
        var result = await ServerAutoClean.RunSetupAsync(ssh,
            "import json\np=json.loads(" + JsonSerializer.Serialize(payload) + ")\n" + Install, "v8-ci-direct-clean-install-" + id, ct);
        if (result.ExitCode != 0) throw new IOException("Не удалось настроить очистку SSH-запусков. " + result.Error.Trim());
    }

    internal const string Sweep = """
import os,json,pathlib,time,fcntl,subprocess,uuid,shutil,re,stat
base=pathlib.Path(ROOT)
if not base.exists(): raise SystemExit(0)
if str(base.resolve())!=str(base): raise RuntimeError('Redirected direct run root')
cutoff=int(time.time()*1000)-DAYS*86400000
for project in sorted(base.iterdir()):
 try:
  if not project.is_dir() or project.is_symlink() or str(project.resolve())!=str(project) or project.stat().st_uid!=os.getuid(): continue
  if not re.fullmatch(r'[a-f0-9]{64}',project.name):
   if not re.fullmatch(r'[\w.-]{1,120}',project.name) or project.name.startswith('.'): continue
   marker=project/'.project.json'
   if not marker.is_file() or marker.is_symlink() or str(marker.resolve())!=str(marker): continue
   with os.fdopen(os.open(marker,os.O_RDONLY|os.O_NOFOLLOW),'r') as source:
    metadata=os.fstat(source.fileno())
    if metadata.st_uid!=os.getuid() or not stat.S_ISREG(metadata.st_mode) or metadata.st_size>65536: continue
    try: identity=json.load(source)
    except (ValueError,TypeError): continue
    if not isinstance(identity,dict) or set(identity)!={'identity'} or not isinstance(identity['identity'],str) or not identity['identity'].strip(): continue
  with os.fdopen(os.open(project/'.launch.lock',os.O_CREAT|os.O_RDWR|os.O_NOFOLLOW,0o600),'a') as project_lock:
   gate_metadata=os.fstat(project_lock.fileno())
   if gate_metadata.st_uid!=os.getuid() or not stat.S_ISREG(gate_metadata.st_mode): continue
   try: fcntl.flock(project_lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
   except BlockingIOError: continue
   for folder in sorted(project.iterdir()):
    try:
     if not folder.is_dir(): continue
     legacy=str(uuid.UUID(folder.name))==folder.name if re.fullmatch(r'[a-f0-9-]{36}',folder.name) else False
     if not legacy and not re.fullmatch(r'\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}(?:-[2-9][0-9]*|-[1-9][0-9]+)?',folder.name): continue
    except ValueError: continue
    if folder.is_symlink() or str(folder.resolve())!=str(folder): continue
    manifest=folder/'submission.json'; terminal=folder/'exit.txt'
    if not manifest.is_file() or manifest.is_symlink() or not terminal.is_file() or terminal.is_symlink(): continue
    if any(item.stat().st_uid!=os.getuid() for item in (project,folder,manifest,terminal)) or manifest.stat().st_size>65536: continue
    try:
     data=json.loads(manifest.read_text())
     if data['Version']!=1 or str(uuid.UUID(data['Id']))!=data['Id'] or (legacy and data['Id']!=folder.name) or data['Root']!=str(folder) or data['SubmittedUnixMs']>=cutoff: continue
     int(terminal.read_text())
     config=pathlib.Path(data['ConfigurationPath']); policy=pathlib.Path(data['PolicyPath'])
     if not config.is_relative_to(folder/'workspace') or not policy.is_relative_to(folder): continue
     if str(config.resolve())!=str(config) or str(policy.resolve())!=str(policy): continue
     if not config.is_file() or not policy.is_file(): continue
     with open(folder/'worker.lock','a') as worker_lock:
      try: fcntl.flock(worker_lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
      except BlockingIOError: continue
      result=subprocess.run([BINARY,'--config',str(config),'--policy',str(policy),'clean','--older-than',str(DAYS*24)+'h','--json'],
        cwd=folder/'workspace',text=True,stdout=subprocess.PIPE,stderr=subprocess.PIPE,timeout=300)
      if result.returncode: print('Skipped cleanup failure:',folder.name,flush=True); continue
      history=config.parent/'build'/'v8-ci'
      if history.exists() and (history.is_symlink() or str(history.resolve())!=str(history)): continue
      if history.exists():
       leases=history/'.leases'
       # clean_local removes lease files but leaves its empty .leases directory.
       if leases.is_dir() and not leases.is_symlink() and not any(leases.iterdir()): leases.rmdir()
       if any(history.iterdir()): continue
      # Only this terminal submission is retired, after the CLI removed all its run state.
      # Refuse links anywhere, including source links introduced after upload.
      linked=False
      for parent,dirs,files in os.walk(folder,followlinks=False):
       if any(pathlib.Path(parent,name).is_symlink() for name in dirs+files): linked=True; break
      if linked: continue
      shutil.rmtree(folder)
      print('Removed terminal SSH submission:',folder.name,flush=True)
    except (OSError,ValueError,KeyError,TypeError,subprocess.TimeoutExpired):
     print('Skipped unconfirmed SSH submission:',folder.name,flush=True)
 except OSError:
  continue
""";

    private const string Install = """
import os,pathlib,subprocess,tempfile,fcntl,json,re,shlex
os.umask(0o022)
def checked(*args):
 result=subprocess.run(args,text=True,stdout=subprocess.PIPE,stderr=subprocess.PIPE,timeout=60)
 if result.returncode: raise RuntimeError(result.stderr.strip())
 return result.stdout
with open('/run/lock/v8-ci-direct-clean-install.lock','a') as lock:
 fcntl.flock(lock,fcntl.LOCK_EX)
 directory=pathlib.Path('/etc/v8-ci'); directory.mkdir(mode=0o755,exist_ok=True)
 if str(directory.resolve())!=str(directory): raise RuntimeError('Redirected service directory')
 helpers=[]
 for row in checked('systemctl','list-unit-files','--type=timer','--no-legend','--no-pager').splitlines():
  name=row.split()[0]
  if name==p['unit']+'.timer' or not re.fullmatch(r'[A-Za-z0-9_.@:-]+\.timer',name): continue
  for target in checked('systemctl','show',name,'--property=Triggers','--value').split():
   if not target.endswith('.service'): continue
   content=checked('systemctl','cat',target,'--no-pager')
   commands=[]
   for line in content.replace(chr(92)+chr(10),' ').splitlines():
    line=line.strip()
    if line=='ExecStart=': commands=[]
    elif line.startswith('ExecStart='): commands.append(line[10:])
   for command in commands:
    if 'v8-ci-direct-clean-' not in command and '/direct-clean.py' not in command: continue
    args=shlex.split(command)
    found=[arg for arg in args if re.fullmatch(r'/etc/v8-ci/(?:v8-ci-direct-clean-[a-f0-9]{16}|direct-clean)\.py',arg)]
    if len(found)!=1: raise RuntimeError('Cannot confirm existing direct cleanup scope: '+name)
    helpers.append((name,pathlib.Path(found[0])))
 migrations=[]
 for name,other in helpers:
  if not other.is_file() or other.is_symlink() or other.stat().st_uid!=0:
   raise RuntimeError('Cannot confirm existing direct cleanup scope: '+name)
  with other.open() as source: first=source.readline(4096)
  if not first.startswith('ROOT='): raise RuntimeError('Cannot confirm existing direct cleanup scope: '+name)
  left,right=os.path.realpath(json.loads(first[5:])),os.path.realpath(p['root'])
  if os.path.commonpath([left,right]) not in (left,right): continue
  # Only an exact previous installation may relinquish its timer after verification.
  oldunit=name[:-6]
  oldservice=checked('systemctl','cat',oldunit+'.service','--no-pager')
  oldtimer=checked('systemctl','cat',name,'--no-pager')
  effective=lambda text:'\n'.join(line for line in text.splitlines() if not line.startswith('#')).strip()
  if p['unit']!='v8-ci-direct-clean' or other.read_text().splitlines()[:3]!=p['script'].splitlines()[:3] or effective(oldservice)!=effective(p['service'].replace(p['scriptPath'],str(other))) or effective(oldtimer)!=effective(p['timer'].replace(p['unit'],oldunit)):
   raise RuntimeError('Conflicting direct cleanup schedule: '+name)
  if subprocess.run(['systemctl','is-active',oldunit+'.service'],text=True,stdout=subprocess.PIPE,stderr=subprocess.PIPE,timeout=60).stdout.strip() in ('active','activating','deactivating'): raise RuntimeError('Previous cleanup service is running: '+oldunit)
  migrations.append(name)
 def retire_legacy():
  disabled=[]
  try:
   for old in migrations:
    disabled.append(old); checked('systemctl','disable','--now',old)
  except BaseException:
   for old in disabled: subprocess.run(['systemctl','enable','--now',old],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
   raise
 targets={pathlib.Path(p['scriptPath']):p['script'],pathlib.Path('/etc/systemd/system',p['unit']+'.service'):p['service'],
          pathlib.Path('/etc/systemd/system',p['unit']+'.timer'):p['timer']}
 if all(path.is_file() and not path.is_symlink() and path.read_text()==text for path,text in targets.items()):
  checked('systemctl','is-active',p['unit']+'.timer'); retire_legacy(); raise SystemExit(0)
 script=pathlib.Path(p['scriptPath'])
 schedule_matches=all(path.is_file() and not path.is_symlink() and path.read_text()==text for path,text in targets.items() if path!=script)
 if schedule_matches and script.is_file() and not script.is_symlink() and script.stat().st_uid==0 and script.read_text().splitlines()[:3]==p['script'].splitlines()[:3]:
  # Upgrade our implementation while preserving its owner, retention and schedule.
  fd,temporary=tempfile.mkstemp(prefix='.direct-clean-',dir=directory)
  try:
   with os.fdopen(fd,'w') as output: output.write(p['script']); output.flush(); os.fsync(output.fileno())
   os.chmod(temporary,0o644); os.replace(temporary,script)
  finally:
   if os.path.exists(temporary): os.unlink(temporary)
  checked('systemctl','is-active',p['unit']+'.timer'); retire_legacy(); raise SystemExit(0)
 # Never replace an existing schedule with different retention or execution details.
 if any(path.exists() or path.is_symlink() for path in targets): raise RuntimeError('Existing direct cleanup differs; inspect its settings')
 with tempfile.TemporaryDirectory(prefix='v8-ci-direct-clean-') as tmp:
  for suffix in ['service','timer']:
   pathlib.Path(tmp,p['unit']+'.'+suffix).write_text(p[suffix])
  checked('systemd-analyze','verify',tmp+'/'+p['unit']+'.service',tmp+'/'+p['unit']+'.timer')
 created=[]
 disabled=[]
 try:
  for path,text in targets.items():
   fd=os.open(path,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o644); created.append(path)
   with os.fdopen(fd,'w') as output: output.write(text)
  checked('systemctl','daemon-reload')
  checked('systemctl','enable','--now',p['unit']+'.timer')
  checked('systemctl','is-active',p['unit']+'.timer')
  for old in migrations:
   disabled.append(old)
   checked('systemctl','disable','--now',old)
 except BaseException:
  for old in disabled: subprocess.run(['systemctl','enable','--now',old],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
  subprocess.run(['systemctl','disable','--now',p['unit']+'.timer'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
  for path in reversed(created): path.unlink()
  subprocess.run(['systemctl','daemon-reload'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
  raise
""";
}
