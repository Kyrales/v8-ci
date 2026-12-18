using System.IO;
using System.Text.Json.Nodes;
using YamlDotNet.Core;

namespace V8Ci.Gui.Servers;

internal sealed partial class ServerDirectRun
{
    internal static async Task PrepareGitLabAllureLocksAsync(ServerProfile profile, IServerSsh ssh, CiProviderClient client,
        CiProjectLink project, string token, CiRef reference, Func<bool> isCurrent, CancellationToken ct)
    {
        var (commit, protectedRef) = await client.ReadGitLabRefAsync(project, token, reference, ct);
        var configuration = await client.ReadGitLabRepositoryFileAsync(project, token, "v8ci.yaml", commit, ct);
        if (configuration is null) return;
        var request = ReadGitLabAllureLock(configuration);
        if (request is null) return;

        var root = request.ExpandedPath;
        if (request.EnvVarName is { } variableName)
        {
            var variable = await client.ReadGitLabVariableAsync(project, token, variableName, ct);
            root = ReadGitLabPathVariable(variable, variableName, protectedRef);
        }

        var policy = ValidateNonRootAbsoluteLinuxPath(profile.PolicyPath, nameof(profile.PolicyPath));
        var policyVariable = await client.ReadGitLabVariableAsync(project, token, "V8_CI_POLICY", ct);
        if (policyVariable is not null && ReadGitLabPathVariable(policyVariable, "V8_CI_POLICY", protectedRef) != policy)
            throw new IOException("Политика V8_CI_POLICY GitLab отличается от политики в карточке сервера.");

        var runners = await client.ListProjectRunnersAsync(project, token, ct);
        var eligible = runners.Where(runner => runner.RunnerType == "project_type" &&
            (profile.LaunchRunnerName is null || runner.Description == profile.LaunchRunnerName)).ToArray();
        if (eligible.Length != 1)
            throw new IOException("Для проверки общих блокировок Allure нужен однозначно определённый Runner проекта GitLab.");

        if (await client.ReadGitLabRefAsync(project, token, reference, ct) != (commit, protectedRef))
            throw new IOException("Ветка или тег GitLab изменились во время проверки Allure. Повторите операцию.");
        ct.ThrowIfCancellationRequested();
        if (!isCurrent()) throw new OperationCanceledException(ct);

        var script = PythonParameters(new
        {
            root, policy, runnerId = eligible[0].Id, instance = project.InstanceUrl.AbsoluteUri
        }) + GitLabAllureLockScript;
        var result = await ssh.RunAsync("python3 -", ct, script);
        if (result.ExitCode == 77)
        {
            if (!isCurrent()) throw new OperationCanceledException(ct);
            result = await ssh.RunAsync(RootPython, ct, script);
        }
        if (result.ExitCode != 0)
            throw new IOException("Не удалось подготовить общие блокировки Allure для Runner GitLab. " + result.Error.Trim());
    }

    internal static SharedLockRequest? ReadGitLabAllureLock(string configuration)
    {
        try
        {
            var config = ParseConfiguration(configuration);
            var nested = ((config["report"] as JsonObject)?["publish"] as JsonObject)?["allure"];
            if ((nested ?? config["allure"]) is not JsonObject allure || allure["publish_mode"]?.ToString() != "live" ||
                allure["locks"] is null) return null;
            if (allure["locks"] is JsonObject { } locks && (locks["mode"]?.ToString() == "local" || locks["root"]?.ToString() == "${ALLURE_LOCK_ROOT}")) return null;
            var scope = new JsonObject { ["allure"] = new JsonObject { ["locks"] = allure["locks"]!.DeepClone() } };
            return CollectAndValidateLockRequests(scope, AppContext.BaseDirectory, new Dictionary<string, string>(),
                allowDeferredServerEnv: true).SharedRequests.Single();
        }
        catch (YamlException)
        { throw new IOException("Не удалось прочитать конфигурацию Allure в v8ci.yaml из GitLab."); }
    }

    private static string ReadGitLabPathVariable(GitLabImageVariable? variable, string name, bool protectedRef)
    {
        if (variable is null || variable.Protected && !protectedRef || variable.VariableType != "env_var")
            throw new IOException($"Переменная пути {name} недоступна на выбранной ветке или теге GitLab.");
        try { return ValidateAndNormalizeSharedLinuxPath(variable.Value, name); }
        catch (IOException) { throw new IOException($"Переменная {name} должна содержать абсолютный путь Linux."); }
    }

    internal static readonly string GitLabAllureLockScript = SharedLockPolicyParserPython + "\n" +
        SharedLockInspectorPython + "\n" + SharedLockRepairPython + "\n" + GitLabAllureLockPython +
        "\nprepare_gitlab_allure_main()\n";

    internal const string GitLabAllureLockPython = """
def _gitlab_command(*args):
 result = subprocess.run(args,
                         stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=10)
 if result.returncode:
  raise RuntimeError('Локальный Docker не подтвердил конфигурацию или доступ Runner.')
 return result.stdout.strip()

_GITLAB_DOCKER = ('docker', '--host', 'unix:///var/run/docker.sock')

def _read_gitlab_host_file(path, byte_limit, allowed_owner=0):
 parent = _open_dir_chain_nofollow(posixpath.dirname(path))
 try:
  fd = os.open(posixpath.basename(path), os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=parent)
  with os.fdopen(fd, 'rb') as stream:
   st = os.fstat(stream.fileno())
   if not stat.S_ISREG(st.st_mode) or st.st_uid not in (0, allowed_owner) or st.st_mode & 0o022:
    raise RuntimeError('Конфигурация Runner или политика допускает изменение неподтверждённым пользователем.')
   data = stream.read(byte_limit + 1)
   if len(data) > byte_limit:
    raise RuntimeError('Превышен допустимый размер конфигурации Runner или политики.')
   return data
 finally:
  os.close(parent)

def _gitlab_binding(mounts, path):
 matches = [m for m in mounts if path == m['Destination'] or path.startswith(m['Destination'].rstrip('/') + '/')]
 if not matches:
  return None
 mount = max(matches, key=lambda m: len(m['Destination']))
 if mount.get('Type') != 'bind':
  return None
 return mount['Source'] + path[len(mount['Destination']):], mount.get('RW') is True

def _gitlab_runner_arg(args, key):
 for index, value in enumerate(args):
  if value == key and index + 1 < len(args):
   return args[index + 1]
  if value.startswith(key + '='):
   return value[len(key) + 1:]
 return None

def _gitlab_container_config(image, entrypoint, args, mounts):
 image_name = image.rsplit('/', 1)[-1].split('@', 1)[0].split(':', 1)[0]
 known_image = image_name in ('gitlab-runner', 'v8-ci-runner')
 has_runner_command = any(posixpath.basename(arg) == 'gitlab-runner' for arg in [entrypoint, *args])
 if 'run' not in args or not (known_image or has_runner_command):
  return None
 path = _gitlab_runner_arg(args, '--config') or '/etc/gitlab-runner/config.toml'
 return _gitlab_binding(mounts, path)

def _gitlab_registered_runner(settings_path, runner_id, instance, owner=0):
 try:
  import tomllib
 except ModuleNotFoundError:
  raise RuntimeError('Для чтения конфигурации GitLab Runner требуется Python 3.11 или новее на SSH-сервере.') from None
 settings = tomllib.loads(_read_gitlab_host_file(settings_path, _MAX_POLICY_BYTES, owner).decode('utf-8'))
 runners = [r for r in settings.get('runners', [])
            if r.get('id') == runner_id and r.get('url', '').rstrip('/') == instance.rstrip('/')]
 if not runners:
  return False
 if len(runners) != 1 or runners[0].get('executor') != 'shell':
  raise RuntimeError('Для выбранного GitLab Runner не подтверждён shell executor.')
 return True

def _gitlab_native_runner(runner_id, instance):
 import pwd
 for pid in os.listdir('/proc'):
  if not pid.isdecimal():
   continue
  process = '/proc/' + pid
  try:
   # A container's process also appears in /proc. Check its mount namespace before using host paths.
   with open(process + '/cmdline', 'rb') as stream:
    args = os.fsdecode(stream.read(65536)).rstrip('\0').split('\0')
   if posixpath.basename(args[0]) != 'gitlab-runner' or 'run' not in args:
    continue
   if os.stat(process + '/ns/mnt').st_ino != os.stat('/proc/self/ns/mnt').st_ino:
    continue
   owner = os.stat(process).st_uid
   account = pwd.getpwuid(owner)
   config = _gitlab_runner_arg(args, '--config') or ('/etc/gitlab-runner/config.toml' if owner == 0
                 else posixpath.join(account.pw_dir, '.gitlab-runner/config.toml'))
   if _gitlab_registered_runner(config, runner_id, instance, owner):
    user = _gitlab_runner_arg(args, '--user') or _gitlab_runner_arg(args, '-u') or account.pw_name
    target = pwd.getpwnam(user).pw_uid
    if target == os.geteuid():
     yield ()
    elif os.geteuid() == 0:
     yield ('runuser', '--user', user, '--')
    else:
     raise PermissionError()
  except (FileNotFoundError, ProcessLookupError):
   continue
  except PermissionError:
   if os.geteuid() == 0:
    raise
   # The SSH account may be unable to inspect a root-owned manager. Retry through sudo if needed.
   continue

def _gitlab_runner(runner_id, instance, root, policy):
 matches = list(_gitlab_native_runner(runner_id, instance))
 if os.path.exists('/var/run/docker.sock') and shutil.which('docker'):
  if not os.access('/var/run/docker.sock', os.W_OK):
   if not matches:
    raise PermissionError()
  else:
   ids = _gitlab_command(*_GITLAB_DOCKER, 'ps', '--quiet').splitlines()
   if ids:
    # Inspect only selected fields. Docker environment and runner tokens stay on the host.
    details = _gitlab_command(*_GITLAB_DOCKER, 'inspect', '--format',
        '{{.Id}}\t{{json .Config.Image}}\t{{json .Path}}\t{{json .Mounts}}\t{{json .Args}}\t{{json .HostConfig.UsernsMode}}', *ids)
    for line in details.splitlines():
     container, *fields = line.split('\t')
     image, entrypoint, mounts, args, userns = map(json.loads, fields)
     args = args or []
     config = _gitlab_container_config(image, entrypoint, args, mounts)
     if config is None or not _gitlab_registered_runner(config[0], runner_id, instance):
      continue
     user = _gitlab_runner_arg(args, '--user') or _gitlab_runner_arg(args, '-u')
     if not isinstance(user, str) or not re.fullmatch(r'[A-Za-z0-9_][A-Za-z0-9_.-]*', user) or userns not in ('', 'host'):
      raise RuntimeError('Не удалось определить пользователя shell Runner из параметров его запуска.')
     if _gitlab_binding(mounts, root) != (root, True) or _gitlab_binding(mounts, policy) not in ((policy, True), (policy, False)):
      raise RuntimeError('Каталог Allure или политика не смонтированы в Runner по подтверждённому пути сервера.')
     if any(m['Destination'].startswith(root + '/') for m in mounts):
      raise RuntimeError('Каталог Allure содержит вложенные монтирования Runner.')
     matches.append((*_GITLAB_DOCKER, 'exec', '--user', user, container))
 if not matches and os.geteuid() != 0:
  raise PermissionError()
 if len(matches) != 1:
  raise RuntimeError('На SSH-сервере не найден единственный выбранный shell Runner GitLab.')
 return matches[0]

def _repair_gitlab_protocol(dir_fd, uid, groups):
 directory = os.fstat(dir_fd)
 mode = stat.S_IMODE(directory.st_mode)
 group_name = groups.get(directory.st_gid)
 if group_name is None and uid == 0 and directory.st_gid != 0:
  group_name = _group_name(directory.st_gid)
  if group_name == str(directory.st_gid):
   group_name = None
 common_group = directory.st_gid != 0 and group_name is not None and group_name not in _PRIVILEGED_GROUPS
 # Preserve an explicitly group-shared directory. A dedicated directory stays owner-only.
 target = 0o2770 if common_group and mode & 0o2020 else 0o700
 if mode & 0o002 or (target == 0o700 and (directory.st_uid != uid or mode & 0o2020)):
  raise RuntimeError('Владелец или группа каталога Allure не подтверждены для безопасного изменения прав.')

 entries = []
 try:
  for name in sorted(os.listdir(dir_fd)):
   if name.startswith('.') or not name.endswith(('.lock', '.owner.json', '.dirty')):
    continue
   try:
    fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=dir_fd)
   except FileNotFoundError:
    continue
   entries.append((name, fd))
   item = os.fstat(fd)
   if not stat.S_ISREG(item.st_mode) or item.st_nlink != 1 or item.st_dev != directory.st_dev:
    raise RuntimeError('Объект протокола Allure не является обычным файлом выделенного каталога.')
   file_mode = stat.S_IMODE(item.st_mode)
   if target == 0o2770 and item.st_gid != directory.st_gid:
    raise RuntimeError('Группа файла протокола отличается от общей группы каталога Allure.')
   if target == 0o700 and uid != 0 and item.st_uid != uid:
    raise RuntimeError('Владелец файла протокола отличается от пользователя Runner.')
   if file_mode != 0o660 and (file_mode not in (0o600, 0o640, 0o644, 0o664) or item.st_uid not in (uid, 0)):
    raise RuntimeError('Права или владелец файла протокола Allure требуют ручной проверки.')

  if mode == target and all(stat.S_IMODE(os.fstat(fd).st_mode) == 0o660 for _, fd in entries):
   return
  # Acquire actual lock-file leases without replacing inodes or touching owner/dirty marker contents.
  for name, fd in entries:
   if name.endswith('.lock'):
    try:
     fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
     raise RuntimeError('В каталоге Allure есть активная блокировка. Повторите после завершения публикации.') from None
  for name, fd in entries:
   item = os.fstat(fd)
   current = os.stat(name, dir_fd=dir_fd, follow_symlinks=False)
   if (item.st_dev, item.st_ino, item.st_nlink) != (current.st_dev, current.st_ino, 1):
    raise RuntimeError('Файл протокола Allure изменился во время проверки.')
  if mode != target:
   os.fchmod(dir_fd, target)
  for _, fd in entries:
   if stat.S_IMODE(os.fstat(fd).st_mode) != 0o660:
    os.fchmod(fd, 0o660)
 finally:
  for _, fd in entries:
   os.close(fd)

def _prepare_gitlab_allure():
 root, error = _validate_shared_linux_path(p['root'])
 policy, policy_error = _validate_shared_linux_path(p['policy'])
 if error or policy_error or root == policy or posixpath.normpath(root) != root:
  raise RuntimeError('Некорректный серверный путь блокировок или политики Allure.')
 approved = parse_and_validate_host_policy(_read_gitlab_host_file(policy, _MAX_POLICY_BYTES).decode('utf-8'), policy)
 allowed = [_canonicalize_policy_entry(path, posixpath.dirname(policy))[0] for path in approved['approved_shared_lock_roots']]
 if root not in allowed:
  raise RuntimeError('Каталог Allure отсутствует в списке разрешённых каталогов политики сервера.')
 command = _gitlab_runner(p['runnerId'], p['instance'], root, policy)
 uid = int(_gitlab_command(*command, 'id', '-u'))
 gids = [int(gid) for gid in _gitlab_command(*command, 'id', '-G').split()]
 names = _gitlab_command(*command, 'id', '-Gn').split()
 groups = dict(zip(gids, names, strict=True))
 dir_fd = _open_dir_chain_nofollow(root)
 try:
  directory = os.fstat(dir_fd)
  identity = f'{directory.st_dev}:{directory.st_ino}:{directory.st_uid}:{directory.st_gid}'
  if _gitlab_command(*command, 'stat', '-Lc', '%d:%i:%u:%g', '--', root) != identity:
   raise RuntimeError('Каталог Allure внутри Runner не совпадает с каталогом на сервере.')
  policy_stat = os.stat(policy, follow_symlinks=False)
  policy_identity = f'{policy_stat.st_dev}:{policy_stat.st_ino}:{policy_stat.st_uid}:{policy_stat.st_gid}'
  if _gitlab_command(*command, 'stat', '-Lc', '%d:%i:%u:%g', '--', policy) != policy_identity:
   raise RuntimeError('Политика внутри Runner не совпадает с файлом политики на сервере.')
  _gitlab_command(*command, 'test', '-r', policy)
  _repair_gitlab_protocol(dir_fd, uid, groups)
  if _run_flock_probe(f'/proc/self/fd/{dir_fd}') is not None:
   raise RuntimeError('Сервер не подтвердил работу файловой блокировки Allure.')
  _gitlab_command(*command, 'sh', '-ec', '''
    test -r "$1" && test -w "$1" && test -x "$1"
    for file in "$1"/*.lock "$1"/*.owner.json "$1"/*.dirty; do
      [ -e "$file" ] || continue
      test -f "$file" && test -r "$file" && test -w "$file"
    done
  ''', 'verify-allure-locks', root)
 finally:
  os.close(dir_fd)

def prepare_gitlab_allure_main():
 try:
  _prepare_gitlab_allure()
 except PermissionError:
  print('Для проверки или настройки Allure необходим доступ к Runner и каталогу блокировок.', file=sys.stderr)
  sys.exit(77 if os.geteuid() else 1)
 except RuntimeError as err:
  print(str(err), file=sys.stderr)
  sys.exit(1)
 except Exception:
  print('Не удалось безопасно прочитать конфигурацию Runner или проверить каталог Allure.', file=sys.stderr)
  sys.exit(1)
""";
}
