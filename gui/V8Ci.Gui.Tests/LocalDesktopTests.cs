using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class LocalDesktopTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("local-desktop-").FullName;
    [Theory]
    [InlineData("ssh://production", "linux", "amd64")]
    [InlineData("tcp://127.0.0.1:2375", "linux", "amd64")]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine", "windows", "amd64")]
    [InlineData("npipe:////./pipe/dockerDesktopLinuxEngine", "linux", "arm64")]
    public async Task RejectsRemoteEndpointAndUnsupportedEngineEvenWithDesktopName(string endpoint, string os, string arch)
    {
        var (desktop, owner) = await Setup(endpoint, os, arch);
        await Assert.ThrowsAsync<IOException>(() => desktop.ProbeAsync(owner, default));
    }

    [Fact]
    public async Task PinsLocalEndpointIgnoringRemoteEnvironmentOverrides()
    {
        var (desktop, owner) = await Setup("npipe:////./pipe/dockerDesktopLinuxEngine", "linux", "amd64");
        var result = await desktop.ProbeAsync(owner, default);
        Assert.Equal("desktop-linux", result.Identity.Context);
        Assert.Equal("npipe:////./pipe/dockerDesktopLinuxEngine", result.Identity.Endpoint);
        Assert.Equal("engine-current-pc", result.EngineId);
        Assert.Equal("29.1.1", result.Version);
        Assert.Empty(Directory.GetFiles(root, "*.mutation"));
    }

    private async Task<(LocalDesktop, OperationSnapshot)> Setup(string endpoint, string os, string arch)
    {
        var state = Path.Combine(root, "docker.json");
        await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint,
            engineOs = os, engineArch = arch, engineId = "engine-current-pc", serverVersion = "29.1.1", images = Array.Empty<object>() }));
        var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
        var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, executable, [], root,
            new Dictionary<string, string> { ["DOCKER_CONTEXT"] = "production", ["DOCKER_HOST"] = "ssh://production" }, []);
        return (new LocalDesktop(executable, new OperationRegistry(Path.Combine(root, "operations")),
            new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state }), owner);
    }
    public void Dispose() => Directory.Delete(root, true);
}
