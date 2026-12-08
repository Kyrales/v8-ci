using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace V8Ci.Gui.Servers;

internal enum SharedLockStatus
{
    Ready,
    Fixable,
    Blocked
}

internal sealed record SharedLockGroupCandidate(string Name, int Gid);

internal sealed record SharedLockDirectoryPlan(
    string Path,
    bool Exists,
    string? CurrentOwner,
    string? CurrentGroup,
    string? CurrentMode,
    string TargetMode,
    string? TargetGroup,
    string[] SegmentsToCreate,
    string? ExistingIdentity);

internal sealed record SharedLockDiagnostic(
    string Code,
    string FieldPath,
    string PathDisplay,
    string Reason,
    bool Fixable);

internal sealed record SharedLockRepairPlan(
    string PolicyPath,
    string PolicyFingerprint,
    string SshUser,
    bool RequiresPrivilegeEscalation,
    string[] ApprovedRootsToAdd,
    SharedLockDirectoryPlan[] DirectoriesToPrepare,
    bool GrantPolicyRead,
    string? RecommendedGroup,
    SharedLockGroupCandidate[] GroupCandidates,
    SharedLockDiagnostic[] Diagnostics);

internal sealed record SharedLockPreflightResult(
    SharedLockStatus Status,
    string[] ConfirmedApprovedRoots,
    SharedLockRepairPlan? RepairPlan,
    SharedLockDiagnostic[] Diagnostics);

internal sealed partial class ServerDirectRun
{
    private static readonly JsonSerializerOptions SharedLockJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    internal async Task<SharedLockPreflightResult> InspectSharedLocksAsync(
        IReadOnlyList<SharedLockRequest> requests,
        string? ciEnvFile,
        IReadOnlyDictionary<string, string> localEnvironment,
        CancellationToken ct)
    {
        if (requests.Count == 0)
            return new SharedLockPreflightResult(SharedLockStatus.Ready, [], null, []);

        string validatedPolicyPath;
        try
        {
            validatedPolicyPath = ServerSsh.ValidateAbsolutePath(profile.PolicyPath);
            if (validatedPolicyPath == "/")
                throw new ArgumentException("Путь к файлу политики не может быть корневым каталогом «/».");
        }
        catch (ArgumentException error)
        {
            var diagnostic = new SharedLockDiagnostic(
                "policy_invalid_path",
                "profile.PolicyPath",
                profile.PolicyPath ?? "",
                $"Некорректный путь к политике хоста: {error.Message}",
                Fixable: false);
            return new SharedLockPreflightResult(SharedLockStatus.Blocked, [], null, [diagnostic]);
        }

        string? validatedCiEnvFile = null;
        if (!string.IsNullOrEmpty(ciEnvFile))
        {
            try
            {
                validatedCiEnvFile = ServerSsh.ValidateAbsolutePath(ciEnvFile);
                if (validatedCiEnvFile == "/")
                    throw new ArgumentException("Путь к файлу CI_ENV_FILE не может быть корневым каталогом «/».");
            }
            catch (ArgumentException error)
            {
                var diagnostic = new SharedLockDiagnostic(
                    "ci_env_file_invalid",
                    "CI_ENV_FILE",
                    ciEnvFile,
                    $"Некорректный путь CI_ENV_FILE: {error.Message}",
                    Fixable: false);
                return new SharedLockPreflightResult(SharedLockStatus.Blocked, [], null, [diagnostic]);
            }
        }

        // Only forward local environment variables explicitly referenced by shared lock requests.
        var neededLocalEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var request in requests)
        {
            if (request.EnvVarName is { Length: > 0 } envVarName &&
                localEnvironment.TryGetValue(envVarName, out var value))
            {
                neededLocalEnv[envVarName] = value;
            }
        }

        var requestPayloads = requests.Select(request => new
        {
            fieldPath = request.FieldPath,
            targetKind = request.TargetKind,
            expandedPath = request.ExpandedPath,
            envVarName = request.EnvVarName,
            isDeferredServerEnv = request.IsDeferredServerEnv
        }).ToArray();

        var script = PythonParameters(new
        {
            policyPath = validatedPolicyPath,
            ciEnvFile = validatedCiEnvFile,
            localEnv = neededLocalEnv,
            requests = requestPayloads
        }) + SharedLockInspectorScript;

        var commandResult = await ssh.RunAsync("python3 -", ct, script);
        if (commandResult.ExitCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(commandResult.Error)
                ? commandResult.Output.Trim()
                : commandResult.Error.Trim();
            throw new IOException($"Не удалось выполнить серверную проверку общих блокировок: {reason}");
        }

        var parsed = JsonSerializer.Deserialize<SharedLockPreflightResult>(commandResult.Output, SharedLockJsonOptions)
            ?? throw new IOException("Серверная проверка общих блокировок вернула пустой ответ.");

        return NormalizePreflightResult(parsed);
    }

    private static SharedLockPreflightResult NormalizePreflightResult(SharedLockPreflightResult result)
    {
        var diagnostics = result.Diagnostics ?? [];
        if (result.Status == SharedLockStatus.Blocked || diagnostics.Any(d => !d.Fixable))
        {
            var finalDiagnostics = diagnostics.Length > 0
                ? diagnostics
                : [new SharedLockDiagnostic("preflight_blocked", "locks", "", "Запуск с общими блокировками заблокирован.", false)];
            return new SharedLockPreflightResult(SharedLockStatus.Blocked, [], null, finalDiagnostics);
        }

        if (result.Status == SharedLockStatus.Fixable)
        {
            if (result.RepairPlan is null)
            {
                var fallback = new SharedLockDiagnostic(
                    "missing_repair_plan",
                    "locks",
                    "",
                    "Серверная проверка не сформировала план настройки общих блокировок.",
                    Fixable: false);
                return new SharedLockPreflightResult(SharedLockStatus.Blocked, [], null, [.. diagnostics, fallback]);
            }
            return result with { ConfirmedApprovedRoots = [], Diagnostics = diagnostics };
        }

        return new SharedLockPreflightResult(
            SharedLockStatus.Ready,
            (result.ConfirmedApprovedRoots ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            null,
            diagnostics);
    }

    internal const string SharedLockPolicyParserPython = """
import re

_LEASE_RE = re.compile(r'^([0-9]+)(ms|s|m|h)$')
_INT_RE = re.compile(r'^[+-]?(?:0|[1-9][0-9]*)$')
_FLOAT_RE = re.compile(r'^[+-]?(?:0|[1-9][0-9]*)\.[0-9]+(?:[eE][+-]?[0-9]+)?$')
_PROTOCOL_MAX_HANDOFF_BYTES = 64 * 1024 * 1024
_PROTOCOL_MAX_HANDOFF_FILE_BYTES = 16 * 1024 * 1024
_PROTOCOL_MAX_HANDOFF_FILES = 2048
_U64_MAX = (1 << 64) - 1

def _strip_yaml_comment(line):
 i = 0
 n = len(line)
 quote = None
 while i < n:
  ch = line[i]
  if quote is None:
   if ch in ("'", '"'):
    quote = ch
   elif ch == '#' and (i == 0 or line[i - 1] in (' ', '\t')):
    return line[:i].rstrip(' \t')
  elif quote == "'":
   if ch == "'":
    if i + 1 < n and line[i + 1] == "'":
     i += 1
    else:
     quote = None
  else:
   if ch == '\\':
    i += 1
   elif ch == '"':
    quote = None
  i += 1
 return line.rstrip(' \t')

def _parse_single_quoted(text, pos):
 pos += 1
 chars = []
 n = len(text)
 while pos < n:
  ch = text[pos]
  if ch == "'":
   if pos + 1 < n and text[pos + 1] == "'":
    chars.append("'")
    pos += 2
   else:
    return ''.join(chars), pos + 1
  else:
   chars.append(ch)
   pos += 1
 raise ValueError('незакрытая одинарная кавычка в YAML')

def _parse_double_quoted(text, pos):
 pos += 1
 chars = []
 n = len(text)
 esc_map = {'n': '\n', 'r': '\r', 't': '\t', '"': '"', '\\': '\\', '/': '/', 'b': '\b', 'f': '\f', '0': '\x00', ' ': ' '}
 while pos < n:
  ch = text[pos]
  if ch == '"':
   return ''.join(chars), pos + 1
  if ch == '\\':
   pos += 1
   if pos >= n:
    raise ValueError('незавершённая escape-последовательность в YAML')
   esc = text[pos]
   pos += 1
   if esc in esc_map:
    chars.append(esc_map[esc])
   elif esc == 'x' and pos + 2 <= n:
    chars.append(chr(int(text[pos:pos + 2], 16)))
    pos += 2
   elif esc == 'u' and pos + 4 <= n:
    chars.append(chr(int(text[pos:pos + 4], 16)))
    pos += 4
   else:
    raise ValueError(f'неподдерживаемое экранирование YAML: \\{esc}')
  else:
   chars.append(ch)
   pos += 1
 raise ValueError('незакрытая двойная кавычка в YAML')

def _decode_plain_scalar(raw):
 if raw in ('', 'null', 'Null', 'NULL', '~'):
  return None
 if raw in ('true', 'True', 'TRUE'):
  return True
 if raw in ('false', 'False', 'FALSE'):
  return False
 if _INT_RE.match(raw):
  return int(raw)
 if _FLOAT_RE.match(raw):
  return float(raw)
 if raw[0] in ('&', '*', '!', '%', '@', '`', '|', '>'):
  raise ValueError(f'неподдерживаемая конструкция YAML: {raw[0]}')
 return raw

def _skip_ws_and_comments(text, pos):
 n = len(text)
 while pos < n:
  ch = text[pos]
  if ch in (' ', '\t', '\n'):
   pos += 1
  elif ch == '#' and (pos == 0 or text[pos - 1] in (' ', '\t', '\n', ',', '[', '{')):
   nl = text.find('\n', pos)
   if nl < 0:
    return n
   pos = nl + 1
  else:
   break
 return pos

def _parse_flow_value(text, pos):
 pos = _skip_ws_and_comments(text, pos)
 if pos >= len(text):
  raise ValueError('ожидалось значение YAML')
 ch = text[pos]
 if ch in ('&', '*', '!', '%', '@', '`'):
  raise ValueError(f'неподдерживаемая конструкция YAML: {ch}')
 if ch == "'":
  return _parse_single_quoted(text, pos)
 if ch == '"':
  return _parse_double_quoted(text, pos)
 if ch == '[':
  pos += 1
  items = []
  pos = _skip_ws_and_comments(text, pos)
  if pos < len(text) and text[pos] == ']':
   return items, pos + 1
  while True:
   val, pos = _parse_flow_value(text, pos)
   items.append(val)
   pos = _skip_ws_and_comments(text, pos)
   if pos >= len(text):
    raise ValueError('незакрытый список YAML')
   if text[pos] == ',':
    pos += 1
    pos = _skip_ws_and_comments(text, pos)
    if pos < len(text) and text[pos] == ']':
     return items, pos + 1
    continue
   if text[pos] == ']':
    return items, pos + 1
   raise ValueError('ожидалась запятая или ] в списке YAML')
 if ch == '{':
  pos += 1
  mapping = {}
  pos = _skip_ws_and_comments(text, pos)
  if pos < len(text) and text[pos] == '}':
   return mapping, pos + 1
  while True:
   pos = _skip_ws_and_comments(text, pos)
   if pos >= len(text):
    raise ValueError('незакрытый словарь YAML')
   if text[pos] == "'":
    key, pos = _parse_single_quoted(text, pos)
   elif text[pos] == '"':
    key, pos = _parse_double_quoted(text, pos)
   else:
    start = pos
    while pos < len(text):
     c = text[pos]
     if c == ':' and (pos + 1 >= len(text) or text[pos + 1] in (' ', '\t', '\n', ',', '}')):
      break
     if c in ('\n', ',', '}', '{', '[', ']'):
      raise ValueError('ожидался ключ словаря YAML')
     pos += 1
    raw_key = text[start:pos].strip(' \t')
    if not raw_key or raw_key[0] in ('&', '*', '!'):
     raise ValueError('некорректный ключ словаря YAML')
    key = _decode_plain_scalar(raw_key)
   if not isinstance(key, str) or key == '':
    raise ValueError('ключ словаря YAML должен быть непустой строкой')
   if key in mapping:
    raise ValueError(f'дублирующийся ключ YAML: {key}')
   pos = _skip_ws_and_comments(text, pos)
   if pos >= len(text) or text[pos] != ':':
    raise ValueError('ожидалось двоеточие в словаре YAML')
   pos += 1
   pos = _skip_ws_and_comments(text, pos)
   if pos < len(text) and text[pos] in (',', '}'):
    val = None
   else:
    val, pos = _parse_flow_value(text, pos)
   mapping[key] = val
   pos = _skip_ws_and_comments(text, pos)
   if pos >= len(text):
    raise ValueError('незакрытый словарь YAML')
   if text[pos] == ',':
    pos += 1
    pos = _skip_ws_and_comments(text, pos)
    if pos < len(text) and text[pos] == '}':
     return mapping, pos + 1
    continue
   if text[pos] == '}':
    return mapping, pos + 1
   raise ValueError('ожидалась запятая или } в словаре YAML')
 start = pos
 while pos < len(text):
  c = text[pos]
  if c in (',', ']', '}', '\n'):
   break
  if c == '#' and pos > start and text[pos - 1] in (' ', '\t'):
   break
  if c == ':' and (pos + 1 >= len(text) or text[pos + 1] in (' ', '\t', '\n', ',', '}', ']')):
   raise ValueError('неожиданное двоеточие внутри скаляра YAML')
  pos += 1
 raw = text[start:pos].strip(' \t')
 if not raw:
  raise ValueError('пустое значение в flow-выражении YAML')
 return _decode_plain_scalar(raw), pos

def _find_mapping_colon(text):
 i = 0
 n = len(text)
 quote = None
 depth = 0
 while i < n:
  ch = text[i]
  if quote is None:
   if ch in ("'", '"'):
    quote = ch
   elif ch in ('[', '{'):
    depth += 1
   elif ch in (']', '}'):
    depth -= 1
   elif depth == 0 and ch == ':' and (i + 1 == n or text[i + 1] in (' ', '\t')):
    return i
  elif quote == "'":
   if ch == "'":
    if i + 1 < n and text[i + 1] == "'":
     i += 1
    else:
     quote = None
  else:
   if ch == '\\':
    i += 1
   elif ch == '"':
    quote = None
  i += 1
 return -1

def _parse_inline_scalar_or_flow(lines, idx, inline_text):
 trimmed = inline_text.lstrip(' \t')
 if trimmed.startswith(('{', '[')):
  combined = trimmed
  cur = idx
  while True:
   try:
    val, end_pos = _parse_flow_value(combined, 0)
    tail = _skip_ws_and_comments(combined, end_pos)
    if tail != len(combined):
     raise ValueError('неожиданный текст после flow-структуры YAML')
    return val, cur + 1
   except ValueError:
    cur += 1
    if cur >= len(lines):
     raise
    combined += '\n' + lines[cur][1]
 if trimmed.startswith("'"):
  val, end_pos = _parse_single_quoted(trimmed, 0)
  if trimmed[end_pos:].strip(' \t'):
   raise ValueError('неожиданный текст после строкового значения YAML')
  return val, idx + 1
 if trimmed.startswith('"'):
  val, end_pos = _parse_double_quoted(trimmed, 0)
  if trimmed[end_pos:].strip(' \t'):
   raise ValueError('неожиданный текст после строкового значения YAML')
  return val, idx + 1
 return _decode_plain_scalar(trimmed.strip(' \t')), idx + 1

def _parse_block_node(lines, idx, min_indent):
 if idx >= len(lines):
  return None, idx
 indent, content = lines[idx]
 if indent < min_indent:
  return None, idx
 if content == '-' or content.startswith('- '):
  return _parse_block_seq(lines, idx, indent)
 if _find_mapping_colon(content) >= 0:
  return _parse_block_map(lines, idx, indent)
 return _parse_inline_scalar_or_flow(lines, idx, content)

def _parse_block_seq(lines, idx, seq_indent):
 items = []
 while idx < len(lines):
  indent, content = lines[idx]
  if indent < seq_indent:
   break
  if indent > seq_indent:
   raise ValueError('неожиданный отступ в списке YAML')
  if not (content == '-' or content.startswith('- ')):
   break
  rest = content[1:]
  if not rest.strip(' \t'):
   idx += 1
   if idx < len(lines) and lines[idx][0] > seq_indent:
    val, idx = _parse_block_node(lines, idx, seq_indent + 1)
   else:
    val = None
   items.append(val)
   continue
  leading = len(rest) - len(rest.lstrip(' \t'))
  item_indent = seq_indent + 1 + leading
  item_text = rest.lstrip(' \t')
  colon = _find_mapping_colon(item_text)
  if colon >= 0:
   synth_lines = list(lines)
   synth_lines[idx] = (item_indent, item_text)
   val, idx = _parse_block_map(synth_lines, idx, item_indent)
   items.append(val)
  else:
   val, idx = _parse_inline_scalar_or_flow(lines, idx, item_text)
   items.append(val)
 return items, idx

def _parse_block_map(lines, idx, map_indent):
 mapping = {}
 while idx < len(lines):
  indent, content = lines[idx]
  if indent < map_indent:
   break
  if indent > map_indent:
   raise ValueError('неожиданный отступ в словаре YAML')
  if content == '-' or content.startswith('- '):
   break
  colon = _find_mapping_colon(content)
  if colon < 0:
   raise ValueError('ожидалась пара ключ: значение в YAML')
  raw_key = content[:colon].strip(' \t')
  if raw_key.startswith("'"):
   key, end_k = _parse_single_quoted(raw_key, 0)
   if raw_key[end_k:].strip(' \t'):
    raise ValueError('некорректный ключ YAML')
  elif raw_key.startswith('"'):
   key, end_k = _parse_double_quoted(raw_key, 0)
   if raw_key[end_k:].strip(' \t'):
    raise ValueError('некорректный ключ YAML')
  else:
   if not raw_key or raw_key[0] in ('&', '*', '!', '[', '{'):
    raise ValueError('некорректный ключ YAML')
   key = _decode_plain_scalar(raw_key)
  if not isinstance(key, str):
   raise ValueError('ключ YAML должен быть строкой')
  if key in mapping:
   raise ValueError(f'дублирующийся ключ YAML: {key}')
  val_part = content[colon + 1:].strip(' \t')
  if not val_part:
   idx += 1
   if idx < len(lines):
    next_indent, next_content = lines[idx]
    if next_indent > map_indent or (next_indent == map_indent and (next_content == '-' or next_content.startswith('- '))):
     val, idx = _parse_block_node(lines, idx, next_indent)
    else:
     val = None
   else:
    val = None
   mapping[key] = val
  else:
   val, idx = _parse_inline_scalar_or_flow(lines, idx, val_part)
   mapping[key] = val
 return mapping, idx

def _parse_yaml_document(text):
 if '\x00' in text:
  raise ValueError('файл политики содержит нулевой байт')
 if text.startswith('\ufeff'):
  text = text[1:]
 text = text.replace('\r\n', '\n').replace('\r', '\n')
 raw_lines = text.split('\n')
 lines = []
 seen_start = False
 seen_end = False
 for number, raw_line in enumerate(raw_lines, 1):
  if '\t' in raw_line[:len(raw_line) - len(raw_line.lstrip(' \t'))]:
   raise ValueError(f'строка {number}: символы табуляции в отступах YAML запрещены')
  stripped = _strip_yaml_comment(raw_line)
  content = stripped.lstrip(' ')
  if not content:
   continue
  indent = len(stripped) - len(content)
  if indent == 0 and content == '---':
   if seen_start or lines or seen_end:
    raise ValueError('несколько YAML-документов в политике не поддерживаются')
   seen_start = True
   continue
  if indent == 0 and content == '...':
   seen_end = True
   continue
  if seen_end:
   raise ValueError('неожиданное содержимое после конца YAML-документа')
  lines.append((indent, content))
 if not lines:
  raise ValueError('файл политики пуст')
 doc, next_idx = _parse_block_node(lines, 0, 0)
 if next_idx != len(lines):
  raise ValueError('лишнее содержимое в конце файла политики')
 return doc

def _expect_str_list(value, field_name):
 if not isinstance(value, list) or not all(isinstance(item, str) for item in value):
  raise ValueError(f'поле {field_name} должно быть списком строк')
 return list(value)

def _expect_pos_int(value, field_name, max_value):
 if isinstance(value, bool) or not isinstance(value, int) or value <= 0 or value > max_value:
  raise ValueError(f'поле {field_name} должно быть целым числом от 1 до {max_value}')
 return value

def parse_and_validate_host_policy(text, policy_path):
 doc = _parse_yaml_document(text)
 if not isinstance(doc, dict):
  raise ValueError('корень файла политики должен быть объектом (mapping)')
 allowed_top = {'sonar_mounts', 'resource_registry_root', 'allowed_env', 'mount_roots', 'approved_shared_lock_roots', 'continuation'}
 unknown_top = set(doc.keys()) - allowed_top
 if unknown_top:
  raise ValueError('неизвестные поля политики: ' + ', '.join(sorted(unknown_top)))
 if 'sonar_mounts' in doc:
  mounts = doc['sonar_mounts']
  if not isinstance(mounts, list):
   raise ValueError('sonar_mounts должен быть списком')
  for entry in mounts:
   if not isinstance(entry, dict) or set(entry.keys()) != {'endpoint', 'root'}:
    raise ValueError('некорректная запись sonar_mounts')
   if not isinstance(entry['endpoint'], str) or not isinstance(entry['root'], str):
    raise ValueError('endpoint и root в sonar_mounts должны быть строками')
 if 'allowed_env' in doc:
  _expect_str_list(doc['allowed_env'], 'allowed_env')
 if 'mount_roots' in doc:
  _expect_str_list(doc['mount_roots'], 'mount_roots')
 approved_raw = _expect_str_list(doc['approved_shared_lock_roots'], 'approved_shared_lock_roots') if 'approved_shared_lock_roots' in doc else []
 if 'continuation' in doc and doc['continuation'] is not None:
  cont = doc['continuation']
  req_cont = {'managed_state_roots', 'ci_export_roots', 'durable_lock_root', 'runner_instance_id', 'process_lease', 'max_handoff_bytes', 'max_handoff_files', 'max_handoff_file_bytes', 'trusted_tool_roots'}
  if not isinstance(cont, dict) or set(cont.keys()) != req_cont:
   raise ValueError('некорректная структура continuation в политике')
  msr = cont['managed_state_roots']
  if not isinstance(msr, dict) or not msr:
   raise ValueError('continuation.managed_state_roots должен быть непустым словарём')
  for k, v in msr.items():
   if not isinstance(k, str) or not k or len(k) > 128 or not isinstance(v, str):
    raise ValueError('некорректная запись continuation.managed_state_roots')
  ci_exports = _expect_str_list(cont['ci_export_roots'], 'continuation.ci_export_roots')
  trusted = _expect_str_list(cont['trusted_tool_roots'], 'continuation.trusted_tool_roots')
  if not ci_exports or not trusted:
   raise ValueError('continuation.ci_export_roots и trusted_tool_roots не должны быть пустыми')
  if not isinstance(cont['durable_lock_root'], str):
   raise ValueError('continuation.durable_lock_root должен быть строкой')
  rid = cont['runner_instance_id']
  if not isinstance(rid, str) or not rid or len(rid) > 256 or any(ord(c) < 32 or ord(c) == 127 for c in rid):
   raise ValueError('некорректный continuation.runner_instance_id')
  lease = cont['process_lease']
  if not isinstance(lease, str):
   raise ValueError('continuation.process_lease должен быть строкой')
  m_lease = _LEASE_RE.match(lease)
  if not m_lease:
   raise ValueError('некорректный continuation.process_lease')
  mult = {'ms': 1, 's': 1000, 'm': 60000, 'h': 3600000}[m_lease.group(2)]
  num = int(m_lease.group(1))
  if num <= 0 or num * mult > _U64_MAX:
   raise ValueError('некорректная длительность continuation.process_lease')
  max_bytes = _expect_pos_int(cont['max_handoff_bytes'], 'continuation.max_handoff_bytes', _PROTOCOL_MAX_HANDOFF_BYTES)
  _expect_pos_int(cont['max_handoff_files'], 'continuation.max_handoff_files', _PROTOCOL_MAX_HANDOFF_FILES)
  max_file_bytes = _expect_pos_int(cont['max_handoff_file_bytes'], 'continuation.max_handoff_file_bytes', _PROTOCOL_MAX_HANDOFF_FILE_BYTES)
  if max_file_bytes > max_bytes:
   raise ValueError('max_handoff_file_bytes превышает max_handoff_bytes')
 return {'approved_shared_lock_roots': approved_raw}
""";

    internal const string SharedLockInspectorPython = """"
import errno, hashlib, os, posixpath, re, shutil, stat, subprocess, sys, uuid
try:
 import fcntl
except ImportError:
 fcntl = None

_PRIVILEGED_GROUPS = {
 'root', 'sudo', 'wheel', 'adm', 'admin', 'docker', 'shadow',
 'staff', 'disk', 'sys', 'kmem', 'tty', 'video', 'audio',
 'plugdev', 'netdev', 'lxd', 'libvirt', 'systemd-journal'
}
_MAX_POLICY_BYTES = 1048576
_WIN_DRIVE_RE = re.compile(r'^[A-Za-z]:')

def _diag(code, field_path, path_display, reason, fixable):
 return {
  'code': code,
  'fieldPath': field_path,
  'pathDisplay': path_display,
  'reason': reason,
  'fixable': bool(fixable)
 }

def _validate_shared_linux_path(candidate):
 if not isinstance(candidate, str) or not candidate.strip():
  return None, 'путь не должен быть пустым'
 if any(ord(c) < 32 or ord(c) == 127 for c in candidate):
  return None, 'путь содержит недопустимые управляющие символы'
 if '\\' in candidate or _WIN_DRIVE_RE.match(candidate):
  return None, 'путь Windows не может использоваться для общей серверной блокировки Linux'
 if not candidate.startswith('/'):
  return None, 'относительный путь не допускается'
 normalized = candidate.rstrip('/')
 if not normalized:
  return None, 'корневой каталог «/» не допускается'
 if '..' in normalized.split('/'):
  return None, 'сегменты «..» не допускаются'
 return normalized, None

def _load_ci_env_safe(ci_env_file):
 if not ci_env_file:
  return {}, None
 try:
  return read_ci_env_file(ci_env_file), None
 except Exception as error:
  return None, f'Не удалось прочитать файл CI_ENV_FILE «{ci_env_file}»: {error}'

def _resolve_request_path(req, local_env, ci_values, ci_env_file):
 field_path = req.get('fieldPath', 'locks')
 env_var = req.get('envVarName')
 expanded = req.get('expandedPath')
 if env_var:
  if env_var in local_env:
   norm, err = _validate_shared_linux_path(local_env[env_var])
   if err:
    return None, _diag('invalid_shared_path', field_path, norm or f'${{{env_var}}}', f'Переменная {env_var} содержит некорректный shared-путь: {err}.', False)
   return norm, None
  if not ci_env_file:
   return None, _diag('missing_env_var', field_path, f'${{{env_var}}}', f'Не задана переменная каталога блокировок {env_var}.', False)
  if ci_values is None:
   return None, _diag('ci_env_file_unreadable', field_path, f'${{{env_var}}} (CI_ENV_FILE)', f'Не удалось получить переменную {env_var} из CI_ENV_FILE: ошибка чтения {ci_env_file}.', False)
  if env_var not in ci_values:
   return None, _diag('missing_env_var', field_path, f'${{{env_var}}} (CI_ENV_FILE)', f'Переменная {env_var} не найдена в серверном файле CI_ENV_FILE ({ci_env_file}).', False)
  norm, err = _validate_shared_linux_path(ci_values[env_var])
  if err:
   return None, _diag('invalid_shared_path', field_path, f'${{{env_var}}} (CI_ENV_FILE)', f'Переменная {env_var} из CI_ENV_FILE содержит некорректный shared-путь: {err}.', False)
  return norm, None
 norm, err = _validate_shared_linux_path(expanded)
 if err:
  return None, _diag('invalid_shared_path', field_path, expanded or '', f'Некорректный shared-путь: {err}.', False)
 return norm, None

def _check_chain_no_symlinks(abs_path):
 parts = [p for p in abs_path.split('/') if p]
 cur = '/'
 existing_ancestor = '/'
 missing_segments = []
 for idx, part in enumerate(parts):
  cur = '/' + part if cur == '/' else cur + '/' + part
  try:
   st = os.lstat(cur)
  except FileNotFoundError:
   missing_segments.append(cur)
   rem = cur
   for tail in parts[idx + 1:]:
    rem = rem + '/' + tail
    missing_segments.append(rem)
   return {
    'exists': False,
    'existingAncestor': existing_ancestor,
    'missingSegments': missing_segments,
    'stat': None,
    'error': None
   }
  except PermissionError as err:
   return {'error': ('path_access_denied', cur, f'Нет прав на проверку сегмента пути «{cur}»: {err.strerror or err}.')}
  except OSError as err:
   return {'error': ('path_io_error', cur, f'Ошибка проверки пути «{cur}»: {err.strerror or err}.')}
  if stat.S_ISLNK(st.st_mode):
   is_target = (idx == len(parts) - 1)
   code = 'path_symlink' if is_target else 'ancestor_symlink'
   return {'error': (code, cur, f'Обнаружена символическая ссылка в пути блокировок «{cur}».')}
  is_target = (idx == len(parts) - 1)
  if not is_target and not stat.S_ISDIR(st.st_mode):
   return {'error': ('ancestor_not_directory', cur, f'Родительский сегмент «{cur}» не является каталогом.')}
  if is_target and not stat.S_ISDIR(st.st_mode):
   return {'error': ('target_not_directory', cur, f'Путь «{cur}» существует, но не является каталогом.')}
  existing_ancestor = cur
 return {
  'exists': True,
  'existingAncestor': existing_ancestor,
  'missingSegments': [],
  'stat': st,
  'error': None
 }

def _sudo_n_available():
 if os.geteuid() == 0:
  return True
 if not shutil.which('sudo'):
  return False
 try:
  proc = subprocess.run(['sudo', '-n', 'true'], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=10)
  return proc.returncode == 0
 except Exception:
  return False

def _inspect_policy_with_sudo(policy_path):
 helper = _POLICY_PARSER_CODE + "\n" + """
import hashlib, json, os, stat, sys
policy_path = """ + json.dumps(policy_path) + """
parts = [p for p in policy_path.split('/') if p]
cur = '/'
for idx, part in enumerate(parts):
 cur = '/' + part if cur == '/' else cur + '/' + part
 try:
  st = os.lstat(cur)
 except FileNotFoundError:
  print(json.dumps({'ok': False, 'code': 'policy_missing', 'reason': f'Файл политики «{policy_path}» не найден.'}))
  sys.exit(0)
 except OSError as err:
  print(json.dumps({'ok': False, 'code': 'policy_unreadable', 'reason': f'Ошибка доступа к «{cur}»: {err.strerror or err}.'}))
  sys.exit(0)
 if stat.S_ISLNK(st.st_mode):
  print(json.dumps({'ok': False, 'code': 'policy_symlink', 'reason': f'Путь политики «{cur}» является символической ссылкой.'}))
  sys.exit(0)
 if idx < len(parts) - 1 and not stat.S_ISDIR(st.st_mode):
  print(json.dumps({'ok': False, 'code': 'policy_invalid', 'reason': f'Родительский путь «{cur}» не является каталогом.'}))
  sys.exit(0)
 if idx == len(parts) - 1 and not stat.S_ISREG(st.st_mode):
  print(json.dumps({'ok': False, 'code': 'policy_not_regular_file', 'reason': f'Политика «{policy_path}» должна быть обычным файлом.'}))
  sys.exit(0)
try:
 fd = os.open(policy_path, os.O_RDONLY | getattr(os, 'O_NOFOLLOW', 0))
 with os.fdopen(fd, 'rb') as stream:
  fst = os.fstat(stream.fileno())
  if not stat.S_ISREG(fst.st_mode):
   raise ValueError('путь политики не является обычным файлом')
  if fst.st_size > 1048576:
   raise ValueError('размер файла политики превышает 1 МБ')
  raw = stream.read(1048577)
  if len(raw) > 1048576:
   raise ValueError('размер файла политики превышает 1 МБ')
 fingerprint = hashlib.sha256(raw).hexdigest()
 text = raw.decode('utf-8', errors='strict')
 parsed = parse_and_validate_host_policy(text, policy_path)
 print(json.dumps({
  'ok': True,
  'fingerprint': fingerprint,
  'approvedRoots': parsed['approved_shared_lock_roots'],
  'uid': fst.st_uid,
  'gid': fst.st_gid,
  'mode': stat.S_IMODE(fst.st_mode)
 }))
except UnicodeDecodeError as err:
 print(json.dumps({'ok': False, 'code': 'policy_invalid', 'reason': f'Файл политики не является корректным UTF-8: {err.reason}.'}))
except Exception as err:
 print(json.dumps({'ok': False, 'code': 'policy_invalid', 'reason': f'Некорректный файл политики «{policy_path}»: {err}.'}))
"""
 try:
  proc = subprocess.run(['sudo', '-n', 'python3', '-'], input=helper, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=15)
  if proc.returncode != 0:
   return {'ok': False, 'code': 'policy_unreadable', 'reason': proc.stderr.strip() or 'Не удалось прочитать политику через sudo -n.'}
  return json.loads(proc.stdout)
 except Exception as err:
  return {'ok': False, 'code': 'policy_unreadable', 'reason': f'Ошибка чтения политики через sudo -n: {err}.'}

def _load_policy_preflight(policy_path, sudo_available):
 parts = [p for p in policy_path.split('/') if p]
 cur = '/'
 for idx, part in enumerate(parts):
  cur = '/' + part if cur == '/' else cur + '/' + part
  try:
   st = os.lstat(cur)
  except FileNotFoundError:
   return {'ok': False, 'code': 'policy_missing', 'reason': f'Файл политики хоста «{policy_path}» не найден (отсутствует «{cur}»).', 'fixable': False}
  except PermissionError as err:
   return {'ok': False, 'code': 'policy_parent_unreadable', 'reason': f'Нет доступа для обхода каталога политики «{cur}»: {err.strerror or err}.', 'fixable': False}
  except OSError as err:
   return {'ok': False, 'code': 'policy_unreadable', 'reason': f'Ошибка доступа к «{cur}»: {err.strerror or err}.', 'fixable': False}
  if stat.S_ISLNK(st.st_mode):
   return {'ok': False, 'code': 'policy_symlink', 'reason': f'Путь политики «{cur}» является символической ссылкой.', 'fixable': False}
  if idx < len(parts) - 1 and not stat.S_ISDIR(st.st_mode):
   return {'ok': False, 'code': 'policy_invalid', 'reason': f'Родительский сегмент политики «{cur}» не является каталогом.', 'fixable': False}
  if idx == len(parts) - 1 and not stat.S_ISREG(st.st_mode):
   return {'ok': False, 'code': 'policy_not_regular_file', 'reason': f'Файл политики «{policy_path}» должен быть обычным файлом.', 'fixable': False}

 try:
  fd = os.open(policy_path, os.O_RDONLY | getattr(os, 'O_NOFOLLOW', 0))
 except PermissionError as err:
  if os.geteuid() != 0 and sudo_available:
   diag_res = _inspect_policy_with_sudo(policy_path)
   if diag_res.get('ok'):
    return {
     'ok': True,
     'grantPolicyRead': True,
     'fingerprint': diag_res['fingerprint'],
     'approvedRoots': diag_res['approvedRoots'],
     'uid': diag_res['uid'],
     'gid': diag_res['gid'],
     'mode': diag_res['mode']
    }
   return {'ok': False, 'code': diag_res.get('code', 'policy_unreadable'), 'reason': diag_res.get('reason', 'Политика недоступна.'), 'fixable': False}
  return {'ok': False, 'code': 'policy_unreadable', 'reason': f'Нет прав на чтение политики «{policy_path}»: {err.strerror or err}.', 'fixable': False}
 except OSError as err:
  return {'ok': False, 'code': 'policy_unreadable', 'reason': f'Не удалось открыть политику «{policy_path}»: {err.strerror or err}.', 'fixable': False}

 try:
  with os.fdopen(fd, 'rb') as stream:
   fst = os.fstat(stream.fileno())
   if not stat.S_ISREG(fst.st_mode):
    return {'ok': False, 'code': 'policy_not_regular_file', 'reason': f'Политика «{policy_path}» не является обычным файлом.', 'fixable': False}
   if fst.st_size > _MAX_POLICY_BYTES:
    return {'ok': False, 'code': 'policy_invalid', 'reason': f'Размер политики «{policy_path}» превышает 1 МБ.', 'fixable': False}
   raw = stream.read(_MAX_POLICY_BYTES + 1)
   if len(raw) > _MAX_POLICY_BYTES:
    return {'ok': False, 'code': 'policy_invalid', 'reason': f'Размер политики «{policy_path}» превышает 1 МБ.', 'fixable': False}
  fingerprint = hashlib.sha256(raw).hexdigest()
  text = raw.decode('utf-8', errors='strict')
  parsed = parse_and_validate_host_policy(text, policy_path)
  return {
   'ok': True,
   'grantPolicyRead': False,
   'fingerprint': fingerprint,
   'approvedRoots': parsed['approved_shared_lock_roots'],
   'uid': fst.st_uid,
   'gid': fst.st_gid,
   'mode': stat.S_IMODE(fst.st_mode)
  }
 except UnicodeDecodeError as err:
  return {'ok': False, 'code': 'policy_invalid', 'reason': f'Файл политики «{policy_path}» не является корректным UTF-8: {err.reason}.', 'fixable': False}
 except Exception as err:
  return {'ok': False, 'code': 'policy_invalid', 'reason': f'Некорректная структура политики «{policy_path}»: {err}.', 'fixable': False}

def _canonicalize_policy_entry(entry, policy_dir):
 if not entry or not entry.strip():
  return None, 'пустая запись в approved_shared_lock_roots'
 if any(ord(c) < 32 or ord(c) == 127 for c in entry) or '\\' in entry:
  return None, f'некорректный путь в approved_shared_lock_roots: «{entry}»'
 joined = entry if os.path.isabs(entry) else posixpath.join(policy_dir, entry)
 if '..' in joined.split('/'):
  stack = []
  for seg in [s for s in joined.split('/') if s and s != '.']:
   if seg == '..':
    if stack:
     stack.pop()
    continue
   cur = '/' + '/'.join(stack + [seg])
   try:
    st = os.lstat(cur)
   except FileNotFoundError:
    stack.append(seg)
    continue
   except OSError as err:
    return None, f'Ошибка проверки пути «{cur}»: {err.strerror or err}.'
   if stat.S_ISLNK(st.st_mode):
    return None, f'Обнаружена символическая ссылка в пути блокировок «{cur}».'
   stack.append(seg)
  resolved = '/' + '/'.join(stack)
 else:
  resolved = posixpath.normpath(joined)
 chain = _check_chain_no_symlinks(resolved)
 if chain.get('error'):
  return None, chain['error'][2]
 if chain['exists']:
  return os.path.realpath(resolved), None
 anc = os.path.realpath(chain['existingAncestor'])
 rel_tail = posixpath.relpath(resolved, chain['existingAncestor'])
 return posixpath.normpath(posixpath.join(anc, rel_tail)), None

def _user_context():
 import grp, pwd
 uid = os.geteuid()
 egid = os.getegid()
 try:
  pw = pwd.getpwuid(uid)
  user_name = pw.pw_name
  primary_gid = pw.pw_gid
 except KeyError:
  user_name = str(uid)
  primary_gid = egid
 raw_gids = set(os.getgroups()) | {egid, primary_gid}
 gids = {}
 for g in sorted(raw_gids):
  try:
   gr = grp.getgrgid(g)
   gids[g] = (gr.gr_name, gr.gr_mem)
  except KeyError:
   gids[g] = (str(g), [])
 return uid, user_name, primary_gid, gids

def _owner_name(uid):
 import pwd
 try:
  return pwd.getpwuid(uid).pw_name
 except KeyError:
  return str(uid)

def _group_name(gid):
 import grp
 try:
  return grp.getgrgid(gid).gr_name
 except KeyError:
  return str(gid)

def _is_personal_primary(gid, user_name, primary_gid, group_info):
 name, members = group_info.get(gid, (str(gid), []))
 return gid == primary_gid and name == user_name and (not members or members == [user_name])

def _determine_group_policy(uid, user_name, primary_gid, user_groups, dir_stat, ancestor_stat, policy_info):
 safe_candidates = []
 for g, (name, _) in sorted(user_groups.items()):
  if g == 0 or name in _PRIVILEGED_GROUPS:
   continue
  if _is_personal_primary(g, user_name, primary_gid, user_groups):
   continue
  safe_candidates.append({'name': name, 'gid': g})

 safe_gids = {c['gid']: c['name'] for c in safe_candidates}

 hint_gids = []
 if dir_stat is not None:
  hint_gids.append(dir_stat.st_gid)
 if ancestor_stat is not None:
  hint_gids.append(ancestor_stat.st_gid)
 if policy_info is not None:
  hint_gids.append(policy_info['gid'])

 matched_hints = []
 matched_hint_candidates = []
 for g in hint_gids:
  if g == 0:
   continue
  if g in safe_gids and safe_gids[g] not in matched_hints:
   matched_hints.append(safe_gids[g])
   matched_hint_candidates.append({'name': safe_gids[g], 'gid': g})
  elif uid == 0:
   gname = _group_name(g)
   if gname not in _PRIVILEGED_GROUPS and gname not in matched_hints:
    matched_hints.append(gname)
    matched_hint_candidates.append({'name': gname, 'gid': g})

 effective_candidates = safe_candidates if safe_candidates else matched_hint_candidates

 if len(matched_hints) == 1:
  return {
   'ok': True,
   'targetMode': '2770',
   'recommendedGroup': matched_hints[0],
   'candidates': effective_candidates
  }

 if len(effective_candidates) == 1:
  return {
   'ok': True,
   'targetMode': '2770',
   'recommendedGroup': effective_candidates[0]['name'],
   'candidates': effective_candidates
  }

 if len(effective_candidates) > 1:
  return {
   'ok': True,
   'targetMode': '2770',
   'recommendedGroup': None,
   'candidates': effective_candidates
  }

 # Single-user 0700 fallback only when policy and existing ancestor both belong to SSH user.
 anc_uid = ancestor_stat.st_uid if ancestor_stat is not None else uid
 pol_uid = policy_info['uid'] if policy_info is not None else uid
 dir_uid = dir_stat.st_uid if dir_stat is not None else uid
 if anc_uid == uid and pol_uid == uid and dir_uid == uid:
  return {
   'ok': True,
   'targetMode': '0700',
   'recommendedGroup': None,
   'candidates': []
  }

 return {'ok': False}

def _scan_protocol_files(dir_path, display_prefix=None):
 shown_dir = display_prefix or dir_path
 issues = []
 try:
  with os.scandir(dir_path) as it:
   entries = sorted(it, key=lambda e: e.name)
 except PermissionError as err:
  return [('dir_access_denied', shown_dir, f'Нет прав на чтение содержимого каталога «{shown_dir}»: {err.strerror or err}.')]
 except OSError as err:
  return [('dir_io_error', shown_dir, f'Ошибка чтения каталога «{shown_dir}»: {err.strerror or err}.')]

 for entry in entries:
  name = entry.name
  if not (name.endswith('.lock') or name.endswith('.owner.json') or name.endswith('.dirty')):
   continue
  full_path = entry.path
  shown_path = posixpath.join(shown_dir, name)
  try:
   st = os.lstat(full_path)
  except OSError as err:
   issues.append(('protocol_file_access_denied', shown_path, f'Нет доступа к файлу протокола «{shown_path}»: {err.strerror or err}.'))
   continue
  if stat.S_ISLNK(st.st_mode):
   issues.append(('protocol_file_symlink', shown_path, f'Файл протокола «{shown_path}» является символической ссылкой.'))
   continue
  if not stat.S_ISREG(st.st_mode):
   issues.append(('protocol_file_invalid_type', shown_path, f'Объект протокола «{shown_path}» не является обычным файлом.'))
   continue
  mode = stat.S_IMODE(st.st_mode)
  if (mode & 0o660) != 0o660 or (mode & 0o007) != 0:
   issues.append(('protocol_file_incompatible_mode', shown_path, f'Файл протокола «{shown_path}» имеет несовместимые права {mode:04o} (требуется 0660 без доступа others).'))
   continue
  try:
   fd = os.open(full_path, os.O_RDWR | getattr(os, 'O_NOFOLLOW', 0) | getattr(os, 'O_NONBLOCK', 0))
  except PermissionError as err:
   issues.append(('protocol_file_access_denied', shown_path, f'Нет R/W-доступа к файлу протокола «{shown_path}»: {err.strerror or err}.'))
   continue
  except OSError as err:
   issues.append(('protocol_file_access_denied', shown_path, f'Ошибка открытия файла протокола «{shown_path}»: {err.strerror or err}.'))
   continue
  try:
   fst = os.fstat(fd)
   if not stat.S_ISREG(fst.st_mode) or fst.st_dev != st.st_dev or fst.st_ino != st.st_ino:
    issues.append(('protocol_file_unsafe', shown_path, f'Файл протокола «{shown_path}» изменился при проверке.'))
  finally:
   os.close(fd)
 return issues

def _run_flock_probe(dir_path):
 if fcntl is None:
  return 'probe_unsupported', dir_path, f'Модуль fcntl недоступен для проверки «{dir_path}».'
 probe_path = posixpath.join(dir_path, f'.verify-{uuid.uuid4()}.lock')
 fd1 = None
 fd2 = None
 probe_result = None
 cleanup_err = None
 try:
  try:
   fd1 = os.open(probe_path, os.O_RDWR | os.O_CREAT | os.O_EXCL | getattr(os, 'O_NOFOLLOW', 0), 0o660)
  except OSError as err:
   probe_result = ('probe_create_failed', probe_path, f'Не удалось создать проверочный lock-файл в «{dir_path}»: {err.strerror or err}.')
  if probe_result is None:
   try:
    os.fchmod(fd1, 0o660)
    st1 = os.fstat(fd1)
    if not stat.S_ISREG(st1.st_mode) or (stat.S_IMODE(st1.st_mode) & 0o777) != 0o660:
     probe_result = ('probe_mode_failed', probe_path, f'Проверочный lock-файл в «{dir_path}» не получил права 0660.')
   except OSError as err:
    probe_result = ('probe_mode_failed', probe_path, f'Не удалось установить права 0660 на проверочный lock-файл в «{dir_path}»: {err.strerror or err}.')
  if probe_result is None:
   try:
    fd2 = os.open(probe_path, os.O_RDWR | getattr(os, 'O_NOFOLLOW', 0) | getattr(os, 'O_NONBLOCK', 0))
    st2 = os.fstat(fd2)
    if not stat.S_ISREG(st2.st_mode) or st2.st_dev != st1.st_dev or st2.st_ino != st1.st_ino:
     probe_result = ('probe_unsafe_object', probe_path, f'Проверочный lock-файл в «{dir_path}» был подменён.')
   except OSError as err:
    probe_result = ('probe_open_failed', probe_path, f'Не удалось открыть второй дескриптор проверочного lock-файла в «{dir_path}»: {err.strerror or err}.')
  if probe_result is None:
   try:
    fcntl.flock(fd1, fcntl.LOCK_EX | fcntl.LOCK_NB)
   except OSError as err:
    probe_result = ('probe_lock_failed', probe_path, f'Не удалось получить эксклюзивную блокировку в «{dir_path}»: {err.strerror or err}.')
  if probe_result is None:
   try:
    fcntl.flock(fd2, fcntl.LOCK_EX | fcntl.LOCK_NB)
    try:
     fcntl.flock(fd2, fcntl.LOCK_UN)
    except OSError:
     pass
    probe_result = ('lock_semantics_unverified', probe_path, f'Файловая система «{dir_path}» не обеспечивает взаимное исключение flock(LOCK_EX).')
   except BlockingIOError:
    probe_result = None
   except OSError as err:
    if err.errno in (errno.EAGAIN, errno.EACCES, errno.EWOULDBLOCK):
     probe_result = None
    else:
     probe_result = ('probe_lock_failed', probe_path, f'Ошибка проверки конфликта блокировок в «{dir_path}»: {err.strerror or err}.')
 finally:
  if fd1 is not None:
   try:
    fcntl.flock(fd1, fcntl.LOCK_UN)
   except OSError:
    pass
  if fd2 is not None:
   try:
    os.close(fd2)
   except OSError:
    pass
  if fd1 is not None:
   try:
    os.close(fd1)
   except OSError:
    pass
  if fd1 is not None:
   try:
    os.unlink(probe_path)
   except OSError as err:
    cleanup_err = ('probe_cleanup_failed', probe_path, f'Не удалось удалить временный проверочный файл «{probe_path}»: {err.strerror or err}.')
 return cleanup_err if cleanup_err is not None else probe_result

def inspect_shared_locks_main():
 policy_path = p['policyPath']
 ci_env_file = p.get('ciEnvFile')
 local_env = p.get('localEnv') or {}
 requests = p.get('requests') or []

 uid, ssh_user, primary_gid, user_groups = _user_context()
 is_root = (uid == 0)
 sudo_available = _sudo_n_available()
 can_escalate = is_root or sudo_available

 ci_values, _ = _load_ci_env_safe(ci_env_file) if any(r.get('envVarName') and r['envVarName'] not in local_env for r in requests) else ({}, None)

 diagnostics = []
 resolved_requests = []
 for req in requests:
  target_path, err_diag = _resolve_request_path(req, local_env, ci_values, ci_env_file)
  if err_diag is not None:
   diagnostics.append(err_diag)
  else:
   resolved_requests.append((req, target_path))

 policy_res = _load_policy_preflight(policy_path, sudo_available)
 if not policy_res['ok']:
  diagnostics.append(_diag(policy_res['code'], 'profile.PolicyPath', policy_path, policy_res['reason'], False))
  print(json.dumps({
   'status': 'Blocked',
   'confirmedApprovedRoots': [],
   'repairPlan': None,
   'diagnostics': diagnostics
  }, ensure_ascii=False))
  return

 if policy_res.get('grantPolicyRead'):
  diagnostics.append(_diag('policy_unreadable', 'profile.PolicyPath', policy_path, f'Файл политики «{policy_path}» недоступен для чтения пользователю {ssh_user}.', True))

 policy_dir = posixpath.dirname(policy_path)
 approved_entries = []
 for raw_entry in policy_res['approvedRoots']:
  canon, canon_err = _canonicalize_policy_entry(raw_entry, policy_dir)
  if canon_err is not None or canon is None:
   diagnostics.append(_diag(
    'policy_invalid',
    'profile.PolicyPath',
    policy_path,
    f'Некорректная запись approved_shared_lock_roots в политике «{policy_path}»: {canon_err}',
    False
   ))
  else:
   approved_entries.append(canon)

 approved_roots_to_add = []
 dir_plans_by_path = {}
 confirmed_paths = []
 all_candidates = []
 recommended_groups = set()
 saw_ambiguous_group = False

 for req, target_path in resolved_requests:
  field_path = req.get('fieldPath', 'locks')
  env_var = req.get('envVarName')
  from_server_env = bool(env_var and env_var not in local_env)
  chain = _check_chain_no_symlinks(target_path)
  if chain.get('error'):
   code, bad_path, reason = chain['error']
   if from_server_env:
    display = f'${{{env_var}}} (CI_ENV_FILE)'
    chain_reasons = {
     'path_access_denied': f'Нет прав на проверку пути блокировок для «{display}».',
     'path_io_error': f'Ошибка проверки пути блокировок для «{display}».',
     'path_symlink': f'Обнаружена символическая ссылка в пути блокировок «{display}».',
     'ancestor_symlink': f'Обнаружена символическая ссылка в родительском пути блокировок «{display}».',
     'ancestor_not_directory': f'Родительский сегмент пути «{display}» не является каталогом.',
     'target_not_directory': f'Путь «{display}» существует, но не является каталогом.'
    }
    diagnostics.append(_diag(code, field_path, display, chain_reasons.get(code, f'Некорректный путь блокировок «{display}».'), False))
   else:
    diagnostics.append(_diag(code, field_path, bad_path, reason, False))
   continue

  dir_exists = chain['exists']
  dir_stat = chain['stat']
  anc_stat = os.lstat(chain['existingAncestor'])
  canonical_target = os.path.realpath(target_path) if dir_exists else posixpath.normpath(posixpath.join(os.path.realpath(chain['existingAncestor']), posixpath.relpath(target_path, chain['existingAncestor'])))

  if dir_exists and canonical_target != target_path:
   if from_server_env:
    display = f'${{{env_var}}} (CI_ENV_FILE)'
    diagnostics.append(_diag('path_not_canonical', field_path, display, f'Путь «{display}» не совпадает с каноническим серверным путём.', False))
   else:
    diagnostics.append(_diag('path_not_canonical', field_path, target_path, f'Путь «{target_path}» не совпадает с каноническим «{canonical_target}».', False))
   continue

  is_approved = canonical_target in approved_entries
  safe_display = canonical_target if (is_approved or not from_server_env) else f'${{{env_var}}} (CI_ENV_FILE)'

  group_plan = _determine_group_policy(uid, ssh_user, primary_gid, user_groups, dir_stat, anc_stat, policy_res)
  if not group_plan['ok']:
   diagnostics.append(_diag('no_safe_group', field_path, safe_display, f'Не удалось определить безопасную общую группу или однопользовательский режим для «{safe_display}».', False))
   continue

  for c in group_plan['candidates']:
   if c not in all_candidates:
    all_candidates.append(c)
  if group_plan['recommendedGroup'] is not None:
   recommended_groups.add(group_plan['recommendedGroup'])
  elif group_plan['targetMode'] == '2770':
   saw_ambiguous_group = True

  if not is_approved:
   if can_escalate:
    diagnostics.append(_diag('root_not_approved', field_path, safe_display, f'Каталог «{safe_display}» отсутствует в approved_shared_lock_roots политики хоста.', True))
    if canonical_target not in approved_roots_to_add:
     approved_roots_to_add.append(canonical_target)
   else:
    diagnostics.append(_diag('root_not_approved', field_path, safe_display, f'Каталог «{safe_display}» отсутствует в approved_shared_lock_roots, а права root/sudo -n недоступны.', False))

  needs_dir_prepare = False
  if not dir_exists:
   if can_escalate:
    diagnostics.append(_diag('dir_missing', field_path, safe_display, f'Каталог общих блокировок «{safe_display}» отсутствует и требует создания.', True))
    needs_dir_prepare = True
   else:
    diagnostics.append(_diag('dir_missing', field_path, safe_display, f'Каталог общих блокировок «{safe_display}» отсутствует, а права root/sudo -n недоступны.', False))
  else:
   dir_mode = stat.S_IMODE(dir_stat.st_mode)
   has_others = (dir_mode & 0o007) != 0
   has_rw_x = os.access(canonical_target, os.R_OK | os.W_OK | os.X_OK)
   if group_plan['targetMode'] == '2770':
    cand_gids = {c['gid'] for c in group_plan['candidates']}
    group_ok = ((dir_mode & 0o2777) == 0o2770) and (dir_stat.st_gid in cand_gids)
   else:
    group_ok = (dir_stat.st_uid == uid) and ((dir_mode & 0o777) == 0o700)

   if has_others or not has_rw_x or not group_ok:
    if has_others:
     reason = f'Каталог «{safe_display}» имеет права доступа для others ({dir_mode:04o}).'
     code = 'dir_world_accessible'
    elif not has_rw_x:
     reason = f'Пользователь {ssh_user} не имеет полных прав (rwx) на каталог «{safe_display}» ({dir_mode:04o}).'
     code = 'dir_access_denied'
    else:
     reason = f'Каталог «{safe_display}» имеет режим {dir_mode:04o} вместо требуемого {group_plan["targetMode"]}.'
     code = 'dir_mode_or_group'
    if can_escalate:
     diagnostics.append(_diag(code, field_path, safe_display, reason, True))
     needs_dir_prepare = True
    else:
     diagnostics.append(_diag(code, field_path, safe_display, reason + ' Права root/sudo -n недоступны.', False))

   if os.access(canonical_target, os.R_OK | os.X_OK):
    proto_issues = _scan_protocol_files(canonical_target, display_prefix=safe_display if (not is_approved and from_server_env) else None)
    for p_code, p_path, p_reason in proto_issues:
     diagnostics.append(_diag(p_code, field_path, p_path, p_reason, False))

  if needs_dir_prepare and canonical_target not in dir_plans_by_path:
   dir_plans_by_path[canonical_target] = {
    'path': canonical_target,
    'exists': dir_exists,
    'currentOwner': _owner_name(dir_stat.st_uid) if dir_exists else None,
    'currentGroup': _group_name(dir_stat.st_gid) if dir_exists else None,
    'currentMode': f'{stat.S_IMODE(dir_stat.st_mode):04o}' if dir_exists else None,
    'targetMode': group_plan['targetMode'],
    'targetGroup': group_plan['recommendedGroup'],
    'segmentsToCreate': chain['missingSegments'],
    'existingIdentity': f'{dir_stat.st_dev}:{dir_stat.st_ino}' if dir_exists else None
   }

  confirmed_paths.append(canonical_target)

 if any(not d['fixable'] for d in diagnostics):
  print(json.dumps({
   'status': 'Blocked',
   'confirmedApprovedRoots': [],
   'repairPlan': None,
   'diagnostics': diagnostics
  }, ensure_ascii=False))
  return

 if diagnostics:
  rec_group = next(iter(recommended_groups)) if (not saw_ambiguous_group and len(recommended_groups) == 1) else None
  if rec_group is None and dir_plans_by_path:
   for dp in dir_plans_by_path.values():
    if dp['targetMode'] == '2770':
     dp['targetGroup'] = None
  repair_plan = {
   'policyPath': policy_path,
   'policyFingerprint': policy_res['fingerprint'],
   'sshUser': ssh_user,
   'requiresPrivilegeEscalation': not is_root,
   'approvedRootsToAdd': sorted(set(approved_roots_to_add)),
   'directoriesToPrepare': list(dir_plans_by_path.values()),
   'grantPolicyRead': bool(policy_res.get('grantPolicyRead')),
   'recommendedGroup': rec_group,
   'groupCandidates': sorted(all_candidates, key=lambda c: (c['name'], c['gid'])),
   'diagnostics': diagnostics
  }
  print(json.dumps({
   'status': 'Fixable',
   'confirmedApprovedRoots': [],
   'repairPlan': repair_plan,
   'diagnostics': diagnostics
  }, ensure_ascii=False))
  return

 # Run isolated flock probe only when all paths and policy checks are clean.
 probed = {}
 for req, target_path in resolved_requests:
  canon = os.path.realpath(target_path)
  if canon not in probed:
   probed[canon] = _run_flock_probe(canon)
  probe_err = probed[canon]
  if probe_err is not None:
   p_code, p_path, p_reason = probe_err
   diagnostics.append(_diag(p_code, req.get('fieldPath', 'locks'), p_path, p_reason, False))

 if diagnostics:
  print(json.dumps({
   'status': 'Blocked',
   'confirmedApprovedRoots': [],
   'repairPlan': None,
   'diagnostics': diagnostics
  }, ensure_ascii=False))
  return

 print(json.dumps({
  'status': 'Ready',
  'confirmedApprovedRoots': sorted(set(confirmed_paths)),
  'repairPlan': None,
  'diagnostics': []
 }, ensure_ascii=False))
"""";

    internal static readonly string SharedLockInspectorScript =
        EnvFileParserPython + "\n" +
        SharedLockPolicyParserPython + "\n" +
        "_POLICY_PARSER_CODE = " + JsonSerializer.Serialize(SharedLockPolicyParserPython) + "\n" +
        SharedLockInspectorPython + "\n" +
        "inspect_shared_locks_main()\n";
}
