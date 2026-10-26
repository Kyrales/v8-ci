using System.IO;
using System.Text.Json;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class SonarDockerIdentityTests
{
    private static string TestExecutable => Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SonarOnlyPinsScannerIdentityAndRechecksIt(bool explicitContext, bool runnerDocker)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-sonar-identity-").FullName;
        try
        {
            var reference = "scanner@sha256:" + new string('a', 64);
            var context = explicitContext ? "scanner-C" : "selected-A";
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"),
                $"version: 2\nexecutor: {(runnerDocker ? "{type: docker, image: runner:latest}" : "{type: local}")}\npipelines: {{scan: [sonar.scan], plain: [v8.prepare], mixed: [v8.prepare, sonar.scan]}}\nsonar:\n  server_url: http://sonar:9000\n  scanner:\n    image: {reference}\n" +
                (explicitContext ? "    context: scanner-C\n" : ""));
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "basePath: .\nworkPath: build\ninfobase: {connection: File=placeholder}\n");
            var project = ProjectCatalog.Resolve(root);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "environment"), CancellationToken.None);
            var policy = await PolicyWorkspace.LoadAsync(documents, environment, Path.Combine(root, "policies"), CancellationToken.None);
            policy.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var state = Path.Combine(root, "docker.json");
            var calls = Path.Combine(root, "calls.jsonl");
            var scannerId = "sha256:" + new string('b', 64);
            Task State(string endpoint, string id) => File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context, endpoint, imageId = id }));
            await State("ssh://scanner", scannerId);
            var builder = new CommandBuilder(TestExecutable);
            var snapshot = builder.Create(project, documents, new RunRequest(new(null, "scan", false)),
                new Dictionary<string, string> { ["V8CI_TEST_CALLS"] = calls }, sensitiveValues: [], dockerContext: "selected-A");
            Assert.Null(snapshot.DockerImageReference);
            Assert.Equal(context, Value(snapshot, "--sonar-docker-context"));
            Assert.DoesNotContain("--docker-context", snapshot.Arguments);
            var docker = new DockerRuntime(TestExecutable, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            var readiness = await new ReadinessService(docker).CheckAsync(snapshot, CancellationToken.None);
            Assert.True(readiness.CanRun, string.Join("\n", readiness.Diagnostics));
            Assert.Equal("ssh://scanner", Value(readiness.PreparedSnapshot, "--expected-sonar-docker-endpoint"));
            Assert.Equal(scannerId, Value(readiness.PreparedSnapshot, "--expected-sonar-docker-image-id"));
            Assert.DoesNotContain("--expected-docker-image-id", readiness.PreparedSnapshot.Arguments);
            Assert.True(await readiness.IsCurrentAsync(snapshot, CancellationToken.None));
            var validation = (await File.ReadAllLinesAsync(calls)).Select(line => JsonSerializer.Deserialize<string[]>(line)!)
                .Single(args => args.Contains("validate") && !args.Contains("--help"));
            Assert.Equal(scannerId, validation[Array.IndexOf(validation, "--expected-sonar-docker-image-id") + 1]);
            var legacy = builder.Create(project, documents, new RunRequest(new(null, "scan", false)),
                new Dictionary<string, string> { ["V8CI_TEST_MISSING_FLAG"] = "expected-sonar-docker-image-id" }, sensitiveValues: [], dockerContext: "selected-A");
            Assert.False((await new ReadinessService(docker).CheckAsync(legacy, CancellationToken.None)).CanRun);
            await State("ssh://different", scannerId);
            Assert.False(await readiness.IsCurrentAsync(snapshot, CancellationToken.None));
            await State("ssh://scanner", "sha256:" + new string('c', 64));
            Assert.False(await readiness.IsCurrentAsync(snapshot, CancellationToken.None));
            var plain = builder.Create(project, documents, new RunRequest(new(null, "plain", false)),
                new Dictionary<string, string>(), sensitiveValues: [], dockerContext: "selected-A");
            Assert.DoesNotContain("--sonar-docker-context", plain.Arguments);
            if (runnerDocker)
            {
                var mixed = builder.Create(project, documents, new RunRequest(new(null, "mixed", false)),
                    new Dictionary<string, string>(), sensitiveValues: [], dockerContext: "selected-A");
                Assert.Equal("runner:latest", mixed.DockerImageReference);
                Assert.Equal("selected-A", Value(mixed, "--docker-context"));
                Assert.Equal(context, Value(mixed, "--sonar-docker-context"));
                var subset = builder.Create(project, documents, new RunRequest(new(null, "mixed", false), OnlyStageIds: ["sonar.scan"]),
                    new Dictionary<string, string>(), sensitiveValues: [], dockerContext: "selected-A");
                Assert.Null(subset.DockerImageReference);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static string? Value(OperationSnapshot snapshot, string flag)
    {
        var args = snapshot.Arguments.ToList(); var index = args.IndexOf(flag);
        return index < 0 ? null : args[index + 1];
    }
}
