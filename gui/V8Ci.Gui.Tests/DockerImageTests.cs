using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class DockerImageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CandidateDownloadChangesActiveTargetOnlyAfterVerifiedPull(bool fail)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-download-candidate-").FullName;
        try
        {
            const string active = "registry.example/active:one", candidate = "registry.example/candidate:two";
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '" + active + "'}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("dockerContext", "desktop-linux"); settings.Set("mode", "ready"); settings.Set("buildMethod", "dockerfile");
            settings.Set("repository", "saved-recipe");
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var state = Path.Combine(root, "state.json"); var id = "sha256:" + new string('a',64);
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id, pullExit = fail ? 3 : 0, images = new[] { new { reference = candidate, id, size = 1L } } }));
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"), inheritedEnvironment: () => new Dictionary<string,string>(), probeEnvironment: new Dictionary<string,string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            model.CandidateReference = candidate;
            model.ResolveBeforeOperation = _ => { Assert.Equal(active, model.Reference); return Task.FromResult(true); };
            Assert.Equal(!fail, await model.DownloadCandidateAsync(CancellationToken.None));
            Assert.Equal(fail ? active : candidate, model.Reference);
            Assert.Equal("saved-recipe:latest", model.BuildReference);
            if (fail) Assert.False(documents.IsDirty);
            else Assert.Equal(candidate, settings.Reference);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ConfirmedBuildTargetSurvivesSaveAndReopenUntilVerifiedApplication()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-pending-build-").FullName;
        try
        {
            const string active = "registry.example/active:one", next = "registry.example/new:two";
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '" + active + "'}\n");
            var project = ProjectCatalog.Resolve(root);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("mode", "dockerfile"); settings.Set("registry", "registry.example"); settings.Set("repository", "new"); settings.Set("tag", "two");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using (var model = new DockerViewModel(documents, environment, settings, registry))
            {
                model.ConfirmBuildTarget();
                Assert.Equal(next, model.Reference); Assert.Equal(active, model.CurrentReference);
            }
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var reopened = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var reopenedEnvironment = await EnvironmentWorkspace.LoadAsync(reopened, Path.Combine(root, "protected"), CancellationToken.None);
            var reopenedSettings = await ImageSettings.LoadAsync(reopened, CancellationToken.None);
            using var reopenedModel = new DockerViewModel(reopened, reopenedEnvironment, reopenedSettings, registry);
            Assert.Equal(next, reopenedModel.Reference);
            Assert.Equal(active, reopenedModel.CurrentReference);
            Assert.Contains(active, reopenedModel.PendingImageMessage);
            Assert.Equal(next, reopenedModel.BuildReference);
            const string chosen = "registry.example/selected:three";
            new ImageApplication(reopenedEnvironment, null, reopenedSettings).PrepareApply(reopened, "CI_IMAGE", new(chosen, "sha256:" + new string('a',64), 1, "context", "endpoint", "fingerprint"));
            using var afterApplication = new DockerViewModel(reopened, reopenedEnvironment, reopenedSettings, registry);
            Assert.Equal(chosen, afterApplication.Reference); Assert.Equal(chosen, afterApplication.CurrentReference);
            Assert.Equal("", afterApplication.PendingImageMessage);
            Assert.Equal(next, afterApplication.BuildReference);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task BuildMethodChangesRefreshScriptAdapterPanels()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-method-panels-").FullName;
        try
        {
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("script.adapter", "custom");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry);
            var notifications = new List<string?>();
            model.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);
            model.BuildMethod = "script";
            Assert.True(model.IsCustomScript);
            Assert.Contains(nameof(model.IsCustomScript), notifications);
            Assert.Contains(nameof(model.IsOnecLegacyScript), notifications);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RevokingScriptTrustRefreshesBuildUnavailableReason()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-trust-availability-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "build.ps1"), "Write-Output fixture");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("mode", "script"); settings.Set("script.adapter", "custom"); settings.Set("script.path", "build.ps1");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry);
            await model.ReviewScriptAsync(CancellationToken.None);
            Assert.True(model.CanTrustScript, model.Error);
            model.ScriptTrusted = true;
            Assert.Equal("", model.BuildUnavailableReason);
            var notifications = new List<string?>();
            model.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);
            model.ScriptTrusted = false;
            Assert.Contains("подтвердите доверие", model.BuildUnavailableReason);
            Assert.Contains(nameof(model.BuildUnavailableReason), notifications);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SelectingProfileUsesItsImageWithoutChangingBuildRecipe()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-profile-target-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\ndefault_profile: first\nprofiles:\n  first:\n    executor: {type: docker, image: 'registry.example/first:one'}\n  second:\n    executor: {type: docker, image: 'registry.example/second:two'}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("mode", "dockerfile"); settings.Set("repository", "recipe");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry);
            model.ConfirmBuildTarget();
            Assert.Equal("recipe:latest", model.Reference);
            model.SelectedProfile = model.Profiles.Single(profile => profile.Name == "second");
            using (var pending = JsonDocument.Parse(settings.Document.Draft)) Assert.Equal(JsonValueKind.Null, pending.RootElement.GetProperty("pendingBuildTarget").ValueKind);
            Assert.Equal("registry.example/second:two", model.Reference);
            Assert.Equal(model.CurrentReference, model.Reference);
            Assert.Equal("recipe:latest", model.BuildReference);
            documents.SetYamlValue(documents.ConfigurationPath, ["profiles", "second", "executor", "image"], "${CI_IMAGE}");
            environment.Set("CI_IMAGE", EnvValueKind.Value, "registry.example/second:edited");
            Assert.Equal("registry.example/second:edited", model.Reference);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SelectingCandidateLeavesActiveImageAndBuildRecipeUnchanged()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-candidate-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: 'registry.example/active:one'}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("mode", "ready"); settings.Set("buildMethod", "dockerfile");
            settings.Set("registry", "registry.example"); settings.Set("repository", "recipe"); settings.Set("tag", "old");
            var draft = settings.Document.Draft;
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry);
            Assert.Equal(draft, settings.Document.Draft);
            model.SelectedImage = new("registry.example/candidate:two", "sha256:" + new string('a',64), 1, "desktop-linux", "endpoint", "fingerprint");
            Assert.Equal("registry.example/active:one", model.Reference);
            Assert.Equal(draft, settings.Document.Draft);
            Assert.True(model.IsExistingMode);
            Assert.True(model.HasBuildRecipe); Assert.False(model.CanBuild); Assert.False(model.BuildTargetMatches);
            Assert.Equal("registry.example/candidate:two", model.CandidateReference);
            model.CandidateReference = "registry.example/remote:three";
            Assert.Null(model.SelectedImage); Assert.Equal("registry.example/active:one", model.Reference);
            model.UseSavedBuildForCurrentImage();
            Assert.Equal(model.Reference, model.BuildReference); Assert.True(model.BuildTargetMatches);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LiteralProfileImageIsDisplayedInsteadOfUnrelatedEnvironmentVariable()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-literal-image-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: 'registry.example/project-ci:current'}\npipelines: {ci: [v8.prepare]}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            environment.Set("CI_IMAGE", EnvValueKind.Value, "unrelated:old");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, await ImageSettings.LoadAsync(documents, CancellationToken.None), registry);
            Assert.Equal("registry.example/project-ci:current", model.CurrentReference);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SuccessfulBuildAutomaticallySelectsAndSavesSameImageForRunAndPublication()
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-build-one-image-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '${CI_IMAGE}'}\npipelines: {ci: [v8.prepare]}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "Dockerfile"), "FROM fixture\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            environment.Set("CI_IMAGE", EnvValueKind.Value, "registry.example/old:tag");
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("mode", "dockerfile"); settings.Set("dockerContext", "desktop-linux");
            settings.Set("registry", "registry.example"); settings.Set("repository", "project-ci"); settings.Set("tag", "next");
            settings.Set("imageReference", "registry.example/old-base:old"); settings.Set("applyAfterBuild", false);
            settings.Set("dockerfilePath", "Dockerfile");
            const string built = "registry.example/project-ci:next";
            var id = "sha256:" + new string('b', 64);
            var state = Path.Combine(root, "state.json");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id, images = new[] { new { reference = built, id, size = 123L } } }));
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"), inheritedEnvironment: () => new Dictionary<string, string>(), probeEnvironment: new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            await model.LoadExistingRecipeAsync(CancellationToken.None);
            async Task<bool> Save(CancellationToken ct)
            {
                foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
                return (await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), ct)).Success;
            }
            Assert.True(await Save(CancellationToken.None)); model.SaveAfterSuccess = Save;
            Assert.False(model.CanBuild);
            model.Reference = built; model.UseSavedBuildForCurrentImage();
            Assert.True(await Save(CancellationToken.None));
            Assert.Equal(built, model.Reference);
            Assert.True(await model.BuildAsync(CancellationToken.None), model.Error);
            Assert.True(model.EnvironmentApplied, model.Status);
            Assert.Equal(built, environment.ReadValue("CI_IMAGE")); Assert.Equal(built, settings.Reference);
            Assert.Equal(built, model.Reference); Assert.Equal(built, model.BuildReference); Assert.False(documents.IsDirty);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyingRebuiltImagePersistsOneReferenceAndRefreshesSharedProfiles(bool pendingRewrite)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-one-image-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\ndefault_profile: first\nprofiles:\n  first:\n    executor: {type: docker, image: '${CUSTOM_IMAGE}'}\n  second:\n    executor: {type: docker, image: '${CUSTOM_IMAGE}'}\npipelines: {ci: [v8.prepare]}\n");
            var project = ProjectCatalog.Resolve(root);
            var documents = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            environment.Set("CUSTOM_IMAGE", EnvValueKind.Value, "registry.example/old:tag");
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("mode", "components"); settings.Set("envVariable", "OLD_BASE_IMAGE");
            settings.Set("repository", "old-base"); settings.Set("imageReference", "old-base:tag");
            var old = new DockerImage("registry.example/team/project-ci:next", "sha256:" + new string('a', 64), 1, "desktop-linux", "endpoint", "fingerprint");
            settings.RecordAppliedImage("second", old);
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            if (pendingRewrite) documents.ProposeRewrite(settings.Document.Path, settings.Document.Draft + "\n");
            var current = old with { Id = "sha256:" + new string('b', 64) };
            new ImageApplication(environment, "first", settings).PrepareApply(documents, "OLD_BASE_IMAGE", current);
            Assert.Equal(current.Reference, settings.Reference);
            Assert.Equal("CUSTOM_IMAGE", settings.Variable);
            var form = new DockerBuildForm(settings, () => true, value => value, () => { });
            Assert.Equal("old-base:latest", new RecipeBuilder().Reference(form.Snapshot("desktop-linux", "components")));
            Assert.Contains(current.Id, settings.Document.Draft); Assert.DoesNotContain(old.Id, settings.Document.Draft);
            Assert.Equal(pendingRewrite, settings.Document.NeedsDiffApproval);
            if (pendingRewrite) documents.ApproveRewrite(settings.Document.Path, settings.Document.DraftHash);
            Assert.DoesNotContain(documents.Documents, file => file.NeedsDiffApproval);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var reloaded = await DocumentSet.LoadAsync(project, CancellationToken.None);
            var reloadedEnvironment = await EnvironmentWorkspace.LoadAsync(reloaded, Path.Combine(root, "protected"), CancellationToken.None);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(reloaded, reloadedEnvironment, await ImageSettings.LoadAsync(reloaded, CancellationToken.None), registry);
            Assert.Equal(current.Reference, model.Reference);
            Assert.Equal(current.Reference, model.CurrentReference);
            Assert.Equal("old-base:latest", model.BuildReference);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    public async Task SharedImageVariableRequiresExplicitApplicationApproval(bool accept, bool alreadySelected = false)
    {
        var root = Directory.CreateTempSubdirectory("v8-ci-shared-image-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nprofiles:\n  first:\n    executor: {type: docker, image: '${CI_IMAGE}'}\n  second:\n    executor: {type: docker, image: '${CI_IMAGE}'}\npipelines: {ci: [v8.prepare]}\n");
            var envFile = Path.Combine(root, ".env"); await File.WriteAllTextAsync(envFile, "CI_IMAGE=" + (alreadySelected ? Reference : "old:tag") + "\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            await environment.UsePlainFileAsync(envFile, CancellationToken.None); environment.AcceptPlaintextPaths([envFile]);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("dockerContext", "desktop-linux"); settings.Set("imageReference", alreadySelected ? Reference : "old:tag"); settings.Set("profile", "first");
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var state = Path.Combine(root, "docker.json"); var id = "sha256:" + new string('a', 64);
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id, images = new[] { new { reference = Reference, id, size = 123L } } }));
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"), inheritedEnvironment: () => new Dictionary<string, string>(), probeEnvironment: new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            model.RunTargetProfile = () => "first";
            string? confirmation = null; model.ConfirmImageApplication = message => { confirmation = message; return Task.FromResult(accept); };
            await model.RefreshAsync(CancellationToken.None); model.SelectedImage = Assert.Single(model.Images);
            Assert.Equal(accept || alreadySelected, await model.ApplySelectedAsync(CancellationToken.None));
            if (alreadySelected) Assert.Null(confirmation);
            else { Assert.Contains("first", confirmation); Assert.Contains("second", confirmation); Assert.Contains("CI_IMAGE", confirmation); Assert.Contains(Reference, confirmation); }
            Assert.Equal(accept || alreadySelected ? Reference : "old:tag", environment.ReadValue("CI_IMAGE"));
            Assert.Equal("first", model.SelectedProfile!.Name);
        }
        finally { Directory.Delete(root, true); }
    }

    private const string Reference = "registry.gitflic.ru/project/rt-vt/onec-images/otus-jenkinsexample-edt-ci:8.5.1.1522_2026.1.2_dt";
    [Fact]
    public async Task ChangedEndpointAfterPullCannotApplyOrRecordImage()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-pull-endpoint-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var state = Path.Combine(root, "state.json"); var id = "sha256:" + new string('a', 64);
            void Write(string endpoint) => File.WriteAllText(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint, imageId = id,
                images = new[] { new { reference = Reference, id, size = 123L } } }));
            Write("npipe:////./pipe/dockerDesktopLinuxEngine");
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, executable, [], root, new Dictionary<string, string>(), [], sensitiveValues: []);
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new DockerOperation(executable, registry, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            operation.Output += line => { if (line.Text.StartsWith("pull output", StringComparison.Ordinal)) Write("tcp://changed.example:2376"); };
            var result = await operation.PullAsync(owner, "desktop-linux", Reference, CancellationToken.None);
            Assert.False(result.Succeeded); Assert.True(result.Uncertain); Assert.Null(result.Image);
            var record = Assert.Single(registry.Records); Assert.Equal(OperationState.Unknown, record.State); Assert.Null(record.DockerImageId);
            Assert.Equal("npipe:////./pipe/dockerDesktopLinuxEngine", record.DockerEndpoint);
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageVariableCannotExposeProtectedEnvironmentValue(bool plain)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-image-secret-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '${IB_PASSWORD}'}\ninfobase: {password: '${IB_PASSWORD}'}\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            if (plain)
            {
                var path = Path.Combine(root, ".env"); await File.WriteAllTextAsync(path, "IB_PASSWORD=private-password-canary\n");
                await environment.UsePlainFileAsync(path, CancellationToken.None);
            }
            else environment.Set("IB_PASSWORD", EnvValueKind.SecretReference, "private-password-canary");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, await ImageSettings.LoadAsync(documents, CancellationToken.None), registry);
            Assert.DoesNotContain("private-password-canary", model.Reference);
            Assert.DoesNotContain("private-password-canary", model.CurrentReference);
            Assert.False(model.CanPull);
            var image = new DockerImage(Reference, "sha256:" + new string('a', 64), 123, "desktop-linux", "endpoint", "fingerprint");
            var appliedSettings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            Assert.Throws<InvalidOperationException>(() => new ImageApplication(environment, null, appliedSettings).PrepareApply(documents, "CI_IMAGE", image));
            Assert.Equal("private-password-canary", environment.ReadValue("IB_PASSWORD"));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealDockerPullUsesSharedTransportAndExplicitContext()
    {
        var executable = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_ACCEPTANCE.");
        var context = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_CONTEXT") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_CONTEXT.");
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-real-pull-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, executable, [], root, environment, [], sensitiveValues: []);
            using var registry = new OperationRegistry(Path.Combine(root, "operations")); using var operation = new DockerOperation(executable, registry);
            var lines = new List<CliOutput>(); operation.Output += lines.Add;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var result = await operation.PullAsync(owner, context, "alpine:3.22", deadline.Token);
            Assert.True(result.Succeeded, string.Join('\n', lines.Select(line => line.Text))); Assert.NotNull(result.Image);
            Assert.Equal(context, result.Image.Context); Assert.Equal("alpine:3.22", result.Image.Reference);
            Assert.Equal(OperationState.Succeeded, Assert.Single(registry.Records).State); Assert.Empty(registry.Active);
            if (Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_REPORT") is { } report)
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, result, record = Assert.Single(registry.Records),
                    limits = "Explicit pull of existing public alpine:3.22 fixture tag; no Otus image update, no build/prune/push or CI." }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageSuccessAndEnvFailureAreSeparate(bool save)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-image-env-failure-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml"); var envFile = Path.Combine(root, ".env"); var state = Path.Combine(root, "state.json");
            await File.WriteAllTextAsync(config, "version: 2\nprofiles:\n  ci:\n    executor: {type: docker, image: '${CI_IMAGE}'}\npipelines: {ci: [v8.prepare]}\n");
            await File.WriteAllTextAsync(envFile, "CI_IMAGE=old-image:old\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            await environment.UsePlainFileAsync(envFile, CancellationToken.None); environment.AcceptPlaintextPaths([envFile]);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            settings.Set("dockerContext", "desktop-linux"); settings.Set("imageReference", Reference); settings.Set("profile", "ci"); settings.Set("applyAfterPull", true);
            foreach (var file in documents.Documents.Where(file => file.NeedsDiffApproval)) documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            var id = "sha256:" + new string('a', 64);
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id,
                images = new[] { new { reference = Reference, id, size = 123L } } }));
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var model = new DockerViewModel(documents, environment, settings, registry, executable,
                inheritedEnvironment: () => new Dictionary<string, string>(), probeEnvironment: new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            model.SaveAfterSuccess = async token =>
            {
                if (!save) return false;
                return (await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, registry.GetLockedPaths(), token)).Success;
            };
            model.Reference = Reference;
            Assert.True(await model.PullAsync(CancellationToken.None),model.Status+"; "+model.Error+"; "+string.Join(" | ",model.Log.Select(line=>line.Text)));
            Assert.True(model.ImageReady); Assert.Equal(save, model.EnvironmentApplied);
            Assert.Equal(save ? "Образ готов, настройки сохранены" : "Образ готов · настройки не сохранены; нажмите «Сохранить»", model.Status);
            if (save) Assert.Equal(Reference, EnvDocument.Parse(await File.ReadAllTextAsync(envFile))["CI_IMAGE"]);
            else Assert.Equal("CI_IMAGE=old-image:old\n", await File.ReadAllTextAsync(envFile));
            Assert.Equal(Reference, environment.ReadValue("CI_IMAGE")); Assert.Equal(!save, documents.IsDirty);
            using var applied = JsonDocument.Parse(settings.Document.Draft);
            Assert.Equal(id, Assert.Single(applied.RootElement.GetProperty("appliedImages").EnumerateArray()).GetProperty("imageId").GetString());
            Assert.Equal(OperationState.Succeeded, registry.Records.Last().State); Assert.Empty(registry.Active);
            using var restarted = new OperationRegistry(Path.Combine(root, "operations"));
            Assert.Equal(id, Assert.Single(restarted.Records).DockerImageId);
            Assert.Equal(Reference, Assert.Single(restarted.Records).DockerImageReference);
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task ImageSettingsAreDraftsAndPreserveUnknownFields()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-image-settings-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\n");
            var path = Path.Combine(root, ".v8-ci", "gui", "docker.json"); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            const string original = "{\"version\":1,\"custom\":{\"keep\":\"opaque\"},\"dockerContext\":\"old\"}";
            await File.WriteAllTextAsync(path, original);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var settings = await ImageSettings.LoadAsync(documents, CancellationToken.None);
            Assert.False(documents.Get(path).IsDirty);
            settings.Set("dockerContext", "desktop-linux"); settings.Set("imageReference", Reference); settings.Set("applyAfterPull", true);
            using var parsed = JsonDocument.Parse(documents.Get(path).Draft);
            Assert.Equal("opaque", parsed.RootElement.GetProperty("custom").GetProperty("keep").GetString());
            Assert.Equal(Reference, settings.Reference); Assert.True(settings.ApplyAfterPull);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task PullFailureDoesNotApplyAndCancelledClientKeepsSharedReservation()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-docker-pull-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var id = "sha256:" + new string('a', 64); var state = Path.Combine(root, "state.json"); var marker = Path.Combine(root, "pull-started");
            var configuration = Path.Combine(root, "v8ci.yaml"); await File.WriteAllTextAsync(configuration, "unchanged config");
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var project = ProjectCatalog.Resolve(root);
            var owner = new OperationSnapshot(Guid.NewGuid(), project, OperationKind.Plan, executable, [], root,
                new Dictionary<string, string> { ["IB_PASSWORD"] = "private-project-canary" }, [configuration], ["private-project-canary"],
                new Dictionary<string, string?> { [configuration] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(configuration))) });
            using var registry = new OperationRegistry(Path.Combine(root, "operations"));
            using var operation = new DockerOperation(executable, registry, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state });
            var lines = new List<CliOutput>(); operation.Output += lines.Add;
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id, pullExit = 3 }));
            var failed = await operation.PullAsync(owner, "desktop-linux", Reference, CancellationToken.None);
            Assert.False(failed.Succeeded); Assert.Null(failed.Image); Assert.Equal(3, failed.ExitCode);
            Assert.Equal("unchanged config", await File.ReadAllTextAsync(configuration));
            Assert.DoesNotContain("private-project-canary", string.Join('\n', lines.Select(line => line.Text)));
            registry.Detach(failed.OperationId!.Value);
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id, pullWait = marker }));
            var task = operation.PullAsync(owner, "desktop-linux", Reference, CancellationToken.None);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!File.Exists(marker) && DateTime.UtcNow < deadline) await Task.Delay(10);
            Assert.True(File.Exists(marker));
            var record = Assert.Single(registry.Active); Assert.Equal(OperationKind.DockerPull, record.Kind);
            Assert.Equal("desktop-linux", record.DockerContext); Assert.Equal("npipe:////./pipe/dockerDesktopLinuxEngine", record.DockerEndpoint);
            Assert.False(registry.CanUseProject(project));
            Assert.Contains("docker-tag|npipe:////./pipe/dockerDesktopLinuxEngine|" + Reference, record.ResourceKeys);
            Assert.Throws<IOException>(() => File.WriteAllText(configuration, "must not write"));
            await operation.CancelAsync(); var cancelled = await task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(cancelled.Uncertain); Assert.False(cancelled.Succeeded); Assert.Null(cancelled.Image);
            Assert.Equal(OperationState.Unknown, registry.Records.Last().State);
            Assert.False(registry.CanUseProject(project)); registry.Detach(cancelled.OperationId!.Value);
            Assert.True(registry.CanUseProject(project));
        }
        finally { Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyingImagePreservesCustomEnvironmentReferenceAndOnlyCreatesDrafts(bool plain)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-image-apply-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var config = Path.Combine(root, "v8ci.yaml"); var envPath = Path.Combine(root, ".env");
            const string yaml = "version: 2\nprofiles:\n  ci:\n    executor: {type: docker, image: '${CUSTOM_IMAGE}'}\npipelines: {ci: [v8.prepare]}\n";
            const string envText = "# retained\nCUSTOM_IMAGE=old-image:old\nOTHER=unchanged\n";
            await File.WriteAllTextAsync(config, yaml); await File.WriteAllTextAsync(envPath, envText);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "protected"), CancellationToken.None);
            if (plain) await environment.UsePlainFileAsync(envPath, CancellationToken.None);
            var application = new ImageApplication(environment, "ci", await ImageSettings.LoadAsync(documents, CancellationToken.None));
            application.PrepareApply(documents, "CI_IMAGE", new DockerImage(Reference, "sha256:" + new string('a', 64), 1, "desktop-linux", "npipe:////./pipe/dockerDesktopLinuxEngine", "context-fingerprint"));
            Assert.Equal(Reference, environment.ReadValue("CUSTOM_IMAGE")); Assert.Null(environment.ReadValue("CI_IMAGE"));
            Assert.Equal("${CUSTOM_IMAGE}", documents.ReadYamlScalar(config, ["profiles", "ci", "executor", "image"]));
            Assert.True(documents.IsDirty); Assert.Equal(yaml, await File.ReadAllTextAsync(config)); Assert.Equal(envText, await File.ReadAllTextAsync(envPath));
            if (plain) Assert.Contains("# retained\n", documents.Get(envPath).Draft);
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RealDockerImageListAndInspectAreReadonly()
    {
        var executable = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_ACCEPTANCE") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_ACCEPTANCE to the real Docker executable.");
        var context = Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_CONTEXT") ?? throw new InvalidOperationException("Set V8CI_GUI_DOCKER_CONTEXT to the explicit context.");
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-real-image-list-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, executable, [], root, environment, [], sensitiveValues: []);
            var client = new DockerClient(executable, owner);
            Assert.Contains(context, await client.ListContextsAsync(CancellationToken.None));
            var images = await client.ListImagesAsync(context, CancellationToken.None);
            var image = Assert.Single(images, item => item.Reference == Reference);
            Assert.Equal(image, await client.InspectAsync(context, Reference, CancellationToken.None));
            Assert.True(image.SizeBytes > 0);
            if (Environment.GetEnvironmentVariable("V8CI_GUI_DOCKER_REPORT") is { } report)
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, image, count = images.Count,
                    operations = new[] { "context ls", "context inspect", "image ls", "image inspect" }, limits = "No pull/build or CI run." }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task FullRegistryReferencePreservedWithNumericSizeAndExplicitContext()
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-docker-images-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var id = "sha256:" + new string('a', 64); var state = Path.Combine(root, "state.json"); var calls = Path.Combine(root, "calls.jsonl");
            await File.WriteAllTextAsync(state, JsonSerializer.Serialize(new { context = "desktop-linux", endpoint = "npipe:////./pipe/dockerDesktopLinuxEngine", imageId = id,
                images = new[] { new { reference = Reference, id, size = 10987654321L } } }));
            var executable = Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe");
            var owner = new OperationSnapshot(Guid.NewGuid(), ProjectCatalog.Resolve(root), OperationKind.Plan, executable, [], root,
                new Dictionary<string, string> { ["IB_PASSWORD"] = "project-password-canary" }, []);
            var client = new DockerClient(executable, owner, new Dictionary<string, string> { ["V8CI_TEST_DOCKER_STATE"] = state, ["V8CI_TEST_DOCKER_CALLS"] = calls });
            var image = Assert.Single(await client.ListImagesAsync("desktop-linux", CancellationToken.None));
            Assert.Equal(Reference, image.Reference); Assert.Equal(id, image.Id); Assert.Equal(10987654321L, image.SizeBytes);
            Assert.Equal("desktop-linux", image.Context); Assert.Equal("npipe:////./pipe/dockerDesktopLinuxEngine", image.Endpoint);
            Assert.Equal(image, await client.InspectAsync("desktop-linux", Reference, CancellationToken.None));
            foreach (var line in await File.ReadAllLinesAsync(calls))
            {
                using var call = JsonDocument.Parse(line); Assert.False(call.RootElement.GetProperty("hasProjectPassword").GetBoolean());
                var argv = call.RootElement.GetProperty("args").EnumerateArray().Select(value => value.GetString()).ToArray();
                Assert.DoesNotContain("use", argv); Assert.DoesNotContain("pull", argv);
                if (argv.Contains("image")) Assert.Equal(new[] { "--context", "desktop-linux" }, argv.Take(2));
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
