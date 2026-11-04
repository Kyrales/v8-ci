using System.IO;
using System.Formats.Tar;
using System.IO.Compression;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace V8Ci.Gui.Tests;

public sealed class DockerRecipeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedRecipeUsesAstraForNewAndSavedUbuntuSettings(bool legacy)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-astra-settings-").FullName;
        try
        {
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("repository", "project-ci"); settings.Set("tag", "8.5.1.1522_2026.1.2_dt");
            if (legacy) settings.Set("baseImage", "ubuntu:22.04");
            var form = new DockerBuildForm(settings, () => true, value => value, () => { });
            var snapshot = form.Snapshot("desktop-linux", "generated");
            var files = new RecipeBuilder().Generate(documents.Project, snapshot);
            Assert.StartsWith("FROM registry.astralinux.ru/library/astra/ubi18@sha256:", files[".v8-ci/docker/Dockerfile"]);
            Assert.Contains("CI_IMAGE=project-ci:8.5.1.1522_2026.1.2_dt\n", files[".v8-ci/docker/build.env"]);
            Assert.DoesNotContain("ubuntu", files[".v8-ci/docker/Dockerfile"]);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [Trait("Category", "Workstation")]
    [InlineData("file", "1Cv8.1CD")]
    [InlineData("server", "base.dt")]
    public async Task GeneratedDockerignoreAllowsRequiredBuildFiles(string seedMode, string seedFile)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-context-contract-").FullName;
        try
        {
            var context = Path.Combine(root, "context"); Directory.CreateDirectory(context);
            var recipe = new RecipeBuilder().Generate(ProjectCatalog.Resolve(root), new DockerBuildSettings { Repository = "fixture", RunnerVersion = "0.11.2", SeedMode = seedMode });
            const string prefix = ".v8-ci/docker/";
            foreach (var pair in recipe.Where(pair => pair.Key.StartsWith(prefix) && pair.Key != prefix + "Dockerfile"))
            {
                var path = Path.Combine(context, pair.Key[prefix.Length..]); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, pair.Value);
            }
            Directory.CreateDirectory(Path.Combine(context, "inputs"));
            foreach (var input in new[] { "platform.run", "edt.tar.gz", "v8-runner", seedFile })
                await File.WriteAllTextAsync(Path.Combine(context, "inputs", input), "fixture");
            await File.WriteAllTextAsync(Path.Combine(context, ".env"), "secret-canary");
            await CiImageRuntime.StageAsync(context, CancellationToken.None);
            var copies = recipe[prefix + "Dockerfile"].Split('\n').Where(line => line.StartsWith("COPY ", StringComparison.Ordinal) && !line.StartsWith("COPY --from=", StringComparison.Ordinal));
            await File.WriteAllTextAsync(Path.Combine(context, "Dockerfile"), "FROM scratch\n" + string.Join('\n', copies) + "\nCOPY inputs /inputs\nCOPY . /context\n");
            var docker = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE") ?? throw new InvalidOperationException("Set Docker acceptance executable.");
            var dockerContext = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_CONTEXT") ?? throw new InvalidOperationException("Set Docker context.");
            using var process = new System.Diagnostics.Process { StartInfo = new(docker) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
            var outputPath = Path.Combine(root, "export");
            foreach (var argument in new[] { "--context", dockerContext, "build", "--network", "none", "--output", "type=local,dest=" + outputPath, context }) process.StartInfo.ArgumentList.Add(argument);
            Assert.True(process.Start()); var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } throw; }
            Assert.True(process.ExitCode == 0, await output + await error);
            Assert.True(File.Exists(Path.Combine(outputPath, "tmp", "prune-edt-natives.sh")));
            Assert.All(new[] { "platform.run", "edt.tar.gz", "v8-runner", seedFile }, name => Assert.True(File.Exists(Path.Combine(outputPath, "inputs", name))));
            Assert.False(File.Exists(Path.Combine(outputPath, "context", ".env")));
            Assert.False(File.Exists(Path.Combine(outputPath, "context", "build.env")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("8.3.27.1859", "8.3.27")]
    [InlineData("8.5.1.1522", "8.5.1")]
    public void GeneratedRecipeUsesSelectedPlatformVersionAndNativeBranch(string version, string branch)
    {
        var settings = new DockerBuildSettings { OnecVersion = version, RunnerVersion = "0.11.2", Repository = "project-ci" };
        var files = new RecipeBuilder().Generate(new ProjectIdentity("fixture", Path.GetTempPath()), settings);
        var installer = files[".v8-ci/docker/scripts/install.sh"];
        Assert.Contains($"/opt/1cv8/x86_64/{version}/1cv8", installer);
        Assert.Contains($"bash /tmp/prune-edt-natives.sh \"$(dirname \"$edt\")/plugins\" {branch}\n", installer);
        Assert.DoesNotContain("{{", installer);
        Assert.Contains($"ONEC_VERSION={version}\n", files[".v8-ci/docker/build.env"]);
    }

    [Theory]
    [InlineData("8.3.27.1859;touch marker")]
    [InlineData("$(touch marker)")]
    [InlineData("8.3.27")]
    public void GeneratedRecipeRejectsUnsafeOrIncompletePlatformVersion(string version)
    {
        var settings = new DockerBuildSettings { OnecVersion = version, RunnerVersion = "0.11.2", Repository = "project-ci" };
        Assert.Throws<InvalidOperationException>(() => new RecipeBuilder().Generate(new ProjectIdentity("fixture", Path.GetTempPath()), settings));
    }

    [Fact]
    [Trait("Category","Workstation")]
    public async Task GeneratedEdtCleanupKeepsSelectedPlatformAndUnrelatedPlugins()
    {
        var root=Directory.CreateTempSubdirectory("v8-ci-edt-native-cleanup-").FullName;
        try
        {
            var generated=new RecipeBuilder().Generate(ProjectCatalog.Resolve(root),new DockerBuildSettings {Repository="fixture",RunnerVersion="0.11.2"});
            await File.WriteAllTextAsync(Path.Combine(root,"cleanup.sh"),generated[".v8-ci/docker/scripts/prune-edt-natives.sh"]);
            var docker=Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE")??throw new InvalidOperationException("Set Docker acceptance executable.");
            var context=Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_CONTEXT")??throw new InvalidOperationException("Set Docker context.");
            using var process=new System.Diagnostics.Process {StartInfo=new(docker){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true}};
            foreach(var argument in new[]{"--context",context,"run","--rm","--network","none","--entrypoint","/bin/bash","--mount","type=bind,source="+root+",target=/probe,readonly",DockerBuildSettings.DefaultBaseImage,"-c",
                "set -euo pipefail; mkdir -p /tmp/plugins/{com._1c.g5.v8.dt.natives.library.v8.3.27.linux_fixture,com._1c.g5.v8.dt.natives.library.v8.5.1.linux_fixture,unrelated}; printf keep >/tmp/plugins/unrelated/payload; bash /probe/cleanup.sh /tmp/plugins 8.5.1; test ! -e /tmp/plugins/com._1c.g5.v8.dt.natives.library.v8.3.27.linux_fixture; test -d /tmp/plugins/com._1c.g5.v8.dt.natives.library.v8.5.1.linux_fixture; test \"$(cat /tmp/plugins/unrelated/payload)\" = keep; test \"$(find /tmp/plugins -mindepth 1 -maxdepth 1 | wc -l)\" -eq 2"})process.StartInfo.ArgumentList.Add(argument);
            Assert.True(process.Start());var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));await process.WaitForExitAsync(deadline.Token);
            Assert.True(process.ExitCode==0,await output+await error);
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealGeneratedRecipeBuildUsesLocalLicensedDistributions()
    {
        string Required(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("Set " + name + ".");
        var executable = Required("V8CI_GUI_DOCKER_ACCEPTANCE"); var context = Required("V8CI_GUI_DOCKER_CONTEXT"); var report = Required("V8CI_GUI_GENERATED_REPORT");
        var inputs = new Dictionary<string, string> { ["platform"] = Required("V8CI_GUI_PLATFORM_DISTRIBUTION"), ["edt"] = Required("V8CI_GUI_EDT_DISTRIBUTION"),
            ["runner"] = Required("V8CI_GUI_LINUX_RUNNER"), ["seed"] = Required("V8CI_GUI_SEED_DT") };
        var original = inputs.Values.ToDictionary(path => path, path => (Length: new FileInfo(path).Length, Modified: File.GetLastWriteTimeUtc(path)));
        var root = Directory.CreateTempSubdirectory("v8-ci-generated-acceptance-").FullName;
        using var registry = new OperationRegistry(Path.Combine(root, "operations"));
        var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
        var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
        var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
        var tag = "generated-" + Guid.NewGuid().ToString("N");
        settings.Set("mode", "generated"); settings.Set("dockerContext", context); settings.Set("repository", "v8-ci-gui-acceptance"); settings.Set("tag", tag);
        settings.Set("baseImage", DockerBuildSettings.DefaultBaseImage); settings.Set("onecVersion", "8.5.1.1522"); settings.Set("edtVersion", "2026.1.2"); settings.Set("runnerVersion", "0.11.2"); settings.Set("seed", "server");
        foreach (var input in inputs) settings.Set("distributions." + input.Key, input.Value);
        using var model = new DockerViewModel(documents, environment, settings, registry, executable);
        await File.WriteAllTextAsync(report + ".live.log", "Workspace: " + root + "\n");
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.Status)) File.AppendAllText(report + ".live.log", model.Status + "\n"); };
        model.Log.CollectionChanged += (_, args) => { if (args.NewItems is not null) foreach (var line in args.NewItems.OfType<RunLogLine>()) File.AppendAllText(report + ".live.log", line.Text + "\n"); };
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        await model.GenerateAsync(deadline.Token); Assert.Null(model.Error);
        foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
        Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), deadline.Token)).Success);
        var succeeded = await model.BuildAsync(deadline.Token);
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, root, inputs, succeeded, model.Status, model.Error,
            model.PreparedContextPath, image = model.SelectedImage, records = registry.Records, output = model.Log,
            limits = "Actual generated Astra UBI18 recipe from existing local licensed platform ZIP and offline EDT archive; runner and DT copied from installed immutable legal CI image. Source files unchanged; acceptance image/workspace retained. No push/prune, no Otus configuration update or CI execution." }, new JsonSerializerOptions { WriteIndented = true }));
        Assert.True(succeeded, string.Join('\n', model.Log.TakeLast(32).Select(line => line.Text)) + "\n" + model.Error);
        Assert.True(model.ImageReady); Assert.False(model.EnvironmentApplied); Assert.Equal(OperationState.Succeeded, Assert.Single(registry.Records).State);
        using(var smoke=new System.Diagnostics.Process {StartInfo=new(executable){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true}})
        {
            foreach(var argument in new[]{"--context",context,"run","--rm","--network","none","--entrypoint","/bin/bash",model.SelectedImage!.Id,"-lc",
                "set -euo pipefail; plugins=/opt/1C/1CE/components/1cedt/plugins; test -z \"$(find \"$plugins\" -maxdepth 1 -name 'com._1c.g5.v8.dt.natives.library.v8.3.*' -print -quit)\"; test -n \"$(find \"$plugins\" -maxdepth 1 -name 'com._1c.g5.v8.dt.natives.library.v8.5.1.*' -print -quit)\"; /usr/local/bin/v8-runner --version; /opt/1C/1CE/components/1cedt/jre/bin/java -version; dependencies=$(ldd /opt/1cv8/x86_64/8.5.1.1522/1cv8); ! grep -q 'not found' <<<\"$dependencies\"; du -sh /opt/1C/1CE /opt/1cv8"})smoke.StartInfo.ArgumentList.Add(argument);
            Assert.True(smoke.Start());var output=smoke.StandardOutput.ReadToEndAsync();var error=smoke.StandardError.ReadToEndAsync();
            await smoke.WaitForExitAsync(deadline.Token);var diagnostics=await output+await error;
            await File.WriteAllTextAsync(report+".runtime.log",diagnostics);
            Assert.True(smoke.ExitCode==0,diagnostics);
        }
        Assert.False(File.Exists(documents.ConfigurationPath));
        foreach (var input in original) { Assert.Equal(input.Value.Length, new FileInfo(input.Key).Length); Assert.Equal(input.Value.Modified, File.GetLastWriteTimeUtc(input.Key)); }
    }
    [Theory]
    [InlineData("setup-full-8.5.1.1522-x86_64.run", true)]
    [InlineData("setup.exe", false)]
    [InlineData("../setup.run", false)]
    public async Task PlatformZipCopiesOnlyOneSafeLinuxInstaller(string entryName, bool valid)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-platform-zip-").FullName;
        try
        {
            var platform = Path.Combine(root, "platform.zip");
            using (var zip = ZipFile.Open(platform, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(zip.CreateEntry(entryName).Open())) writer.Write("linux-installer");
                using (var writer = new StreamWriter(zip.CreateEntry("licenses/activation.lic").Open())) writer.Write("license-canary");
                using (var writer = new StreamWriter(zip.CreateEntry(".env").Open())) writer.Write("PASSWORD=private-canary");
            }
            var original = await File.ReadAllBytesAsync(platform);
            var edt = Path.Combine(root, "edt.tar.gz"); WriteArchive(edt, "1ce-installer-cli");
            var runner = Path.Combine(root, "v8-runner"); await File.WriteAllTextAsync(runner, "runner");
            var seed = Path.Combine(root, "base.dt"); await File.WriteAllTextAsync(seed, "seed");
            var settings = new DockerBuildSettings { PlatformDistribution = platform, EdtDistribution = edt, RunnerDistribution = runner, SeedPath = seed, SeedMode = "server" };
            if (!valid) await Assert.ThrowsAsync<InvalidOperationException>(() => BuildContext.PrepareAsync(ProjectCatalog.Resolve(root), settings, CancellationToken.None));
            else
            {
                var prepared = await BuildContext.PrepareAsync(ProjectCatalog.Resolve(root), settings, CancellationToken.None);
                Assert.Equal("linux-installer", await File.ReadAllTextAsync(Path.Combine(prepared, "inputs", "platform.run")));
                Assert.DoesNotContain(Directory.GetFiles(prepared, "*", SearchOption.AllDirectories), path => path.EndsWith(".zip") || path.EndsWith(".lic") || Path.GetFileName(path) == ".env");
                Assert.Equal(original, await File.ReadAllBytesAsync(platform));
            }
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [Trait("Category", "Workstation")]
    [InlineData("registry.astralinux.ru/library/astra/ubi18@sha256:b62fb94cf64384778d8c0c0da04a06a30f4ad0abbe18de969caf102e34faf065", "libwebkit2gtk-4.0-37", "libglib2.0-0")]
    public async Task GeneratedPackageMatrixInstallsOnRealBase(string baseImage, string webkit, string glib)
    {
        var executable = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_ACCEPTANCE.");
        var context = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_CONTEXT") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_CONTEXT.");
        var root = Directory.CreateTempSubdirectory("v8-ci-package-matrix-").FullName;
        OperationRegistry? operations = null;
        try
        {
            var project = ProjectCatalog.Resolve(root); var recipe = new RecipeBuilder().Generate(project, new DockerBuildSettings { Repository = "fixture", RunnerVersion = "0.11.2", BaseImage = baseImage });
            var generated = recipe[".v8-ci/docker/Dockerfile"];
            var dockerfile = generated[..generated.IndexOf("COPY scripts/install.sh", StringComparison.Ordinal)] +
                "\nRUN . /etc/os-release && test \"$ID\" = astra && locale -a | grep -qi ru_RU.utf8 && xvfb-run -a scrot -z /tmp/screenshot.png && test -s /tmp/screenshot.png\n" +
                "RUN dpkg-query -W -f='${Status}\\n' " + webkit + " " + glib + " | grep -Fx 'install ok installed'\n";
            var prepared = await BuildContext.PrepareExistingAsync(project, new DockerBuildSettings { Method = "dockerfile" },
                new Dictionary<string, string> { ["Dockerfile"] = dockerfile }, CancellationToken.None);
            var reference = "v8-ci-gui-acceptance:packages-" + Guid.NewGuid().ToString("N");
            var inherited = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
            var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Plan, executable, [], root, inherited, [], []);
            using var registry = new OperationRegistry(Path.Combine(root, "operations")); operations = registry; using var operation = new DockerOperation(executable, registry);
            var reportPrefix = Environment.GetEnvironmentVariable("V8CI_GUI_PACKAGES_REPORT");
            var liveLog = reportPrefix is null ? null : reportPrefix + "-astra.live.log";
            if (liveLog is not null) await File.WriteAllTextAsync(liveLog, "");
            var output = new List<CliOutput>(); operation.Output += line => { output.Add(line); if (liveLog is not null) File.AppendAllText(liveLog, line.Text + "\n"); };
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
            var result = await operation.BuildAsync(owner, context, new(reference, prepared, Path.Combine(prepared, "Dockerfile")), deadline.Token);
            if (Environment.GetEnvironmentVariable("V8CI_GUI_PACKAGES_REPORT") is { } report)
                await File.WriteAllTextAsync(report + "-astra.json", JsonSerializer.Serialize(new { root, prepared, baseImage, dockerfile, result, output,
                    limits = "Actual base/package installation and iid/tag/context verification only; local licensed distribution installation and full CI compatibility not proven. Acceptance image retained; no push/prune." }, new JsonSerializerOptions { WriteIndented = true }));
            Assert.True(result.Succeeded, string.Join('\n', output.TakeLast(32).Select(line => line.Text)));
            Assert.NotNull(result.Image);
        }
        finally { if (operations?.Active.Count is null or 0) Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(true, "draft")]
    [InlineData(false, "draft")]
    [InlineData(true, "workspace")]
    [InlineData(false, "workspace")]
    [InlineData(true, "disk")]
    [InlineData(false, "disk")]
    public async Task ImageSuccessDoesNotApplyAfterWorkspaceDraftOrDiskChanges(bool build, string change)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-image-changed-").FullName;
        try
        {
            var config = Path.Combine(root, "v8ci.yaml");
            await File.WriteAllTextAsync(config, "version: 2\nexecutor: {type: docker, image: '${CI_IMAGE}'}\ninfobase: {type: file}\npipelines: {ci: [v8.prepare]}\n");
            var project = ProjectCatalog.Resolve(root); var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            environment.Set("CI_IMAGE", EnvValueKind.Value, "previous:tag");
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            var reference = "project-ci:next"; var id = "sha256:" + new string('a', 64);
            settings.Set("mode", build ? "dockerfile" : "ready"); settings.Set("dockerContext", "desktop-linux"); settings.Set("repository", "project-ci"); settings.Set("tag", "next");
            settings.Set("imageReference", reference); settings.Set("applyAfterBuild", true); settings.Set("applyAfterPull", true);
            var dockerfile = Path.Combine(root, "Dockerfile"); await File.WriteAllTextAsync(dockerfile, "FROM fixture\n"); settings.Set("dockerfilePath", dockerfile);
            var state = Path.Combine(root, "state.json"); var marker = Path.Combine(root, "started"); var resume = Path.Combine(root, "resume");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id,
                buildWait = marker, buildContinue = resume, pullWait = marker, pullContinue = resume, images = new[] { new { reference, id, size = 123L } } }));
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, executable, inheritedEnvironment: () => new Dictionary<string, string>(),
                probeEnvironment: new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            model.Reference = reference; // Explicitly confirm the intended new target before starting an operation.
            if (build) await model.LoadExistingRecipeAsync(CancellationToken.None);
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), CancellationToken.None)).Success);
            var originalEnv = await File.ReadAllBytesAsync(environment.ProtectedPath);
            var saves = 0; model.SaveAfterSuccess = _ => { saves++; return Task.FromResult(false); };
            var externalChanged = false;
            registry.Changed += () =>
            {
                if (change == "disk" && !externalChanged && registry.Records.Any(record => record.State == OperationState.Succeeded))
                { externalChanged = true; File.AppendAllText(config, "# changed outside GUI\n"); }
            };
            var task = build ? model.BuildAsync(CancellationToken.None) : model.PullAsync(CancellationToken.None);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (!File.Exists(marker)) { if (task.IsCompleted) Assert.True(await task, model.Error); await Task.Delay(10, deadline.Token); }
                var currentEnvironment = environment;
                if (change == "draft") environment.Set("CI_IMAGE", EnvValueKind.Value, "current:edit");
                if (change == "workspace")
                {
                    var next = await DocumentSet.LoadAsync(project, CancellationToken.None);
                    currentEnvironment = await EnvironmentWorkspace.LoadAsync(next, Path.Combine(root, "protected"), CancellationToken.None);
                    currentEnvironment.Set("CI_IMAGE", EnvValueKind.Value, "current:edit");
                    model.SetWorkspace(next, currentEnvironment, await ImageSettings.LoadAsync(next, CancellationToken.None));
                }
                await File.WriteAllTextAsync(resume, "resume");
                Assert.True(await task.WaitAsync(TimeSpan.FromSeconds(15)), model.Error);
                Assert.True(model.ImageReady); Assert.False(model.EnvironmentApplied); Assert.Equal(0, saves);
                Assert.Equal(change == "disk" ? "previous:tag" : "current:edit", currentEnvironment.ReadValue("CI_IMAGE"));
                Assert.Equal(originalEnv, await File.ReadAllBytesAsync(environment.ProtectedPath));
                Assert.Equal(change == "disk", externalChanged);
            }
            finally { await model.CancelAsync(); await task.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task ContextCleanupRejectsJunctionBeforeDeletingAnyFiles()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-context-link-").FullName;
        string? junction = null;
        try
        {
            var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
            var source = Path.Combine(outside, "seed.dt"); await File.WriteAllTextAsync(source, "untouched");
            var prepared = await BuildContext.PrepareExistingAsync(ProjectCatalog.Resolve(root), new DockerBuildSettings { Method = "dockerfile" },
                new Dictionary<string, string> { ["Dockerfile"] = "FROM fixture\n" }, CancellationToken.None);
            junction = Path.Combine(prepared, "linked");
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
                { ArgumentList = { "/c", "mklink", "/J", junction, outside }, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true })!;
            var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(); Assert.True(process.ExitCode == 0, await output + await error);
            await Assert.ThrowsAsync<IOException>(() => BuildContext.ClearPreparedAsync(prepared, new HashSet<string>(), CancellationToken.None));
            Assert.Equal("untouched", await File.ReadAllTextAsync(source)); Assert.True(File.Exists(Path.Combine(prepared, "Dockerfile")));
            Assert.True(File.Exists(Path.Combine(prepared, ".gitignore")));
        }
        finally { if (junction is not null && Directory.Exists(junction)) Directory.Delete(junction); Directory.Delete(root, true); }
    }
    [Fact]
    public async Task ContextCleanupPreservesInputsAndRejectsReservedOrForeignPaths()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-context-clean-").FullName;
        try
        {
            var source = Path.Combine(root, "source.conf"); await File.WriteAllTextAsync(source, "source stays");
            var settings = new DockerBuildSettings { Method = "dockerfile", ContextInputs = [new(source, "nested/source.conf")] };
            var prepared = await BuildContext.PrepareExistingAsync(ProjectCatalog.Resolve(root), settings, new Dictionary<string, string> { ["Dockerfile"] = "FROM fixture\n" }, CancellationToken.None);
            await Assert.ThrowsAsync<IOException>(() => BuildContext.ClearPreparedAsync(prepared, new HashSet<string> { Path.Combine(prepared, "nested", "source.conf") }, CancellationToken.None));
            Assert.True(Directory.Exists(prepared));
            await Assert.ThrowsAsync<IOException>(() => BuildContext.ClearPreparedAsync(root, new HashSet<string>(), CancellationToken.None));
            await BuildContext.ClearPreparedAsync(prepared, new HashSet<string>(), CancellationToken.None);
            Assert.False(Directory.Exists(prepared)); Assert.Equal("source stays", await File.ReadAllTextAsync(source));
            Assert.True(Directory.Exists(Path.GetDirectoryName(prepared)));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedContextUsesProjectDefaultOrExplicitDirectory(bool custom)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-context-path-").FullName;
        try
        {
            var settings = new DockerBuildSettings { Method = "dockerfile", ContextDirectory = custom ? "build-contexts" : ".v8-ci/docker/context" };
            var prepared = await BuildContext.PrepareExistingAsync(ProjectCatalog.Resolve(root), settings, new Dictionary<string, string> { ["Dockerfile"] = "FROM fixture\n" }, CancellationToken.None);
            Assert.Equal(Path.GetFullPath(Path.Combine(root, settings.ContextDirectory)), Path.GetDirectoryName(prepared));
            Assert.StartsWith("v8-ci-docker-context-", Path.GetFileName(prepared));
            Assert.Equal("FROM fixture\n", await File.ReadAllTextAsync(Path.Combine(prepared, "Dockerfile")));
            async Task<int> Git(params string[] arguments)
            {
                using var process = new System.Diagnostics.Process { StartInfo = new("git") { WorkingDirectory = root,
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
                foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
                Assert.True(process.Start()); var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync(); await output; await error; return process.ExitCode;
            }
            Assert.Equal(0, await Git("init", "--quiet"));
            Assert.Equal(0, await Git("check-ignore", "--quiet", Path.Combine(prepared, "Dockerfile")));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task CancellingBuildKeepsUnknownOutcomeAndReservationWithoutApplyingImage()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-build-cancel-").FullName;
        try
        {
            var env = Path.Combine(root, ".env"); await File.WriteAllTextAsync(env, "CI_IMAGE=previous:tag\n");
            var contextDirectory = Path.Combine(root, "context"); Directory.CreateDirectory(contextDirectory);
            var dockerfile = Path.Combine(contextDirectory, "Dockerfile"); await File.WriteAllTextAsync(dockerfile, "FROM fixture\n");
            var state = Path.Combine(root, "docker.json"); var marker = Path.Combine(root, "build-started");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine",
                imageId = "sha256:" + new string('a', 64), buildWait = marker }));
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var project = ProjectCatalog.Resolve(root);
            var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Plan, executable, [], root, new Dictionary<string, string>(), [env], []);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new DockerOperation(executable, registry, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            var task = operation.BuildAsync(owner, "desktop-linux", new("project-ci:next", contextDirectory, dockerfile, false, false), CancellationToken.None);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (!File.Exists(marker)) { if (task.IsCompleted) await task; await Task.Delay(10, deadline.Token); }
                Assert.Throws<IOException>(() => File.WriteAllText(dockerfile, "changed"));
                Assert.Throws<IOException>(() => File.WriteAllText(env, "changed"));
                await operation.CancelAsync(); var result = await task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(result.Succeeded); Assert.True(result.Uncertain); Assert.Null(result.Image); Assert.False(operation.IsBusy);
                var record = Assert.Single(registry.Records); Assert.Equal(OperationState.Unknown, record.State); Assert.Null(record.DockerImageId);
                Assert.False(registry.CanUseProject(project)); Assert.Equal("CI_IMAGE=previous:tag\n", await File.ReadAllTextAsync(env));
                Assert.Equal("FROM fixture\n", await File.ReadAllTextAsync(dockerfile));
                registry.Detach(record.Id); Assert.True(registry.CanUseProject(project));
            }
            finally { await operation.CancelAsync(); await task.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [Trait("Category", "Workstation")]
    [InlineData("v8-runner 0.11.2", 0, "2026.1.2", true)]
    [InlineData("v8-runner 0.11.20", 0, "2026.1.2", false)]
    [InlineData("v8-runner 0.11.2", 7, "2026.1.2", false)]
    [InlineData("v8-runner 0.11.2", 0, "2026.1.3", false)]
    public async Task GeneratedRuntimeCheckRequiresMatchingSuccessfulTools(string banner, int runnerExit, string edtVersion, bool success)
    {
        var executable = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_ACCEPTANCE.");
        var context = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_CONTEXT") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_CONTEXT.");
        var baseImage = Environment.GetEnvironmentVariable("V8CI_GUI_BUILD_BASE_IMAGE") ?? throw new InvalidOperationException("Set V8CI_GUI_BUILD_BASE_IMAGE.");
        var root = Directory.CreateTempSubdirectory("v8-ci-runtime-check-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "runner"), "#!/bin/bash\nprintf '%s\\n' '" + banner + "'\nexit " + runnerExit + "\n");
            await File.WriteAllTextAsync(Path.Combine(root, "platform"), "#!/bin/bash\nexit 0\n");
            await File.WriteAllTextAsync(Path.Combine(root, "config.ini"), "product.version=" + edtVersion + "\n");
            var files = new RecipeBuilder().Generate(ProjectCatalog.Resolve(root), new DockerBuildSettings { Repository = "fixture", RunnerVersion = "0.11.2" });
            var lines = files[".v8-ci/docker/Dockerfile"].Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
            var command = lines.Single(line => line.StartsWith("RUN chmod 0755 /usr/local/bin/v8-runner", StringComparison.Ordinal))[4..]
                .Replace("/usr/local/bin/v8-runner", "/tmp/probe/runner", StringComparison.Ordinal)
                .Replace("/opt/1cv8/x86_64/8.5.1.1522/1cv8", "/tmp/probe/platform", StringComparison.Ordinal)
                .Replace("/opt/1C/1CE/components/1cedt/configuration/config.ini", "/tmp/probe/config.ini", StringComparison.Ordinal);
            var shell = lines.FirstOrDefault(line => line.StartsWith("SHELL ", StringComparison.Ordinal));
            var shellArguments = shell is null ? new[] { "/bin/sh", "-c" } : JsonSerializer.Deserialize<string[]>(shell[6..])!;
            using var process = new System.Diagnostics.Process { StartInfo = new(executable) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true } };
            foreach (var argument in new[] { "--context", context, "run", "--rm", "--user", "0", "--mount", "type=bind,source=" + root + ",target=/probe,readonly", "--entrypoint", shellArguments[0], baseImage }
                .Concat(shellArguments.Skip(1)).Append("cp -r /probe /tmp/probe && chmod 0755 /tmp/probe/platform && { " + command + "; }")) process.StartInfo.ArgumentList.Add(argument);
            Assert.True(process.Start()); var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch { if (!process.HasExited) process.Kill(); throw; }
            var diagnostics = await output + await error;
            Assert.True((process.ExitCode == 0) == success, "Unexpected runtime verification outcome (exit " + process.ExitCode + "): " + diagnostics + "\n" + command);
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealExistingRecipeBuildUsesIidAndInstalledCiBase()
    {
        var executable = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_ACCEPTANCE.");
        var context = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_CONTEXT") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_CONTEXT.");
        var baseImage = Environment.GetEnvironmentVariable("V8CI_GUI_BUILD_BASE_IMAGE") ?? throw new InvalidOperationException("Set V8CI_GUI_BUILD_BASE_IMAGE.");
        Assert.Matches(@"\A[a-zA-Z0-9][a-zA-Z0-9._/:-]*\z", baseImage);
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-real-image-build-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        string? prepared = null;
        try
        {
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            var tag = "g12-" + Guid.NewGuid().ToString("N"); var reference = "v8-ci-gui-acceptance:" + tag;
            var dockerfile = Path.Combine(root, "Dockerfile.acceptance");
            await File.WriteAllTextAsync(dockerfile, "FROM " + baseImage + "\nRUN /usr/local/bin/v8-runner --version && test -x /opt/1cv8/current/1cv8 && test -x /opt/1C/1CE/components/1cedt/1cedt\nLABEL v8-ci-gui.acceptance=g12\n");
            settings.Set("mode", "dockerfile"); settings.Set("dockerContext", context); settings.Set("dockerfilePath", dockerfile); settings.Set("repository", "v8-ci-gui-acceptance"); settings.Set("tag", tag);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, executable);
            var inherited = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
            var owner = new OperationSnapshot(Guid.NewGuid(), documents.Project, OperationKind.Plan, executable, [], root, inherited, [], sensitiveValues: []);
            var client = new DockerClient(executable, owner); using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var before = await client.InspectAsync(context, baseImage, deadline.Token);
            await model.LoadExistingRecipeAsync(deadline.Token); Assert.Null(model.Error);
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), deadline.Token)).Success);
            Assert.True(await model.BuildAsync(deadline.Token), string.Join('\n', model.Log.Select(line => line.Text)) + "\n" + model.Error);
            prepared = model.PreparedContextPath;
            var record = Assert.Single(registry.Records); Assert.Equal(OperationState.Succeeded, record.State); Assert.Equal(reference, record.DockerImageReference);
            Assert.NotNull(record.DockerImageId); Assert.Empty(registry.Active); Assert.False(model.EnvironmentApplied);
            var after = await client.InspectAsync(context, baseImage, deadline.Token); Assert.Equal(before, after);
            if (Environment.GetEnvironmentVariable("V8CI_GUI_BUILD_REPORT") is { } report)
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, before, after, record, output = model.Log,
                    limits = "Actual existing-Dockerfile build from installed Otus CI base; runner version/executable presence checked during build, iid/tag/endpoint verified. Unique acceptance tag retained. No push/prune, no Otus env/image update or CI execution; generated local-distribution recipe not proven." }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            if (prepared is not null && Directory.Exists(prepared)) { var full = Path.GetFullPath(prepared); Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), full, StringComparison.OrdinalIgnoreCase); Assert.StartsWith("v8-ci-docker-context-", Path.GetFileName(full)); Directory.Delete(full, true); }
            Directory.Delete(root, true);
        }
    }
    [Fact]
    public async Task ExistingRecipeLoadsExternalDocumentsAndPreservesInputMetadata()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-existing-model-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        string? prepared = null;
        try
        {
            var projectDirectory = Path.Combine(root, "project"); Directory.CreateDirectory(projectDirectory);
            var sourceDirectory = Path.Combine(root, "recipes"); Directory.CreateDirectory(sourceDirectory);
            var dockerfile = Path.Combine(sourceDirectory, "Dockerfile"); await File.WriteAllTextAsync(dockerfile, "FROM fixture\nCOPY files/file.conf /file.conf\n");
            var input = Path.Combine(sourceDirectory, "file.conf"); await File.WriteAllTextAsync(input, "declared");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(projectDirectory), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("mode", "dockerfile"); settings.Set("dockerfilePath", dockerfile); settings.Set("dockerContext", "desktop-linux"); settings.Set("repository", "project-ci"); settings.Set("tag", "next");
            var json = JsonNode.Parse(settings.Document.Draft)!; json["contextInputs"] = new JsonArray(new JsonObject { ["source"] = input, ["target"] = "file.conf", ["extra"] = "preserve" });
            documents.SetDraft(settings.Document.Path, json.ToJsonString());
            var id = "sha256:" + new string('a', 64); var state = Path.Combine(root, "state.json");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id,
                images = new[] { new { reference = "project-ci:next", id, size = 123L } } }));
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"),
                inheritedEnvironment: () => new Dictionary<string, string>(), probeEnvironment: new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            model.Build.CustomInputs.Single().Target = "files/file.conf";
            Assert.Equal("preserve", JsonNode.Parse(settings.Document.Draft)!["contextInputs"]![0]!["extra"]!.GetValue<string>());
            await model.LoadExistingRecipeAsync(CancellationToken.None); Assert.Null(model.Error); Assert.Contains("COPY files/file.conf", model.DockerfilePreview);
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), CancellationToken.None)).Success);
            Assert.True(await model.BuildAsync(CancellationToken.None), model.Error); prepared = model.PreparedContextPath;
            Assert.Equal("declared", await File.ReadAllTextAsync(Path.Combine(prepared!, "files", "file.conf")));
            Assert.Equal("FROM fixture\nCOPY files/file.conf /file.conf\n", await File.ReadAllTextAsync(dockerfile));
            Assert.Contains(dockerfile, Assert.Single(registry.Records).LockedPaths);
            model.PreparedContextPath = sourceDirectory;
            Assert.Equal(prepared, model.PreparedContextPath);
            Assert.True(await model.BuildAsync(CancellationToken.None), model.Error);
            var secondContext = model.PreparedContextPath; Assert.NotEqual(prepared, secondContext); Assert.Equal(2, model.PreparedContexts.Count);
            model.PreparedContextPath = prepared;
            Assert.True(model.CanClearPreparedContext);
            await model.ClearPreparedContextAsync(CancellationToken.None);
            Assert.False(Directory.Exists(prepared)); Assert.Equal(secondContext, model.PreparedContextPath); Assert.True(Directory.Exists(secondContext));
            await model.ClearPreparedContextAsync(CancellationToken.None);
            Assert.False(Directory.Exists(secondContext)); Assert.Null(model.PreparedContextPath); Assert.False(model.CanClearPreparedContext);
            Assert.Equal("declared", await File.ReadAllTextAsync(input));
            Assert.Equal("FROM fixture\nCOPY files/file.conf /file.conf\n", await File.ReadAllTextAsync(dockerfile));
        }
        finally
        {
            if (prepared is not null && Directory.Exists(prepared)) { var full = Path.GetFullPath(prepared); Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), full, StringComparison.OrdinalIgnoreCase); Assert.StartsWith("v8-ci-docker-context-", Path.GetFileName(full)); Directory.Delete(full, true); }
            Directory.Delete(root, true);
        }
    }
    [Fact]
    public async Task ExistingDockerfileContextCopiesOnlyDeclaredFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-existing-context-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var input = Path.Combine(root, "settings.conf"); await File.WriteAllTextAsync(input, "selected input");
            await File.WriteAllTextAsync(Path.Combine(root, ".env"), "PASSWORD=canary");
            await File.WriteAllTextAsync(Path.Combine(root, "license.lic"), "license");
            var settings = new DockerBuildSettings { Method = "dockerfile", ContextInputs = [new(input, "config/settings.conf")] };
            var prepared = await BuildContext.PrepareExistingAsync(ProjectCatalog.Resolve(root), settings,
                new Dictionary<string, string> { ["Dockerfile"] = "FROM fixture\nCOPY config/settings.conf /settings.conf\n" }, CancellationToken.None);
            try
            {
                var files = Directory.GetFiles(prepared, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(prepared, path).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
                Assert.Equal(new[] { ".dockerignore", ".gitignore", "Dockerfile", "config/settings.conf" }, files);
                Assert.Equal("selected input", await File.ReadAllTextAsync(Path.Combine(prepared, "config/settings.conf")));
                Assert.DoesNotContain(files, path => path.EndsWith(".lic") || path == ".env");
            }
            finally { Directory.Delete(prepared, true); }
            Assert.Equal("PASSWORD=canary", await File.ReadAllTextAsync(Path.Combine(root, ".env")));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("../outside")]
    [InlineData("C:/outside")]
    [InlineData("config/.env")]
    [InlineData("server.lic")]
    [InlineData("Dockerfile")]
    [InlineData(".gitignore")]
    public async Task ExistingContextRejectsUnsafeTargets(string target)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-context-target-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var input = Path.Combine(root, "data.bin"); await File.WriteAllTextAsync(input, "data");
            var settings = new DockerBuildSettings { Method = "dockerfile", ContextInputs = [new(input, target)] };
            await Assert.ThrowsAsync<InvalidOperationException>(() => BuildContext.PrepareExistingAsync(ProjectCatalog.Resolve(root), settings,
                new Dictionary<string, string> { ["Dockerfile"] = "FROM fixture\n" }, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchiveRejectsPathsThroughLinksRegardlessOfHeaderOrder(bool parentFirst)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-linked-archive-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var archive = Path.Combine(root, "edt.tar.gz");
            using (var file = File.Create(archive))
            using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            using (var writer = new TarWriter(gzip))
            {
                var parent = new PaxTarEntry(TarEntryType.SymbolicLink, "dir/link") { LinkName = "../b" };
                var nested = new PaxTarEntry(TarEntryType.SymbolicLink, "dir/link/nested") { LinkName = "../../escape" };
                writer.WriteEntry(parentFirst ? parent : nested); writer.WriteEntry(parentFirst ? nested : parent);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => BuildContext.ValidateEdtDistributionAsync(ProjectCatalog.Resolve(root), archive, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task BuildFieldsHideKnownSecretsAndRejectMetadataWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-build-secret-fields-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            environment.Set("PASSWORD", EnvValueKind.SecretReference, "registry-secret-canary");
            environment.Set("SECOND_PASSWORD", EnvValueKind.SecretReference, "second-secret-canary");
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None); settings.Set("registry", "registry-secret-canary");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry);
            Assert.DoesNotContain("registry-secret-canary", model.Build.Identity.Single(item => item.Key == "registry").Value);
            model.Build.Identity.Single(item => item.Key == "tag").Value = "second-secret-canary";
            Assert.DoesNotContain("second-secret-canary", settings.Document.Draft);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task BuildWorksBeforeCiSetupAndImageSuccessIsSeparateFromEnvSave(bool save, bool configured)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-build-empty-project-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        string? prepared = null;
        try
        {
            if (configured) await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '${CI_IMAGE}'}\ninfobase: {type: file}\npipelines: {ci: [v8.prepare]}\n");
            // Building does not need a CI pipeline, but source format must be known.
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "format: EDT\nsource-set: [{name: main, type: CONFIGURATION, path: src}]\n");
            var project = ProjectCatalog.Resolve(root); var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            environment.Set("CI_IMAGE", EnvValueKind.Value, "previous:tag"); environment.Set("IB_PASSWORD", EnvValueKind.SecretReference, "build-private-canary");
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            var id = "sha256:" + new string('a', 64); var reference = "registry.example/project-ci:next";
            var state = Path.Combine(root, "state.json");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id,
                images = new[] { new { reference, id, size = 123L } } }));
            var installer = Path.Combine(root, "setup.run"); await File.WriteAllTextAsync(installer, "installer");
            var archive = Path.Combine(root, "edt.tar.gz"); WriteArchive(archive, "1ce-installer-cli");
            var runner = Path.Combine(root, "v8-runner"); await File.WriteAllTextAsync(runner, "runner");
            var seed = Path.Combine(root, "base.dt"); await File.WriteAllTextAsync(seed, "seed");
            settings.Set("mode", "generated"); settings.Set("dockerContext", "desktop-linux"); settings.Set("registry", "registry.example");
            settings.Set("repository", "project-ci"); settings.Set("tag", "next"); settings.Set("seed", "server"); settings.Set("applyAfterBuild", configured);
            foreach (var pair in new[] { ("platform", installer), ("edt", archive), ("runner", runner), ("seed", seed) }) settings.Set("distributions." + pair.Item1, pair.Item2);
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, executable,
                inheritedEnvironment: () => new Dictionary<string, string>(), probeEnvironment: new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            model.Reference = reference;
            await model.GenerateAsync(CancellationToken.None); Assert.Null(model.Error);
            async Task<bool> Save(CancellationToken token)
            {
                foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
                return (await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), token)).Success;
            }
            Assert.True(await Save(CancellationToken.None));
            var before = await File.ReadAllBytesAsync(environment.ProtectedPath);
            if (!configured) Assert.False(documents.CanExecute);
            model.SaveAfterSuccess = token => save ? Save(token) : Task.FromResult(false);
            Assert.True(await model.BuildAsync(CancellationToken.None), model.Error);
            prepared = model.PreparedContextPath;
            Assert.True(model.ImageReady); Assert.Equal(save, model.EnvironmentApplied);
            Assert.DoesNotContain(model.Log, line => line.Text.Contains("build-private-canary"));
            var currentDocuments = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var currentEnvironment = await EnvironmentWorkspace.LoadAsync(currentDocuments, Path.Combine(root, "protected"), CancellationToken.None);
            Assert.Equal(save ? reference : "previous:tag", currentEnvironment.ReadValue("CI_IMAGE"));
            if (!save) Assert.Equal(before, await File.ReadAllBytesAsync(environment.ProtectedPath));
            Assert.Equal(configured, File.Exists(Path.Combine(root, "v8ci.yaml")));
        }
        finally
        {
            if (prepared is not null && Directory.Exists(prepared))
            {
                var full = Path.GetFullPath(prepared); Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), full, StringComparison.OrdinalIgnoreCase);
                Assert.StartsWith("v8-ci-docker-context-", Path.GetFileName(full)); Directory.Delete(full, true);
            }
            Directory.Delete(root, true);
        }
    }
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealEdtDistributionInspectionIsReadonly()
    {
        var path = Environment.GetEnvironmentVariable("V8CI_GUI_EDT_DISTRIBUTION") ?? throw new InvalidOperationException("Set V8CI_GUI_EDT_DISTRIBUTION.");
        var project = ProjectCatalog.Resolve(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var before = new FileInfo(path); var size = before.Length; var modified = before.LastWriteTimeUtc;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        await BuildContext.ValidateEdtDistributionAsync(project, path, timeout.Token);
        var after = new FileInfo(path); Assert.Equal(size, after.Length); Assert.Equal(modified, after.LastWriteTimeUtc);
        if (Environment.GetEnvironmentVariable("V8CI_GUI_EDT_REPORT") is { } report)
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, path, size, modified,
                limits = "Streaming read-only tar structure validation; no copying, extraction, installation, Docker build or CI readiness claim." }, new JsonSerializerOptions { WriteIndented = true }));
    }
    [Theory]
    [InlineData(1, false, false, false, false)]
    [InlineData(1, false, false, false, false, "ERROR: failed to solve: Canceled: context canceled")]
    [InlineData(1, false, false, false, false, "ERROR: failed to solve: DeadlineExceeded: context deadline exceeded")]
    [InlineData(1, false, false, false, false, "ERROR: failed to build: failed to solve: rust:1.98: failed to fetch oauth token: auth.docker.io", true)]
    [InlineData(1, false, false, false, false, "ERROR: failed to solve: process exited with code 1", true)]
    [InlineData(1, false, false, false, false, "ERROR: failed to solve: process exited with code 1", false, 3)]
    [InlineData(1, false, false, false, false, "ERROR: failed to solve: rpc error: code = Unavailable desc = error reading from server: EOF")]
    [InlineData(1, false, false, false, false, "ERROR: rpc error: code = Unavailable desc = error reading from server: EOF")]
    [InlineData(0, true, false, false, false)]
    [InlineData(0, false, true, false, false)]
    [InlineData(0, false, false, true, false)]
    [InlineData(0, false, false, false, true)]
    public async Task FailedBuildKeepsPreviousImageAndSuccessRequiresIid(int exit, bool missing, bool mismatch, bool success, bool moved, string? buildError = null, bool terminalFailure = false, int imageListExit = 0)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-image-build-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var env = Path.Combine(root, ".env"); await File.WriteAllTextAsync(env, "CI_IMAGE=previous:tag\n");
            var context = Path.Combine(root, "context"); Directory.CreateDirectory(context);
            var dockerfile = Path.Combine(context, "Dockerfile"); await File.WriteAllTextAsync(dockerfile, "FROM fixture\n");
            using (var payload = File.Create(Path.Combine(context, "payload.bin"))) payload.SetLength(16 * 1024 * 1024);
            var id = "sha256:" + new string('a', 64); var reference = "registry.example/project-ci:next";
            var state = Path.Combine(root, "state.json"); var calls = Path.Combine(root, "calls.jsonl");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine",
                imageId = id, buildExit = exit, buildError, imageListExit, buildMissingIid = missing, buildIid = mismatch ? "sha256:" + new string('b', 64) : id,
                moveTagOnImmutableProbe = moved ? "sha256:" + new string('c', 64) : null,
                images = new[] { new { reference, id, size = 123L }, new { reference = "replacement:tag", id = "sha256:" + new string('c', 64), size = 456L } } }));
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, executable, [], root,
                new Dictionary<string, string> { ["IB_PASSWORD"] = "build-private-canary", ["PUSH_IMAGE"] = "true" }, [env], ["build-private-canary"]);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new DockerOperation(executable, registry, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state, ["V8CI_TEST_DOCKER_CALLS"] = calls });
            var output = new List<CliOutput>(); operation.Output += output.Add;
            var result = await operation.BuildAsync(owner, "desktop-linux", new DockerBuildRequest(reference, context, dockerfile, true, true), CancellationToken.None);
            Assert.Equal(success, result.Succeeded);
            Assert.Equal("CI_IMAGE=previous:tag\n", await File.ReadAllTextAsync(env));
            var record = Assert.Single(registry.Records);
            Assert.Equal(success ? OperationState.Succeeded : terminalFailure ? OperationState.Failed : OperationState.Unknown, record.State);
            Assert.Equal(!success && !terminalFailure, result.Uncertain);
            if (terminalFailure)
            {
                Assert.Equal(exit, result.ExitCode); Assert.Empty(registry.Active);
                Assert.Contains(output, line => line.Stream == CliOutputStream.StandardError && line.Text == buildError);
                Assert.True(registry.CanUseProject(owner.Project));
                await File.WriteAllTextAsync(env, "released\n");
            }
            Assert.Equal(success ? id : null, record.DockerImageId);
            var observed = (await File.ReadAllLinesAsync(calls)).Select(line => JsonDocument.Parse(line)).ToArray();
            try
            {
                var build = Assert.Single(observed, line => line.RootElement.GetProperty("args").EnumerateArray().Any(value => value.GetString() == "build"));
                var args = build.RootElement.GetProperty("args").EnumerateArray().Select(value => value.GetString()).ToArray();
                Assert.Equal(new[] { "--context", "desktop-linux", "build" }, args.Take(3));
                Assert.Contains("--iidfile", args); Assert.Contains("--no-cache", args); Assert.Contains("--pull", args);
                Assert.False(build.RootElement.GetProperty("hasProjectPassword").GetBoolean());
                Assert.DoesNotContain("push", args); Assert.DoesNotContain("prune", args);
            }
            finally { foreach (var item in observed) item.Dispose(); }
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task GeneratedFilesStayInRecipeDirectoryAndRemainDrafts()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-recipe-drafts-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var project = ProjectCatalog.Resolve(root);
            var settings = new DockerBuildSettings { Registry = "registry.example/team", Repository = "project-ci", Tag = "8.5_2026_dt",
                RunnerVersion = "0.11.2", SeedMode = "server" };
            var files = new RecipeBuilder().Generate(project, settings);
            Assert.All(files.Values, text => Assert.DoesNotContain("\r", text));
            Assert.All(files.Keys, path => Assert.StartsWith(".v8-ci/docker/", path));
            Assert.Contains(".v8-ci/docker/Dockerfile", files.Keys);
            Assert.Contains(".v8-ci/docker/.dockerignore", files.Keys);
            Assert.Contains(".v8-ci/docker/build.env", files.Keys);
            Assert.Contains("registry.example/team/project-ci:8.5_2026_dt", files[".v8-ci/docker/build.env"]);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            await new RecipeBuilder().PrepareDraftsAsync(documents, settings, CancellationToken.None);
            Assert.All(files.Keys, path => Assert.False(File.Exists(Path.Combine(root, path))));
            Assert.All(files.Keys, path => Assert.Equal(files[path], documents.Get(Path.Combine(root, path)).Draft));
            Assert.All(files.Keys, path => Assert.True(documents.Get(Path.Combine(root, path)).NeedsDiffApproval));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("ubuntu:22.04;touch marker", "0.11.2")]
    [InlineData("ubuntu:22.04", "$(touch marker)")]
    [InlineData("windows/servercore:ltsc2022", "0.11.2")]
    [InlineData("ubuntu:24.04", "0.11.2")]
    public void UnsupportedRecipeInputsAreDiagnosed(string baseImage, string runner)
    {
        var settings = new DockerBuildSettings { BaseImage = baseImage, RunnerVersion = runner, Repository = "project-ci" };
        Assert.Throws<InvalidOperationException>(() => new RecipeBuilder().Generate(new ProjectIdentity("fixture", Path.GetTempPath()), settings));
    }
    [Fact]
    public async Task BuildContextExcludesSecretsAndLicenses()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-build-context-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "inputs"); Directory.CreateDirectory(source);
            await File.WriteAllTextAsync(Path.Combine(source, "setup.run"), "installer");
            WriteArchive(Path.Combine(source, "edt.tar.gz"), "1ce-installer-cli");
            await File.WriteAllTextAsync(Path.Combine(source, "v8-runner"), "runner");
            await File.WriteAllTextAsync(Path.Combine(source, "base.dt"), "seed");
            await File.WriteAllTextAsync(Path.Combine(source, ".env"), "IB_PASSWORD=private-canary");
            await File.WriteAllTextAsync(Path.Combine(source, "license.lic"), "license-canary");
            var settings = new DockerBuildSettings { PlatformDistribution = Path.Combine(source, "setup.run"),
                EdtDistribution = Path.Combine(source, "edt.tar.gz"), RunnerDistribution = Path.Combine(source, "v8-runner"),
                SeedPath = Path.Combine(source, "base.dt"), SeedMode = "server" };
            var prepared = await BuildContext.PrepareAsync(ProjectCatalog.Resolve(root), settings, CancellationToken.None);
            try
            {
                Assert.NotEqual(root, prepared);
                var files = Directory.GetFiles(prepared, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(prepared, path).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
                Assert.Equal(new[] { ".gitignore", "inputs/base.dt", "inputs/edt.tar.gz", "inputs/platform.run", "inputs/v8-runner", "v8-ci" }, files);
                Assert.DoesNotContain(files, path => path.Contains(".env") || path.EndsWith(".lic"));
                Assert.DoesNotContain("canary", File.ReadAllText(Path.Combine(prepared, "inputs/platform.run")));
            }
            finally { Directory.Delete(prepared, true); }
            Assert.True(File.Exists(Path.Combine(source, ".env")));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("configuration/.env")]
    [InlineData("licenses/server.lic")]
    [InlineData("../escape")]
    public async Task BuildContextRejectsUnsafeArchiveContents(string entry)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-archive-context-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var archive = Path.Combine(root, "edt.tar.gz"); WriteArchive(archive, entry);
            var installer = Path.Combine(root, "setup.run"); await File.WriteAllTextAsync(installer, "installer");
            var runner = Path.Combine(root, "v8-runner"); await File.WriteAllTextAsync(runner, "runner");
            var seed = Path.Combine(root, "base.dt"); await File.WriteAllTextAsync(seed, "seed");
            var settings = new DockerBuildSettings { PlatformDistribution = installer, EdtDistribution = archive,
                RunnerDistribution = runner, SeedPath = seed, SeedMode = "server" };
            await Assert.ThrowsAsync<InvalidOperationException>(() => BuildContext.PrepareAsync(ProjectCatalog.Resolve(root), settings, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }
    private static void WriteArchive(string path, string entry)
    {
        using var file = File.Create(path); using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var writer = new TarWriter(gzip);
        using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("fixture"));
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entry) { DataStream = content });
    }
    [Fact]
    public async Task UnsupportedDistributionIsDiagnosed()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-invalid-build-input-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var license = Path.Combine(root, "license.lic"); await File.WriteAllTextAsync(license, "canary");
            var settings = new DockerBuildSettings { PlatformDistribution = license };
            await Assert.ThrowsAsync<InvalidOperationException>(() => BuildContext.PrepareAsync(ProjectCatalog.Resolve(root), settings, CancellationToken.None));
            Assert.Equal("canary", await File.ReadAllTextAsync(license));
        }
        finally { Directory.Delete(root, true); }
    }
}
