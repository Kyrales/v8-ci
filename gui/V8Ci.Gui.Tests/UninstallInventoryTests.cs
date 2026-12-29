using System.Diagnostics;
using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class UninstallInventoryTests
{
    [Theory]
    [InlineData("continuation: [")]
    [InlineData("continuation:\n  managed_state_roots:\n    first: /valid\n    second: relative")]
    public void MalformedUninstallPolicyFailsClosed(string policy)
    {
        Assert.Throws<InvalidDataException>(() => ServerProjectFilesTimers.PolicyRoots(policy, strict: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DockerInventoryRejectsChangedEngine(bool changed)
    {
        var ssh = new InventorySsh(changed);
        var profile = new ServerProfile { HostKeyFingerprint = "pinned-host" };
        var scan = await new ServerUninstallInventory(profile, ssh).ReadAsync(CancellationToken.None);
        var plan = ServerUninstallPlan.Build(scan);
        if (changed)
        {
            Assert.NotEmpty(plan.Blockers);
            Assert.Empty(plan.Remove);
        }
        else
        {
            Assert.Empty(plan.Blockers);
            Assert.Equal("docker-engine", scan.EngineId);
            Assert.Contains(plan.Keep, item => item.Id == "foreign-container");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScannerNeedsOwnershipEvidenceAndMustHaveNoForeignConsumer(bool used)
    {
        var profile = new ServerProfile { HostKeyFingerprint = "pinned-host" };
        var inventory = new ServerUninstallInventory(profile, new InventorySsh(false, scanner: true, scannerUsed: used));
        var plan = ServerUninstallPlan.Build(await inventory.ReadAsync(default));
        if (used)
        {
            Assert.Empty(plan.Remove);
            Assert.Contains(plan.Keep, item => item.Id == "scanner");
        }
        else
            Assert.Equal("scanner", Assert.Single(plan.Remove).Id);
        Assert.Contains(plan.Keep, item => item.Id == "image");
    }

    [Fact]
    public async Task KnownRootsOnlyAndIncompleteTimerResponse()
    {
        var ssh = new InventorySsh();
        var profile = new ServerProfile
        {
            StateRoot = "/opt/v8-ci-state",
            BinaryPath = "/opt/tools/v8-ci",
            PolicyPath = "/opt/v8-ci-state/policy.yaml"
        };
        var scan = await new ServerUninstallInventory(profile, ssh).ReadStorageAsync(CancellationToken.None);
        Assert.Contains("/opt/v8-ci-state", scan.Roots);
        Assert.Contains("/data/projects", scan.Roots);
        Assert.DoesNotContain("/", scan.Roots);
        Assert.NotEmpty(scan.Errors);
        Assert.All(ssh.Commands, command => Assert.Contains("python3 -", command));
    }

    private sealed class InventorySsh(bool? changedEngine = null, bool scanner = false, bool scannerUsed = false) : IServerSsh
    {
        public List<string> Commands { get; } = [];

        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct,
            string? standardInput = null, TimeSpan? timeout = null)
        {
            Commands.Add(command);
            var payload = JsonDocument.Parse(Convert.FromBase64String(command.Split(' ').Last().Trim('\'')));
            using (payload)
            {
                if (!payload.RootElement.TryGetProperty("Mode", out var mode))
                    return Task.FromResult(new ServerCommandResult(0, changedEngine is null
                        ? """{"Timers":null,"Errors":[]}"""
                        : """{"Timers":[],"Errors":[]}""", ""));
                var output = mode.GetString() switch
                {
                    "policy" => JsonSerializer.Serialize("continuation:\n  managed_state_roots:\n    primary: /data/projects"),
                    "discover" => """{"Nodes":[],"NextOffset":null,"Errors":[]}""",
                    "list" => scanner
                        ? """{"Local":true,"EngineId":"docker-engine","Ids":["image","scanner"],"SharedIds":["scanner"],"ScannerId":"scanner","ScannerTags":["sonarsource/sonar-scanner-cli:latest"]}"""
                        : """{"Local":true,"EngineId":"docker-engine","Ids":["image"],"SharedIds":[]}""",
                    "containers" => JsonSerializer.Serialize(new
                    {
                        Local = true,
                        EngineId = changedEngine == true ? "changed-engine" : "docker-engine",
                        Containers = new[]
                        {
                            new ServerUninstallDocker.Container("foreign-container", scannerUsed ? "scanner" : "image",
                                false, [], [], [], null)
                        }
                    }),
                    _ => throw new InvalidOperationException("Unexpected inventory command")
                };
                return Task.FromResult(new ServerCommandResult(0, output, ""));
            }
        }

        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task StrictDiscoveryDistinguishesMissingRootAndUnsafeRoot()
    {
        var source = DockerRecipeTemplate.Render("project-files.py", new Dictionary<string, string>(), false);
        var harness = "script = " + JsonSerializer.Serialize(source) + "\n" + """
import base64, hashlib, json, pathlib, subprocess, sys, tempfile
with tempfile.TemporaryDirectory() as temporary:
 root = pathlib.Path(temporary)
 direct = root / 'direct'
 def scan():
  request = dict(Mode='discover', Strict=True, Offset=0, State=str(root),
                 DiscoverRoots=[str(direct)], AllowedRoots=[str(root)], Projects=[])
  payload = base64.b64encode(json.dumps(request).encode()).decode()
  result = subprocess.run([sys.executable, '-c', script, payload], capture_output=True, text=True, check=True)
  return json.loads(result.stdout)
 assert scan()['Errors'] == []
 direct.symlink_to(root, target_is_directory=True)
 assert scan()['Errors'], 'A redirected root must make the scan incomplete'
 direct.unlink()
 direct.mkdir()
 identity = 'C:/PROJECTS/RETIRED'
 project = direct / hashlib.sha256(identity.encode()).hexdigest()
 project.mkdir()
 (project / '.project.json').write_text(json.dumps({'identity': identity}))
 foreign = direct / 'foreign'
 foreign.mkdir()
 (foreign / '.project.json').write_text(json.dumps({'identity': identity}))
 report = scan()
 assert not report['Errors'], report
 assert [row['Path'] for row in report['Nodes']] == [str(project)], report
 assert report['Nodes'][0]['Evidence'], report
""";
        using var process = Process.Start(new ProcessStartInfo("wsl.exe", "-d Ubuntu --exec python3 -")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        })!;
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(harness);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
    }

    [Fact]
    public async Task MissingSecondPageMarksInventoryIncomplete()
    {
        var result = await ServerProjectFilesDiscovery.ReadAsync<int>((offset, _) =>
            offset == 0
                ? Task.FromResult(new ServerProjectFilesDiscovery.Page<int>(Enumerable.Range(0, 128).ToArray(), 128))
                : Task.FromException<ServerProjectFilesDiscovery.Page<int>>(new IOException("Permission denied")),
            CancellationToken.None);

        Assert.Equal(128, result.Nodes.Length);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public async Task NonAdvancingOffsetMarksInventoryIncomplete()
    {
        var result = await ServerProjectFilesDiscovery.ReadAsync<int>((offset, _) =>
            Task.FromResult(new ServerProjectFilesDiscovery.Page<int>([offset], offset)), CancellationToken.None);
        Assert.Single(result.Nodes);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public async Task LastPageCompletesInventory()
    {
        var result = await ServerProjectFilesDiscovery.ReadAsync<int>((offset, _) =>
            Task.FromResult(offset == 0
                ? new ServerProjectFilesDiscovery.Page<int>([1], 128)
                : new ServerProjectFilesDiscovery.Page<int>([2], null)),
            CancellationToken.None);
        Assert.Equal([1, 2], result.Nodes);
        Assert.Empty(result.Errors);
    }
}
