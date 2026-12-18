using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerDirectRunTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectTransferReportsArchiveSizeAndCompletesOnlyAfterSuccessfulUpload(bool fail)
    {
        var directory=Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName,"v8project.yaml"),"format: DESIGNER\n");
            var config=Path.Combine(directory.FullName,"v8ci.yaml");
            await File.WriteAllTextAsync(config,"profiles: {file: {}}\npipelines: {ci: [v8.prepare]}\n");
            var updates=new List<RemoteImageTransferProgress>();
            var ssh=new FakeSsh { FailUploadAfterRead=fail, SlowUpload=true };
            var run=new ServerDirectRun(ssh,new(),directory.FullName).StartAsync(
                new(directory.FullName,config,"ci","file",null,new Dictionary<string,string>(),"ci:ready"),
                default,new InlineProgress(updates.Add));
            if(fail) await Assert.ThrowsAsync<IOException>(()=>run); else await run;
            Assert.Contains(updates,p=>p.TotalBytes==0 && p.FileName.Contains("Упаковка"));
            var transfer=updates.Where(p=>p.TotalBytes>0).ToArray();
            Assert.NotEmpty(transfer);
            Assert.Equal(0,transfer[0].BytesRead);
            Assert.True(transfer[0].TotalBytes>0);
            Assert.All(transfer,p=>Assert.Equal(transfer[0].TotalBytes,p.TotalBytes));
            Assert.Contains(transfer,p=>p.BytesRead>0 && !p.Completed);
            Assert.Equal(!fail,transfer.Any(p=>p.Completed));
            if(!fail) Assert.Equal(transfer[^1].TotalBytes,transfer[^1].BytesRead);
        }
        finally { directory.Delete(true); }
    }
    private sealed class InlineProgress(Action<RemoteImageTransferProgress> report):IProgress<RemoteImageTransferProgress>
    { public void Report(RemoteImageTransferProgress value)=>report(value); }

    [Fact]
    public async Task ApprovedLegacyImageUsesExactIdAndChecksActualProfileEdtRequirement()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var root = directory.FullName;
            var config = Path.Combine(root, "v8ci.yaml");
            var runner = Path.Combine(root, "profile.yaml");
            await File.WriteAllTextAsync(config, "project: root.yaml\nprofiles: {file: {project: profile.yaml}}\npipelines: {ci: [v8.prepare]}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "root.yaml"), "format: DESIGNER\n");
            await File.WriteAllTextAsync(runner, "format: DESIGNER\n");
            var key = new LocalProjectKey("project", config);
            var id = "sha256:" + new string('a', 64);
            var profile = ServerRunImages.WithApproval(new(), key, new("ci:ready", id, [], false), false);
            var ssh = new FakeSsh { LegacyImage = true };
            var service = new ServerDirectRun(ssh, profile, root);
            var request = new DirectRunRequest(root, config, "ci", "file", null, new Dictionary<string, string>(), "ci:ready")
                { ExpectedImageId = id, ProjectKey = key };

            var run = await service.StartAsync(request, default);
            Assert.Equal(id, run.ImageId);
            Assert.Contains("\"--expected-docker-image-id\",\"" + id + "\"", ssh.LaunchPayload);
            ssh.History = JsonSerializer.Serialize(new[] { run });
            Assert.Equal(id, Assert.Single(await service.ListAsync(default)).ImageId);
            await File.WriteAllTextAsync(runner, "format: EDT\n");
            ssh.Files.Clear();
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(request, default));
            Assert.Empty(ssh.Files);
        }
        finally { directory.Delete(true); }
    }
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "registry.example:5000/tools/custom:ci")]
    public async Task SelectedSonarUsesConfiguredScannerOrManagedDefault(bool skipSonar, string? scannerImage)
    {
        var directory=Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName,"v8project.yaml"),"format: EDT\n");
            var imageField = scannerImage is null ? "" : $"image: '{scannerImage}', ";
            var original="version: 2\nprofiles: {file: {executor: {type: local, env: [DOCKER_CONFIG]}}}\nsonar: {server_url: 'http://sonar', scanner: {"+imageField+"context: wrong, timeout: 10m, transport: copy}}\npipelines: {ci: [v8.prepare, sonar.scan]}\n";
            var config=Path.Combine(directory.FullName,"v8ci.yaml");await File.WriteAllTextAsync(config,original);
            var ssh=new FakeSsh();
            await new ServerDirectRun(ssh,new(){WorkingImage="ci:ready",DockerConfigPath="/srv/registry"},directory.FullName).StartAsync(new(directory.FullName,config,"ci","file",skipSonar?["v8.prepare"]:null,new Dictionary<string,string>{{"DOCKER_CONFIG","/srv/wrong"}},"ci:ready"),default);
            using var launch=JsonDocument.Parse(ssh.LaunchPayload);
            Assert.Equal("/srv/registry",launch.RootElement.GetProperty("environment").GetProperty("DOCKER_CONFIG").GetString());
            using var effective=JsonDocument.Parse(ssh.Files["v8ci.yaml.direct.json"]);
            if(skipSonar){Assert.False(effective.RootElement.TryGetProperty("sonar",out _));Assert.DoesNotContain("--managed-sonar",ssh.LaunchPayload);}
            else
            {
                var scanner=effective.RootElement.GetProperty("sonar").GetProperty("scanner");
                Assert.Equal(scannerImage ?? SonarScannerDownload.Reference,scanner.GetProperty("image").GetString());
                Assert.Equal(scannerImage is null ? "default" : "wrong",scanner.GetProperty("context").GetString());
                Assert.Equal("copy",scanner.GetProperty("transport").GetString());
                if (scannerImage is null) Assert.Contains("--managed-sonar-scanner-image",ssh.LaunchPayload);
                else Assert.DoesNotContain("--managed-sonar-scanner-image",ssh.LaunchPayload);
            }
            Assert.Equal(original,await File.ReadAllTextAsync(config));
        }
        finally {directory.Delete(true);}
    }
    [Theory]
    [InlineData(null,"SONAR_TOKEN")]
    [InlineData("CUSTOM_SONAR_TOKEN","CUSTOM_SONAR_TOKEN")]
    public void SonarNamedTokenIsIncludedWithoutTransferringUnrelatedSecrets(string? configured,string expected)
    {
        var sonar=new System.Text.Json.Nodes.JsonObject();
        if(configured is not null) sonar["token_env"]=configured;
        var config=new System.Text.Json.Nodes.JsonObject { ["sonar"]=sonar };
        var environment=new Dictionary<string,string> { ["SONAR_TOKEN"]="one",["CUSTOM_SONAR_TOKEN"]="two",["UNRELATED_SECRET"]="never" };
        var names=ServerDirectRun.CollectUsedEnvironmentNames(config,new System.Text.Json.Nodes.JsonObject(),"ci",null);
        Assert.Equal(expected,Assert.Single(names,environment.ContainsKey));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedLockPreservesApprovedLinuxPathForDatabaseAndAllure(bool explicitAllureMode)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "src"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            var allureLocks = explicitAllureMode
                ? "{mode: shared, root: '/srv/v8-ci/locks/allure'}"
                : "{root: '/srv/v8-ci/locks/allure'}";
            var original = "version: 2\nprofiles: {server: {executor: {type: local}, infobase: {type: server, locks: {mode: shared, root: '/srv/v8-ci/locks/db'}}}}\npipelines: {ci: [v8.prepare, report.publish]}\nreport: {publish: {allure: {locks: " + allureLocks + "}}}\n";
            await File.WriteAllTextAsync(config, original);
            var ssh = new FakeSsh();
            var service = new ServerDirectRun(ssh, new ServerProfile { StateRoot = "/srv/state" }, directory.FullName);
            var request = new DirectRunRequest(directory.FullName, config, "ci", "server", null, new Dictionary<string, string>(), "ci:ready");
            await service.StartAsync(request, default);
            var effective = ServerDirectRun.ParseConfiguration(ssh.Files["v8ci.yaml.direct.json"]);
            var dbRoot = effective["profiles"]!["server"]!["infobase"]!["locks"]!["root"]!.GetValue<string>();
            var allureRoot = effective["report"]!["publish"]!["allure"]!["locks"]!["root"]!.GetValue<string>();
            Assert.Equal("/srv/v8-ci/locks/db", dbRoot);
            Assert.Equal("/srv/v8-ci/locks/allure", allureRoot);
            Assert.DoesNotContain("/srv/state/locks/direct", dbRoot);
            Assert.DoesNotContain("/srv/state/locks/direct", allureRoot);
            using var launch = JsonDocument.Parse(ssh.LaunchPayload);
            Assert.Empty(launch.RootElement.GetProperty("lockRoots").EnumerateArray());
            var approved = launch.RootElement.GetProperty("approved_shared_lock_roots").EnumerateArray().Select(item => item.GetString()).ToArray();
            Assert.Equal(new[] { "/srv/v8-ci/locks/allure", "/srv/v8-ci/locks/db" }, approved);
            Assert.Equal(original, await File.ReadAllTextAsync(config));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("C:/locks")]
    [InlineData("relative/locks")]
    [InlineData("${VAR}/sub")]
    public async Task StartAsync_ValidatesSharedLocksLocallyBeforeAnySshCall(string invalidRoot)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "src"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            var serializedRoot = JsonSerializer.Serialize(invalidRoot);
            await File.WriteAllTextAsync(config,
                "version: 2\n" +
                "sonar: {server_url: 'http://sonar', project_key: proj}\n" +
                "profiles: {server: {executor: {type: local}, infobase: {type: server, locks: {root: " + serializedRoot + "}}}}\n" +
                "pipelines: {ci: [v8.prepare, sonar.scan]}\n");
            var ssh = new FakeSsh();
            var env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["CI_ENV_FILE"] = "/etc/v8-ci/project.env",
                ["VAR"] = "/srv/v8-ci/locks"
            };
            var service = new ServerDirectRun(ssh, new ServerProfile { StateRoot = "/srv/state", PolicyPath = "/srv/v8-ci/policy.yaml" }, directory.FullName);

            var error = await Assert.ThrowsAsync<IOException>(() => service.StartAsync(
                new(directory.FullName, config, "ci", "server", ["v8.prepare", "sonar.scan"], env, "ci:ready"),
                default,
                ensureAutoCleanup: true));

            Assert.Empty(ssh.Commands);
            Assert.Equal(0, ssh.Calls);
            Assert.Empty(ssh.Files);
            Assert.Empty(ssh.LaunchPayload);
            Assert.Contains(invalidRoot, error.Message);
            Assert.Contains("Укажите абсолютный серверный путь Linux, разрешённый в политике хоста, либо переключите locks.mode на local.", error.Message);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_UnusedAllureSectionWithInvalidSharedLock_IsIgnoredBeforeValidation()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "src"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "version: 2\n" +
                "profiles: {server: {executor: {type: local}, infobase: {type: server, locks: {mode: local, root: 'build/locks'}}}}\n" +
                "report: {publish: {allure: {locks: {mode: shared, root: 'C:/unused-windows-locks'}}}}\n" +
                "pipelines: {ci: [v8.prepare, report.publish]}\n");
            var ssh = new FakeSsh();
            var service = new ServerDirectRun(ssh, new ServerProfile { StateRoot = "/srv/state" }, directory.FullName);

            await service.StartAsync(
                new(directory.FullName, config, "ci", "server", ["v8.prepare"], new Dictionary<string, string>(), "ci:ready"),
                default);

            Assert.DoesNotContain(ssh.Stdins, s => s.Contains("\ninspect_shared_locks_main()", StringComparison.Ordinal));
            using var launch = JsonDocument.Parse(ssh.LaunchPayload);
            Assert.Empty(launch.RootElement.GetProperty("approved_shared_lock_roots").EnumerateArray());
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartAsync_RunsSharedPreflightBeforePrepareAndArchiveAndPromptsWhenFixable(bool approveRepair)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "src"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "version: 2\n" +
                "sonar: {server_url: 'http://sonar', project_key: proj}\n" +
                "profiles: {server: {executor: {type: local}, infobase: {type: server, locks: {mode: shared, root: '/srv/v8-ci/locks/db'}}}}\n" +
                "pipelines: {ci: [v8.prepare, sonar.scan]}\n");

            var ssh = new FakeSsh
            {
                RemoteEnvKeys = ["CI_DUMMY"],
                SharedInspectStatus = SharedLockStatus.Fixable,
                ConfirmedSharedRoots = ["/srv/v8-ci/locks/db"]
            };
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/project.env" };
            var service = new ServerDirectRun(ssh, new ServerProfile { StateRoot = "/srv/state", PolicyPath = "/srv/v8-ci/policy.yaml" }, directory.FullName);
            SharedLockRepairPlan? seenPlan = null;

            Task<SharedLockRepairApproval> Confirm(SharedLockRepairPlan plan, CancellationToken _)
            {
                seenPlan = plan;
                return Task.FromResult(new SharedLockRepairApproval(approveRepair, "v8ci"));
            }

            if (!approveRepair)
            {
                await Assert.ThrowsAsync<OperationCanceledException>(() => service.StartAsync(
                    new(directory.FullName, config, "ci", "server", null, env, "ci:ready"),
                    default,
                    ensureAutoCleanup: true,
                    confirmSharedLockRepair: Confirm));

                Assert.NotNull(seenPlan);
                Assert.Equal(["inspect-env", "inspect-shared"], ssh.Trace);
                Assert.Empty(ssh.Files);
                Assert.Empty(ssh.LaunchPayload);
                return;
            }

            await service.StartAsync(
                new(directory.FullName, config, "ci", "server", null, env, "ci:ready"),
                default,
                ensureAutoCleanup: true,
                confirmSharedLockRepair: Confirm);

            Assert.NotNull(seenPlan);
            Assert.Equal("/srv/v8-ci/policy.yaml", seenPlan!.PolicyPath);

            var inspectEnvIdx = ssh.Trace.IndexOf("inspect-env");
            var inspectSharedIdx = ssh.Trace.IndexOf("inspect-shared");
            var repairIdx = ssh.Trace.IndexOf("repair-shared");
            var reinspectIdx = ssh.Trace.LastIndexOf("inspect-shared");
            var autoCleanIdx = ssh.Trace.IndexOf("auto-clean");
            var scannerIdx = ssh.Trace.IndexOf("scanner-probe");
            var prepareIdx = ssh.Trace.IndexOf("prepare");
            var uploadIdx = ssh.Trace.IndexOf("upload");
            var launchIdx = ssh.Trace.IndexOf("launch");

            Assert.True(inspectEnvIdx >= 0);
            Assert.True(inspectSharedIdx > inspectEnvIdx);
            Assert.True(repairIdx > inspectSharedIdx);
            Assert.True(reinspectIdx > repairIdx);
            Assert.True(autoCleanIdx > reinspectIdx);
            Assert.True(scannerIdx > autoCleanIdx);
            Assert.True(prepareIdx > scannerIdx);
            Assert.True(uploadIdx > prepareIdx);
            Assert.True(launchIdx > uploadIdx);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_BlockedSharedPreflightFailsBeforeAutoCleanPrepareAndUpload()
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

            var ssh = new FakeSsh { SharedInspectStatus = SharedLockStatus.Blocked };
            var service = new ServerDirectRun(ssh, new ServerProfile { StateRoot = "/srv/state", PolicyPath = "/srv/v8-ci/policy.yaml" }, directory.FullName);

            var error = await Assert.ThrowsAsync<IOException>(() => service.StartAsync(
                new(directory.FullName, config, "ci", "server", null, new Dictionary<string, string>(), "ci:ready"),
                default,
                ensureAutoCleanup: true));

            Assert.Contains("/srv/v8-ci/locks/db", error.Message);
            Assert.Contains("запрещён", error.Message);
            Assert.Equal(["inspect-shared"], ssh.Trace);
            Assert.Empty(ssh.Files);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_FixableSharedPreflightWithoutConfirmCallbackThrowsBeforeChanges()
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

            var ssh = new FakeSsh { SharedInspectStatus = SharedLockStatus.Fixable };
            var service = new ServerDirectRun(ssh, new ServerProfile { StateRoot = "/srv/state", PolicyPath = "/srv/v8-ci/policy.yaml" }, directory.FullName);

            var error = await Assert.ThrowsAsync<IOException>(() => service.StartAsync(
                new(directory.FullName, config, "ci", "server", null, new Dictionary<string, string>(), "ci:ready"),
                default,
                ensureAutoCleanup: true));

            Assert.Contains("подтверждение", error.Message);
            Assert.Equal(["inspect-shared"], ssh.Trace);
            Assert.Empty(ssh.Files);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_LaunchPayloadSeparatesLocalLockRootsAndVerifiedSharedRoots()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "src"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "version: 2\n" +
                "profiles: {server: {executor: {type: local}, infobase: {type: server, locks: {mode: local, root: 'build/local-locks'}}}}\n" +
                "pipelines: {ci: [v8.prepare, report.publish]}\n" +
                "report: {publish: {allure: {locks: {mode: shared, root: '/srv/v8-ci/locks/allure'}}}}\n");

            var ssh = new FakeSsh { ConfirmedSharedRoots = ["/srv/v8-ci/locks/allure"] };
            var service = new ServerDirectRun(ssh, new ServerProfile { StateRoot = "/srv/state", PolicyPath = "/srv/v8-ci/policy.yaml" }, directory.FullName);

            await service.StartAsync(
                new(directory.FullName, config, "ci", "server", null, new Dictionary<string, string>(), "ci:ready"),
                default);

            using var launch = JsonDocument.Parse(ssh.LaunchPayload);
            var root = launch.RootElement;
            var lockRoots = root.GetProperty("lockRoots").EnumerateArray().Select(e => e.GetString()!).ToArray();
            var approvedShared = root.GetProperty("approved_shared_lock_roots").EnumerateArray().Select(e => e.GetString()!).ToArray();

            var localRoot = Assert.Single(lockRoots);
            Assert.StartsWith("/srv/state/locks/direct/", localRoot);
            Assert.Equal(["/srv/v8-ci/locks/allure"], approvedShared);
            Assert.DoesNotContain(localRoot, approvedShared);
            Assert.Equal("/srv/v8-ci/policy.yaml", root.GetProperty("policyPath").GetString());
            var check = Assert.Single(root.GetProperty("sharedLockChecks").EnumerateArray());
            Assert.Equal("/srv/v8-ci/locks/allure", check.GetProperty("expandedPath").GetString());

            // Verify Launch validates folder.parent == lock_home only for lockRoots,
            // and re-verifies PolicyPath and CI_ENV_FILE before starting Worker.
            Assert.Contains("verify_shared_locks_at_launch(p)", ServerDirectRun.Launch, StringComparison.Ordinal);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void LaunchVerifyPython_RejectsRevokedPolicyOrChangedCiEnvFileBeforeWorkerStart()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var envFile = Path.Combine(directory.FullName, "ci.env");
            File.WriteAllText(envFile, "SHARED_VAR=/srv/v8-ci/locks/allure\n");

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.SharedLockPolicyParserPython + "\n" +
                         "_POLICY_PARSER_CODE = ''\n" +
                         ServerDirectRun.SharedLockInspectorPython + "\n" +
                         ServerDirectRun.SharedLockLaunchVerifyPython + "\n" + """
import json, os, stat, types

def fake_stat(mode, uid=1000, gid=2500):
    return types.SimpleNamespace(st_mode=mode, st_uid=uid, st_gid=gid, st_dev=1, st_ino=10)

os.lstat = lambda path: fake_stat(stat.S_IFDIR | 0o2770)
os.path.realpath = lambda path: path
os.access = lambda path, mode: True

approved_in_policy = ['/srv/v8-ci/locks/allure', '/srv/v8-ci/locks/other']
_load_policy_preflight = lambda pp, sa: {
    'ok': True, 'grantPolicyRead': False, 'fingerprint': 'a' * 64,
    'approvedRoots': list(approved_in_policy), 'uid': 0, 'gid': 2500, 'mode': 0o640
}

payload = {
    'policyPath': '/srv/v8-ci/policy.yaml',
    'ci_env_file': p['envFile'],
    'environment': {},
    'approved_shared_lock_roots': ['/srv/v8-ci/locks/allure'],
    'sharedLockChecks': [
        {'fieldPath': 'report.publish.allure.locks', 'targetKind': 'allure', 'expandedPath': None, 'envVarName': 'SHARED_VAR', 'isDeferredServerEnv': True}
    ]
}

# 1. Valid state passes
verify_shared_locks_at_launch(payload)

# 2. Policy revoked
approved_in_policy[:] = []
try:
    verify_shared_locks_at_launch(payload)
    raise AssertionError('Expected revoked policy failure')
except RuntimeError as err:
    assert 'отозвано' in str(err), str(err)

# 3. CI_ENV_FILE changed to a different unconfirmed root (even if present in policy)
approved_in_policy[:] = ['/srv/v8-ci/locks/allure', '/srv/v8-ci/locks/other']
with open(p['envFile'], 'w', encoding='utf-8') as f:
    f.write('SHARED_VAR=/srv/v8-ci/locks/other\n')
try:
    verify_shared_locks_at_launch(payload)
    raise AssertionError('Expected changed CI_ENV_FILE failure')
except RuntimeError as err:
    assert 'SHARED_VAR' in str(err), str(err)
    assert '/srv/v8-ci/locks/other' not in str(err), str(err)

# 4. Empty sharedLockChecks skips policy check (local-only compatibility)
verify_shared_locks_at_launch({'policyPath': '', 'sharedLockChecks': [], 'approved_shared_lock_roots': []})

print(json.dumps({'ok': True}))
""";
            var full = "import json\np=json.loads(" + JsonSerializer.Serialize(JsonSerializer.Serialize(new { envFile })) + ")\n" + script;
            var psi = new System.Diagnostics.ProcessStartInfo("python")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardInputEncoding = System.Text.Encoding.UTF8,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            psi.ArgumentList.Add("-");
            using var proc = System.Diagnostics.Process.Start(psi)!;
            proc.StandardInput.Write(full);
            proc.StandardInput.Close();
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            Assert.True(proc.ExitCode == 0, stderr);
            Assert.Equal("", stderr);
            Assert.Contains("\"ok\": true", stdout);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task MissingLockModeDefaultsToSharedAndRejectsWindowsPath()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "src"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\nprofiles: {server: {executor: {type: local}, infobase: {type: server, locks: {root: 'C:/locks'}}}}\npipelines: {ci: [v8.prepare]}\n");
            var ssh = new FakeSsh();
            var service = new ServerDirectRun(ssh, new ServerProfile { StateRoot = "/srv/state" }, directory.FullName);
            var error = await Assert.ThrowsAsync<IOException>(() => service.StartAsync(
                new(directory.FullName, config, "ci", "server", null, new Dictionary<string, string>(), "ci:ready"), default));
            Assert.Empty(ssh.Commands);
            Assert.Equal(0, ssh.Calls);
            Assert.Contains("C:/locks", error.Message);
            Assert.Contains("Укажите абсолютный серверный путь Linux, разрешённый в политике хоста, либо переключите locks.mode на local.", error.Message);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("C:/locks")]
    [InlineData(@"C:\locks")]
    [InlineData(@"\\server\share\locks")]
    [InlineData("relative/locks")]
    [InlineData("/")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("/srv/../etc")]
    [InlineData("/srv/locks\0x")]
    [InlineData("${MISSING_VAR}")]
    [InlineData("${VAR}/sub")]
    public async Task SharedLockInvalidPathsRejectBeforeAnySshCall(string invalidRoot)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "src"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            var env = new Dictionary<string, string> { ["VAR"] = "/srv/v8-ci/locks" };
            var hasControlChar = invalidRoot.Any(char.IsControl);
            if (!hasControlChar)
            {
                var serializedRoot = JsonSerializer.Serialize(invalidRoot);
                await File.WriteAllTextAsync(config,
                    "version: 2\nprofiles: {server: {executor: {type: local}, infobase: {type: server, locks: {mode: shared, root: " + serializedRoot + "}}}}\npipelines: {ci: [v8.prepare]}\n");
                var ssh = new FakeSsh();
                var service = new ServerDirectRun(ssh, new ServerProfile { StateRoot = "/srv/state" }, directory.FullName);
                var startError = await Assert.ThrowsAsync<IOException>(() => service.StartAsync(
                    new(directory.FullName, config, "ci", "server", null, env, "ci:ready"), default));
                Assert.Empty(ssh.Commands);
                Assert.Equal(0, ssh.Calls);
                if (invalidRoot == "${MISSING_VAR}")
                    Assert.Contains("MISSING_VAR", startError.Message);
                else
                    Assert.Contains("Укажите абсолютный серверный путь Linux, разрешённый в политике хоста, либо переключите locks.mode на local.", startError.Message);
            }

            var jsonConfig = new System.Text.Json.Nodes.JsonObject
            {
                ["profiles"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["server"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["infobase"] = new System.Text.Json.Nodes.JsonObject
                        {
                            ["locks"] = new System.Text.Json.Nodes.JsonObject
                            {
                                ["mode"] = "shared",
                                ["root"] = invalidRoot
                            }
                        }
                    }
                }
            };
            var allowDeferred = invalidRoot != "${MISSING_VAR}";
            var directError = Assert.Throws<IOException>(() =>
                ServerDirectRun.CollectAndValidateLockRequests(jsonConfig, directory.FullName, env, allowDeferredServerEnv: allowDeferred));
            if (invalidRoot == "${MISSING_VAR}")
                Assert.Contains("MISSING_VAR", directError.Message);
            else
                Assert.Contains("Укажите абсолютный серверный путь Linux, разрешённый в политике хоста, либо переключите locks.mode на local.", directError.Message);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("build/server-locks")]
    [InlineData("C:/Projects/v8_ci_gitlab/.v8-ci/locks")]
    [InlineData("${LOCAL_LOCK_ROOT}")]
    public async Task LocalLockModePreservesIsolatedDirectoryBehavior(string requestedRoot)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "src"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            var original = "version: 2\nprofiles: {server: {executor: {type: local}, infobase: {type: server, locks: {mode: local, root: '" + requestedRoot + "'}}}}\npipelines: {ci: [v8.prepare]}\n";
            await File.WriteAllTextAsync(config, original);
            var ssh = new FakeSsh();
            var service = new ServerDirectRun(ssh, new ServerProfile { StateRoot = "/srv/state" }, directory.FullName);
            var request = new DirectRunRequest(directory.FullName, config, "ci", "server", null,
                new Dictionary<string, string> { ["LOCAL_LOCK_ROOT"] = "C:/Projects/v8_ci_gitlab/.v8-ci/locks" }, "ci:ready");
            await service.StartAsync(request, default);
            var effective = ServerDirectRun.ParseConfiguration(ssh.Files["v8ci.yaml.direct.json"]);
            var localRoot = effective["profiles"]!["server"]!["infobase"]!["locks"]!["root"]!.GetValue<string>();
            Assert.StartsWith("/srv/state/locks/direct/", localRoot);
            Assert.DoesNotContain("${", localRoot);
            using var launch = JsonDocument.Parse(ssh.LaunchPayload);
            Assert.Equal(new[] { localRoot }, launch.RootElement.GetProperty("lockRoots").EnumerateArray().Select(item => item.GetString()).ToArray());
            Assert.Empty(launch.RootElement.GetProperty("approved_shared_lock_roots").EnumerateArray());
            await service.StartAsync(request, default);
            var second = ServerDirectRun.ParseConfiguration(ssh.Files["v8ci.yaml.direct.json"]);
            Assert.Equal(localRoot, second["profiles"]!["server"]!["infobase"]!["locks"]!["root"]!.GetValue<string>());
            Assert.Equal(original, await File.ReadAllTextAsync(config));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void CollectAndValidateLockRequestsSupportsDeferredServerEnvAndNormalizesTrailingSlash()
    {
        var config = new System.Text.Json.Nodes.JsonObject
        {
            ["profiles"] = new System.Text.Json.Nodes.JsonObject
            {
                ["server"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["infobase"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["locks"] = new System.Text.Json.Nodes.JsonObject
                        {
                            ["mode"] = "shared",
                            ["root"] = "/srv/V8-Ci/Locks/Db/"
                        }
                    }
                }
            },
            ["report"] = new System.Text.Json.Nodes.JsonObject
            {
                ["publish"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["allure"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["locks"] = new System.Text.Json.Nodes.JsonObject
                        {
                            ["root"] = "${SERVER_ALLURE_LOCK}"
                        }
                    }
                }
            }
        };

        var deferred = ServerDirectRun.CollectAndValidateLockRequests(
            config,
            Path.GetTempPath(),
            new Dictionary<string, string>(),
            allowDeferredServerEnv: true);

        Assert.Empty(deferred.LocalLocations);
        Assert.Equal(2, deferred.SharedRequests.Count);
        var dbReq = Assert.Single(deferred.SharedRequests, r => r.TargetKind == "database");
        Assert.Equal("profiles.server.infobase.locks", dbReq.FieldPath);
        Assert.Equal("/srv/V8-Ci/Locks/Db", dbReq.ExpandedPath);
        Assert.False(dbReq.IsDeferredServerEnv);
        Assert.Equal("/srv/V8-Ci/Locks/Db", dbReq.LocksNode["root"]!.GetValue<string>());

        var allureReq = Assert.Single(deferred.SharedRequests, r => r.TargetKind == "allure");
        Assert.Equal("report.publish.allure.locks", allureReq.FieldPath);
        Assert.Null(allureReq.ExpandedPath);
        Assert.Equal("SERVER_ALLURE_LOCK", allureReq.EnvVarName);
        Assert.True(allureReq.IsDeferredServerEnv);
        Assert.Equal("${SERVER_ALLURE_LOCK}", allureReq.LocksNode["root"]!.GetValue<string>());

        var resolvedKeys = new HashSet<string>(StringComparer.Ordinal) { "SERVER_ALLURE_LOCK" };
        var serverKnown = ServerDirectRun.CollectAndValidateLockRequests(
            config,
            Path.GetTempPath(),
            new Dictionary<string, string>(),
            serverEnvKeys: resolvedKeys,
            allowDeferredServerEnv: false);
        var knownAllure = Assert.Single(serverKnown.SharedRequests, r => r.TargetKind == "allure");
        Assert.Null(knownAllure.ExpandedPath);
        Assert.Equal("SERVER_ALLURE_LOCK", knownAllure.EnvVarName);
        Assert.False(knownAllure.IsDeferredServerEnv);
    }

    [Theory]
    [InlineData("""{"infobase":{"locks":"invalid"}}""")]
    [InlineData("""{"infobase":{"locks":{"mode":"custom","root":"/srv/locks"}}}""")]
    [InlineData("""{"infobase":{"locks":{"mode":123,"root":"/srv/locks"}}}""")]
    [InlineData("""{"infobase":{"locks":{"mode":"shared"}}}""")]
    [InlineData("""{"infobase":{"locks":{"mode":"shared","root":42}}}""")]
    public void CollectAndValidateLockRequestsRejectsMalformedLocksStructure(string json)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        Assert.Throws<IOException>(() =>
            ServerDirectRun.CollectAndValidateLockRequests(node, Path.GetTempPath(), new Dictionary<string, string>()));
    }
    [Fact]
    public async Task ExplicitImageIdRejectsRetaggedSelectionBeforeUpload()
    {
        var directory=Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName,"src"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName,"v8project.yaml"),"source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var config=Path.Combine(directory.FullName,"v8ci.yaml");
            await File.WriteAllTextAsync(config,"profiles: {server: {executor: {type: docker}}}\npipelines: {ci: [v8.prepare]}\n");
            var ssh=new FakeSsh();var service=new ServerDirectRun(ssh,new(){StateRoot="/srv/state"},directory.FullName);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>service.StartAsync(new(directory.FullName,config,"ci","server",null,new Dictionary<string,string>(),"ci:ready")
                {ExpectedImageId="sha256:"+new string('f',64)},default));
            Assert.Empty(ssh.Files);
        }
        finally{directory.Delete(true);}
    }
    [Theory]
    [InlineData(".git/config")]
    [InlineData(".env.production")]
    [InlineData(".ssh/id_rsa")]
    [InlineData(".v8-ci/gui/environment.json")]
    [InlineData("build/v8-ci/run.json")]
    [InlineData("tools/secret.pem")]
    [InlineData("v8project.local.yaml")]
    public void PackageExcludesMachineCredentialsAndGeneratedFiles(string path)=>Assert.True(ServerDirectRun.Excluded(path));

    [Fact]
    public void EnvironmentOnlyContainsExplicitReferences()
    {
        var selected=ServerDirectRun.ParseConfiguration("password: ${DB_PASSWORD}\nimage: ${IMAGE}\n");
        var env=new Dictionary<string,string> { ["DB_PASSWORD"]="secret",["UNRELATED_SECRET"]="never" };
        var names=ServerDirectRun.CollectUsedEnvironmentNames((System.Text.Json.Nodes.JsonObject)selected,new System.Text.Json.Nodes.JsonObject(),"ci",null);
        Assert.Equal("DB_PASSWORD",Assert.Single(names,env.ContainsKey));
        Assert.DoesNotContain("UNRELATED_SECRET",names);
    }

    [Fact]
    public async Task StartPackagesSourcesAndPreservesSelectedProfileWithoutEditingOriginal()
    {
        var directory=Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName,"src"));
            Directory.CreateDirectory(Path.Combine(directory.FullName,".git"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName,"src","module.bsl"),"source");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName,".env"),"unrelated-secret");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName,".git","config"),"credential");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName,"runner.yaml"),"source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName,"v8project.yaml"),"unused: ${NO_COPY}\n");
            const string original="version: 2\nproject: runner.yaml\nexecutor: {type: local, env: [NO_COPY]}\ninfobase: {password: '${NO_COPY}'}\nrelease: {publish: {gitlab: {token: '${NO_COPY}'}}}\nprofiles:\n  file:\n    executor: {type: local, env: [LICENSE]}\n    infobase: {type: file, seed: 'image:/opt/base.dt'}\n  other:\n    infobase: {password: not-selected}\npipelines: {ci: [v8.prepare, {step: v8.test.va, include_tags: [A]}, {step: v8.test.va, include_tags: [B]}, release.publish], release: [{step: release.publish, token: '${NO_COPY}'}]}\n";
            var config=Path.Combine(directory.FullName,"v8ci.yaml"); await File.WriteAllTextAsync(config,original);
            var ssh=new FakeSsh();
            var service=new ServerDirectRun(ssh,new ServerProfile {StateRoot="/srv/state",WorkingImage="ci:ready"},directory.FullName);
            var submission=await service.StartAsync(new(directory.FullName,config,"ci","file",["v8.prepare","v8.test.va.3"],new Dictionary<string,string> { ["LICENSE"]="license" },"ci:ready"),default);
            Assert.Equal(original,await File.ReadAllTextAsync(config));
            Assert.Equal("ci:ready",submission.ImageReference);
            Assert.Equal("sha256:"+new string('a',64),submission.ImageId);
            Assert.Contains("src/module.bsl",ssh.Files.Keys);
            Assert.StartsWith("{",ssh.Files["runner.yaml"]);
            Assert.DoesNotContain(".env",ssh.Files.Keys); Assert.DoesNotContain(".git/config",ssh.Files.Keys);
            using var effective=JsonDocument.Parse(ssh.Files["v8ci.yaml.direct.json"]);
            var profile=effective.RootElement.GetProperty("profiles");
            Assert.Single(profile.EnumerateObject());
            Assert.Single(effective.RootElement.GetProperty("pipelines").EnumerateObject());
            Assert.False(effective.RootElement.TryGetProperty("release",out _));
            Assert.False(effective.RootElement.TryGetProperty("infobase",out _));
            Assert.Equal("docker",profile.GetProperty("file").GetProperty("executor").GetProperty("type").GetString());
            Assert.Contains("\"LICENSE\":\"license\"",ssh.LaunchPayload);
            Assert.DoesNotContain("NO_COPY",ssh.LaunchPayload);
            using var launch = JsonDocument.Parse(ssh.LaunchPayload);
            var args = launch.RootElement.GetProperty("args").EnumerateArray().Select(value => value.GetString()).ToArray();
            Assert.Equal(new[] { "v8.prepare", "v8.test.va.3" }, args.Where((_, index) => index > 0 && args[index - 1] == "--only-stage"));
            Assert.Equal(submission.Root+"/policy.json",submission.PolicyPath);
            Assert.Matches(@"/direct/[^/]+/\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}(?:-\d+)?$",submission.Root);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task PrimaryVanessaPathAndProcessingFileAreIncludedInSshPackage()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "src"));
            Directory.CreateDirectory(Path.Combine(directory.FullName, "tools"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "tools/vanessa-automation-single.epf"), "processing");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"),
                "source-set: [{name: main, type: CONFIGURATION, path: src}]\ntools: {va: {epf_path: tools/vanessa-automation-single.epf}}\n");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.local.yaml"), "tools: {platform: {path: 'C:/local-only'}}\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\nprofiles: {file: {executor: {type: docker}}}\npipelines: {ci: [v8.prepare]}\n");
            var ssh = new FakeSsh();
            await new ServerDirectRun(ssh, new() { StateRoot = "/srv/state" }, directory.FullName).StartAsync(
                new(directory.FullName, config, "ci", "file", null, new Dictionary<string, string>(), "ci:ready"), default);
            using var project = JsonDocument.Parse(ssh.Files["v8project.yaml"]);
            Assert.Equal("tools/vanessa-automation-single.epf", project.RootElement.GetProperty("tools").GetProperty("va").GetProperty("epf_path").GetString());
            Assert.Equal("processing", ssh.Files["tools/vanessa-automation-single.epf"]);
            Assert.DoesNotContain("v8project.local.yaml", ssh.Files.Keys);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task ExternalDependencyFailsBeforeAnyRemoteMutation()
    {
        var directory=Directory.CreateTempSubdirectory();
        try
        {
            var config=Path.Combine(directory.FullName,"v8ci.yaml");
            await File.WriteAllTextAsync(config,"project: ../external/v8project.yaml\nprofiles: {file: {executor: {type: local}}}\npipelines: {ci: [v8.prepare]}\n");
            var ssh=new FakeSsh();
            await Assert.ThrowsAsync<IOException>(()=>new ServerDirectRun(ssh,new(),directory.FullName).StartAsync(new(directory.FullName,config,"ci","file",null,new Dictionary<string,string>(),"ci:ready"),default));
            Assert.Equal(0,ssh.Calls);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task ExplicitSourceDependencyCannotBeSilentlyDropped()
    {
        var directory=Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName,"src","bin"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName,"src","bin","required.dll"),"dependency");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName,"v8project.yaml"),"source-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var config=Path.Combine(directory.FullName,"v8ci.yaml");
            await File.WriteAllTextAsync(config,"profiles: {file: {executor: {type: local}}}\npipelines: {ci: [v8.prepare]}\n");
            var ssh=new FakeSsh();
            await Assert.ThrowsAsync<IOException>(()=>new ServerDirectRun(ssh,new(),directory.FullName).StartAsync(new(directory.FullName,config,"ci","file",null,new Dictionary<string,string>(),"ci:ready"),default));
            Assert.Equal(0,ssh.Calls);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task HistoryKeepsStoredLegacyAndReadableRootsAndRejectsTraversal()
    {
        var ssh=new FakeSsh();
        var service=new ServerDirectRun(ssh,new(){StateRoot="/srv/state"},Path.GetTempPath());
        DirectRunSubmission Entry(string root,string id)=>new(id,root,root+"/workspace/v8ci.json","ci","file") {PolicyPath=root+"/policy.json"};
        var oldId=Guid.NewGuid().ToString();
        var old=Entry(service.ProjectRoot+"/"+oldId,oldId);
        var current=Entry("/srv/state/direct/project/2026-12-04_12-00-00-2",Guid.NewGuid().ToString());
        var traversal=Entry("/srv/state/direct/../2026-12-04_12-00-00",Guid.NewGuid().ToString());
        ssh.History=JsonSerializer.Serialize(new[]{old,current,traversal});
        Assert.Equal(new[]{old,current},await service.ListAsync(default));
        await service.CancelAsync(old,default);
        await service.CancelAsync(current,default);
    }

    [Fact]
    public async Task CancellationRejectsForeignSubmissionWithoutSsh()
    {
        var ssh=new FakeSsh();
        var service=new ServerDirectRun(ssh,new(),Path.GetTempPath());
        await Assert.ThrowsAsync<IOException>(()=>service.CancelAsync(new(Guid.NewGuid().ToString(),"/srv/foreign","/srv/foreign/workspace/v8ci.json","ci","file"),default));
        Assert.Equal(0,ssh.Calls);
    }

    [Theory]
    [InlineData(true,false,true)]
    [InlineData(false,true,false)]
    public async Task FailedTransferRemovesOnlyUndispatchedStaging(bool failUpload,bool failLaunch,bool shouldClean)
    {
        var directory=Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName,"v8project.yaml"),"format: EDT\n");
            var config=Path.Combine(directory.FullName,"v8ci.yaml");
            await File.WriteAllTextAsync(config,"profiles: {file: {executor: {type: local}}}\npipelines: {ci: [v8.prepare]}\n");
            var ssh=new FakeSsh { FailUpload=failUpload, FailLaunch=failLaunch };
            await Assert.ThrowsAsync<IOException>(()=>new ServerDirectRun(ssh,new(){WorkingImage="ci:ready"},directory.FullName)
                .StartAsync(new(directory.FullName,config,"ci","file",null,new Dictionary<string,string>(),"ci:ready"),default));
            Assert.Equal(shouldClean,ssh.CleanupRequested);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void OrdinaryRunMetadataMapsToExistingRemoteSnapshotAndRejectsForeignLogs()
    {
        var submission=new DirectRunSubmission(Guid.NewGuid().ToString(),"/srv/submission","/srv/submission/workspace/v8ci.json","ci","file");
        var id=Guid.NewGuid().ToString();
        const string plan="""{"nodes":[{"id":"v8.prepare","ordinal":0,"step":{"type":"built-in","kind":"v8.prepare"},"dependencies":[]}]}""";
        const string state="""{"lifecycle":{"phase":"running"},"states":{"v8.prepare":{"state":"running"}},"stage_logs":{"v8.prepare":{"step_id":"v8.prepare","plan_position":0,"relative_path":"v8_prepare.log"}}}""";
        var root="/srv/submission/workspace/build/v8-ci/"+id;
        var parsed=ServerDirectRun.ParseRun(submission,id,root,plan,state);
        Assert.Equal(submission.Id,parsed.PipelineId);
        Assert.Equal("v8_prepare.log",parsed.Logs["v8.prepare"]);
        Assert.Throws<IOException>(()=>ServerDirectRun.ParseRun(submission,id,root,plan,state.Replace("v8_prepare.log","../credentials")));
        Assert.Throws<IOException>(()=>ServerDirectRun.ParseRun(submission,id,"/srv/foreign/"+id,plan,state));
    }

    [Theory]
    [InlineData(false, "--only-stage", 1)]
    [InlineData(true, "Конфигурация изменилась", 0)]
    public async Task PartialLaunchRejectsLegacyCliOrStaleConfigurationBeforeUpload(bool stale, string message, int sshCalls)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 1\nprofiles: {file: {}}\npipelines: {ci: [v8.prepare]}\n");
            var (_, originalHash) = await ServerDirectRun.ReadDirectConfigurationAsync(config, default);
            if (stale) await File.AppendAllTextAsync(config, "# changed after stage selection\n");
            var ssh = new FakeSsh { LegacyCli = true };
            var service = new ServerDirectRun(ssh, new ServerProfile { BinaryPath = "/opt/custom/v8-ci" }, directory.FullName);
            var error = await Assert.ThrowsAsync<DirectStageSelectionException>(() => service.StartAsync(
                new(directory.FullName, config, "ci", "file", ["v8.prepare"], new Dictionary<string, string>(), "ci:ready")
                { ExpectedConfigurationHash = originalHash }, default, ensureAutoCleanup: true));
            Assert.Contains(message, error.Message);
            Assert.Equal(stale ? null : "'/opt/custom/v8-ci' run --help", ssh.HelpCommand);
            Assert.Equal(sshCalls, ssh.Calls);
            Assert.Empty(ssh.Files);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task PartialLaunchDiscardsStagingIfConfigurationChangesDuringServerChecks()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 1\nproject: v8project.yaml\nprofiles: {file: {}}\npipelines: {ci: [v8.prepare]}\n");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "format: DESIGNER\n");
            var (_, hash) = await ServerDirectRun.ReadDirectConfigurationAsync(config, default);
            var ssh = new FakeSsh { OnCapabilityProbe = () => File.AppendAllText(config, "# changed during probe\n") };
            var service = new ServerDirectRun(ssh, new ServerProfile { WorkingImage = "ci:ready" }, directory.FullName);
            var error = await Assert.ThrowsAsync<DirectStageSelectionException>(() => service.StartAsync(
                new(directory.FullName, config, "ci", "file", ["v8.prepare"], new Dictionary<string, string>(), "ci:ready")
                { ExpectedConfigurationHash = hash }, default));
            Assert.True(error.ConfigurationChanged);
            Assert.True(ssh.CleanupRequested);
            Assert.Empty(ssh.Files);
            Assert.Empty(ssh.LaunchPayload);
        }
        finally { directory.Delete(true); }
    }

    private sealed class FakeSsh:IServerSsh
    {
        internal int Calls; internal readonly List<string> Commands = []; internal readonly List<string> Stdins = []; internal readonly List<string> Trace = []; internal string LaunchPayload="";
        internal bool FailUpload, FailUploadAfterRead, SlowUpload, FailLaunch, CleanupRequested, LegacyImage;
        internal string? History;
        internal bool LegacyCli;
        internal Action? OnCapabilityProbe;
        internal string? HelpCommand;
        internal string[] RemoteEnvKeys = [];
        internal SharedLockStatus SharedInspectStatus = SharedLockStatus.Ready;
        internal string[]? ConfirmedSharedRoots;
        internal Dictionary<string,string> Files=new();
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            Calls++;
            Commands.Add(command);
            if (standardInput is not null) Stdins.Add(standardInput);
            if (command.EndsWith(" run --help", StringComparison.Ordinal))
            {
                HelpCommand = command;
                Trace.Add("help");
                OnCapabilityProbe?.Invoke();
                return Task.FromResult(new ServerCommandResult(0, LegacyCli ? "Usage: run" : "Options:\n    --only-stage <ONLY_STAGE>\n", ""));
            }
            if (standardInput?.Contains("# inspect-env-file") == true)
            {
                Trace.Add("inspect-env");
                return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(RemoteEnvKeys), ""));
            }
            if (standardInput?.Contains("\ninspect_shared_locks_main()") == true)
            {
                Trace.Add("inspect-shared");
                using var encoded = JsonDocument.Parse(standardInput.Split('\n')[1]["p=json.loads(".Length..^1]);
                using var payload = JsonDocument.Parse(encoded.RootElement.GetString()!);
                var reqPaths = payload.RootElement.GetProperty("requests").EnumerateArray()
                    .Select(r => r.TryGetProperty("expandedPath", out var ep) && ep.ValueKind == JsonValueKind.String ? ep.GetString()! : null)
                    .Where(v => v is not null)
                    .Cast<string>()
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(v => v, StringComparer.Ordinal)
                    .ToArray();
                var roots = ConfirmedSharedRoots ?? reqPaths;
                if (SharedInspectStatus == SharedLockStatus.Fixable)
                {
                    return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(new
                    {
                        status = "Fixable",
                        confirmedApprovedRoots = Array.Empty<string>(),
                        repairPlan = new
                        {
                            policyPath = payload.RootElement.GetProperty("policyPath").GetString(),
                            policyFingerprint = new string('a', 64),
                            sshUser = "ci",
                            requiresPrivilegeEscalation = true,
                            approvedRootsToAdd = roots,
                            directoriesToPrepare = Array.Empty<object>(),
                            grantPolicyRead = false,
                            recommendedGroup = "v8ci",
                            groupCandidates = new[] { new { name = "v8ci", gid = 1000 } },
                            diagnostics = new[] { new { code = "root_not_approved", fieldPath = "infobase.locks", pathDisplay = roots.FirstOrDefault() ?? "", reason = "Каталог не разрешён.", fixable = true } }
                        },
                        diagnostics = new[] { new { code = "root_not_approved", fieldPath = "infobase.locks", pathDisplay = roots.FirstOrDefault() ?? "", reason = "Каталог не разрешён.", fixable = true } }
                    }), ""));
                }
                if (SharedInspectStatus == SharedLockStatus.Blocked)
                {
                    return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(new
                    {
                        status = "Blocked",
                        confirmedApprovedRoots = Array.Empty<string>(),
                        repairPlan = (object?)null,
                        diagnostics = new[] { new { code = "path_symlink", fieldPath = "infobase.locks", pathDisplay = roots.FirstOrDefault() ?? "/srv/v8-ci/locks/db", reason = "Запуск запрещён из-за ссылки.", fixable = false } }
                    }), ""));
                }
                return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(new
                {
                    status = "Ready",
                    confirmedApprovedRoots = roots,
                    repairPlan = (object?)null,
                    diagnostics = Array.Empty<object>()
                }), ""));
            }
            if (standardInput?.Contains("\napply_shared_lock_repair_main()") == true)
            {
                Trace.Add("repair-shared");
                SharedInspectStatus = SharedLockStatus.Ready;
                return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(new { ok = true, stale = false, error = (string?)null, completedActions = new[] { "ok" }, pendingActions = Array.Empty<string>() }), ""));
            }
            if (standardInput?.Contains("# inspect-auto-clean", StringComparison.Ordinal) == true)
            {
                Trace.Add("auto-clean");
                return Task.FromResult(new ServerCommandResult(0, "[]", ""));
            }
            if (History is not null && standardInput?.Contains("result=[]")==true)
                return Task.FromResult(new ServerCommandResult(0,History,""));
            if(standardInput?.Contains("def allocate(")==true)
            {
                using var encoded=JsonDocument.Parse(standardInput.Split('\n')[1]["p=json.loads(".Length..^1]);
                using var payload=JsonDocument.Parse(encoded.RootElement.GetString()!);
                var value=payload.RootElement;
                if(value.TryGetProperty("identities",out var identities))
                {
                    Trace.Add("allocate-local-locks");
                    return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(identities.EnumerateArray().ToDictionary(v=>v.GetString()!,v=>value.GetProperty("home").GetString()+"/"+v.GetString()!.Split('/')[^1].ToLowerInvariant())),""));
                }
                Trace.Add("prepare");
                return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(value.GetProperty("home").GetString()+"/"+value.GetProperty("name").GetString()+"/2026-12-04_12-00-00"),""));
            }
            if(standardInput?.Contains("# managed-scanner-probe")==true)
            {
                Trace.Add("scanner-probe");
                return Task.FromResult(new ServerCommandResult(0,JsonSerializer.Serialize(new {Context="default",Endpoint="unix:///var/run/docker.sock",ImageId="sha256:"+new string('b',64)}),""));
            }
            if(standardInput?.Contains("# discard-staging")==true) CleanupRequested=true;
            var hash="sha256:"+new string('a',64);
            if(command.Contains("image ls --digests")) return Task.FromResult(new ServerCommandResult(0,"ci\tready\t"+hash+"\t<none>",""));
            if(command.Contains("label=v8-ci.runtime")) return Task.FromResult(new ServerCommandResult(0,LegacyImage ? "" : hash,""));
            if(standardInput?.Contains("tarfile.open")==true)
            {
                Trace.Add("launch");
                if(FailLaunch) throw new IOException("SSH response lost after launch dispatch");
                using var document=JsonDocument.Parse(standardInput.Split('\n')[1]["p=json.loads(".Length..^1]);
                LaunchPayload=document.RootElement.GetString()!;
            }
            return Task.FromResult(new ServerCommandResult(0,"started",""));
        }
        public async Task UploadAsync(Stream source,string remotePath,CancellationToken ct)
        {
            Trace.Add("upload");
            if(FailUpload) throw new IOException("Transfer interrupted");
            if(SlowUpload) await Task.Delay(250,ct);
            using var gzip=new GZipStream(source,CompressionMode.Decompress,leaveOpen:true);
            using var tar=new TarReader(gzip);
            while(await tar.GetNextEntryAsync(cancellationToken:ct) is { } entry)
            { using var reader=new StreamReader(entry.DataStream!); Files[entry.Name]=await reader.ReadToEndAsync(ct); }
            if(FailUploadAfterRead) throw new IOException("Transfer interrupted after reading archive");
        }
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct)=>throw new NotSupportedException();
    }
}
