using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class OtusAcceptanceTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task FullOtusCiRunsThroughGuiServicesOnDisposableCopy()
    {
        var source = Required("V8CI_GUI_OTUS_PROJECT");
        var evidence = Required("V8CI_GUI_OTUS_EVIDENCE");
        var cli = Required("V8CI_GUI_COMPANION_ACCEPTANCE");
        var profile = Environment.GetEnvironmentVariable("V8CI_GUI_OTUS_PROFILE") ?? "file";
        Assert.Contains(profile, new[] { "file", "server" });
        Assert.True(Directory.Exists(source));
        Assert.True(File.Exists(cli));
        Assert.False(Directory.Exists(evidence), "Use a new evidence directory; earlier runs must be preserved.");
        var before = SourceHashes(source);
        Directory.CreateDirectory(evidence);
        await File.WriteAllTextAsync(Path.Combine(evidence, "source-before.json"), JsonSerializer.Serialize(before));
        var projectPath = Path.Combine(evidence, "project");
        CopyProject(source, projectPath, true);
        try
        {
            var project = ProjectCatalog.Resolve(projectPath);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            if (Environment.GetEnvironmentVariable("V8CI_GUI_OTUS_SEED") is { } seed)
                documents.SetYamlValue(documents.ConfigurationPath, ["profiles", profile, "infobase", "seed"], seed);
            if (profile == "server")
            {
                documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "server", "executor", "env"], new[] { "ONEC_HASP_SERVER" });
                var suffix = Guid.NewGuid().ToString("N")[..12];
                foreach (var stage in new[] { "prepare", "yaxunit", "va" })
                    documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "server", "infobase", "databases", stage], "v8ci_accept_" + suffix + "_" + stage);
            }
            if (Environment.GetEnvironmentVariable("V8CI_GUI_OTUS_VA_EPF") is { } vaEpf)
            {
                Assert.True(File.Exists(vaEpf), "Explicit Vanessa EPF must exist.");
                var target = Path.Combine(projectPath, "tools", "acceptance-va.epf");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(vaEpf, target);
                documents.SetYamlValue(Path.Combine(projectPath, "v8project.yaml"), ["tools", "va", "epf_path"], "tools/acceptance-va.epf");
            }
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(evidence, "environment"), CancellationToken.None);
            var sourceEnv = EnvDocument.Parse(await File.ReadAllTextAsync(Path.Combine(source, ".env")));
            Assert.True(sourceEnv.IsValid, "Source env must parse without errors.");
            foreach (var entry in sourceEnv.Entries)
            {
                Assert.NotEqual(EnvValueKind.SecretReference, entry.Kind);
                environment.Set(entry.Name, entry.Kind, sourceEnv[entry.Name]);
            }
            if (Environment.GetEnvironmentVariable("V8CI_GUI_OTUS_IMAGE") is { } image)
                environment.Set("CI_IMAGE", EnvValueKind.Value, image);
            var inherited = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
            var policy = await PolicyWorkspace.LoadAsync(documents, environment, Path.Combine(evidence, "policies"), CancellationToken.None,
                inheritedEnvironment: () => inherited);
            policy.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(evidence, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success,
                "Disposable project configuration must save successfully.");
            using var registry = new OperationRegistry(Path.Combine(evidence, "operations"));
            using var run = new RunViewModel(documents, environment, cli, inheritedEnvironment: () => inherited, operations: registry);
            using var log = new StreamWriter(Path.Combine(evidence, "gui-run.log")) { AutoFlush = true };
            run.Log.CollectionChanged += (_, args) => { if (args.NewItems is not null) foreach (var line in args.NewItems.OfType<RunLogLine>()) log.WriteLine($"{line.Timestamp:O} {line.Source} {line.Text}"); };
            run.DockerContext = "desktop-linux";
            run.SelectedProfile = Assert.Single(run.Profiles, choice => choice.Name == profile);
            run.SelectedPipeline = "ci";
            Assert.True(run.CanCheck, run.Prerequisite);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(40));
            if (profile == "server") await RegisterServerDatabasesAsync(documents, environment, evidence, inherited, deadline.Token);
            Assert.True(await run.CheckAsync(deadline.Token), run.Error);
            Assert.True(await run.ShowPlanAsync(deadline.Token), run.Error);
            var child = await run.StartAsync(deadline.Token);
            Assert.NotNull(child);
            try
            {
                await run.Observation!.WaitAsync(deadline.Token);
                var exit = await child.Completion;
                await File.WriteAllTextAsync(Path.Combine(evidence, "outcome.json"), JsonSerializer.Serialize(new
                {
                    cli, cliHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cli))),
                    source, project = projectPath, profile, pipeline = "ci", exitCode = exit,
                    seed = documents.ReadYamlScalar(documents.ConfigurationPath, ["profiles", profile, "infobase", "seed"]),
                    operation = registry.Records.Single(record => record.Kind == OperationKind.Run).Id, state = registry.Records.Single(record => record.Kind == OperationKind.Run).State.ToString(),
                    runId = registry.Records.Single(record => record.Kind == OperationKind.Run).RunId, runRoot = registry.Records.Single(record => record.Kind == OperationKind.Run).RunRoot,
                    sourceConfigurationUnchanged = before.OrderBy(pair => pair.Key).SequenceEqual(SourceHashes(source).OrderBy(pair => pair.Key))
                }));
                Assert.Equal(0, exit);
                Assert.Equal(OperationState.Succeeded, registry.Records.Single(record => record.Kind == OperationKind.Run).State);
            }
            catch
            {
                if (!child.Completion.IsCompleted) await run.CancelAsync();
                throw;
            }
        }
        finally
        {
            var after = SourceHashes(source);
            await File.WriteAllTextAsync(Path.Combine(evidence, "source-after.json"), JsonSerializer.Serialize(after));
            Assert.Equal(before.OrderBy(pair => pair.Key), after.OrderBy(pair => pair.Key));
        }
    }

    private static string Required(string name) => Path.GetFullPath(Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"Set {name} explicitly for licensed acceptance."));

    private static async Task RegisterServerDatabasesAsync(DocumentSet documents, EnvironmentWorkspace environment, string evidence,
        IReadOnlyDictionary<string, string> inherited, CancellationToken ct)
    {
        var rac = Required("V8CI_GUI_ACCEPTANCE_RAC");
        Assert.True(File.Exists(rac), "Set V8CI_GUI_ACCEPTANCE_RAC to an installed RAC executable.");
        var server = environment.ReadValue("Server1C")!;
        var host = server.Split(':')[0]; var port = server.Contains(':') ? server.Split(':')[1] : "1541";
        var endpoint = host + ":1545";
        var project = ProjectCatalog.Resolve(documents.Project.RepositoryPath);
        var secretValues = new[] { environment.ReadValue("ServerPasswordPG"), environment.ReadValue("ServerPassword1C") }
            .Where(value => !string.IsNullOrEmpty(value)).Cast<string>().ToArray();
        async Task<string> Rac(params string[] args)
        {
            var snapshot = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.SeedPreparation, rac, args.Append(endpoint).ToArray(),
                project.RepositoryPath, inherited, [], secretValues);
            var child = await new CliClient().StartAsync(snapshot, ct);
            var lines = new List<string>();
            try
            {
                await foreach (var line in child.Output.ReadAllAsync(ct)) lines.Add(line.Text);
                var exit = await child.Completion.WaitAsync(ct);
                Assert.True(exit == 0, "RAC failed: " + string.Join('\n', lines));
                return string.Join('\n', lines);
            }
            finally { if (!child.Completion.IsCompleted) await child.SendCancelAsync(); }
        }
        var output = await Rac("cluster", "list");
        var clusters = output.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(block => block.Split('\n')
            .Where(line => line.Contains(':')).Select(line => line.Split(':', 2)).ToDictionary(pair => pair[0].Trim(), pair => pair[1].Trim()));
        var cluster = Assert.Single(clusters, row => row.GetValueOrDefault("port") == port)["cluster"];
        var created = new List<object>();
        foreach (var stage in new[] { "prepare", "yaxunit", "va" })
        {
            var name = documents.ReadYamlScalar(documents.ConfigurationPath, ["profiles", "server", "infobase", "databases", stage])!;
            Assert.StartsWith("v8ci_accept_", name);
            var result = await Rac("infobase", "create", "--cluster=" + cluster, "--create-database", "--name=" + name,
                "--dbms=PostgreSQL", "--db-server=" + environment.ReadValue("ServerPG"), "--db-name=" + name,
                "--db-user=" + environment.ReadValue("ServerUserPG"), "--db-pwd=" + environment.ReadValue("ServerPasswordPG"),
                "--locale=ru", "--scheduled-jobs-deny=on", "--license-distribution=allow", "--descr=v8-ci isolated component image acceptance");
            created.Add(new { Stage = stage, Name = name, Registration = result });
            await File.WriteAllTextAsync(Path.Combine(evidence, "server-databases.json"), JsonSerializer.Serialize(created));
        }
    }

    private static Dictionary<string, string> SourceHashes(string source) =>
        new[] { "v8ci.yaml", "v8project.yaml", "v8project.local.yaml", "v8-ci-policy.yaml", ".env" }
        .Where(name => File.Exists(Path.Combine(source, name)))
        .ToDictionary(name => name, name => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(source, name)))));

    private static void CopyProject(string source, string target, bool root)
    {
        Directory.CreateDirectory(target);
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            var name = Path.GetFileName(path);
            if (root && name is ".git" or ".env" or "build" or ".v8-ci" or "v8project.local.yaml") continue;
            var attributes = File.GetAttributes(path);
            Assert.False(attributes.HasFlag(FileAttributes.ReparsePoint), "Acceptance does not copy reparse points.");
            if (attributes.HasFlag(FileAttributes.Directory)) CopyProject(path, Path.Combine(target, name), false);
            else File.Copy(path, Path.Combine(target, name));
        }
    }
}
