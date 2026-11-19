using System.IO;
using System.Reflection;
using System.Diagnostics;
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
public sealed class XmlProjectAcceptanceTests
{
    [Fact]
    public async Task BuildConfiguredXmlProjectThroughGuiOperation()
    {
        var root = Environment.GetEnvironmentVariable("V8CI_XML_ACCEPTANCE_PROJECT");
        if (root is null) return;
        root = Path.GetFullPath(root);
        var reports = Environment.GetEnvironmentVariable("V8CI_XML_ACCEPTANCE_REPORTS")!;
        var profile = Environment.GetEnvironmentVariable("V8CI_XML_ACCEPTANCE_PROFILE") ?? "file";
        var method = Environment.GetEnvironmentVariable("V8CI_XML_ACCEPTANCE_METHOD") ?? "components";
        Assert.Contains(profile, new[] { "file", "server" });
        Assert.Contains(method, new[] { "components", "generated" });
        Assert.False(method == "generated" && profile == "server", "Generated acceptance uses the file seed; server builds require a ready DT.");
        Directory.CreateDirectory(reports);
        using var deadline = new CancellationTokenSource(TimeSpan.FromHours(3));
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), deadline.Token);
        Assert.False(RunnerSourceRequirements.Read(documents).RequiresEdt);
        var sourceSeed = Path.Combine(root, "build/seed-xml/1Cv8.1CD");
        var sourceHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(sourceSeed, deadline.Token)));
        var environment = await EnvironmentWorkspace.LoadAsync(documents, null, deadline.Token);
        await environment.UsePlainFileAsync(Path.Combine(root, ".env"), deadline.Token);
        environment.AcceptPlaintextPaths([Path.Combine(root, ".env")]);
        var settings = await ImageSettings.LoadAsync(documents, deadline.Token);
        settings.Set("mode", method); settings.Set("buildMethod", method);
        settings.Set("profile", profile); settings.Set("seed", profile);
        settings.Set("envVariable", profile == "file" ? "CI_IMAGE_FILE" : "CI_IMAGE_SERVER");
        var tag = "8.5.1.1522_xml" + (profile == "server" ? "_dt" : "") + (method == "generated" ? "_generated" : "");
        settings.Set("tag", tag);
        settings.Set("imageReference", "registry.gitflic.ru/project/rt-vt/onec-images/otus-jenkinsexample-xml-ci:" + tag);
        if (method == "generated")
        {
            settings.Set("onecVersion", "8.5.1.1522"); settings.Set("runnerVersion", "0.11.2");
            settings.Set("distributions.platform", Environment.GetEnvironmentVariable("V8CI_XML_PLATFORM_DISTRIBUTION")!);
            settings.Set("distributions.runner", Path.Combine(root, "build/tools/v8-runner"));
            settings.Set("distributions.seed", Path.Combine(root, "build/seed-xml/1Cv8.1CD"));
        }
        var buildRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci-gui", "build-environments");
        var buildEnvironment = await EnvironmentWorkspace.LoadAsync(documents, buildRoot, deadline.Token, useProjectPlainFile: false);
        buildEnvironment.Set("ServerUser1C", EnvValueKind.Value, "Администратор");
        buildEnvironment.Set("ServerPassword1C", EnvValueKind.Empty, "");
        using var registry = new OperationRegistry();
        using var model = new DockerViewModel(documents, environment, settings, registry);
        using var log = new StreamWriter(Path.Combine(reports, "gui-build-" + method + "-" + profile + ".log")) { AutoFlush = true };
        model.Log.CollectionChanged += (_, args) => { if (args.NewItems is not null) foreach (var line in args.NewItems.OfType<RunLogLine>()) log.WriteLine(line.Text); };
        async Task<bool> Save(CancellationToken ct)
        {
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            var saved = await new SaveCoordinator(Path.Combine(root, "build/acceptance-backups")).SaveAsync(documents, registry.GetLockedPaths(), ct);
            Assert.True(saved.Success, string.Join("\n", saved.Diagnostics));
            return saved.Success;
        }
        model.ResolveBeforeOperation = Save; model.SaveAfterSuccess = Save;
        model.ConfirmImageApplication = _ => Task.FromResult(true);
        model.Reference = model.BuildReference;
        if (method == "generated")
        {
            await model.GenerateAsync(deadline.Token); Assert.Null(model.Error);
            Assert.DoesNotContain("/opt/1C/1CE", model.DockerfilePreview);
        }
        Assert.True(await Save(deadline.Token));
        Assert.True(await model.BuildAsync(deadline.Token), model.Status + "\n" + model.Error);
        Assert.True(model.ImageReady); Assert.True(model.EnvironmentApplied);
        Assert.DoesNotContain(registry.Active, operation => operation.Project.Id == documents.Project.Id);
        Assert.Equal(sourceHash, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(sourceSeed, deadline.Token))));
        var image = Assert.IsType<DockerImage>(model.SelectedImage);
        var script = "set -eu; test ! -d /opt/1C/1CE; ! command -v 1cedt; test -S /tmp/.X11-unix/X99; " +
            "test -x /opt/1cv8/x86_64/8.5.1.1522/1cv8; v8-ci --version; v8-runner --version; " +
            "fc-match Arial; scrot -z /tmp/xml-runtime.png; test -s /tmp/xml-runtime.png; sha256sum /opt/onec-ci/base-ib/" + (profile == "server" ? "base.dt" : "1Cv8.1CD");
        var start = new ProcessStartInfo("docker") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "--context", "desktop-linux", "run", "--rm", "--network", "none", image.Id, "bash", "-c", script }) start.ArgumentList.Add(argument);
        using var runtime = Process.Start(start)!;
        var output = runtime.StandardOutput.ReadToEndAsync(deadline.Token); var errors = runtime.StandardError.ReadToEndAsync(deadline.Token);
        await runtime.WaitForExitAsync(deadline.Token);
        var proof = await output + await errors; log.WriteLine(proof);
        Assert.True(runtime.ExitCode == 0, proof);
        var version = typeof(V8Ci.Gui.Shell.ShellViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Contains($"v8-ci {version}", proof);
        if (profile == "file") Assert.Contains(sourceHash.ToLowerInvariant(), proof.ToLowerInvariant());
        await File.WriteAllTextAsync(Path.Combine(reports, "gui-build-" + method + "-" + profile + ".json"),
            JsonSerializer.Serialize(new { model.SelectedImage, model.Status, SourceSha256 = sourceHash, RuntimeProof = proof, Operations = registry.Records.Where(operation => operation.Project.Id == documents.Project.Id) }, new JsonSerializerOptions { WriteIndented = true }), deadline.Token);
    }
    [Fact]
    public async Task ValidateLocalProfilesWithGuiEnvironment()
    {
        var root = Environment.GetEnvironmentVariable("V8CI_XML_LOCAL_ACCEPTANCE_PROJECT");
        if (root is null) return;
        var cli = Path.GetFullPath(Environment.GetEnvironmentVariable("V8CI_XML_LOCAL_ACCEPTANCE_CLI")!);
        var reports = Path.Combine(root, "build/local-acceptance");
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
        var environment = await EnvironmentWorkspace.LoadAsync(documents, null, CancellationToken.None);
        await environment.UsePlainFileAsync(Path.Combine(root, ".env"), CancellationToken.None);
        environment.AcceptPlaintextPaths([Path.Combine(root, ".env")]);
        var inherited = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
        var snapshot = await environment.CreateSnapshotAsync(inherited);
        foreach (var profile in new[] { "local-file", "local-server" })
        {
            Assert.Equal("local", documents.ReadYamlScalar(documents.ConfigurationPath, ["profiles", profile, "executor", "type"]));
            var start = new ProcessStartInfo(cli) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment.Clear();
            foreach (var pair in snapshot) start.Environment[pair.Key] = pair.Value;
            foreach (var arg in new[] { "--policy", Path.Combine(root, ".v8-ci/local/host-policy.yaml"), "validate", "--profile", profile, "--pipeline", "ci" }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            var proof = await output + await errors;
            await File.WriteAllTextAsync(Path.Combine(reports, "gui-local-" + profile + ".log"), proof);
            Assert.True(process.ExitCode == 0, proof);
        }
        foreach (var profile in new[] { "file", "server" })
            Assert.Equal("docker", documents.ReadYamlScalar(documents.ConfigurationPath, ["profiles", profile, "executor", "type"]));
    }

}
