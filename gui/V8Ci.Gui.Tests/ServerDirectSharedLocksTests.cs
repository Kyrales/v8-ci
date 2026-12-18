using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ServerDirectSharedLocksTests
{
    [Theory]
    [InlineData("")]
    [InlineData("      locks: {mode: shared, root: '${ALLURE_LOCK_ROOT}'}")]
    public void AutomaticAllureDoesNotSendWindowsPathsOrRequireGitLabVariables(string locks)
    {
        var yaml = "report:\n  publish:\n    allure:\n      publish_mode: live\n" + locks;
        Assert.Null(ServerDirectRun.ReadGitLabAllureLock(yaml));
        var config = JsonNode.Parse("""{"report":{"publish":{"allure":{}}}}""")!;
        if (locks.Length > 0) config["report"]!["publish"]!["allure"]!["locks"] =
            new JsonObject { ["root"] = "${ALLURE_LOCK_ROOT}", ["mode"] = "shared" };
        var result = ServerDirectRun.CollectAndValidateLockRequests(config, ".", new Dictionary<string,string> { ["ALLURE_LOCK_ROOT"]="F:/project/locks" });
        Assert.Empty(result.SharedRequests);
        Assert.Equal("/allure", Assert.Single(result.LocalLocations).Identity);
        Assert.DoesNotContain("ALLURE_LOCK_ROOT", config.ToJsonString());
    }

    [Theory]
    [InlineData("live", "shared", "CUSTOM_SHARED_PATH")]
    [InlineData("live", "local", null)]
    [InlineData("disabled", "shared", null)]
    [InlineData("dry-run", "shared", null)]
    public void ReadGitLabAllureLock_FindsOnlySharedLiveAllure(string publishMode, string lockMode, string? expectedVariable)
    {
        var yaml = $$"""
            infobase:
              locks: { mode: shared, root: '${DATABASE_LOCK_ROOT}' }
            report:
              publish:
                allure:
                  publish_mode: {{publishMode}}
                  locks:
                    mode: {{lockMode}}
                    root: ${CUSTOM_SHARED_PATH}
            """;

        Assert.Equal(expectedVariable, ServerDirectRun.ReadGitLabAllureLock(yaml)?.EnvVarName);
    }

    [Fact]
    public void GitLabAllureRepair_FindsDockermanRunner_AndIgnoresUnrelatedContainer()
    {
        var script = $$"""
            import posixpath
            {{ServerDirectRun.GitLabAllureLockPython}}
            mounts = [{'Type': 'bind', 'Source': '/srv/v8-ci-gitlab/runner', 'Destination': '/etc/gitlab-runner', 'RW': True}]
            args = ['/entrypoint', 'run', '--user', 'root']
            assert _gitlab_container_config('v8-ci-runner:18.5.0', '/usr/bin/dumb-init', args, mounts) == (
                '/srv/v8-ci-gitlab/runner/config.toml', True)
            assert _gitlab_container_config('other/service:18.5.0', '/usr/bin/dumb-init',
                args + ['--config', '/etc/gitlab-runner/config.toml'], mounts) is None
            assert _gitlab_container_config('v8-ci-runner:18.5.0', '/usr/bin/dumb-init', args, []) is None
            assert _gitlab_container_config('v8-ci-runner:18.5.0', '/usr/bin/dumb-init', ['/entrypoint', 'verify'], mounts) is None
            """;

        var (exit, _, stderr) = RunPython(script);
        Assert.Equal("", stderr);
        Assert.Equal(0, exit);
    }

    [Fact]
    public void GitLabAllureRepair_KeepsInodesAndOwners_AndSkipsReadyDirectory()
    {
        var script = $$"""
            import types
            {{ServerDirectRun.SharedLockInspectorPython}}
            {{ServerDirectRun.GitLabAllureLockPython}}

            directory = types.SimpleNamespace(st_mode=stat.S_IFDIR | 0o755, st_gid=13, st_uid=0, st_dev=42)
            lock_file = types.SimpleNamespace(st_mode=stat.S_IFREG | 0o644, st_uid=0, st_gid=13,
                                              st_dev=42, st_ino=33, st_nlink=1)
            cleared = []
            chmod_calls = []

            def chmod(fd, mode):
             node = {1: directory, 2: lock_file}[fd]
             node.st_mode = stat.S_IFMT(node.st_mode) | mode
             chmod_calls.append((fd, mode))

            os.O_NOFOLLOW = os.O_NONBLOCK = 0
            os.listdir = lambda fd: ['a.lock', 'unrelated.txt', '.probe.lock']
            os.open = lambda name, *args, **kwargs: 2 if name == 'a.lock' else 3
            os.fstat = lambda fd: {1: directory, 2: lock_file}[fd]
            os.stat = lambda name, **kwargs: lock_file
            os.close = cleared.append
            os.fchmod = chmod
            fcntl = types.SimpleNamespace(flock=lambda *args: None, LOCK_EX=1, LOCK_NB=2)

            _repair_gitlab_protocol(1, 0, {13: 'ci'})
            assert chmod_calls == [(1, 0o700), (2, 0o660)], chmod_calls
            assert (lock_file.st_ino, lock_file.st_uid, lock_file.st_gid) == (33, 0, 13)
            _repair_gitlab_protocol(1, 0, {13: 'ci'})
            assert len(chmod_calls) == 2, chmod_calls

            # An explicitly shared directory keeps its group and adds inheritance.
            directory.st_mode = stat.S_IFDIR | 0o770
            _repair_gitlab_protocol(1, 55, {13: 'ci'})
            assert chmod_calls[-1] == (1, 0o2770), chmod_calls
            assert directory.st_gid == 13

            # Refuse to touch any file in a batch with a hardlink or active lock.
            lock_file.st_mode = stat.S_IFREG | 0o644
            lock_file.st_nlink = 2
            try:
             _repair_gitlab_protocol(1, 0, {13: 'ci'})
             raise AssertionError('Hardlink accepted')
            except RuntimeError as err:
             assert 'обычным файлом' in str(err)
            lock_file.st_nlink = 1
            def busy(*args):
             raise BlockingIOError()
            fcntl.flock = busy
            try:
             _repair_gitlab_protocol(1, 0, {13: 'ci'})
             raise AssertionError('Active lock accepted')
            except RuntimeError as err:
             assert 'активная блокировка' in str(err)
            assert len(chmod_calls) == 3, chmod_calls
            assert cleared == [2, 2, 2, 2, 2], cleared
            """;

        var (exit, _, stderr) = RunPython(script);
        Assert.Equal("", stderr);
        Assert.Equal(0, exit);
    }

    [Fact]
    public async Task InspectSharedLocks_ReturnsReadyImmediately_WhenRequestsEmpty()
    {
        var ssh = new FakeInspectSsh(_ => throw new InvalidOperationException("SSH should not be called"));
        var service = new ServerDirectRun(ssh, new ServerProfile { PolicyPath = "/srv/v8-ci/policy.yaml" }, @"C:\work\proj");

        var result = await service.InspectSharedLocksAsync(
            [],
            "/etc/v8-ci/project.env",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["SECRET"] = "must_not_be_sent" },
            default);

        Assert.Equal(SharedLockStatus.Ready, result.Status);
        Assert.Empty(result.ConfirmedApprovedRoots);
        Assert.Null(result.RepairPlan);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(0, ssh.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/policy.yaml")]
    [InlineData("/")]
    [InlineData("C:\\srv\\policy.yaml")]
    public async Task InspectSharedLocks_InvalidPolicyPathInProfile_ReturnsBlockedWithZeroSshCalls(string badPolicyPath)
    {
        var ssh = new FakeInspectSsh(_ => throw new InvalidOperationException("SSH should not be called"));
        var service = new ServerDirectRun(ssh, new ServerProfile { PolicyPath = badPolicyPath }, @"C:\work\proj");
        var requests = new[]
        {
            new SharedLockRequest(new JsonObject(), "infobase.locks", "database", "/srv/v8-ci/locks/db", "/srv/v8-ci/locks/db", null, false)
        };

        var result = await service.InspectSharedLocksAsync(requests, null, new Dictionary<string, string>(), default);

        Assert.Equal(SharedLockStatus.Blocked, result.Status);
        Assert.Empty(result.ConfirmedApprovedRoots);
        Assert.Null(result.RepairPlan);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("policy_invalid_path", diagnostic.Code);
        Assert.False(diagnostic.Fixable);
        Assert.Equal(0, ssh.Calls);
    }

    [Fact]
    public async Task InspectSharedLocks_ReturnsReadyWithCanonicalRoots_WhenPolicyAndProbeSucceed()
    {
        string? capturedCommand = null;
        string? capturedStdin = null;
        var ssh = new FakeInspectSsh(req =>
        {
            capturedCommand = req.Command;
            capturedStdin = req.StandardInput;
            var payload = ExtractPayload(req.StandardInput!);
            Assert.Equal("/srv/v8-ci/policy.yaml", payload.GetProperty("policyPath").GetString());
            Assert.Equal("/etc/v8-ci/project.env", payload.GetProperty("ciEnvFile").GetString());
            Assert.Equal(2, payload.GetProperty("requests").GetArrayLength());

            var localEnv = payload.GetProperty("localEnv");
            Assert.Equal("/srv/v8-ci/locks/db", localEnv.GetProperty("DB_LOCK_DIR").GetString());
            Assert.False(localEnv.TryGetProperty("UNRELATED_SECRET", out _));

            return new ServerCommandResult(0, JsonSerializer.Serialize(new
            {
                status = "Ready",
                confirmedApprovedRoots = new[] { "/srv/v8-ci/locks/allure", "/srv/v8-ci/locks/db" },
                repairPlan = (object?)null,
                diagnostics = Array.Empty<object>()
            }), "");
        });

        var service = new ServerDirectRun(ssh, new ServerProfile { PolicyPath = "/srv/v8-ci/policy.yaml" }, @"C:\work\proj");
        var requests = new[]
        {
            new SharedLockRequest(new JsonObject(), "infobase.locks", "database", "${DB_LOCK_DIR}", "/srv/v8-ci/locks/db", "DB_LOCK_DIR", false),
            new SharedLockRequest(new JsonObject(), "report.publish.allure.locks", "allure", "${ALLURE_LOCK_DIR}", null, "ALLURE_LOCK_DIR", true)
        };
        var localEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DB_LOCK_DIR"] = "/srv/v8-ci/locks/db",
            ["UNRELATED_SECRET"] = "do_not_leak_this_secret"
        };

        var result = await service.InspectSharedLocksAsync(requests, "/etc/v8-ci/project.env", localEnvironment, default);

        Assert.Equal("python3 -", capturedCommand);
        Assert.DoesNotContain("sudo", capturedCommand ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("do_not_leak_this_secret", capturedStdin ?? "", StringComparison.Ordinal);
        Assert.Equal(SharedLockStatus.Ready, result.Status);
        Assert.Equal(["/srv/v8-ci/locks/allure", "/srv/v8-ci/locks/db"], result.ConfirmedApprovedRoots);
        Assert.Null(result.RepairPlan);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task InspectSharedLocks_ReturnsFixable_WhenRootMissingFromPolicyOrDirMissingAndSudoAvailable()
    {
        var ssh = new FakeInspectSsh(_ => new ServerCommandResult(0, JsonSerializer.Serialize(new
        {
            status = "Fixable",
            confirmedApprovedRoots = Array.Empty<string>(),
            repairPlan = new
            {
                policyPath = "/srv/v8-ci/policy.yaml",
                policyFingerprint = new string('a', 64),
                sshUser = "ci_operator",
                requiresPrivilegeEscalation = true,
                approvedRootsToAdd = new[] { "/srv/v8-ci/locks/db" },
                directoriesToPrepare = new[]
                {
                    new
                    {
                        path = "/srv/v8-ci/locks/db",
                        exists = false,
                        currentOwner = (string?)null,
                        currentGroup = (string?)null,
                        currentMode = (string?)null,
                        targetMode = "2770",
                        targetGroup = "v8ci",
                        segmentsToCreate = new[] { "/srv/v8-ci/locks", "/srv/v8-ci/locks/db" },
                        existingIdentity = (string?)null
                    }
                },
                grantPolicyRead = true,
                recommendedGroup = "v8ci",
                groupCandidates = new[]
                {
                    new { name = "v8ci", gid = 1050 },
                    new { name = "ci-team", gid = 1051 }
                },
                diagnostics = new[]
                {
                    new
                    {
                        code = "root_not_approved",
                        fieldPath = "infobase.locks",
                        pathDisplay = "/srv/v8-ci/locks/db",
                        reason = "Каталог не разрешён в approved_shared_lock_roots.",
                        fixable = true
                    },
                    new
                    {
                        code = "dir_missing",
                        fieldPath = "infobase.locks",
                        pathDisplay = "/srv/v8-ci/locks/db",
                        reason = "Каталог блокировок отсутствует.",
                        fixable = true
                    }
                }
            },
            diagnostics = new[]
            {
                new
                {
                    code = "root_not_approved",
                    fieldPath = "infobase.locks",
                    pathDisplay = "/srv/v8-ci/locks/db",
                    reason = "Каталог не разрешён в approved_shared_lock_roots.",
                    fixable = true
                },
                new
                {
                    code = "dir_missing",
                    fieldPath = "infobase.locks",
                    pathDisplay = "/srv/v8-ci/locks/db",
                    reason = "Каталог блокировок отсутствует.",
                    fixable = true
                }
            }
        }), ""));

        var service = new ServerDirectRun(ssh, new ServerProfile { PolicyPath = "/srv/v8-ci/policy.yaml" }, @"C:\work\proj");
        var requests = new[]
        {
            new SharedLockRequest(new JsonObject(), "infobase.locks", "database", "/srv/v8-ci/locks/db", "/srv/v8-ci/locks/db", null, false)
        };

        var result = await service.InspectSharedLocksAsync(requests, null, new Dictionary<string, string>(), default);

        Assert.Equal(SharedLockStatus.Fixable, result.Status);
        Assert.Empty(result.ConfirmedApprovedRoots);
        Assert.NotNull(result.RepairPlan);
        Assert.Equal("/srv/v8-ci/policy.yaml", result.RepairPlan!.PolicyPath);
        Assert.Equal(new string('a', 64), result.RepairPlan.PolicyFingerprint);
        Assert.Equal("ci_operator", result.RepairPlan.SshUser);
        Assert.True(result.RepairPlan.RequiresPrivilegeEscalation);
        Assert.True(result.RepairPlan.GrantPolicyRead);
        Assert.Equal("v8ci", result.RepairPlan.RecommendedGroup);
        Assert.Equal(["/srv/v8-ci/locks/db"], result.RepairPlan.ApprovedRootsToAdd);
        var dirPlan = Assert.Single(result.RepairPlan.DirectoriesToPrepare);
        Assert.Equal("/srv/v8-ci/locks/db", dirPlan.Path);
        Assert.False(dirPlan.Exists);
        Assert.Equal("2770", dirPlan.TargetMode);
        Assert.Equal("v8ci", dirPlan.TargetGroup);
        Assert.Equal(["/srv/v8-ci/locks", "/srv/v8-ci/locks/db"], dirPlan.SegmentsToCreate);
        Assert.Equal(2, result.RepairPlan.GroupCandidates.Length);
        Assert.Equal("v8ci", result.RepairPlan.GroupCandidates[0].Name);
        Assert.Equal(1050, result.RepairPlan.GroupCandidates[0].Gid);
        Assert.Equal(2, result.Diagnostics.Length);
        Assert.All(result.Diagnostics, d => Assert.True(d.Fixable));
    }

    [Theory]
    [InlineData("protocol_file_incompatible_mode", "/srv/v8-ci/locks/db/deadbeef.lock", "Обнаружен чужой файл блокировки с правами 0600.")]
    [InlineData("path_symlink", "/srv/v8-ci/locks/db", "Обнаружена символическая ссылка в пути каталога блокировок.")]
    [InlineData("no_privilege_escalation", "/srv/v8-ci/locks/db", "Отсутствуют права root или беспарольного sudo -n для настройки.")]
    public async Task InspectSharedLocks_ReturnsBlocked_WhenForeign0600FileOrSymlinkOrNoPrivilege(
        string code,
        string pathDisplay,
        string reason)
    {
        var ssh = new FakeInspectSsh(_ => new ServerCommandResult(0, JsonSerializer.Serialize(new
        {
            status = "Blocked",
            confirmedApprovedRoots = Array.Empty<string>(),
            repairPlan = (object?)null,
            diagnostics = new[]
            {
                new
                {
                    code,
                    fieldPath = "infobase.locks",
                    pathDisplay,
                    reason,
                    fixable = false
                }
            }
        }), ""));

        var service = new ServerDirectRun(ssh, new ServerProfile { PolicyPath = "/srv/v8-ci/policy.yaml" }, @"C:\work\proj");
        var requests = new[]
        {
            new SharedLockRequest(new JsonObject(), "infobase.locks", "database", "/srv/v8-ci/locks/db", "/srv/v8-ci/locks/db", null, false)
        };

        var result = await service.InspectSharedLocksAsync(requests, null, new Dictionary<string, string>(), default);

        Assert.Equal(SharedLockStatus.Blocked, result.Status);
        Assert.Empty(result.ConfirmedApprovedRoots);
        Assert.Null(result.RepairPlan);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(code, diagnostic.Code);
        Assert.Equal("infobase.locks", diagnostic.FieldPath);
        Assert.Equal(pathDisplay, diagnostic.PathDisplay);
        Assert.Equal(reason, diagnostic.Reason);
        Assert.False(diagnostic.Fixable);
    }

    [Fact]
    public async Task InspectSharedLocks_NeverReturnsEnvValuesInDiagnostics()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var envFile = Path.Combine(directory.FullName, "ci.env");
            await File.WriteAllTextAsync(envFile,
                "SHARED_LOCK_VAR=C:\\secret_windows_path\\locks\n" +
                "OTHER_SECRET=top_secret_token_999\n",
                Encoding.UTF8);

            var ssh = new FakeInspectSsh(req =>
            {
                Assert.DoesNotContain("top_secret_token_999", req.StandardInput ?? "", StringComparison.Ordinal);
                Assert.DoesNotContain("C:\\secret_windows_path\\locks", req.StandardInput ?? "", StringComparison.Ordinal);

                return new ServerCommandResult(0, JsonSerializer.Serialize(new
                {
                    status = "Blocked",
                    confirmedApprovedRoots = Array.Empty<string>(),
                    repairPlan = (object?)null,
                    diagnostics = new[]
                    {
                        new
                        {
                            code = "invalid_shared_path",
                            fieldPath = "infobase.locks",
                            pathDisplay = "${SHARED_LOCK_VAR} (CI_ENV_FILE)",
                            reason = "Переменная SHARED_LOCK_VAR из CI_ENV_FILE содержит некорректный shared-путь: путь Windows не может использоваться для общей серверной блокировки Linux.",
                            fixable = false
                        }
                    }
                }), "");
            });

            var service = new ServerDirectRun(ssh, new ServerProfile { PolicyPath = "/srv/v8-ci/policy.yaml" }, @"C:\work\proj");
            var requests = new[]
            {
                new SharedLockRequest(new JsonObject(), "infobase.locks", "database", "${SHARED_LOCK_VAR}", null, "SHARED_LOCK_VAR", true)
            };
            var localEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["CI_ENV_FILE"] = "/etc/v8-ci/project.env",
                ["OTHER_SECRET"] = "top_secret_token_999"
            };

            var result = await service.InspectSharedLocksAsync(requests, "/etc/v8-ci/project.env", localEnvironment, default);

            Assert.Equal(SharedLockStatus.Blocked, result.Status);
            var serialized = JsonSerializer.Serialize(result);
            Assert.DoesNotContain("top_secret_token_999", serialized, StringComparison.Ordinal);
            Assert.DoesNotContain("secret_windows_path", serialized, StringComparison.Ordinal);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Contains("SHARED_LOCK_VAR", diagnostic.PathDisplay);
            Assert.Contains("SHARED_LOCK_VAR", diagnostic.Reason);
            Assert.Contains("CI_ENV_FILE", diagnostic.Reason);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("allowed_env: [VAR1]\nmount_roots: [/srv/work]\napproved_shared_lock_roots:\n  - /srv/v8-ci/locks/db\n  - locks/allure\n", new[] { "/srv/v8-ci/locks/db", "locks/allure" })]
    [InlineData("approved_shared_lock_roots: ['/srv/locks/a', '/srv/locks/b']\nsonar_mounts:\n  - endpoint: 'http://sonar'\n    root: '/srv/sonar'\nresource_registry_root: /legacy/ignored\n", new[] { "/srv/locks/a", "/srv/locks/b" })]
    [InlineData("continuation:\n  managed_state_roots: { primary: '/srv/v8-ci' }\n  ci_export_roots: ['/srv/v8-ci/exports']\n  durable_lock_root: '/srv/v8-ci/locks'\n  runner_instance_id: auto-clean-1\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['/srv/v8-ci/tools']\napproved_shared_lock_roots: []\n", new string[0])]
    [InlineData("{}\n", new string[0])]
    public void SharedLockPolicyParserPython_ParsesValidRawHostPolicyWithoutPyYaml(string yamlText, string[] expectedRoots)
    {
        var script = ServerDirectRun.SharedLockPolicyParserPython + "\n" +
                     "import json\n" +
                     "text = " + JsonSerializer.Serialize(yamlText) + "\n" +
                     "parsed = parse_and_validate_host_policy(text, '/srv/v8-ci/policy.yaml')\n" +
                     "print(json.dumps(parsed['approved_shared_lock_roots']))\n";

        var (code, stdout, stderr) = RunPython(script);

        Assert.Equal(0, code);
        Assert.Equal("", stderr);
        var roots = JsonSerializer.Deserialize<string[]>(stdout)!;
        Assert.Equal(expectedRoots, roots);
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown_field: [1, 2]\n")]
    [InlineData("approved_shared_lock_roots: /not/a/list\n")]
    [InlineData("approved_shared_lock_roots:\n  - 123\n")]
    [InlineData("approved_shared_lock_roots: [/a]\napproved_shared_lock_roots: [/b]\n")]
    [InlineData("sonar_mounts:\n  - endpoint: http://sonar\n    unknown: 1\n")]
    [InlineData("continuation:\n  managed_state_roots: {}\n  ci_export_roots: ['/e']\n  durable_lock_root: '/l'\n  runner_instance_id: r1\n  process_lease: 30s\n  max_handoff_bytes: 100\n  max_handoff_files: 1\n  max_handoff_file_bytes: 10\n  trusted_tool_roots: ['/t']\n")]
    [InlineData("continuation:\n  managed_state_roots: { a: '/s' }\n  ci_export_roots: ['/e']\n  durable_lock_root: '/l'\n  runner_instance_id: r1\n  process_lease: 0s\n  max_handoff_bytes: 100\n  max_handoff_files: 1\n  max_handoff_file_bytes: 10\n  trusted_tool_roots: ['/t']\n")]
    [InlineData("approved_shared_lock_roots:\n\t- /bad/tab\n")]
    [InlineData("approved_shared_lock_roots: &anchor [/a]\nmount_roots: *anchor\n")]
    [InlineData("approved_shared_lock_roots: [/unclosed\n")]
    public void SharedLockPolicyParserPython_RejectsMalformedOrUnknownPolicyFailClosed(string invalidYaml)
    {
        var script = ServerDirectRun.SharedLockPolicyParserPython + "\n" +
                     "import sys\n" +
                     "text = " + JsonSerializer.Serialize(invalidYaml) + "\n" +
                     "try:\n" +
                     "    parse_and_validate_host_policy(text, '/srv/v8-ci/policy.yaml')\n" +
                     "    sys.exit(0)\n" +
                     "except Exception as exc:\n" +
                     "    print(str(exc), file=sys.stderr)\n" +
                     "    sys.exit(2)\n";

        var (code, _, stderr) = RunPython(script);

        Assert.Equal(2, code);
        Assert.False(string.IsNullOrWhiteSpace(stderr));
    }

    [Fact]
    public void SharedLockEnvResolverPython_RejectsBadCiEnvValuesWithoutLeakingSecrets()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var envFile = Path.Combine(directory.FullName, "ci.env");
            File.WriteAllText(envFile,
                "BAD_WIN=C:\\secret_drive\\locks\n" +
                "BAD_REL=relative/secret_rel\n" +
                "GOOD_PATH=/srv/v8-ci/locks/db/\n" +
                "OTHER_SECRET=ultra_secret_password_123\n",
                Encoding.UTF8);

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.SharedLockInspectorPython + "\n" + """
                import json
                ci_values, ci_err = _load_ci_env_safe(p['envFile'])
                assert ci_err is None, ci_err
                res_win, diag_win = _resolve_request_path(
                    {'fieldPath': 'infobase.locks', 'envVarName': 'BAD_WIN', 'expandedPath': None},
                    {}, ci_values, p['envFile'])
                res_rel, diag_rel = _resolve_request_path(
                    {'fieldPath': 'report.publish.allure.locks', 'envVarName': 'BAD_REL', 'expandedPath': None},
                    {}, ci_values, p['envFile'])
                res_miss, diag_miss = _resolve_request_path(
                    {'fieldPath': 'infobase.locks', 'envVarName': 'MISSING_VAR', 'expandedPath': None},
                    {}, ci_values, p['envFile'])
                res_good, diag_good = _resolve_request_path(
                    {'fieldPath': 'infobase.locks', 'envVarName': 'GOOD_PATH', 'expandedPath': None},
                    {}, ci_values, p['envFile'])
                print(json.dumps({
                    'win': [res_win, diag_win],
                    'rel': [res_rel, diag_rel],
                    'miss': [res_miss, diag_miss],
                    'good': [res_good, diag_good]
                }, ensure_ascii=False))
                """;
            var full = "import json\np=json.loads(" + JsonSerializer.Serialize(JsonSerializer.Serialize(new { envFile })) + ")\n" + script;
            var (code, stdout, stderr) = RunPython(full);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            Assert.DoesNotContain("ultra_secret_password_123", stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("secret_drive", stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("secret_rel", stdout, StringComparison.Ordinal);

            using var doc = JsonDocument.Parse(stdout);
            var winDiag = doc.RootElement.GetProperty("win")[1];
            Assert.Equal("invalid_shared_path", winDiag.GetProperty("code").GetString());
            Assert.Contains("BAD_WIN", winDiag.GetProperty("pathDisplay").GetString());
            Assert.Contains("BAD_WIN", winDiag.GetProperty("reason").GetString());
            Assert.False(winDiag.GetProperty("fixable").GetBoolean());

            var missDiag = doc.RootElement.GetProperty("miss")[1];
            Assert.Equal("missing_env_var", missDiag.GetProperty("code").GetString());
            Assert.Contains("MISSING_VAR", missDiag.GetProperty("reason").GetString());

            Assert.Equal("/srv/v8-ci/locks/db", doc.RootElement.GetProperty("good")[0].GetString());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void SharedLockInspectorPython_MasksUnapprovedCiEnvPathsInChainCanonicalAndProtocolDiagnostics()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var envFile = Path.Combine(directory.FullName, "ci.env");
            File.WriteAllText(envFile,
                "SYM_VAR=/srv/secret_env_dir_xyz/sym\n" +
                "CANON_VAR=/srv/secret_env_dir_xyz/alias\n" +
                "PROTO_VAR=/srv/secret_env_dir_xyz/proto\n",
                Encoding.UTF8);

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.SharedLockPolicyParserPython + "\n" +
                         ServerDirectRun.SharedLockInspectorPython + "\n" + """
                import json, os, stat, types

                def fake_stat(mode, uid=1000, gid=2500, dev=1, ino=100):
                    return types.SimpleNamespace(st_mode=mode, st_uid=uid, st_gid=gid, st_dev=dev, st_ino=ino)

                _user_context = lambda: (1000, 'sshuser', 1000, {1000: ('sshuser', []), 2500: ('v8ci', ['sshuser'])})
                _owner_name = lambda u: 'sshuser'
                _group_name = lambda g: 'v8ci' if g == 2500 else str(g)
                _sudo_n_available = lambda: False
                _load_policy_preflight = lambda pp, sa: {
                    'ok': True, 'grantPolicyRead': False, 'fingerprint': 'a' * 64,
                    'approvedRoots': ['/srv/approved/only'], 'uid': 0, 'gid': 2500, 'mode': 0o640
                }

                # Scenario 1: chain symlink error from CI_ENV_FILE
                def lstat_sym(path):
                    if path == '/srv/secret_env_dir_xyz/sym':
                        return fake_stat(stat.S_IFLNK | 0o777)
                    return fake_stat(stat.S_IFDIR | 0o755)
                os.lstat = lstat_sym
                os.path.realpath = lambda path: path

                def capture(req_list):
                    p['requests'] = req_list
                    buf = []
                    orig_print = print
                    globals()['print'] = lambda *a, **kw: buf.append(' '.join(str(x) for x in a))
                    try:
                        inspect_shared_locks_main()
                    finally:
                        globals()['print'] = orig_print
                    return json.loads('\n'.join(buf))

                p['policyPath'] = '/srv/v8-ci/policy.yaml'
                p['ciEnvFile'] = p['envFile']
                p['localEnv'] = {}

                res_sym = capture([{'fieldPath': 'infobase.locks', 'envVarName': 'SYM_VAR', 'expandedPath': None}])

                # Scenario 2: non-canonical path from CI_ENV_FILE
                os.lstat = lambda path: fake_stat(stat.S_IFDIR | 0o2770)
                os.path.realpath = lambda path: '/srv/secret_env_dir_xyz/real_target' if path == '/srv/secret_env_dir_xyz/alias' else path
                res_canon = capture([{'fieldPath': 'infobase.locks', 'envVarName': 'CANON_VAR', 'expandedPath': None}])

                # Scenario 3: unapproved directory from CI_ENV_FILE with bad protocol file
                os.path.realpath = lambda path: path
                os.access = lambda path, mode: True
                class FakeEntry:
                    def __init__(self, name, path):
                        self.name = name
                        self.path = path
                class FakeScandir:
                    def __init__(self, entries): self.entries = entries
                    def __enter__(self): return iter(self.entries)
                    def __exit__(self, *a): pass
                os.scandir = lambda path: FakeScandir([FakeEntry('bad.lock', path + '/bad.lock')])
                def lstat_proto(path):
                    if path.endswith('/bad.lock'):
                        return fake_stat(stat.S_IFREG | 0o600, uid=2000)
                    return fake_stat(stat.S_IFDIR | 0o2770)
                os.lstat = lstat_proto
                res_proto = capture([{'fieldPath': 'infobase.locks', 'envVarName': 'PROTO_VAR', 'expandedPath': None}])

                out = json.dumps({'sym': res_sym, 'canon': res_canon, 'proto': res_proto}, ensure_ascii=False)
                assert 'secret_env_dir_xyz' not in out, 'LEAKED: ' + out
                assert 'real_target' not in out, 'LEAKED REAL TARGET: ' + out
                print(out)
                """;
            var full = "import json\np=json.loads(" + JsonSerializer.Serialize(JsonSerializer.Serialize(new { envFile })) + ")\n" + script;
            var (code, stdout, stderr) = RunPython(full);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);
            Assert.DoesNotContain("secret_env_dir_xyz", stdout, StringComparison.Ordinal);

            using var doc = JsonDocument.Parse(stdout);
            var symDiag = doc.RootElement.GetProperty("sym").GetProperty("diagnostics")[0];
            Assert.Equal("path_symlink", symDiag.GetProperty("code").GetString());
            Assert.Contains("${SYM_VAR} (CI_ENV_FILE)", symDiag.GetProperty("pathDisplay").GetString());
            Assert.Contains("${SYM_VAR} (CI_ENV_FILE)", symDiag.GetProperty("reason").GetString());

            var canonDiag = doc.RootElement.GetProperty("canon").GetProperty("diagnostics")[0];
            Assert.Equal("path_not_canonical", canonDiag.GetProperty("code").GetString());
            Assert.Contains("${CANON_VAR} (CI_ENV_FILE)", canonDiag.GetProperty("reason").GetString());

            var protoDiags = doc.RootElement.GetProperty("proto").GetProperty("diagnostics").EnumerateArray().ToArray();
            var protoDiag = Assert.Single(protoDiags, d => d.GetProperty("code").GetString() == "protocol_file_incompatible_mode");
            Assert.Contains("${PROTO_VAR} (CI_ENV_FILE)/bad.lock", protoDiag.GetProperty("pathDisplay").GetString());
            Assert.Contains("${PROTO_VAR} (CI_ENV_FILE)/bad.lock", protoDiag.GetProperty("reason").GetString());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void SharedLockInspectorPython_RejectsUncanonicalizablePolicyEntriesFailClosed()
    {
        var script = ServerDirectRun.EnvFileParserPython + "\n" +
                     ServerDirectRun.SharedLockPolicyParserPython + "\n" +
                     ServerDirectRun.SharedLockInspectorPython + "\n" + """
            import json, os, stat, types

            canon_empty, err_empty = _canonicalize_policy_entry('', '/srv/v8-ci')
            assert canon_empty is None and err_empty is not None
            canon_win, err_win = _canonicalize_policy_entry('C:\\bad\\path', '/srv/v8-ci')
            assert canon_win is None and err_win is not None

            def fake_stat(mode, uid=1000, gid=2500, dev=1, ino=100):
                return types.SimpleNamespace(st_mode=mode, st_uid=uid, st_gid=gid, st_dev=dev, st_ino=ino)

            _user_context = lambda: (1000, 'sshuser', 1000, {1000: ('sshuser', []), 2500: ('v8ci', ['sshuser'])})
            _owner_name = lambda u: 'sshuser'
            _group_name = lambda g: 'v8ci' if g == 2500 else str(g)
            _sudo_n_available = lambda: True
            _load_policy_preflight = lambda pp, sa: {
                'ok': True, 'grantPolicyRead': False, 'fingerprint': 'b' * 64,
                'approvedRoots': ['/srv/v8-ci/locks/db', ''], 'uid': 0, 'gid': 2500, 'mode': 0o640
            }
            os.lstat = lambda path: fake_stat(stat.S_IFDIR | 0o2770)
            os.path.realpath = lambda path: path
            os.access = lambda path, mode: True
            class EmptyScandir:
                def __enter__(self): return iter(())
                def __exit__(self, *a): pass
            os.scandir = lambda path: EmptyScandir()

            inspect_shared_locks_main()
            """;
        var payload = JsonSerializer.Serialize(new
        {
            policyPath = "/srv/v8-ci/policy.yaml",
            ciEnvFile = (string?)null,
            localEnv = new Dictionary<string, string>(),
            requests = new[] { new { fieldPath = "infobase.locks", targetKind = "database", expandedPath = "/srv/v8-ci/locks/db", envVarName = (string?)null, isDeferredServerEnv = false } }
        });
        var full = "import json\np=json.loads(" + JsonSerializer.Serialize(payload) + ")\n" + script;
        var (code, stdout, stderr) = RunPython(full);

        Assert.Equal(0, code);
        Assert.Equal("", stderr);
        using var doc = JsonDocument.Parse(stdout);
        Assert.Equal("Blocked", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("repairPlan").ValueKind);
        var diag = Assert.Single(doc.RootElement.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("policy_invalid", diag.GetProperty("code").GetString());
        Assert.False(diag.GetProperty("fixable").GetBoolean());
    }

    [Fact]
    public void SharedLockInspectorPython_RootWithMultipleGroupHints_Selects2770WithExplicitChoice()
    {
        var script = ServerDirectRun.SharedLockInspectorPython + "\n" + """
            import json, stat, types

            _group_name = lambda g: {2500: 'v8ci', 2501: 'ci-team'}.get(g, str(g))
            dir_stat = types.SimpleNamespace(st_mode=stat.S_IFDIR | 0o2770, st_uid=0, st_gid=2500)
            anc_stat = types.SimpleNamespace(st_mode=stat.S_IFDIR | 0o755, st_uid=0, st_gid=0)
            policy_info = {'uid': 0, 'gid': 2501}

            res = _determine_group_policy(0, 'root', 0, {0: ('root', ['root'])}, dir_stat, anc_stat, policy_info)
            print(json.dumps(res))
            """;
        var (code, stdout, stderr) = RunPython(script);

        Assert.Equal(0, code);
        Assert.Equal("", stderr);
        using var doc = JsonDocument.Parse(stdout);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("2770", doc.RootElement.GetProperty("targetMode").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("recommendedGroup").ValueKind);
        var names = doc.RootElement.GetProperty("candidates").EnumerateArray()
            .Select(c => c.GetProperty("name").GetString()!)
            .ToArray();
        Assert.Equal(["v8ci", "ci-team"], names);
    }

    [Fact]
    public async Task ApplySharedLockRepair_UsesRootPythonAndReverifiesAsNormalSshUser()
    {
        var calls = new List<(string Command, string? Stdin)>();
        var ssh = new FakeInspectSsh(req =>
        {
            calls.Add(req);
            if (calls.Count == 1)
            {
                var payload = ExtractPayload(req.StandardInput!);
                Assert.Equal("/srv/v8-ci/policy.yaml", payload.GetProperty("policyPath").GetString());
                Assert.Equal(new string('a', 64), payload.GetProperty("policyFingerprint").GetString());
                Assert.Equal("v8ci", payload.GetProperty("selectedGroup").GetString());
                return new ServerCommandResult(0, JsonSerializer.Serialize(new
                {
                    ok = true,
                    stale = false,
                    error = (string?)null,
                    completedActions = new[] { "Обновлена политика" },
                    pendingActions = Array.Empty<string>()
                }), "");
            }

            return new ServerCommandResult(0, JsonSerializer.Serialize(new
            {
                status = "Ready",
                confirmedApprovedRoots = new[] { "/srv/v8-ci/locks/db" },
                repairPlan = (object?)null,
                diagnostics = Array.Empty<object>()
            }), "");
        });

        var service = new ServerDirectRun(ssh, new ServerProfile { PolicyPath = "/srv/v8-ci/policy.yaml" }, @"C:\work\proj");
        var plan = CreateSampleRepairPlan();
        var requests = new[]
        {
            new SharedLockRequest(new JsonObject(), "infobase.locks", "database", "/srv/v8-ci/locks/db", "/srv/v8-ci/locks/db", null, false)
        };

        var result = await service.ApplySharedLockRepairAsync(
            plan,
            new SharedLockRepairApproval(Approved: true, SelectedGroupName: "v8ci"),
            requests,
            ciEnvFile: null,
            new Dictionary<string, string>(),
            default);

        Assert.Equal(2, calls.Count);
        Assert.Contains("sudo -n python3 -", calls[0].Command, StringComparison.Ordinal);
        Assert.Equal("python3 -", calls[1].Command);
        Assert.DoesNotContain("sudo", calls[1].Command, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SharedLockStatus.Ready, result.Status);
        Assert.Equal(["/srv/v8-ci/locks/db"], result.ConfirmedApprovedRoots);
    }

    [Fact]
    public async Task ApplySharedLockRepair_ThrowsIOException_WhenNonPrivilegedRecheckIsNotReady()
    {
        var calls = 0;
        var ssh = new FakeInspectSsh(_ =>
        {
            calls++;
            if (calls == 1)
            {
                return new ServerCommandResult(0, JsonSerializer.Serialize(new
                {
                    ok = true,
                    stale = false,
                    error = (string?)null,
                    completedActions = new[] { "Создан каталог" },
                    pendingActions = Array.Empty<string>()
                }), "");
            }

            return new ServerCommandResult(0, JsonSerializer.Serialize(new
            {
                status = "Blocked",
                confirmedApprovedRoots = Array.Empty<string>(),
                repairPlan = (object?)null,
                diagnostics = new[]
                {
                    new
                    {
                        code = "dir_access_denied",
                        fieldPath = "infobase.locks",
                        pathDisplay = "/srv/v8-ci/locks/db",
                        reason = "Обычный SSH-пользователь не имеет доступа к каталогу.",
                        fixable = false
                    }
                }
            }), "");
        });

        var service = new ServerDirectRun(ssh, new ServerProfile { PolicyPath = "/srv/v8-ci/policy.yaml" }, @"C:\work\proj");
        var requests = new[]
        {
            new SharedLockRequest(new JsonObject(), "infobase.locks", "database", "/srv/v8-ci/locks/db", "/srv/v8-ci/locks/db", null, false)
        };

        var ex = await Assert.ThrowsAsync<IOException>(() => service.ApplySharedLockRepairAsync(
            CreateSampleRepairPlan(),
            new SharedLockRepairApproval(Approved: true, SelectedGroupName: "v8ci"),
            requests,
            null,
            new Dictionary<string, string>(),
            default));

        Assert.Equal(2, calls);
        Assert.Contains("/srv/v8-ci/locks/db", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Обычный SSH-пользователь не имеет доступа", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplySharedLockRepair_RejectsStalePolicyFingerprint()
    {
        var calls = 0;
        var ssh = new FakeInspectSsh(_ =>
        {
            calls++;
            return new ServerCommandResult(0, JsonSerializer.Serialize(new
            {
                ok = false,
                stale = true,
                error = "План настройки устарел: файл политики изменился. Выполните повторную проверку.",
                completedActions = Array.Empty<string>(),
                pendingActions = new[] { "Обновление политики" }
            }), "");
        });

        var service = new ServerDirectRun(ssh, new ServerProfile { PolicyPath = "/srv/v8-ci/policy.yaml" }, @"C:\work\proj");
        var requests = new[]
        {
            new SharedLockRequest(new JsonObject(), "infobase.locks", "database", "/srv/v8-ci/locks/db", "/srv/v8-ci/locks/db", null, false)
        };

        var ex = await Assert.ThrowsAsync<IOException>(() => service.ApplySharedLockRepairAsync(
            CreateSampleRepairPlan(),
            new SharedLockRepairApproval(Approved: true, SelectedGroupName: "v8ci"),
            requests,
            null,
            new Dictionary<string, string>(),
            default));

        Assert.Equal(1, calls);
        Assert.Contains("повторн", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false, "v8ci")]
    [InlineData(true, null)]
    [InlineData(true, "")]
    [InlineData(true, "nonexistent")]
    [InlineData(true, "wheel")]
    public async Task ApplySharedLockRepair_ThrowsIfSelectedGroupInvalidOrApprovalMissing(bool approved, string? selectedGroup)
    {
        var ssh = new FakeInspectSsh(_ => throw new InvalidOperationException("SSH should not be called"));
        var service = new ServerDirectRun(ssh, new ServerProfile { PolicyPath = "/srv/v8-ci/policy.yaml" }, @"C:\work\proj");
        var plan = CreateSampleRepairPlan() with
        {
            RecommendedGroup = null,
            GroupCandidates = [new SharedLockGroupCandidate("v8ci", 1050), new SharedLockGroupCandidate("ci-team", 1051)]
        };
        var requests = new[]
        {
            new SharedLockRequest(new JsonObject(), "infobase.locks", "database", "/srv/v8-ci/locks/db", "/srv/v8-ci/locks/db", null, false)
        };

        await Assert.ThrowsAnyAsync<Exception>(() => service.ApplySharedLockRepairAsync(
            plan,
            new SharedLockRepairApproval(approved, selectedGroup),
            requests,
            null,
            new Dictionary<string, string>(),
            default));

        Assert.Equal(0, ssh.Calls);
    }

    [Fact]
    public void ApplySharedLockRepair_PreservesExistingPolicyFieldsAndNeverGrantsWriteToSshUser()
    {
        var repairScript = ServerDirectRun.SharedLockRepairScript;
        Assert.Contains("os.replace", repairScript, StringComparison.Ordinal);
        Assert.Contains("O_NOFOLLOW", repairScript, StringComparison.Ordinal);
        Assert.Contains("0o2770", repairScript, StringComparison.Ordinal);
        Assert.Contains("0o700", repairScript, StringComparison.Ordinal);
        Assert.DoesNotContain("os.walk", repairScript, StringComparison.Ordinal);

        var originalYaml = """
            sonar_mounts:
              - endpoint: "https://sonar.example"
                root: "/srv/sonar"
            resource_registry_root: /legacy/registry
            allowed_env:
              - CI_SERVER_VAR
              - ALLURE_TOKEN
            mount_roots:
              - /srv/v8-ci/work
            approved_shared_lock_roots:
              - locks/allure
            continuation:
              managed_state_roots:
                primary: "/srv/v8-ci"
              ci_export_roots:
                - "/srv/v8-ci/exports"
              durable_lock_root: "/srv/v8-ci/durable"
              runner_instance_id: runner-01
              process_lease: 45s
              max_handoff_bytes: 2097152
              max_handoff_files: 128
              max_handoff_file_bytes: 524288
              trusted_tool_roots:
                - "/srv/v8-ci/tools"
            """;

        var script = ServerDirectRun.SharedLockPolicyParserPython + "\n" +
                     ServerDirectRun.SharedLockRepairPython + "\n" + """
            import hashlib, io, json, os, stat, types

            orig_text = p['originalYaml']
            orig_bytes = orig_text.encode('utf-8')
            orig_fp = hashlib.sha256(orig_bytes).hexdigest()
            orig_doc = parse_and_validate_host_policy(orig_text, '/srv/v8-ci/policy.yaml')['document']

            # 1. Direct YAML update preserves every unrelated field and relative approved_shared_lock_roots entry
            updated_yaml = update_host_policy_yaml(orig_text, '/srv/v8-ci/policy.yaml', ['/srv/v8-ci/locks/db'])
            updated_doc = parse_and_validate_host_policy(updated_yaml, '/srv/v8-ci/policy.yaml')['document']
            assert updated_doc['sonar_mounts'] == orig_doc['sonar_mounts']
            assert updated_doc['resource_registry_root'] == orig_doc['resource_registry_root']
            assert updated_doc['allowed_env'] == orig_doc['allowed_env']
            assert updated_doc['mount_roots'] == orig_doc['mount_roots']
            assert updated_doc['continuation'] == orig_doc['continuation']
            assert updated_doc['approved_shared_lock_roots'] == ['locks/allure', '/srv/v8-ci/locks/db']

            # 2. In-memory POSIX VFS simulation for execute_shared_lock_repair
            def make_vfs():
                return {
                    '/': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 1},
                    '/srv': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 2},
                    '/srv/v8-ci': {'type': 'dir', 'uid': 0, 'gid': 2500, 'mode': 0o750, 'dev': 1, 'ino': 3},
                    '/srv/v8-ci/policy.yaml': {'type': 'file', 'uid': 0, 'gid': 0, 'mode': 0o600, 'dev': 1, 'ino': 10, 'data': orig_bytes},
                    '/srv/v8-ci/existing': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 20},
                    '/srv/v8-ci/existing/deadbeef.lock': {'type': 'file', 'uid': 1000, 'gid': 2500, 'mode': 0o660, 'dev': 1, 'ino': 21, 'data': b''},
                }

            vfs = make_vfs()
            next_ino = [100]
            fd_table = {}
            next_fd = [10]
            chmod_log = []
            chown_log = []
            unlink_log = []

            def resolve_node(path, dir_fd=None):
                if dir_fd is not None:
                    base = fd_table[dir_fd]['path']
                    return base.rstrip('/') + '/' + path if base != '/' else '/' + path
                return path

            def fake_lstat(path):
                if path not in vfs:
                    raise FileNotFoundError(2, 'No such file or directory', path)
                n = vfs[path]
                kind = {'dir': stat.S_IFDIR, 'file': stat.S_IFREG, 'link': stat.S_IFLNK}[n['type']]
                return types.SimpleNamespace(
                    st_mode=kind | n['mode'], st_uid=n['uid'], st_gid=n['gid'],
                    st_dev=n['dev'], st_ino=n['ino'], st_size=len(n.get('data', b'')))

            def fake_open(path, flags, mode=0o777, dir_fd=None):
                full = resolve_node(path, dir_fd)
                is_creat = bool(flags & os.O_CREAT)
                is_excl = bool(flags & os.O_EXCL)
                if is_creat:
                    if is_excl and full in vfs:
                        raise FileExistsError(17, 'File exists', full)
                    next_ino[0] += 1
                    vfs[full] = {'type': 'file', 'uid': 0, 'gid': 0, 'mode': mode & 0o777, 'dev': 1, 'ino': next_ino[0], 'data': b''}
                else:
                    if full not in vfs:
                        raise FileNotFoundError(2, 'No such file or directory', full)
                    if vfs[full]['type'] == 'link':
                        raise OSError(40, 'Too many levels of symbolic links', full)
                fd = next_fd[0]
                next_fd[0] += 1
                fd_table[fd] = {'path': full}
                return fd

            def fake_fdopen(fd, mode='r'):
                node = vfs[fd_table[fd]['path']]
                bio = io.BytesIO(node['data'])
                orig_close = bio.close
                bio.fileno = lambda: fd
                bio.close = lambda: (fd_table.pop(fd, None), orig_close())
                return bio

            def fake_write(fd, data):
                node = vfs[fd_table[fd]['path']]
                b = bytes(data)
                node['data'] += b
                return len(b)

            def fake_fstat(fd):
                return fake_lstat(fd_table[fd]['path'])

            def fake_fchown(fd, uid, gid):
                p_item = fd_table[fd]['path']
                vfs[p_item]['uid'] = uid
                vfs[p_item]['gid'] = gid
                chown_log.append((p_item, uid, gid))

            def fake_fchmod(fd, mode):
                p_item = fd_table[fd]['path']
                vfs[p_item]['mode'] = mode
                chmod_log.append((p_item, mode))

            def fake_close(fd):
                fd_table.pop(fd, None)

            def fake_mkdir(path, mode=0o777, dir_fd=None):
                full = resolve_node(path, dir_fd)
                if full in vfs:
                    raise FileExistsError(17, 'File exists', full)
                next_ino[0] += 1
                vfs[full] = {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': mode & 0o777, 'dev': 1, 'ino': next_ino[0]}

            def fake_replace(src, dst, src_dir_fd=None, dst_dir_fd=None):
                s = resolve_node(src, src_dir_fd)
                d = resolve_node(dst, dst_dir_fd)
                vfs[d] = vfs.pop(s)

            def fake_unlink(path, dir_fd=None):
                full = resolve_node(path, dir_fd)
                unlink_log.append(full)
                vfs.pop(full, None)

            class FakeEntry:
                def __init__(self, name, path):
                    self.name = name
                    self.path = path
            class FakeScandir:
                def __init__(self, entries): self.entries = entries
                def __enter__(self): return iter(self.entries)
                def __exit__(self, *a): pass
            def fake_scandir(path):
                prefix = path.rstrip('/') + '/'
                children = []
                for k in sorted(vfs.keys()):
                    if k.startswith(prefix) and '/' not in k[len(prefix):]:
                        children.append(FakeEntry(k[len(prefix):], k))
                return FakeScandir(children)

            os.lstat = fake_lstat
            os.open = fake_open
            os.fdopen = fake_fdopen
            os.write = fake_write
            os.fstat = fake_fstat
            os.fchown = fake_fchown
            os.fchmod = fake_fchmod
            os.close = fake_close
            os.fsync = lambda fd: None
            os.mkdir = fake_mkdir
            os.replace = fake_replace
            os.unlink = fake_unlink
            os.scandir = fake_scandir
            os.path.realpath = lambda path: path
            os.geteuid = lambda: 0
            import sys as _sys
            _sys.modules['fcntl'] = types.SimpleNamespace(LOCK_EX=2, LOCK_UN=8, flock=lambda fd, op: None)
            _lookup_user = lambda u: (1000, 1000)
            _lookup_group = lambda g: (2500, ['ci_operator'])

            base_plan = {
                'policyPath': '/srv/v8-ci/policy.yaml',
                'policyFingerprint': orig_fp,
                'sshUser': 'ci_operator',
                'approvedRootsToAdd': ['/srv/v8-ci/locks/db', '/srv/v8-ci/existing'],
                'directoriesToPrepare': [
                    {
                        'path': '/srv/v8-ci/locks/db',
                        'exists': False,
                        'targetMode': '2770',
                        'segmentsToCreate': ['/srv/v8-ci/locks', '/srv/v8-ci/locks/db'],
                        'existingIdentity': None
                    },
                    {
                        'path': '/srv/v8-ci/existing',
                        'exists': True,
                        'targetMode': '2770',
                        'segmentsToCreate': [],
                        'existingIdentity': '1:20'
                    }
                ],
                'grantPolicyRead': True,
                'recommendedGroup': 'v8ci',
                'groupCandidates': [{'name': 'v8ci', 'gid': 2500}],
                'selectedGroup': 'v8ci'
            }

            # Case A: Stale fingerprint leaves VFS completely untouched
            stale_fp_plan = dict(base_plan, policyFingerprint='f' * 64)
            res_stale_fp = execute_shared_lock_repair(stale_fp_plan)
            assert res_stale_fp['ok'] is False and res_stale_fp['stale'] is True
            assert vfs['/srv/v8-ci/policy.yaml']['data'] == orig_bytes
            assert '/srv/v8-ci/locks' not in vfs

            # Case B: Foreign 0600 protocol file blocks before any mutation
            vfs['/srv/v8-ci/existing/foreign.lock'] = {'type': 'file', 'uid': 2000, 'gid': 2000, 'mode': 0o600, 'dev': 1, 'ino': 22, 'data': b''}
            res_foreign = execute_shared_lock_repair(base_plan)
            assert res_foreign['ok'] is False and res_foreign['stale'] is True
            assert vfs['/srv/v8-ci/policy.yaml']['data'] == orig_bytes
            assert '/srv/v8-ci/locks' not in vfs
            vfs.pop('/srv/v8-ci/existing/foreign.lock')

            # Case C: Symlink in directory path blocks before any mutation
            vfs['/srv/v8-ci/locks'] = {'type': 'link', 'uid': 0, 'gid': 0, 'mode': 0o777, 'dev': 1, 'ino': 23}
            res_sym = execute_shared_lock_repair(base_plan)
            assert res_sym['ok'] is False and res_sym['stale'] is True
            assert vfs['/srv/v8-ci/policy.yaml']['data'] == orig_bytes
            vfs.pop('/srv/v8-ci/locks')

            # Case D: Successful repair
            res_ok = execute_shared_lock_repair(base_plan)
            assert res_ok['ok'] is True, res_ok
            assert res_ok['pendingActions'] == []
            assert len(res_ok['completedActions']) == 5

            # Policy has preserved fields + new roots + safe mode (0640: read for group, NO g+w, NO o+rwx)
            pol_node = vfs['/srv/v8-ci/policy.yaml']
            assert (pol_node['mode'] & 0o027) == 0, f'Unsafe policy mode: {oct(pol_node["mode"])}'
            assert (pol_node['mode'] & 0o040) == 0o040
            assert pol_node['gid'] == 2500
            reparsed_pol = parse_and_validate_host_policy(pol_node['data'].decode('utf-8'), '/srv/v8-ci/policy.yaml')['document']
            assert reparsed_pol['continuation'] == orig_doc['continuation']
            assert reparsed_pol['sonar_mounts'] == orig_doc['sonar_mounts']
            assert reparsed_pol['allowed_env'] == orig_doc['allowed_env']
            assert reparsed_pol['mount_roots'] == orig_doc['mount_roots']
            assert reparsed_pol['approved_shared_lock_roots'] == ['locks/allure', '/srv/v8-ci/locks/db', '/srv/v8-ci/existing']

            # Directories got 2770 + group 2500; existing .lock file untouched and never chmodded/unlinked
            for d in ['/srv/v8-ci/locks', '/srv/v8-ci/locks/db', '/srv/v8-ci/existing']:
                assert vfs[d]['mode'] == 0o2770
                assert vfs[d]['gid'] == 2500
            assert vfs['/srv/v8-ci/existing/deadbeef.lock']['mode'] == 0o660
            assert all(not p_item.endswith('.lock') for p_item, _ in chmod_log)
            assert all(not p_item.endswith('.lock') for p_item in unlink_log)

            # Case E: Single-user 0700 mode sets uid/gid to ssh_user and mode 0700
            vfs2 = make_vfs()
            vfs.clear()
            vfs.update(vfs2)
            single_plan = {
                'policyPath': '/srv/v8-ci/policy.yaml',
                'policyFingerprint': orig_fp,
                'sshUser': 'ci_operator',
                'approvedRootsToAdd': ['/srv/v8-ci/locks/solo'],
                'directoriesToPrepare': [
                    {
                        'path': '/srv/v8-ci/locks/solo',
                        'exists': False,
                        'targetMode': '0700',
                        'segmentsToCreate': ['/srv/v8-ci/locks', '/srv/v8-ci/locks/solo'],
                        'existingIdentity': None
                    }
                ],
                'grantPolicyRead': False,
                'recommendedGroup': None,
                'groupCandidates': [],
                'selectedGroup': None
            }
            res_solo = execute_shared_lock_repair(single_plan)
            assert res_solo['ok'] is True, res_solo
            assert vfs['/srv/v8-ci/locks']['mode'] == 0o700
            assert vfs['/srv/v8-ci/locks']['uid'] == 1000
            assert vfs['/srv/v8-ci/locks/solo']['mode'] == 0o700
            assert vfs['/srv/v8-ci/locks/solo']['uid'] == 1000

            # Case F: Partial failure stops without deleting already-created directories and reports completed vs pending
            vfs.clear()
            vfs.update(make_vfs())
            orig_mkdir = os.mkdir
            def failing_mkdir(path, mode=0o777, dir_fd=None):
                if path == 'db':
                    raise PermissionError(13, 'Simulated disk failure')
                return orig_mkdir(path, mode, dir_fd=dir_fd)
            os.mkdir = failing_mkdir
            res_partial = execute_shared_lock_repair(base_plan)
            assert res_partial['ok'] is False and res_partial['stale'] is False
            assert '/srv/v8-ci/locks' in vfs  # No dangerous rollback
            assert len(res_partial['completedActions']) == 3  # policy update + grant read + /srv/v8-ci/locks
            assert len(res_partial['pendingActions']) == 2    # /srv/v8-ci/locks/db + /srv/v8-ci/existing

            print(json.dumps({'ok': True}))
            """;
        var full = "import json\np=json.loads(" + JsonSerializer.Serialize(JsonSerializer.Serialize(new { originalYaml })) + ")\n" + script;
        var (code, stdout, stderr) = RunPython(full);

        Assert.Equal(0, code);
        Assert.Equal("", stderr);
        using var doc = JsonDocument.Parse(stdout);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void ConfirmDialog_BuildsSummaryWithHostPortUserPolicyDiagnosticsRootsDirsAndWarnings()
    {
        var profile = new ServerProfile
        {
            Host = "ci-linux.example.local",
            Port = 2222,
            Username = "ci_operator",
            PolicyPath = "/srv/v8-ci/policy.yaml"
        };
        var groupPlan = CreateSampleRepairPlan() with
        {
            DirectoriesToPrepare =
            [
                new SharedLockDirectoryPlan(
                    Path: "/srv/v8-ci/locks/db",
                    Exists: false,
                    CurrentOwner: null,
                    CurrentGroup: null,
                    CurrentMode: null,
                    TargetMode: "2770",
                    TargetGroup: "v8ci",
                    SegmentsToCreate: ["/srv/v8-ci/locks", "/srv/v8-ci/locks/db"],
                    ExistingIdentity: null),
                new SharedLockDirectoryPlan(
                    Path: "/srv/v8-ci/locks/allure",
                    Exists: true,
                    CurrentOwner: "root",
                    CurrentGroup: "root",
                    CurrentMode: "0755",
                    TargetMode: "2770",
                    TargetGroup: "v8ci",
                    SegmentsToCreate: [],
                    ExistingIdentity: "1:20")
            ],
            Diagnostics =
            [
                new SharedLockDiagnostic("root_not_approved", "infobase.locks", "/srv/v8-ci/locks/db", "Не разрешён в политике.", true),
                new SharedLockDiagnostic("dir_bad_mode", "report.publish.allure.locks", "/srv/v8-ci/locks/allure", "Каталог имеет режим 0755 вместо 2770.", true)
            ]
        };

        var groupModel = SharedLockRepairDialogModel.Build(profile, groupPlan);

        Assert.Equal("ci-linux.example.local:2222", groupModel.ServerEndpoint);
        Assert.Equal("ci_operator", groupModel.SshUser);
        Assert.Equal("/srv/v8-ci/policy.yaml", groupModel.PolicyPath);
        Assert.Contains(groupModel.DiagnosticLines, line => line.Contains("infobase.locks", StringComparison.Ordinal) && line.Contains("/srv/v8-ci/locks/db", StringComparison.Ordinal) && line.Contains("Не разрешён", StringComparison.Ordinal));
        Assert.Contains(groupModel.DiagnosticLines, line => line.Contains("report.publish.allure.locks", StringComparison.Ordinal) && line.Contains("0755", StringComparison.Ordinal));
        Assert.Equal(["/srv/v8-ci/locks/db"], groupModel.ApprovedRootsToAdd);
        Assert.Equal(2, groupModel.Directories.Length);
        Assert.Contains("/srv/v8-ci/locks", groupModel.Directories[0].SegmentsToCreate);
        Assert.Contains("2770", groupModel.Directories[0].TargetStateText, StringComparison.Ordinal);
        Assert.Contains("v8ci", groupModel.Directories[0].TargetStateText, StringComparison.Ordinal);
        Assert.Contains("0755", groupModel.Directories[1].CurrentStateText, StringComparison.Ordinal);
        Assert.Contains("root", groupModel.Directories[1].CurrentStateText, StringComparison.Ordinal);
        Assert.Contains("2770", groupModel.Directories[1].TargetStateText, StringComparison.Ordinal);
        Assert.Contains("чтени", groupModel.PolicyReadSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("без права записи", groupModel.PolicyReadSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sudo -n", groupModel.PrivilegeEscalationSummary, StringComparison.Ordinal);
        Assert.Contains("0600", groupModel.ForeignLockFilesWarning, StringComparison.Ordinal);
        Assert.Contains("не изменяются", groupModel.ForeignLockFilesWarning, StringComparison.OrdinalIgnoreCase);
        Assert.Null(groupModel.SingleUserWarning);

        var singleUserPlan = groupPlan with
        {
            DirectoriesToPrepare =
            [
                new SharedLockDirectoryPlan(
                    Path: "/srv/v8-ci/locks/solo",
                    Exists: false,
                    CurrentOwner: null,
                    CurrentGroup: null,
                    CurrentMode: null,
                    TargetMode: "0700",
                    TargetGroup: null,
                    SegmentsToCreate: ["/srv/v8-ci/locks/solo"],
                    ExistingIdentity: null)
            ],
            GrantPolicyRead = false,
            RequiresPrivilegeEscalation = false,
            RecommendedGroup = null,
            GroupCandidates = []
        };

        var singleModel = SharedLockRepairDialogModel.Build(profile, singleUserPlan);
        Assert.NotNull(singleModel.SingleUserWarning);
        Assert.Contains("0700", singleModel.SingleUserWarning!, StringComparison.Ordinal);
        Assert.Contains("текущему", singleModel.SingleUserWarning!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("не предоставляется", singleModel.PolicyReadSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConfirmDialog_StaleGenerationCancelsLaunchWithoutRepair()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "src"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "version: 2\n" +
                "profiles: {server: {executor: {type: local}, infobase: {type: server, locks: {mode: shared, root: '/srv/v8-ci/locks/db'}}}}\n" +
                "pipelines: {ci: [v8.prepare]}\n");

            var sshCalls = new List<string>();
            var ssh = new FakeInspectSsh(req =>
            {
                if (req.Command == "python3 -" && (req.StandardInput?.Contains("inspect_shared_locks_main", StringComparison.Ordinal) == true))
                {
                    sshCalls.Add("inspect-shared");
                    return new ServerCommandResult(0, JsonSerializer.Serialize(new
                    {
                        status = "Fixable",
                        confirmedApprovedRoots = Array.Empty<string>(),
                        repairPlan = CreateSampleRepairPlan(),
                        diagnostics = CreateSampleRepairPlan().Diagnostics
                    }), "");
                }

                sshCalls.Add(req.Command);
                throw new InvalidOperationException($"Unexpected SSH call after stale/cancel: {req.Command}");
            });

            var service = new ServerDirectRun(ssh, new ServerProfile { Host = "ci.local", Port = 22, Username = "ci_operator", PolicyPath = "/srv/v8-ci/policy.yaml" }, directory.FullName);

            // Case 1: Stale before dialog opens -> dialog is never shown and StartAsync cancels
            var promptCalls = 0;
            await Assert.ThrowsAsync<OperationCanceledException>(() => service.StartAsync(
                new(directory.FullName, config, "ci", "server", null, new Dictionary<string, string>(), "ci:ready"),
                default,
                confirmSharedLockRepair: (plan, ct) => SharedLockRepairDialog.ConfirmWithStalenessGuardAsync(
                    plan,
                    isCurrent: () => false,
                    (_, _) => { promptCalls++; return Task.FromResult(new SharedLockRepairApproval(true, "v8ci")); },
                    ct)));
            Assert.Equal(0, promptCalls);
            Assert.Equal(["inspect-shared"], sshCalls);

            // Case 2: Context becomes stale while waiting for user confirmation -> Approved overridden to false, no repair
            var stillCurrent = true;
            await Assert.ThrowsAsync<OperationCanceledException>(() => service.StartAsync(
                new(directory.FullName, config, "ci", "server", null, new Dictionary<string, string>(), "ci:ready"),
                default,
                confirmSharedLockRepair: (plan, ct) => SharedLockRepairDialog.ConfirmWithStalenessGuardAsync(
                    plan,
                    isCurrent: () => stillCurrent,
                    (_, _) =>
                    {
                        stillCurrent = false;
                        return Task.FromResult(new SharedLockRepairApproval(true, "v8ci"));
                    },
                    ct)));
            Assert.Equal(["inspect-shared", "inspect-shared"], sshCalls);

            // Case 3: CancellationToken triggered while waiting for confirmation -> Approved overridden to false, no repair
            using var cts = new CancellationTokenSource();
            await Assert.ThrowsAsync<OperationCanceledException>(() => service.StartAsync(
                new(directory.FullName, config, "ci", "server", null, new Dictionary<string, string>(), "ci:ready"),
                cts.Token,
                confirmSharedLockRepair: (plan, ct) => SharedLockRepairDialog.ConfirmWithStalenessGuardAsync(
                    plan,
                    isCurrent: () => true,
                    (_, _) =>
                    {
                        cts.Cancel();
                        return Task.FromResult(new SharedLockRepairApproval(true, "v8ci"));
                    },
                    ct)));
            Assert.Equal(["inspect-shared", "inspect-shared", "inspect-shared"], sshCalls);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void ConfirmDialog_MultipleGroupsRequiresExplicitSelection()
    {
        Sta.Run(() =>
        {
            var profile = new ServerProfile
            {
                Host = "ci-linux.example.local",
                Port = 22,
                Username = "ci_operator",
                PolicyPath = "/srv/v8-ci/policy.yaml"
            };
            var multiGroupPlan = CreateSampleRepairPlan() with
            {
                RecommendedGroup = null,
                GroupCandidates =
                [
                    new SharedLockGroupCandidate("v8ci", 1050),
                    new SharedLockGroupCandidate("ci-team", 1051)
                ]
            };

            // 1. Multiple candidates without RecommendedGroup require explicit selection before confirm is enabled
            var confirmDialog = new SharedLockRepairDialog(profile, multiGroupPlan)
            {
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            Assert.Equal(Visibility.Visible, confirmDialog.GroupSelector.Visibility);
            Assert.False(confirmDialog.ConfirmButton.IsEnabled);
            Assert.True(confirmDialog.ConfirmButton.IsDefault);
            Assert.True(confirmDialog.CancelButton.IsCancel);
            Assert.Equal("Настроить и запустить", confirmDialog.ConfirmButton.Content);
            Assert.Equal("Отмена", confirmDialog.CancelButton.Content);

            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                confirmDialog.GroupSelector.SelectedIndex = 1;
                Assert.True(confirmDialog.ConfirmButton.IsEnabled);
                confirmDialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            var approved = confirmDialog.ShowForApproval();
            Assert.True(approved.Approved);
            Assert.Equal("ci-team", approved.SelectedGroupName);

            // 2. Clicking Cancel returns Approved = false
            var cancelDialog = new SharedLockRepairDialog(profile, multiGroupPlan)
            {
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                cancelDialog.GroupSelector.SelectedIndex = 0;
                cancelDialog.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            var cancelled = cancelDialog.ShowForApproval();
            Assert.False(cancelled.Approved);

            // 3. Closing the window returns Approved = false
            var closeDialog = new SharedLockRepairDialog(profile, multiGroupPlan)
            {
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(closeDialog.Close));
            var closed = closeDialog.ShowForApproval();
            Assert.False(closed.Approved);

            // 4. Multiple candidates with RecommendedGroup pre-selects it
            var recommendedPlan = multiGroupPlan with { RecommendedGroup = "v8ci" };
            var recommendedDialog = new SharedLockRepairDialog(profile, recommendedPlan)
            {
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            Assert.Equal(Visibility.Visible, recommendedDialog.GroupSelector.Visibility);
            Assert.True(recommendedDialog.ConfirmButton.IsEnabled);
            Assert.Equal("v8ci", Assert.IsType<SharedLockGroupOption>(recommendedDialog.GroupSelector.SelectedItem).Name);
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                recommendedDialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            var recommendedApproved = recommendedDialog.ShowForApproval();
            Assert.True(recommendedApproved.Approved);
            Assert.Equal("v8ci", recommendedApproved.SelectedGroupName);

            // 5. Single candidate hides selector and pre-selects RecommendedGroup
            var singleGroupDialog = new SharedLockRepairDialog(profile, CreateSampleRepairPlan())
            {
                Left = -20000,
                Top = -20000,
                ShowInTaskbar = false,
                ShowActivated = false
            };
            Assert.Equal(Visibility.Collapsed, singleGroupDialog.GroupSelector.Visibility);
            Assert.True(singleGroupDialog.ConfirmButton.IsEnabled);
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                singleGroupDialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            var singleApproved = singleGroupDialog.ShowForApproval();
            Assert.True(singleApproved.Approved);
            Assert.Equal("v8ci", singleApproved.SelectedGroupName);
        });
    }

    [Fact]
    public async Task ConfirmDialog_DirectRunsViewLaunchShowsModalAndCancelsCleanly()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var projectPath = Path.Combine(root, "project");
            Directory.CreateDirectory(Path.Combine(projectPath, "src"));
            await File.WriteAllTextAsync(Path.Combine(projectPath, "v8project.yaml"), "source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var configPath = Path.Combine(projectPath, "v8ci.yaml");
            await File.WriteAllTextAsync(configPath,
                "version: 2\n" +
                "project: v8project.yaml\n" +
                "default_profile: server\n" +
                "default_pipeline: ci\n" +
                "profiles: {server: {executor: {type: local}, infobase: {type: server, locks: {mode: shared, root: '/srv/v8-ci/locks/db'}}}}\n" +
                "pipelines: {ci: [v8.prepare]}\n");

            await Sta.RunAsync(async () =>
            {
                var imageId = "sha256:" + new string('a', 64);
                var image = new ServerImage("ci:ready", imageId, [], IsCiImage: true);
                var projectRef = ProjectCatalog.Resolve(projectPath);
                var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "settings"));
                Assert.True(await shell.SelectProjectAsync(projectRef, default));

                var projectKey = LocalProjectKey.From(shell.Documents!);
                var profile = new ServerProfile
                {
                    Host = "ci-linux.example.local",
                    Port = 22,
                    Username = "ci_operator",
                    PolicyPath = "/srv/v8-ci/policy.yaml",
                    WorkingImage = "ci:ready"
                };
                profile = ServerRunImages.WithSelection(profile, projectKey, "ci:ready", imageId);
                profile = ServerRunImages.WithApproval(profile, projectKey, image, edtChecked: true);

                var sshCalls = new List<string>();
                var ssh = new FakeInspectSsh(req =>
                {
                    if (req.Command.StartsWith("docker image ls", StringComparison.Ordinal))
                    {
                        sshCalls.Add("image-ls");
                        return new ServerCommandResult(0, $"ci\tready\t{imageId}\t<none>\t100\t2026-01-01T00:00:00Z\n", "");
                    }
                    if (req.Command.StartsWith("docker image inspect", StringComparison.Ordinal))
                    {
                        sshCalls.Add("image-inspect");
                        return new ServerCommandResult(0, $"{imageId}\t{{}}\tnull\n", "");
                    }
                    if (req.Command == "python3 -" && req.StandardInput?.Contains("inspect_shared_locks_main", StringComparison.Ordinal) == true)
                    {
                        sshCalls.Add("inspect-shared");
                        return new ServerCommandResult(0, JsonSerializer.Serialize(new
                        {
                            status = "Fixable",
                            confirmedApprovedRoots = Array.Empty<string>(),
                            repairPlan = CreateSampleRepairPlan(),
                            diagnostics = CreateSampleRepairPlan().Diagnostics
                        }), "");
                    }
                    if (req.Command == "python3 -")
                    {
                        sshCalls.Add("list");
                        return new ServerCommandResult(0, "[]", "");
                    }

                    sshCalls.Add(req.Command);
                    throw new InvalidOperationException($"Unexpected SSH call: {req.Command}");
                });

                shell.OpenRemoteSection(new RemoteWorkspace(profile, ssh, default), 7);
                var view = new DirectRunsView { DataContext = shell };
                var window = new Window
                {
                    Content = view,
                    Width = 1000,
                    Height = 700,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Left = -20000,
                    Top = -20000,
                    WindowStartupLocation = WindowStartupLocation.Manual
                };
                window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Controls.xaml", UriKind.Relative) });
                try
                {
                    window.Show();
                    var startButton = Assert.IsType<Button>(view.FindName("StartButton"));
                    var statusText = Assert.IsType<TextBlock>(view.FindName("Status"));
                    for (var i = 0; i < 60 && !startButton.IsEnabled; i++)
                        await Task.Delay(25);
                    var choicesVm = typeof(DirectRunsView).GetField("choices", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(view) as RunViewModel;
                    var imagesCombo = Assert.IsType<ComboBox>(view.FindName("Images"));
                    Assert.True(startButton.IsEnabled, $"Status={statusText.Text}; Calls={string.Join(",", sshCalls)}; Pipe={choicesVm?.SelectedPipeline}; Prof={choicesVm?.SelectedProfile?.Name}; Img={imagesCombo.SelectedItem}; Cnt={imagesCombo.Items.Count}");

                    var modalSeen = false;
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                    timer.Tick += (_, _) =>
                    {
                        var dialog = Application.Current?.Windows.OfType<SharedLockRepairDialog>().FirstOrDefault()
                            ?? window.OwnedWindows.OfType<SharedLockRepairDialog>().FirstOrDefault();
                        if (dialog is null) return;
                        modalSeen = true;
                        timer.Stop();
                        dialog.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    };
                    timer.Start();

                    startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for (var i = 0; i < 60 && !modalSeen; i++)
                        await Task.Delay(25);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    timer.Stop();

                    Assert.True(modalSeen);
                    Assert.Equal("Настройка общих блокировок отменена; сервер не изменён.", statusText.Text);
                    Assert.Equal(Visibility.Visible, statusText.Visibility);
                    Assert.DoesNotContain(sshCalls, c => c.Contains("sudo", StringComparison.OrdinalIgnoreCase));
                    Assert.Contains("inspect-shared", sshCalls);
                }
                finally { window.Close(); }
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SharedLockRepairPython_Preserves0644PolicyPermissions_WhenGrantPolicyReadIsFalse()
    {
        var harness = $$"""
import errno, hashlib, io, os, stat, types

{{ServerDirectRun.EnvFileParserPython}}
{{ServerDirectRun.SharedLockPolicyParserPython}}
{{ServerDirectRun.SharedLockRepairPython}}

orig_bytes = b'allowed_env: [CI]\nmount_roots: [/work]\napproved_shared_lock_roots: []\n'
fp = hashlib.sha256(orig_bytes).hexdigest()
vfs = {
    '/': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 1},
    '/srv': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 2},
    '/srv/v8-ci': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 3},
    '/srv/v8-ci/policy.yaml': {'type': 'file', 'uid': 0, 'gid': 0, 'mode': 0o644, 'dev': 1, 'ino': 10, 'data': orig_bytes},
}
next_ino = [100]; fd_table = {}; next_fd = [10]
def resolve_node(path, dir_fd=None):
    if dir_fd is not None:
        base = fd_table[dir_fd]['path']
        return base.rstrip('/') + '/' + path if base != '/' else '/' + path
    return path
def fake_lstat(path):
    if path not in vfs: raise FileNotFoundError(2, 'No such file or directory', path)
    n = vfs[path]
    kind = {'dir': stat.S_IFDIR, 'file': stat.S_IFREG}[n['type']]
    return types.SimpleNamespace(st_mode=kind | n['mode'], st_uid=n['uid'], st_gid=n['gid'], st_dev=n['dev'], st_ino=n['ino'], st_size=len(n.get('data', b'')))
def fake_open(path, flags, mode=0o777, dir_fd=None):
    full = resolve_node(path, dir_fd)
    if flags & os.O_CREAT:
        if (flags & os.O_EXCL) and full in vfs: raise FileExistsError(17, 'File exists', full)
        next_ino[0] += 1
        vfs[full] = {'type': 'file', 'uid': 0, 'gid': 0, 'mode': mode & 0o777, 'dev': 1, 'ino': next_ino[0], 'data': b''}
    elif full not in vfs:
        raise FileNotFoundError(2, 'No such file or directory', full)
    fd = next_fd[0]; next_fd[0] += 1; fd_table[fd] = {'path': full}; return fd
def fake_fdopen(fd, mode='r'):
    bio = io.BytesIO(vfs[fd_table[fd]['path']]['data'])
    orig_close = bio.close; bio.fileno = lambda: fd; bio.close = lambda: (fd_table.pop(fd, None), orig_close()) and None; return bio

os.lstat = fake_lstat
os.open = fake_open
os.fdopen = fake_fdopen
os.write = lambda fd, data: (vfs[fd_table[fd]['path']].__setitem__('data', vfs[fd_table[fd]['path']]['data'] + bytes(data)), len(data))[1]
os.fstat = lambda fd: fake_lstat(fd_table[fd]['path'])
os.fchown = lambda fd, u, g: vfs[fd_table[fd]['path']].update({'uid': u, 'gid': g})
os.fchmod = lambda fd, m: vfs[fd_table[fd]['path']].update({'mode': m})
os.close = lambda fd: fd_table.pop(fd, None)
os.fsync = lambda fd: None
os.replace = lambda s, d, src_dir_fd=None, dst_dir_fd=None: vfs.__setitem__(resolve_node(d, dst_dir_fd), vfs.pop(resolve_node(s, src_dir_fd)))
os.unlink = lambda p, dir_fd=None: vfs.pop(resolve_node(p, dir_fd), None)
os.path.realpath = lambda p: p
os.geteuid = lambda: 0
import sys as _sys
_sys.modules['fcntl'] = types.SimpleNamespace(LOCK_EX=2, LOCK_UN=8, flock=lambda fd, op: None)
os.listxattr = lambda fd: []
_lookup_user = lambda u: (1000, 1000)

res = execute_shared_lock_repair({
    'policyPath': '/srv/v8-ci/policy.yaml',
    'policyFingerprint': fp,
    'sshUser': 'ci_operator',
    'approvedRootsToAdd': ['/srv/v8-ci/locks'],
    'grantPolicyRead': False,
    'directoriesToPrepare': [],
    'targetGroup': None,
    'expectedIdentities': {}
})
assert res['ok'], res
assert vfs['/srv/v8-ci/policy.yaml']['mode'] == 0o644, oct(vfs['/srv/v8-ci/policy.yaml']['mode'])
assert b'/srv/v8-ci/locks' in vfs['/srv/v8-ci/policy.yaml']['data']
print('PRESERVED_0644_OK')
""";
        var (exit, stdout, stderr) = RunPython(harness);
        Assert.Equal(0, exit);
        Assert.Contains("PRESERVED_0644_OK", stdout);
        Assert.Equal("", stderr);
    }

    [Fact]
    public void SharedLockRepairPython_AbortsBeforeReplace_WhenPosixAclRestoreFails()
    {
        var harness = $$"""
import errno, hashlib, io, os, stat, types

{{ServerDirectRun.EnvFileParserPython}}
{{ServerDirectRun.SharedLockPolicyParserPython}}
{{ServerDirectRun.SharedLockRepairPython}}

orig_bytes = b'allowed_env: [CI]\nmount_roots: [/work]\napproved_shared_lock_roots: []\n'
fp = hashlib.sha256(orig_bytes).hexdigest()
vfs = {
    '/': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 1},
    '/srv': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 2},
    '/srv/v8-ci': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 3},
    '/srv/v8-ci/policy.yaml': {'type': 'file', 'uid': 0, 'gid': 0, 'mode': 0o640, 'dev': 1, 'ino': 10, 'data': orig_bytes},
}
next_ino = [100]; fd_table = {}; next_fd = [10]
replaced = [False]; unlinked = []
def resolve_node(path, dir_fd=None):
    if dir_fd is not None:
        base = fd_table[dir_fd]['path']
        return base.rstrip('/') + '/' + path if base != '/' else '/' + path
    return path
def fake_lstat(path):
    if path not in vfs: raise FileNotFoundError(2, 'No such file or directory', path)
    n = vfs[path]
    kind = {'dir': stat.S_IFDIR, 'file': stat.S_IFREG}[n['type']]
    return types.SimpleNamespace(st_mode=kind | n['mode'], st_uid=n['uid'], st_gid=n['gid'], st_dev=n['dev'], st_ino=n['ino'], st_size=len(n.get('data', b'')))
def fake_open(path, flags, mode=0o777, dir_fd=None):
    full = resolve_node(path, dir_fd)
    if flags & os.O_CREAT:
        if (flags & os.O_EXCL) and full in vfs: raise FileExistsError(17, 'File exists', full)
        next_ino[0] += 1
        vfs[full] = {'type': 'file', 'uid': 0, 'gid': 0, 'mode': mode & 0o777, 'dev': 1, 'ino': next_ino[0], 'data': b''}
    elif full not in vfs:
        raise FileNotFoundError(2, 'No such file or directory', full)
    fd = next_fd[0]; next_fd[0] += 1; fd_table[fd] = {'path': full}; return fd
def fake_fdopen(fd, mode='r'):
    bio = io.BytesIO(vfs[fd_table[fd]['path']]['data'])
    orig_close = bio.close; bio.fileno = lambda: fd; bio.close = lambda: (fd_table.pop(fd, None), orig_close()) and None; return bio

os.lstat = fake_lstat
os.open = fake_open
os.fdopen = fake_fdopen
os.write = lambda fd, data: (vfs[fd_table[fd]['path']].__setitem__('data', vfs[fd_table[fd]['path']]['data'] + bytes(data)), len(data))[1]
os.fstat = lambda fd: fake_lstat(fd_table[fd]['path'])
os.fchown = lambda fd, u, g: None
os.fchmod = lambda fd, m: None
os.close = lambda fd: fd_table.pop(fd, None)
os.fsync = lambda fd: None
def fake_replace(s, d, src_dir_fd=None, dst_dir_fd=None):
    replaced[0] = True
os.replace = fake_replace
def fake_unlink(p, dir_fd=None):
    full = resolve_node(p, dir_fd)
    unlinked.append(full)
    vfs.pop(full, None)
os.unlink = fake_unlink
os.path.realpath = lambda p: p
os.geteuid = lambda: 0
import sys as _sys
_sys.modules['fcntl'] = types.SimpleNamespace(LOCK_EX=2, LOCK_UN=8, flock=lambda fd, op: None)
os.listxattr = lambda fd: []
_lookup_user = lambda u: (1000, 1000)
os.listxattr = lambda fd: ['system.posix_acl_access']
os.getxattr = lambda fd, k: b'acl-blob'
def _fail_setxattr(fd, k, v):
    raise OSError(errno.EOPNOTSUPP, 'Operation not supported')
os.setxattr = _fail_setxattr

res = execute_shared_lock_repair({
    'policyPath': '/srv/v8-ci/policy.yaml',
    'policyFingerprint': fp,
    'sshUser': 'ci_operator',
    'approvedRootsToAdd': ['/srv/v8-ci/locks'],
    'grantPolicyRead': False,
    'directoriesToPrepare': [],
    'targetGroup': None,
    'expectedIdentities': {}
})
assert not res['ok'], res
assert 'ACL' in res['error'], res
assert not replaced[0], 'policy must not be replaced when ACL restoration fails'
assert len(unlinked) == 1 and vfs['/srv/v8-ci/policy.yaml']['data'] == orig_bytes
print('ACL_ABORT_OK')
""";
        var (exit, stdout, stderr) = RunPython(harness);
        Assert.Equal(0, exit);
        Assert.Contains("ACL_ABORT_OK", stdout);
        Assert.Equal("", stderr);
    }

    [Fact]
    public void SharedLockRepairPython_AbortsBeforeReplace_WhenPosixAclReadFailsAfterListxattr()
    {
        var harness = $$"""
import errno, hashlib, io, os, stat, types

{{ServerDirectRun.EnvFileParserPython}}
{{ServerDirectRun.SharedLockPolicyParserPython}}
{{ServerDirectRun.SharedLockRepairPython}}

orig_bytes = b'allowed_env: [CI]\nmount_roots: [/work]\napproved_shared_lock_roots: []\n'
fp = hashlib.sha256(orig_bytes).hexdigest()
vfs = {
    '/': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 1},
    '/srv': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 2},
    '/srv/v8-ci': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 3},
    '/srv/v8-ci/policy.yaml': {'type': 'file', 'uid': 0, 'gid': 0, 'mode': 0o640, 'dev': 1, 'ino': 10, 'data': orig_bytes},
}
fd_table = {}; next_fd = [10]
replaced = [False]
def resolve_node(path, dir_fd=None):
    if dir_fd is not None:
        base = fd_table[dir_fd]['path']
        return base.rstrip('/') + '/' + path if base != '/' else '/' + path
    return path
def fake_lstat(path):
    if path not in vfs: raise FileNotFoundError(2, 'No such file or directory', path)
    n = vfs[path]
    kind = {'dir': stat.S_IFDIR, 'file': stat.S_IFREG}[n['type']]
    return types.SimpleNamespace(st_mode=kind | n['mode'], st_uid=n['uid'], st_gid=n['gid'], st_dev=n['dev'], st_ino=n['ino'], st_size=len(n.get('data', b'')))
def fake_open(path, flags, mode=0o777, dir_fd=None):
    full = resolve_node(path, dir_fd)
    if flags & os.O_CREAT:
        if (flags & os.O_EXCL) and full in vfs: raise FileExistsError(17, 'File exists', full)
        if full not in vfs:
            vfs[full] = {'type': 'file', 'uid': 0, 'gid': 0, 'mode': mode & 0o777, 'dev': 1, 'ino': 50 + len(vfs), 'data': b''}
    elif full not in vfs:
        raise FileNotFoundError(2, 'No such file or directory', full)
    fd = next_fd[0]; next_fd[0] += 1; fd_table[fd] = {'path': full}; return fd
def fake_fdopen(fd, mode='r'):
    bio = io.BytesIO(vfs[fd_table[fd]['path']]['data'])
    orig_close = bio.close; bio.fileno = lambda: fd; bio.close = lambda: (fd_table.pop(fd, None), orig_close()) and None; return bio

os.lstat = fake_lstat
os.open = fake_open
os.fdopen = fake_fdopen
os.fstat = lambda fd: fake_lstat(fd_table[fd]['path'])
os.close = lambda fd: fd_table.pop(fd, None)
os.replace = lambda *a, **kw: replaced.__setitem__(0, True)
os.path.realpath = lambda p: p
os.geteuid = lambda: 0
import sys as _sys
_sys.modules['fcntl'] = types.SimpleNamespace(LOCK_EX=2, LOCK_UN=8, flock=lambda fd, op: None)
_lookup_user = lambda u: (1000, 1000)
os.listxattr = lambda fd: ['system.posix_acl_access']
def _fail_getxattr(fd, k):
    raise OSError(errno.ENODATA, 'No data available')
os.getxattr = _fail_getxattr
os.setxattr = lambda fd, k, v: None

res = execute_shared_lock_repair({
    'policyPath': '/srv/v8-ci/policy.yaml',
    'policyFingerprint': fp,
    'sshUser': 'ci_operator',
    'approvedRootsToAdd': ['/srv/v8-ci/locks'],
    'grantPolicyRead': False,
    'directoriesToPrepare': [],
    'targetGroup': None,
    'expectedIdentities': {}
})
assert not res['ok'], res
assert 'ACL' in res['error'], res
assert not replaced[0], 'policy must not be replaced when reading detected ACL fails'
assert vfs['/srv/v8-ci/policy.yaml']['data'] == orig_bytes
print('ACL_READ_ABORT_OK')
""";
        var (exit, stdout, stderr) = RunPython(harness);
        Assert.True(exit == 0, $"exit={exit}\nstdout={stdout}\nstderr={stderr}");
        Assert.Contains("ACL_READ_ABORT_OK", stdout);
        Assert.Equal("", stderr);
    }

    [Fact]
    public void SharedLockInspectPython_SkipsDotProbes_ToleratesVanishedDirty_AndRetriesAtomicOwnerReplace()
    {
        var harness = $$""""
import contextlib, os, stat, types

{{ServerDirectRun.EnvFileParserPython}}
{{ServerDirectRun.SharedLockPolicyParserPython}}
{{ServerDirectRun.SharedLockInspectorPython}}

entries = [
    types.SimpleNamespace(name='.verify-abc.lock', path='/locks/.verify-abc.lock'),
    types.SimpleNamespace(name='vanished_lstat.dirty', path='/locks/vanished_lstat.dirty'),
    types.SimpleNamespace(name='vanished_open.dirty', path='/locks/vanished_open.dirty'),
    types.SimpleNamespace(name='rotating.owner.json', path='/locks/rotating.owner.json'),
    types.SimpleNamespace(name='always_rotating.owner.json', path='/locks/always_rotating.owner.json'),
    types.SimpleNamespace(name='vanish_on_retry.dirty', path='/locks/vanish_on_retry.dirty'),
    types.SimpleNamespace(name='bad_mode_after_open.owner.json', path='/locks/bad_mode_after_open.owner.json'),
    types.SimpleNamespace(name='swapped.lock', path='/locks/swapped.lock'),
    types.SimpleNamespace(name='denied.dirty', path='/locks/denied.dirty'),
]

@contextlib.contextmanager
def fake_scandir(path):
    yield iter(entries)

owner_lstat_calls = [0]
exhaust_lstat_calls = [0]
vanish_retry_calls = [0]
bad_mode_calls = [0]
fd_table = {}; next_fd = [10]

def make_st(mode, ino):
    return types.SimpleNamespace(st_mode=stat.S_IFREG | mode, st_dev=1, st_ino=ino)

def fake_lstat(path):
    if path.endswith('/vanished_lstat.dirty'):
        raise FileNotFoundError(2, 'No such file or directory', path)
    if path.endswith('/vanished_open.dirty'):
        return make_st(0o660, 20)
    if path.endswith('/rotating.owner.json'):
        owner_lstat_calls[0] += 1
        return make_st(0o660, 30 if owner_lstat_calls[0] == 1 else 31)
    if path.endswith('/always_rotating.owner.json'):
        exhaust_lstat_calls[0] += 1
        return make_st(0o660, 100 + exhaust_lstat_calls[0])
    if path.endswith('/vanish_on_retry.dirty'):
        vanish_retry_calls[0] += 1
        if vanish_retry_calls[0] == 1:
            return make_st(0o660, 200)
        raise FileNotFoundError(2, 'No such file or directory', path)
    if path.endswith('/bad_mode_after_open.owner.json'):
        bad_mode_calls[0] += 1
        return make_st(0o660, 300)
    if path.endswith('/swapped.lock'):
        return make_st(0o660, 40)
    if path.endswith('/denied.dirty'):
        return make_st(0o660, 50)
    raise AssertionError(f'Unexpected lstat: {path}')

def fake_open(path, flags):
    if path.endswith('/vanished_open.dirty'):
        raise FileNotFoundError(2, 'No such file or directory', path)
    if path.endswith('/denied.dirty'):
        raise PermissionError(13, 'Permission denied', path)
    fd = next_fd[0]; next_fd[0] += 1
    fd_table[fd] = path
    return fd

def fake_fstat(fd):
    path = fd_table[fd]
    if path.endswith('/rotating.owner.json'):
        return make_st(0o660, 31)
    if path.endswith('/always_rotating.owner.json'):
        return make_st(0o660, 150 + exhaust_lstat_calls[0])
    if path.endswith('/vanish_on_retry.dirty'):
        return make_st(0o660, 201)
    if path.endswith('/bad_mode_after_open.owner.json'):
        return make_st(0o600, 301)
    if path.endswith('/swapped.lock'):
        return make_st(0o660, 41)
    raise AssertionError(f'Unexpected fstat: {path}')

os.scandir = fake_scandir
os.lstat = fake_lstat
os.open = fake_open
os.fstat = fake_fstat
os.close = lambda fd: fd_table.pop(fd, None)

issues = _scan_protocol_files('/locks')
codes = {(code, path) for code, path, _ in issues}
assert codes == {
    ('protocol_file_unsafe', '/locks/always_rotating.owner.json'),
    ('protocol_file_incompatible_mode', '/locks/bad_mode_after_open.owner.json'),
    ('protocol_file_unsafe', '/locks/swapped.lock'),
    ('protocol_file_access_denied', '/locks/denied.dirty'),
}, issues
assert owner_lstat_calls[0] == 2, owner_lstat_calls
assert exhaust_lstat_calls[0] == 3, exhaust_lstat_calls
assert vanish_retry_calls[0] == 2, vanish_retry_calls
assert bad_mode_calls[0] == 1, bad_mode_calls
print('SCAN_RACES_OK')
"""";
        var (exit, stdout, stderr) = RunPython(harness);
        Assert.Equal(0, exit);
        Assert.Contains("SCAN_RACES_OK", stdout);
        Assert.Equal("", stderr);
    }

    [Fact]
    public void SharedLockRepairPython_PrivilegedScan_SkipsDotFiles_AndToleratesVanishedMarkers()
    {
        var harness = $$""""
import contextlib, os, stat, types

{{ServerDirectRun.EnvFileParserPython}}
{{ServerDirectRun.SharedLockPolicyParserPython}}
{{ServerDirectRun.SharedLockRepairPython}}

entries = [
    types.SimpleNamespace(name='.verify-123.lock', path='/locks/.verify-123.lock'),
    types.SimpleNamespace(name='.tmp.lock', path='/locks/.tmp.lock'),
    types.SimpleNamespace(name='vanished.dirty', path='/locks/vanished.dirty'),
    types.SimpleNamespace(name='ok.lock', path='/locks/ok.lock'),
]

@contextlib.contextmanager
def fake_scandir(path):
    yield iter(entries)

def fake_lstat(path):
    if path.endswith('/vanished.dirty'):
        raise FileNotFoundError(2, 'No such file or directory', path)
    if path.endswith('/ok.lock'):
        return types.SimpleNamespace(st_mode=stat.S_IFREG | 0o660)
    raise AssertionError(f'Unexpected lstat: {path}')

os.scandir = fake_scandir
os.lstat = fake_lstat
_scan_protocol_files_privileged('/locks')

entries.append(types.SimpleNamespace(name='bad.lock', path='/locks/bad.lock'))
def fake_lstat_bad(path):
    if path.endswith('/bad.lock'):
        return types.SimpleNamespace(st_mode=stat.S_IFREG | 0o600)
    return fake_lstat(path)
os.lstat = fake_lstat_bad
try:
    _scan_protocol_files_privileged('/locks')
    raise AssertionError('Expected _StalePlanError for 0600 bad.lock')
except _StalePlanError as exc:
    assert '0600' in str(exc), str(exc)

def fake_lstat_exec(path):
    if path.endswith('/bad.lock'):
        return types.SimpleNamespace(st_mode=stat.S_IFREG | 0o760)
    return fake_lstat(path)
os.lstat = fake_lstat_exec
try:
    _scan_protocol_files_privileged('/locks')
    raise AssertionError('Expected _StalePlanError for 0760 bad.lock')
except _StalePlanError as exc:
    assert '0760' in str(exc), str(exc)
print('PRIV_SCAN_OK')
"""";
        var (exit, stdout, stderr) = RunPython(harness);
        Assert.Equal(0, exit);
        Assert.Contains("PRIV_SCAN_OK", stdout);
        Assert.Equal("", stderr);
    }

    [Fact]
    public void SharedLockRepairPython_SerializesPolicyUpdateWithLock_AndRejectsStaleUpdateUnderLock()
    {
        var harness = $$""""
import hashlib, io, os, stat, sys, types

{{ServerDirectRun.EnvFileParserPython}}
{{ServerDirectRun.SharedLockPolicyParserPython}}
{{ServerDirectRun.SharedLockRepairPython}}

orig_bytes = b'allowed_env: [CI]\nmount_roots: [/work]\napproved_shared_lock_roots: []\n'
fp = hashlib.sha256(orig_bytes).hexdigest()
vfs = {
    '/': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 1},
    '/srv': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 2},
    '/srv/v8-ci': {'type': 'dir', 'uid': 0, 'gid': 0, 'mode': 0o755, 'dev': 1, 'ino': 3},
    '/srv/v8-ci/policy.yaml': {'type': 'file', 'uid': 0, 'gid': 0, 'mode': 0o640, 'dev': 1, 'ino': 10, 'data': orig_bytes},
}
next_ino = [100]; fd_table = {}; next_fd = [10]
events = []
mutate_on_lock = [False]

def resolve_node(path, dir_fd=None):
    if dir_fd is not None:
        base = fd_table[dir_fd]['path']
        return base.rstrip('/') + '/' + path if base != '/' else '/' + path
    return path
def fake_lstat(path):
    if path not in vfs: raise FileNotFoundError(2, 'No such file or directory', path)
    n = vfs[path]
    kind = {'dir': stat.S_IFDIR, 'file': stat.S_IFREG}[n['type']]
    return types.SimpleNamespace(st_mode=kind | n['mode'], st_uid=n['uid'], st_gid=n['gid'], st_dev=n['dev'], st_ino=n['ino'], st_size=len(n.get('data', b'')))
def fake_open(path, flags, mode=0o777, dir_fd=None):
    full = resolve_node(path, dir_fd)
    if flags & os.O_CREAT:
        if (flags & os.O_EXCL) and full in vfs: raise FileExistsError(17, 'File exists', full)
        if full not in vfs:
            next_ino[0] += 1
            vfs[full] = {'type': 'file', 'uid': 0, 'gid': 0, 'mode': mode & 0o777, 'dev': 1, 'ino': next_ino[0], 'data': b''}
    elif full not in vfs:
        raise FileNotFoundError(2, 'No such file or directory', full)
    fd = next_fd[0]; next_fd[0] += 1; fd_table[fd] = {'path': full}; return fd
def fake_fdopen(fd, mode='r'):
    bio = io.BytesIO(vfs[fd_table[fd]['path']]['data'])
    orig_close = bio.close; bio.fileno = lambda: fd; bio.close = lambda: (fd_table.pop(fd, None), orig_close()) and None; return bio

fake_fcntl = types.SimpleNamespace(LOCK_EX=2, LOCK_UN=8)
def fake_flock(fd, op):
    path = fd_table[fd]['path']
    events.append(('lock' if op == 2 else 'unlock', path))
    if op == 2 and mutate_on_lock[0]:
        vfs['/srv/v8-ci/policy.yaml'] = {
            'type': 'file', 'uid': 0, 'gid': 0, 'mode': 0o640, 'dev': 1, 'ino': 999,
            'data': b'allowed_env: [CI]\nmount_roots: [/work]\napproved_shared_lock_roots: [/srv/other]\n'
        }
fake_fcntl.flock = fake_flock
sys.modules['fcntl'] = fake_fcntl

os.lstat = fake_lstat
os.open = fake_open
os.fdopen = fake_fdopen
os.write = lambda fd, data: (vfs[fd_table[fd]['path']].__setitem__('data', vfs[fd_table[fd]['path']]['data'] + bytes(data)), len(data))[1]
os.fstat = lambda fd: fake_lstat(fd_table[fd]['path'])
os.fchown = lambda fd, u, g: vfs[fd_table[fd]['path']].update({'uid': u, 'gid': g})
os.fchmod = lambda fd, m: vfs[fd_table[fd]['path']].update({'mode': m})
os.close = lambda fd: fd_table.pop(fd, None)
os.fsync = lambda fd: None
def fake_replace(s, d, src_dir_fd=None, dst_dir_fd=None):
    dst = resolve_node(d, dst_dir_fd)
    events.append(('replace', dst))
    vfs[dst] = vfs.pop(resolve_node(s, src_dir_fd))
os.replace = fake_replace
os.unlink = lambda p, dir_fd=None: vfs.pop(resolve_node(p, dir_fd), None)
os.path.realpath = lambda p: p
os.geteuid = lambda: 0
os.listxattr = lambda fd: []
_lookup_user = lambda u: (1000, 1000)

res1 = execute_shared_lock_repair({
    'policyPath': '/srv/v8-ci/policy.yaml',
    'policyFingerprint': fp,
    'sshUser': 'ci_operator',
    'approvedRootsToAdd': ['/srv/v8-ci/locks-a'],
    'grantPolicyRead': False,
    'directoriesToPrepare': [],
    'targetGroup': None,
    'expectedIdentities': {}
})
assert res1['ok'], res1
assert events == [
    ('lock', '/srv/v8-ci/.policy.yaml.repair.lock'),
    ('replace', '/srv/v8-ci/policy.yaml'),
    ('unlock', '/srv/v8-ci/.policy.yaml.repair.lock'),
], events

# Now simulate concurrent project replacing policy.yaml right as lock is acquired
vfs['/srv/v8-ci/policy.yaml'] = {'type': 'file', 'uid': 0, 'gid': 0, 'mode': 0o640, 'dev': 1, 'ino': 10, 'data': orig_bytes}
events.clear()
mutate_on_lock[0] = True
res2 = execute_shared_lock_repair({
    'policyPath': '/srv/v8-ci/policy.yaml',
    'policyFingerprint': fp,
    'sshUser': 'ci_operator',
    'approvedRootsToAdd': ['/srv/v8-ci/locks-b'],
    'grantPolicyRead': False,
    'directoriesToPrepare': [],
    'targetGroup': None,
    'expectedIdentities': {}
})
assert not res2['ok'] and res2.get('stale'), res2
assert b'/srv/other' in vfs['/srv/v8-ci/policy.yaml']['data']
assert events == [
    ('lock', '/srv/v8-ci/.policy.yaml.repair.lock'),
    ('unlock', '/srv/v8-ci/.policy.yaml.repair.lock'),
], events
# Also simulate in-place content modification (same dev/ino, different SHA-256) under lock
vfs['/srv/v8-ci/policy.yaml'] = {'type': 'file', 'uid': 0, 'gid': 0, 'mode': 0o640, 'dev': 1, 'ino': 10, 'data': orig_bytes}
events.clear()
def fake_flock_inplace(fd, op):
    path = fd_table[fd]['path']
    events.append(('lock' if op == 2 else 'unlock', path))
    if op == 2:
        vfs['/srv/v8-ci/policy.yaml']['data'] = b'allowed_env: [CI]\nmount_roots: [/work]\napproved_shared_lock_roots: [/srv/inplace]\n'
fake_fcntl.flock = fake_flock_inplace
res3 = execute_shared_lock_repair({
    'policyPath': '/srv/v8-ci/policy.yaml',
    'policyFingerprint': fp,
    'sshUser': 'ci_operator',
    'approvedRootsToAdd': ['/srv/v8-ci/locks-c'],
    'grantPolicyRead': False,
    'directoriesToPrepare': [],
    'targetGroup': None,
    'expectedIdentities': {}
})
assert not res3['ok'] and res3.get('stale'), (res3, events, vfs['/srv/v8-ci/policy.yaml'])
assert b'/srv/inplace' in vfs['/srv/v8-ci/policy.yaml']['data']
assert events == [
    ('lock', '/srv/v8-ci/.policy.yaml.repair.lock'),
    ('unlock', '/srv/v8-ci/.policy.yaml.repair.lock'),
], events

# Simulate concurrent grantPolicyRead changing gid/mode (same inode & content) before our lock
vfs['/srv/v8-ci/policy.yaml'] = {'type': 'file', 'uid': 0, 'gid': 0, 'mode': 0o600, 'dev': 1, 'ino': 10, 'data': orig_bytes}
events.clear()
def fake_flock_chmod_only(fd, op):
    path = fd_table[fd]['path']
    events.append(('lock' if op == 2 else 'unlock', path))
    if op == 2:
        vfs['/srv/v8-ci/policy.yaml']['gid'] = 2500
        vfs['/srv/v8-ci/policy.yaml']['mode'] = 0o640
fake_fcntl.flock = fake_flock_chmod_only
res4 = execute_shared_lock_repair({
    'policyPath': '/srv/v8-ci/policy.yaml',
    'policyFingerprint': fp,
    'sshUser': 'ci_operator',
    'approvedRootsToAdd': ['/srv/v8-ci/locks-d'],
    'grantPolicyRead': False,
    'directoriesToPrepare': [],
    'targetGroup': None,
    'expectedIdentities': {}
})
assert res4['ok'], res4
assert vfs['/srv/v8-ci/policy.yaml']['gid'] == 2500
assert vfs['/srv/v8-ci/policy.yaml']['mode'] == 0o640

# Simulate grantPolicyRead-only plan encountering a stale policy replacement under lock
vfs['/srv/v8-ci/policy.yaml'] = {'type': 'file', 'uid': 0, 'gid': 0, 'mode': 0o600, 'dev': 1, 'ino': 10, 'data': orig_bytes}
events.clear()
_lookup_group = lambda g: (2500, ['ci_operator'])
def fake_flock_stale_grant(fd, op):
    path = fd_table[fd]['path']
    events.append(('lock' if op == 2 else 'unlock', path))
    if op == 2:
        vfs['/srv/v8-ci/policy.yaml'] = {
            'type': 'file', 'uid': 0, 'gid': 0, 'mode': 0o600, 'dev': 1, 'ino': 888, 'data': orig_bytes
        }
fake_fcntl.flock = fake_flock_stale_grant
res5 = execute_shared_lock_repair({
    'policyPath': '/srv/v8-ci/policy.yaml',
    'policyFingerprint': fp,
    'sshUser': 'ci_operator',
    'approvedRootsToAdd': [],
    'grantPolicyRead': True,
    'directoriesToPrepare': [],
    'recommendedGroup': 'v8ci',
    'groupCandidates': [{'name': 'v8ci', 'gid': 2500}],
    'selectedGroup': 'v8ci',
    'expectedIdentities': {}
})
assert not res5['ok'] and res5.get('stale'), res5
assert vfs['/srv/v8-ci/policy.yaml']['mode'] == 0o600
assert events == [
    ('lock', '/srv/v8-ci/.policy.yaml.repair.lock'),
    ('unlock', '/srv/v8-ci/.policy.yaml.repair.lock'),
], events
print('POLICY_LOCK_OK')
"""";
        var (exit, stdout, stderr) = RunPython(harness);
        Assert.True(exit == 0, $"exit={exit}\nstdout={stdout}\nstderr={stderr}");
        Assert.Contains("POLICY_LOCK_OK", stdout);
        Assert.Equal("", stderr);
    }

    private static SharedLockRepairPlan CreateSampleRepairPlan() =>
        new(
            PolicyPath: "/srv/v8-ci/policy.yaml",
            PolicyFingerprint: new string('a', 64),
            SshUser: "ci_operator",
            RequiresPrivilegeEscalation: true,
            ApprovedRootsToAdd: ["/srv/v8-ci/locks/db"],
            DirectoriesToPrepare:
            [
                new SharedLockDirectoryPlan(
                    Path: "/srv/v8-ci/locks/db",
                    Exists: false,
                    CurrentOwner: null,
                    CurrentGroup: null,
                    CurrentMode: null,
                    TargetMode: "2770",
                    TargetGroup: "v8ci",
                    SegmentsToCreate: ["/srv/v8-ci/locks", "/srv/v8-ci/locks/db"],
                    ExistingIdentity: null)
            ],
            GrantPolicyRead: true,
            RecommendedGroup: "v8ci",
            GroupCandidates: [new SharedLockGroupCandidate("v8ci", 1050)],
            Diagnostics:
            [
                new SharedLockDiagnostic("root_not_approved", "infobase.locks", "/srv/v8-ci/locks/db", "Не разрешён", true)
            ]);

    private static JsonElement ExtractPayload(string script)
    {
        var prefix = "p=json.loads(";
        var line = script.Split('\n').First(l => l.StartsWith(prefix, StringComparison.Ordinal));
        using var outer = JsonDocument.Parse(line[prefix.Length..^1]);
        using var inner = JsonDocument.Parse(outer.RootElement.GetString()!);
        return inner.RootElement.Clone();
    }

    private static (int ExitCode, string Stdout, string Stderr) RunPython(string script)
    {
        var psi = new ProcessStartInfo("python")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-");
        using var process = Process.Start(psi)!;
        process.StandardInput.Write(script);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }

    private sealed class FakeInspectSsh(Func<(string Command, string? StandardInput), ServerCommandResult> handler) : IServerSsh
    {
        internal int Calls;
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
        {
            Calls++;
            return Task.FromResult(handler((command, standardInput)));
        }
        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }
}
