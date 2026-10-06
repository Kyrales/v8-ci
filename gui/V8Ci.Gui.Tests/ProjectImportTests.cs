using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace V8Ci.Gui.Tests;

public sealed class ProjectImportTests
{
    [Fact]
    public async Task BuildParametersCopyRebasesSeedAndClearsSecretsAndOutputImageName()
    {
        await WithProjects(async(source,target,current)=>
        {
            var stateRoot=Path.Combine(Path.GetDirectoryName(source)!,"gui-state");
            var buildRoot=Path.Combine(stateRoot,"build-environments");
            var sourceDocuments=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(source),CancellationToken.None);
            var sourceParameters=await EnvironmentWorkspace.LoadAsync(sourceDocuments,buildRoot,CancellationToken.None);
            sourceParameters.Set("ONEC_VERSION",EnvValueKind.Value,"8.5.1.1522");
            sourceParameters.Set("BASE_IB_PATH",EnvValueKind.Value,Path.Combine(source,"seed","base.dt"));
            sourceParameters.Set("CI_PROJECT_NAME",EnvValueKind.Value,"old_project");
            sourceParameters.Set("CI_IMAGE_NAME",EnvValueKind.Value,"source-ci");
            sourceParameters.Set("ServerPassword1C",EnvValueKind.SecretReference,"copy-private-canary");
            sourceParameters.Set("UNCLASSIFIED",EnvValueKind.Value,"another-private-canary");
            Assert.True((await new SaveCoordinator(Path.Combine(stateRoot,"backups")).SaveAsync(sourceDocuments,new HashSet<string>(),CancellationToken.None)).Success);
            var sourceBytes=await File.ReadAllBytesAsync(sourceParameters.ProtectedPath);
            var draft=await new ProjectImport(stateRoot,buildEnvironmentRoot:buildRoot).PrepareAsync(source,target,current,CancellationToken.None);
            var targetParameters=await EnvironmentWorkspace.LoadAsync(draft.Documents,buildRoot,CancellationToken.None);
            Assert.Equal("8.5.1.1522",targetParameters.ReadValue("ONEC_VERSION"));
            Assert.Equal(Path.Combine(target.RepositoryPath,"seed","base.dt"),targetParameters.ReadValue("BASE_IB_PATH"));
            Assert.Equal("target",targetParameters.ReadValue("CI_PROJECT_NAME"));
            Assert.Null(targetParameters.ReadValue("CI_IMAGE_NAME"));Assert.Null(targetParameters.ReadValue("ServerPassword1C"));Assert.Null(targetParameters.ReadValue("UNCLASSIFIED"));
            Assert.Contains("ServerPassword1C",draft.RequiredVariables);Assert.Contains("CI_IMAGE_NAME",draft.RequiredVariables);
            Assert.DoesNotContain("canary",string.Join("\n",draft.Documents.Documents.Select(file=>file.Draft)));
            Assert.Equal(sourceBytes,await File.ReadAllBytesAsync(sourceParameters.ProtectedPath));
        });
    }
    [Fact]
    public async Task ImportRebasesInternalAbsoluteAndRelativePaths()
    {
        await WithProjects(async (source, target, current) =>
        {
            var sourceRunner = Path.Combine(source, "config", "v8project.yaml");
            Directory.CreateDirectory(Path.GetDirectoryName(sourceRunner)!);
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\nproject: config/v8project.yaml\ninfobase: {type: file}\npipelines: {}\n");
            var absolute = Path.Combine(source, "src").Replace('\\', '/');
            await File.WriteAllTextAsync(sourceRunner, "# retained comment\nworkPath: ../build\nsource-set:\n  - name: main\n    path: '" + absolute + "'\n");
            var draft = await new ProjectImport(Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state")).PrepareAsync(source, target, current, CancellationToken.None);
            var runner = draft.Documents.Get(Path.Combine(target.RepositoryPath, "config", "v8project.yaml"));
            Assert.Contains("# retained comment", runner.Draft);
            var form = new ConfigurationForm(draft.Documents, runner.Path, "runner");
            var path = form.ReadValue(["source-set", "0", "path"])!.GetValue<string>();
            Assert.Equal(Path.Combine(target.RepositoryPath, "src"), Path.GetFullPath(path, Path.GetDirectoryName(runner.Path)!));
            Assert.Equal(Path.Combine(target.RepositoryPath, "build"), Path.GetFullPath(form.ReadValue(["workPath"])!.GetValue<string>(), Path.GetDirectoryName(runner.Path)!));
            Assert.False(File.Exists(runner.Path));
        });
    }

    [Fact]
    public async Task ExternalOwnerMappingRebasesRunnerAndLinkedVaTogether()
    {
        await WithProjects(async (source, target, current) =>
        {
            var external = Path.Combine(Path.GetDirectoryName(source)!, "external-config"); Directory.CreateDirectory(external);
            var runner = Path.Combine(external, "runner.yaml");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\nproject: '" + runner.Replace('\\', '/') + "'\ninfobase: {type: file}\npipelines: {}\n");
            await File.WriteAllTextAsync(runner, "workPath: build\ntests:\n  va:\n    params_path: settings.json\n");
            await File.WriteAllTextAsync(Path.Combine(external, "settings.json"), "{\"Version\":\"1.2.041.1\"}");
            var importer = new ProjectImport(Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state"));
            var pending = await importer.PrepareAsync(source, target, current, CancellationToken.None);
            Assert.DoesNotContain(pending.Documents.Documents, document => document.Path.StartsWith(external, StringComparison.OrdinalIgnoreCase));
            var mapped = Path.Combine(target.RepositoryPath, "ci-config");
            var draft = await importer.PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { DirectoryMappings = new Dictionary<string, string> { [external] = mapped } });
            Assert.Empty(draft.UnresolvedPaths);
            Assert.Contains(Path.Combine(mapped, "runner.yaml"), draft.CopiedFiles);
            Assert.Contains(Path.Combine(mapped, "settings.json"), draft.CopiedFiles);
            Assert.Equal(Path.Combine(mapped, "runner.yaml"), Path.GetFullPath(draft.Documents.ReadYamlScalar(draft.Documents.ConfigurationPath, ["project"])!, target.RepositoryPath));
            var settings = draft.Documents.Get(Path.Combine(mapped, "settings.json")); Assert.Contains("1.2.041.1", settings.Draft);
            Assert.False(File.Exists(settings.Path));
            Assert.Equal("{\"Version\":\"1.2.041.1\"}", await File.ReadAllTextAsync(Path.Combine(external, "settings.json")));
        });
    }

    [Fact]
    public async Task MappingCannotOverwriteTheSourceAndReviewedHashMustMatch()
    {
        await WithProjects(async (source, target, current) =>
        {
            var importer = new ProjectImport(Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => importer.PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { DirectoryMappings = new Dictionary<string, string> { [source] = source } }));
            var file = Path.Combine(source, "v8project.yaml");
            await File.WriteAllTextAsync(file, "workPath: build\ncustom: safe-reviewed-value\n");
            var pending = await importer.PrepareAsync(source, target, current, CancellationToken.None);
            var review = Assert.Single(pending.DocumentReviews, entry => entry.SourcePath == file);
            var approved = await importer.PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { ReviewedDocumentHashes = new Dictionary<string, string> { [file] = review.ContentHash } });
            Assert.Empty(approved.UnresolvedPaths);
            Assert.Contains("safe-reviewed-value", approved.Documents.Get(Path.Combine(target.RepositoryPath, "v8project.yaml")).Draft);
            await File.AppendAllTextAsync(file, "changed: hidden-secret-canary\n");
            var stale = await importer.PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { ReviewedDocumentHashes = new Dictionary<string, string> { [file] = review.ContentHash } });
            Assert.NotEmpty(stale.UnresolvedPaths); Assert.DoesNotContain("hidden-secret-canary", string.Join("\n", stale.Documents.Documents.Select(doc => doc.Draft)));
        });
    }

    [Fact]
    public async Task ExplicitExternalPathChoiceKeepsTheResolvedPathAfterOwnerChanges()
    {
        await WithProjects(async (source, target, current) =>
        {
            var external = Path.Combine(Path.GetDirectoryName(source)!, "shared-tools"); Directory.CreateDirectory(external);
            var owner = Path.Combine(source, "deep", "config"); Directory.CreateDirectory(owner);
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\nproject: deep/config/runner.yaml\ninfobase: {type: file}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(owner, "runner.yaml"), "workPath: build\ntools:\n  edt_cli:\n    path: '../../../shared-tools'\n");
            var importer = new ProjectImport(Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state"));
            var mappedOwner = Path.Combine(target.RepositoryPath, "different-owner");
            var draft = await importer.PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { DirectoryMappings = new Dictionary<string, string> { [owner] = mappedOwner }, KeepExternalPaths = new HashSet<string> { external } });
            Assert.Empty(draft.UnresolvedPaths);
            Assert.Equal(external, new ConfigurationForm(draft.Documents, Path.Combine(mappedOwner, "runner.yaml"), "runner").ReadValue(["tools", "edt_cli", "path"])!.GetValue<string>());
            Assert.False(File.Exists(Path.Combine(mappedOwner, "runner.yaml")));
        });
    }

    [Fact]
    public async Task ExistingTargetEnvSelectionCannotWriteBackToSource()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var sharedEnv = Path.Combine(source, ".env");
            await File.WriteAllTextAsync(sharedEnv, "IB_PASSWORD=source-env-canary\n");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\ninfobase: {type: file, password: '${IB_PASSWORD}'}\npipelines: {}\n");
            var currentEnv = await EnvironmentWorkspace.LoadAsync(current, Path.Combine(stateRoot, "environment"), CancellationToken.None);
            await currentEnv.UsePlainFileAsync(sharedEnv, CancellationToken.None);
            Assert.True((await new SaveCoordinator(Path.Combine(stateRoot, "backups")).SaveAsync(current, new HashSet<string>(), CancellationToken.None)).Success);
            var original = await File.ReadAllBytesAsync(sharedEnv);
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            foreach (var document in draft.Documents.Documents.Where(document => document.NeedsDiffApproval)) draft.Documents.ApproveRewrite(document.Path, document.DraftHash);
            var saved = await new SaveCoordinator(Path.Combine(stateRoot, "backups")).SaveAsync(draft.Documents, new HashSet<string>(), CancellationToken.None);
            Assert.True(saved.Success, string.Join("\n", saved.Diagnostics));
            Assert.Equal(original, await File.ReadAllBytesAsync(sharedEnv));
            var importedEnv = await EnvironmentWorkspace.LoadAsync(draft.Documents, Path.Combine(stateRoot, "environment"), CancellationToken.None);
            Assert.Equal(EnvironmentSource.Protected, importedEnv.Source);
            Assert.Equal(EnvValueKind.Unset, Assert.Single(importedEnv.Current.Entries, entry => entry.Name == "IB_PASSWORD").Kind);
        });
    }

    [Fact]
    public async Task ExternalPathsRequireMapping()
    {
        await WithProjects(async (source, target, current) =>
        {
            var external = Path.Combine(Path.GetDirectoryName(source)!, "external-tools"); Directory.CreateDirectory(external);
            await File.WriteAllTextAsync(Path.Combine(source, "v8project.yaml"), "workPath: build\ntools:\n  edt_cli:\n    path: '" + external.Replace('\\', '/') + "'\n");
            var draft = await new ProjectImport(Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state")).PrepareAsync(source, target, current, CancellationToken.None);
            Assert.NotEmpty(draft.UnresolvedPaths); Assert.False(draft.Documents.CanExecute);
        });
    }

    [Fact]
    public async Task SecretsAndTrustNotCopied()
    {
        await WithProjects(async (source, target, current) =>
        {
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\ninfobase: {type: file, password: 'literal-secret-canary'}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(source, ".env"), "CI_IMAGE=example/project:tag\nIB_PASSWORD=env-secret-canary\nUNKNOWN=unknown-env-canary\n");
            await File.WriteAllTextAsync(Path.Combine(source, "host-policy.yaml"), "allowed_env: [IB_PASSWORD]\n");
            var draft = await new ProjectImport(Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state")).PrepareAsync(source, target, current, CancellationToken.None);
            var texts = string.Join("\n", draft.Documents.Documents.Select(file => file.Draft));
            Assert.DoesNotContain("literal-secret-canary", texts); Assert.DoesNotContain("env-secret-canary", texts);
            Assert.DoesNotContain("unknown-env-canary", texts); Assert.Empty(draft.SecretValues);
            Assert.Contains("${", draft.Documents.Get(draft.Documents.ConfigurationPath).Draft);
            Assert.Contains(draft.ExcludedFiles, path => path.EndsWith("host-policy.yaml", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public async Task ResourceCollisionBlocksExecute()
    {
        await WithProjects(async (source, target, current) =>
        {
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: 'example/source:tag'}\ninfobase: {type: file}\npipelines: {}\n");
            var draft = await new ProjectImport(Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state")).PrepareAsync(source, target, current, CancellationToken.None);
            Assert.NotEmpty(draft.ResourceCollisions); Assert.False(draft.Documents.CanExecute);
            foreach (var document in draft.Documents.Documents.Where(file => file.NeedsDiffApproval)) draft.Documents.ApproveRewrite(document.Path, document.DraftHash);
            var save = await new SaveCoordinator(Path.Combine(target.RepositoryPath, "backups")).SaveAsync(draft.Documents, new HashSet<string>(), CancellationToken.None);
            Assert.True(save.Success, string.Join("\n", save.Diagnostics));
            Assert.False(draft.Documents.CanExecute);
        });
    }

    [Fact]
    public async Task SourceIsReadOnlyAndUnknownFieldsRequireReview()
    {
        await WithProjects(async (source, target, current) =>
        {
            var path = Path.Combine(source, "v8project.yaml");
            await File.WriteAllTextAsync(path, "workPath: build\nunknown:\n  path: 'C:/external/unknown-secret-canary'\n");
            var before = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToDictionary(file => file, File.ReadAllBytes);
            var draft = await new ProjectImport(Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state")).PrepareAsync(source, target, current, CancellationToken.None);
            Assert.NotEmpty(draft.UnresolvedPaths);
            Assert.DoesNotContain("unknown-secret-canary", string.Join("\n", draft.Documents.Documents.Select(file => file.Draft)));
            foreach (var entry in before) Assert.Equal(entry.Value, await File.ReadAllBytesAsync(entry.Key));
            Assert.Equal(before.Keys.Order(), Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order());
        });
    }

    [Theory]
    [InlineData("v8project.yaml", false, false)]
    [InlineData("v8project.yaml", true, false)]
    [InlineData("v8project.local.yaml", false, false)]
    [InlineData("v8project.local.yaml", true, false)]
    [InlineData("v8project.local.yaml", false, true)]
    [InlineData("v8project.local.yaml", true, true)]
    public async Task RunnerDatabaseNameRequiresRenameOrSharedChoice(string filename, bool shared, bool named)
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            await File.WriteAllTextAsync(Path.Combine(source, filename), named ? "infobases:\n  tests:\n    dbms:\n      name: source_db\n" : "infobase:\n  dbms:\n    name: source_db\n");
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            var guard = draft.Documents.ImportGuard!;
            var issue = Assert.Single(guard.Restrictions, item => item.Kind == "resource" && item.Keys.SequenceEqual(named ? new[] { "infobases", "tests", "dbms", "name" } : new[] { "infobase", "dbms", "name" }));
            Assert.True(guard.IsBlocked);
            if (shared) guard.AcknowledgeSharedResource(issue.Label);
            else draft.Documents.SetYamlValue(issue.DocumentPath, issue.Keys, "target_db");
            Assert.False(guard.IsBlocked);
            foreach (var file in draft.Documents.Documents.Where(file => file.NeedsDiffApproval)) draft.Documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(stateRoot, "backups")).SaveAsync(draft.Documents, new HashSet<string>(), CancellationToken.None)).Success);
            var reloaded = await DocumentSet.LoadAsync(target, CancellationToken.None);
            var reloadedGuard = await ImportGuard.LoadAsync(reloaded, stateRoot, CancellationToken.None);
            Assert.False(reloadedGuard.IsBlocked);
            if (!shared)
            {
                reloaded.SetYamlValue(issue.DocumentPath, issue.Keys, "source_db");
                Assert.True(reloadedGuard.IsBlocked);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageCopiesFromSelectedSourceEnvironmentWithoutSecrets(bool plainFile)
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var environmentRoot = Path.Combine(stateRoot, "environment");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '${CI_IMAGE}'}\ninfobase: {type: file}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(source, ".env"), "CI_IMAGE=registry.example/stale:tag\n");
            var sourceDocuments = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(source), CancellationToken.None);
            var sourceEnv = await EnvironmentWorkspace.LoadAsync(sourceDocuments, environmentRoot, CancellationToken.None);
            var external = Path.Combine(Path.GetDirectoryName(source)!, "selected.env");
            if (plainFile)
            {
                await File.WriteAllTextAsync(external, "CI_IMAGE=registry.example/selected:tag\nPASSWORD=selected-secret-canary\n");
                await sourceEnv.UsePlainFileAsync(external, CancellationToken.None);
            }
            else
            {
                sourceEnv.UseProtected();
                sourceEnv.Set("CI_IMAGE", EnvValueKind.Value, "registry.example/selected:tag");
                sourceEnv.Set("PASSWORD", EnvValueKind.SecretReference, "selected-secret-canary");
            }
            foreach (var file in sourceDocuments.Documents.Where(file => file.NeedsDiffApproval)) sourceDocuments.ApproveRewrite(file.Path, file.DraftHash);
            var saved = await new SaveCoordinator(Path.Combine(stateRoot, "source-backups")).SaveAsync(sourceDocuments,
                sourceEnv.PlaintextChangesRequiringConsent.ToHashSet(StringComparer.OrdinalIgnoreCase), CancellationToken.None);
            Assert.True(saved.Success, string.Join("\n", saved.Diagnostics));
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            var targetEnv = await EnvironmentWorkspace.LoadAsync(draft.Documents, environmentRoot, CancellationToken.None);
            Assert.Equal("registry.example/selected:tag", targetEnv.ReadValue("CI_IMAGE"));
            Assert.Null(targetEnv.ReadValue("PASSWORD"));
            Assert.DoesNotContain("selected-secret-canary", string.Join("\n", draft.Documents.Documents.Select(file => file.Draft)));
            Assert.Contains(sourceEnv.ProtectedPath, draft.SourceHashes.Keys);
            if (plainFile) Assert.Contains(external, draft.SourceHashes.Keys);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnvImageRequiresRenameOrExplicitSharedChoiceAndSurvivesReload(bool shared)
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '${CI_IMAGE}'}\ninfobase: {type: file}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(source, ".env"), "CI_IMAGE=registry.example/source:tag\n");
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            var guard = draft.Documents.ImportGuard!;
            Assert.True(guard.IsBlocked);
            var issue = Assert.Single(guard.Restrictions, issue => issue.Kind == "resource");
            var env = await EnvironmentWorkspace.LoadAsync(draft.Documents, Path.Combine(stateRoot, "environment"), CancellationToken.None);
            Assert.Equal("registry.example/source:tag", env.ReadValue("CI_IMAGE"));
            if (shared) guard.AcknowledgeSharedResource(issue.Label);
            else env.Set("CI_IMAGE", EnvValueKind.Value, "registry.example/target:tag");
            Assert.False(guard.IsBlocked);
            foreach (var document in draft.Documents.Documents.Where(file => file.NeedsDiffApproval)) draft.Documents.ApproveRewrite(document.Path, document.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(stateRoot, "backups")).SaveAsync(draft.Documents, new HashSet<string>(), CancellationToken.None)).Success);
            var reloaded = await DocumentSet.LoadAsync(target, CancellationToken.None);
            var reloadedGuard = await ImportGuard.LoadAsync(reloaded, stateRoot, CancellationToken.None);
            Assert.False(reloadedGuard.IsBlocked);
            var reloadedEnv = await EnvironmentWorkspace.LoadAsync(reloaded, Path.Combine(stateRoot, "environment"), CancellationToken.None);
            reloadedEnv.Set("CI_IMAGE", EnvValueKind.Unset, null);
            Assert.True(reloadedGuard.IsBlocked);
            Assert.Throws<InvalidOperationException>(() => reloadedGuard.AcknowledgeSharedResource(issue.Label));
            Assert.Equal("CI_IMAGE=registry.example/source:tag\n", await File.ReadAllTextAsync(Path.Combine(source, ".env")));
        });
    }

    [Fact]
    public async Task CompoundImageReferencesResolveAgainstCopiedEnvironment()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '${REGISTRY}/project:${TAG}'}\ninfobase: {type: file}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(source, ".env"), "REGISTRY=registry.example\nTAG=release-1\nPASSWORD=never-copy-canary\n");
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            var env = await EnvironmentWorkspace.LoadAsync(draft.Documents, Path.Combine(stateRoot, "environment"), CancellationToken.None);
            Assert.Equal("registry.example", env.ReadValue("REGISTRY"));
            Assert.Equal("release-1", env.ReadValue("TAG"));
            Assert.Null(env.ReadValue("PASSWORD"));
            Assert.True(draft.Documents.ImportGuard!.IsBlocked);
            env.Set("TAG", EnvValueKind.Value, "release-2");
            Assert.False(draft.Documents.ImportGuard.IsBlocked);
            env.Set("REGISTRY", EnvValueKind.Unset, null);
            Assert.True(draft.Documents.ImportGuard.IsBlocked);
        });
    }

    [Theory]
    [InlineData("{\"Version\":1,\"Restrictions\":null}")]
    [InlineData("{\"Version\":1,\"Restrictions\":[null]}")]
    [InlineData("{\"Version\":1,\"Restrictions\":[{\"Kind\":\"hidden-review\"}]}")]
    public async Task MalformedImportStateNeverAllowsExecution(string malformed)
    {
        await WithProjects(async (source, target, current) =>
        {
            var draft = await new ProjectImport(Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state")).PrepareAsync(source, target, current, CancellationToken.None);
            var metadata = Assert.Single(draft.Documents.Documents, file => file.Role == DocumentRole.ImportPreferences);
            draft.Documents.SetDraft(metadata.Path, malformed);
            Assert.True(draft.Documents.ImportGuard!.IsBlocked);
        });
    }

    [Fact]
    public async Task ImageVariableAlsoUsedAsCredentialIsNotCopied()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '${SHARED_VALUE}'}\ninfobase: {type: file, password: '${SHARED_VALUE}'}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(source, ".env"), "SHARED_VALUE=credential-image-canary\n");
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            var env = await EnvironmentWorkspace.LoadAsync(draft.Documents, Path.Combine(stateRoot, "environment"), CancellationToken.None);
            Assert.Null(env.ReadValue("SHARED_VALUE"));
            Assert.DoesNotContain("credential-image-canary", string.Join("\n", draft.Documents.Documents.Select(file => file.Draft)));
            Assert.Contains("SHARED_VALUE", draft.RequiredVariables);
            Assert.True(draft.Documents.ImportGuard!.IsBlocked);
        });
    }

    [Fact]
    public async Task SelectedTestFormatIsDraftOnlyAndRestoredFromImportPacket()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var sourceSettings = Path.Combine(source, "settings.json");
            await File.WriteAllTextAsync(Path.Combine(source, "v8project.yaml"), "workPath: build\ntests:\n  va:\n    params_path: settings.json\n");
            await File.WriteAllTextAsync(sourceSettings, "{}");
            var before = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { TestSettingsFormats = new Dictionary<string, string> { [sourceSettings] = "vanessa" } });
            var destination = Path.Combine(target.RepositoryPath, "settings.json");
            Assert.Empty(draft.UnresolvedPaths);
            Assert.Equal("vanessa", draft.Documents.GetFormat(draft.Documents.Get(destination)));
            Assert.False(Directory.Exists(stateRoot));
            Assert.False(File.Exists(destination));
            foreach (var document in draft.Documents.Documents.Where(file => file.NeedsDiffApproval)) draft.Documents.ApproveRewrite(document.Path, document.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(stateRoot, "backups")).SaveAsync(draft.Documents, new HashSet<string>(), CancellationToken.None)).Success);
            var reloaded = await DocumentSet.LoadAsync(target, CancellationToken.None);
            await ImportGuard.LoadAsync(reloaded, stateRoot, CancellationToken.None);
            Assert.Equal("vanessa", reloaded.GetFormat(reloaded.Get(destination)));
            foreach (var entry in before) Assert.Equal(entry.Value, await File.ReadAllBytesAsync(entry.Key));
            Assert.Equal(before.Keys.Order(), Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order());
        });
    }

    [Fact]
    public async Task ExternalConfigurationRootUsesExplicitOwnerMapping()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var external = Path.Combine(Path.GetDirectoryName(source)!, "external-main");
            Directory.CreateDirectory(external);
            var main = Path.Combine(external, "ci.yaml");
            var runner = Path.Combine(external, "runner.yaml");
            await File.WriteAllTextAsync(main, "version: 2\nproject: runner.yaml\ninfobase: {type: file}\npipelines: {}\n");
            await File.WriteAllTextAsync(runner, "workPath: '../source/build'\n");
            var before = new[] { main, runner }.ToDictionary(path => path, File.ReadAllBytes);
            var destination = Path.Combine(target.RepositoryPath, "ci");
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { SourceConfigurationPath = main, DirectoryMappings = new Dictionary<string, string> { [external] = destination } });
            Assert.Empty(draft.UnresolvedPaths);
            Assert.Equal(Path.Combine(destination, "runner.yaml"), Path.GetFullPath(draft.Documents.ReadYamlScalar(draft.Documents.ConfigurationPath, ["project"])!, target.RepositoryPath));
            var copiedRunner = draft.Documents.Get(Path.Combine(destination, "runner.yaml"));
            Assert.Equal(Path.Combine(target.RepositoryPath, "build"), Path.GetFullPath(new ConfigurationForm(draft.Documents, copiedRunner.Path, "runner").ReadValue(["workPath"])!.GetValue<string>(), destination));
            Assert.False(Directory.Exists(destination));
            Assert.False(Directory.Exists(stateRoot));
            foreach (var entry in before) Assert.Equal(entry.Value, await File.ReadAllBytesAsync(entry.Key));
        });
    }

    [Fact]
    public async Task ShellPreparesWithoutReplacingCurrentAndAppliesTargetPolicy()
    {
        await WithProjects(async (source, target, _) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "shell-state");
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(stateRoot, "backups")), Path.Combine(stateRoot, "environment"), operations: new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(stateRoot, "operations")));
            Assert.True(await shell.SelectProjectAsync(target, CancellationToken.None));
            var current = shell.Documents;
            var prepared = await shell.PrepareImportAsync(source, new(), CancellationToken.None);
            Assert.NotNull(prepared);
            Assert.Same(current, shell.Documents);
            Assert.False(File.Exists(Path.Combine(target.RepositoryPath, "v8ci.yaml")));
            Assert.True(await shell.ApplyImportAsync(prepared, CancellationToken.None));
            Assert.Same(prepared.Documents, shell.Documents);
            Assert.Equal(target.RepositoryPath, shell.RepositoryPath);
            Assert.NotNull(shell.EnvironmentSettings);
            Assert.NotNull(shell.PolicySettings);
            Assert.False(shell.PolicySettings.IsTrusted);
            Assert.True(shell.Documents!.IsDirty);
            Assert.False(File.Exists(Path.Combine(target.RepositoryPath, "v8ci.yaml")));
        });
    }

    [Fact]
    public async Task ShellRejectsStaleImportAndHonorsDirtyCancel()
    {
        await WithProjects(async (source, target, _) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "shell-state");
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(stateRoot, "backups")), Path.Combine(stateRoot, "environment"), operations: new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(stateRoot, "operations")));
            Assert.True(await shell.SelectProjectAsync(target, CancellationToken.None));
            var prepared = await shell.PrepareImportAsync(source, new(), CancellationToken.None);
            Assert.NotNull(prepared);
            var current = shell.Documents!;
            current.SetDraft(current.ConfigurationPath, "version: 2\ninfobase: {type: file}\npipelines: {changed: []}\n");
            Assert.False(await shell.ApplyImportAsync(prepared, CancellationToken.None));
            Assert.Same(current, shell.Documents);
            var choices = 0;
            shell.ResolveDirty = (_, _) => { choices++; return Task.FromResult(DirtySwitchChoice.Cancel); };
            Assert.Null(await shell.PrepareImportAsync(source, new(), CancellationToken.None));
            Assert.Equal(1, choices);
            Assert.Contains("changed", current.Get(current.ConfigurationPath).Draft);
        });
    }

    [Fact]
    public async Task ImportWindowModelInvalidatesPreviewWhenSourceChanges()
    {
        await WithProjects(async (source, target, _) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "shell-state");
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(stateRoot, "backups")), Path.Combine(stateRoot, "environment"), operations: new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(stateRoot, "operations")));
            Assert.True(await shell.SelectProjectAsync(target, CancellationToken.None));
            var model = new ImportSettingsViewModel(shell) { SourceRepository = source };
            Assert.True(await model.PrepareAsync(CancellationToken.None));
            Assert.True(model.CanApply);
            Assert.NotEmpty(model.Reviews);
            model.SourceRepository = target.RepositoryPath;
            Assert.False(model.CanApply);
            Assert.False(await model.ApplyAsync(CancellationToken.None));
            Assert.False(File.Exists(Path.Combine(target.RepositoryPath, "v8ci.yaml")));
        });
    }

    [Fact]
    public async Task ShellReloadPreservesImportedResourceRestrictions()
    {
        await WithProjects(async (source, target, _) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "shell-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: '${CI_IMAGE}'}\ninfobase: {type: file}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(source, ".env"), "CI_IMAGE=registry.example/source:tag\n");
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(stateRoot, "backups")), Path.Combine(stateRoot, "environment"), operations: new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(stateRoot, "operations")));
            Assert.True(await shell.SelectProjectAsync(target, CancellationToken.None));
            var prepared = await shell.PrepareImportAsync(source, new(), CancellationToken.None);
            Assert.NotNull(prepared);
            Assert.True(await shell.ApplyImportAsync(prepared, CancellationToken.None));
            foreach (var file in shell.Documents!.Documents.Where(file => file.NeedsDiffApproval)) shell.Documents.ApproveRewrite(file.Path, file.DraftHash);
            Assert.True(await shell.SaveDocumentsAsync(CancellationToken.None));
            Assert.True(await shell.ReloadDocumentsAsync(CancellationToken.None));
            Assert.NotNull(shell.Documents.ImportGuard);
            Assert.True(shell.Documents.ImportGuard.IsBlocked);
            Assert.NotEmpty(shell.ImportDiagnostics);
            Assert.Equal("registry.example/source:tag", shell.EnvironmentSettings!.ReadValue("CI_IMAGE"));
            shell.EnvironmentSettings.Set("CI_IMAGE", EnvValueKind.Value, "registry.example/target:tag");
            Assert.False(shell.Documents.ImportGuard.IsBlocked);
            Assert.Empty(shell.ImportDiagnostics);
        });
    }

    [Fact]
    public async Task ReviewedDockerRecipesCopyAsOneDraftPacketWithoutContextOrSecrets()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var recipe = Path.Combine(source, ".v8-ci", "docker");
            Directory.CreateDirectory(Path.Combine(recipe, "scripts"));
            Directory.CreateDirectory(Path.Combine(recipe, "context"));
            var files = new Dictionary<string, string>
            {
                [Path.Combine(recipe, "Dockerfile")] = "# recipe comment\nFROM example/base:1\nCOPY scripts /tools\n",
                [Path.Combine(recipe, ".dockerignore")] = "# ignore comment\n.env\n*.lic\n",
                [Path.Combine(recipe, "scripts", "build.ps1")] = "# reviewed script\nWrite-Output 'build'\n",
                [Path.Combine(recipe, "build.env")] = "ONEC_VERSION=8.5.1.1522\n"
            };
            foreach (var entry in files) await File.WriteAllTextAsync(entry.Key, entry.Value);
            await File.WriteAllTextAsync(Path.Combine(recipe, "context", "secret.lic"), "context-license-canary");
            var importer = new ProjectImport(stateRoot);
            var pending = await importer.PrepareAsync(source, target, current, CancellationToken.None);
            Assert.DoesNotContain(pending.CopiedFiles, path => path.EndsWith("Dockerfile", StringComparison.Ordinal));
            foreach (var entry in files) Assert.Contains(pending.DocumentReviews, review => review.SourcePath == entry.Key);
            var reviewed = pending.DocumentReviews.Where(review => files.ContainsKey(review.SourcePath)).ToDictionary(review => review.SourcePath, review => review.ContentHash);
            var draft = await importer.PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { ReviewedDocumentHashes = reviewed });
            foreach (var entry in files)
            {
                var destination = Path.Combine(target.RepositoryPath, Path.GetRelativePath(source, entry.Key));
                Assert.Contains(destination, draft.CopiedFiles);
                var document = draft.Documents.Get(destination);
                Assert.Equal(entry.Value, document.Draft);
                Assert.True(document.IsSyntaxValid);
                Assert.DoesNotContain(entry.Value.Trim(), (await draft.Documents.ReadExternalComparisonAsync(destination, CancellationToken.None)).DraftText);
                Assert.False(File.Exists(destination));
                Assert.Equal(entry.Value, await File.ReadAllTextAsync(entry.Key));
            }
            Assert.DoesNotContain("context-license-canary", string.Join("\n", draft.Documents.Documents.Select(file => file.Draft)));
            foreach (var document in draft.Documents.Documents.Where(file => file.NeedsDiffApproval)) draft.Documents.ApproveRewrite(document.Path, document.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(stateRoot, "backups")).SaveAsync(draft.Documents, new HashSet<string>(), CancellationToken.None)).Success);
            var reloaded = await DocumentSet.LoadAsync(target, CancellationToken.None);
            await ImportGuard.LoadAsync(reloaded, stateRoot, CancellationToken.None);
            foreach (var entry in files)
            {
                var destination = Path.Combine(target.RepositoryPath, Path.GetRelativePath(source, entry.Key));
                Assert.Equal(entry.Value, reloaded.Get(destination).Draft);
                Assert.DoesNotContain(entry.Value.Trim(), (await reloaded.ReadExternalComparisonAsync(destination, CancellationToken.None)).DiskText);
            }
            Assert.False(Directory.Exists(Path.Combine(target.RepositoryPath, ".v8-ci", "docker", "context")));
        });
    }

    [Theory]
    [InlineData("v8ci.yaml")]
    [InlineData(".env")]
    public async Task SourceChangedAfterPreparationCannotApply(string changedFile)
    {
        await WithProjects(async (source, target, _) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "shell-state");
            await File.WriteAllTextAsync(Path.Combine(source, ".env"), "PASSWORD=source-canary\n");
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(stateRoot, "backups")), Path.Combine(stateRoot, "environment"), operations: new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(stateRoot, "operations")));
            Assert.True(await shell.SelectProjectAsync(target, CancellationToken.None));
            var current = shell.Documents;
            var prepared = await shell.PrepareImportAsync(source, new(), CancellationToken.None);
            Assert.NotNull(prepared);
            await File.AppendAllTextAsync(Path.Combine(source, changedFile), "# changed\n");
            Assert.False(await shell.ApplyImportAsync(prepared, CancellationToken.None));
            Assert.Same(current, shell.Documents);
            Assert.False(File.Exists(Path.Combine(target.RepositoryPath, "v8ci.yaml")));
        });
    }

    [Fact]
    public async Task DockerSettingsRebaseInternalPathsAndRequireImageChoice()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var settings = Path.Combine(source, ".v8-ci", "gui", "docker.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            var dockerfile = Path.Combine(source, ".v8-ci", "docker", "Dockerfile");
            Directory.CreateDirectory(Path.GetDirectoryName(dockerfile)!);
            await File.WriteAllTextAsync(dockerfile, "FROM example/base:1\n");
            var buildEnv = Path.Combine(source, ".v8-ci", "docker", "build.env");
            await File.WriteAllTextAsync(buildEnv, "ONEC_VERSION=8.5.1.1522\n");
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1, mode = "dockerfile", registry = "registry.example", repository = "source-project", tag = "release",
                dockerfilePath = dockerfile, contextPath = ".v8-ci/docker/context", buildEnvPath = ".v8-ci/docker/build.env",
                appliedImages = new[] { new { configuration = Path.Combine(source, "v8ci.yaml"), profile = "ci",
                    reference = "registry.example/source-project:release", context = "source-context", endpoint = "tcp://source-host:2376", imageId = "sha256:" + new string('a', 64) } }
            });
            await File.WriteAllTextAsync(settings, json);
            var importer = new ProjectImport(stateRoot);
            var pending = await importer.PrepareAsync(source, target, current, CancellationToken.None);
            var reviewedRecipes = pending.DocumentReviews.Where(entry => entry.SourcePath == dockerfile || entry.SourcePath == buildEnv).ToDictionary(entry => entry.SourcePath, entry => entry.ContentHash);
            var draft = await importer.PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { ReviewedDocumentHashes = reviewedRecipes });
            Assert.Empty(draft.UnresolvedPaths);
            var destination = Path.Combine(target.RepositoryPath, ".v8-ci", "gui", "docker.json");
            Assert.Contains(destination, draft.CopiedFiles);
            Assert.Null(System.Text.Json.Nodes.JsonNode.Parse(draft.Documents.Get(destination).Draft)!["appliedImages"]);
            var form = new ConfigurationForm(draft.Documents, destination, "docker-settings");
            Assert.Equal(Path.Combine(target.RepositoryPath, ".v8-ci", "docker", "Dockerfile"), Path.GetFullPath(form.ReadValue(["dockerfilePath"])!.GetValue<string>(), target.RepositoryPath));
            Assert.Equal(Path.Combine(target.RepositoryPath, ".v8-ci", "docker", "context"), Path.GetFullPath(form.ReadValue(["contextPath"])!.GetValue<string>(), target.RepositoryPath));
            Assert.True(draft.Documents.ImportGuard!.IsBlocked);
            form.SetValue(["tag"], System.Text.Json.Nodes.JsonValue.Create("new-release"));
            Assert.False(draft.Documents.ImportGuard.IsBlocked);
            Assert.False(File.Exists(destination));
            Assert.Equal(json, await File.ReadAllTextAsync(settings));
        });
    }

    [Theory]
    [InlineData("pwsh")]
    [InlineData("tools/interpreter.exe")]
    public async Task CustomScriptExecutableAliasIsPreservedAndLocalPathIsRebased(string executable)
    {
        await WithProjects(async (source, target, current) =>
        {
            var settings = Path.Combine(source, ".v8-ci", "gui", "docker.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            var originalExecutable = executable == "pwsh" ? executable : Path.Combine(source, executable);
            await File.WriteAllTextAsync(settings, System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1, mode = "script", script = new { adapter = "custom", executable = originalExecutable }
            }));
            var draft = await new ProjectImport(Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "state"))
                .PrepareAsync(source, target, current, CancellationToken.None);
            Assert.Empty(draft.UnresolvedPaths);
            var destination = Path.Combine(target.RepositoryPath, ".v8-ci", "gui", "docker.json");
            var form = new ConfigurationForm(draft.Documents, destination, "docker-settings");
            var copied = form.ReadValue(["script", "executable"])!.GetValue<string>();
            if (executable == "pwsh") Assert.Equal(executable, copied);
            else Assert.Equal(Path.GetFullPath(executable, target.RepositoryPath), Path.GetFullPath(copied, target.RepositoryPath));
            Assert.Contains(originalExecutable.Replace("\\", "\\\\"), await File.ReadAllTextAsync(settings));
        });
    }

    [Fact]
    public async Task UnknownDockerSettingsAreExcludedUntilExactManualReview()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var settings = Path.Combine(source, ".v8-ci", "gui", "docker.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            await File.WriteAllTextAsync(settings, "{\"version\":1,\"mode\":\"ready\",\"custom\":\"unknown-docker-canary\"}");
            var importer = new ProjectImport(stateRoot);
            var pending = await importer.PrepareAsync(source, target, current, CancellationToken.None);
            Assert.DoesNotContain("unknown-docker-canary", string.Join("\n", pending.Documents.Documents.Select(file => file.Draft)));
            var review = Assert.Single(pending.DocumentReviews, entry => entry.SourcePath == settings);
            var approved = await importer.PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { ReviewedDocumentHashes = new Dictionary<string, string> { [settings] = review.ContentHash } });
            var destination = Path.Combine(target.RepositoryPath, ".v8-ci", "gui", "docker.json");
            Assert.Contains("unknown-docker-canary", approved.Documents.Get(destination).Draft);
            Assert.DoesNotContain("unknown-docker-canary", (await approved.Documents.ReadExternalComparisonAsync(destination, CancellationToken.None)).DraftText);
            await File.AppendAllTextAsync(settings, " ");
            var stale = await importer.PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { ReviewedDocumentHashes = new Dictionary<string, string> { [settings] = review.ContentHash } });
            Assert.DoesNotContain(destination, stale.CopiedFiles);
        });
    }

    [Fact]
    public async Task ImportWindowCanExplicitlyAcceptSharedImageBeforeApplying()
    {
        await WithProjects(async (source, target, _) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "shell-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: 'registry.example/source:tag'}\ninfobase: {type: file}\npipelines: {}\n");
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(stateRoot, "backups")), Path.Combine(stateRoot, "environment"), operations: new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(stateRoot, "operations")));
            Assert.True(await shell.SelectProjectAsync(target, CancellationToken.None));
            var model = new ImportSettingsViewModel(shell) { SourceRepository = source };
            Assert.True(await model.PrepareAsync(CancellationToken.None));
            var choice = Assert.Single(model.ResourceChoices);
            Assert.Equal("registry.example/source:tag", choice.Name);
            Assert.False(choice.Shared);
            choice.Shared = true;
            Assert.True(await model.ApplyAsync(CancellationToken.None));
            Assert.False(shell.Documents!.ImportGuard!.IsBlocked);
            Assert.True(shell.Documents.IsDirty);
            Assert.False(File.Exists(Path.Combine(target.RepositoryPath, "v8ci.yaml")));
        });
    }

    [Fact]
    public async Task FailedSharedSelectionDoesNotAcceptEarlierResources()
    {
        await WithProjects(async (source, target, _) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "shell-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\nexecutor: {type: docker, image: 'registry.example/source:tag'}\ninfobase: {type: file}\npipelines: {}\nnotify:\n  send:\n    telegram:\n      chat_id: '${CHAT_ID}'\n");
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(stateRoot, "backups")), Path.Combine(stateRoot, "environment"), operations: new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(stateRoot, "operations")));
            Assert.True(await shell.SelectProjectAsync(target, CancellationToken.None));
            var model = new ImportSettingsViewModel(shell) { SourceRepository = source };
            Assert.True(await model.PrepareAsync(CancellationToken.None));
            Assert.Equal(2, model.ResourceChoices.Count);
            foreach (var choice in model.ResourceChoices) choice.Shared = true;
            Assert.False(await model.ApplyAsync(CancellationToken.None));
            foreach (var choice in model.ResourceChoices) choice.Shared = false;
            Assert.True(await model.ApplyAsync(CancellationToken.None));
            Assert.All(shell.Documents!.ImportGuard!.Restrictions.Where(issue => issue.Kind == "resource"), issue => Assert.Null(issue.AcceptedHash));
            Assert.True(shell.Documents.ImportGuard.IsBlocked);
        });
    }

    [Fact]
    public async Task ExternalDockerScriptBindingRequiresMappingAndCopiesReviewedScript()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var external = Path.Combine(Path.GetDirectoryName(source)!, "external-recipes"); Directory.CreateDirectory(external);
            var script = Path.Combine(external, "build.ps1"); await File.WriteAllTextAsync(script, "# source reviewed\nWrite-Output 'recipe'\n");
            var settings = Path.Combine(source, ".v8-ci", "gui", "docker.json"); Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            await File.WriteAllTextAsync(settings, System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1, mode = "script", script = new { executable = "pwsh", path = "../external-recipes/build.ps1", cwd = "../external-recipes" }
            }));
            var importer = new ProjectImport(stateRoot);
            var pending = await importer.PrepareAsync(source, target, current, CancellationToken.None);
            Assert.NotEmpty(pending.UnresolvedPaths);
            Assert.DoesNotContain(pending.Documents.Documents, document => document.Path.StartsWith(external, StringComparison.OrdinalIgnoreCase));
            var review = Assert.Single(pending.DocumentReviews, entry => entry.SourcePath == script);
            var mapped = Path.Combine(target.RepositoryPath, ".v8-ci", "docker", "external");
            var draft = await importer.PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { DirectoryMappings = new Dictionary<string, string> { [external] = mapped }, ReviewedDocumentHashes = new Dictionary<string, string> { [script] = review.ContentHash } });
            Assert.Empty(draft.UnresolvedPaths);
            var form = new ConfigurationForm(draft.Documents, Path.Combine(target.RepositoryPath, ".v8-ci", "gui", "docker.json"), "docker-settings");
            Assert.Equal(Path.Combine(mapped, "build.ps1"), Path.GetFullPath(form.ReadValue(["script", "path"])!.GetValue<string>(), target.RepositoryPath));
            Assert.Equal(mapped, Path.GetFullPath(form.ReadValue(["script", "cwd"])!.GetValue<string>(), target.RepositoryPath));
            Assert.Equal("# source reviewed\nWrite-Output 'recipe'\n", draft.Documents.Get(Path.Combine(mapped, "build.ps1")).Draft);
            Assert.False(Directory.Exists(mapped));
            Assert.Equal("# source reviewed\nWrite-Output 'recipe'\n", await File.ReadAllTextAsync(script));
        });
    }

    [Theory]
    [InlineData("vanessa")]
    [InlineData("vanessa-runner")]
    public async Task VaKnownAbsolutePathsRebaseAndRuntimePlaceholdersStayUnchanged(string format)
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var settings = Path.Combine(source, "settings.json");
            await File.WriteAllTextAsync(Path.Combine(source, "v8project.yaml"), "workPath: build\ntests:\n  va:\n    params_path: settings.json\n");
            await File.WriteAllTextAsync(settings, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["КаталогФич"] = Path.Combine(source, "features"), ["ИмяФайлаЛогВыполненияСценариев"] = "$workspaceRoot/build/test.log",
                ["КаталогПроекта"] = ""
            }));
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { TestSettingsFormats = new Dictionary<string, string> { [settings] = format } });
            Assert.Empty(draft.UnresolvedPaths);
            var destination = Path.Combine(target.RepositoryPath, "settings.json");
            var form = new ConfigurationForm(draft.Documents, destination, format);
            Assert.Equal(Path.Combine(target.RepositoryPath, "features"), Path.GetFullPath(form.ReadValue(["КаталогФич"])!.GetValue<string>(), target.RepositoryPath));
            Assert.Equal("$workspaceRoot/build/test.log", form.ReadValue(["ИмяФайлаЛогВыполненияСценариев"])!.GetValue<string>());
            Assert.Equal("", form.ReadValue(["КаталогПроекта"])!.GetValue<string>());
        });
    }

    [Fact]
    public async Task PlainRelativeVaPathNeedsAnExplicitRuntimeBase()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var settings = Path.Combine(source, "config", "settings.json"); Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            await File.WriteAllTextAsync(Path.Combine(source, "v8project.yaml"), "workPath: build\ntests:\n  va:\n    params_path: config/settings.json\n");
            await File.WriteAllTextAsync(settings, "{\"Version\":\"1.2.041.1\",\"КаталогФич\":\"features\"}");
            var importer = new ProjectImport(stateRoot);
            var pending = await importer.PrepareAsync(source, target, current, CancellationToken.None);
            Assert.NotEmpty(pending.UnresolvedPaths);
            Assert.True(pending.Documents.ImportGuard!.IsBlocked);
            var draft = await importer.PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { VaPathRoots = new Dictionary<string, string> { [settings] = source } });
            Assert.Empty(draft.UnresolvedPaths);
            var destination = Path.Combine(target.RepositoryPath, "config", "settings.json");
            var value = new ConfigurationForm(draft.Documents, destination, "vanessa").ReadValue(["КаталогФич"])!.GetValue<string>();
            Assert.Equal(Path.Combine(target.RepositoryPath, "features"), value);
            Assert.False(File.Exists(destination));
        });
    }

    [Fact]
    public async Task RunnerCredentialsAndEmbeddedConnectionAreUnsetUntilFilled()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8project.yaml"), "workPath: build\ninfobase:\n  connection: 'Srvr=server;Ref=source;Usr=login-canary;Pwd=connection-secret-canary;'\n  user: login-canary\n  password: password-canary\n");
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            var texts = string.Join("\n", draft.Documents.Documents.Select(file => file.Draft));
            Assert.DoesNotContain("login-canary", texts);
            Assert.DoesNotContain("connection-secret-canary", texts);
            Assert.DoesNotContain("password-canary", texts);
            var path = Path.Combine(target.RepositoryPath, "v8project.yaml");
            var form = new ConfigurationForm(draft.Documents, path, "runner");
            Assert.Equal("", form.ReadValue(["infobase", "connection"])!.GetValue<string>());
            Assert.True(draft.Documents.ImportGuard!.IsBlocked);
            form.SetValue(["infobase", "connection"], System.Text.Json.Nodes.JsonValue.Create("Srvr=new-server;Ref=new-base;"));
            Assert.False(draft.Documents.ImportGuard.IsBlocked);
        });
    }

    [Theory]
    [InlineData("Srvr=server;Ref=base;Usr=embedded-user;")]
    [InlineData("File=target;Password=embedded-password;")]
    [InlineData("Srvr=server;Ref=base;unknown=hidden-secret;")]
    [InlineData("invalid-connection")]
    public async Task ImportedConnectionCannotBeUnblockedByCredentialOrInvalidValue(string connection)
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8project.yaml"), "workPath: build\ninfobase:\n  connection: 'Srvr=source;Ref=source-base;'\n");
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            var path = Path.Combine(target.RepositoryPath, "v8project.yaml");
            new ConfigurationForm(draft.Documents, path, "runner").SetValue(["infobase", "connection"], System.Text.Json.Nodes.JsonValue.Create(connection));
            Assert.True(draft.Documents.ImportGuard!.IsBlocked);
            var issue = Assert.Single(draft.Documents.ImportGuard.Restrictions, issue => issue.Kind == "resource");
            Assert.Throws<InvalidOperationException>(() => draft.Documents.ImportGuard.AcknowledgeSharedResource(issue.Label));
            Assert.Null(draft.Documents.ImportGuard.ResourceName(issue.Label));
        });
    }

    [Theory]
    [InlineData("File=\"C:/Bases/Новая база\";")]
    [InlineData("Srvr=\"host:1541\";Ref='new-base';")]
    public async Task ImportedConnectionAcceptsCredentialFreeFileAndServerAddresses(string connection)
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8project.yaml"), "workPath: build\ninfobase:\n  connection: 'Srvr=source;Ref=source-base;'\n");
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            new ConfigurationForm(draft.Documents, Path.Combine(target.RepositoryPath, "v8project.yaml"), "runner")
                .SetValue(["infobase", "connection"], System.Text.Json.Nodes.JsonValue.Create(connection));
            Assert.False(draft.Documents.ImportGuard!.IsBlocked);
        });
    }

    [Theory]
    [InlineData("version: 2\ninfobase: {type: file, password: &password alias-password-canary}\nprofiles:\n  other:\n    infobase: {type: file, password: *password}\npipelines: {}\n")]
    [InlineData("# regular comment stays\nversion: 2\ninfobase:\n  type: file\n  password: comment-password-canary # saved old value comment-password-canary\npipelines: {}\n")]
    public async Task SecretAnchorsAndCredentialCommentsAreNotLeftInImportedDraft(string yaml)
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), yaml);
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            var document = draft.Documents.Get(draft.Documents.ConfigurationPath);
            Assert.True(document.IsSyntaxValid);
            Assert.DoesNotContain("alias-password-canary", document.Draft);
            Assert.DoesNotContain("comment-password-canary", document.Draft);
            if (yaml.Contains("regular comment stays")) Assert.Contains("# regular comment stays", document.Draft);
        });
    }

    [Fact]
    public async Task SecretAliasReusedInImageCannotLeakThroughAnotherField()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\ninfobase: {type: file, password: &credential aliased-image-secret-canary}\nexecutor: {type: docker, image: *credential}\npipelines: {}\n");
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            Assert.DoesNotContain("aliased-image-secret-canary", string.Join("\n", draft.Documents.Documents.Select(file => file.Draft)));
            Assert.True(draft.Documents.ImportGuard!.IsBlocked);
            Assert.Equal("", new ConfigurationForm(draft.Documents, draft.Documents.ConfigurationPath, "orchestrator").ReadValue(["executor", "image"])!.GetValue<string>());
        });
    }

    [Fact]
    public async Task ImportedExternalToolPathCanBeCorrectedInNormalEditorAfterSave()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var external = Path.Combine(Path.GetDirectoryName(source)!, "old-tools"); Directory.CreateDirectory(external);
            var replacement = Path.Combine(Path.GetDirectoryName(source)!, "new-tools"); Directory.CreateDirectory(replacement);
            await File.WriteAllTextAsync(Path.Combine(source, "v8project.yaml"), "workPath: build\ntools:\n  edt_cli:\n    path: '" + external.Replace('\\', '/') + "'\n");
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            foreach (var document in draft.Documents.Documents.Where(file => file.NeedsDiffApproval)) draft.Documents.ApproveRewrite(document.Path, document.DraftHash);
            Assert.True((await new SaveCoordinator(Path.Combine(stateRoot, "backups")).SaveAsync(draft.Documents, new HashSet<string>(), CancellationToken.None)).Success);
            var reloaded = await DocumentSet.LoadAsync(target, CancellationToken.None);
            var guard = await ImportGuard.LoadAsync(reloaded, stateRoot, CancellationToken.None);
            Assert.True(guard.IsBlocked);
            var form = new ConfigurationForm(reloaded, Path.Combine(target.RepositoryPath, "v8project.yaml"), "runner");
            form.SetValue(["tools", "edt_cli", "path"], System.Text.Json.Nodes.JsonValue.Create(Path.Combine(replacement, "missing")));
            Assert.True(guard.IsBlocked);
            form.SetValue(["tools", "edt_cli", "path"], System.Text.Json.Nodes.JsonValue.Create(replacement));
            Assert.False(guard.IsBlocked);
            form.SetValue(["tools", "edt_cli", "path"], System.Text.Json.Nodes.JsonValue.Create(external.Replace('\\', '/')));
            Assert.True(guard.IsBlocked);
        });
    }

    [Theory]
    [InlineData("pipelines:\n  main:\n    - step: exec\n      command: tool.exe\n      args: ['--password', 'free-args-canary']\n")]
    [InlineData("prepare:\n  after:\n    - command: tool.exe\n      args: ['--password', 'free-args-canary']\npipelines: {}\n")]
    public async Task FreeCommandArgumentsRequireManualDocumentReview(string commands)
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\ninfobase: {type: file}\n" + commands);
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            Assert.NotEmpty(draft.UnresolvedPaths);
            Assert.DoesNotContain("free-args-canary", string.Join("\n", draft.Documents.Documents.Select(file => file.Draft)));
            Assert.DoesNotContain(draft.Documents.ConfigurationPath, draft.CopiedFiles);
            var review = Assert.Single(draft.DocumentReviews, item => item.SourcePath == Path.Combine(source, "v8ci.yaml"));
            Assert.True(new ImportReviewRow(review).CanReview);
            var approved = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { ReviewedDocumentHashes = new Dictionary<string, string> { [review.SourcePath] = review.ContentHash } });
            Assert.Contains("free-args-canary", approved.Documents.Get(approved.Documents.ConfigurationPath).Draft);
            await File.AppendAllTextAsync(review.SourcePath, "# changed after review\n");
            var changed = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { ReviewedDocumentHashes = new Dictionary<string, string> { [review.SourcePath] = review.ContentHash } });
            Assert.DoesNotContain(changed.Documents.ConfigurationPath, changed.CopiedFiles);
        });
    }

    [Fact]
    public async Task VaClientConnectionAndLaunchArgumentsAreNotTransferred()
    {
        await WithProjects(async (source, target, current) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "gui-state");
            var settings = Path.Combine(source, "settings.json");
            await File.WriteAllTextAsync(Path.Combine(source, "v8project.yaml"), "workPath: build\ntests:\n  va:\n    params_path: settings.json\n");
            await File.WriteAllTextAsync(settings, "{\"Version\":\"1.2.041.1\",\"КлиентТестирования\":{\"ДанныеКлиентовТестирования\":[{\"ПутьКИнфобазе\":\"File=source;Pwd=va-password-canary;\",\"ДопПараметры\":\"/Nva-user-canary /Pva-argument-canary\"}]}}");
            var draft = await new ProjectImport(stateRoot).PrepareAsync(source, target, current, CancellationToken.None);
            var texts = string.Join("\n", draft.Documents.Documents.Select(file => file.Draft));
            Assert.DoesNotContain("va-password-canary", texts);
            Assert.DoesNotContain("va-user-canary", texts);
            Assert.DoesNotContain("va-argument-canary", texts);
            Assert.True(draft.Documents.ImportGuard!.IsBlocked);
        });
    }

    [Fact]
    public async Task RealOtusSourcePreparationIsReadOnly()
    {
        var source = Environment.GetEnvironmentVariable("V8_CI_GUI_IMPORT_ACCEPTANCE_SOURCE");
        if (source is null) return; // Explicit local acceptance, no workstation path in normal CI.
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-otus-import-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            var identity = ProjectCatalog.Resolve(source);
            var sourceDocuments = await DocumentSet.LoadAsync(identity, Path.Combine(source, "v8ci.yaml"), CancellationToken.None,
                recoveryRoot: Path.Combine(root, "source-unused-recovery"), preferencesRoot: Path.Combine(root, "formats"));
            var snapshots = sourceDocuments.SourceDocuments.Where(file => File.Exists(file.Path)).Select(file => file.Path)
                .Append(Path.Combine(source, ".env")).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(path => path, File.ReadAllBytes);
            var targetPath = Path.Combine(root, "target"); Directory.CreateDirectory(targetPath);
            var target = ProjectCatalog.Resolve(targetPath);
            var current = await DocumentSet.LoadAsync(target, CancellationToken.None);
            var draft = await new ProjectImport(Path.Combine(root, "gui-state")).PrepareAsync(source, target, current, CancellationToken.None);
            Assert.NotEmpty(draft.DocumentReviews);
            Assert.Contains(Path.Combine(targetPath, "v8ci.yaml"), draft.CopiedFiles);
            Assert.All(draft.Documents.SourceDocuments, document => Assert.False(document.Path.StartsWith(identity.RepositoryPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
            Assert.False(File.Exists(Path.Combine(targetPath, "v8ci.yaml")));
            Assert.False(Directory.Exists(Path.Combine(root, "gui-state")));
            foreach (var snapshot in snapshots) Assert.Equal(snapshot.Value, await File.ReadAllBytesAsync(snapshot.Key));
            var reviewedHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var vaRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var keepPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var document in sourceDocuments.SourceDocuments)
            {
                var format = sourceDocuments.GetFormat(document);
                if (format is null || !document.IsSyntaxValid) continue;
                var form = new ConfigurationForm(sourceDocuments, document.Path, format);
                if (document.Role == DocumentRole.Runner)
                {
                    // These two exact source fields were inspected for the Otus fixture;
                    // the acceptance does not approve arbitrary unknown documents.
                    Assert.Equal("DESIGNER", form.ReadValue(["builder"])!.GetValue<string>());
                    Assert.Equal(3600000L, form.ReadValue(["execution_timeout"])!.GetValue<long>());
                    reviewedHashes[document.Path] = Assert.Single(draft.DocumentReviews, review => review.SourcePath == document.Path).ContentHash;
                }
                if (document.Role == DocumentRole.TestSettings)
                {
                    vaRoots[document.Path] = source;
                    var cache = form.ReadValue(["КаталогКешОзвучкиДляИнтерактивнойСправки"])?.GetValue<string>();
                    if (!string.IsNullOrEmpty(cache) && Path.IsPathFullyQualified(cache)) keepPaths.Add(cache);
                }
            }
            var complete = await new ProjectImport(Path.Combine(root, "gui-state")).PrepareAsync(source, target, current, CancellationToken.None,
                new ImportOptions { ReviewedDocumentHashes = reviewedHashes, VaPathRoots = vaRoots, KeepExternalPaths = keepPaths });
            Assert.True(complete.UnresolvedPaths.Count == 0, string.Join("\n", complete.UnresolvedPaths));
            var environment = await EnvironmentWorkspace.LoadAsync(complete.Documents, Path.Combine(root, "gui-state", "environment"), CancellationToken.None);
            var policy = await PolicyWorkspace.LoadAsync(complete.Documents, environment, Path.Combine(root, "policies"), CancellationToken.None);
            Assert.False(policy.IsTrusted);
            foreach (var document in complete.Documents.Documents.Where(file => file.NeedsDiffApproval)) complete.Documents.ApproveRewrite(document.Path, document.DraftHash);
            var save = await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(complete.Documents, new HashSet<string>(), CancellationToken.None);
            Assert.True(save.Success, string.Join("\n", save.Diagnostics));
            var reloaded = await DocumentSet.LoadAsync(target, CancellationToken.None);
            var guard = await ImportGuard.LoadAsync(reloaded, Path.Combine(root, "gui-state"), CancellationToken.None);
            Assert.True(guard.IsBlocked); // External resource names still require user choice.
            Assert.All(complete.CopiedFiles, path => Assert.True(File.Exists(path)));
            foreach (var snapshot in snapshots) Assert.Equal(snapshot.Value, await File.ReadAllBytesAsync(snapshot.Key));
            if (Environment.GetEnvironmentVariable("V8_CI_GUI_IMPORT_ACCEPTANCE_REPORT") is { } report)
                await File.WriteAllTextAsync(report, System.Text.Json.JsonSerializer.Serialize(new
                {
                    source = identity.RepositoryPath, target = target.RepositoryPath, files = draft.CopiedFiles.Count,
                    reviews = draft.DocumentReviews.Count, unresolved = draft.UnresolvedPaths.Count,
                    resources = draft.ResourceCollisions.Count, sourceFilesUnchanged = snapshots.Count, saved = false,
                    diagnostics = draft.UnresolvedPaths, documents = draft.DocumentReviews,
                    copiedAfterChoices = complete.CopiedFiles.Count, unresolvedAfterChoices = complete.UnresolvedPaths.Count,
                    savedAfterChoices = save.Success, reloadedWithResourceGate = guard.IsBlocked
                }));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ImportWindowShowsTargetSourceAndPreparedFileList()
    {
        await WithProjects(async (source, target, _) =>
        {
            var stateRoot = Path.Combine(Path.GetDirectoryName(target.RepositoryPath)!, "shell-state");
            var shell = new ShellViewModel(new SaveCoordinator(Path.Combine(stateRoot, "backups")), Path.Combine(stateRoot, "environment"), operations: new V8Ci.Gui.Execution.OperationRegistry(Path.Combine(stateRoot, "operations")));
            Assert.True(await shell.SelectProjectAsync(target, CancellationToken.None));
            var model = new ImportSettingsViewModel(shell) { SourceRepository = source };
            Assert.True(await model.PrepareAsync(CancellationToken.None));
            Sta.Run(() =>
            {
            var window = new ImportSettingsView(model);
            try
            {
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1000, 700)); content.Arrange(new Rect(0, 0, 1000, 700)); content.UpdateLayout();
                Assert.Equal(target.RepositoryPath, ((TextBox)window.FindName("TargetPath")).Text);
                Assert.True(((TextBox)window.FindName("TargetPath")).IsReadOnly);
                Assert.Equal(source, ((TextBox)window.FindName("SourcePath")).Text);
                Assert.True(((Button)window.FindName("ApplyButton")).IsEnabled);
                Assert.Equal(model.Reviews.Count, ((ItemsControl)window.FindName("FileList")).Items.Count);
                if (Environment.GetEnvironmentVariable("V8_CI_GUI_RENDER_DIR") is { } output)
                {
                    var bitmap = new RenderTargetBitmap(1000, 700, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    Directory.CreateDirectory(output);
                    using var stream = File.Create(Path.Combine(output, "g6-import-1000.png")); encoder.Save(stream);
                }
            }
            finally { window.Close(); }
            });
        });
    }

    private static async Task WithProjects(Func<string, ProjectIdentity, DocumentSet, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-import-" + Guid.NewGuid());
        var source = Path.Combine(root, "source"); var target = Path.Combine(root, "target");
        Directory.CreateDirectory(source); Directory.CreateDirectory(target);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(source, "v8ci.yaml"), "version: 2\ninfobase: {type: file}\npipelines: {}\n");
            await File.WriteAllTextAsync(Path.Combine(source, "v8project.yaml"), "workPath: build\n");
            var identity = ProjectCatalog.Resolve(target);
            await action(source, identity, await DocumentSet.LoadAsync(identity, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }
}
