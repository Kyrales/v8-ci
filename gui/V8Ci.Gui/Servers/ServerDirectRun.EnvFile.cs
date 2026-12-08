using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Servers;

internal sealed partial class ServerDirectRun
{
    internal static string? ValidateCiEnvFilePath(IReadOnlyDictionary<string, string> environment)
    {
        if (!environment.TryGetValue("CI_ENV_FILE", out var raw) || string.IsNullOrEmpty(raw))
            return null;
        try
        {
            var validated = ServerSsh.ValidateAbsolutePath(raw);
            if (validated == "/")
                throw new ArgumentException("Путь к файлу не может быть корневым каталогом «/».");
            return validated;
        }
        catch (ArgumentException error)
        {
            throw new IOException($"Некорректный путь CI_ENV_FILE «{raw}»: {error.Message}", error);
        }
    }

    internal const string EnvFileParserPython = """
import os, re, stat

_ENV_NAME_RE = re.compile(r'^[A-Za-z_][A-Za-z0-9_]*$')
_EXPORT_RE = re.compile(r'^export[ \t]+(.*)$')
_MAX_ENV_FILE_BYTES = 1048576

def parse_ci_env_text(text, path):
 if '\x00' in text:
  raise ValueError(f'{path}: файл содержит недопустимый нулевой байт.')
 if text.startswith('\ufeff'):
  text = text[1:]
 result = {}
 for number, raw_line in enumerate(text.split('\n'), 1):
  if raw_line.endswith('\r'):
   raw_line = raw_line[:-1]
  stripped = raw_line.lstrip(' \t')
  if not stripped or stripped.startswith('#'):
   continue
  match = _EXPORT_RE.match(stripped)
  if match:
   stripped = match.group(1).lstrip(' \t')
  if '=' not in stripped:
   raise ValueError(f'{path}:{number}: ожидается формат KEY=VALUE.')
  raw_name, raw_rest = stripped.split('=', 1)
  name = raw_name.strip(' \t')
  if not _ENV_NAME_RE.match(name):
   raise ValueError(f'{path}:{number}: некорректное имя переменной.')
  rest = raw_rest.lstrip(' \t')
  if not rest or (raw_rest[:1] in (' ', '\t') and rest.startswith('#')):
   result[name] = ''
   continue
  if rest[0] in ("'", '"'):
   quote = rest[0]
   chars = []
   idx = 1
   closed = False
   while idx < len(rest):
    ch = rest[idx]
    idx += 1
    if ch == quote:
     closed = True
     break
    if quote == '"' and ch == '\\':
     if idx >= len(rest):
      break
     esc = rest[idx]
     idx += 1
     if esc == 'n':
      chars.append('\n')
     elif esc == 'r':
      chars.append('\r')
     elif esc == 't':
      chars.append('\t')
     elif esc in ('"', '\\'):
      chars.append(esc)
     else:
      raise ValueError(f'{path}:{number}: неподдерживаемое экранирование в кавычках.')
    else:
     chars.append(ch)
   if not closed:
    raise ValueError(f'{path}:{number}: незакрытые кавычки.')
   tail = rest[idx:].lstrip(' \t')
   if tail and not tail.startswith('#'):
    raise ValueError(f'{path}:{number}: неожиданный текст после закрывающей кавычки.')
   result[name] = ''.join(chars)
  else:
   comment_idx = -1
   for pos in range(1, len(rest)):
    if rest[pos] == '#' and rest[pos - 1] in (' ', '\t'):
     comment_idx = pos
     break
   unquoted = rest[:comment_idx] if comment_idx >= 0 else rest
   result[name] = unquoted.rstrip(' \t')
 return result

def read_ci_env_file(path):
 flags = os.O_RDONLY | getattr(os, 'O_NONBLOCK', 0)
 try:
  fd = os.open(path, flags)
 except OSError as error:
  raise OSError(f'{path}: {error.strerror or error}') from error
 with os.fdopen(fd, 'rb') as stream:
  info = os.fstat(stream.fileno())
  if not stat.S_ISREG(info.st_mode):
   raise ValueError(f'{path}: путь не является обычным файлом.')
  if info.st_size > _MAX_ENV_FILE_BYTES:
   raise ValueError(f'{path}: размер файла превышает 1 МБ.')
  raw = stream.read(_MAX_ENV_FILE_BYTES + 1)
  if len(raw) > _MAX_ENV_FILE_BYTES:
   raise ValueError(f'{path}: размер файла превышает 1 МБ.')
 try:
  text = raw.decode('utf-8', errors='strict')
 except UnicodeDecodeError as error:
  raise ValueError(f'{path}: файл не является корректным UTF-8 ({error.reason}).') from error
 return parse_ci_env_text(text, path)
""";

    internal static readonly string InspectEnvFileScript = "# inspect-env-file\n" + EnvFileParserPython + "\n" + """
import json, sys
try:
 values = read_ci_env_file(p['envFile'])
except Exception as error:
 print(str(error), file=sys.stderr)
 sys.exit(1)
print(json.dumps(list(values.keys())))
""";

    internal async Task<HashSet<string>> InspectEnvFileAsync(string envFilePath, CancellationToken ct)
    {
        var result = await ssh.RunAsync("python3 -", ct, PythonParameters(new { envFile = envFilePath }) + InspectEnvFileScript);
        if (result.ExitCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(result.Error) ? result.Output.Trim() : result.Error.Trim();
            throw new IOException($"Не удалось прочитать серверный файл CI_ENV_FILE «{envFilePath}»: {reason}");
        }
        var keys = JsonSerializer.Deserialize<string[]>(result.Output)
            ?? throw new IOException($"Не получен список переменных из серверного файла CI_ENV_FILE «{envFilePath}».");
        return new HashSet<string>(keys, StringComparer.Ordinal);
    }

    internal const string ReadConsolePython = """
def _scan_secret_kmp(raw, sb, boundary, intervals):
 m = len(sb)
 n = len(raw)
 if m == 0 or n == 0:
  return 0
 start_pos = max(0, boundary - m + 1)
 scan_len = n - start_pos
 if scan_len <= 0:
  return 0
 pi_len = m if m <= scan_len else scan_len
 pi = [0] * pi_len
 j = 0
 for i in range(1, pi_len):
  while j > 0 and sb[i] != sb[j]:
   j = pi[j - 1]
  if sb[i] == sb[j]:
   j += 1
  pi[i] = j
 j = 0
 for offset in range(start_pos, n):
  b = raw[offset]
  while j > 0 and b != sb[j]:
   j = pi[j - 1]
  if b == sb[j]:
   j += 1
   if j == m:
    intervals.append((offset - m + 1, offset + 1))
    j = pi[m - 1]
 return j

def read_redacted_console(root, read_fn, physical_fn=lambda p: p, active=False):
 secrets = []
 marker = root / 'ci_env_file.json'
 if marker.exists() or marker.is_symlink():
  snapshot = root / 'ci_env_redactions.json'
  if not snapshot.exists() and not snapshot.is_symlink():
   err_file = root / 'ci_env_error.json'
   if err_file.exists() or err_file.is_symlink():
    try:
     err_payload = json.loads(read_fn(err_file).lstrip('\ufeff'))
     err_path = err_payload.get('path') if isinstance(err_payload, dict) else None
     err_msg = err_payload.get('error') if isinstance(err_payload, dict) else None
     if isinstance(err_path, str) and err_path and isinstance(err_msg, str) and err_msg:
      return f'[Вывод консоли скрыт: ошибка чтения CI_ENV_FILE ({err_path}): {err_msg}]'
    except Exception:
     pass
  try:
   if not snapshot.exists() and not snapshot.is_symlink():
    raise FileNotFoundError(str(snapshot))
   payload = json.loads(read_fn(snapshot).lstrip('\ufeff'))
   raw_secrets = payload.get('secrets') if isinstance(payload, dict) else None
   if not isinstance(raw_secrets, list) or not all(isinstance(item, str) for item in raw_secrets):
    raise ValueError('некорректный формат снимка секретов запуска')
   secrets = sorted({s for s in raw_secrets if s}, key=len, reverse=True)
  except Exception as error:
   return f'[Вывод консоли скрыт: не удалось прочитать снимок секретов CI_ENV_FILE запуска ({snapshot}): {error}]'
 secret_bytes = [s.encode('utf-8') for s in secrets]
 overlap = max((len(sb) for sb in secret_bytes), default=0)
 mask = '[скрыто]'.encode('utf-8')
 parts = []
 for name in ['stderr.log', 'bootstrap.log']:
  path = root / name
  if path.exists():
   with open(physical_fn(path), 'rb') as stream:
    size = os.fstat(stream.fileno()).st_size
    tail_start = max(0, size - 65536)
    seek_pos = max(0, tail_start - overlap)
    stream.seek(seek_pos)
    raw = stream.read(max(0, size - seek_pos))
    boundary = tail_start - seek_pos
   intervals = []
   holdback = 0
   for sb in secret_bytes:
    k = _scan_secret_kmp(raw, sb, boundary, intervals)
    if active and k > holdback:
     holdback = k
   intervals.sort()
   merged = []
   for start, end in intervals:
    if merged and start <= merged[-1][1]:
     merged[-1] = (merged[-1][0], max(merged[-1][1], end))
    else:
     merged.append((start, end))
   safe_end = max(boundary, len(raw) - holdback) if active else len(raw)
   for start, end in merged:
    if start < safe_end < end:
     safe_end = max(boundary, start)
     break
   out = bytearray()
   cursor = boundary
   for start, end in merged:
    if end <= boundary:
     continue
    if start >= safe_end:
     break
    if start > cursor:
     out.extend(raw[cursor:start])
    out.extend(mask)
    if end > cursor:
     cursor = end
   if cursor < safe_end:
    out.extend(raw[cursor:safe_end])
   text = bytes(out).decode('utf-8', errors='replace')
   if text:
    parts.append(text)
 return '\n'.join(parts)
""";

    internal const string WorkerBuildEnvironmentPython = """
def extract_ci_env_redactions(ci_values):
 seen = set()
 secrets = []
 for value in ci_values.values():
  if not value:
   continue
  for part in [value, *value.replace('\r\n', '\n').replace('\r', '\n').split('\n')]:
   if part and part not in seen:
    seen.add(part)
    secrets.append(part)
 secrets.sort(key=len, reverse=True)
 return secrets

def write_private_json(root, stem, payload):
 target = root / f'{stem}.json'
 tmp = root / f'{stem}.tmp'
 flags = os.O_WRONLY | os.O_CREAT | os.O_TRUNC | getattr(os, 'O_NOFOLLOW', 0)
 fd = os.open(tmp, flags, 0o600)
 with os.fdopen(fd, 'w', encoding='utf-8') as stream:
  stream.write(json.dumps(payload, ensure_ascii=False))
 os.replace(tmp, target)

def write_ci_env_redactions(root, ci_values):
 write_private_json(root, 'ci_env_redactions', {'secrets': extract_ci_env_redactions(ci_values)})

def write_ci_env_error(root, path, error):
 write_private_json(root, 'ci_env_error', {'path': str(path), 'error': str(error)})

def build_worker_environment(base_env, request, root=None):
 environment = dict(base_env)
 ci_env_file = request.get('ci_env_file')
 if ci_env_file:
  allowed = set(request.get('allowed_env') or ())
  try:
   ci_values = read_ci_env_file(ci_env_file)
  except Exception as error:
   if root is not None:
    write_ci_env_error(root, ci_env_file, error)
   raise
  if root is not None:
   write_ci_env_redactions(root, ci_values)
  for key, value in ci_values.items():
   if key in allowed:
    environment[key] = value
 environment.update(request.get('environment') or {})
 return environment
""";

    internal static HashSet<string> CollectUsedEnvironmentNames(
        JsonObject effective,
        JsonObject runnerConfig,
        string pipeline,
        IReadOnlyList<string>? onlyStages)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        CollectNodeReferences(effective, names);
        CollectNodeReferences(runnerConfig, names);
        if (effective["sonar"] is JsonObject sonar)
        {
            var tokenEnv = sonar["token_env"] is JsonValue tokenVal && tokenVal.TryGetValue<string>(out var t) && t.Length > 0
                ? t
                : "SONAR_TOKEN";
            names.Add(tokenEnv);
        }
        var executorEnv = effective["default_profile"] is JsonValue profVal && profVal.TryGetValue<string>(out var profileName)
            ? effective["profiles"]?[profileName]?["executor"]?["env"] as JsonArray
            : effective["executor"]?["env"] as JsonArray;
        AddEnvArray(executorEnv, names);
        if ((onlyStages is null || onlyStages.Contains("v8.prepare", StringComparer.Ordinal)) &&
            effective["prepare"]?["after"] is JsonArray prepareAfter)
        {
            foreach (var item in prepareAfter.OfType<JsonObject>())
                AddEnvArray(item["env"] as JsonArray, names);
        }
        var pipelineNode = effective["pipelines"]?[pipeline];
        var steps = pipelineNode as JsonArray ?? (pipelineNode as JsonObject)?["steps"] as JsonArray;
        if (steps is not null)
        {
            for (var position = 0; position < steps.Count; position++)
            {
                if (steps[position] is not JsonObject step) continue;
                var stepName = step["step"] is JsonValue stepVal && stepVal.TryGetValue<string>(out var s) ? s : null;
                var stageId = stepName == "exec" ? $"exec.{position}" : stepName;
                if (onlyStages is not null && stageId is not null && !onlyStages.Contains(stageId, StringComparer.Ordinal))
                    continue;
                AddEnvArray(step["env"] as JsonArray, names);
            }
        }
        return names;
    }

    private static void CollectNodeReferences(JsonNode node, HashSet<string> names)
    {
        foreach (Match match in Regex.Matches(node.ToJsonString(), @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}"))
            names.Add(match.Groups[1].Value);
    }

    private static void AddEnvArray(JsonArray? array, HashSet<string> names)
    {
        if (array is null) return;
        foreach (var item in array)
            if (item is JsonValue val && val.TryGetValue<string>(out var key) && key.Length > 0)
                names.Add(key);
    }
}
