using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class DockerBuildOutputTests
{
    [Fact]
    public async Task TerminalBuildErrorWithDroppedOutputKeepsUnknownReservation()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-build-output-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            const string terminalError = "ERROR: failed to solve: process exited with code 1";
            var start = Path.Combine(root, "flood-start");
            var done = Path.Combine(root, "flood-done");
            var state = Path.Combine(root, "state.json");
            var context = Directory.CreateDirectory(Path.Combine(root, "context")).FullName;
            var dockerfile = Path.Combine(context, "Dockerfile");
            await File.WriteAllTextAsync(dockerfile, "FROM fixture\n");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new
            {
                context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine",
                imageId = "sha256:" + new string('a', 64), images = Array.Empty<object>(),
                buildExit = 1, buildMissingIid = true, buildError = terminalError,
                buildOutputFlood = new { start, done }
            }));
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan,
                executable, [], root, new Dictionary<string, string>(), [], []);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new DockerOperation(executable, registry,
                new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            var output = new List<CliOutput>();
            operation.Output += line =>
            {
                output.Add(line);
                if (line.Text != terminalError) return;
                File.WriteAllText(start, "start");
                // Hold the consumer while the independently drained process pipe fills its bounded queue.
                Assert.True(SpinWait.SpinUntil(() => File.Exists(done), TimeSpan.FromSeconds(20)), "Fixture flood did not finish.");
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var result = await operation.BuildAsync(owner, "desktop-linux",
                new DockerBuildRequest("registry.example/project-ci:next", context, dockerfile, false, false), deadline.Token);

            Assert.Contains(output, line => line.Text == terminalError);
            Assert.True(output.Count < 6002, "The regression must actually drop output lines.");
            Assert.False(result.Succeeded);
            Assert.True(result.Uncertain);
            Assert.Equal(1, result.ExitCode);
            var record = Assert.Single(registry.Active);
            Assert.Equal(OperationState.Unknown, record.State);
            Assert.NotEmpty(record.ResourceKeys);
            Assert.False(registry.CanUseProject(owner.Project));
        }
        finally { Directory.Delete(root, true); }
    }
}
