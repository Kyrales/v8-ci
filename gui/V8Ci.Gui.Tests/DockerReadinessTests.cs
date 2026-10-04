using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class DockerReadinessTests
{
    private static readonly string imageId = "sha256:" + new string('a', 64);

    [Fact]
    public async Task RealDockerInspectionIsReadonly()
    {
        var executable = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE");
        var envPath = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_SOURCE_ENV");
        if (executable is null || envPath is null) return;
        var before = await File.ReadAllBytesAsync(envPath);
        var image = EnvDocument.Parse(await File.ReadAllTextAsync(envPath))["CI_IMAGE"];
        Assert.NotNull(image);
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-docker-inspect-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Run, executable, [], root, environment, []);
            var runtime = new DockerRuntime(executable);
            var identity = await runtime.InspectAsync(owner, null, image, CancellationToken.None);
            Assert.True(await runtime.IsCurrentAsync(owner, identity, CancellationToken.None));
            Assert.Equal(before, await File.ReadAllBytesAsync(envPath));
            if (Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_REPORT") is { } report)
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { executable, identity, operations = new[] { "context show", "context inspect", "image inspect" }, sourceUnchanged = true }));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task InspectPinsContextEndpointAndImageWithoutProjectCredentials()
    {
        await WithDocker(async (runtime, invocation, state, calls) =>
        {
            var identity = await runtime.InspectAsync(invocation, null, "registry.example/ci:latest", CancellationToken.None);
            Assert.Equal("desktop-linux", identity.Context);
            Assert.Equal("npipe:////./pipe/dockerDesktopLinuxEngine", identity.Endpoint);
            Assert.Equal(imageId, identity.ImageId);
            foreach (var line in await File.ReadAllLinesAsync(calls))
            {
                using var record = JsonDocument.Parse(line);
                Assert.False(record.RootElement.GetProperty("hasProjectPassword").GetBoolean());
                var arguments = record.RootElement.GetProperty("args").EnumerateArray().Select(value => value.GetString()).ToArray();
                Assert.DoesNotContain("pull", arguments); Assert.DoesNotContain("build", arguments); Assert.DoesNotContain("run", arguments);
                if (arguments.Contains("image")) Assert.Equal(new[] { "--context", "desktop-linux" }, arguments.Take(2));
            }
            Assert.True(await runtime.IsCurrentAsync(invocation, identity, CancellationToken.None));
            await WriteStateAsync(state, "tcp://changed.example:2376", imageId);
            Assert.False(await runtime.IsCurrentAsync(invocation, identity, CancellationToken.None));
        });
    }

    [Fact]
    public async Task RetaggedImageInvalidatesReadiness()
    {
        await WithDocker(async (runtime, invocation, state, _) =>
        {
            var identity = await runtime.InspectAsync(invocation, "desktop-linux", "registry.example/ci:latest", CancellationToken.None);
            await WriteStateAsync(state, identity.Endpoint, "sha256:" + new string('b', 64));
            Assert.False(await runtime.IsCurrentAsync(invocation, identity, CancellationToken.None));
        });
    }

    [Fact]
    public async Task ChangedContextCertificateInvalidatesReadiness()
    {
        await WithDocker(async (runtime, invocation, state, _) =>
        {
            var tls = Path.Combine(invocation.WorkingDirectory, "tls"); Directory.CreateDirectory(Path.Combine(tls, "docker"));
            var certificate = Path.Combine(tls, "docker", "ca.pem"); await File.WriteAllTextAsync(certificate, "first-certificate");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "tcp://docker.example:2376", imageId, tlsPath = tls }));
            var identity = await runtime.InspectAsync(invocation, "desktop-linux", "registry.example/ci:latest", CancellationToken.None);
            await File.WriteAllTextAsync(certificate, "changed-certificate");
            Assert.False(await runtime.IsCurrentAsync(invocation, identity, CancellationToken.None));
        });
    }

    private static Task WriteStateAsync(string path, string endpoint, string id) => File.WriteAllTextAsync(path,
        JsonSerializer.Serialize(new { context = "desktop-linux", endpoint, imageId = id }));

    private static async Task WithDocker(Func<DockerRuntime, OperationSnapshot, string, string, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-docker-readiness-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var state = Path.Combine(root, "docker-state.json"); var calls = Path.Combine(root, "calls.jsonl");
            await WriteStateAsync(state, "npipe:////./pipe/dockerDesktopLinuxEngine", imageId);
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var runtime = new DockerRuntime(executable, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state, ["V8CI_TEST_DOCKER_CALLS"] = calls });
            var invocation = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Run, executable, ["run", "ci"], root,
                new Dictionary<string, string> { ["IB_PASSWORD"] = "private-project-canary" }, []);
            await action(runtime, invocation, state, calls);
        }
        finally { Directory.Delete(root, true); }
    }
}
