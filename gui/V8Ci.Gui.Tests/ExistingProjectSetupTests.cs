using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ExistingProjectSetupTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ConfigureExplicitProjectAndValidateGuiRun()
    {
        var root = Environment.GetEnvironmentVariable("V8CI_GUI_SETUP_PROJECT") ?? throw new InvalidOperationException("Set an explicitly authorized project to configure.");
        var cli = Environment.GetEnvironmentVariable("V8CI_GUI_SETUP_CLI") ?? throw new InvalidOperationException("Set companion CLI.");
        var report = Environment.GetEnvironmentVariable("V8CI_GUI_SETUP_REPORT") ?? throw new InvalidOperationException("Set a new report path.");
        Assert.False(File.Exists(report));
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
        using var registry = new OperationRegistry();
        Assert.DoesNotContain(registry.Active, operation => operation.Project.Id == documents.Project.Id);
        var environment = await EnvironmentWorkspace.LoadAsync(documents, null, CancellationToken.None);
        await environment.UsePlainFileAsync(Path.Combine(root, ".env"), CancellationToken.None);
        var policy = await PolicyWorkspace.LoadAsync(documents, environment, null, CancellationToken.None);
        await policy.UseGeneratedAsync(CancellationToken.None);
        policy.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
        var profile = environment.ReadValue("ServerMode1C") == "true" ? "server" : "file";
        var form = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
        Assert.NotNull(form.ReadValue(["profiles", profile]));
        form.SetValue(["default_profile"], JsonValue.Create(profile));
        var pipeline = documents.ReadYamlScalar(documents.ConfigurationPath, ["default_pipeline"]) ?? "ci";
        var snapshot = await environment.CreateSnapshotAsync(new Dictionary<string, string>());
        var image = snapshot.GetValueOrDefault("CI_IMAGE"); Assert.False(string.IsNullOrWhiteSpace(image));
        var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
        var context = Environment.GetEnvironmentVariable("V8CI_GUI_SETUP_CONTEXT") ?? throw new InvalidOperationException("Set Docker context.");
        settings.Set("dockerContext", context); settings.Set("mode", "ready"); settings.Set("profile", profile);
        settings.Set("imageReference", image); settings.Set("envVariable", "CI_IMAGE");
        foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
        var result = await new SaveCoordinator().SaveAsync(documents, registry.GetLockedPaths(), CancellationToken.None);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        using var run = new RunViewModel(documents, environment, cli, operations: registry);
        run.DockerContext = context;
        Assert.Equal(profile, run.SelectedProfile?.Name); Assert.Equal(pipeline, run.SelectedPipeline);
        Assert.True(run.CanCheck, run.Prerequisite);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ready = await run.CheckAsync(timeout.Token);
        var plan = ready && await run.ShowPlanAsync(timeout.Token);
        var request = new CommandBuilder(cli).Create(documents.Project, documents, new RunRequest(new RunSelection(profile, pipeline, false)),
            await environment.CreateSnapshotAsync(new Dictionary<string, string>()), dockerContext: context);
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { root, profile, pipeline, image, context,
            environment = environment.PlainPath, policy = policy.EffectivePath, ready, plan, error = run.Error, run.Status,
            arguments = request.Arguments, canRun = run.CanRun }, new JsonSerializerOptions { WriteIndented = true }));
        Assert.True(ready, run.Error); Assert.True(plan, run.Error); Assert.True(run.CanRun, run.Prerequisite);
    }
}
