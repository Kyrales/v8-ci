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

internal sealed record SharedLockRepairApproval(bool Approved, string? SelectedGroupName);

internal sealed partial class ServerDirectRun
{
    private const string RootPython = "if [ \"$(id -u)\" = 0 ]; then exec python3 -; elif command -v sudo >/dev/null 2>&1 && sudo -n true; then exec sudo -n python3 -; else printf '%s\\n' 'Нужны root или sudo без пароля.' >&2; exit 77; fi";

    private sealed record SharedLockRepairExecutionResult(
        bool Ok,
        bool Stale,
        string? Error,
        string[]? CompletedActions,
        string[]? PendingActions);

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

    internal async Task<SharedLockPreflightResult> ApplySharedLockRepairAsync(
        SharedLockRepairPlan plan,
        SharedLockRepairApproval approval,
        IReadOnlyList<SharedLockRequest> requests,
        string? ciEnvFile,
        IReadOnlyDictionary<string, string> localEnvironment,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(localEnvironment);

        if (!approval.Approved)
            throw new OperationCanceledException("Настройка общих блокировок отменена пользователем.");

        var expectedPolicyPath = ValidateNonRootAbsoluteLinuxPath(profile.PolicyPath, nameof(profile.PolicyPath));
        var planPolicyPath = ValidateNonRootAbsoluteLinuxPath(plan.PolicyPath, nameof(plan.PolicyPath));
        if (!string.Equals(planPolicyPath, expectedPolicyPath, StringComparison.Ordinal))
            throw new ArgumentException("Путь к политике хоста в плане настройки не совпадает с профилем сервера.", nameof(plan));

        if (string.IsNullOrWhiteSpace(plan.PolicyFingerprint))
            throw new ArgumentException("План настройки не содержит отпечаток политики хоста.", nameof(plan));

        var selectedGroup = ResolveAndValidateRepairGroup(plan, approval);

        var approvedRootsToAdd = (plan.ApprovedRootsToAdd ?? [])
            .Select(root => ValidateNonRootAbsoluteLinuxPath(root, nameof(plan.ApprovedRootsToAdd)))
            .ToArray();

        var directoriesToPrepare = (plan.DirectoriesToPrepare ?? [])
            .Select(dir =>
            {
                var validatedPath = ValidateNonRootAbsoluteLinuxPath(dir.Path, nameof(plan.DirectoriesToPrepare));
                var validatedSegments = (dir.SegmentsToCreate ?? [])
                    .Select(seg => ValidateNonRootAbsoluteLinuxPath(seg, nameof(dir.SegmentsToCreate)))
                    .ToArray();
                return dir with { Path = validatedPath, SegmentsToCreate = validatedSegments };
            })
            .ToArray();

        var payload = new
        {
            policyPath = planPolicyPath,
            policyFingerprint = plan.PolicyFingerprint,
            sshUser = plan.SshUser,
            approvedRootsToAdd,
            directoriesToPrepare = directoriesToPrepare.Select(d => new
            {
                path = d.Path,
                exists = d.Exists,
                targetMode = d.TargetMode,
                segmentsToCreate = d.SegmentsToCreate,
                existingIdentity = d.ExistingIdentity
            }).ToArray(),
            grantPolicyRead = plan.GrantPolicyRead,
            recommendedGroup = plan.RecommendedGroup,
            groupCandidates = (plan.GroupCandidates ?? []).Select(c => new { name = c.Name, gid = c.Gid }).ToArray(),
            selectedGroup
        };

        var script = PythonParameters(payload) + SharedLockRepairScript;
        var repairResult = await ssh.RunAsync(RootPython, ct, script).ConfigureAwait(false);
        ThrowIfRepairFailed(repairResult);

        var recheck = await InspectSharedLocksAsync(requests, ciEnvFile, localEnvironment, ct).ConfigureAwait(false);
        if (recheck.Status != SharedLockStatus.Ready)
        {
            var details = recheck.Diagnostics.Length > 0
                ? string.Join("; ", recheck.Diagnostics.Select(d =>
                    string.IsNullOrWhiteSpace(d.PathDisplay) ? d.Reason : $"{d.PathDisplay}: {d.Reason}"))
                : $"итоговый статус {recheck.Status}";
            throw new IOException($"После настройки общих блокировок повторная проверка без sudo не подтвердила готовность ({recheck.Status}): {details}");
        }

        return recheck;
    }

    private static string ValidateNonRootAbsoluteLinuxPath(string? path, string paramName)
    {
        var validated = ServerSsh.ValidateAbsolutePath(path ?? "");
        if (validated == "/")
            throw new ArgumentException("Путь не может быть корневым каталогом «/».", paramName);
        return validated;
    }

    private static string? ResolveAndValidateRepairGroup(SharedLockRepairPlan plan, SharedLockRepairApproval approval)
    {
        var candidates = plan.GroupCandidates ?? [];
        var directories = plan.DirectoriesToPrepare ?? [];

        if (directories.Any(d => d.TargetMode is not ("2770" or "0700")))
            throw new ArgumentException("План настройки содержит недопустимый целевой режим каталога.", nameof(plan));

        var needsGroupMode = directories.Any(d => string.Equals(d.TargetMode, "2770", StringComparison.Ordinal));
        var hasSingleUserMode = directories.Any(d => string.Equals(d.TargetMode, "0700", StringComparison.Ordinal));

        string? selectedGroup;
        if (candidates.Length > 1)
        {
            if (string.IsNullOrWhiteSpace(approval.SelectedGroupName) ||
                !candidates.Any(c => string.Equals(c.Name, approval.SelectedGroupName, StringComparison.Ordinal)))
            {
                throw new ArgumentException("Выберите допустимую общую группу из списка кандидатов.", nameof(approval));
            }
            selectedGroup = approval.SelectedGroupName;
        }
        else if (candidates.Length == 1)
        {
            var onlyCandidate = candidates[0].Name;
            if (approval.SelectedGroupName is not null)
            {
                if (!string.Equals(approval.SelectedGroupName, onlyCandidate, StringComparison.Ordinal))
                    throw new ArgumentException($"Группа «{approval.SelectedGroupName}» отсутствует среди допустимых кандидатов.", nameof(approval));
                selectedGroup = approval.SelectedGroupName;
            }
            else
            {
                selectedGroup = plan.RecommendedGroup ?? onlyCandidate;
                if (!string.Equals(selectedGroup, onlyCandidate, StringComparison.Ordinal))
                    throw new ArgumentException("Рекомендуемая группа плана не совпадает с допустимым кандидатом.", nameof(plan));
            }
        }
        else
        {
            if (approval.SelectedGroupName is not null)
            {
                if (string.IsNullOrWhiteSpace(approval.SelectedGroupName) ||
                    !string.Equals(approval.SelectedGroupName, plan.RecommendedGroup, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"Группа «{approval.SelectedGroupName}» отсутствует среди допустимых кандидатов.", nameof(approval));
                }
                selectedGroup = approval.SelectedGroupName;
            }
            else
            {
                selectedGroup = plan.RecommendedGroup;
            }
        }

        if (needsGroupMode && string.IsNullOrWhiteSpace(selectedGroup))
            throw new ArgumentException("Для каталогов режима 2770 не определена согласованная общая группа.", nameof(approval));
        if (hasSingleUserMode && candidates.Length == 0 && selectedGroup is not null)
            throw new ArgumentException("Однопользовательский режим 0700 не допускает назначение сторонней группы.", nameof(approval));

        return selectedGroup;
    }

    private static void ThrowIfRepairFailed(ServerCommandResult result)
    {
        SharedLockRepairExecutionResult? parsed = null;
        if (!string.IsNullOrWhiteSpace(result.Output))
        {
            try
            {
                parsed = JsonSerializer.Deserialize<SharedLockRepairExecutionResult>(result.Output, SharedLockJsonOptions);
            }
            catch (JsonException)
            {
                parsed = null;
            }
        }

        if (result.ExitCode == 0 && parsed is { Ok: true })
            return;

        if (parsed is not null && !parsed.Ok)
        {
            var parts = new List<string>();
            if (parsed.Stale)
                parts.Add("План настройки устарел — требуется повторная проверка.");
            if (!string.IsNullOrWhiteSpace(parsed.Error))
                parts.Add(parsed.Error.Trim());
            if (parsed.CompletedActions is { Length: > 0 })
                parts.Add("Выполненные действия: " + string.Join("; ", parsed.CompletedActions) + ".");
            if (parsed.PendingActions is { Length: > 0 })
                parts.Add("Невыполненные действия: " + string.Join("; ", parsed.PendingActions) + ".");
            throw new IOException(string.Join(" ", parts));
        }

        var reason = string.IsNullOrWhiteSpace(result.Error)
            ? result.Output.Trim()
            : result.Error.Trim();
        if (string.IsNullOrWhiteSpace(reason))
            reason = $"код завершения {result.ExitCode}";
        throw new IOException($"Не удалось применить настройку общих блокировок на сервере: {reason}");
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
 return {'approved_shared_lock_roots': approved_raw, 'document': doc}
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
  if name.startswith('.'):
   continue
  if not (name.endswith('.lock') or name.endswith('.owner.json') or name.endswith('.dirty')):
   continue
  allow_atomic_replacement = not name.endswith('.lock')
  full_path = entry.path
  shown_path = posixpath.join(shown_dir, name)
  max_attempts = 3 if allow_atomic_replacement else 1
  for attempt in range(max_attempts):
   try:
    st = os.lstat(full_path)
   except FileNotFoundError:
    break
   except OSError as err:
    issues.append(('protocol_file_access_denied', shown_path, f'Нет доступа к файлу протокола «{shown_path}»: {err.strerror or err}.'))
    break
   if stat.S_ISLNK(st.st_mode):
    issues.append(('protocol_file_symlink', shown_path, f'Файл протокола «{shown_path}» является символической ссылкой.'))
    break
   if not stat.S_ISREG(st.st_mode):
    issues.append(('protocol_file_invalid_type', shown_path, f'Объект протокола «{shown_path}» не является обычным файлом.'))
    break
   mode = stat.S_IMODE(st.st_mode)
   if (mode & 0o660) != 0o660 or (mode & 0o007) != 0:
    issues.append(('protocol_file_incompatible_mode', shown_path, f'Файл протокола «{shown_path}» имеет несовместимые права {mode:04o} (требуется 0660 без доступа others).'))
    break
   try:
    fd = os.open(full_path, os.O_RDWR | getattr(os, 'O_NOFOLLOW', 0) | getattr(os, 'O_NONBLOCK', 0))
   except FileNotFoundError:
    break
   except PermissionError as err:
    issues.append(('protocol_file_access_denied', shown_path, f'Нет R/W-доступа к файлу протокола «{shown_path}»: {err.strerror or err}.'))
    break
   except OSError as err:
    issues.append(('protocol_file_access_denied', shown_path, f'Ошибка открытия файла протокола «{shown_path}»: {err.strerror or err}.'))
    break
   try:
    fst = os.fstat(fd)
    if not stat.S_ISREG(fst.st_mode):
     issues.append(('protocol_file_invalid_type', shown_path, f'Объект протокола «{shown_path}» не является обычным файлом.'))
     break
    fmode = stat.S_IMODE(fst.st_mode)
    if (fmode & 0o660) != 0o660 or (fmode & 0o007) != 0:
     issues.append(('protocol_file_incompatible_mode', shown_path, f'Файл протокола «{shown_path}» имеет несовместимые права {fmode:04o} (требуется 0660 без доступа others).'))
     break
    if fst.st_dev != st.st_dev or fst.st_ino != st.st_ino:
     if allow_atomic_replacement and attempt + 1 < max_attempts:
      continue
     issues.append(('protocol_file_unsafe', shown_path, f'Файл протокола «{shown_path}» изменился при проверке.'))
     break
    break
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

    internal const string SharedLockRepairPython = """
import errno, hashlib, json, math, os, posixpath, re, shutil, stat, subprocess, sys, uuid

_PRIVILEGED_GROUPS = {
 'root', 'sudo', 'wheel', 'adm', 'admin', 'docker', 'shadow',
 'staff', 'disk', 'sys', 'kmem', 'tty', 'video', 'audio',
 'plugdev', 'netdev', 'lxd', 'libvirt', 'systemd-journal'
}
_MAX_POLICY_BYTES = 1048576
_WIN_DRIVE_RE = re.compile(r'^[A-Za-z]:')
_YAML_BARE_KEY_RE = re.compile(r'^[A-Za-z_][A-Za-z0-9_-]*$')
_YAML_RESERVED_WORDS = {'true', 'false', 'null', 'yes', 'no', 'on', 'off', '~'}
_SAFE_USERNAME_RE = re.compile(r'^[A-Za-z0-9_.-]+$')

class _StalePlanError(RuntimeError):
 pass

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

def _format_yaml_scalar(value):
 if value is None:
  return 'null'
 if isinstance(value, bool):
  return 'true' if value else 'false'
 if isinstance(value, int):
  return str(value)
 if isinstance(value, float):
  if not math.isfinite(value):
   raise ValueError('некорректное числовое значение с плавающей точкой в политике')
  return repr(value)
 if isinstance(value, str):
  encoded = json.dumps(value, ensure_ascii=False)
  return encoded.replace('\u0085', '\\u0085').replace('\u2028', '\\u2028').replace('\u2029', '\\u2029')
 raise ValueError(f'неподдерживаемый тип значения YAML: {type(value).__name__}')

def _format_yaml_key(key):
 if _YAML_BARE_KEY_RE.match(key) and key.lower() not in _YAML_RESERVED_WORDS:
  return key
 return _format_yaml_scalar(key)

def _is_empty_or_scalar(value):
 return not isinstance(value, (list, dict)) or len(value) == 0

def _dump_yaml_inline(value):
 if isinstance(value, list):
  return '[]'
 if isinstance(value, dict):
  return '{}'
 return _format_yaml_scalar(value)

def _dump_yaml_block(value, indent=0):
 pad = ' ' * indent
 lines = []
 if isinstance(value, dict):
  if not value:
   return pad + '{}'
  for key, item in value.items():
   fk = _format_yaml_key(key)
   if _is_empty_or_scalar(item):
    lines.append(f'{pad}{fk}: {_dump_yaml_inline(item)}')
   else:
    lines.append(f'{pad}{fk}:')
    lines.append(_dump_yaml_block(item, indent + 2))
  return '\n'.join(lines)
 if isinstance(value, list):
  if not value:
   return pad + '[]'
  for item in value:
   if _is_empty_or_scalar(item):
    lines.append(f'{pad}- {_dump_yaml_inline(item)}')
   elif isinstance(item, dict):
    entries = list(item.items())
    first_k, first_v = entries[0]
    if _is_empty_or_scalar(first_v):
     lines.append(f'{pad}- {_format_yaml_key(first_k)}: {_dump_yaml_inline(first_v)}')
     for k, v in entries[1:]:
      fk = _format_yaml_key(k)
      if _is_empty_or_scalar(v):
       lines.append(f'{pad}  {fk}: {_dump_yaml_inline(v)}')
      else:
       lines.append(f'{pad}  {fk}:')
       lines.append(_dump_yaml_block(v, indent + 4))
    else:
     lines.append(f'{pad}-')
     lines.append(_dump_yaml_block(item, indent + 2))
   else:
    lines.append(f'{pad}-')
    lines.append(_dump_yaml_block(item, indent + 2))
  return '\n'.join(lines)
 return pad + _format_yaml_scalar(value)

def _types_match(left, right):
 if type(left) is not type(right):
  return False
 if isinstance(left, dict):
  return set(left.keys()) == set(right.keys()) and all(_types_match(left[k], right[k]) for k in left)
 if isinstance(left, list):
  return len(left) == len(right) and all(_types_match(a, b) for a, b in zip(left, right))
 return True

def update_host_policy_yaml(policy_text, policy_path, roots_to_add):
 parsed = parse_and_validate_host_policy(policy_text, policy_path)
 doc = dict(parsed['document'])
 existing = list(parsed['approved_shared_lock_roots'])
 updated_roots = list(existing)
 for root in roots_to_add:
  norm, err = _validate_shared_linux_path(root)
  if err or norm is None:
   raise ValueError(f'Некорректный путь для добавления в политику «{root}»: {err}')
  if norm not in updated_roots:
   updated_roots.append(norm)
 doc['approved_shared_lock_roots'] = updated_roots
 new_text = _dump_yaml_block(doc, 0) + '\n'
 if len(new_text.encode('utf-8')) > _MAX_POLICY_BYTES:
  raise ValueError('Обновлённый файл политики превышает допустимый размер 1 МБ.')
 reparsed = parse_and_validate_host_policy(new_text, policy_path)
 if reparsed['document'] != doc or not _types_match(reparsed['document'], doc):
  raise RuntimeError('Внутренняя ошибка сериализации политики: проверка round-trip не пройдена.')
 return new_text

def _check_file_chain_no_symlinks(abs_path):
 norm, err = _validate_shared_linux_path(abs_path)
 if err or norm is None:
  raise ValueError(f'Некорректный путь файла политики «{abs_path}»: {err}')
 parts = [p for p in norm.split('/') if p]
 cur = '/'
 for idx, part in enumerate(parts):
  cur = '/' + part if cur == '/' else cur + '/' + part
  try:
   st = os.lstat(cur)
  except FileNotFoundError:
   raise _StalePlanError(f'Файл политики «{norm}» отсутствует (не найден «{cur}»). Выполните повторную проверку.')
  except OSError as exc:
   raise RuntimeError(f'Ошибка доступа к «{cur}»: {exc.strerror or exc}.')
  if stat.S_ISLNK(st.st_mode):
   raise _StalePlanError(f'Обнаружена символическая ссылка в пути политики «{cur}». Выполните повторную проверку.')
  if idx < len(parts) - 1 and not stat.S_ISDIR(st.st_mode):
   raise _StalePlanError(f'Родительский сегмент политики «{cur}» не является каталогом. Выполните повторную проверку.')
  if idx == len(parts) - 1 and not stat.S_ISREG(st.st_mode):
   raise _StalePlanError(f'Файл политики «{norm}» не является обычным файлом. Выполните повторную проверку.')

def _check_dir_chain_no_symlinks(abs_path):
 parts = [p for p in abs_path.split('/') if p]
 cur = '/'
 existing_ancestor = '/'
 missing_segments = []
 st = None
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
    'stat': None
   }
  except OSError as exc:
   raise RuntimeError(f'Ошибка проверки сегмента «{cur}»: {exc.strerror or exc}.')
  if stat.S_ISLNK(st.st_mode):
   raise _StalePlanError(f'Обнаружена символическая ссылка «{cur}». Выполните повторную проверку.')
  if not stat.S_ISDIR(st.st_mode):
   raise _StalePlanError(f'Сегмент «{cur}» не является каталогом. Выполните повторную проверку.')
  existing_ancestor = cur
 return {
  'exists': True,
  'existingAncestor': existing_ancestor,
  'missingSegments': [],
  'stat': st
 }

def _scan_protocol_files_privileged(dir_path):
 with os.scandir(dir_path) as it:
  entries = sorted(it, key=lambda e: e.name)
 for entry in entries:
  name = entry.name
  if name.startswith('.'):
   continue
  if not (name.endswith('.lock') or name.endswith('.owner.json') or name.endswith('.dirty')):
   continue
  try:
   st = os.lstat(entry.path)
  except FileNotFoundError:
   continue
  if stat.S_ISLNK(st.st_mode):
   raise _StalePlanError(f'Обнаружена символическая ссылка среди файлов протокола «{entry.path}». Выполните повторную проверку.')
  if not stat.S_ISREG(st.st_mode):
   raise _StalePlanError(f'Объект протокола «{entry.path}» не является обычным файлом. Выполните повторную проверку.')
  mode = stat.S_IMODE(st.st_mode)
  if mode != 0o660:
   raise _StalePlanError(f'Обнаружен несовместимый файл протокола «{entry.path}» с правами {mode:04o} (требуется 0660). Выполните повторную проверку.')

def _open_dir_chain_nofollow(abs_dir):
 norm, err = _validate_shared_linux_path(abs_dir) if abs_dir != '/' else ('/', None)
 if err or norm is None:
  raise ValueError(f'Некорректный каталог «{abs_dir}»: {err}')
 flags = os.O_RDONLY | getattr(os, 'O_DIRECTORY', 0) | getattr(os, 'O_NOFOLLOW', 0)
 fd = os.open('/', flags)
 if norm == '/':
  return fd
 for part in [p for p in norm.split('/') if p]:
  try:
   next_fd = os.open(part, flags, dir_fd=fd)
  finally:
   os.close(fd)
  fd = next_fd
 return fd

def _lookup_user(username):
 import pwd
 if not isinstance(username, str) or not _SAFE_USERNAME_RE.match(username):
  raise ValueError(f'Некорректное имя SSH-пользователя «{username}».')
 try:
  pw = pwd.getpwnam(username)
 except KeyError:
  raise ValueError(f'SSH-пользователь «{username}» не найден в системе.')
 return pw.pw_uid, pw.pw_gid

def _lookup_group(group_name):
 import grp
 if not isinstance(group_name, str) or not group_name or group_name in _PRIVILEGED_GROUPS:
  raise ValueError(f'Группа «{group_name}» недопустима для настройки общих блокировок.')
 try:
  gr = grp.getgrnam(group_name)
 except KeyError:
  raise ValueError(f'Группа «{group_name}» не найдена на сервере.')
 if gr.gr_gid == 0:
  raise ValueError('Группа root (gid 0) запрещена для общих блокировок.')
 return gr.gr_gid, list(gr.gr_mem)

def _build_planned_actions(plan, selected_group):
 actions = []
 if plan.get('approvedRootsToAdd'):
  actions.append(f'Обновление политики «{plan["policyPath"]}» (добавление {len(plan["approvedRootsToAdd"])} корн.)')
 if plan.get('grantPolicyRead'):
  via = f'группе {selected_group}' if selected_group else f'ACL пользователю {plan.get("sshUser")}'
  actions.append(f'Выдача прав чтения политики «{plan["policyPath"]}» ({via})')
 seen_segments = set()
 for dp in plan.get('directoriesToPrepare') or []:
  mode = dp['targetMode']
  if not dp.get('exists'):
   for seg in dp.get('segmentsToCreate') or []:
    if seg not in seen_segments:
     seen_segments.add(seg)
     actions.append(f'Создание каталога «{seg}» ({mode})')
  else:
   actions.append(f'Настройка прав каталога «{dp["path"]}» ({mode})')
 return actions

def execute_shared_lock_repair(plan):
 policy_path = plan.get('policyPath', '')
 policy_fp = plan.get('policyFingerprint', '')
 selected_group = plan.get('selectedGroup')
 approved_to_add = list(plan.get('approvedRootsToAdd') or [])
 directories = list(plan.get('directoriesToPrepare') or [])
 grant_policy_read = bool(plan.get('grantPolicyRead'))
 ssh_user = plan.get('sshUser') or ''

 pending_actions = _build_planned_actions(plan, selected_group)
 completed_actions = []

 def complete_one():
  if pending_actions:
   completed_actions.append(pending_actions.pop(0))

 try:
  _check_file_chain_no_symlinks(policy_path)
  policy_dir = posixpath.dirname(policy_path)
  policy_name = posixpath.basename(policy_path)

  policy_dir_fd = _open_dir_chain_nofollow(policy_dir)
  try:
   p_fd = os.open(policy_name, os.O_RDONLY | getattr(os, 'O_NOFOLLOW', 0), dir_fd=policy_dir_fd)
   with os.fdopen(p_fd, 'rb') as stream:
    p_stat = os.fstat(stream.fileno())
    if not stat.S_ISREG(p_stat.st_mode):
     raise _StalePlanError(f'Политика «{policy_path}» не является обычным файлом. Выполните повторную проверку.')
    if p_stat.st_size > _MAX_POLICY_BYTES:
     raise ValueError(f'Размер политики «{policy_path}» превышает 1 МБ.')
    raw_policy = stream.read(_MAX_POLICY_BYTES + 1)
    if len(raw_policy) > _MAX_POLICY_BYTES:
     raise ValueError(f'Размер политики «{policy_path}» превышает 1 МБ.')
  finally:
   os.close(policy_dir_fd)

  current_fp = hashlib.sha256(raw_policy).hexdigest()
  if current_fp != policy_fp:
   raise _StalePlanError(f'План настройки устарел: файл политики «{policy_path}» изменился. Выполните повторную проверку.')

  policy_text = raw_policy.decode('utf-8', errors='strict')
  parse_and_validate_host_policy(policy_text, policy_path)
  orig_uid = p_stat.st_uid
  orig_gid = p_stat.st_gid
  orig_mode = stat.S_IMODE(p_stat.st_mode)
  orig_dev_ino = (p_stat.st_dev, p_stat.st_ino)

  for root in approved_to_add:
   norm_root, root_err = _validate_shared_linux_path(root)
   if root_err or norm_root is None:
    raise ValueError(f'Некорректный shared-корень «{root}»: {root_err}')
   root_chain = _check_dir_chain_no_symlinks(norm_root)
   if root_chain['exists']:
    if os.path.realpath(norm_root) != norm_root:
     raise _StalePlanError(f'План настройки устарел: путь «{norm_root}» не является каноническим. Выполните повторную проверку.')
    _scan_protocol_files_privileged(norm_root)

  for dp in directories:
   dir_path, dir_err = _validate_shared_linux_path(dp.get('path'))
   if dir_err or dir_path is None:
    raise ValueError(f'Некорректный путь каталога «{dp.get("path")}»: {dir_err}')
   if dp.get('targetMode') not in ('2770', '0700'):
    raise ValueError(f'Недопустимый целевой режим «{dp.get("targetMode")}» для каталога «{dir_path}».')
   dir_chain = _check_dir_chain_no_symlinks(dir_path)
   if dp.get('exists'):
    if not dir_chain['exists']:
     raise _StalePlanError(f'План настройки устарел: каталог «{dir_path}» был удалён. Выполните повторную проверку.')
    if os.path.realpath(dir_path) != dir_path:
     raise _StalePlanError(f'План настройки устарел: каталог «{dir_path}» не является каноническим. Выполните повторную проверку.')
    st = dir_chain['stat']
    if f'{st.st_dev}:{st.st_ino}' != dp.get('existingIdentity'):
     raise _StalePlanError(f'План настройки устарел: физическая идентичность каталога «{dir_path}» изменилась. Выполните повторную проверку.')
    _scan_protocol_files_privileged(dir_path)
   else:
    if dir_chain['exists']:
     raise _StalePlanError(f'План настройки устарел: каталог «{dir_path}» уже создан. Выполните повторную проверку.')
    segs = list(dp.get('segmentsToCreate') or [])
    if not segs or segs[-1] != dir_path:
     raise ValueError(f'Некорректный список создаваемых сегментов для «{dir_path}».')
    for seg in segs:
     _, seg_err = _validate_shared_linux_path(seg)
     if seg_err:
      raise ValueError(f'Некорректный сегмент «{seg}»: {seg_err}')
    if dir_chain['missingSegments'] != segs:
     raise _StalePlanError(f'План настройки устарел: родительская иерархия для «{dir_path}» изменилась. Выполните повторную проверку.')

  needs_user_lookup = grant_policy_read or any(dp.get('targetMode') == '0700' for dp in directories) or selected_group is not None
  ssh_uid = None
  ssh_primary_gid = None
  if needs_user_lookup:
   ssh_uid, ssh_primary_gid = _lookup_user(ssh_user)

  target_gid = None
  if selected_group is not None:
   cand_names = [c['name'] for c in (plan.get('groupCandidates') or [])]
   if cand_names and selected_group not in cand_names:
    raise ValueError(f'Выбранная группа «{selected_group}» отсутствует в плане настройки.')
   if not cand_names and selected_group != plan.get('recommendedGroup'):
    raise ValueError(f'Выбранная группа «{selected_group}» не согласована планом настройки.')
   target_gid, members = _lookup_group(selected_group)
   if ssh_primary_gid != target_gid and ssh_user not in members:
    raise ValueError(f'Пользователь «{ssh_user}» не состоит в выбранной группе «{selected_group}».')
  else:
   if any(dp.get('targetMode') == '2770' for dp in directories):
    raise ValueError('Для каталогов режима 2770 требуется согласованная группа.')
   if grant_policy_read and not shutil.which('setfacl'):
    raise RuntimeError('Утилита setfacl не найдена для выдачи точечного чтения политики без общей группы.')

  if approved_to_add or grant_policy_read:
   try:
    import fcntl as _policy_fcntl
   except ImportError as exc:
    raise RuntimeError('Модуль fcntl недоступен для безопасной сериализации обновления политики.') from exc
   policy_dir_fd = _open_dir_chain_nofollow(policy_dir)
   policy_lock_name = f'.{policy_name}.repair.lock'
   policy_lock_fd = None
   policy_lock_held = False
   tmp_name = f'.{policy_name}.tmp.{os.getpid()}.{uuid.uuid4().hex}'
   tmp_created = False
   try:
    policy_lock_fd = os.open(policy_lock_name, os.O_RDWR | os.O_CREAT | getattr(os, 'O_NOFOLLOW', 0), 0o600, dir_fd=policy_dir_fd)
    lock_stat = os.fstat(policy_lock_fd)
    if not stat.S_ISREG(lock_stat.st_mode):
     raise RuntimeError(f'Служебный файл блокировки политики «{posixpath.join(policy_dir, policy_lock_name)}» не является обычным файлом.')
    _policy_fcntl.flock(policy_lock_fd, _policy_fcntl.LOCK_EX)
    policy_lock_held = True

    check_fd = os.open(policy_name, os.O_RDONLY | getattr(os, 'O_NOFOLLOW', 0), dir_fd=policy_dir_fd)
    acl_blob = None
    locked_uid = orig_uid
    locked_gid = orig_gid
    locked_mode = orig_mode
    try:
     cur_stat = os.fstat(check_fd)
     if not stat.S_ISREG(cur_stat.st_mode):
      raise _StalePlanError(f'План настройки устарел: политика «{policy_path}» перестала быть обычным файлом. Выполните повторную проверку.')
     if (cur_stat.st_dev, cur_stat.st_ino) != orig_dev_ino:
      raise _StalePlanError(f'План настройки устарел: файл политики «{policy_path}» был заменён. Выполните повторную проверку.')
     if cur_stat.st_size > _MAX_POLICY_BYTES:
      raise _StalePlanError(f'План настройки устарел: размер политики «{policy_path}» изменился. Выполните повторную проверку.')
     locked_uid = cur_stat.st_uid
     locked_gid = cur_stat.st_gid
     locked_mode = stat.S_IMODE(cur_stat.st_mode)
     with os.fdopen(check_fd, 'rb') as check_stream:
      check_fd = None
      cur_bytes = check_stream.read(_MAX_POLICY_BYTES + 1)
      if hashlib.sha256(cur_bytes).hexdigest() != policy_fp:
       raise _StalePlanError(f'План настройки устарел: содержимое файла политики «{policy_path}» изменилось. Выполните повторную проверку.')
      if approved_to_add and hasattr(os, 'listxattr') and hasattr(os, 'getxattr'):
       import errno as _errno
       _unsupported_xattr = {code for code in (getattr(_errno, 'ENOTSUP', None), getattr(_errno, 'EOPNOTSUPP', None), getattr(_errno, 'ENODATA', None), getattr(_errno, 'ENOATTR', None)) if code is not None}
       try:
        xattrs = os.listxattr(check_stream.fileno())
       except OSError as exc:
        if exc.errno not in _unsupported_xattr:
         raise RuntimeError(f'Не удалось прочитать список ACL/xattr файла политики «{policy_path}»: {exc.strerror or exc}') from exc
        xattrs = ()
       if 'system.posix_acl_access' in xattrs:
        try:
         acl_blob = os.getxattr(check_stream.fileno(), 'system.posix_acl_access')
        except OSError as exc:
         raise RuntimeError(f'Не удалось прочитать ACL файла политики «{policy_path}»: {exc.strerror or exc}') from exc
    finally:
     if check_fd is not None:
      os.close(check_fd)

    if approved_to_add:
     new_policy_text = update_host_policy_yaml(policy_text, policy_path, approved_to_add)
     new_policy_bytes = new_policy_text.encode('utf-8')
     tmp_fd = os.open(tmp_name, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, 'O_NOFOLLOW', 0), 0o600, dir_fd=policy_dir_fd)
     tmp_created = True
     try:
      view = memoryview(new_policy_bytes)
      while view:
       written = os.write(tmp_fd, view)
       view = view[written:]
      os.fsync(tmp_fd)
      if acl_blob is not None:
       if not hasattr(os, 'setxattr'):
        raise RuntimeError(f'Не удалось сохранить ACL файла политики «{policy_path}»: система не поддерживает setxattr.')
       try:
        os.setxattr(tmp_fd, 'system.posix_acl_access', acl_blob)
       except OSError as exc:
        raise RuntimeError(f'Не удалось восстановить ACL файла политики «{policy_path}» до замены файла: {exc.strerror or exc}') from exc
      os.fchown(tmp_fd, locked_uid, locked_gid)
      os.fchmod(tmp_fd, locked_mode)
     finally:
      os.close(tmp_fd)

     os.replace(tmp_name, policy_name, src_dir_fd=policy_dir_fd, dst_dir_fd=policy_dir_fd)
     tmp_created = False
     if hasattr(os, 'fsync'):
      try:
       os.fsync(policy_dir_fd)
      except OSError:
       pass
     complete_one()

    if grant_policy_read:
     p_fd = os.open(policy_name, os.O_RDONLY | getattr(os, 'O_NOFOLLOW', 0), dir_fd=policy_dir_fd)
     try:
      p_stat = os.fstat(p_fd)
      if not stat.S_ISREG(p_stat.st_mode):
       raise RuntimeError(f'Политика «{policy_path}» перестала быть обычным файлом.')
      cur_mode = stat.S_IMODE(p_stat.st_mode)
      if target_gid is not None:
       os.fchown(p_fd, p_stat.st_uid, target_gid)
       os.fchmod(p_fd, (cur_mode | 0o040) & 0o640)
      else:
       os.fchmod(p_fd, cur_mode & 0o640)
     finally:
      os.close(p_fd)
     if target_gid is None:
      proc = subprocess.run(['setfacl', '-m', f'u:{ssh_user}:r', policy_path], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, timeout=15)
      if proc.returncode != 0:
       raise RuntimeError(f'Не удалось выдать ACL-доступ на чтение политики «{policy_path}»: {proc.stderr.strip() or proc.stdout.strip()}')
     complete_one()
   except BaseException:
    if tmp_created:
     try:
      os.unlink(tmp_name, dir_fd=policy_dir_fd)
     except OSError:
      pass
    raise
   finally:
    if policy_lock_held:
     try:
      _policy_fcntl.flock(policy_lock_fd, _policy_fcntl.LOCK_UN)
     except OSError:
      pass
    if policy_lock_fd is not None:
     os.close(policy_lock_fd)
    os.close(policy_dir_fd)

  created_segments = set()
  for dp in directories:
   dir_path = dp['path']
   target_mode = dp['targetMode']
   if not dp.get('exists'):
    for seg in dp.get('segmentsToCreate') or []:
     if seg in created_segments:
      continue
     parent = posixpath.dirname(seg)
     name = posixpath.basename(seg)
     parent_fd = _open_dir_chain_nofollow(parent)
     try:
      os.mkdir(name, 0o700, dir_fd=parent_fd)
      seg_fd = os.open(name, os.O_RDONLY | getattr(os, 'O_DIRECTORY', 0) | getattr(os, 'O_NOFOLLOW', 0), dir_fd=parent_fd)
      try:
       if target_mode == '2770':
        os.fchown(seg_fd, os.geteuid(), target_gid)
        os.fchmod(seg_fd, 0o2770)
       else:
        os.fchown(seg_fd, ssh_uid, ssh_primary_gid)
        os.fchmod(seg_fd, 0o700)
      finally:
       os.close(seg_fd)
     finally:
      os.close(parent_fd)
     created_segments.add(seg)
     complete_one()
   else:
    dir_fd = _open_dir_chain_nofollow(dir_path)
    try:
     d_stat = os.fstat(dir_fd)
     if f'{d_stat.st_dev}:{d_stat.st_ino}' != dp.get('existingIdentity'):
      raise RuntimeError(f'Физическая идентичность каталога «{dir_path}» изменилась перед изменением прав.')
     if target_mode == '2770':
      os.fchown(dir_fd, d_stat.st_uid, target_gid)
      os.fchmod(dir_fd, 0o2770)
     else:
      os.fchown(dir_fd, ssh_uid, ssh_primary_gid)
      os.fchmod(dir_fd, 0o700)
    finally:
     os.close(dir_fd)
    complete_one()

  return {
   'ok': True,
   'stale': False,
   'error': None,
   'completedActions': completed_actions,
   'pendingActions': pending_actions
  }
 except _StalePlanError as err:
  return {
   'ok': False,
   'stale': True,
   'error': str(err),
   'completedActions': completed_actions,
   'pendingActions': pending_actions
  }
 except Exception as err:
  return {
   'ok': False,
   'stale': False,
   'error': str(err) or type(err).__name__,
   'completedActions': completed_actions,
   'pendingActions': pending_actions
  }

def apply_shared_lock_repair_main():
 print(json.dumps(execute_shared_lock_repair(p), ensure_ascii=False))
""";

    internal static readonly string SharedLockRepairScript =
        SharedLockPolicyParserPython + "\n" +
        SharedLockRepairPython + "\n" +
        "apply_shared_lock_repair_main()\n";

    internal const string SharedLockLaunchVerifyPython = """
def verify_shared_locks_at_launch(p):
 checks = p.get('sharedLockChecks') or []
 if not checks:
  return
 policy_path = p.get('policyPath') or ''
 norm_policy, policy_err = _validate_shared_linux_path(policy_path)
 if policy_err or norm_policy is None:
  raise RuntimeError(f'Некорректный путь к политике хоста «{policy_path}»: {policy_err}.')
 policy_res = _load_policy_preflight(norm_policy, False)
 if not policy_res['ok']:
  raise RuntimeError(policy_res['reason'])
 policy_dir = posixpath.dirname(norm_policy)
 approved_entries = set()
 for raw_entry in policy_res['approvedRoots']:
  canon, canon_err = _canonicalize_policy_entry(raw_entry, policy_dir)
  if canon_err is not None or canon is None:
   raise RuntimeError(f'Некорректная запись approved_shared_lock_roots в политике «{norm_policy}»: {canon_err}')
  approved_entries.add(canon)
 expected_confirmed = set(p.get('approved_shared_lock_roots') or [])
 local_env = p.get('environment') or {}
 ci_env_file = p.get('ci_env_file')
 needs_ci = any(req.get('envVarName') and req['envVarName'] not in local_env for req in checks)
 ci_values, ci_err = _load_ci_env_safe(ci_env_file) if needs_ci else ({}, None)
 if needs_ci and ci_values is None:
  raise RuntimeError(ci_err or f'Не удалось прочитать файл CI_ENV_FILE «{ci_env_file}».')
 for req in checks:
  target_path, err_diag = _resolve_request_path(req, local_env, ci_values, ci_env_file)
  if err_diag is not None:
   raise RuntimeError(err_diag['reason'])
  env_var = req.get('envVarName')
  from_server_env = bool(env_var and env_var not in local_env)
  chain = _check_chain_no_symlinks(target_path)
  if chain.get('error'):
   code, _, reason = chain['error']
   if from_server_env:
    raise RuntimeError(f'Нарушение проверки пути блокировок для «${{{env_var}}} (CI_ENV_FILE)» ({code}).')
   raise RuntimeError(reason)
  if not chain['exists']:
   display = f'${{{env_var}}} (CI_ENV_FILE)' if from_server_env else target_path
   raise RuntimeError(f'Каталог общих блокировок «{display}» отсутствует перед запуском.')
  canonical_target = os.path.realpath(target_path)
  if canonical_target != target_path:
   display = f'${{{env_var}}} (CI_ENV_FILE)' if from_server_env else target_path
   raise RuntimeError(f'Путь «{display}» не совпадает с каноническим серверным путём.')
  if canonical_target not in approved_entries:
   display = f'${{{env_var}}} (CI_ENV_FILE)' if from_server_env else canonical_target
   raise RuntimeError(f'Разрешение для общего каталога блокировок «{display}» отозвано из политики «{norm_policy}».')
  if canonical_target not in expected_confirmed:
   display = f'${{{env_var}}} (CI_ENV_FILE)' if from_server_env else canonical_target
   raise RuntimeError(f'Общий каталог блокировок «{display}» изменился после предварительной проверки и не подтверждён.')
  dir_stat = chain['stat']
  dir_mode = stat.S_IMODE(dir_stat.st_mode)
  if (dir_mode & 0o007) != 0 or not os.access(canonical_target, os.R_OK | os.W_OK | os.X_OK):
   display = canonical_target if not from_server_env else f'${{{env_var}}} (CI_ENV_FILE)'
   raise RuntimeError(f'Недостаточные или небезопасные права доступа к общему каталогу блокировок «{display}» перед запуском.')
""";
}
