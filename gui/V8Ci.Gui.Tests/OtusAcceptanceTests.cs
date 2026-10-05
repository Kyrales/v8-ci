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
                documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "file", "infobase", "seed"], seed);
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
            run.DockerContext = "desktop-linux";
            run.SelectedProfile = Assert.Single(run.Profiles, profile => profile.Name == "file");
            run.SelectedPipeline = "ci";
            Assert.True(run.CanCheck, run.Prerequisite);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(40));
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
                    source, project = projectPath, profile = "file", pipeline = "ci", exitCode = exit,
                    seed = documents.ReadYamlScalar(documents.ConfigurationPath, ["profiles", "file", "infobase", "seed"]),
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
