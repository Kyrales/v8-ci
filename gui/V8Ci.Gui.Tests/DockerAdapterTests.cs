using V8Ci.Gui.Docker;
using V8Ci.Gui.Projects;
using System.IO;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;
using Xunit;

namespace V8Ci.Gui.Tests;

public sealed class DockerAdapterTests
{
    [Fact]
    public async Task CustomScriptReceivesLiteralArgumentsAndProtectedEnvironmentWithoutEnvFileContract()
    {
        var root=Directory.CreateTempSubdirectory("v8-ci-custom-script-").FullName;
        try
        {
            var script=Path.Combine(root,"build.ps1");
            await File.WriteAllTextAsync(script,"param([string]$Value)\n[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)\nWrite-Output $Value\nWrite-Output $env:APP_PASSWORD\nexit 0\n");
            var marker=Path.Combine(root,"marker");var value="quoted ' \" Unicode Тест\n$(New-Item '"+marker+"')";
            using var prepared=await new ScriptAdapter().PrepareCustomAsync(ProjectCatalog.Resolve(root),script,new DockerBuildSettings
            {
                Context="desktop-linux",Repository="custom-image",Tag="next",ScriptArguments=["-Value",value],
                BuildParameters=new Dictionary<string,string>{["APP_PASSWORD"]="custom-private-canary"},BuildSensitiveValues=["custom-private-canary"],
                ScriptTrustHash=Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(script)))
            },CancellationToken.None);
            Assert.DoesNotContain("-EnvFile",prepared.Snapshot.Arguments);Assert.Equal(value,prepared.Snapshot.Arguments[^1]);
            Assert.Equal("desktop-linux",prepared.Snapshot.Environment["DOCKER_CONTEXT"]);
            Assert.Equal("false",prepared.Snapshot.Environment["PUSH_IMAGE"]);Assert.False(prepared.CanApplyImage);
            var invocation=await new CliClient().StartAsync(prepared.Snapshot,CancellationToken.None);
            var lines=new List<string>();await foreach(var line in invocation.Output.ReadAllAsync())lines.Add(line.Text);
            Assert.Equal(0,await invocation.Completion);Assert.False(File.Exists(marker));
            Assert.Contains(lines,line=>line.Contains("Unicode Тест",StringComparison.Ordinal));
            Assert.DoesNotContain(lines,line=>line.Contains("custom-private-canary",StringComparison.Ordinal));
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    public async Task BuildParametersEditorIsProtectedAndDoesNotChangeCiCredentials()
    {
        var root=Directory.CreateTempSubdirectory("v8-ci-build-editor-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root,"v8ci.yaml"),"version: 2\ninfobase: {type: server, user: '${CI_USER}', password: '${CI_PASSWORD}'}\npipelines: {}\n");
            var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root),CancellationToken.None);
            var original=documents.Get(documents.ConfigurationPath).Draft;
            var environment=await EnvironmentWorkspace.LoadAsync(documents,Path.Combine(root,"ci-protected"),CancellationToken.None);
            environment.Set("CI_PASSWORD",EnvValueKind.SecretReference,"ci-private-canary");
            var script=Path.Combine(root,"build.ps1");await File.WriteAllTextAsync(script,"param($EnvFile)\nWrite-Output 'build-private-canary'\nexit 0\n");
            var state=Path.Combine(root,"docker.json");await File.WriteAllTextAsync(state,JsonSerializer.Serialize(new {context="desktop-linux",endpoint="npipe:////./pipe/dockerDesktopLinuxEngine"}));
            using var registry=new OperationRegistry(Path.Combine(root,"operations"));
            using var model=new DockerViewModel(documents,environment,await ImageSettings.LoadAsync(documents,CancellationToken.None),registry,
                Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe"),probeEnvironment:new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state});
            model.Mode="script";model.ScriptAdapterMethod="legacy";model.Context="desktop-linux";
            model.Build.ScriptFields.Single(field=>field.Key=="script.path").Value=script;
            var editor=await model.CreateBuildParametersEditorAsync(CancellationToken.None,Path.Combine(root,"build-protected"));
            Assert.NotNull(editor);Assert.Equal(EnvironmentSource.Protected,editor.Workspace.Source);Assert.Empty(editor.Credentials);
            foreach(var (name,value) in Inputs())editor.Set(name,EnvValueKind.Value,value);
            editor.Set("ServerPassword1C",EnvValueKind.SecretReference,"build-private-canary");
            Assert.Equal(original,documents.Get(documents.ConfigurationPath).Draft);
            Assert.Equal("ci-private-canary",environment.ReadValue("CI_PASSWORD"));
            Assert.DoesNotContain(editor.Rows,row=>row.Name=="CI_PASSWORD");
            Assert.DoesNotContain("build-private-canary",documents.Get(Path.Combine(root,".v8-ci","gui","docker.json")).Draft);
            await model.ReviewScriptAsync(CancellationToken.None);Assert.DoesNotContain("build-private-canary",model.ScriptPreview);model.ScriptTrusted=true;
            foreach(var file in documents.Documents.Where(file=>file.NeedsDiffApproval))documents.ApproveRewrite(file.Path,file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root,"backups")).SaveAsync(documents,registry.GetLockedPaths(),CancellationToken.None)).Success);
            Assert.DoesNotContain("build-private-canary",System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(editor.Workspace.ProtectedPath)));
            Assert.False(await model.BuildAsync(CancellationToken.None));Assert.Equal(OperationState.Unknown,Assert.Single(registry.Records).State);
            Assert.DoesNotContain(model.Log,line=>line.Text.Contains("build-private-canary",StringComparison.Ordinal));
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    public async Task ProtectedBuildParametersCanConfigureAnEmptyProjectWithoutSourceEnv()
    {
        var root=Directory.CreateTempSubdirectory("v8-ci-script-protected-parameters-").FullName;
        try
        {
            var script=Path.Combine(root,"build.ps1");await File.WriteAllTextAsync(script,"param($EnvFile)\nexit 0\n");
            var parameters=Inputs();parameters["ServerPassword1C"]="build-private-canary";
            using var preparation=await new ScriptAdapter().PrepareAsync(ProjectCatalog.Resolve(root),script,new DockerBuildSettings
            {
                Context="desktop-linux",BuildParameters=parameters,
                ScriptTrustHash=Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(script)))
            },CancellationToken.None);
            Assert.Contains("ServerPassword1C='build-private-canary'",await File.ReadAllTextAsync(preparation.EnvironmentPath));
            Assert.Contains("build-private-canary",preparation.Snapshot.SensitiveValues);
            Assert.False(File.Exists(Path.Combine(root,".env")));
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    public async Task LegacyNoCacheUsesFrozenGuiSettingWithoutChangingSourceEnv()
    {
        var root=Directory.CreateTempSubdirectory("v8-ci-script-no-cache-").FullName;
        try
        {
            var script=Path.Combine(root,"build.ps1");await File.WriteAllTextAsync(script,"param($EnvFile)\nexit 0\n");
            var env=Path.Combine(root,"build.env");var original=string.Join('\n',Inputs().Where(pair=>pair.Key!="NO_CACHE").Select(pair=>pair.Key+"="+pair.Value))+"\nNO_CACHE=false\n";
            await File.WriteAllTextAsync(env,original);
            using var preparation=await new ScriptAdapter().PrepareAsync(ProjectCatalog.Resolve(root),script,new DockerBuildSettings
            {
                BuildEnvironmentPath=env,Context="desktop-linux",NoCache=true,RebuildOnecPlatform=true,RebuildEdt=true,
                ScriptTrustHash=Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(script)))
            },CancellationToken.None);
            Assert.Contains("NO_CACHE='true'",await File.ReadAllTextAsync(preparation.EnvironmentPath));
            Assert.Contains("REBUILD_ONEC_PLATFORM='true'",await File.ReadAllTextAsync(preparation.EnvironmentPath));
            Assert.Contains("REBUILD_EDT='true'",await File.ReadAllTextAsync(preparation.EnvironmentPath));
            Assert.Equal(original,await File.ReadAllTextAsync(env));
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    public async Task RelativePowerShellPathUsesSelectedProject()
    {
        var root=Directory.CreateTempSubdirectory("v8-ci-script-relative-tool-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root,"tools"));
            File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"PowerShell","7","pwsh.exe"),Path.Combine(root,"tools","pwsh.exe"));
            var script=Path.Combine(root,"build.ps1");await File.WriteAllTextAsync(script,"param($EnvFile)\nexit 0\n");
            var env=Path.Combine(root,"build.env");await File.WriteAllTextAsync(env,string.Join('\n',Inputs().Select(pair=>pair.Key+"="+pair.Value)));
            using var preparation=await new ScriptAdapter().PrepareAsync(ProjectCatalog.Resolve(root),script,new DockerBuildSettings
            {
                BuildEnvironmentPath=env,Context="desktop-linux",ScriptExecutable="tools/pwsh.exe",
                ScriptTrustHash=Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(script)))
            },CancellationToken.None);
            Assert.Equal(Path.Combine(root,"tools","pwsh.exe"),preparation.Snapshot.Executable);
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    public async Task LegacyRequiresPowerShellSevenInsteadOfAnyExecutable()
    {
        var root=Directory.CreateTempSubdirectory("v8-ci-script-tools-").FullName;
        try
        {
            var script=Path.Combine(root,"build.ps1");await File.WriteAllTextAsync(script,"param($EnvFile)\nexit 0\n");
            var env=Path.Combine(root,"build.env");await File.WriteAllTextAsync(env,string.Join('\n',Inputs().Select(pair=>pair.Key+"="+pair.Value)));
            var fake=Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
            await Assert.ThrowsAsync<ScriptPrerequisiteException>(()=>new ScriptAdapter().PrepareAsync(ProjectCatalog.Resolve(root),script,new DockerBuildSettings {BuildEnvironmentPath=env,
                Context="desktop-linux",ScriptExecutable=fake,ScriptTrustHash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(script)))},CancellationToken.None));
        }
        finally {Directory.Delete(root,true);}
    }
    [Theory]
    [InlineData("legacy")]
    [InlineData("custom")]
    public async Task LegacyGuiRequiresReviewedSessionTrustAndNeverAutoApplies(string adapter)
    {
        var root=Directory.CreateTempSubdirectory("v8-ci-legacy-gui-").FullName;
        try
        {
            var script=Path.Combine(root,"build.ps1");await File.WriteAllTextAsync(script,"param($EnvFile,[string]$Value)\nif($Value -and $env:APP_PASSWORD -ne 'custom-gui-canary'){exit 7}\nWrite-Output $env:APP_PASSWORD\nexit 0\n");
            var env=Path.Combine(root,"build.env");await File.WriteAllTextAsync(env,string.Join('\n',Inputs().Select(pair=>pair.Key+"="+pair.Value)));
            var project=ProjectCatalog.Resolve(root);var documents=await DocumentSet.LoadAsync(project,CancellationToken.None);
            var environment=await EnvironmentWorkspace.LoadAsync(documents,Path.Combine(root,"protected"),CancellationToken.None);environment.Set("CI_IMAGE",EnvValueKind.Value,"previous:tag");
            var settings=await ImageSettings.LoadAsync(documents,CancellationToken.None);using var registry=new OperationRegistry(Path.Combine(root,"operations"));
            var state=Path.Combine(root,"docker.json");await File.WriteAllTextAsync(state,JsonSerializer.Serialize(new {context="desktop-linux",endpoint="npipe:////./pipe/dockerDesktopLinuxEngine"}));
            using var model=new DockerViewModel(documents,environment,settings,registry,Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe"),
                probeEnvironment:new Dictionary<string,string> { ["V8CI_TEST_DOCKER_STATE"]=state });
            model.Mode="script";model.Context="desktop-linux";model.ScriptAdapterMethod=adapter;
            model.Build.ScriptFields.Single(item=>item.Key=="script.path").Value=script;model.Build.ScriptFields.Single(item=>item.Key=="buildEnvPath").Value=env;
            model.Build.ApplyAfterBuild=true;
            if(adapter=="custom")
            {
                model.Build.ScriptFields.Single(item=>item.Key=="buildEnvPath").Value="";
                model.Build.Identity.Single(item=>item.Key=="repository").Value="custom-image";
                model.Build.AddScriptArgument();model.Build.ScriptArguments[0].Value="-Value";
                model.Build.AddScriptArgument();model.Build.ScriptArguments[1].Value="literal";
                var parameters=await model.CreateBuildParametersEditorAsync(CancellationToken.None,Path.Combine(root,"build-protected"));
                Assert.NotNull(parameters);parameters.Set("APP_PASSWORD",EnvValueKind.SecretReference,"custom-gui-canary");
            }
            Assert.False(model.CanBuild);await model.ReviewScriptAsync(CancellationToken.None);Assert.NotNull(model.ScriptReviewHash);Assert.False(model.ScriptTrusted);
            model.ScriptTrusted=true;Assert.True(model.CanBuild);
            foreach(var file in documents.Documents.Where(file=>file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path,file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root,"backups")).SaveAsync(documents,registry.GetLockedPaths(),CancellationToken.None)).Success);
            Assert.False(await model.BuildAsync(CancellationToken.None));
            Assert.False(model.ImageReady);Assert.False(model.EnvironmentApplied);
            Assert.StartsWith("Скрипт завершён",model.Status);
            Assert.DoesNotContain(model.Log,line=>line.Text.Contains("custom-gui-canary",StringComparison.Ordinal));
            Assert.Equal("previous:tag",environment.ReadValue("CI_IMAGE"));Assert.Equal(OperationState.Unknown,Assert.Single(registry.Records).State);
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    public async Task LegacyExitZeroAndEarlyTagNeverConfirmImageOrOverwriteInputs()
    {
        var root=Directory.CreateTempSubdirectory("v8-ci-legacy-execution-").FullName;
        try
        {
            var project=ProjectCatalog.Resolve(root);var script=Path.Combine(root,"build-ci.ps1");
            await File.WriteAllTextAsync(script,"param($EnvFile)\nWrite-Output 'early tag: registry.example/project-ci:next'\nWrite-Output 'legacy-private-canary'\nexit 0\n");
            var env=Path.Combine(root,"build.env");await File.WriteAllTextAsync(env,string.Join('\n',Inputs().Select(pair=>pair.Key+"="+pair.Value))+"\nServerPassword1C=legacy-private-canary\n");
            var original=await File.ReadAllBytesAsync(env);
            using var preparation=await new ScriptAdapter().PrepareAsync(project,script,new DockerBuildSettings {BuildEnvironmentPath=env,Context="desktop-linux",ScriptTrustHash=Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(script)))},CancellationToken.None);
            var state=Path.Combine(root,"docker.json");await File.WriteAllTextAsync(state,JsonSerializer.Serialize(new {context="desktop-linux",endpoint="npipe:////./pipe/dockerDesktopLinuxEngine"}));
            var docker=Path.Combine(AppContext.BaseDirectory,"TestProcess","V8Ci.Gui.TestProcess.exe");
            var owner=new OperationSnapshot(Guid.NewGuid(),project,OperationKind.Plan,docker,[],root,preparation.Snapshot.Environment,[],[]);
            using var registry=new OperationRegistry(Path.Combine(root,"operations"));
            using var operation=new DockerOperation(docker,registry,new Dictionary<string,string>{["V8CI_TEST_DOCKER_STATE"]=state});
            var output=new List<string>();operation.Output+=line=>output.Add(line.Text);
            var result=await operation.RunLegacyAsync(owner,"desktop-linux",preparation,CancellationToken.None);
            Assert.Equal(0,result.ExitCode);Assert.False(result.Succeeded);Assert.True(result.Uncertain);Assert.Null(result.Image);
            var record=Assert.Single(registry.Records);Assert.Equal(OperationState.Unknown,record.State);Assert.Null(record.DockerImageId);
            Assert.Null(record.DockerImageReference);Assert.Contains(record.ResourceKeys,key=>key.Contains("otus-jenkinsexample-edt-ci",StringComparison.Ordinal));Assert.Equal("desktop-linux",record.DockerContext);
            Assert.Equal(original,await File.ReadAllBytesAsync(env));Assert.False(registry.CanUseProject(project));
            Assert.DoesNotContain(output,line=>line.Contains("legacy-private-canary",StringComparison.Ordinal));
            preparation.Dispose();
            Assert.False(File.Exists(preparation.EnvironmentPath));
            Assert.False(Directory.Exists(Path.GetDirectoryName(preparation.EnvironmentPath)));
            Assert.Throws<IOException>(() => File.Open(script, FileMode.Open, FileAccess.Write, FileShare.None));
            Assert.False(registry.CanUseProject(project));
            registry.Detach(record.Id);Assert.True(registry.CanUseProject(project));
        }
        finally {Directory.Delete(root,true);}
    }
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealOnecImagesBuildThroughGuiUsesCurrentProject()
    {
        var source = Environment.GetEnvironmentVariable("V8CI_GUI_ONEC_IMAGES_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_ONEC_IMAGES_ACCEPTANCE.");
        var seed = Environment.GetEnvironmentVariable("V8CI_GUI_ADAPTER_SEED") ?? throw new InvalidOperationException("Set V8CI_GUI_ADAPTER_SEED.");
        var docker = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_ACCEPTANCE.");
        var selectedContext = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_CONTEXT") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_CONTEXT.");
        var report = Environment.GetEnvironmentVariable("V8CI_GUI_ADAPTER_REPORT") ?? throw new InvalidOperationException("Set V8CI_GUI_ADAPTER_REPORT.");
        var root = Directory.CreateTempSubdirectory("v8-ci-real-onec-adapter-").FullName;
        var project = ProjectCatalog.Resolve(root); var documents = await DocumentSet.LoadAsync(project,CancellationToken.None);
        var environment = await EnvironmentWorkspace.LoadAsync(documents,Path.Combine(root,"protected"),CancellationToken.None);
        environment.Set("CI_IMAGE",EnvValueKind.Value,"previous:tag");
        var settings = await ImageSettings.LoadAsync(documents,CancellationToken.None);
        using var registry = new OperationRegistry(Path.Combine(root,"operations"));
        using var model = new DockerViewModel(documents,environment,settings,registry,docker);
        model.Mode="script"; model.Context=selectedContext;
        var tag = "gui-adapter-"+Guid.NewGuid().ToString("N");
        foreach (var (key,value) in new Dictionary<string,string> { ["registry"]="registry.gitflic.ru/project/rt-vt/onec-images",["repository"]="v8-ci-gui-acceptance",["tag"]=tag }) model.Build.Identity.Single(item=>item.Key==key).Value=value;
        model.Build.Versions.Single(item=>item.Key=="seed").Value="server";
        model.Build.Inputs.Single(item=>item.Key=="distributions.seed").Value=seed;
        model.Build.ScriptFields.Single(item=>item.Key=="script.repository").Value=source;
        model.Build.ScriptFields.Single(item=>item.Key=="script.projectName").Value="gui_acceptance_project";
        model.Build.ScriptFields.Single(item=>item.Key=="script.runnerRevision").Value=Environment.GetEnvironmentVariable("V8CI_GUI_RUNNER_REVISION")??"develop";
        foreach(var file in documents.Documents.Where(file=>file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path,file.DraftHash);
        Assert.True((await new SaveCoordinator(Path.Combine(root,"backups")).SaveAsync(documents,registry.GetLockedPaths(),CancellationToken.None)).Success);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var liveLog=report+".live.log";
        using var live = new StreamWriter(liveLog,false,new System.Text.UTF8Encoding(false)) { AutoFlush=true };
        model.Log.CollectionChanged += (_,_)=> { if(model.Log.Count!=0) live.WriteLine(model.Log[^1].Text); };
        var result=await model.BuildAsync(deadline.Token);
        await File.WriteAllTextAsync(report,JsonSerializer.Serialize(new { root, source, sourceRevision=OnecImagesRecipe.SupportedRevision, result,model.Status,model.Error,model.ImageReady,model.EnvironmentApplied,
            model.PreparedContextPath, image=model.SelectedImage,record=registry.Records.LastOrDefault(),
            limits="Actual onec-images pinned CI Dockerfile+entrypoint via GUI VM and controlled wrapper, Git runner build. Unique output tag retained; no source changes, Otus CI, push or prune." },new JsonSerializerOptions {WriteIndented=true}));
        Assert.True(result,model.Error+"\n"+string.Join('\n',model.Log.Select(line=>line.Text)));
        Assert.True(model.ImageReady);Assert.False(model.EnvironmentApplied);Assert.Equal("previous:tag",environment.ReadValue("CI_IMAGE"));
        Assert.False(File.Exists(Path.Combine(root,"v8ci.yaml")));Assert.Equal(selectedContext,model.SelectedImage!.Context);
    }
    [Theory]
    [InlineData("8.5; false", "develop")]
    [InlineData("8.5.1.1522", "$(touch marker)")]
    public async Task OnecImagesRecipeValidatesTypedInputsBeforeCopying(string version, string revision)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-onec-inputs-").FullName;
        try
        {
            var settings = new DockerBuildSettings { Registry = "registry.example/team", Repository = "ci", OnecVersion = version, RunnerRevision = revision, SeedPath = "missing.dt" };
            await Assert.ThrowsAsync<InvalidOperationException>(() => new OnecImagesRecipe().PrepareAsync(ProjectCatalog.Resolve(root), settings, CancellationToken.None));
            Assert.False(Directory.Exists(Path.Combine(root,".v8-ci")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealOnecImagesPreparationCopiesReviewedRecipeAndOnlySelectedSeed()
    {
        var source = Environment.GetEnvironmentVariable("V8CI_GUI_ONEC_IMAGES_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_ONEC_IMAGES_ACCEPTANCE.");
        var seed = Environment.GetEnvironmentVariable("V8CI_GUI_ADAPTER_SEED") ?? throw new InvalidOperationException("Set V8CI_GUI_ADAPTER_SEED.");
        var root = Directory.CreateTempSubdirectory("v8-ci-onec-preparation-").FullName;
        try
        {
            var settings = new DockerBuildSettings { OnecImagesDirectory = source, Registry = "registry.gitflic.ru/project/rt-vt/onec-images", Repository = "project-ci",
                Tag = "next", SeedMode = "server", SeedPath = seed, ProjectName = "target_project", RunnerRevision = "v0.11.2" };
            var prepared = await new OnecImagesRecipe().PrepareAsync(ProjectCatalog.Resolve(root), settings, CancellationToken.None);
            Assert.Equal(OnecImagesRecipe.SupportedRevision, prepared.SourceRevision);
            Assert.Contains("CI_PROJECT_NAME", prepared.BuildArguments.Keys);
            Assert.Equal("target_project", prepared.BuildArguments["CI_PROJECT_NAME"]);
            Assert.Equal("true", prepared.BuildArguments["SERVER_MODE_1C"]);
            var files = Directory.EnumerateFiles(prepared.ContextDirectory, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(prepared.ContextDirectory,path).Replace('\\','/')).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { ".dockerignore", ".gitignore", "Dockerfile", "build/docker-context/target_project/base-ib.tar.gz", "src/ci/entrypoint.sh" }, files);
            using var archive = new System.Formats.Tar.TarReader(new System.IO.Compression.GZipStream(File.OpenRead(Path.Combine(prepared.ContextDirectory,"build/docker-context/target_project/base-ib.tar.gz")),System.IO.Compression.CompressionMode.Decompress));
            var entry = archive.GetNextEntry(); Assert.NotNull(entry); Assert.Equal("base.dt", entry.Name); Assert.Equal(999,entry.Uid); Assert.Equal(999,entry.Gid);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,entry.Mode);
            Assert.Null(archive.GetNextEntry());
            foreach (var (path,hash) in prepared.SourceHashes) Assert.Equal(hash,Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))));
        }
        finally { Directory.Delete(root,true); }
    }
    [Theory]
    [InlineData("DOCKER_PASSWORD")]
    [InlineData("HTTP_PROXY")]
    [InlineData("UNREVIEWED_COMMAND")]
    public async Task ControlledBuildRejectsUndeclaredOrSecretBuildArgs(string name)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-controlled-args-").FullName;
        try
        {
            var file = Path.Combine(root, "Dockerfile"); await File.WriteAllTextAsync(file, "FROM fixture\n");
            Assert.Throws<InvalidOperationException>(() => new DockerBuildRequest("image:tag", root, file,
                BuildArguments: new Dictionary<string,string> { [name] = "private-canary" }).Validate());
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealControlledAdapterBuildUsesVerifiedIidAndExplicitContext()
    {
        var docker = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_ACCEPTANCE.");
        var selectedContext = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_CONTEXT") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_CONTEXT.");
        var baseImage = Environment.GetEnvironmentVariable("V8CI_GUI_BUILD_BASE_IMAGE") ?? throw new InvalidOperationException("Set V8CI_GUI_BUILD_BASE_IMAGE.");
        Assert.Matches(@"\A[a-zA-Z0-9][a-zA-Z0-9._/:-]*\z", baseImage);
        var root = Directory.CreateTempSubdirectory("v8-ci-real-wrapper-").FullName;
        var project = ProjectCatalog.Resolve(root);
        var context = await BuildContext.PrepareExistingAsync(project, new DockerBuildSettings { Method = "dockerfile" },
            new Dictionary<string,string> { ["Dockerfile"] = "FROM " + baseImage + "\nRUN /usr/local/bin/v8-runner --version\nLABEL v8-ci-gui.acceptance=g13-controlled-wrapper\n" }, CancellationToken.None);
        using var wrapper = await new ScriptAdapter().PrepareControlledLaunchAsync(project, CancellationToken.None);
        var host = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(pair => (string)pair.Key, pair => (string)pair.Value!, StringComparer.OrdinalIgnoreCase);
        var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Plan, docker, [], root, host, [], []);
        var client = new DockerClient(docker, owner);
        var before = await client.InspectAsync(selectedContext, baseImage, CancellationToken.None);
        using var registry = new OperationRegistry(Path.Combine(root, "operations")); using var operation = new DockerOperation(docker, registry);
        var output = new List<string>(); operation.Output += line => output.Add(line.Text);
        var reference = "v8-ci-gui-acceptance:controlled-wrapper-" + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var result = await operation.BuildAsync(owner, selectedContext, new(reference, context, Path.Combine(context,"Dockerfile"), Adapter: wrapper.Launch), deadline.Token);
        var after = await client.InspectAsync(selectedContext, baseImage, deadline.Token);
        var report = Environment.GetEnvironmentVariable("V8CI_GUI_ADAPTER_REPORT") ?? throw new InvalidOperationException("Set V8CI_GUI_ADAPTER_REPORT.");
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { root, context, selectedContext, baseImage, before, after, reference, result, output,
            limits = "Real GUI-owned PowerShell wrapper and Docker build, verified iid/tag/endpoint. Existing immutable base; not full onec-images recipe, no Otus CI, no source changes/push/prune. Unique image/workspace retained." }, new JsonSerializerOptions { WriteIndented = true }));
        Assert.True(result.Succeeded, string.Join('\n', output)); Assert.NotNull(result.Image);
        Assert.Equal(before, after);
        Assert.Equal(selectedContext, result.Image.Context); Assert.Equal(result.Image.Id, Assert.Single(registry.Records).DockerImageId);
    }
    [Fact]
    public void RepeatedSnapshotPreservesExplicitContextAndWrapperCancellation()
    {
        var original = new OperationSnapshot(Guid.NewGuid(), new("fixture", Path.GetTempPath()), OperationKind.DockerBuild, "pwsh.exe", [], Path.GetTempPath(),
            new Dictionary<string,string>(), [], [], cancelProcessTree: true, dockerContext: "desktop-linux");
        var repeated = original.WithOperation(Guid.NewGuid());
        Assert.True(repeated.CancelProcessTree); Assert.Equal("desktop-linux", repeated.DockerContext);
    }
    private static Dictionary<string, string> Inputs() => new()
    {
        ["ONEC_VERSION"] = "8.5.1.1522", ["EDT_VERSION"] = "2026.1.2",
        ["DOCKER_REGISTRY_URL"] = "registry.gitflic.ru/project/rt-vt/onec-images",
        ["CI_PROJECT_NAME"] = "otus_JenkinsExample_EDT", ["CI_IMAGE_NAME"] = "otus-jenkinsexample-edt-ci",
        ["V8_RUNNER_REV"] = "release/0.11.2", ["BASE_IB_PATH"] = "F:/Базы/seed database",
        ["PUSH_IMAGE"] = "true", ["DOCKER_SYSTEM_PRUNE"] = "true"
    };

    [Theory]
    [InlineData("ONEC_VERSION", "8.5; touch marker")]
    [InlineData("EDT_VERSION", "$(touch marker)")]
    [InlineData("DOCKER_REGISTRY_URL", "registry.example/team\nfalse")]
    [InlineData("CI_IMAGE_NAME", "image'$(touch marker)")]
    [InlineData("CI_SUFFIX", "_ok; false")]
    [InlineData("V8_RUNNER_REV", "release/../evil")]
    [InlineData("UNKNOWN_SCRIPT_COMMAND", "touch marker")]
    public void ShellMetacharactersNeverExecute(string name, string value)
    {
        var inputs = Inputs(); inputs[name] = value;
        Assert.Throws<InvalidOperationException>(() => ScriptAdapter.ValidateLegacyInputs(inputs, "F:/onec-images"));
    }

    [Fact]
    public void PushAndPruneForcedOffInOperationEnv()
    {
        var validated = ScriptAdapter.ValidateLegacyInputs(Inputs(), "F:/Projects/Образы 1С");
        Assert.Equal("false", validated["PUSH_IMAGE"]);
        Assert.Equal("false", validated["DOCKER_SYSTEM_PRUNE"]);
        Assert.Equal("F:/Базы/seed database", validated["BASE_IB_PATH"]);
        Assert.Equal("release/0.11.2", validated["V8_RUNNER_REV"]);
    }

    [Theory]
    [InlineData("F:/O'Neil/images")]
    [InlineData("F:/images\nother")]
    public void LegacyEvalRejectsIncompatibleScriptDirectory(string directory) =>
        Assert.Throws<InvalidOperationException>(() => ScriptAdapter.ValidateLegacyInputs(Inputs(), directory));

    [Fact]
    public void BashLiteralPreservesQuotesNewlinesAndUnicodeAsData() =>
        Assert.Equal("'O'\"'\"'Neil\n$(`текст`)'", ScriptAdapter.BashLiteral("O'Neil\n$(`текст`)"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    public async Task ContextPropagatesToEveryNestedDockerCallAndEarlyTagIsNotSuccess(bool missingIid, bool failedBuild = false)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-controlled-script-").FullName;
        try
        {
            var context = Path.Combine(root, "context"); Directory.CreateDirectory(context);
            var file = Path.Combine(context, "Dockerfile"); await File.WriteAllTextAsync(file, "FROM fixture\n");
            var state = Path.Combine(root, "docker.json"); var calls = Path.Combine(root, "calls.jsonl");
            var id = "sha256:" + new string('a', 64); const string reference = "registry.example/project-ci:next";
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id,
                buildMissingIid = missingIid, buildExit = failedBuild ? 1 : 0, buildError = failedBuild ? "ERROR: failed to solve: process exited with code 1" : null, images = new[] { new { reference, id, size = 123L } } }));
            var docker = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var project = ProjectCatalog.Resolve(root);
            using var launch = await new ScriptAdapter().PrepareControlledLaunchAsync(project, CancellationToken.None);
            var host = new[] { "SystemRoot", "USERPROFILE", "TEMP", "TMP", "PATH", "APPDATA", "LOCALAPPDATA" }.ToDictionary(name => name, name => Environment.GetEnvironmentVariable(name) ?? "", StringComparer.OrdinalIgnoreCase);
            var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Plan, docker, [], root, host, [], []);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new DockerOperation(docker, registry, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state, ["V8CI_TEST_DOCKER_CALLS"] = calls });
            var output = new List<string>(); operation.Output += line => output.Add(line.Text);
            var result = await operation.BuildAsync(owner, "desktop-linux", new(reference, context, file, Adapter: launch.Launch), CancellationToken.None);
            Assert.True(result.Succeeded == (!missingIid && !failedBuild), JsonSerializer.Serialize(result) + "\n" + string.Join('\n', output) + "\n" + await File.ReadAllTextAsync(calls)); Assert.Equal(!missingIid && !failedBuild ? id : null, result.Image?.Id);
            var observed = (await File.ReadAllLinesAsync(calls)).Select(line => JsonDocument.Parse(line)).ToArray();
            try
            {
                Assert.NotEmpty(observed);
                Assert.All(observed, line =>
                {
                    var args = line.RootElement.GetProperty("args");
                    Assert.Equal("desktop-linux", args[args[0].GetString() == "context" ? 2 : 1].GetString());
                });
                Assert.Single(observed, line => line.RootElement.GetProperty("args").EnumerateArray().Any(arg => arg.GetString() == "build"));
                Assert.DoesNotContain(observed, line => line.RootElement.GetProperty("args").EnumerateArray().Any(arg => arg.GetString() is "push" or "prune"));
            }
            finally { foreach (var item in observed) item.Dispose(); }
            Assert.Equal(missingIid || failedBuild ? OperationState.Unknown : OperationState.Succeeded, Assert.Single(registry.Records).State);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CancellingControlledWrapperStopsNestedClientAndRetainsUnknownReservation()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-wrapper-cancel-").FullName;
        try
        {
            var context = Path.Combine(root, "context"); Directory.CreateDirectory(context);
            var file = Path.Combine(context, "Dockerfile"); await File.WriteAllTextAsync(file, "FROM fixture\n");
            var state = Path.Combine(root, "docker.json"); var marker = Path.Combine(root, "started"); var pidFile = Path.Combine(root, "pid");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = "sha256:" + new string('a',64), buildWait = marker, buildPidFile = pidFile }));
            var docker = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"); var project = ProjectCatalog.Resolve(root);
            using var launch = await new ScriptAdapter().PrepareControlledLaunchAsync(project, CancellationToken.None);
            var host = new[] { "SystemRoot", "USERPROFILE", "TEMP", "TMP", "PATH", "APPDATA", "LOCALAPPDATA" }.ToDictionary(name => name, name => Environment.GetEnvironmentVariable(name) ?? "", StringComparer.OrdinalIgnoreCase);
            var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Plan, docker, [], root, host, [], []);
            using var registry = new OperationRegistry(Path.Combine(root, "operations")); using var operation = new DockerOperation(docker, registry, new Dictionary<string,string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            var task = operation.BuildAsync(owner, "desktop-linux", new("project-ci:next", context, file, Adapter: launch.Launch), CancellationToken.None);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (!File.Exists(marker)) { if (task.IsCompleted) await task; await Task.Delay(10, deadline.Token); }
                using var child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(pidFile), System.Globalization.CultureInfo.InvariantCulture));
                Assert.False(child.HasExited);
                Assert.Throws<IOException>(() => File.AppendAllText(launch.Launch.ScriptPath, "# tampered"));
                await operation.CancelAsync(); var result = await task.WaitAsync(TimeSpan.FromSeconds(10));
                await child.WaitForExitAsync(deadline.Token);
                Assert.False(result.Succeeded); Assert.True(result.Uncertain); Assert.Null(result.Image);
                var record = Assert.Single(registry.Records); Assert.Equal(OperationState.Unknown, record.State); Assert.Equal("desktop-linux", record.DockerContext);
                Assert.False(registry.CanUseProject(project)); registry.Detach(record.Id); Assert.True(registry.CanUseProject(project));
            }
            finally { await operation.CancelAsync(); await task.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ImportedScriptRequiresTrust()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-script-trust-").FullName;
        try
        {
            var script = Path.Combine(root, "build-ci.ps1"); await File.WriteAllTextAsync(script, "param($EnvFile)\nexit 0\n");
            var env = Path.Combine(root, "build.env"); await File.WriteAllTextAsync(env, string.Join('\n', Inputs().Select(pair => pair.Key + "=" + pair.Value)));
            var settings = new DockerBuildSettings { ScriptPath = script, BuildEnvironmentPath = env, Context = "desktop-linux" };
            await Assert.ThrowsAsync<InvalidOperationException>(() => new ScriptAdapter().PrepareAsync(ProjectCatalog.Resolve(root), script, settings, CancellationToken.None));
            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(script)));
            using var preparation = await new ScriptAdapter().PrepareAsync(ProjectCatalog.Resolve(root), script, settings with { ScriptTrustHash = hash }, CancellationToken.None);
            Assert.False(preparation.CanApplyImage);
            Assert.NotEqual(env, preparation.EnvironmentPath);
            Assert.Contains(preparation.EnvironmentPath, preparation.Snapshot.Arguments);
            Assert.Equal("desktop-linux", preparation.Snapshot.Environment["DOCKER_CONTEXT"]);
            Assert.Contains("PUSH_IMAGE='false'", await File.ReadAllTextAsync(preparation.EnvironmentPath));
            Assert.Equal(hash, preparation.Snapshot.FileHashes[script]);
            await File.AppendAllTextAsync(script, "# changed\n");
            await Assert.ThrowsAsync<InvalidOperationException>(() => new ScriptAdapter().PrepareAsync(ProjectCatalog.Resolve(root), script, settings with { ScriptTrustHash = hash }, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task OperationEnvIsLiteralInRealGitBashAndHasPrivateAcl()
    {
        var bash = Environment.GetEnvironmentVariable("V8CI_GUI_BASH_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_BASH_ACCEPTANCE.");
        var root = Directory.CreateTempSubdirectory("v8-ci-bash-literals-").FullName;
        string? generated = null;
        try
        {
            var marker = Path.Combine(root, "marker");
            var value = "O'Neil $(`текст`) $(touch '" + marker.Replace('\\', '/') + "')";
            var source = V8Ci.Gui.Security.EnvDocument.Parse("");
            foreach (var (key, input) in Inputs()) source.Set(key, V8Ci.Gui.Security.EnvValueKind.Value, key == "BASE_IB_PATH" ? value : input);
            var env = Path.Combine(root, "build.env"); await File.WriteAllTextAsync(env, source.Text);
            var script = Path.Combine(root, "build.ps1"); await File.WriteAllTextAsync(script, "param($EnvFile)\nexit 0\n");
            using (var preparation = await new ScriptAdapter().PrepareAsync(ProjectCatalog.Resolve(root), script,
                new DockerBuildSettings { BuildEnvironmentPath = env, Context = "desktop-linux", ScriptTrustHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(script))) }, CancellationToken.None))
            {
                generated = preparation.EnvironmentPath;
                var acl = new DirectoryInfo(Path.GetDirectoryName(generated)!).GetAccessControl();
                Assert.True(acl.AreAccessRulesProtected);
                var rules = acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
                Assert.Single(rules.Cast<System.Security.AccessControl.FileSystemAccessRule>());
                Assert.Equal(System.Security.Principal.WindowsIdentity.GetCurrent().User, rules.Cast<System.Security.AccessControl.FileSystemAccessRule>().Single().IdentityReference);
                var start = new ProcessStartInfo(bash) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = new System.Text.UTF8Encoding(false), StandardErrorEncoding = new System.Text.UTF8Encoding(false), UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
                foreach (var argument in new[] { "-c", "set -euo pipefail; source \"$1\"; printf '%s\\n%s\\n%s' \"$BASE_IB_PATH\" \"$PUSH_IMAGE\" \"$DOCKER_SYSTEM_PRUNE\"", "adapter-test", generated.Replace('\\', '/') }) start.ArgumentList.Add(argument);
                using var process = Process.Start(start)!;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var output = await process.StandardOutput.ReadToEndAsync(deadline.Token); var error = await process.StandardError.ReadToEndAsync(deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
                Assert.True(process.ExitCode == 0, error);
                Assert.Equal(value + "\nfalse\nfalse", output);
                Assert.False(File.Exists(marker)); Assert.Equal(source.Text, await File.ReadAllTextAsync(env));
            }
            Assert.False(File.Exists(generated)); Assert.False(Directory.Exists(Path.GetDirectoryName(generated)));
        }
        finally { Directory.Delete(root, true); }
    }
}
