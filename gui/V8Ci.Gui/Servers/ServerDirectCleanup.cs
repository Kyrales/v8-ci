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
        var unit = "v8-ci-direct-clean-" + id;
        var scriptPath = "/etc/v8-ci/" + unit + ".py";
        var script = "ROOT=" + JsonSerializer.Serialize(root) + "\nBINARY=" + JsonSerializer.Serialize(binary) +
            "\nDAYS=" + days + "\n" + Sweep;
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
import os,json,pathlib,time,fcntl,subprocess,uuid,shutil
base=pathlib.Path(ROOT)
if not base.exists(): raise SystemExit(0)
if str(base.resolve())!=str(base): raise RuntimeError('Redirected direct run root')
cutoff=int(time.time()*1000)-DAYS*86400000
for project in sorted(base.iterdir()):
 if not project.is_dir() or len(project.name)!=64 or any(c not in '0123456789abcdef' for c in project.name): continue
 if project.is_symlink() or str(project.resolve())!=str(project): continue
 with open(project/'.launch.lock','a') as project_lock:
  try: fcntl.flock(project_lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
  except BlockingIOError: continue
  for folder in sorted(project.iterdir()):
   try:
    if str(uuid.UUID(folder.name))!=folder.name or not folder.is_dir(): continue
   except ValueError: continue
   if folder.is_symlink() or str(folder.resolve())!=str(folder): continue
   manifest=folder/'submission.json'; terminal=folder/'exit.txt'
   if not manifest.is_file() or manifest.is_symlink() or not terminal.is_file() or terminal.is_symlink(): continue
   if manifest.stat().st_uid!=os.getuid() or manifest.stat().st_size>65536: continue
   try:
    data=json.loads(manifest.read_text())
    if data['Version']!=1 or data['Id']!=folder.name or data['Root']!=str(folder) or data['SubmittedUnixMs']>=cutoff: continue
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
    if 'v8-ci-direct-clean-' not in command: continue
    args=shlex.split(command)
    found=[arg for arg in args if re.fullmatch(r'/etc/v8-ci/v8-ci-direct-clean-[a-f0-9]{16}\.py',arg)]
    if len(found)!=1: raise RuntimeError('Cannot confirm existing direct cleanup scope: '+name)
    helpers.append((name,pathlib.Path(found[0])))
 for name,other in helpers:
  if not other.is_file() or other.is_symlink() or other.stat().st_uid!=0:
   raise RuntimeError('Cannot confirm existing direct cleanup scope: '+name)
  with other.open() as source: first=source.readline(4096)
  if not first.startswith('ROOT='): raise RuntimeError('Cannot confirm existing direct cleanup scope: '+name)
  left,right=os.path.realpath(json.loads(first[5:])),os.path.realpath(p['root'])
  if os.path.commonpath([left,right]) in (left,right): raise RuntimeError('Conflicting direct cleanup schedule: '+name)
 targets={pathlib.Path(p['scriptPath']):p['script'],pathlib.Path('/etc/systemd/system',p['unit']+'.service'):p['service'],
          pathlib.Path('/etc/systemd/system',p['unit']+'.timer'):p['timer']}
 if all(path.is_file() and not path.is_symlink() and path.read_text()==text for path,text in targets.items()):
  checked('systemctl','is-active',p['unit']+'.timer'); raise SystemExit(0)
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
  checked('systemctl','is-active',p['unit']+'.timer'); raise SystemExit(0)
 # Never replace an existing schedule with different retention or execution details.
 if any(path.exists() or path.is_symlink() for path in targets): raise RuntimeError('Existing direct cleanup differs; inspect its settings')
 with tempfile.TemporaryDirectory(prefix='v8-ci-direct-clean-') as tmp:
  for suffix in ['service','timer']:
   pathlib.Path(tmp,p['unit']+'.'+suffix).write_text(p[suffix])
  checked('systemd-analyze','verify',tmp+'/'+p['unit']+'.service',tmp+'/'+p['unit']+'.timer')
 created=[]
 try:
  for path,text in targets.items():
   fd=os.open(path,os.O_WRONLY|os.O_CREAT|os.O_EXCL,0o644); created.append(path)
   with os.fdopen(fd,'w') as output: output.write(text)
  checked('systemctl','daemon-reload')
  checked('systemctl','enable','--now',p['unit']+'.timer')
  checked('systemctl','is-active',p['unit']+'.timer')
 except BaseException:
  subprocess.run(['systemctl','disable','--now',p['unit']+'.timer'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
  for path in reversed(created): path.unlink()
  subprocess.run(['systemctl','daemon-reload'],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
  raise
""";
}
