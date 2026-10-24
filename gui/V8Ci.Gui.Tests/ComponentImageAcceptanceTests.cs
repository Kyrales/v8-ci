using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

[Trait("Category", "Workstation")]
public sealed class ComponentImageAcceptanceTests
{
    [Theory]
    [InlineData("file")]
    [InlineData("server")]
    public async Task RealComponentImageBuildThroughGuiPreservesProjectAndSource(string mode)
    {
        string Required(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("Set " + name + ".");
        var source = Required("V8CI_COMPONENT_IMPORT_SOURCE"); var docker = Required("V8CI_GUI_DOCKER_ACCEPTANCE");
        var context = Required("V8CI_GUI_DOCKER_CONTEXT"); var reports = Required("V8CI_COMPONENT_ACCEPTANCE_REPORTS");
        Directory.CreateDirectory(reports);
        var root = ComponentImageRecipe.CreateWorkspace(); var originalEnvHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source)));
        var project = ProjectCatalog.Resolve(root);
        // A private dummy project exercises the actual GUI flow without applying to the working project.
        await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nprofiles:\n  file:\n    executor: {type: docker, image: '${CI_IMAGE}'}\npipelines: {ci: [v8.prepare]}\n");
        var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
        var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
        environment.Set("CI_IMAGE", EnvValueKind.Value, "unchanged:tag");
        var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
        using var registry = new OperationRegistry(Path.Combine(root, "operations"));
        using var model = new DockerViewModel(documents, environment, settings, registry, docker, buildEnvironmentRoot: Path.Combine(root, "build-protected"));
        model.Reference = model.BuildReference;
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
        var reportPath = Path.Combine(reports, mode + "-" + stamp + ".json"); var logPath = Path.ChangeExtension(reportPath, ".log");
        using var log = new StreamWriter(logPath) { AutoFlush = true };
        model.Log.CollectionChanged += (_, args) => { if (args.NewItems is not null) foreach (var line in args.NewItems.OfType<RunLogLine>()) log.WriteLine($"{line.Timestamp:O} {line.Source} {line.Text}"); };
        using var deadline = new CancellationTokenSource(TimeSpan.FromHours(1));
        var started = Stopwatch.StartNew(); string? sourceHash = null; string? seed = null; var succeeded = false;
        try
        {
            Assert.NotNull(await model.ImportComponentParametersAsync(source, Path.GetDirectoryName(source)!, deadline.Token));
            settings.Set("registry", ""); settings.Set("repository", "v8-ci-gui-acceptance"); settings.Set("tag", "components-" + mode + "-" + stamp);
            settings.Set("seed", mode); settings.Set("applyAfterBuild", false); settings.Set("profile", "file"); model.Context = context;
            seed = model.Build.Snapshot(context, "components").SeedPath;
            if (Directory.Exists(seed)) seed = Path.Combine(seed, "1Cv8.1CD");
            await using (var file = File.OpenRead(seed)) sourceHash = Convert.ToHexString(await SHA256.HashDataAsync(file, deadline.Token));
            async Task<bool> Save(CancellationToken ct)
            {
                foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
                return (await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), ct)).Success;
            }
            model.ResolveBeforeOperation = Save; model.SaveAfterSuccess = Save; Assert.True(await Save(deadline.Token));
            Assert.True(await model.BuildAsync(deadline.Token), model.Error);
            Assert.True(model.ImageReady); Assert.True(model.EnvironmentApplied); Assert.Equal(model.Reference, environment.ReadValue("CI_IMAGE"));
            Assert.Empty(registry.Active); Assert.Empty(model.PreparedContexts);
            var image = Assert.IsType<DockerImage>(model.SelectedImage);
            Assert.Equal(context, image.Context);
            await using (var file = File.OpenRead(seed)) Assert.Equal(sourceHash, Convert.ToHexString(await SHA256.HashDataAsync(file, deadline.Token)));
            Assert.Equal(originalEnvHash, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(source))));
            succeeded = true;
        }
        finally
        {
            var image = model.SelectedImage;
            await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new { Mode = mode, Image = image, DurationSeconds = started.Elapsed.TotalSeconds,
                SourceHash = sourceHash, Succeeded = succeeded, Error = model.Error,
                Operations = registry.Records, PrivateProject = root, LogPath = logPath }, new JsonSerializerOptions { WriteIndented = true }));
            if (registry.Active.Count == 0) await BuildContext.ClearPreparedAsync(root, registry.GetLockedPaths(), CancellationToken.None);
        }
    }
}
