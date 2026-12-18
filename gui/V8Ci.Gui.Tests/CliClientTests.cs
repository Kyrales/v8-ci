using System.Diagnostics;
using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace V8Ci.Gui.Tests;

public sealed class CliClientTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("working-directory")]
    [InlineData("cancel")]
    public async Task ProcessStartedSignalIsRaisedOnlyAfterSuccessfulStart(string scenario)
    {
        var root=Directory.CreateTempSubdirectory("cli-start-signal-").FullName;
        try
        {
            var snapshot=new OperationSnapshot(Guid.NewGuid(),ProjectCatalog.Resolve(root),OperationKind.Plan,
                TestExecutable,["--version"],scenario=="working-directory"?Path.Combine(root,"missing"):root,
                new Dictionary<string,string>(),[],[]);
            var started=false;
            using var cancel=new CancellationTokenSource();
            if(scenario=="cancel")cancel.Cancel();
            Task<CliInvocation> Start()=>new CliClient().StartAsync(snapshot,cancel.Token,()=>started=true);
            if(scenario=="working-directory")await Assert.ThrowsAsync<IOException>(Start);
            else if(scenario=="cancel")await Assert.ThrowsAnyAsync<OperationCanceledException>(Start);
            else
            {
                var invocation=await Start();
                await foreach(var line in invocation.Output.ReadAllAsync()) { }
                Assert.Equal(0,await invocation.Completion);
            }
            Assert.Equal(scenario=="success",started);
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public async Task OneRunImageOverridesSavedSelectionWithoutWritingPreferences()
    {
        await WithProject(async(project,documents)=>
        {
            documents.SetYamlValue(documents.ConfigurationPath,["executor"],System.Text.Json.Nodes.JsonNode.Parse("{\"type\":\"docker\",\"image\":\"local/default:tag\"}"));
            var image=new V8Ci.Gui.Docker.DockerImage("local/saved:tag","sha256:"+new string('c',64),1,"desktop-linux","npipe:////./pipe/dockerDesktopLinuxEngine",new string('a',64));
            var temporary=image with{Reference="local/temporary:tag",Id="sha256:"+new string('d',64)};
            var store=new V8Ci.Gui.Servers.LocalImageSettingsStore(Path.Combine(project.RepositoryPath,"preferences"));
            var key=V8Ci.Gui.Servers.LocalProjectKey.From(documents);
            await store.SaveAsync(key,new(new(),[]){WorkingImage=new(null,image,"engine")},default);
            foreach(var request in new CliRequest[]{new RunRequest(new(null,"ci",false)),new ValidateRequest(new(null,"ci",false)),new PlanRequest("ci",null)})
            {
                var snapshot=new CommandBuilder(TestExecutable,store,new(null,temporary,"engine")).Create(project,documents,request,new Dictionary<string,string>());
                Assert.Equal(temporary.Reference,ReadinessService.Argument(snapshot.Arguments,"--execution-image"));
                if(request is not PlanRequest)Assert.Equal(temporary.Id,ReadinessService.Argument(snapshot.Arguments,"--expected-docker-image-id"));
            }
            Assert.Equal(image,store.Read(key)!.WorkingImage!.Image);
            var next=new CommandBuilder(TestExecutable,store).Create(project,documents,new RunRequest(new(null,"ci",false)),new Dictionary<string,string>());
            Assert.Equal(image.Reference,ReadinessService.Argument(next.Arguments,"--execution-image"));
        });
    }

    [Fact]
    public async Task ProjectWorkingImageOverridesBothDockerProfilesButNotNativeOrYaml()
    {
        await WithProject(async(project,documents)=>
        {
            documents.SetYamlValue(documents.ConfigurationPath,["profiles"],new System.Text.Json.Nodes.JsonObject
            {
                ["a"]=System.Text.Json.Nodes.JsonNode.Parse("{\"executor\":{\"type\":\"docker\",\"image\":\"local/old:a\"}}"),
                ["b"]=System.Text.Json.Nodes.JsonNode.Parse("{\"executor\":{\"type\":\"docker\",\"image\":\"local/old:b\"}}"),
                ["native"]=System.Text.Json.Nodes.JsonNode.Parse("{\"executor\":{\"type\":\"local\"}}")
            });
            var draft=documents.Get(documents.ConfigurationPath).Draft;
            var image=new V8Ci.Gui.Docker.DockerImage("local/chosen:tag","sha256:"+new string('c',64),1,"desktop-linux","npipe:////./pipe/dockerDesktopLinuxEngine",new string('a',64));
            var store=new V8Ci.Gui.Servers.LocalImageSettingsStore(Path.Combine(project.RepositoryPath,"preferences"));
            await store.SaveAsync(V8Ci.Gui.Servers.LocalProjectKey.From(documents),new(new(),[]){WorkingImage=new(null,image,"engine")},default);
            var builder=new CommandBuilder(TestExecutable,store);
            foreach(var profile in new[]{"a","b","native"})
            foreach(var request in new CliRequest[]{new RunRequest(new(profile,"ci",false)),new ValidateRequest(new(profile,"ci",false)),new PlanRequest("ci",profile)})
            {
                var snapshot=builder.Create(project,documents,request,new Dictionary<string,string>());
                Assert.Equal(profile!="native",snapshot.Arguments.Contains("--execution-image"));
                if(profile!="native")Assert.Equal(image.Reference,ReadinessService.Argument(snapshot.Arguments,"--execution-image"));
                if(request is PlanRequest)
                {Assert.DoesNotContain("--docker-context",snapshot.Arguments);Assert.DoesNotContain("--expected-docker-image-id",snapshot.Arguments);}
            }
            Assert.Equal(draft,documents.Get(documents.ConfigurationPath).Draft);
            var environment=await EnvironmentWorkspace.LoadAsync(documents,Path.Combine(project.RepositoryPath,"runtime-env"),default);
            using var model=new V8Ci.Gui.Views.RunViewModel(documents,environment,localImages:store);
            var prepared=builder.Create(project,documents,new RunRequest(new("a","ci",false)),new Dictionary<string,string>());
            Assert.True(model.WorkingImageIsCurrent(prepared));
            var external=new V8Ci.Gui.Servers.LocalImageSettingsStore(Path.Combine(project.RepositoryPath,"preferences"));
            var key=V8Ci.Gui.Servers.LocalProjectKey.From(documents);var value=external.Read(key)!;
            await external.SaveAsync(key,value with{WorkingImage=new(null,image with{Reference="local/different:tag"},"engine")},default);
            Assert.False(model.WorkingImageIsCurrent(prepared));
        });
    }
    [Fact]
    public async Task CurrentPcBindingPinsRunAndValidationWithoutLegacyPreferences()
    {
        await WithProject(async (project, documents) =>
        {
            documents.SetYamlValue(documents.ConfigurationPath, ["executor", "type"], "docker");
            documents.SetYamlValue(documents.ConfigurationPath, ["executor", "image"], "local/fixture:8.5.4.2072_no-edt_dt");
            var store = new V8Ci.Gui.Servers.LocalImageSettingsStore(Path.Combine(project.RepositoryPath, "user-preferences"));
            var image = new V8Ci.Gui.Docker.DockerImage("local/fixture:8.5.4.2072_no-edt_dt", "sha256:" + new string('a', 64), 1,
                "desktop-linux", "npipe:////./pipe/dockerDesktopLinuxEngine", new string('b', 64));
            await store.SaveAsync(V8Ci.Gui.Servers.LocalProjectKey.From(documents), new(new(), [new(null, image, "current-engine")]), default);
            var builder = new CommandBuilder(TestExecutable, store);
            foreach (var request in new CliRequest[] { new RunRequest(new(null, "ci", false)), new ValidateRequest(new(null, "ci", false)) })
            {
                var snapshot = builder.Create(project, documents, request, new Dictionary<string, string>());
                Assert.Equal(image.Id, snapshot.Arguments[snapshot.Arguments.ToList().IndexOf("--expected-docker-image-id") + 1]);
                Assert.Equal(image.Endpoint, snapshot.Arguments[snapshot.Arguments.ToList().IndexOf("--expected-docker-endpoint") + 1]);
                Assert.Equal("desktop-linux", snapshot.Arguments[snapshot.Arguments.ToList().IndexOf("--docker-context") + 1]);
            }
            Assert.DoesNotContain(documents.Documents, document => document.Role == DocumentRole.DockerPreferences);
            var legacy = Path.Combine(project.RepositoryPath, ".v8-ci", "gui", "docker.json");
            Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
            await File.WriteAllTextAsync(legacy, "{changed Legacy file is not a dependency");
            Assert.Contains(image.Id, builder.Create(project, documents, new RunRequest(new(null, "ci", false)), new Dictionary<string, string>()).Arguments);
        });
    }

    [Fact]
    public async Task SelectedServerScopeDoesNotLockUnselectedTestBases()
    {
        await WithProject((project, documents) => {
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "type"], "server");
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "server"], "host");
            var form = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
            foreach (var kind in new[] { "v8.prepare", "v8.syntax", "v8.test.yaxunit", "v8.test.va" })
                form.Append(["pipelines", "ci"], System.Text.Json.Nodes.JsonValue.Create(kind));
            foreach (var name in new[] { "prepare", "syntax", "yaxunit", "va" }) documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "databases", name], "ci_" + name);
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new(null, "ci", false), OnlyStageIds: ["v8.prepare", "v8.syntax"]), new Dictionary<string, string>(),
                stageSelection: new("subset", ["v8.prepare", "v8.syntax"], new string('a', 64)));
            Assert.Equal(2, snapshot.ResourceKeys.Count(key => key.StartsWith("server-db|", StringComparison.Ordinal)));
            return Task.CompletedTask;
        });
    }
    [Theory]
    [InlineData("v8.make.cf")]
    [InlineData("v8.make.cfe")]
    public async Task SelectedServerBuildLocksPreparationDatabase(string kind)
    {
        await WithProject((project, documents) =>
        {
            documents.SetDraft(documents.ConfigurationPath, $$"""
                version: 2
                infobase: {type: server, server: host, dbms: {server: dbms}, databases: {prepare: ci_prepare} }
                pipelines:
                  ci:
                    steps:
                      - {id: build, step: {{kind}}}
                """);
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new(null, "ci", false), OnlyStageIds: ["build"]), new Dictionary<string, string>());
            Assert.Single(snapshot.ResourceKeys, key => key.StartsWith("server-db|", StringComparison.Ordinal));
            Assert.Single(snapshot.ResourceKeys, key => key.StartsWith("dbms-db|", StringComparison.Ordinal));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ExpandedServerScopeLocksSelectedProfileBases()
    {
        await WithProject((project, documents) =>
        {
            documents.SetDraft(documents.ConfigurationPath, """
                version: 2
                infobase: {type: server, server: host, dbms: {server: dbms}, databases: {prepare: prepare_db, va: '${VA_DATABASES}'}}
                pipelines:
                  ci:
                    steps:
                      - {id: prep, step: v8.prepare, database: prepare_db}
                      - {id: va-one, step: v8.test.va, needs: [prep]}
                      - {id: va-two, step: v8.test.va, needs: [prep], database: old_va}
                """);
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new(null, "ci", false), OnlyStageIds: ["prep", "va-two"]), new Dictionary<string, string> { ["VA_DATABASES"] = ", second_va, spare" });
            Assert.Equal(2, snapshot.ResourceKeys.Count(key => key.StartsWith("server-db|", StringComparison.Ordinal)));
            Assert.Equal(2, snapshot.ResourceKeys.Count(key => key.StartsWith("dbms-db|", StringComparison.Ordinal)));
            var second = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("host|second_va")));
            Assert.Contains("server-db|" + second, snapshot.ResourceKeys);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ExactSelectorIsCanonicalAndCatalogDoesNotResolveDockerImage()
    {
        await WithProject((project, documents) =>
        {
            var builder = new CommandBuilder(TestExecutable);
            var run = builder.Create(project, documents, new RunRequest(new(null, "ci", false), OnlyStageIds: ["v8.syntax", "v8.prepare", "v8.syntax"]), new Dictionary<string, string>());
            Assert.Equal(2, run.Arguments.Count(value => value == "--only-stage"));
            Assert.DoesNotContain("--staged", run.Arguments); Assert.DoesNotContain("--through", run.Arguments);
            Assert.Throws<ArgumentException>(() => builder.Create(project, documents, new RunRequest(new(null, "ci", false), OnlyStageIds: []), new Dictionary<string, string>()));
            documents.SetYamlValue(documents.ConfigurationPath, ["executor", "type"], "docker");
            documents.SetYamlValue(documents.ConfigurationPath, ["executor", "image"], "${MISSING_IMAGE}");
            var catalog = builder.Create(project, documents, new PlanRequest("ci", null, CatalogOnly: true), new Dictionary<string, string>());
            Assert.Null(catalog.DockerImageReference); Assert.Contains("--catalog-only", catalog.Arguments);
            Assert.DoesNotContain("--expected-docker-image-id", catalog.Arguments);
            return Task.CompletedTask;
        });
    }
    [Fact]
    public async Task SelectedCleanDistinguishesLocalHistoryFromCiRootNamedLocal()
    {
        await WithProject((project, documents) =>
        {
            var id = Guid.NewGuid();
            var builder = new CommandBuilder(TestExecutable);
            var local = builder.Create(project, documents, new CleanRequest(TimeSpan.FromSeconds(1), null, true, id, LocalRun: true), new Dictionary<string, string>());
            Assert.Contains("--local", local.Arguments); Assert.DoesNotContain("--root-id", local.Arguments);
            var managed = builder.Create(project, documents, new CleanRequest(TimeSpan.FromSeconds(1), "local", true, id), new Dictionary<string, string>());
            Assert.Contains("--root-id", managed.Arguments); Assert.DoesNotContain("--local", managed.Arguments);
            Assert.Throws<ArgumentException>(() => builder.Create(project, documents, new CleanRequest(TimeSpan.FromSeconds(1), "local", true, id, LocalRun: true), new Dictionary<string, string>()));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task AppliedImageIdentityIsPassedToFirstRunWithoutAReadinessSnapshot()
    {
        await WithProject(async (project, documents) =>
        {
            documents.SetYamlValue(documents.ConfigurationPath, ["executor", "type"], "docker");
            documents.SetYamlValue(documents.ConfigurationPath, ["executor", "image"], "fixture:latest");
            var settings = await V8Ci.Gui.Docker.ImageSettings.LoadAsync(documents, CancellationToken.None);
            var id = "sha256:" + new string('a', 64);
            settings.RecordAppliedImage(documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]), new("fixture:latest", id, 1, "desktop-linux", "npipe:////./pipe/selected", "fingerprint"));
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new(null, "ci", false)), new Dictionary<string, string>());
            Assert.Equal(id, snapshot.Arguments[snapshot.Arguments.ToList().IndexOf("--expected-docker-image-id") + 1]);
            Assert.Equal("npipe:////./pipe/selected", snapshot.Arguments[snapshot.Arguments.ToList().IndexOf("--expected-docker-endpoint") + 1]);
            Assert.Equal("desktop-linux", snapshot.Arguments[snapshot.Arguments.ToList().IndexOf("--docker-context") + 1]);
            Assert.Throws<InvalidOperationException>(() => new CommandBuilder(TestExecutable).Create(project, documents,
                new RunRequest(new(null, "ci", false)), new Dictionary<string, string>(), dockerContext: "other"));
            var plan = new CommandBuilder(TestExecutable).Create(project, documents, new PlanRequest("ci", null), new Dictionary<string, string>());
            Assert.DoesNotContain("--expected-docker-image-id", plan.Arguments);
        });
    }

    [Fact]
    public async Task DockerPlanOmitsExecutionOnlyContextFlag()
    {
        await WithProject((project, documents) =>
        {
            documents.SetYamlValue(documents.ConfigurationPath, ["executor", "type"], "docker");
            documents.SetYamlValue(documents.ConfigurationPath, ["executor", "image"], "fixture:latest");
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new PlanRequest("ci", null), new Dictionary<string, string>(), dockerContext: "desktop-linux");
            Assert.Equal("fixture:latest", snapshot.DockerImageReference);
            Assert.DoesNotContain("--docker-context", snapshot.Arguments);
            return Task.CompletedTask;
        });
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HistoryCleanUsesJsonForPreviewAndActualSweep(bool dryRun)
    {
        await WithProject((project, documents) =>
        {
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new CleanRequest(TimeSpan.FromDays(30), null, dryRun), new Dictionary<string, string>());
            Assert.Contains("--json", snapshot.Arguments);
            Assert.DoesNotContain("--gui-events", snapshot.Arguments);
            Assert.DoesNotContain("--gui-control", snapshot.Arguments);
            Assert.Equal(dryRun, snapshot.Arguments.Contains("--dry-run"));
            return Task.CompletedTask;
        });
    }
    [Fact]
    public async Task ContinuationUsesHandoffImageAndHashesFixedInputs()
    {
        await WithProject((project, documents) =>
        {
            var handoff = Path.Combine(project.RepositoryPath, "handoff"); Directory.CreateDirectory(handoff);
            var originalId = "sha256:" + new string('a', 64);
            File.WriteAllText(Path.Combine(handoff, "handoff.json"), JsonSerializer.Serialize(new { version = 1, docker_image_id = originalId }));
            foreach (var name in new[] { "run.json", "plan.json", "ci-context.json" }) File.WriteAllText(Path.Combine(handoff, name), "{}");
            var snapshot = new CommandBuilder(TestExecutable).Create(project, documents,
                new ContinueRequest(new StagedOptions("v8.cleanup", "context.json", null, handoff)), new Dictionary<string, string>(), dockerContext: "receiving-context");
            Assert.Equal(originalId, snapshot.DockerImageReference);
            Assert.Contains("receiving-context", snapshot.Arguments);
            Assert.Contains(Path.Combine(handoff, "handoff.json"), snapshot.FileHashes.Keys);
            Assert.Contains(Path.Combine(handoff, "run.json"), snapshot.FileHashes.Keys);
            Assert.Contains(Path.Combine(handoff, "plan.json"), snapshot.FileHashes.Keys);
            Assert.Contains(Path.Combine(handoff, "ci-context.json"), snapshot.FileHashes.Keys);
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData("bad-id")]
    [InlineData("sha256:short")]
    public async Task ContinuationRejectsInvalidImageBeforeStartingProcess(string image)
    {
        await WithProject((project, documents) =>
        {
            var handoff = Path.Combine(project.RepositoryPath, "handoff"); Directory.CreateDirectory(handoff);
            File.WriteAllText(Path.Combine(handoff, "handoff.json"), JsonSerializer.Serialize(new { version = 1, docker_image_id = image }));
            Assert.Throws<InvalidOperationException>(() => new CommandBuilder(TestExecutable).Create(project, documents,
                new ContinueRequest(new StagedOptions("v8.cleanup", "context.json", null, handoff)), new Dictionary<string, string>()));
            return Task.CompletedTask;
        });
    }
    private static string TestExecutable => Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");

    [Fact]
    public async Task RealCompanionCompatibilityIsReadonly()
    {
        var executable = Environment.GetEnvironmentVariable("V8CI_GUI_COMPANION_ACCEPTANCE");
        if (executable is null) return;
        await WithProject(async (project, _) =>
        {
            var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
            var snapshot = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Run, executable, ["run", "ci"], project.RepositoryPath, environment, []);
            var result = await new CliCompatibility().CheckAsync(snapshot, CancellationToken.None);
            Assert.True(result.CanRun, string.Join("\n", result.Diagnostics));
            Assert.False(Directory.Exists(Path.Combine(project.RepositoryPath, ".v8-ci", "runs")));
            if (Environment.GetEnvironmentVariable("V8CI_GUI_COMPANION_REPORT") is { } report)
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { executable, result.Version, result.ExecutableHash, result.CanRun, result.Diagnostics, commands = "version and help only" }));
        });
    }

    [Theory]
    [InlineData("0.1.13", null, false)]
    [InlineData("0.1.14", "staged", false)]
    [InlineData("0.1.14", null, true)]
    public async Task OldCliCannotRun(string version, string? missingFlag, bool expected)
    {
        await WithProject(async (project, _) =>
        {
            var calls = Path.Combine(project.RepositoryPath, "calls.jsonl");
            var environment = new Dictionary<string, string> { ["V8CI_TEST_VERSION"] = version, ["V8CI_TEST_CALLS"] = calls };
            if (missingFlag is not null) environment["V8CI_TEST_MISSING_FLAG"] = missingFlag;
            var snapshot = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Run, TestExecutable, ["run", "ci"], project.RepositoryPath, environment, []);
            var result = await new CliCompatibility().CheckAsync(snapshot, CancellationToken.None);
            Assert.Equal(expected, result.CanRun);
            Assert.NotEmpty(result.ExecutableHash!);
            foreach (var line in await File.ReadAllLinesAsync(calls))
            {
                var arguments = JsonSerializer.Deserialize<string[]>(line)!;
                Assert.True(arguments.Contains("--version") || arguments.Contains("--help"));
            }
        });
    }

    [Fact]
    public async Task CompatibilityAllowsSlowProcessStartup()
    {
        await WithProject(async (project, _) =>
        {
            var snapshot = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Run, TestExecutable,
                ["run", "ci"], project.RepositoryPath,
                new Dictionary<string, string> { ["V8CI_TEST_VERSION_DELAY_MS"] = "6000" }, []);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await new CliCompatibility().CheckAsync(snapshot, deadline.Token);
            Assert.True(result.CanRun, string.Join("\n", result.Diagnostics));
        });
    }

    [Fact]
    public async Task ArgumentListPreservesSpacesAndUnicode()
    {
        await WithProject(async (project, _) =>
        {
            var args = new[] { "путь с пробелами", "quote\"inside", "trailing\\", "", "$literal; & *" };
            var snapshot = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Validate, TestExecutable,
                args, project.RepositoryPath, new Dictionary<string, string>(), []);
            var invocation = await new CliClient().StartAsync(snapshot, CancellationToken.None);
            var output = await CollectAsync(invocation);
            Assert.Equal(0, await invocation.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
            using var payload = JsonDocument.Parse(Assert.Single(output, line => line.Text.Contains("test-payload", StringComparison.Ordinal)).Text);
            Assert.Equal(args, payload.RootElement.GetProperty("payload").GetProperty("args").EnumerateArray().Select(item => item.GetString()));
            Assert.Equal(project.RepositoryPath, payload.RootElement.GetProperty("payload").GetProperty("cwd").GetString());
        });
    }

    [Fact]
    public async Task EnvironmentIsPerProcess()
    {
        await WithProject(async (project, _) =>
        {
            var before = Environment.GetEnvironmentVariable("V8CI_TEST_ENV");
            var values = new[] { "first-process-canary", "second-process-canary" };
            var invocations = await Task.WhenAll(values.Select(value => new CliClient().StartAsync(new OperationSnapshot(Guid.NewGuid(), project,
                OperationKind.Validate, TestExecutable, ["--echo-secret"], project.RepositoryPath,
                new Dictionary<string, string> { ["V8CI_TEST_ENV"] = value }, []), CancellationToken.None)));
            for (var index = 0; index < invocations.Length; index++)
            {
                var output = await CollectAsync(invocations[index]);
                Assert.Equal(0, await invocations[index].Completion.WaitAsync(TimeSpan.FromSeconds(10)));
                using var payload = JsonDocument.Parse(Assert.Single(output, line => line.Text.Contains("test-payload", StringComparison.Ordinal)).Text);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(values[index]))), payload.RootElement.GetProperty("payload").GetProperty("environmentHash").GetString());
                Assert.DoesNotContain(values[index], string.Join("\n", output.Select(line => line.Text)));
            }
            Assert.Equal(before, Environment.GetEnvironmentVariable("V8CI_TEST_ENV"));
        });
    }

    [Fact]
    public async Task BothOutputStreamsDrainWithoutAConsumer()
    {
        await WithProject(async (project, _) =>
        {
            var invocation = await new CliClient().StartAsync(new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Validate,
                TestExecutable, ["--flood"], project.RepositoryPath, new Dictionary<string, string>(), []), CancellationToken.None);
            Assert.Equal(0, await invocation.Completion.WaitAsync(TimeSpan.FromSeconds(15)));
            var output = await CollectAsync(invocation);
            Assert.Equal(3002, invocation.StandardOutputLinesRead);
            Assert.Equal(3000, invocation.StandardErrorLinesRead);
            Assert.Equal(6002, output.Count + invocation.DroppedOutputLines);
            Assert.True(invocation.DroppedOutputLines > 0);
        });
    }

    [Theory]
    [InlineData("1")]
    [InlineData("quote\"and\\slash")]
    [InlineData("first-secret-line\nsecond-secret-line")]
    public async Task RedactionKeepsJsonProtocolValid(string secret)
    {
        await WithProject(async (project, _) =>
        {
            var invocation = await new CliClient().StartAsync(new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Validate,
                TestExecutable, ["--echo-secret"], project.RepositoryPath, new Dictionary<string, string> { ["V8CI_TEST_ENV"] = secret }, []), CancellationToken.None);
            var output = await CollectAsync(invocation);
            Assert.Equal(0, await invocation.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
            foreach (var line in output.Where(line => line.Stream == CliOutputStream.StandardOutput))
            {
                using var parsed = JsonDocument.Parse(line.Text);
                Assert.Equal(1, parsed.RootElement.GetProperty("protocol").GetInt32());
                if (parsed.RootElement.GetProperty("event").GetString() == "secret-payload")
                    Assert.DoesNotContain(secret, parsed.RootElement.GetProperty("payload").GetProperty("value").GetString()!);
            }
            foreach (var part in secret.Split('\n')) Assert.DoesNotContain(output.Where(line => line.Stream == CliOutputStream.StandardError), line => line.Text.Contains(part, StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task CancellationUsesProcessScopedStdinAndDrainsCleanup()
    {
        await WithProject(async (project, _) =>
        {
            var invocation = await new CliClient().StartAsync(new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Run,
                TestExecutable, ["--wait-control"], project.RepositoryPath, new Dictionary<string, string>(), []), CancellationToken.None);
            var first = await invocation.Output.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("ready", first.Text);
            await invocation.SendCancelAsync(); await invocation.SendCancelAsync();
            Assert.Equal(130, await invocation.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
            var output = await CollectAsync(invocation);
            Assert.Contains(output, line => line.Text.Contains("cleanup complete", StringComparison.Ordinal));
            Assert.Contains(output, line => line.Text.Contains("invocation-finished", StringComparison.Ordinal));
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task StopProbeWaitsForRunningOrAlreadyDisposedProcess(bool exitsNaturally, bool catalogOnly)
    {
        await WithProject(async (project, _) =>
        {
            var start = new ProcessStartInfo(TestExecutable, "--version")
            {
                WorkingDirectory = project.RepositoryPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["V8CI_TEST_VERSION_WAIT_STDIN"] = "1";
            using var allowCompletion = new ManualResetEventSlim();
            var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var process = new PausedDisposalProcess(disposed, allowCompletion) { StartInfo = start };
            Assert.True(process.Start());
            IReadOnlyList<string> arguments = catalogOnly
                ? ["--config", "config.json", "plan", "ci", "--profile", "file", "--catalog-only"]
                : ["--version"];
            var snapshot = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Plan,
                TestExecutable, arguments, project.RepositoryPath, new Dictionary<string, string>(), []);
            var invocation = new CliInvocation(process, snapshot, new(process.Id, null, TestExecutable, ""));
            try
            {
                if (exitsNaturally)
                {
                    process.StandardInput.Close();
                    await disposed.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.False(invocation.Completion.IsCompleted);
                }
                var stop = invocation.StopProbeAsync();
                allowCompletion.Set();
                await stop;
                Assert.True(invocation.Completion.IsCompletedSuccessfully);
                Assert.Equal(exitsNaturally, await invocation.Completion == 0);
            }
            finally
            {
                allowCompletion.Set();
                await invocation.Completion.WaitAsync(TimeSpan.FromSeconds(15));
            }
        });
    }

    private sealed class PausedDisposalProcess(TaskCompletionSource disposed, ManualResetEventSlim allowCompletion) : Process
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            disposed.TrySetResult();
            if (!allowCompletion.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Test did not release process disposal.");
        }
    }

    private static async Task<List<CliOutput>> CollectAsync(CliInvocation invocation)
    {
        var output = new List<CliOutput>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await foreach (var line in invocation.Output.ReadAllAsync(timeout.Token)) output.Add(line);
        return output;
    }

    [Fact]
    public async Task SelectedProfileAndPipelineDoNotMutateDocuments()
    {
        await WithProject((project, documents) =>
        {
            var before = documents.Documents.ToDictionary(file => file.Path, file => file.DraftHash);
            var env = new Dictionary<string, string> { ["SECRET"] = "process-secret" };
            var snapshot = new CommandBuilder("v8-ci.exe").Create(project, documents,
                new RunRequest(new RunSelection("non-default-profile", "selected-pipeline", true)), env);
            Assert.Contains("non-default-profile", snapshot.Arguments);
            Assert.Contains("selected-pipeline", snapshot.Arguments);
            Assert.Contains("--keep-failed-infobase", snapshot.Arguments);
            Assert.Equal(documents.ConfigurationPath, snapshot.Arguments[snapshot.Arguments.ToList().IndexOf("--config") + 1]);
            Assert.Equal(documents.HostPolicy!.EffectivePath, snapshot.Arguments[snapshot.Arguments.ToList().IndexOf("--policy") + 1]);
            Assert.All(documents.Documents, file => Assert.Equal(before[file.Path], file.DraftHash));
            env["SECRET"] = "changed";
            Assert.Equal("process-secret", snapshot.Environment["SECRET"]);
            Assert.DoesNotContain("process-secret", string.Join(" ", snapshot.Arguments));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task StagedUsesReadonlyPreflight()
    {
        await WithProject((project, documents) =>
        {
            var snapshot = new CommandBuilder("v8-ci.exe").Create(project, documents,
                new ValidateRequest(new RunSelection("docker", "ci", false), new StagedOptions("tests", "CI context.json", null, null, "out.json")),
                new Dictionary<string, string>());
            Assert.Equal(OperationKind.Validate, snapshot.Kind);
            Assert.Contains("validate", snapshot.Arguments);
            Assert.Contains("--staged", snapshot.Arguments);
            Assert.Contains(Path.Combine(project.RepositoryPath, "CI context.json"), snapshot.Arguments);
            Assert.DoesNotContain("run", snapshot.Arguments);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task CleanupUsesRequestedRunAndRoot()
    {
        await WithProject((project, documents) =>
        {
            var runId = Guid.NewGuid();
            var snapshot = new CommandBuilder("v8-ci.exe").Create(project, documents,
                new CleanupRequest(runId, "saved-root", new DockerExpectation("remote", "tcp://docker.example:2376", null)), new Dictionary<string, string>());
            Assert.Contains(runId.ToString(), snapshot.Arguments);
            Assert.Contains("saved-root", snapshot.Arguments);
            Assert.Contains("tcp://docker.example:2376", snapshot.Arguments);
            Assert.DoesNotContain("--expected-docker-image-id", snapshot.Arguments);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ContextAndProviderCannotBeCombined()
    {
        await WithProject((project, documents) =>
        {
            Assert.Throws<ArgumentException>(() => new CommandBuilder("v8-ci.exe").Create(project, documents,
                new RunRequest(new RunSelection("docker", "ci", false), new StagedOptions("tests", "context.json", "gitflic", null, "handoff.json")),
                new Dictionary<string, string>()));
            return Task.CompletedTask;
        });
    }

    private static async Task WithProject(Func<ProjectIdentity, DocumentSet, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-client-" + Guid.NewGuid());
        var repository = Path.Combine(root, "Проект с пробелом"); Directory.CreateDirectory(repository);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(repository, "v8ci.yaml"), "version: 2\ninfobase: {type: file}\npipelines: {ci: []}\n");
            var project = ProjectCatalog.Resolve(repository);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "environment"), CancellationToken.None);
            await PolicyWorkspace.LoadAsync(documents, environment, Path.Combine(root, "policies"), CancellationToken.None);
            await action(project, documents);
        }
        finally { Directory.Delete(root, true); }
    }
}
