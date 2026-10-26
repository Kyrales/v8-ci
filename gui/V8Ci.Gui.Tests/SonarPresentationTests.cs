using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Tests;

public sealed class SonarPresentationTests
{
    [Fact]
    public async Task SonarHistoryLoadsVerifiedSavedResultAndDropsTamperedLink()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-sonar-history-").FullName;
        try
        {
            var project = V8Ci.Gui.Projects.ProjectCatalog.Resolve(root);
            var runs = Path.Combine(root, "build", "v8-ci");
            var run = Path.Combine(runs, Guid.NewGuid().ToString());
            var file = Path.Combine(run, Relative); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var bytes = Encoding.UTF8.GetBytes(Submitted("http://sonar:9000/dashboard?id=test&branch=feature%2Ftest"));
            await File.WriteAllBytesAsync(file, bytes);
            await File.WriteAllTextAsync(Path.Combine(run, "run.json"), JsonSerializer.Serialize(new {
                version = 1, lifecycle = new { phase = "terminal" }, terminal_exit = "success",
                states = new Dictionary<string, object> { ["sonar.scan"] = new { state = "succeeded" } },
                attempt_history = new Dictionary<string, object> { ["sonar.scan"] = new[] { new { attempt = 2, duration_ms = 1, outcome = "succeeded" } } },
                artifacts = new Dictionary<string, object> { [Relative] = new { relative_path = Relative, size = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) } }
            }));
            await File.WriteAllTextAsync(Path.Combine(run, "plan.json"), "{\"nodes\":[{\"id\":\"sonar.scan\",\"ordinal\":0,\"step\":{\"type\":\"built-in\",\"kind\":\"sonar.scan\"},\"dependencies\":[]}]}");
            var index = new HistoryIndex(mappings: [new(project, Path.Combine(root, "v8ci.yaml"), [runs])]);
            var entry = Assert.Single(await index.LoadAsync(project, CancellationToken.None));
            Assert.NotNull(entry.SonarUrl);
            Assert.Equal("SonarQube", Assert.Single(entry.Observation.Plan).Name);
            Assert.Equal("Отчёт отправлен, обработка в SonarQube", entry.SonarStatus);
            await File.WriteAllTextAsync(file, "{}");
            Assert.Null(Assert.Single(await index.LoadAsync(project, CancellationToken.None)).SonarUrl);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SonarInfrastructureFormRoundtripDoesNotDuplicateProjectProperties()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-sonar-form-").FullName;
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: build/runner\n");
            await File.WriteAllTextAsync(config, "version: 2\npipelines: {scan: [sonar.scan]}\n");
            var documents = await V8Ci.Gui.Configuration.DocumentSet.LoadAsync(V8Ci.Gui.Projects.ProjectCatalog.Resolve(root), config, CancellationToken.None, Path.Combine(root, "recovery"));
            var form = new V8Ci.Gui.Configuration.ConfigurationForm(documents, config, "orchestrator");
            Assert.Null(form.ReadValue(["sonar"]));
            Assert.DoesNotContain("sonar:", documents.Get(config).Draft);
            var fields = form.Fields.Where(f => f.JsonPath.StartsWith("sonar.", StringComparison.Ordinal)).ToArray();
            Assert.Contains(fields, f => f.JsonPath == "sonar.scanner.transport" && f.Options.Contains("copy"));
            Assert.DoesNotContain(fields, f => f.JsonPath.Contains("projectKey") || f.JsonPath.EndsWith("sources", StringComparison.Ordinal));
            foreach (var (path, value) in new[] { ("properties_file", "sonar-project.properties"), ("server_url", "http://sonar:9000"), ("token_env", "SONAR_TOKEN") })
                form.SetValue(["sonar", path], System.Text.Json.Nodes.JsonValue.Create(value));
            foreach (var (path, value) in new[] { ("image", "scanner@sha256:" + new string('a', 64)), ("context", "scanner"), ("transport", "copy") })
                form.SetValue(["sonar", "scanner", path], System.Text.Json.Nodes.JsonValue.Create(value));
            Assert.Contains("sonar.scan", V8Ci.Gui.Configuration.PipelineEditor.BuiltInSteps);
            var diagnostics = V8Ci.Gui.Configuration.FieldValidation.Validate(documents);
            Assert.True(diagnostics.Count == 0, string.Join("\n", diagnostics));
            Assert.Equal("copy", form.ReadValue(["sonar", "scanner", "transport"])!.GetValue<string>());
            var environment = await V8Ci.Gui.Security.EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "env-store"), CancellationToken.None);
            var editor = new V8Ci.Gui.Views.EnvironmentEditorViewModel(environment, documents, new Dictionary<string, string>());
            Assert.Contains(editor.Rows, row => row.Name == "SONAR_TOKEN" && row.Purpose.Contains("SonarQube"));
            var policy = new V8Ci.Gui.Security.PolicyBuilder().Build(documents.Project, documents, false);
            Assert.Contains("SONAR_TOKEN", policy.AllowedEnv);
            var exceptions = new V8Ci.Gui.Security.PolicyExceptions { SonarMounts = [new("ssh://scanner", "/srv/checkouts")] };
            var restored = JsonSerializer.Deserialize<V8Ci.Gui.Security.PolicyExceptions>(JsonSerializer.Serialize(exceptions))!;
            var granted = new V8Ci.Gui.Security.PolicyBuilder().Build(documents.Project, documents, false, exceptions: restored);
            Assert.Contains("sonar_mounts:", granted.Text);
            Assert.Contains("/srv/checkouts", granted.Text);
            Assert.Contains(granted.Permissions, p => p.Contains("ssh://scanner") && p.Contains("/srv/checkouts"));
            var workspace = await V8Ci.Gui.Security.PolicyWorkspace.LoadAsync(documents, environment, Path.Combine(root, "policies"), CancellationToken.None);
            workspace.SetSettings(workspace.Settings with { Manual = restored });
            await workspace.RefreshAsync(CancellationToken.None);
            Assert.Contains("/srv/checkouts", workspace.Preview!.Text);
            var external = Path.Combine(root, "external-policy.yaml");
            await File.WriteAllTextAsync(external, granted.Text);
            await workspace.SelectExternalAsync(external, CancellationToken.None);
            Assert.Contains(workspace.Preview!.Permissions, p => p.Contains("ssh://scanner") && p.Contains("/srv/checkouts"));
        }
        finally { Directory.Delete(root, true); }
    }

    private const string Relative = "results/sonar/sonar.scan/result.json";
    private static string Submitted(string url) => JsonSerializer.Serialize(new {
        status = "submitted", submission = new { dashboard_url = url, ce_task_id = "task", ce_task_url = "http://sonar:9000/api/ce/task?id=task" },
        input_manifest_sha256 = new string('a', 64), attempt = 2
    });

    private static async Task CheckAsync(string json, Func<RunObservation, RunObservation>? modify, bool expectedLink)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-sonar-").FullName;
        try
        {
            var file = Path.Combine(root, Relative); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var bytes = Encoding.UTF8.GetBytes(json); await File.WriteAllBytesAsync(file, bytes);
            var run = new RunObservation("id", root, "terminal", false, [new("sonar.scan", "succeeded", [new(2, "succeeded", 1)], null)], []) {
                Artifacts = [new("sonar", Relative, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)))]
            };
            var result = await new SonarPublicationReader().ReadAsync(modify?.Invoke(run) ?? run, ["private-canary"], CancellationToken.None);
            Assert.Equal(expectedLink, result.Url is not null);
            if (expectedLink) {
                Assert.True(result.HasEvidence);
                Assert.Equal("http://sonar:9000/dashboard?id=test&branch=feature%2Ftest", result.Url!.AbsoluteUri);
                Assert.Equal("Отчёт отправлен, обработка в SonarQube", result.Status);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public Task SonarSubmittedUsesVerifiedUrl() => CheckAsync(Submitted("http://sonar:9000/dashboard?id=test&branch=feature%2Ftest"), null, true);

    [Theory]
    [InlineData("file:///C:/secret")]
    [InlineData("http://user:pass@sonar:9000/dashboard")]
    [InlineData("http://sonar:9000/private%2Dcanary")]
    [InlineData("https://evil.example/dashboard")]
    public Task SonarRejectsUnsafeUrl(string url) => CheckAsync(Submitted(url), null, false);

    [Fact]
    public async Task SonarDoesNotReuseLinkWithoutCurrentSuccessOrValidArtifact()
    {
        var json = Submitted("http://sonar:9000/dashboard?id=test&branch=feature%2Ftest");
        await CheckAsync(json, run => run with { Artifacts = [] }, false);
        await CheckAsync(json, run => run with { Artifacts = [run.Artifacts[0] with { Sha256 = new string('0', 64) }] }, false);
        await CheckAsync(json, run => run with { Stages = [new("sonar.scan", "running", [], null)] }, false);
        await CheckAsync(json, run => run with { Stages = [new("sonar.scan", "succeeded", [new(3, "succeeded", 1)], null)] }, false);
        await CheckAsync("{\"status\":\"failed\",\"message\":\"failure\",\"attempt\":2}", null, false);
        await CheckAsync("{\"status\":\"submitted\",\"status\":\"failed\"}", null, false);
    }
}
