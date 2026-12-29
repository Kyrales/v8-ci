using System.Diagnostics;
using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class UninstallInventoryTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task StrictDiscoveryDistinguishesMissingRootAndUnsafeRoot()
    {
        var source = DockerRecipeTemplate.Render("project-files.py", new Dictionary<string, string>(), false);
        var harness = "script = " + JsonSerializer.Serialize(source) + "\n" + """
import base64, json, pathlib, subprocess, sys, tempfile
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
