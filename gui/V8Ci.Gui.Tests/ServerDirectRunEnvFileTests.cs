using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerDirectRunEnvFileTests
{
    [Fact]
    public void ExpandedStageSelectionKeepsEnvironmentForSelectedIds()
    {
        var config = System.Text.Json.Nodes.JsonNode.Parse("""
            {
                "prepare": {"after": [{"env": ["AFTER_PREPARE"]}]},
                "pipelines": {"ci": {"steps": [
                    {"id": "prep", "step": "v8.prepare"},
                    {"id": "hook", "step": "exec", "env": ["SELECTED_ENV"]},
                    {"id": "other", "step": "exec", "env": ["UNSELECTED_ENV"]}
                ]}}
            }
            """)!.AsObject();
        var names = ServerDirectRun.CollectUsedEnvironmentNames(config, new(), "ci", ["prep", "hook"]);
        Assert.Contains("AFTER_PREPARE", names);
        Assert.Contains("SELECTED_ENV", names);
        Assert.DoesNotContain("UNSELECTED_ENV", names);
    }

    [Theory]
    [InlineData(true, "publish", true)]
    [InlineData(false, "publish", false)]
    [InlineData(true, "hook", false)]
    [InlineData(false, "publish", false, true)]
    [InlineData(true, "publish", true, true)]
    public void AllureCredentialsAreForwardedOnlyForSelectedAuthorizedPublication(bool auth, string selected, bool expected, bool legacy = false)
    {
        var config = System.Text.Json.Nodes.JsonNode.Parse("""
            {
                "report": {"publish": {"allure": {"auth": {
                    "enabled": false, "username": "${CUSTOM_USER}", "password": "${CUSTOM_PASSWORD}"
                }}}},
                "pipelines": {"ci": {"steps": [
                    {"id": "publish", "step": "report.publish"},
                    {"id": "hook", "step": "exec", "env": ["OTHER_ENV"]}
                ]}}
            }
            """)!.AsObject();
        config["report"]!["publish"]!["allure"]!["auth"]!["enabled"] = auth;
        if (legacy)
        {
            config["version"] = 1;
            config["allure"] = config["report"]!["publish"]!["allure"]!.DeepClone();
            config.Remove("report");
        }
        var names = ServerDirectRun.CollectUsedEnvironmentNames(config, new(), "ci", [selected]);
        Assert.Equal(expected, names.Contains("CUSTOM_USER"));
        Assert.Equal(expected, names.Contains("CUSTOM_PASSWORD"));
        Assert.Equal(selected == "hook", names.Contains("OTHER_ENV"));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "")]
    public void ValidateCiEnvFilePath_MissingOrEmpty_ReturnsNull(bool present, string? value)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (present) env["CI_ENV_FILE"] = value!;
        Assert.Null(ServerDirectRun.ValidateCiEnvFilePath(env));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("relative.env")]
    [InlineData(@"C:\work\project.env")]
    [InlineData("   ")]
    [InlineData("/etc/ci/../secret.env")]
    public void ValidateCiEnvFilePath_RejectsRootRelativeWindowsAndWhitespace(string badPath)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = badPath };
        var error = Assert.Throws<IOException>(() => ServerDirectRun.ValidateCiEnvFilePath(env));
        Assert.Contains("CI_ENV_FILE", error.Message);
        Assert.Contains(badPath, error.Message);
    }

    [Fact]
    public void ValidateCiEnvFilePath_AcceptsValidAbsolutePosixPath()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/project.env" };
        Assert.Equal("/etc/v8-ci/project.env", ServerDirectRun.ValidateCiEnvFilePath(env));
    }

    [Fact]
    public void EnvFileParser_ParsesValidSyntaxWithoutShellExecution()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var envPath = Path.Combine(directory.FullName, "project.env");
            var content = "\ufeff# header comment\r\n" +
                          "\r\n" +
                          "KEY=val\r\n" +
                          "EMPTY=\n" +
                          "  export  SPACED = 'a $b $(whoami)' # trailing comment\n" +
                          "DQ=\"line1\\nline2\\\"\\\\\\t\"\n" +
                          "INLINE=plain_val # inline comment\n" +
                          "EMPTY_COMMENT= # comment after space\n" +
                          "DUP=first\n" +
                          "DUP=second\n" +
                          "dup=lowercase\n";
            File.WriteAllText(envPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         "import json, sys\n" +
                         "print(json.dumps(read_ci_env_file(sys.argv[1])))\n";
            var (code, stdout, stderr) = RunPython(script, envPath);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stdout)!;
            Assert.Equal("val", parsed["KEY"]);
            Assert.Equal("", parsed["EMPTY"]);
            Assert.Equal("a $b $(whoami)", parsed["SPACED"]);
            Assert.Equal("line1\nline2\"\\\t", parsed["DQ"]);
            Assert.Equal("plain_val", parsed["INLINE"]);
            Assert.Equal("", parsed["EMPTY_COMMENT"]);
            Assert.Equal("second", parsed["DUP"]);
            Assert.Equal("lowercase", parsed["dup"]);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("NO_EQUALS_LINE_secret_value\n", "secret_value", 1)]
    [InlineData("VALID=1\n1BAD=secret_value\n", "secret_value", 2)]
    [InlineData("UNCLOSED=\"secret_value\n", "secret_value", 1)]
    [InlineData("BAD_ESC=\"\\xsecret_value\"\n", "secret_value", 1)]
    [InlineData("TAIL='ok' extra_secret_value\n", "extra_secret_value", 1)]
    [InlineData("NUL=secret\0value\n", "secret", 1)]
    public void EnvFileParser_RejectsInvalidSyntaxWithoutLeakingValues(string content, string secretSnippet, int expectedLine)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var envPath = Path.Combine(directory.FullName, "bad.env");
            File.WriteAllText(envPath, content, Encoding.UTF8);

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         "import sys\n" +
                         "try:\n" +
                         "    read_ci_env_file(sys.argv[1])\n" +
                         "except Exception as exc:\n" +
                         "    print(str(exc), file=sys.stderr)\n" +
                         "    sys.exit(1)\n";
            var (code, _, stderr) = RunPython(script, envPath);
            Assert.Equal(1, code);
            Assert.Contains(envPath, stderr);
            if (!content.Contains('\0'))
                Assert.Contains(expectedLine.ToString(), stderr);
            Assert.DoesNotContain(secretSnippet, stderr);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_InvalidLocalCiEnvFile_FailsWithZeroSshCalls()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "format: DESIGNER\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "profiles: {file: {}}\npipelines: {ci: [v8.prepare]}\n");
            var ssh = new FakeSsh();
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "relative.env" };
            var error = await Assert.ThrowsAsync<IOException>(() => new ServerDirectRun(ssh, new(), directory.FullName)
                .StartAsync(new(directory.FullName, config, "ci", "file", null, env, "ci:ready"), default));
            Assert.Contains("CI_ENV_FILE", error.Message);
            Assert.Contains("relative.env", error.Message);
            Assert.Equal(0, ssh.Calls);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_StaleConfigWithCiEnvFile_FailsWithZeroSshCalls()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "format: DESIGNER\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "profiles: {file: {}}\npipelines: {ci: [v8.prepare]}\n");
            var (_, originalHash) = await ServerDirectRun.ReadDirectConfigurationAsync(config, default);
            await File.AppendAllTextAsync(config, "# modified\n");
            var ssh = new FakeSsh { RemoteEnvKeys = ["SERVER_VAR"] };
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/project.env" };
            await Assert.ThrowsAsync<DirectStageSelectionException>(() => new ServerDirectRun(ssh, new(), directory.FullName)
                .StartAsync(new(directory.FullName, config, "ci", "file", ["v8.prepare"], env, "ci:ready")
                { ExpectedConfigurationHash = originalHash }, default));
            Assert.Equal(0, ssh.Calls);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_UnreachableRemoteCiEnvFile_FailsBeforePrepareAndArchive()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "format: DESIGNER\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "profiles: {file: {}}\npipelines: {ci: [v8.prepare]}\n");
            var ssh = new FakeSsh { InspectEnvError = "/etc/v8-ci/missing.env: No such file or directory" };
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/missing.env" };
            var error = await Assert.ThrowsAsync<IOException>(() => new ServerDirectRun(ssh, new(), directory.FullName)
                .StartAsync(new(directory.FullName, config, "ci", "file", null, env, "ci:ready"), default));
            Assert.Contains("/etc/v8-ci/missing.env", error.Message);
            Assert.Contains("No such file", error.Message);
            Assert.Equal(1, ssh.Calls);
            Assert.False(ssh.PrepareCalled);
            Assert.False(ssh.UploadCalled);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_PopulatesAllowedEnvFromServerKeysAndExecEnv_WithoutLeakingValuesToRequest()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "format: DESIGNER\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "prepare:\n" +
                "  after:\n" +
                "    - exec: echo\n" +
                "      env: [PREP_ENV]\n" +
                "sonar:\n" +
                "  server_url: https://sonar.example\n" +
                "  project_key: proj\n" +
                "  token_env: SERVER_SONAR\n" +
                "profiles:\n" +
                "  file:\n" +
                "    executor:\n" +
                "      env: [EXEC_VAR]\n" +
                "pipelines:\n" +
                "  ci:\n" +
                "    - step: exec\n" +
                "      command: ${SERVER_ONLY}\n" +
                "      env: [PIPE_ENV]\n" +
                "    - sonar.scan\n");
            var ssh = new FakeSsh
            {
                RemoteEnvKeys = ["SERVER_ONLY", "SERVER_SONAR", "EXEC_VAR", "PREP_ENV", "PIPE_ENV", "UNUSED_KEY"]
            };
            var env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["CI_ENV_FILE"] = "/etc/v8-ci/project.env",
                ["LOCAL_OVERRIDE"] = "local_val",
                ["EXEC_VAR"] = "local_exec_override"
            };
            var profile = new ServerProfile { DockerConfigPath = "/etc/docker/ci" };
            await new ServerDirectRun(ssh, profile, directory.FullName)
                .StartAsync(new(directory.FullName, config, "ci", "file", null, env, "ci:ready"), default);

            using var payload = JsonDocument.Parse(ssh.LaunchPayload);
            var root = payload.RootElement;
            Assert.Equal("/etc/v8-ci/project.env", root.GetProperty("ci_env_file").GetString());

            var allowed = root.GetProperty("allowed_env").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("SERVER_ONLY", allowed);
            Assert.Contains("SERVER_SONAR", allowed);
            Assert.Contains("EXEC_VAR", allowed);
            Assert.Contains("PREP_ENV", allowed);
            Assert.Contains("PIPE_ENV", allowed);
            Assert.Contains("DOCKER_CONFIG", allowed);
            Assert.DoesNotContain("UNUSED_KEY", allowed);

            var reqEnv = root.GetProperty("environment").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
            Assert.Equal("local_exec_override", reqEnv["EXEC_VAR"]);
            Assert.Equal("/etc/docker/ci", reqEnv["DOCKER_CONFIG"]);
            Assert.False(reqEnv.ContainsKey("SERVER_ONLY"));
            Assert.False(reqEnv.ContainsKey("SERVER_SONAR"));
            Assert.False(reqEnv.ContainsKey("PREP_ENV"));
            Assert.False(reqEnv.ContainsKey("PIPE_ENV"));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_ServerOnlyVarInProjectOrLockRoot_ReportsClearError()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "format: DESIGNER\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "project: ${SERVER_PATH}/v8project.yaml\nprofiles: {file: {}}\npipelines: {ci: [v8.prepare]}\n");
            var ssh = new FakeSsh { RemoteEnvKeys = ["SERVER_PATH"] };
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/project.env" };
            var error = await Assert.ThrowsAsync<IOException>(() => new ServerDirectRun(ssh, new(), directory.FullName)
                .StartAsync(new(directory.FullName, config, "ci", "file", null, env, "ci:ready"), default));
            Assert.Contains("SERVER_PATH", error.Message);
            Assert.Contains("CI_ENV_FILE", error.Message);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Worker_MergesOnlyAllowedEnv_WithLocalOverridePriority()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var envPath = Path.Combine(directory.FullName, "project.env");
            File.WriteAllText(envPath,
                "SHARED=from_file\n" +
                "SERVER_ONLY=from_file\n" +
                "GITLAB_CI=true\n" +
                "PATH=/evil/bin\n", Encoding.UTF8);

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.WorkerBuildEnvironmentPython + "\n" +
                         "import json, pathlib, sys\n" +
                         "base_env = {'SHARED': 'from_os', 'SERVER_ONLY': 'from_os', 'PATH': '/usr/bin'}\n" +
                         "req = {'ci_env_file': sys.argv[1], 'allowed_env': ['SHARED', 'SERVER_ONLY'], 'environment': {'SHARED': 'from_local'}}\n" +
                         "merged = build_worker_environment(base_env, req, pathlib.Path(sys.argv[2]))\n" +
                         "print(json.dumps(merged))\n";
            var (code, stdout, stderr) = RunPython(script, envPath, directory.FullName);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            var merged = JsonSerializer.Deserialize<Dictionary<string, string>>(stdout)!;
            Assert.Equal("from_local", merged["SHARED"]);
            Assert.Equal("from_file", merged["SERVER_ONLY"]);
            Assert.Equal("/usr/bin", merged["PATH"]);
            Assert.False(merged.ContainsKey("GITLAB_CI"));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Read_RedactsCiEnvFileValuesDescendingAndMultiline_BeforeDiagnosticMessage()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var runDir = Path.Combine(directory.FullName, "run");
            Directory.CreateDirectory(runDir);
            var envPath = Path.Combine(directory.FullName, "project.env");
            File.WriteAllText(envPath,
                "SHORT=abc\n" +
                "LONG=abcdef\n" +
                "MULTI=\"line1\\nline2\"\n" +
                "WORD=завершился\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(runDir, "ci_env_file.json"), JsonSerializer.Serialize(new { path = envPath }));
            File.WriteAllText(Path.Combine(runDir, "stderr.log"), "err: abcdef and abc and line1 and line2");
            File.WriteAllText(Path.Combine(runDir, "bootstrap.log"), "boot: abcdef");
            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.WorkerBuildEnvironmentPython + "\n" +
                         ServerDirectRun.ReadConsolePython + "\n" +
                         "import json, pathlib, sys\n" +
                         "run_dir = pathlib.Path(sys.argv[1])\n" +
                         "build_worker_environment({}, {'ci_env_file': sys.argv[2], 'allowed_env': []}, run_dir)\n" +
                         "pathlib.Path(sys.argv[2]).write_text('SHORT=rotated_new\\n', encoding='utf-8')\n" +
                         "print(json.dumps(read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'))))\n";
            var (code, stdout, stderr) = RunPython(script, runDir, envPath);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            var console = JsonSerializer.Deserialize<string>(stdout)!;
            Assert.DoesNotContain("abcdef", console);
            Assert.DoesNotContain("abc", console);
            Assert.DoesNotContain("line1", console);
            Assert.DoesNotContain("line2", console);
            Assert.Equal("err: [скрыто] and [скрыто] and [скрыто] and [скрыто]\nboot: [скрыто]", console);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Read_RedactsSecretCrossing64KiBTailBoundary()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var runDir = Path.Combine(directory.FullName, "run");
            Directory.CreateDirectory(runDir);
            var envPath = Path.Combine(directory.FullName, "project.env");
            var secret = "SUPER_SECRET_TOKEN_1234567890";
            File.WriteAllText(envPath, $"TOKEN={secret}\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(runDir, "ci_env_file.json"), JsonSerializer.Serialize(new { path = envPath }));

            var prefix = new string('A', 70000 - 65536 - 10);
            var tail = new string('B', 65536 - (secret.Length - 10));
            File.WriteAllText(Path.Combine(runDir, "stderr.log"), prefix + secret + tail, Encoding.UTF8);

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.WorkerBuildEnvironmentPython + "\n" +
                         ServerDirectRun.ReadConsolePython + "\n" +
                         "import json, pathlib, sys\n" +
                         "run_dir = pathlib.Path(sys.argv[1])\n" +
                         "build_worker_environment({}, {'ci_env_file': sys.argv[2], 'allowed_env': []}, run_dir)\n" +
                         "print(json.dumps(read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'))))\n";
            var (code, stdout, stderr) = RunPython(script, runDir, envPath);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            var console = JsonSerializer.Deserialize<string>(stdout)!;
            Assert.DoesNotContain("1234567890", console);
            Assert.Contains("[скрыто]", console);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Read_WhenCiEnvFileMissingOrCorrupt_FailsClosedOnConsoleButPreservesRunState()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var runDir = Path.Combine(directory.FullName, "run");
            Directory.CreateDirectory(runDir);
            var missingPath = Path.Combine(directory.FullName, "deleted.env");
            File.WriteAllText(Path.Combine(runDir, "ci_env_file.json"), JsonSerializer.Serialize(new { path = missingPath }));
            File.WriteAllText(Path.Combine(runDir, "stderr.log"), "secret_must_not_leak", Encoding.UTF8);

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.ReadConsolePython + "\n" +
                         "import json, pathlib, sys\n" +
                         "print(json.dumps(read_redacted_console(pathlib.Path(sys.argv[1]), lambda p: p.read_text(encoding='utf-8'))))\n";
            var (code, stdout, stderr) = RunPython(script, runDir);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            var console = JsonSerializer.Deserialize<string>(stdout)!;
            Assert.DoesNotContain("secret_must_not_leak", console);
            Assert.Contains("Вывод консоли скрыт", console);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Worker_WhenCiEnvFileFailsAtLaunch_WritesStructuredError_And_ReadSurfacesPathAndReason()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var runDir = Path.Combine(directory.FullName, "run");
            Directory.CreateDirectory(runDir);
            var badEnvPath = Path.Combine(directory.FullName, "broken.env");
            File.WriteAllText(badEnvPath, "BAD_LINE_secret_canary\n");
            File.WriteAllText(Path.Combine(runDir, "ci_env_file.json"), JsonSerializer.Serialize(new { path = badEnvPath }));
            File.WriteAllText(Path.Combine(runDir, "bootstrap.log"), "raw_bootstrap_should_stay_hidden");

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.WorkerBuildEnvironmentPython + "\n" +
                         ServerDirectRun.ReadConsolePython + "\n" +
                         "import json, pathlib, sys\n" +
                         "run_dir = pathlib.Path(sys.argv[1])\n" +
                         "try:\n" +
                         "    build_worker_environment({}, {'ci_env_file': sys.argv[2], 'allowed_env': []}, run_dir)\n" +
                         "except Exception:\n" +
                         "    pass\n" +
                         "print(json.dumps(read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'))))\n";
            var (code, stdout, stderr) = RunPython(script, runDir, badEnvPath);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            var console = JsonSerializer.Deserialize<string>(stdout)!;
            Assert.DoesNotContain("raw_bootstrap_should_stay_hidden", console);
            Assert.DoesNotContain("secret_canary", console);
            Assert.Contains(badEnvPath, console);
            Assert.Contains("ожидается формат KEY=VALUE", console);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Read_WhenActive_WithholdsTrailingSecretPrefix_AndReleasesWhenInactive()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var runDir = Path.Combine(directory.FullName, "run");
            Directory.CreateDirectory(runDir);
            var envPath = Path.Combine(directory.FullName, "project.env");
            File.WriteAllText(envPath, "TOKEN=MY_SUPER_TOKEN_99\n");
            File.WriteAllText(Path.Combine(runDir, "ci_env_file.json"), JsonSerializer.Serialize(new { path = envPath }));
            File.WriteAllText(Path.Combine(runDir, "stderr.log"), "output: MY_SUPER_");

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.WorkerBuildEnvironmentPython + "\n" +
                         ServerDirectRun.ReadConsolePython + "\n" +
                         "import json, pathlib, sys\n" +
                         "run_dir = pathlib.Path(sys.argv[1])\n" +
                         "build_worker_environment({}, {'ci_env_file': sys.argv[2], 'allowed_env': []}, run_dir)\n" +
                         "active_out = read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'), active=True)\n" +
                         "done_out = read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'), active=False)\n" +
                         "print(json.dumps({'active': active_out, 'done': done_out}))\n";
            var (code, stdout, stderr) = RunPython(script, runDir, envPath);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            using var doc = JsonDocument.Parse(stdout);
            Assert.Equal("output: ", doc.RootElement.GetProperty("active").GetString());
            Assert.Equal("output: MY_SUPER_", doc.RootElement.GetProperty("done").GetString());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Read_WhenActive_WithholdsOverlappingLongerSecretPrefix()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var runDir = Path.Combine(directory.FullName, "run");
            Directory.CreateDirectory(runDir);
            var envPath = Path.Combine(directory.FullName, "project.env");
            File.WriteAllText(envPath, "SHORT=admin\nLONG=admin_super_secret\n");
            File.WriteAllText(Path.Combine(runDir, "ci_env_file.json"), JsonSerializer.Serialize(new { path = envPath }));
            File.WriteAllText(Path.Combine(runDir, "stderr.log"), "key=admin_super_");

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.WorkerBuildEnvironmentPython + "\n" +
                         ServerDirectRun.ReadConsolePython + "\n" +
                         "import json, pathlib, sys\n" +
                         "run_dir = pathlib.Path(sys.argv[1])\n" +
                         "build_worker_environment({}, {'ci_env_file': sys.argv[2], 'allowed_env': []}, run_dir)\n" +
                         "active_out = read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'), active=True)\n" +
                         "done_out = read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'), active=False)\n" +
                         "print(json.dumps({'active': active_out, 'done': done_out}))\n";
            var (code, stdout, stderr) = RunPython(script, runDir, envPath);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            using var doc = JsonDocument.Parse(stdout);
            Assert.Equal("key=", doc.RootElement.GetProperty("active").GetString());
            Assert.Equal("key=[скрыто]_super_", doc.RootElement.GetProperty("done").GetString());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Read_WhenActive_DoesNotLeakPrefixOfMatchedSecretOverlappingHoldback()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var runDir = Path.Combine(directory.FullName, "run");
            Directory.CreateDirectory(runDir);
            var envPath = Path.Combine(directory.FullName, "project.env");
            File.WriteAllText(envPath, "S1=abcdef\nS2=defXYZ\n");
            File.WriteAllText(Path.Combine(runDir, "ci_env_file.json"), JsonSerializer.Serialize(new { path = envPath }));
            File.WriteAllText(Path.Combine(runDir, "stderr.log"), "val=abcdef");

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.WorkerBuildEnvironmentPython + "\n" +
                         ServerDirectRun.ReadConsolePython + "\n" +
                         "import json, pathlib, sys\n" +
                         "run_dir = pathlib.Path(sys.argv[1])\n" +
                         "build_worker_environment({}, {'ci_env_file': sys.argv[2], 'allowed_env': []}, run_dir)\n" +
                         "active_out = read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'), active=True)\n" +
                         "done_out = read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'), active=False)\n" +
                         "print(json.dumps({'active': active_out, 'done': done_out}))\n";
            var (code, stdout, stderr) = RunPython(script, runDir, envPath);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            using var doc = JsonDocument.Parse(stdout);
            Assert.Equal("val=", doc.RootElement.GetProperty("active").GetString());
            Assert.Equal("val=[скрыто]", doc.RootElement.GetProperty("done").GetString());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Read_WhenActive_HandlesLargeSecretWithoutQuadraticSlowdown()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var runDir = Path.Combine(directory.FullName, "run");
            Directory.CreateDirectory(runDir);
            var envPath = Path.Combine(directory.FullName, "project.env");
            var bigSecret = new string('X', 200000) + "_END";
            File.WriteAllText(envPath, $"BIG={bigSecret}\n");
            File.WriteAllText(Path.Combine(runDir, "ci_env_file.json"), JsonSerializer.Serialize(new { path = envPath }));
            File.WriteAllText(Path.Combine(runDir, "stderr.log"), "ok " + new string('a', 1000) + new string('X', 100));

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.WorkerBuildEnvironmentPython + "\n" +
                         ServerDirectRun.ReadConsolePython + "\n" +
                         "import json, pathlib, sys\n" +
                         "run_dir = pathlib.Path(sys.argv[1])\n" +
                         "build_worker_environment({}, {'ci_env_file': sys.argv[2], 'allowed_env': []}, run_dir)\n" +
                         "active_out = read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'), active=True)\n" +
                         "print(json.dumps(active_out))\n";
            var (code, stdout, stderr) = RunPython(script, runDir, envPath);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);
            Assert.Equal("ok " + new string('a', 1000), JsonSerializer.Deserialize<string>(stdout));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task DirectRun_EmptyLocalAllureProjectIdWithoutCiEnvFile_UsesGitBranchFallback()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var repo = Path.Combine(directory.FullName, "repo");
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            await File.WriteAllTextAsync(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/feature/local-branch\n");
            var config = Path.Combine(repo, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "report: {allure: {project_id: '${ALLURE_PROJECT_ID}'}}\n" +
                "profiles: {file: {}}\n" +
                "pipelines: {ci: [v8.prepare, report.publish]}\n");
            await File.WriteAllTextAsync(Path.Combine(repo, "v8project.yaml"), "format: DESIGNER\n");

            var project = ProjectCatalog.Resolve(repo);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(directory.FullName, "env"), CancellationToken.None);
            environment.Set("ALLURE_PROJECT_ID", EnvValueKind.Empty, "");

            var snapshot = await environment.CreateSnapshotAsync(new Dictionary<string, string>(), includeAllureProjectIdFallback: false);
            var ssh = new FakeSsh();
            var request = new DirectRunRequest(repo, config, "ci", "file", null, snapshot, "ci:ready")
            {
                ResolveAllureProjectIdFallback = () => environment.ResolveAllureProjectIdFallback(snapshot, null)
            };
            await new ServerDirectRun(ssh, new(), repo).StartAsync(request, default);

            using var payload = JsonDocument.Parse(ssh.LaunchPayload);
            var reqEnv = payload.RootElement.GetProperty("environment").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
            Assert.Equal("feature-local-branch", reqEnv["ALLURE_PROJECT_ID"]);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Read_HandlesHighlyRepetitiveLargeSecretLinearly()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var runDir = Path.Combine(directory.FullName, "run");
            Directory.CreateDirectory(runDir);
            var envPath = Path.Combine(directory.FullName, "project.env");
            File.WriteAllText(envPath, "REP=" + new string('A', 200000) + "\n");
            File.WriteAllText(Path.Combine(runDir, "ci_env_file.json"), JsonSerializer.Serialize(new { path = envPath }));
            File.WriteAllText(Path.Combine(runDir, "stderr.log"), new string('A', 205000));

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.WorkerBuildEnvironmentPython + "\n" +
                         ServerDirectRun.ReadConsolePython + "\n" +
                         "import json, pathlib, sys\n" +
                         "run_dir = pathlib.Path(sys.argv[1])\n" +
                         "build_worker_environment({}, {'ci_env_file': sys.argv[2], 'allowed_env': []}, run_dir)\n" +
                         "print(json.dumps(read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'), active=False)))\n";
            var (code, stdout, stderr) = RunPython(script, runDir, envPath);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);
            Assert.Equal("[скрыто]", JsonSerializer.Deserialize<string>(stdout));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task DirectRun_EmptyLocalAllureProjectIdWithCiEnvFile_DoesNotOverwriteServerValue()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var repo = Path.Combine(directory.FullName, "repo");
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            await File.WriteAllTextAsync(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/feature/local-branch\n");
            var config = Path.Combine(repo, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "report: {allure: {project_id: '${ALLURE_PROJECT_ID}'}}\n" +
                "profiles: {file: {}}\n" +
                "pipelines: {ci: [v8.prepare, report.publish]}\n");
            await File.WriteAllTextAsync(Path.Combine(repo, "v8project.yaml"), "format: DESIGNER\n");

            var project = ProjectCatalog.Resolve(repo);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(directory.FullName, "env"), CancellationToken.None);
            environment.Set("CI_ENV_FILE", EnvValueKind.Value, "/etc/v8-ci/project.env");
            environment.Set("ALLURE_PROJECT_ID", EnvValueKind.Empty, "");

            var snapshot = await environment.CreateSnapshotAsync(new Dictionary<string, string>(), includeAllureProjectIdFallback: false);
            var ssh = new FakeSsh { RemoteEnvKeys = ["ALLURE_PROJECT_ID"] };
            var request = new DirectRunRequest(repo, config, "ci", "file", null, snapshot, "ci:ready")
            {
                ResolveAllureProjectIdFallback = () => environment.ResolveAllureProjectIdFallback(snapshot, null)
            };
            await new ServerDirectRun(ssh, new(), repo).StartAsync(request, default);

            using var payload = JsonDocument.Parse(ssh.LaunchPayload);
            var allowed = payload.RootElement.GetProperty("allowed_env").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
            var reqEnv = payload.RootElement.GetProperty("environment").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
            Assert.Contains("ALLURE_PROJECT_ID", allowed);
            Assert.False(reqEnv.ContainsKey("ALLURE_PROJECT_ID"));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_InvalidLocalRequiredSourceWithCiEnvFile_FailsWithZeroSshCalls()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(directory.FullName, "src", "bin"));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "src", "bin", "bad.dll"), "x");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "source-set: [{name: cf, path: src}]\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "profiles: {file: {}}\npipelines: {ci: [v8.prepare]}\n");
            var ssh = new FakeSsh { RemoteEnvKeys = ["SERVER_VAR"] };
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/project.env" };
            await Assert.ThrowsAsync<IOException>(() => new ServerDirectRun(ssh, new(), directory.FullName)
                .StartAsync(new(directory.FullName, config, "ci", "file", null, env, "ci:ready"), default));
            Assert.Equal(0, ssh.Calls);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task SensitiveValuesCollector_DoesNotIncludeCiEnvFilePathWhenStoredAsSecret()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var repo = Path.Combine(directory.FullName, "repo");
            Directory.CreateDirectory(repo);
            await File.WriteAllTextAsync(Path.Combine(repo, "v8ci.yaml"), "profiles: {file: {}}\npipelines: {ci: [v8.prepare]}\n");
            await File.WriteAllTextAsync(Path.Combine(repo, "v8project.yaml"), "format: DESIGNER\n");
            var project = ProjectCatalog.Resolve(repo);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(directory.FullName, "env"), CancellationToken.None);
            environment.Set("CI_ENV_FILE", EnvValueKind.SecretReference, "/etc/v8-ci/project.env");
            environment.Set("REAL_SECRET", EnvValueKind.SecretReference, "top_secret_token");

            var snapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["CI_ENV_FILE"] = "/etc/v8-ci/project.env",
                ["REAL_SECRET"] = "top_secret_token"
            };
            var collected = SensitiveValuesCollector.Collect(documents, environment, snapshot);
            Assert.DoesNotContain("/etc/v8-ci/project.env", collected);
            Assert.Contains("top_secret_token", collected);
            Assert.False(SensitiveValuesCollector.IsSecretVariable(documents, environment, "CI_ENV_FILE"));
            Assert.True(SensitiveValuesCollector.IsSecretVariable(documents, environment, "REAL_SECRET"));
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectRun_AllureProjectIdInCiEnvFile_NotOverwrittenByGitBranchFallback(bool definedInCiEnvFile)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var repo = Path.Combine(directory.FullName, "repo");
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            await File.WriteAllTextAsync(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/feature/local-branch\n");
            var config = Path.Combine(repo, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "report:\n" +
                "  allure:\n" +
                "    project_id: ${ALLURE_PROJECT_ID}\n" +
                "profiles: {file: {}}\n" +
                "pipelines: {ci: [v8.prepare, report.publish]}\n");
            await File.WriteAllTextAsync(Path.Combine(repo, "v8project.yaml"), "format: DESIGNER\n");

            var project = ProjectCatalog.Resolve(repo);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(directory.FullName, "env"), CancellationToken.None);
            environment.Set("CI_ENV_FILE", EnvValueKind.Value, "/etc/v8-ci/project.env");

            var snapshot = await environment.CreateSnapshotAsync(new Dictionary<string, string>(), includeAllureProjectIdFallback: false);
            var ssh = new FakeSsh { RemoteEnvKeys = definedInCiEnvFile ? ["ALLURE_PROJECT_ID"] : [] };
            var request = new DirectRunRequest(repo, config, "ci", "file", null, snapshot, "ci:ready")
            {
                ResolveAllureProjectIdFallback = () => environment.ResolveAllureProjectIdFallback(snapshot, null)
            };
            await new ServerDirectRun(ssh, new(), repo).StartAsync(request, default);

            using var payload = JsonDocument.Parse(ssh.LaunchPayload);
            var root = payload.RootElement;
            var allowed = root.GetProperty("allowed_env").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
            var reqEnv = root.GetProperty("environment").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());

            Assert.Contains("ALLURE_PROJECT_ID", allowed);
            if (definedInCiEnvFile)
            {
                Assert.False(reqEnv.ContainsKey("ALLURE_PROJECT_ID"));
            }
            else
            {
                Assert.Equal("feature-local-branch", reqEnv["ALLURE_PROJECT_ID"]);
            }
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Read_RedactsOverlappingSecretsAndIgnoresPreBoundaryUtf8SecretPrefix()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var runDir = Path.Combine(directory.FullName, "run");
            Directory.CreateDirectory(runDir);
            var envPath = Path.Combine(directory.FullName, "project.env");
            var cutSecret = "CUT_BEFORE_BOUNDARY_SECRET";
            File.WriteAllText(envPath, $"CUT={cutSecret}\nS1=abcdef\nS2=defghi\n", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(runDir, "ci_env_file.json"), JsonSerializer.Serialize(new { path = envPath }));

            var headBytes = Encoding.UTF8.GetBytes("HEAD_" + cutSecret + "_TAIL_");
            var utf8Tail = Encoding.UTF8.GetBytes(new string('Ж', 32770) + " abcdefghi ");
            var logBytes = new byte[headBytes.Length + utf8Tail.Length];
            Buffer.BlockCopy(headBytes, 0, logBytes, 0, headBytes.Length);
            Buffer.BlockCopy(utf8Tail, 0, logBytes, headBytes.Length, utf8Tail.Length);
            Assert.True(logBytes.Length > 65536);
            Assert.True(logBytes.Length - 65536 > headBytes.Length);
            File.WriteAllBytes(Path.Combine(runDir, "stderr.log"), logBytes);

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.WorkerBuildEnvironmentPython + "\n" +
                         ServerDirectRun.ReadConsolePython + "\n" +
                         "import json, pathlib, sys\n" +
                         "run_dir = pathlib.Path(sys.argv[1])\n" +
                         "build_worker_environment({}, {'ci_env_file': sys.argv[2], 'allowed_env': []}, run_dir)\n" +
                         "print(json.dumps(read_redacted_console(run_dir, lambda p: p.read_text(encoding='utf-8'))))\n";
            var (code, stdout, stderr) = RunPython(script, runDir, envPath);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            var console = JsonSerializer.Deserialize<string>(stdout)!;
            Assert.DoesNotContain("BEFORE_BOUNDARY_SECRET", console);
            Assert.DoesNotContain("ghi", console);
            Assert.Contains("[скрыто]", console);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_PartialRunOnlyStages_CollectsExecStepEnvByPositionalStageId()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "format: DESIGNER\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "profiles: {file: {}}\n" +
                "pipelines:\n" +
                "  ci:\n" +
                "    - v8.prepare\n" +
                "    - step: exec\n" +
                "      command: echo\n" +
                "      env: [EXEC1_ENV]\n");
            var ssh = new FakeSsh { RemoteEnvKeys = ["EXEC1_ENV"] };
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/project.env" };
            await new ServerDirectRun(ssh, new(), directory.FullName)
                .StartAsync(new(directory.FullName, config, "ci", "file", ["v8.prepare", "exec.1"], env, "ci:ready"), default);

            using var payload = JsonDocument.Parse(ssh.LaunchPayload);
            var allowed = payload.RootElement.GetProperty("allowed_env").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("EXEC1_ENV", allowed);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_ServerOnlyVarInLockRoot_ReportsClearError()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "format: DESIGNER\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "profiles: {file: {}}\n" +
                "pipelines: {ci: [v8.prepare, report.publish]}\n" +
                "report: {publish: {allure: {locks: {mode: local, root: '${SERVER_LOCK}'}}}}\n");
            var ssh = new FakeSsh { RemoteEnvKeys = ["SERVER_LOCK"] };
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/project.env" };
            var error = await Assert.ThrowsAsync<IOException>(() => new ServerDirectRun(ssh, new(), directory.FullName)
                .StartAsync(new(directory.FullName, config, "ci", "file", null, env, "ci:ready"), default));
            Assert.Contains("SERVER_LOCK", error.Message);
            Assert.Contains("CI_ENV_FILE", error.Message);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_ServerOnlyVarInSharedLockRoot_PreservesReferenceAndAllowsEnv()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "format: DESIGNER\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "profiles: {file: {}}\n" +
                "pipelines: {ci: [v8.prepare, report.publish]}\n" +
                "report: {publish: {allure: {locks: {mode: shared, root: '${SERVER_LOCK}'}}}}\n");
            var ssh = new FakeSsh
            {
                RemoteEnvKeys = ["SERVER_LOCK"],
                ConfirmedSharedRoots = ["/srv/v8-ci/locks/from-env"]
            };
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/project.env" };
            await new ServerDirectRun(ssh, new(), directory.FullName)
                .StartAsync(new(directory.FullName, config, "ci", "file", null, env, "ci:ready"), default);

            var directConfig = ServerDirectRun.ParseConfiguration(ssh.Files["v8ci.yaml.direct.json"]);
            Assert.Equal("${SERVER_LOCK}", directConfig["report"]!["publish"]!["allure"]!["locks"]!["root"]!.GetValue<string>());

            using var payload = JsonDocument.Parse(ssh.LaunchPayload);
            var root = payload.RootElement;
            var allowed = root.GetProperty("allowed_env").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("SERVER_LOCK", allowed);
            var reqEnv = root.GetProperty("environment").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
            Assert.False(reqEnv.ContainsKey("SERVER_LOCK"));
            Assert.Empty(root.GetProperty("lockRoots").EnumerateArray());
            var approvedShared = root.GetProperty("approved_shared_lock_roots").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Equal(["/srv/v8-ci/locks/from-env"], approvedShared);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_IncludesSharedLockEnvVariableInAllowedEnv_WhenDefinedInCiEnvFile()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "format: DESIGNER\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "profiles: {server: {infobase: {type: server, locks: {mode: shared, root: '${SHARED_LOCKS}'}}}}\n" +
                "pipelines: {ci: [v8.prepare]}\n");
            var ssh = new FakeSsh
            {
                RemoteEnvKeys = ["SHARED_LOCKS"],
                ConfirmedSharedRoots = ["/srv/v8-ci/locks/shared-db"]
            };
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/project.env" };
            await new ServerDirectRun(ssh, new ServerProfile { PolicyPath = "/srv/v8-ci/policy.yaml" }, directory.FullName)
                .StartAsync(new(directory.FullName, config, "ci", "server", null, env, "ci:ready"), default);

            var directConfig = ServerDirectRun.ParseConfiguration(ssh.Files["v8ci.yaml.direct.json"]);
            Assert.Equal("${SHARED_LOCKS}", directConfig["profiles"]!["server"]!["infobase"]!["locks"]!["root"]!.GetValue<string>());

            using var payload = JsonDocument.Parse(ssh.LaunchPayload);
            var root = payload.RootElement;
            var allowed = root.GetProperty("allowed_env").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("SHARED_LOCKS", allowed);
            var reqEnv = root.GetProperty("environment").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
            Assert.False(reqEnv.ContainsKey("SHARED_LOCKS"));
            Assert.Equal(["/srv/v8-ci/locks/shared-db"], root.GetProperty("approved_shared_lock_roots").EnumerateArray().Select(e => e.GetString()!).ToArray());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task StartAsync_PartialRunExcludingPrepare_OmitsPrepareAfterEnv()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "v8project.yaml"), "format: DESIGNER\n");
            var config = Path.Combine(directory.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "prepare: {after: [{exec: echo, env: [PREP_ENV]}]}\n" +
                "profiles: {file: {}}\n" +
                "pipelines:\n" +
                "  ci:\n" +
                "    - v8.prepare\n" +
                "    - step: exec\n" +
                "      command: echo\n" +
                "      env: [EXEC1_ENV]\n");
            var ssh = new FakeSsh { RemoteEnvKeys = ["PREP_ENV", "EXEC1_ENV"] };
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["CI_ENV_FILE"] = "/etc/v8-ci/project.env" };
            await new ServerDirectRun(ssh, new(), directory.FullName)
                .StartAsync(new(directory.FullName, config, "ci", "file", ["exec.1"], env, "ci:ready"), default);

            using var payload = JsonDocument.Parse(ssh.LaunchPayload);
            var allowed = payload.RootElement.GetProperty("allowed_env").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("EXEC1_ENV", allowed);
            Assert.DoesNotContain("PREP_ENV", allowed);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task DirectRun_CyrillicBranchWithAllureInCiEnvFile_SucceedsWithoutFallbackError()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var repo = Path.Combine(directory.FullName, "repo");
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            await File.WriteAllTextAsync(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/тест\n");
            var config = Path.Combine(repo, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "report: {allure: {project_id: '${ALLURE_PROJECT_ID}'}}\n" +
                "profiles: {file: {}}\n" +
                "pipelines: {ci: [v8.prepare, report.publish]}\n");
            await File.WriteAllTextAsync(Path.Combine(repo, "v8project.yaml"), "format: DESIGNER\n");

            var project = ProjectCatalog.Resolve(repo);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(directory.FullName, "env"), CancellationToken.None);
            environment.Set("CI_ENV_FILE", EnvValueKind.Value, "/etc/v8-ci/project.env");

            var snapshot = await environment.CreateSnapshotAsync(new Dictionary<string, string>(), includeAllureProjectIdFallback: false);
            var ssh = new FakeSsh { RemoteEnvKeys = ["ALLURE_PROJECT_ID"] };
            var request = new DirectRunRequest(repo, config, "ci", "file", null, snapshot, "ci:ready")
            {
                ResolveAllureProjectIdFallback = () => environment.ResolveAllureProjectIdFallback(snapshot, null)
            };
            await new ServerDirectRun(ssh, new(), repo).StartAsync(request, default);
            Assert.Contains("ALLURE_PROJECT_ID", ssh.LaunchPayload);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void Read_WhenCiEnvFileMarkerHasInvalidType_FailsClosed()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var runDir = Path.Combine(directory.FullName, "run");
            Directory.CreateDirectory(runDir);
            File.WriteAllText(Path.Combine(runDir, "ci_env_file.json"), "{\"path\": 123}");
            File.WriteAllText(Path.Combine(runDir, "stderr.log"), "secret_must_not_leak");

            var script = ServerDirectRun.EnvFileParserPython + "\n" +
                         ServerDirectRun.ReadConsolePython + "\n" +
                         "import json, pathlib, sys\n" +
                         "print(json.dumps(read_redacted_console(pathlib.Path(sys.argv[1]), lambda p: p.read_text(encoding='utf-8'))))\n";
            var (code, stdout, stderr) = RunPython(script, runDir);
            Assert.Equal(0, code);
            Assert.Equal("", stderr);

            var console = JsonSerializer.Deserialize<string>(stdout)!;
            Assert.DoesNotContain("secret_must_not_leak", console);
            Assert.Contains("Вывод консоли скрыт", console);
        }
        finally { directory.Delete(true); }
    }

    [Trait("Category", "Workstation")]
    [Fact]
    public async Task Live88_CiEnvFile_EndToEnd_And_FailClosed()
    {
        if (Environment.GetEnvironmentVariable("V8CI_LIVE_88_ENV_TEST") != "1") return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        var profiles = new ServerProfileStore();
        var profile = profiles.Load().Single(p => p.Host == "192.168.1.88");
        var ssh = new ServerSsh(profile, profiles);

        var images = await new ServerRegistry(ssh, profile.Registry, profile.WorkingImage, profile.DockerConfigPath).ListImagesAsync(ct);
        var image = images.First(i => i.IsCiImage);

        var envPath = $"/tmp/v8-ci-env-test-{Guid.NewGuid():N}.env";
        var secret = "very_secret_88_canary_9911";
        var localProject = Directory.CreateTempSubdirectory("v8ci-live88-");
        string? remoteRunRoot = null;
        try
        {
            var envBody = $"SERVER_ONLY_VAR=from_88_env_file\nOVERRIDE_VAR=from_88_env_file\nSERVER_SECRET_TEST={secret}\n";
            var createEnv = await ssh.RunAsync("python3 -", ct,
                $"import pathlib\npathlib.Path({JsonSerializer.Serialize(envPath)}).write_text({JsonSerializer.Serialize(envBody)}, encoding='utf-8')\n");
            Assert.Equal(0, createEnv.ExitCode);

            Directory.CreateDirectory(Path.Combine(localProject.FullName, "src", "cf"));
            await File.WriteAllTextAsync(Path.Combine(localProject.FullName, "src", "cf", "Configuration.xml"), "<MetaDataObject/>\n", ct);
            await File.WriteAllTextAsync(Path.Combine(localProject.FullName, "v8project.yaml"),
                "format: DESIGNER\n" +
                "source-set:\n" +
                "  - name: cf\n" +
                "    path: src/cf\n" +
                "    type: CONFIGURATION\n", ct);
            var config = Path.Combine(localProject.FullName, "v8ci.yaml");
            await File.WriteAllTextAsync(config,
                "version: 2\n" +
                "infobase:\n" +
                "  type: file\n" +
                "  seed: image:/opt/onec-ci/base-ib/1Cv8.1CD\n" +
                "profiles:\n" +
                "  srv:\n" +
                "    executor:\n" +
                "      type: docker\n" +
                $"      image: {image.Reference}\n" +
                "      env: [SERVER_ONLY_VAR, OVERRIDE_VAR, SERVER_SECRET_TEST]\n" +
                "pipelines:\n" +
                "  ci:\n" +
                "    - v8.prepare\n" +
                "    - step: exec\n" +
                "      command: sh\n" +
                "      args: [\"-c\", \"echo SERVER=$SERVER_ONLY_VAR OVERRIDE=$OVERRIDE_VAR SECRET=$SERVER_SECRET_TEST >&2\"]\n" +
                "      env: [SERVER_ONLY_VAR, OVERRIDE_VAR, SERVER_SECRET_TEST]\n" +
                "    - v8.cleanup\n", ct);

            var service = new ServerDirectRun(ssh, profile, localProject.FullName);
            var env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["CI_ENV_FILE"] = envPath,
                ["OVERRIDE_VAR"] = "from_local_override"
            };
            var submission = await service.StartAsync(
                new(localProject.FullName, config, "ci", "srv", null, env, image.Reference) { ExpectedImageId = image.Id }, ct);
            remoteRunRoot = submission.Root;

            DirectRunObservation observation;
            while (true)
            {
                observation = await service.ReadAsync(submission, ct);
                if (!observation.Active && observation.ExitCode is not null) break;
                await Task.Delay(500, ct);
            }

            Assert.NotNull(observation.Run);
            Assert.Contains("SERVER_ONLY_VAR", observation.Run!.PlanJson);
            Assert.Contains("OVERRIDE_VAR", observation.Run.PlanJson);
            Assert.Contains("SERVER_SECRET_TEST", observation.Run.PlanJson);

            // Verify server-side Read redaction on 192.168.1.88 Python 3
            var appendSecret = await ssh.RunAsync("python3 -", ct,
                $"import pathlib\nwith open({JsonSerializer.Serialize(submission.Root + "/stderr.log")}, 'a', encoding='utf-8') as f: f.write('\\nLEAK_TEST={secret}\\n')\n");
            Assert.Equal(0, appendSecret.ExitCode);

            var redactedObservation = await service.ReadAsync(submission, ct);
            Assert.DoesNotContain(secret, redactedObservation.Console);
            Assert.Contains("LEAK_TEST=[скрыто]", redactedObservation.Console);

            var deleteEnv = await ssh.RunAsync($"rm -f {ServerSsh.Quote(envPath)}", ct);
            Assert.Equal(0, deleteEnv.ExitCode);

            var afterEnvDelete = await service.ReadAsync(submission, ct);
            Assert.NotNull(afterEnvDelete.ExitCode);
            Assert.NotNull(afterEnvDelete.Run);
            Assert.DoesNotContain(secret, afterEnvDelete.Console);
            Assert.Contains("LEAK_TEST=[скрыто]", afterEnvDelete.Console);

            var deleteSnapshot = await ssh.RunAsync($"rm -f {ServerSsh.Quote(submission.Root + "/ci_env_redactions.json")}", ct);
            Assert.Equal(0, deleteSnapshot.ExitCode);

            var failClosedObservation = await service.ReadAsync(submission, ct);
            Assert.NotNull(failClosedObservation.ExitCode);
            Assert.NotNull(failClosedObservation.Run);
            Assert.DoesNotContain(secret, failClosedObservation.Console);
            Assert.Contains("Вывод консоли скрыт", failClosedObservation.Console);
        }
        finally
        {
            try { await ssh.RunAsync($"rm -f {ServerSsh.Quote(envPath)}", CancellationToken.None); } catch { }
            if (remoteRunRoot is not null)
            {
                var projectDir = remoteRunRoot[..remoteRunRoot.LastIndexOf('/')];
                try { await ssh.RunAsync($"rm -rf {ServerSsh.Quote(projectDir)}", CancellationToken.None); } catch { }
            }
            localProject.Delete(true);
        }
    }

    private sealed class FakeSsh : IServerSsh
    {
        internal int Calls;
        internal string LaunchPayload = "";
        internal string[] RemoteEnvKeys = [];
        internal string[] ConfirmedSharedRoots = [];
        internal string? InspectEnvError;
        internal bool PrepareCalled, UploadCalled;
        internal Dictionary<string, string> Files = new();

        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
        {
            Calls++;
            if (command.EndsWith(" run --help", StringComparison.Ordinal))
                return Task.FromResult(new ServerCommandResult(0, "Options:\n    --only-stage <ONLY_STAGE>\n", ""));
            if (standardInput?.Contains("# inspect-env-file") == true)
            {
                if (InspectEnvError is not null)
                    return Task.FromResult(new ServerCommandResult(1, "", InspectEnvError));
                return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(RemoteEnvKeys), ""));
            }
            if (standardInput?.Contains("\ninspect_shared_locks_main()") == true)
            {
                return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(new
                {
                    status = "Ready",
                    confirmedApprovedRoots = ConfirmedSharedRoots,
                    repairPlan = (object?)null,
                    diagnostics = Array.Empty<object>()
                }), ""));
            }
            if (standardInput?.Contains("def allocate(") == true)
            {
                PrepareCalled = true;
                using var encoded = JsonDocument.Parse(standardInput.Split('\n')[1]["p=json.loads(".Length..^1]);
                using var payload = JsonDocument.Parse(encoded.RootElement.GetString()!);
                var value = payload.RootElement;
                return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(value.GetProperty("home").GetString() + "/" + value.GetProperty("name").GetString() + "/2026-12-07_12-00-00"), ""));
            }
            if (standardInput?.Contains("# managed-scanner-probe") == true)
                return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(new { Context = "default", Endpoint = "unix:///var/run/docker.sock", ImageId = "sha256:" + new string('b', 64) }), ""));
            var hash = "sha256:" + new string('a', 64);
            if (command.Contains("image ls --digests")) return Task.FromResult(new ServerCommandResult(0, "ci\tready\t" + hash + "\t<none>", ""));
            if (command.Contains("label=v8-ci.runtime")) return Task.FromResult(new ServerCommandResult(0, hash, ""));
            if (standardInput?.Contains("tarfile.open") == true)
            {
                using var document = JsonDocument.Parse(standardInput.Split('\n')[1]["p=json.loads(".Length..^1]);
                LaunchPayload = document.RootElement.GetString()!;
            }
            return Task.FromResult(new ServerCommandResult(0, "started", ""));
        }

        public async Task UploadAsync(Stream source, string remotePath, CancellationToken ct)
        {
            UploadCalled = true;
            using var gzip = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
            using var tar = new TarReader(gzip);
            while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } entry)
            {
                using var reader = new StreamReader(entry.DataStream!);
                Files[entry.Name] = await reader.ReadToEndAsync(ct);
            }
        }

        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }

    private static (int ExitCode, string Stdout, string Stderr) RunPython(string script, params string[] args)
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
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        process.StandardInput.Write(script);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }
}
