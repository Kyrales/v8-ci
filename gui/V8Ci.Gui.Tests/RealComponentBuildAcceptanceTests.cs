using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

[Trait("Category", "Workstation")]
public sealed class RealComponentBuildAcceptanceTests
{
    [Fact]
    public async Task PublishAndUpdateConfiguredServerThroughGui()
    {
        if (Environment.GetEnvironmentVariable("V8CI_GUI_SERVER_UPDATE") != "1") return;
        var project = Environment.GetEnvironmentVariable("V8CI_GUI_SERVER_PROJECT")!;
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(project), CancellationToken.None);
        var environment = await EnvironmentWorkspace.LoadAsync(documents, null, CancellationToken.None);
        var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
        using var registry = new OperationRegistry(Path.Combine(Path.GetTempPath(), "v8-ci-real-server-" + Guid.NewGuid()));
        using var model = new DockerViewModel(documents, environment, settings, registry, Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE"));
        using var log = new StreamWriter(Environment.GetEnvironmentVariable("V8CI_GUI_SERVER_LOG")!) { AutoFlush = true };
        model.Log.CollectionChanged += (_, args) => { if (args.NewItems is not null) foreach (var line in args.NewItems.OfType<RunLogLine>()) log.WriteLine(line.Text); };
        model.ConfirmPostPush = _ => Task.FromResult(true);
        model.ResolveBeforeOperation = _ => Task.FromResult(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        Assert.True(model.PostPushEnabled);
        Assert.True(await model.PushAsync(timeout.Token), model.Status + "\n" + model.Error);
        Assert.Equal("Образ отправлен в registry · сервер обновлён", model.Status);
        Assert.Empty(registry.Active);
        Assert.Equal(2, registry.Records.Count);
        Assert.Contains(model.Log, line => line.Text.StartsWith("server_update_verified="));
    }

    [Fact]
    public async Task PushExistingCompleteImageThroughGui()
    {
        if (Environment.GetEnvironmentVariable("V8CI_GUI_COMPONENT_PUSH") != "1") return;
        var target = Environment.GetEnvironmentVariable("V8CI_GUI_COMPONENT_TARGET")!;
        Assert.Contains("-ci:", target);
        var docker = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE")!;
        var root = Directory.CreateTempSubdirectory("v8-ci-real-push-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nprofiles:\n  server:\n    executor: {type: docker, image: '${V8_CI_IMAGE}'}\npipelines: {ci: [v8.prepare]}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            environment.Set("V8_CI_IMAGE", EnvValueKind.Value, "unchanged:tag");
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("imageReference", target); settings.Set("dockerContext", "desktop-linux");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, docker);
            model.ResolveBeforeOperation = _ => Task.FromResult(true);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            await model.RefreshAsync(deadline.Token);
            Assert.True(model.CanPush, model.Error);
            Assert.True(await model.PushAsync(deadline.Token), model.Error);
            Assert.Equal("Образ отправлен в registry", model.Status);
            Assert.Equal("unchanged:tag", environment.ReadValue("V8_CI_IMAGE"));
            Assert.Empty(registry.Active);
        }
        finally { Directory.Delete(root, true); }
    }

    // Opt in with source docker.json, an explicit distinct target, Docker executable,
    // and reports directory. No runtime project environment or credentials are imported.
    [Fact]
    public async Task ReadySeedBuildThroughGuiSurvivesReopenAndRunsEntrypoint()
    {
        var source = Environment.GetEnvironmentVariable("V8CI_GUI_COMPONENT_SETTINGS");
        if (source is null) return;
        string Required(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("Set " + name + ".");
        var docker = Required("V8CI_GUI_DOCKER_ACCEPTANCE");
        var target = Required("V8CI_GUI_COMPONENT_TARGET");
        var reports = Required("V8CI_COMPONENT_ACCEPTANCE_REPORTS");
        var originalSettings = await File.ReadAllBytesAsync(source);
        var input = JsonNode.Parse(originalSettings)!.AsObject();
        Assert.Contains("-ci:", target, StringComparison.Ordinal);
        var seed = input["distributions"]!["seed"]!.GetValue<string>();
        Assert.Contains(Path.GetExtension(seed).ToLowerInvariant(), new[] { ".dt", ".1cd" });
        var seedFile = Path.GetExtension(seed).Equals(".dt", StringComparison.OrdinalIgnoreCase) ? "base.dt" : "1Cv8.1CD";
        var seedHash = await HashAsync(seed, CancellationToken.None);
        Assert.NotNull(seedHash);
        var context = input["dockerContext"]!.GetValue<string>();
        var root = ComponentImageRecipe.CreateWorkspace();
        Directory.CreateDirectory(reports);
        var report = Path.Combine(reports, "ready-dt-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json");
        var logPath = Path.ChangeExtension(report, ".log");
        await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nprofiles:\n  server:\n    executor: {type: docker, image: '${V8_CI_IMAGE}'}\npipelines: {ci: [v8.prepare]}\n");
        var project = ProjectCatalog.Resolve(root);
        var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
        var protectedRoot = Path.Combine(root, "protected");
        var environment = await EnvironmentWorkspace.LoadAsync(documents, protectedRoot, CancellationToken.None);
        environment.Set("V8_CI_IMAGE", EnvValueKind.Value, "unchanged:tag");
        var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
        foreach (var key in new[] { "dockerContext", "mode", "buildMethod", "profile", "seed" })
            settings.Set(key, input[key]!.GetValue<string>());
        settings.Set("envVariable", "V8_CI_IMAGE");
        foreach (var group in new[] { "components", "distributions", "script" })
            foreach (var pair in input[group]!.AsObject()) settings.Set(group + "." + pair.Key, pair.Value!.GetValue<string>());
        var colon = target.LastIndexOf(':');
        Assert.True(colon > target.LastIndexOf('/'));
        settings.Set("registry", ""); settings.Set("repository", target[..colon]); settings.Set("tag", target[(colon + 1)..]);
        settings.Set("applyAfterBuild", false);
        using var registry = new OperationRegistry(Path.Combine(root, "operations"));
        using var model = new DockerViewModel(documents, environment, settings, registry, docker, buildEnvironmentRoot: Path.Combine(root, "build-protected"));
        model.Reference = target; // Confirm the new recipe target explicitly, as the GUI setup action does.
        using var log = new StreamWriter(logPath) { AutoFlush = true };
        model.Log.CollectionChanged += (_, args) => { if (args.NewItems is not null) foreach (var line in args.NewItems.OfType<RunLogLine>()) log.WriteLine($"{line.Timestamp:O} {line.Source} {line.Text}"); };
        async Task<bool> Save(CancellationToken ct)
        {
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            return (await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), ct)).Success;
        }
        model.ResolveBeforeOperation = Save; model.SaveAfterSuccess = Save;
        using var deadline = new CancellationTokenSource(TimeSpan.FromHours(2));
        var watch = Stopwatch.StartNew(); var succeeded = false; string? runtimeCheck = null;
        try
        {
            Assert.True(await Save(deadline.Token));
            Assert.True(model.CanBuild);
            Assert.True(await model.BuildAsync(deadline.Token), model.Error);
            Assert.True(model.ImageReady); Assert.True(model.EnvironmentApplied, model.Status);
            Assert.Equal(target, environment.ReadValue("V8_CI_IMAGE"));
            var image = Assert.IsType<DockerImage>(model.SelectedImage);
            Assert.Equal(target, image.Reference); Assert.Equal(context, image.Context);
            Assert.Empty(registry.Active); Assert.Empty(model.PreparedContexts);
            settings.Set("imageReference", target); Assert.True(await Save(deadline.Token));
            var reopened = await DocumentSet.LoadAsync(project, deadline.Token);
            var reopenedEnvironment = await EnvironmentWorkspace.LoadAsync(reopened, protectedRoot, deadline.Token);
            var reopenedSettings = await ImageSettings.LoadAsync(reopened, deadline.Token);
            using var reopenedModel = new DockerViewModel(reopened, reopenedEnvironment, reopenedSettings, registry, docker);
            await reopenedModel.RefreshAsync(deadline.Token);
            Assert.Null(reopenedModel.Error); Assert.Contains(image, reopenedModel.Images);
            Assert.Null(reopenedModel.SelectedImage); // Browsing candidates is independent of the current CI image.
            Assert.True(reopenedModel.ImageReady);
            Assert.Equal(target, reopenedModel.Reference); Assert.Equal(target, reopenedModel.CurrentReference);
            Assert.Equal(target, reopenedEnvironment.ReadValue("V8_CI_IMAGE"));
            var hostEnvironment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
            var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Plan, docker, [], root, hostEnvironment, [], []);
            var runtime = new DockerRuntime(docker);
            var identity = await runtime.InspectAsync(owner, context, target, deadline.Token);
            Assert.Equal(image.Id, identity.ImageId); Assert.True(await runtime.IsCurrentAsync(owner, identity, deadline.Token));
            var version = input["components"]!["onecVersion"]!.GetValue<string>();
            var edtVersion = input["components"]!["edtVersion"]!.GetValue<string>();
            var check = "set -eu; test -S /tmp/.X11-unix/X99; grep -Fx 'DisableUnsafeActionProtection=.*' /opt/1cv8/conf/conf.cfg; " +
                "test -x /opt/1cv8/x86_64/" + version + "/1cv8; grep -Fx 'product.version=" + edtVersion + "' /opt/1C/1CE/components/1cedt/configuration/config.ini; " +
                "test \"$(stat -c '%a:%u:%g' /opt/onec-ci/base-ib/" + seedFile + ")\" = '600:999:999'; sha256sum /opt/onec-ci/base-ib/" + seedFile + "; v8-ci --version; v8-ci --help >/dev/null; v8-runner --version; test -s /usr/share/fonts/truetype/msttcorefonts/Arial.ttf; test -s /usr/share/fonts/truetype/msttcorefonts/Times_New_Roman.ttf; test -s /usr/share/fonts/truetype/msttcorefonts/Courier_New.ttf; scrot -z /tmp/runtime-proof.png; test -s /tmp/runtime-proof.png";
            var start = new ProcessStartInfo(docker) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "--context", context, "run", "--rm", "--network", "none", image.Id, "bash", "-c", check }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token); var error = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            runtimeCheck = await output + await error;
            Assert.True(process.ExitCode == 0, runtimeCheck);
            Assert.Contains(seedHash.ToLowerInvariant(), runtimeCheck.ToLowerInvariant());
            Assert.Equal(seedHash, await HashAsync(seed, deadline.Token));
            Assert.Equal(originalSettings, await File.ReadAllBytesAsync(source, deadline.Token));
            succeeded = true;
        }
        finally
        {
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { Succeeded = succeeded, Target = target, Context = context,
                Image = model.SelectedImage, SeedSha256 = seedHash, RuntimeCheck = runtimeCheck, Error = model.Error,
                DurationSeconds = watch.Elapsed.TotalSeconds, Operations = registry.Records, PrivateProject = root, LogPath = logPath }, new JsonSerializerOptions { WriteIndented = true }));
            if (registry.Active.Count == 0) await BuildContext.ClearPreparedAsync(root, registry.GetLockedPaths(), CancellationToken.None);
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }
}
