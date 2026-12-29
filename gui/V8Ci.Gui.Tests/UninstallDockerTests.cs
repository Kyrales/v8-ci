using System.Diagnostics;
using System.Text.Json;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class UninstallDockerTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RemoteEndpointIsRejectedBeforeInspectingDockerEngine()
    {
        var source = DockerRecipeTemplate.Render("project-files-images.py", new Dictionary<string, string>(), false);
        var harness = "script = " + JsonSerializer.Serialize(source) + "\n" + """
import base64, json, os, subprocess, sys
env = dict(os.environ, DOCKER_HOST='tcp://example.test:2376')
env.pop('DOCKER_CONTEXT', None)
request = base64.b64encode(json.dumps(dict(Mode='list', RequireLocal=True)).encode()).decode()
result = subprocess.run([sys.executable, '-c', script, request], env=env, capture_output=True, text=True)
assert result.returncode == 0, result.stderr
data = json.loads(result.stdout)
assert data['Local'] is False and data['EngineId'] == '' and data['Errors'], data
""";
        using var process = Process.Start(new ProcessStartInfo("wsl.exe", "-d Ubuntu --exec python3 -")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false)
        })!;
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(harness);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
    }
}
