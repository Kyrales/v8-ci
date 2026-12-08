using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerDirectSharedLocksTests
{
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
